using IdNet.Client;
using IdNet.Core;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IdNet.Client.Web;

/// <summary>Options for the desktop client's embedded web control plane. Plain HTTP bound to the given host —
/// 127.0.0.1 by default (reach it from elsewhere via an SSH tunnel, exactly like the server's admin UI);
/// <c>--web-host 0.0.0.0</c> is an explicit operator choice and the per-run token then matters.</summary>
public sealed record WebOptions(string Host, int Port, string Token, DesktopApp App);

/// <summary>Minimal ASP.NET Core control plane embedded in the desktop binary — the same pattern (and the same
/// look) as the server's admin UI, but driving the LOCAL tunnel: profile CRUD + one-time config import,
/// connect/disconnect, live state + presence over SSE, and the log tail. Static files are embedded resources,
/// so the single-file deploy stays intact. All handlers are coded against <see cref="DesktopApp"/>.</summary>
public sealed class ClientWebServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    public ClientWebServer(WebOptions o)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders(); // the app owns stderr (journal/log panel); no Kestrel noise
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Parse(o.Host), o.Port));
        _app = builder.Build();

        MapApi(o);
    }

    public void Start() => _app.Start();

    /// <summary>Resolved listen URL (also resolves an ephemeral port 0 — meaningful after <see cref="Start"/>).</summary>
    public string BaseUrl => _app.Urls.FirstOrDefault() ?? "http://127.0.0.1:0";

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync(TimeSpan.FromSeconds(3)); } catch { /* shutting down anyway */ }
        await _app.DisposeAsync();
    }

    // ---- HTTP plumbing ------------------------------------------------------------------

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, // contract: null properties are omitted
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase) }, // enums as "allow"/"block", "include"/"exclude" (lowercase, like every other string in this API — the UI compares them verbatim), not 0/1
    };

    private sealed record ConnectBody(string? ProfileId, bool? FullTunnel);
    private sealed record ImportLinkBody(string? Url);
    private sealed record ChainBody(string? Name, string[]? ProfileIds);
    private sealed record SelectionBody(string? ProfileId, string? Mode);
    // No dns/doh fields (plan server-controlled-dns): the server is the DNS authority. Old UIs that still send
    // them are ignored by the deserializer and dropped on the next save. No fullTunnel either — the mode is a
    // connection-time selection (POST /api/selection), not a profile field.
    private sealed record ProfileBody(string? Name, string? Host, int? TcpPort, int? UdpPort, string? PskHex,
        bool? Stealth, string[]? LocalSubnets);
    private sealed record AppRuleBody(string? Name, string? ExePath);
    private sealed record DomainRuleBody(string? Pattern, string? Type);

    // Per-peer access control (plan mesh-inter-device-access): ports are inclusive ranges; null/absent = all ports.
    private sealed record AccessRulePort(int Start, int End);
    private sealed record AccessRuleBody(string? NodeId, string? Action, List<AccessRulePort>? Ports);
    private sealed record AccessRuleActionBody(string? Action);

    /// <summary>"allow"/"block" (case-insensitive) -> the enum; null for anything else.</summary>
    private static PeerAccessAction? ParsePeerAction(string? s) =>
        string.Equals(s, "allow", StringComparison.OrdinalIgnoreCase) ? PeerAccessAction.Allow
        : string.Equals(s, "block", StringComparison.OrdinalIgnoreCase) ? PeerAccessAction.Block
        : null;

    private static IResult Ok(HttpContext ctx, object payload, int status = StatusCodes.Status200OK)
    {
        if (status != StatusCodes.Status200OK) ctx.Response.StatusCode = status;
        return Results.Json(JsonSerializer.SerializeToElement(payload, Json));
    }

    private static IResult Err(HttpContext ctx, string message, int status) => Ok(ctx, new { error = message }, status);

    private static bool Authorized(HttpContext ctx, string expected)
    {
        string? provided = null;
        if (System.Net.Http.Headers.AuthenticationHeaderValue.TryParse(ctx.Request.Headers.Authorization, out var auth)
            && string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase))
            provided = auth.Parameter;
        if (string.IsNullOrEmpty(provided)) provided = ctx.Request.Query["token"]; // EventSource cannot set headers — the SSE stream falls back to ?token=
        if (string.IsNullOrEmpty(provided)) return false;
        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(provided), System.Text.Encoding.UTF8.GetBytes(expected));
    }

    // ---- endpoints ----------------------------------------------------------------------

    private void MapApi(WebOptions o)
    {
        // ---- tunnel state ----------------------------------------------------------------
        _app.MapGet("/api/state", (HttpContext ctx) =>
            Authorized(ctx, o.Token) ? Ok(ctx, o.App.GetState()) : Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        _app.MapPost("/api/connect", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var body = await ctx.Request.ReadFromJsonAsync<ConnectBody>(Json);
            var err = o.App.RequestConnect(body?.ProfileId, body?.FullTunnel);
            return err is null ? Ok(ctx, new { ok = true }, StatusCodes.Status202Accepted) : Err(ctx, err, StatusCodes.Status409Conflict);
        });

        _app.MapPost("/api/disconnect", (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            _ = Task.Run(() => o.App.RequestDisconnect()); // teardown is async (cancellation + dispose); the UI follows state via SSE
            return Ok(ctx, new { ok = true }, StatusCodes.Status202Accepted);
        });

        // ---- profiles --------------------------------------------------------------------
        _app.MapGet("/api/profiles", (HttpContext ctx) =>
            Authorized(ctx, o.Token) ? Ok(ctx, o.App.GetProfiles()) : Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // The UI's selection: which target to connect with next (a profile id or a "chain:<id>" chain id) and
        // in which mode. Persisted so a reopened window restores both. The mode cannot change while the
        // tunnel is active (409 — disconnect first); an unknown target is a 400.
        _app.MapPost("/api/selection", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var body = await ctx.Request.ReadFromJsonAsync<SelectionBody>(Json);
            var err = o.App.SetSelection(body?.ProfileId, ProfileStore.ParseMode(body?.Mode ?? "split"));
            if (err is null) return Ok(ctx, new { ok = true });
            var status = o.App.Engine.State != TunnelState.Idle ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest;
            return Err(ctx, err, status);
        });

        _app.MapPost("/api/profiles", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<ProfileBody>(Json);
            if (b is null || string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.Host))
                return Err(ctx, "'name' and 'host' are required", StatusCodes.Status400BadRequest);
            try
            {
                var p = new Profile
                {
                    Name = b.Name!.Trim(),
                    Host = b.Host!.Trim(),
                    TcpPort = b.TcpPort is > 0 and < 65536 ? b.TcpPort.Value : 7443,
                    UdpPort = b.UdpPort is > 0 and < 65536 ? b.UdpPort.Value : 7443,
                    PskHex = (b.PskHex ?? "").Trim(),
                    Stealth = true,
                    LocalSubnets = b.LocalSubnets is not null
                        ? [.. b.LocalSubnets.Select(s => s.Trim()).Where(s => s.Length > 0)]
                        : ["192.168.1.0/24"],
                };
                return Ok(ctx, new { profile = o.App.UpsertProfile(p) }, StatusCodes.Status201Created);
            }
            catch (Exception e) { return Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        _app.MapPut("/api/profiles/{id}", async (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<ProfileBody>(Json);
            if (b is null || string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.Host))
                return Err(ctx, "'name' and 'host' are required", StatusCodes.Status400BadRequest);
            try
            {
                // Identity fields (node key / client id / network / device name) are import-only — a hand edit
                // must not change WHO the device is.
                var p = new Profile
                {
                    Id = id,
                    Name = b.Name!.Trim(),
                    Host = b.Host!.Trim(),
                    TcpPort = b.TcpPort is > 0 and < 65536 ? b.TcpPort.Value : 7443,
                    UdpPort = b.UdpPort is > 0 and < 65536 ? b.UdpPort.Value : 7443,
                    PskHex = (b.PskHex ?? "").Trim(),
                    Stealth = true,
                    LocalSubnets = b.LocalSubnets is not null
                        ? [.. b.LocalSubnets.Select(s => s.Trim()).Where(s => s.Length > 0)]
                        : ["192.168.1.0/24"],
                };
                return o.App.UpsertProfile(p) is { } up ? Ok(ctx, new { profile = up }) : Err(ctx, $"unknown profile '{id}'", StatusCodes.Status404NotFound);
            }
            catch (Exception e) { return Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        _app.MapDelete("/api/profiles/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            return o.App.DeleteProfile(id) ? Results.NoContent() : Err(ctx, $"unknown profile '{id}'", StatusCodes.Status404NotFound);
        });

        // ---- one-time config import (the web UI's "Add device" JSON is the credential) ----
        _app.MapPost("/api/import", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var text = await new System.IO.StreamReader(ctx.Request.Body).ReadToEndAsync();
            try
            {
                var profile = o.App.ImportConfig(text);
                return Ok(ctx, new { profile }, StatusCodes.Status201Created);
            }
            catch (Exception e) { return Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        // ---- one-time join link import (plan join-links): the link is the credential — the server burns it
        // on this fetch, so a failed import (bad/expired link) has already cost the admin a re-add ----
        _app.MapPost("/api/import-link", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var body = await ctx.Request.ReadFromJsonAsync<ImportLinkBody>(Json);
            if (string.IsNullOrWhiteSpace(body?.Url)) return Err(ctx, "'url' (the one-time join link) is required", StatusCodes.Status400BadRequest);
            try
            {
                var profile = await o.App.ImportFromUrlAsync(body!.Url!);
                return Ok(ctx, new { profile }, StatusCodes.Status201Created);
            }
            catch (Exception e) { return Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        // ---- statistics (traffic, speed, drops — persisted by the StatsStore) ---------------
        _app.MapGet("/api/stats", (HttpContext ctx) =>
            Authorized(ctx, o.Token) ? Ok(ctx, o.App.Stats.Snapshot()) : Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // ---- chains (nested TUN connections through 2 profiles) --------------------------------
        _app.MapPost("/api/chains", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<ChainBody>(Json);
            if (b is null || string.IsNullOrWhiteSpace(b.Name))
                return Err(ctx, "'name' is required", StatusCodes.Status400BadRequest);
            if (b.ProfileIds is null || b.ProfileIds.Length != 2)
                return Err(ctx, "'profileIds' must contain exactly 2 profile IDs", StatusCodes.Status400BadRequest);
            try
            {
                var chain = new ChainProfile(Guid.NewGuid().ToString("N"), b.Name.Trim(), [.. b.ProfileIds]);
                var saved = o.App.UpsertChain(chain);
                return Ok(ctx, new { chain = saved }, StatusCodes.Status201Created);
            }
            catch (Exception e) { return Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        _app.MapPut("/api/chains/{id}", async (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<ChainBody>(Json);
            if (b is null || string.IsNullOrWhiteSpace(b.Name))
                return Err(ctx, "'name' is required", StatusCodes.Status400BadRequest);
            if (b.ProfileIds is null || b.ProfileIds.Length != 2)
                return Err(ctx, "'profileIds' must contain exactly 2 profile IDs", StatusCodes.Status400BadRequest);
            try
            {
                var chain = new ChainProfile(id, b.Name.Trim(), [.. b.ProfileIds]);
                var saved = o.App.UpsertChain(chain);
                return Ok(ctx, new { chain = saved });
            }
            catch (Exception e) { return Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        _app.MapDelete("/api/chains/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            return o.App.DeleteChain(id) ? Results.NoContent() : Err(ctx, $"unknown chain '{id}'", StatusCodes.Status404NotFound);
        });

        _app.MapPost("/api/chain-connect", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var body = await ctx.Request.ReadFromJsonAsync<ConnectBody>(Json);
            if (string.IsNullOrWhiteSpace(body?.ProfileId))
                return Err(ctx, "'profileId' (chain ID) is required", StatusCodes.Status400BadRequest);
            var err = o.App.RequestChainConnect(body!.ProfileId!, body?.FullTunnel);
            return err is null ? Ok(ctx, new { ok = true }, StatusCodes.Status202Accepted) : Err(ctx, err, StatusCodes.Status409Conflict);
        });

        // ---- log tail ----------------------------------------------------------------------
        _app.MapGet("/api/logs", (HttpContext ctx) =>
            Authorized(ctx, o.Token) ? Ok(ctx, new { lines = AppLog.Snapshot() }) : Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // ---- extended mode: processes -------------------------------------------------------
        _app.MapGet("/api/processes", (HttpContext ctx) =>
            Authorized(ctx, o.Token) ? Ok(ctx, new { processes = ProcessWatcher.ListRunningProcesses() }) : Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // ---- extended mode: app rules -------------------------------------------------------
        _app.MapGet("/api/app-rules", (HttpContext ctx) =>
            Authorized(ctx, o.Token) ? Ok(ctx, new { rules = o.App.GetAppRules() }) : Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        _app.MapPost("/api/app-rules", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<AppRuleBody>(Json);
            if (string.IsNullOrWhiteSpace(b?.Name)) return Err(ctx, "'name' is required", StatusCodes.Status400BadRequest);
            var rule = o.App.AddAppRule(b!.Name!.Trim(), b.ExePath?.Trim());
            return Ok(ctx, new { rule }, StatusCodes.Status201Created);
        });

        _app.MapPut("/api/app-rules/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            return o.App.ToggleAppRule(id) ? Ok(ctx, new { ok = true }) : Err(ctx, $"unknown rule '{id}'", StatusCodes.Status404NotFound);
        });

        _app.MapDelete("/api/app-rules/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            return o.App.DeleteAppRule(id) ? Results.NoContent() : Err(ctx, $"unknown rule '{id}'", StatusCodes.Status404NotFound);
        });

        // ---- extended mode: domain rules ----------------------------------------------------
        _app.MapGet("/api/domain-rules", (HttpContext ctx) =>
            Authorized(ctx, o.Token) ? Ok(ctx, new { rules = o.App.GetDomainRules() }) : Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        _app.MapPost("/api/domain-rules", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<DomainRuleBody>(Json);
            if (string.IsNullOrWhiteSpace(b?.Pattern)) return Err(ctx, "'pattern' is required", StatusCodes.Status400BadRequest);
            var type = string.Equals(b.Type, "exclude", StringComparison.OrdinalIgnoreCase) ? DomainRuleType.Exclude : DomainRuleType.Include;
            var rule = o.App.AddDomainRule(b!.Pattern!.Trim(), type);
            return Ok(ctx, new { rule }, StatusCodes.Status201Created);
        });

        _app.MapPut("/api/domain-rules/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            return o.App.ToggleDomainRule(id) ? Ok(ctx, new { ok = true }) : Err(ctx, $"unknown rule '{id}'", StatusCodes.Status404NotFound);
        });

        _app.MapDelete("/api/domain-rules/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            return o.App.DeleteDomainRule(id) ? Results.NoContent() : Err(ctx, $"unknown rule '{id}'", StatusCodes.Status404NotFound);
        });

        // The live extended-mode DNS cache: resolved include-domain IPs with their TTLs (empty when the interceptor is not running).
        _app.MapGet("/api/dns-cache", (HttpContext ctx) =>
            Authorized(ctx, o.Token) ? Ok(ctx, new { entries = o.App.GetDnsCache() }) : Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // ---- mesh peers + per-peer access control (plan mesh-inter-device-access) --------------
        _app.MapGet("/api/peers", (HttpContext ctx) =>
            Authorized(ctx, o.Token) ? Ok(ctx, o.App.GetPeers()) : Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        _app.MapGet("/api/access-rules", (HttpContext ctx) =>
            Authorized(ctx, o.Token) ? Ok(ctx, new { rules = o.App.GetAccessRules() }) : Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        _app.MapPost("/api/access-rules", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<AccessRuleBody>(Json);
            if (string.IsNullOrWhiteSpace(b?.NodeId)) return Err(ctx, "'nodeId' is required", StatusCodes.Status400BadRequest);
            var action = ParsePeerAction(b!.Action);
            if (action is null) return Err(ctx, "'action' must be 'allow' or 'block'", StatusCodes.Status400BadRequest);
            try
            {
                var ports = b.Ports?.Select(p => new PortRange(Math.Clamp(p.Start, 0, 65535), Math.Clamp(p.End, 0, 65535))).ToList();
                return o.App.AddAccessRule(b.NodeId!, action.Value, ports) is { } rule
                    ? Ok(ctx, new { rule }, StatusCodes.Status201Created)
                    : Err(ctx, "an identical rule already exists", StatusCodes.Status409Conflict);
            }
            catch (Exception e) { return Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        _app.MapPut("/api/access-rules/{id}", async (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<AccessRuleActionBody>(Json);
            var action = ParsePeerAction(b?.Action);
            if (action is null) return Err(ctx, "'action' must be 'allow' or 'block'", StatusCodes.Status400BadRequest);
            return o.App.SetAccessRuleAction(id, action.Value) is { } rule ? Ok(ctx, new { rule }) : Err(ctx, $"unknown rule '{id}'", StatusCodes.Status404NotFound);
        });

        _app.MapDelete("/api/access-rules/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            // The id may be a rule id or a node id — the store removes every matching rule either way.
            return o.App.RemoveAccessRule(id) ? Results.NoContent() : Err(ctx, $"unknown rule or node '{id}'", StatusCodes.Status404NotFound);
        });

        // ---- SSE stream: state + presence + log lines ---------------------------------------
        _app.MapGet("/api/events", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no"; // reverse proxies must not buffer the stream
            var gate = new SemaphoreSlim(1, 1);
            Action<string, string> onFrame = (name, data) => _ = Push(ctx, gate, name, data);
            var onState = new Action(() => onFrame("state", StateJson(o.App)));
            // Presence change -> push the fresh peer list itself (plan mesh-inter-device-access): subscribers render it
            // directly instead of re-fetching /api/state. The "presence" frame stays for log/summary consumers.
            var onPresence = new Action<Core.MeshPresence>(p =>
            {
                onFrame("peers", PeersJson(o.App));
                onFrame("presence", JsonSerializer.SerializeToElement(p, Json).GetRawText());
            });
            o.App.StateChanged += onState;
            o.App.PresenceChanged += onPresence;
            var onLog = new Action(() => onFrame("log", JsonSerializer.SerializeToElement(new { line = LastLine() }, Json).GetRawText()));
            AppLog.Changed += onLog;
            var onStats = new Action<StatsSnapshot>(s => onFrame("stats", JsonSerializer.SerializeToElement(s, Json).GetRawText()));
            o.App.Stats.Updated += onStats;
            try
            {
                await Raw(ctx, gate, ": connected\n\n"); // flush headers immediately so the stream opens visibly
                await Raw(ctx, gate, $"event: state\ndata: {StateJson(o.App)}\n\n"); // initial snapshot
                await Raw(ctx, gate, $"event: peers\ndata: {PeersJson(o.App)}\n\n");  // same list as a dedicated event (plan mesh-inter-device-access)
                await Raw(ctx, gate, $"event: stats\ndata: {JsonSerializer.SerializeToElement(o.App.Stats.Snapshot(), Json).GetRawText()}\n\n");
                while (!ctx.RequestAborted.IsCancellationRequested)
                {
                    await Task.Delay(15_000, ctx.RequestAborted); // the contract pins a 15 s ping so proxies don't drop idle streams
                    await Raw(ctx, gate, ": ping\n\n");
                }
            }
            catch (OperationCanceledException) { /* client disconnected — the normal path */ }
            catch (IOException) { /* client socket died mid-write */ }
            finally
            {
                o.App.StateChanged -= onState;
                o.App.PresenceChanged -= onPresence;
                AppLog.Changed -= onLog;
                o.App.Stats.Updated -= onStats;
            }

            static string LastLine()
            {
                var s = AppLog.Snapshot();
                var i = s.LastIndexOf('\n');
                return i < 0 ? s : s[(i + 1)..];
            }
        });

        // ---- Static UI (embedded; the catch-all loses to the more specific /api routes) ----
        var ui = EmbeddedUi.Load(typeof(ClientWebServer).Assembly, "IdNet.Client.Web.static.");
        _app.MapGet("/", () => ui.Serve("index.html"));
        _app.MapGet("/{*file}", (string file) => ui.Serve(file));

        static async Task Raw(HttpContext ctx, SemaphoreSlim gate, string text)
        {
            await gate.WaitAsync();
            try { await ctx.Response.WriteAsync(text); await ctx.Response.Body.FlushAsync(); }
            finally { gate.Release(); }
        }

        static async Task Push(HttpContext ctx, SemaphoreSlim gate, string name, string data)
        {
            try { await Raw(ctx, gate, $"event: {name}\ndata: {data}\n\n"); }
            catch { /* connection already dead; the keepalive loop's catch winds the handler down */ }
        }

        static string StateJson(DesktopApp app) => JsonSerializer.SerializeToElement(app.GetState(), Json).GetRawText();

        static string PeersJson(DesktopApp app) => JsonSerializer.SerializeToElement(app.GetPeers(), Json).GetRawText();
    }
}

/// <summary>The UI files embedded in the binary (<c>IdNet.Client.Web.static.*</c>), served from memory through a
/// catch-all route — the same stand-in for UseStaticFiles the server uses (flat layout, no traversal, small set).</summary>
internal sealed class EmbeddedUi
{
    private static readonly FileExtensionContentTypeProvider Types = new();

    private readonly Dictionary<string, byte[]> _files;
    private readonly string _prefix;

    private EmbeddedUi(string prefix, Dictionary<string, byte[]> files) { _prefix = prefix; _files = files; }

    public static EmbeddedUi Load(Assembly assembly, string prefix)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            using var s = assembly.GetManifestResourceStream(name)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            files[name[prefix.Length..]] = ms.ToArray();
        }
        return new EmbeddedUi(prefix, files);
    }

    public IResult Serve(string path)
    {
        var file = path.TrimStart('/');
        if (file.Length == 0 || file.Contains('/') || file.Contains('\\') || file.Contains("..")) return Results.NotFound(); // flat layout, no traversal
        if (!_files.TryGetValue(file, out var data)) return Results.NotFound();
        return Results.File(data, Types.TryGetContentType(file, out var ct) ? ct : "application/octet-stream");
    }
}
