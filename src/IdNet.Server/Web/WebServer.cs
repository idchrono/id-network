using System.Net;
using Microsoft.AspNetCore.Builder;
using IdNet.Core.Coordination;
using IdNet.Core.Settings; // SettingsStore in WebOptions (plan sqlite-storage-and-server-dashboard task 06)
using IdNet.Server.Backup;
using IdNet.Server.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides; // ForwardedHeadersOptions / ForwardedHeaders enum for --web-trust-proxy (the IPNetwork type itself stays aliased inside ProxyTrust.cs)
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IdNet.Server.Web;

/// <summary>Options for the embedded web control plane. Plain HTTP bound to 127.0.0.1 only — it must never bind a
/// public or mesh interface, so admin access from outside goes through ssh -L (the port is configurable; in tests
/// pass 0 for an ephemeral one).
/// <see cref="Clients"/> is the clients.json admin (plan SPLIT) — "Add device" / "Revoke" live here, not in the
/// CLI; <see cref="JoinLinks"/> is the
/// one-time join-link store (plan join-links) — the "Add device" response carries a link into it instead of the
/// config, and the public <c>/join/…</c> endpoints redeem from it (null only in tests that don't wire it).
/// <see cref="JoinLinkTtl"/> is null by default = the store's own default (10 minutes); <see cref="ServerAddress"/>
/// is the auto-detected WAN address (plan auto-server-address) stamped into new configs and join links — null in
/// tests that don't wire it, which keeps the request-Host fallback. <see cref="Backups"/> is the in-server backup
/// service (plan container-deploy) — the <c>/api/backups*</c> endpoints manage it and its <c>Completed</c> event
/// feeds the SSE <c>backup</c> event (null only in tests that don't wire it). The download trio (plan client-auto-update):
/// <see cref="DownloadsEnabled"/> says whether the public /downloads endpoint is on, <see cref="DownloadsDir"/> where its
/// artifacts live, and <see cref="DownloadsPublisher"/> the
/// release-publishing kernel behind the write routes (PUT artifact / POST publish / DELETE version, plan
/// release-upload-web-ui) — null until Program.cs wires it, which answers those routes 503 (all null/false in tests
/// that don't wire it). <see cref="DownloadsState"/> (plan release-upload-web-ui task 03) is the mutable catalog
/// holder Program.cs resolves ONCE and shares with the public endpoint and the announcement, so this card can never
/// disagree about versions — the GET card reads its <c>Current</c> per request (a publish appears without a restart)
/// and the SSE stream bridges its <c>Changed</c> to a <c>downloads</c> event (null in tests that don't wire it). <see cref="ServerNode"/> is the embedded server node's state holder (plan server-embedded-exit-node
/// step 2.3) rendered by /api/server/mesh as the server's one merged node view — null in tests that don't wire it,
/// which reports the node disabled. <see cref="Proxy"/> is the SOCKS5 proxy on the mesh IP (plan server-socks5-proxy)
/// managed by <c>/api/proxy</c> — null in tests that don't wire it, which answers those routes 503. <see cref="Security"/>
/// is the web-admin 2FA service (plan server-web-2fa-totp): it backs /api/auth/* plus the central session gate guarding
/// every other /api route while TOTP is enabled — null in tests that don't wire it, keeping today's bare-token behavior.
/// <see cref="TrustProxy"/> is the parsed <c>--web-trust-proxy</c> list (plan admin-public-exposure-hardening task 04):
/// when set, forwarded-headers processing (X-Forwarded-For + X-Proto trusted ONLY from those peers) runs before every
/// route on both hosts; null registers no such middleware — byte-for-byte the pre-feature behavior. <see cref="Settings"/> is the shared
/// <c>&lt;data&gt;/settings.json</c> store (plan sqlite-storage-and-server-dashboard task 06) that PUT /api/logs/level persists through —
/// null in tests that don't wire it, where the level still applies live but nothing is persisted. <see cref="Dashboard"/> is the ONE
/// combined handle for GET /api/dashboard (plan sqlite-storage-and-server-dashboard task 09) — monthly traffic + host-sample stores plus the
/// data dir for the live disk path; null in tests that don't wire it, where the endpoint answers with empty rows and no host block.
/// <see cref="DownloadsSource"/> is the server's public update source (plan client-update-sources #38, task 08) behind
/// GET/PUT /api/downloads/source — Program.cs builds it only when downloads are on, so null answers those routes 503.</summary>
public sealed record WebOptions(int Port, string Token, INetworkRegistry Registry, IClientAdmin Clients, JoinLinkStore? JoinLinks = null, TimeSpan? JoinLinkTtl = null, IServerAddress? ServerAddress = null, BackupService? Backups = null, bool DownloadsEnabled = false, string? DownloadsDir = null, ReleasePublisher? DownloadsPublisher = null, IdNet.Server.Web.DownloadsState? DownloadsState = null, ServerNodeState? ServerNode = null, IdNet.Server.Proxy.ProxyService? Proxy = null, SecurityService? Security = null, ProxyTrust? TrustProxy = null, SettingsStore? Settings = null, DashboardSources? Dashboard = null, PublicDownloadsSource? DownloadsSource = null);

/// <summary>Minimal ASP.NET Core control plane embedded in the server binary (plan T3/T4, clients per plan SPLIT
/// T6): static UI + REST + SSE. The endpoint areas are mapped by dedicated mappers (<c>*Endpoints</c>, one file
/// each) coded exclusively against the management contracts (INetworkRegistry / IClientAdmin), so
/// the live server and the data-dir stores can be swapped in without touching them; this class only owns Kestrel,
/// the route table order, and disposal. Static files are embedded resources — the single-binary deploy stays
/// intact. Wire shapes: knowledge-base/server/web-api-contract.md.</summary>
public sealed class WebServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly WebOptions _options;
    private readonly EmbeddedUi _ui; // loaded once — the loopback host and any mesh host serve statics from the same reader

    // Mesh listener (plan server-mesh-web-ui task 03): a SECOND Kestrel host bound to the server node's overlay IP, mapping the
    // identical route table with the SAME token. A runtime `_app.Urls.Add` after Start is rejected by ASP.NET Core 10
    // ("IServerAddressesFeature.Addresses cannot be modified after the server has started." — proven by MeshWebApiTests), so a
    // dedicated host reusing MapRoutes is the supported way to widen the bind without touching the loopback listener. All three
    // fields move under one gate; every endpoint mapper subscribes per-request only, so two hosts over shared options never double-wire state.
    private readonly object _meshGate = new();
    private WebApplication? _meshApp;
    private IPAddress? _meshIp;
    private int? _meshPort; // the RESOLVED port of the running mesh listener (port 0 → ephemeral), null while down

    private int _disposed; // 0/1 via Interlocked — StartMeshListener after DisposeAsync is a bug, not a silent no-op

    public WebServer(WebOptions o)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders(); // the CLI owns the console; no Kestrel noise interleaving [diag] lines
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, o.Port); // loopback only — never a public or mesh interface (ssh -L is the outside path)
            k.Limits.MaxRequestBodySize = 100L * 1024 * 1024; // reasonable default for admin uploads
        });
        _app = builder.Build();

        _options = o;
        _ui = EmbeddedUi.Load(typeof(WebServer).Assembly); // the join page and the catch-all static UI both serve from it
        MapRoutes(_app);
    }

    public void Start() => _app.Start();

    /// <summary>Resolved listen URL (also resolves an ephemeral port 0 — meaningful after <see cref="Start"/>).</summary>
    public string BaseUrl => _app.Urls.FirstOrDefault() ?? "http://127.0.0.1:0";

    /// <summary>The loopback host's live route table — read by the route-enumeration guard test to prove every mapped
    /// /api/* route sits behind the central session gate (plan server-web-2fa-totp task 03).</summary>
    internal EndpointDataSource Routes => _app.Services.GetRequiredService<EndpointDataSource>();

    // ---- mesh listener (plan server-mesh-web-ui task 03) --------------------------------------

    /// <summary>The resolved URL of the running mesh host, or null while it is down — tests hit this when bound with port 0.</summary>
    public string? MeshUrl { get { lock (_meshGate) { return _meshApp?.Urls.FirstOrDefault(); } } }

    /// <summary>Raised after the mesh listener came up, moved to a new endpoint, or went down (stop, dispose, or a failed rebind
    /// that left it down) — never for an idempotent same-endpoint call or a stop with nothing bound. Raised outside the gate, so a
    /// handler may read <see cref="MeshUrl"/> (Program.cs re-announces the mesh downloads root through it, issue #40).</summary>
    public event Action? MeshListenerChanged;

    /// <summary>Binds (or rebinds) the second Kestrel host on an explicit overlay address. Idempotent: calling it again with the
    /// same ip+port is a no-op; a different one stops the previous bind first, so at most ONE mesh listener ever exists and every
    /// transition releases what it replaced (rebind = stop-then-start under the gate). The loopback host is untouched. Throws on a
    /// wildcard address — binding "any" would put the admin UI on public interfaces, which this server must never do.</summary>
    public void StartMeshListener(IPAddress ip, int port)
    {
        ArgumentNullException.ThrowIfNull(ip);
        if (IPAddress.Equals(ip, IPAddress.Any) || IPAddress.Equals(ip, IPAddress.IPv6Any))
        {
            throw new ArgumentException("the mesh listener must bind an explicit overlay address — wildcard binds are forbidden", nameof(ip));
        }

        var changed = false;
        try
        {
            lock (_meshGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(WebServer), "cannot start the mesh listener on a disposed web server");
                }

                if (_meshApp is not null && _meshPort == port && IPAddress.Equals(_meshIp, ip))
                {
                    return; // idempotent rebind — same address already serving
                }

                changed = DisposeMeshLocked(); // stop-then-start: rebinding to an identical endpoint must never race the old bind for it
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
                builder.Logging.ClearProviders(); // same rule as loopback: no Kestrel noise on the CLI console
                builder.WebHost.ConfigureKestrel(k => k.Listen(ip, port)); // explicit overlay address only — never Loopback (that host exists), never Any
                var app = builder.Build();
                MapRoutes(app); // identical route table + token: full parity with loopback by construction
                try
                {
                    app.Start(); // resolves an ephemeral port 0 into the real one before we publish it below
                }
                catch
                {
                    DisposeMeshCore(app); // a failed bind must not leak its host — previous listener already stopped above, so mesh is simply down
                    throw;
                }

                _meshApp = app;
                _meshIp = ip;
                _meshPort = ResolveBoundPort(app.Urls.FirstOrDefault(), fallback: port);
                changed = true;
            }
        }
        finally
        {
            if (changed)
            {
                MeshListenerChanged?.Invoke(); // outside the gate — also when a failed rebind took the previous listener down
            }
        }
    }

    /// <summary>Stops and releases the mesh listener (idempotent — a no-op when nothing is bound). The loopback host keeps serving.</summary>
    public void StopMeshListener()
    {
        bool changed;
        lock (_meshGate)
        {
            changed = DisposeMeshLocked();
        }

        if (changed)
        {
            MeshListenerChanged?.Invoke();
        }
    }

    /// <summary>The port the mesh listener actually serves on (resolved for an ephemeral bind), null while down — what /api/server/mesh reports.</summary>
    internal int? MeshPortSnapshot
    {
        get
        {
            lock (_meshGate)
            {
                return _meshApp is null ? null : _meshPort;
            }
        }
    }

    /// <summary>Closes the current mesh host and clears its fields; true when one was up. Caller holds <see cref="_meshGate"/>.</summary>
    private bool DisposeMeshLocked()
    {
        var app = _meshApp;
        if (app is not null)
        {
            DisposeMeshCore(app); // best-effort close under the gate — StopAsync's 3 s grace bounds how long a rebind can block, and only Program.cs drives this path
        }

        _meshApp = null;
        _meshIp = null;
        _meshPort = null;
        return app is not null;
    }

    private static void DisposeMeshCore(WebApplication app)
    {
        try { app.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); } catch { /* closing on the way down */ }
        try { app.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ }
    }

    /// <summary>The port of a resolved Kestrel URL ("http://100.64.x.y:port"), falling back to the requested one when unparseable.</summary>
    private static int? ResolveBoundPort(string? url, int fallback) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Port > 0 ? u.Port : (fallback != 0 ? fallback : null);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            bool meshWasUp;
            lock (_meshGate)
            {
                meshWasUp = DisposeMeshLocked(); // mesh host down first — the overlay stops answering before loopback goes away
            }

            if (meshWasUp)
            {
                MeshListenerChanged?.Invoke();
            }

            try { await _app.StopAsync(TimeSpan.FromSeconds(3)); } catch { /* shutting down anyway */ }
            await _app.DisposeAsync();
        }
    }

    // ---- route table (order preserved from the original single MapApi) ----------------------

    /// <summary>Maps every endpoint area onto one host — called for the loopback app at construction and again for each mesh host, so both serve byte-identical routes behind the same token.</summary>
    private void MapRoutes(WebApplication app)
    {
        var o = _options;
        if (o.TrustProxy is { } trust) // --web-trust-proxy (plan admin-public-exposure-hardening task 04): forwarded-headers processing must precede EVERYTHING on this host — including the session gate below — so RemoteAddress() and scheme-sensitive join links see normalized values. Unset ⇒ nothing registered, today's behavior exactly.
        {
            var fwd = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
            fwd.KnownProxies.Clear();     // the stock defaults trust loopback + RFC1918 — here ONLY the operator's list may rewrite a peer
            fwd.KnownIPNetworks.Clear();
            foreach (var p in trust.KnownProxies)
            {
                fwd.KnownProxies.Add(p);
            }

            foreach (var n in trust.KnownNetworks)
            {
                fwd.KnownIPNetworks.Add(n);
            }

            app.UseForwardedHeaders(fwd);
        }

        AuthEndpoints.UseSessionGate(app, o); // CENTRAL session gate (plan server-web-2fa-totp task 03) — installed before every mapping so all routes on this host inherit it; inert while TOTP is off
        ServerAddressEndpoint.Map(app, o);
        ClientsEndpoints.Map(app, o, _ui);
        BackupsEndpoints.Map(app, o);
        ProxyEndpoints.Map(app, o); // GET/PUT /api/proxy — the SOCKS5 proxy on the mesh IP (plan server-socks5-proxy)
        LogsEndpoints.Map(app, o); // GET /api/logs — day files + live ring for the admin UI (plan file-logging-incident-analysis task 04)
        DownloadsEndpoints.Map(app, o);
        EventsEndpoint.Map(app, o);
        MeshStatusEndpoint.Map(app, o, () => MeshPortSnapshot); // { state, overlayIp?, port?, reason? } from the ServerNodeState holder + this host's live mesh bind
        DashboardEndpoint.Map(app, o); // GET /api/dashboard — host vitals + per-device monthly traffic for the SPA dashboard (plan sqlite-storage-and-server-dashboard task 09)
        AuthEndpoints.Map(app, o); // GET /api/auth/status + POST /api/auth/login — the only API routes outside the gate (plan server-web-2fa-totp)
        PublicDownloadsEndpoints.Map(app, o, _ui); // GET /downloads/, /downloads/manifest.json, /downloads/{version}/{file} — public, outside the /api session gate (issue #40); unmapped while downloads are off

        // ---- Static UI (embedded; the catch-all loses to the more specific /api and /join routes) ----
        app.MapGet("/", () => _ui.Serve("index.html"));
        app.MapGet("/{*file}", (string file) => _ui.Serve(file));
    }
}
