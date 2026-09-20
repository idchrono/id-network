using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdNet.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IdNet.Server.Web;

/// <summary>Options for the embedded web control plane. Plain HTTP bound to the given host — 127.0.0.1
/// by default; exposing it elsewhere is an explicit operator choice (--web-host) and the token then matters.
/// <see cref="Clients"/> is the clients.json admin (plan SPLIT) — "Add device" / "Revoke" live here, not in the
/// CLI; <see cref="Admin"/> is the networks.json admin; <see cref="Updates"/> is the updates.json admin
/// (client-update artifacts — null only in tests that don't wire the store).</summary>
public sealed record WebOptions(string Host, int Port, string Token, INetworkRegistry Registry, INetworkAdmin Admin, IClientAdmin Clients, IUpdateAdmin? Updates = null);

/// <summary>Minimal ASP.NET Core control plane embedded in the server binary (plan T3/T4, clients per plan SPLIT
/// T6): static UI + REST + SSE, coded exclusively against the management contracts (INetworkRegistry /
/// INetworkAdmin / IClientAdmin), so the live server and the data-dir stores can be swapped in without touching
/// this file. Static files are embedded resources — the single-binary deploy stays intact. Wire shapes:
/// knowledge-base/web-api-contract.md.</summary>
public sealed class WebServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    public WebServer(WebOptions o)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders(); // the CLI owns the console; no Kestrel noise interleaving [diag] lines
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Parse(o.Host), o.Port);
            k.Limits.MaxRequestBodySize = UpdateStore.MaxArtifactBytes; // the admin uploads whole client builds (APK/binary), not JSON
        });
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
    };

    private sealed record NameBody(string? Name);
    private sealed record ClientBody(string? Name, bool Stealth, string[]? Dns, string? ServerHost);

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

    // ---- endpoints (wire shapes: knowledge-base/web-api-contract.md) -----------------------

    private void MapApi(WebOptions o)
    {
        // ---- networks (reads: INetworkRegistry; writes: INetworkAdmin — the data-dir networks.json store) ----
        _app.MapGet("/api/networks", (HttpContext ctx) =>
            Authorized(ctx, o.Token) ? Ok(ctx, new { networks = o.Registry.GetNetworks() }) : Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        _app.MapGet("/api/networks/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            return o.Registry.FindNetwork(id) is NetworkInfo info
                ? Ok(ctx, info)
                : Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
        });

        _app.MapPost("/api/networks", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var body = await ctx.Request.ReadFromJsonAsync<NameBody>(Json);
            if (string.IsNullOrWhiteSpace(body?.Name)) return Err(ctx, "'name' is required", StatusCodes.Status400BadRequest);
            try { return Ok(ctx, new { network = o.Admin.Create(body.Name.Trim()) }, StatusCodes.Status201Created); }
            catch (NotSupportedException e) { return Err(ctx, e.Message, StatusCodes.Status501NotImplemented); }
            catch (KeyNotFoundException e) { return Err(ctx, e.Message, StatusCodes.Status404NotFound); }
            catch (ArgumentException e) { return Err(ctx, e.Message, e.Message.Contains("exists", StringComparison.OrdinalIgnoreCase) ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest); }
        });

        _app.MapPatch("/api/networks/{id}", async (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Registry.FindNetwork(id) is null) return Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            var body = await ctx.Request.ReadFromJsonAsync<NameBody>(Json);
            if (string.IsNullOrWhiteSpace(body?.Name)) return Err(ctx, "'name' is required", StatusCodes.Status400BadRequest);
            try { return Ok(ctx, new { network = o.Admin.Rename(id, body.Name.Trim()) }); }
            catch (NotSupportedException e) { return Err(ctx, e.Message, StatusCodes.Status501NotImplemented); }
            catch (KeyNotFoundException e) { return Err(ctx, e.Message, StatusCodes.Status404NotFound); }
            catch (ArgumentException e) { return Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        _app.MapDelete("/api/networks/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Registry.FindNetwork(id) is null) return Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            if (id == NetworkInfo.DefaultNetworkId) return Err(ctx, "the implicit 'default' network cannot be deleted", StatusCodes.Status409Conflict);
            try { return o.Admin.Delete(id) ? Results.NoContent() : Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound); }
            catch (NotSupportedException e) { return Err(ctx, e.Message, StatusCodes.Status501NotImplemented); }
        });

        // ---- devices (live) + clients (configured, plan SPLIT T6) ---------------------------
        _app.MapGet("/api/networks/{id}/devices", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Registry.FindNetwork(id) is null) return Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            return Ok(ctx, new { devices = o.Registry.GetDevices(id) });
        });

        // "Add device": mints the client's node keypair (its identity) server-side, stores the record, and returns the
        // one-time client config (201), stamped with the network's shared PSK. The config is credential material —
        // the UI offers copy/download/QR, never logs it.
        _app.MapPost("/api/networks/{id}/clients", async (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Registry.FindNetwork(id) is null) return Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            var body = await ctx.Request.ReadFromJsonAsync<ClientBody>(Json);
            var name = body?.Name?.Trim() ?? "";
            if (!NetworkInfo.IsSafeLabel(name))
                return Err(ctx, "'name' must be a DNS-safe label: a-z, 0-9 and '-' (1..32 chars, no leading/trailing '-')", StatusCodes.Status400BadRequest);
            // The UI may be reached through a tunnel where the Host header is a loopback; the request body wins in that case.
            var serverHost = string.IsNullOrWhiteSpace(body?.ServerHost) ? ctx.Request.Host.Host : body!.ServerHost!.Trim();
            try { return Ok(ctx, o.Clients.CreateClient(id, name, body!.Stealth, body.Dns, serverHost), StatusCodes.Status201Created); }
            catch (KeyNotFoundException e) { return Err(ctx, e.Message, StatusCodes.Status404NotFound); }
            catch (ArgumentException e) { return Err(ctx, e.Message, e.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase) ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest); }
        });

        // Configured clients merged with live presence (joined by nodeIdHex): the UI's clients table.
        _app.MapGet("/api/networks/{id}/clients", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Registry.FindNetwork(id) is null) return Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            var live = o.Registry.GetDevices(id).Where(d => !string.IsNullOrEmpty(d.NodeIdHex)).ToDictionary(d => d.NodeIdHex);
            var clients = o.Clients.GetClients(id).Select(r =>
            {
                live.TryGetValue(r.NodeIdHex, out var d);
                var exitTraffic = (o.Registry as ITrafficRegistry)?.GetExitTrafficForClient(id, r.NodeIdHex) ?? new Dictionary<string, ExitTrafficStats>();
                return new ClientStatus(r.ClientId, r.Name, r.NetworkId,
                    Online: d?.Online ?? false,
                    OverlayIp: d?.OverlayIp,
                    LastSeenUtc: d?.LastSeenUtc,
                    CreatedAtUtc: r.CreatedAtUtc,
                    Revoked: r.Revoked,
                    ClientVersion: d?.ClientVersion ?? "",
                    Gateway: d?.Gateway ?? false,
                    ExitTraffic: exitTraffic.Count > 0 ? exitTraffic : null);
            }).ToArray();
            return Ok(ctx, new { clients });
        });

        // ---- exit routing (per network; full-tunnel members receive it in Registered and live via RoutingUpdated) ----
        _app.MapGet("/api/networks/{id}/routing", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Registry.FindNetwork(id) is null) return Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            return Ok(ctx, new { routing = o.Admin.GetRouting(id) }); // null = unset (first advertised exit carries everything)
        });

        _app.MapPut("/api/networks/{id}/routing", async (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Registry.FindNetwork(id) is null) return Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            RoutingPolicy? body;
            try
            {
                body = await ctx.Request.ReadFromJsonAsync<RoutingPolicy>(Json);
                if (body is { DefaultExit: null, Rules.Count: 0, RelayViaPrimary: false }) body = null; // an empty policy means "clear" (the UI's clear button)
            }
            catch (JsonException e) { return Err(ctx, $"bad routing policy: {e.Message}", StatusCodes.Status400BadRequest); }
            try
            {
                var stored = o.Admin.SetRouting(id, body); // persists + fires RoutingChanged -> live broadcast
                return Ok(ctx, new { routing = stored });
            }
            catch (ArgumentException e) { return Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        // Revoke: the store marks the record (persisted) and the server-side wiring evicts the live session.
        _app.MapDelete("/api/networks/{id}/clients/{clientId}", (HttpContext ctx, string id, string clientId) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Registry.FindNetwork(id) is null) return Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            return o.Clients.RevokeClient(id, clientId) ? Results.NoContent() : Err(ctx, $"unknown client '{clientId}'", StatusCodes.Status404NotFound);
        });

        // ---- client updates (server-global artifact store; distributed to clients in-band) ----
        _app.MapGet("/api/updates", (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Updates is not { } u) return Err(ctx, "update store not wired", StatusCodes.Status404NotFound);
            return Ok(ctx, new { updates = u.List() });
        });

        // Upload an artifact (multipart: platform, version, file). The version must be the build stamp the
        // artifact carries — it is what clients compare against, so a wrong stamp offers wrong updates.
        _app.MapPost("/api/updates", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Updates is not { } u) return Err(ctx, "update store not wired", StatusCodes.Status404NotFound);
            if (!ctx.Request.HasFormContentType) return Err(ctx, "multipart/form-data with a 'file' field is required", StatusCodes.Status400BadRequest);
            var form = await ctx.Request.ReadFormAsync(new Microsoft.AspNetCore.Http.Features.FormOptions { MultipartBodyLengthLimit = UpdateStore.MaxArtifactBytes, ValueLengthLimit = 64 * 1024 });
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0) return Err(ctx, "'file' (the artifact) is required", StatusCodes.Status400BadRequest);
            try
            {
                using var s = file.OpenReadStream();
                return Ok(ctx, new { update = u.Add(form["platform"].ToString(), form["version"].ToString(), file.FileName, s) }, StatusCodes.Status201Created);
            }
            catch (ArgumentException e) { return Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
            catch (Exception e) { return Err(ctx, $"upload failed: {e.Message}", StatusCodes.Status500InternalServerError); }
        });

        _app.MapDelete("/api/updates/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Updates is not { } u) return Err(ctx, "update store not wired", StatusCodes.Status404NotFound);
            return u.Remove(id) ? Results.NoContent() : Err(ctx, $"unknown update '{id}'", StatusCodes.Status404NotFound);
        });

        // ---- SSE presence stream (bridges INetworkRegistry.PresenceChanged) ---------------
        _app.MapGet("/api/events", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no"; // reverse proxies must not buffer the stream
            var gate = new SemaphoreSlim(1, 1); // event callbacks and the keepalive loop share this response
            Action<DeviceEvent> onPresence = e => _ = Push(ctx, gate, e);
            o.Registry.PresenceChanged += onPresence;
            try
            {
                await Raw(ctx, gate, ": connected\n\n"); // flush headers immediately so clients see the stream as open (not after the first 15 s ping)
                while (!ctx.RequestAborted.IsCancellationRequested)
                {
                    await Task.Delay(15_000, ctx.RequestAborted); // the contract pins a 15 s ping so proxies don't drop idle streams
                    await Raw(ctx, gate, ": ping\n\n");
                }
            }
            catch (OperationCanceledException) { /* client disconnected — the normal path */ }
            catch (IOException) { /* client socket died mid-write */ }
            finally { o.Registry.PresenceChanged -= onPresence; }
        });

        // ---- Static UI (embedded; the catch-all loses to the more specific /api routes) ----
        var ui = EmbeddedUi.Load(typeof(WebServer).Assembly);
        _app.MapGet("/", () => ui.Serve("index.html"));
        _app.MapGet("/{*file}", (string file) => ui.Serve(file));

        static async Task Raw(HttpContext ctx, SemaphoreSlim gate, string text)
        {
            await gate.WaitAsync();
            try { await ctx.Response.WriteAsync(text); await ctx.Response.Body.FlushAsync(); }
            finally { gate.Release(); }
        }

        static async Task Push(HttpContext ctx, SemaphoreSlim gate, DeviceEvent e)
        {
            try { await Raw(ctx, gate, $"event: presence\ndata: {JsonSerializer.SerializeToElement(e, Json).GetRawText()}\n\n"); }
            catch { /* connection already dead; the keepalive loop's catch winds the handler down */ }
        }
    }
}

/// <summary>The UI files embedded in the binary (<c>IdNet.Server.Web.static.*</c>), served from memory through a
/// catch-all route. A small stand-in for UseStaticFiles: the file set is flat and fixed, and Kestrel's kernel
/// sendfile wants a physical path — so the body is a plain copy. The whole UI is a few dozen KB.</summary>
internal sealed class EmbeddedUi
{
    private static readonly FileExtensionContentTypeProvider Types = new();

    private readonly Dictionary<string, byte[]> _files;

    private EmbeddedUi(Dictionary<string, byte[]> files) { _files = files; }

    public static EmbeddedUi Load(Assembly assembly)
    {
        const string prefix = "IdNet.Server.Web.static.";
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            using var s = assembly.GetManifestResourceStream(name)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            files[name[prefix.Length..]] = ms.ToArray();
        }
        return new EmbeddedUi(files);
    }

    public IResult Serve(string path)
    {
        var file = path.TrimStart('/');
        if (file.Length == 0 || file.Contains('/') || file.Contains('\\') || file.Contains("..")) return Results.NotFound(); // flat layout, no traversal
        if (!_files.TryGetValue(file, out var data)) return Results.NotFound();
        return Results.File(data, Types.TryGetContentType(file, out var ct) ? ct : "application/octet-stream");
    }
}
