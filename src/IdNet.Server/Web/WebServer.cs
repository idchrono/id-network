using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdNet.Core;
using IdNet.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IdNet.Server.Web;

/// <summary>Options for the embedded web control plane. Plain HTTP bound to the given host — the server passes
/// 127.0.0.1, or the exit gateway's overlay IP when the exit node is up (the loopback is kept too, for the
/// ssh -L admin path) — and never anything else.
/// <see cref="Clients"/> is the clients.json admin (plan SPLIT) — "Add device" / "Revoke" live here, not in the
/// CLI; <see cref="Admin"/> is the networks.json admin; <see cref="Updates"/> is the updates.json admin
/// (client-update artifacts — null only in tests that don't wire the store); <see cref="JoinLinks"/> is the
/// one-time join-link store (plan join-links) — the "Add device" response carries a link into it instead of the
/// config, and the public <c>/join/…</c> endpoints redeem from it (null only in tests that don't wire it).
/// <see cref="JoinLinkTtl"/> is null by default = the store's own default (10 minutes); <see cref="ServerAddress"/>
/// is the auto-detected WAN address (plan auto-server-address) stamped into new configs and join links — null in
/// tests that don't wire it, which keeps the request-Host fallback. <see cref="DnsStore"/> / <see cref="DnsCtl"/>
/// are the DNS settings (dns.json) + runtime listener (plan server-controlled-dns) — the <c>/api/dns</c> endpoints
/// read/apply them (null only in tests that don't wire DNS). <see cref="Backups"/> is the in-server backup
/// service (plan container-deploy) — the <c>/api/backups*</c> endpoints manage it and its <c>Completed</c> event
/// feeds the SSE <c>backup</c> event (null only in tests that don't wire it).</summary>
public sealed record WebOptions(string Host, int Port, string Token, INetworkRegistry Registry, INetworkAdmin Admin, IClientAdmin Clients, IUpdateAdmin? Updates = null, JoinLinkStore? JoinLinks = null, TimeSpan? JoinLinkTtl = null, PublicAddress? ServerAddress = null, IdNet.Server.DnsStore? DnsStore = null, IdNet.Server.DnsController? DnsCtl = null, BackupService? Backups = null);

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
            var host = IPAddress.Parse(o.Host);
            k.Listen(host, o.Port);
            if (!host.Equals(IPAddress.Loopback)) k.Listen(IPAddress.Loopback, o.Port); // the host loopback stays reachable (ssh -L admin path)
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
    // No ServerHost field (plan auto-server-address): the address comes from the server's own detection, not the UI.
    // No `dns` field: the server is the DNS authority (plan server-controlled-dns) — old UIs that still send
    // `dns` are ignored by the deserializer, which is the point.
    private sealed record ClientBody(string? Name, bool Stealth);
    // The full DNS settings (plan server-controlled-dns): the UI always submits the complete form, so PUT is a
    // whole-state replace, not a merge. PlainUpstream is optional ("ip" or "ip:port"); null/empty = no plain upstream.
    private sealed record DnsBody(bool Enabled, int Port, bool UseDoh, string? DohUrl, string? PlainUpstream);
    // Partial backup config (plan container-deploy): nulls keep the current values; the service throws
    // ArgumentException out of range, which the endpoint maps to 400.
    private sealed record BackupConfigBody(bool? Enabled, int? IntervalHours, int? Keep, string? Directory);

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
        var ui = EmbeddedUi.Load(typeof(WebServer).Assembly); // the join page and the catch-all static UI both serve from it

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

        // ---- server address (plan auto-server-address) --------------------------------------
        // The WAN host the server stamps into new client configs and join links: pin > http echo > observed UDP
        // source. host absent = nothing detected — the POST falls back to the request's Host header (warned in the UI).
        _app.MapGet("/api/server/address", (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var a = o.ServerAddress;
            return Ok(ctx, new { host = a?.Current, source = a?.Current is null ? "none" : a.Source });
        });

        // ---- devices (live) + clients (configured, plan SPLIT T6) ---------------------------
        _app.MapGet("/api/networks/{id}/devices", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Registry.FindNetwork(id) is null) return Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            return Ok(ctx, new { devices = o.Registry.GetDevices(id) });
        });

        // "Add device": mints the client's node keypair (its identity) server-side, stores the record, and returns
        // a ONE-TIME JOIN LINK (201, plan join-links) — the link is the credential now; the response no longer
        // carries the config, so the device's private key never reaches the admin UI or the clipboard.
        _app.MapPost("/api/networks/{id}/clients", async (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Registry.FindNetwork(id) is null) return Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            if (o.JoinLinks is null) return Err(ctx, "join links are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            var body = await ctx.Request.ReadFromJsonAsync<ClientBody>(Json);
            var name = body?.Name?.Trim() ?? "";
            if (!NetworkInfo.IsSafeLabel(name))
                return Err(ctx, "'name' must be a DNS-safe label: a-z, 0-9 and '-' (1..32 chars, no leading/trailing '-')", StatusCodes.Status400BadRequest);
            // The device dials the server's own WAN address (plan auto-server-address: pin > http > observed);
            // the request's Host header is only the last resort (a tunnel where the Host is a loopback) — the
            // UI shows that case as a warning, and the body field is gone from the API.
            var serverHost = o.ServerAddress?.Current ?? ctx.Request.Host.Host;
            ClientConfig cfg;
            try { cfg = o.Clients.CreateClient(id, name, body!.Stealth, serverHost); }
            catch (KeyNotFoundException e) { return Err(ctx, e.Message, StatusCodes.Status404NotFound); }
            catch (ArgumentException e) { return Err(ctx, e.Message, e.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase) ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest); }
            (string Token, DateTime ExpiresAtUtc) link;
            try { link = o.JoinLinks.Create(cfg, o.JoinLinkTtl); }
            catch (InvalidOperationException e) { return Err(ctx, e.Message, StatusCodes.Status503ServiceUnavailable); }
            var webPort = Uri.TryCreate(BaseUrl, UriKind.Absolute, out var listen) ? listen.Port : o.Port; // resolved listen port (port 0 is real after Start)
            var linkUrl = $"{ctx.Request.Scheme}://{serverHost}:{webPort}/join/{link.Token}";
            return Ok(ctx, new
            {
                client = new { cfg.ClientId, name = cfg.Name ?? name, networkId = cfg.Network },
                joinLink = linkUrl,
                joinExpiresAtUtc = link.ExpiresAtUtc,
            }, StatusCodes.Status201Created);
        });

        // ---- one-time join links (plan join-links; PUBLIC — the URL token IS the credential, Bearer not accepted) ----
        // The page never contains config and viewing it does not consume the link; the redemption endpoint below
        // burns the token atomically. Both are no-store (the token is a bearer credential in the url). Dead links
        // (unknown/expired/used) 404 on the page too — the phone's browser lands on a 404, not a page whose buttons fail.
        _app.MapGet("/join/{token}", (HttpContext ctx, string token) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (o.JoinLinks is null || !o.JoinLinks.IsLive(token)) return Results.NotFound();
            if (ui.TryGet("join.html") is not { } template) return Results.NotFound();
            var page = System.Text.Encoding.UTF8.GetString(template).Replace("{{TOKEN}}", EscapeHtml(token));
            return Results.Content(page, "text/html; charset=utf-8");
        });

        _app.MapGet("/join/{token}/config", (HttpContext ctx, string token) =>
        {
            if (o.JoinLinks is null) return Err(ctx, "join links are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            // Revocation check at redemption: the record must exist and not be revoked (over IClientAdmin — no interface change).
            var (cfg, error) = o.JoinLinks.Redeem(token, (net, cid) => o.Clients.GetClients(net).Any(c => c.ClientId == cid && !c.Revoked));
            if (cfg is null) return Err(ctx, error!, StatusCodes.Status404NotFound); // never logged: the token is the credential
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"idnet-{cfg.Name ?? "device"}.json\"";
            return Results.File(System.Text.Encoding.UTF8.GetBytes(cfg.ToJson()), "application/json");
        });

        static string EscapeHtml(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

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

        // ---- DNS (server-global; plan server-controlled-dns) --------------------------------
        // The server is the mesh's single DNS authority. GET reports the persisted settings + live listener
        // state (served endpoint, counters, DoH errors, warnings); PUT validates, persists, applies at runtime
        // (start/stop/rebind the listener) and pushes the new policy to the served network's members.
        _app.MapGet("/api/dns", (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.DnsStore is not { } store || o.DnsCtl is not { } ctl) return Err(ctx, "dns is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            return Ok(ctx, DnsState(store, ctl));
        });

        _app.MapPut("/api/dns", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.DnsStore is not { } store || o.DnsCtl is not { } ctl) return Err(ctx, "dns is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            var body = await ctx.Request.ReadFromJsonAsync<DnsBody>(Json);
            if (body is null) return Err(ctx, "a JSON body with the dns settings is required", StatusCodes.Status400BadRequest);
            var dohUrl = body.DohUrl?.Trim() ?? "";
            var plain = string.IsNullOrWhiteSpace(body.PlainUpstream) ? null : body.PlainUpstream.Trim();
            if (body.Port is < 1 or > 65535) return Err(ctx, "port must be 1..65535", StatusCodes.Status400BadRequest);
            if (body.UseDoh && (!Uri.TryCreate(dohUrl, UriKind.Absolute, out var dohUri) || dohUri.Scheme != Uri.UriSchemeHttps))
                return Err(ctx, "the DoH url must be an absolute https:// url", StatusCodes.Status400BadRequest);
            try { DnsController.ParsePlainUpstream(plain); }
            catch (ArgumentException e) { return Err(ctx, e.Message, StatusCodes.Status400BadRequest); }

            var s = new DnsSettings(body.Enabled, body.Port, body.UseDoh, dohUrl, plain);
            store.Save(s); // persisted FIRST: a bind failure below must not lose the operator's intent
            var err = ctl.Apply(s);
            if (err is not null)
                return Err(ctx, $"{err} — the settings were saved, the listener is down until the port is fixed", StatusCodes.Status409Conflict);
            // Push the new policy to the served network's members (the endpoint may have moved or switched off).
            if (o.Registry is CoordinationServer cs)
                cs.SendToNetwork(NetworkInfo.DefaultNetworkId, new DnsPolicy { Dns = ctl.EndpointFor(s) });
            return Ok(ctx, DnsState(store, ctl));
        });

        static object DnsState(DnsStore store, DnsController ctl)
        {
            var settings = store.Current;
            var ep = ctl.EndpointFor(settings);
            var warnings = new List<string>();
            if (settings.Enabled && !ctl.Running)
                warnings.Add($"DNS is enabled but the listener is not running: {ctl.LastError ?? "unknown reason"}");
            else if (settings.Enabled && ctl.Running && ep is null)
                warnings.Add("DNS is running but no endpoint is served — no gateway is registered (start the exit node), so members get no mesh DNS");
            return new
            {
                settings,
                endpoint = ep,
                warnings,
                counters = ctl.Counters,
                doh = ctl.Doh,
                lastError = ctl.LastError,
            };
        }

        // ---- backups (server-global; plan container-deploy) ---------------------------------
        // The server snapshots its own data dir on a schedule; this is the whole management surface — configure
        // (enabled / interval / retention), create now, list, download, delete. A backup is a FULL CREDENTIAL
        // DUMP (every network's PSK + all client records): the download is Bearer-gated + no-store.
        _app.MapGet("/api/backups", (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Backups is not { } b) return Err(ctx, "backups are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            return Ok(ctx, new { config = b.Config, running = b.Running, backups = b.List() });
        });

        _app.MapPatch("/api/backups/config", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Backups is not { } b) return Err(ctx, "backups are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            var body = await ctx.Request.ReadFromJsonAsync<BackupConfigBody>(Json);
            if (body is null) return Err(ctx, "a JSON body with the backup settings is required", StatusCodes.Status400BadRequest);
            try { return Ok(ctx, new { config = b.UpdateConfig(body.Enabled, body.IntervalHours, body.Keep, body.Directory) }); }
            catch (ArgumentException e) { return Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        // Create now: blocks until the snapshot is done (201 with the row) or 409 while one is already running
        // (the single-flight gate). Large data dirs take a while — the UI keeps its button disabled for the round trip.
        _app.MapPost("/api/backups", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Backups is not { } b) return Err(ctx, "backups are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            if (b.Running) return Err(ctx, "a backup is already running", StatusCodes.Status409Conflict);
            try { return Ok(ctx, new { backup = await b.CreateAsync(ctx.RequestAborted) }, StatusCodes.Status201Created); }
            catch (InvalidOperationException) { return Err(ctx, "a backup is already running", StatusCodes.Status409Conflict); }
            catch (OperationCanceledException) { throw; } // client went away — ASP.NET handles the abort
        });

        _app.MapGet("/api/backups/{fileName}", (HttpContext ctx, string fileName) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Backups is not { } b) return Err(ctx, "backups are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            if (b.Find(fileName) is not { } info) return Err(ctx, $"unknown backup '{fileName}'", StatusCodes.Status404NotFound);
            ctx.Response.Headers.CacheControl = "no-store"; // a credential dump must never sit in a cache
            // The fileName is server-generated (idnet-backup-<digits>.tar.gz) — safe to quote verbatim.
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{info.FileName}\"";
            return Results.File(
                new FileStream(Path.Combine(b.BackupDirectory, info.FileName), FileMode.Open, FileAccess.Read, FileShare.Read),
                "application/gzip");
        });

        _app.MapDelete("/api/backups/{fileName}", (HttpContext ctx, string fileName) =>
        {
            if (!Authorized(ctx, o.Token)) return Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.Backups is not { } b) return Err(ctx, "backups are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            return b.Delete(fileName) ? Results.NoContent() : Err(ctx, $"unknown backup '{fileName}'", StatusCodes.Status404NotFound);
        });

        // ---- SSE presence stream (bridges INetworkRegistry.PresenceChanged) ---------------
        _app.MapGet("/api/events", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx, o.Token)) { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no"; // reverse proxies must not buffer the stream
            var gate = new SemaphoreSlim(1, 1); // event callbacks and the keepalive loop share this response
            Action<DeviceEvent> onPresence = e => _ = Push(ctx, gate, "presence", e);
            o.Registry.PresenceChanged += onPresence;
            var address = o.ServerAddress; // null in tests that don't wire the detector — no address events then
            Action? onAddress = address is null ? null
                : () => _ = Push(ctx, gate, "address", new { host = address.Current, source = address.Source });
            if (onAddress is not null) address!.Changed += onAddress;
            var backups = o.Backups; // null in tests that don't wire the service — no backup events then
            Action<BackupResult>? onBackup = backups is null ? null
                : r => _ = Push(ctx, gate, "backup", new { status = r.Status, fileName = r.FileName });
            if (onBackup is not null) backups!.Completed += onBackup;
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
            finally
            {
                o.Registry.PresenceChanged -= onPresence;
                if (onAddress is not null) address!.Changed -= onAddress;
                if (onBackup is not null) backups!.Completed -= onBackup;
            }
        });

        // ---- Static UI (embedded; the catch-all loses to the more specific /api and /join routes) ----
        _app.MapGet("/", () => ui.Serve("index.html"));
        _app.MapGet("/{*file}", (string file) => ui.Serve(file));

        static async Task Raw(HttpContext ctx, SemaphoreSlim gate, string text)
        {
            await gate.WaitAsync();
            try { await ctx.Response.WriteAsync(text); await ctx.Response.Body.FlushAsync(); }
            finally { gate.Release(); }
        }

        static async Task Push(HttpContext ctx, SemaphoreSlim gate, string name, object payload)
        {
            try { await Raw(ctx, gate, $"event: {name}\ndata: {JsonSerializer.SerializeToElement(payload, Json).GetRawText()}\n\n"); }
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

    /// <summary>Raw bytes of an embedded file (the join page template is substituted before serving).</summary>
    public byte[]? TryGet(string path)
    {
        var file = path.TrimStart('/');
        if (file.Length == 0 || file.Contains('/') || file.Contains('\\') || file.Contains("..")) return null; // flat layout, no traversal
        return _files.TryGetValue(file, out var data) ? data : null;
    }
}
