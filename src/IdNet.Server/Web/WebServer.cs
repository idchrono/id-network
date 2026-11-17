using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using IdNet.Core.Coordination;
using IdNet.Core.Settings; // SettingsStore in WebOptions (plan sqlite-storage-and-server-dashboard task 06)
using IdNet.Server.Backup;
using IdNet.Server.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IdNet.Server.Web;

/// <summary>Options for the embedded web control plane. Plain HTTP on a configurable bind address — 127.0.0.1 by
/// default (the safe posture: outside access normally goes through ssh -L); since #236 the bind is the
/// <c>webHost</c> setting (Web UI card, applied at the next start), and widening it is an explicit operator choice.
/// The server node's overlay listener is added
/// separately by <see cref="WebServer.StartMeshListener"/> (never a public interface, never a wildcard). The port is
/// configurable; in tests pass 0 for an ephemeral one.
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
/// <see cref="TrustProxy"/> is the LIVE forwarded-headers trust (plan admin-public-exposure-hardening task 04; mutable
/// snapshot since spec #236 task 02): when set, the per-request X-Forwarded-For / X-Proto check (trusted peers only) runs
/// before every route on both hosts and follows <c>PUT /api/settings/trust-proxy</c> on the next request; null registers
/// no such middleware — byte-for-byte the pre-feature behavior. <see cref="Settings"/> is the shared
/// <c>&lt;data&gt;/settings.json</c> store (plan sqlite-storage-and-server-dashboard task 06) that PUT /api/logs/level persists through —
/// null in tests that don't wire it, where the level still applies live but nothing is persisted. <see cref="Dashboard"/> is the ONE
/// combined handle for GET /api/dashboard (plan sqlite-storage-and-server-dashboard task 09) — monthly traffic + host-sample stores plus the
/// data dir for the live disk path; null in tests that don't wire it, where the endpoint answers with empty rows and no host block.
/// <see cref="DownloadsSource"/> is the server's public update source (plan client-update-sources #38, task 08) behind
/// GET/PUT /api/downloads/source — Program.cs builds it only when downloads are on, so null answers those routes 503.
/// <see cref="Downloads"/> (spec #236 task 02) is the LIVE downloads runtime — enabled, dir, holder, publisher, sign key,
/// announcement source, all switchable through <c>GET/PUT /api/downloads/config</c>; when present every downloads endpoint
/// reads it per request and the four boot-snapshot fields above are only the legacy fallback for test hosts without a
/// runtime. <see cref="SetPublicIp"/> applies a runtime public-IP pin to the concrete
/// <see cref="IdNet.Server.Net.PublicAddress"/> behind <see cref="ServerAddress"/> (spec #236 —
/// <c>PUT /api/settings/public-ip</c>); null in tests that don't wire the detector, where the route answers 503.
/// <see cref="ServerNodeId"/> resolves the embedded server node's node id (its identity loads asynchronously) — the clients
/// area refuses to rotate it (#197); null in tests that do not care, and the name guard still applies.
/// <see cref="UpdateSignPublicKey"/> supplies the hex update-signing public key stamped into redeemed join-configs (spec #210);
/// null = the field stays absent (downloads off / no key). <see cref="Tls"/> is the built-in Let's Encrypt service (spec #233)
/// behind <c>/api/tls</c> and the SSE <c>tls</c> event — Program.cs constructs it whenever the web ui is up (the card must be
/// able to enable TLS on a server booted with no flag) and starts it only when the resolved config asks for it; null in tests
/// that don't wire it, where the routes answer 503. <see cref="TlsPinned"/> carries the deploy-pinned domain + email when
/// <c>--tls-domain</c> / <c>IDNET_TLS_DOMAIN</c> set them: the card then renders read-only and PUT answers 400; null when TLS
/// is edited from the ui (the common case).</summary>
public sealed record WebOptions(int Port, string Token, INetworkRegistry Registry, IClientAdmin Clients, JoinLinkStore? JoinLinks = null, TimeSpan? JoinLinkTtl = null, IServerAddress? ServerAddress = null, BackupService? Backups = null, bool DownloadsEnabled = false, string? DownloadsDir = null, ReleasePublisher? DownloadsPublisher = null, IdNet.Server.Web.DownloadsState? DownloadsState = null, ServerNodeState? ServerNode = null, IdNet.Server.Proxy.ProxyService? Proxy = null, SecurityService? Security = null, ProxyTrustState? TrustProxy = null, SettingsStore? Settings = null, DashboardSources? Dashboard = null, PublicDownloadsSource? DownloadsSource = null, Func<string?>? ServerNodeId = null, Func<string?>? UpdateSignPublicKey = null, DownloadsRuntime? Downloads = null, Action<string?>? SetPublicIp = null, IdNet.Server.Tls.TlsService? Tls = null, TlsPinConfig? TlsPinned = null)
{
    /// <summary>Bind address of the PRIMARY admin listener (default <c>127.0.0.1</c>). Read at startup from
    /// <c>settings.json</c>'s <c>webHost</c> key (spec #236 — the flag/env is gone, the Web UI bind card writes it);
    /// a wildcard makes the primary listener cover the mesh endpoint too, so <see cref="WebServer.StartMeshListener"/>
    /// records it instead of opening a conflicting second host. PUT does NOT rebind — the card reports
    /// <c>restartRequired</c> until the next start. Tests leave it loopback, which keeps every existing test on the
    /// safe, unprivileged bind.</summary>
    public IPAddress Host { get; init; } = IPAddress.Loopback;
}

/// <summary>The built-in TLS config pinned at deploy time (spec #233): present only when <c>--tls-domain</c> /
/// <c>IDNET_TLS_DOMAIN</c> named the domain, in which case that value — not settings.json — is what the service runs with,
/// so <c>GET /api/tls</c> renders the pinned pair and reports <c>pinnedByFlag</c> (the card read-only), and PUT is refused.
/// The pair is what the card must still SHOW while pinned: a bind failure leaves the service in an error state that
/// carries no domain, and an operator debugging it needs to see which domain the flag pinned.</summary>
public sealed record TlsPinConfig(string Domain, string? Email);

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
    private readonly EmbeddedUi _ui; // loaded once — the primary host and any mesh host serve statics from the same reader
    private readonly IPAddress _bindHost; // the primary listener's configured address (WebOptions.Host, loopback by default)

    // Mesh listener (plan server-mesh-web-ui task 03): a SECOND Kestrel host bound to the server node's overlay IP, mapping the
    // identical route table with the SAME token. A runtime `_app.Urls.Add` after Start is rejected by ASP.NET Core 10
    // ("IServerAddressesFeature.Addresses cannot be modified after the server has started." — proven by MeshWebApiTests), so a
    // dedicated host reusing MapRoutes is the supported way to widen the bind without touching the primary listener. All three
    // fields move under one gate; every endpoint mapper subscribes per-request only, so two hosts over shared options never double-wire state.
    // When the PRIMARY bind already serves the endpoint (a wildcard address, or the same explicit address on the same port) there
    // is no second host: a second socket on one endpoint would fight for the port. The endpoint is then only RECORDED
    // (_meshCoveredByMain), so MeshUrl, /api/server/mesh and the downloads mesh root keep the same shape.
    private readonly object _meshGate = new();
    private WebApplication? _meshApp;
    private IPAddress? _meshIp;
    private int? _meshPort; // the RESOLVED port of the running mesh listener (port 0 → ephemeral), null while down
    private bool _meshCoveredByMain; // the primary listener already serves _meshIp:_meshPort — no second host exists

    private int _disposed; // 0/1 via Interlocked — StartMeshListener after DisposeAsync is a bug, not a silent no-op

    public WebServer(WebOptions o)
    {
        _bindHost = o.Host;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders(); // the CLI owns the console; no Kestrel noise interleaving [diag] lines
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(o.Host, o.Port); // the configured address — loopback by default; only the saved webHost setting moves it (#236)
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

    /// <summary>The primary host's live route table — read by the route-enumeration guard test to prove every mapped
    /// /api/* route sits behind the central session gate (plan server-web-2fa-totp task 03).</summary>
    internal EndpointDataSource Routes => _app.Services.GetRequiredService<EndpointDataSource>();

    // ---- mesh listener (plan server-mesh-web-ui task 03) --------------------------------------

    /// <summary>The resolved URL of the mesh endpoint while it is served, null while it is down — tests hit this when bound
    /// with port 0. A primary-covered endpoint (wildcard / same address) is synthesized from the recorded address and the
    /// primary listener's resolved port: no second socket exists, but clients must see the same URL as before.</summary>
    public string? MeshUrl
    {
        get
        {
            lock (_meshGate)
            {
                if (_meshApp is not null)
                {
                    return _meshApp.Urls.FirstOrDefault();
                }

                return _meshCoveredByMain && _meshIp is { } ip && _meshPort is { } port ? EndpointUrl(ip, port) : null;
            }
        }
    }

    /// <summary>Raised after the mesh listener came up, moved to a new endpoint, or went down (stop, dispose, or a failed rebind
    /// that left it down) — never for an idempotent same-endpoint call or a stop with nothing bound. Raised outside the gate, so a
    /// handler may read <see cref="MeshUrl"/> (Program.cs re-announces the mesh downloads root through it, issue #40).</summary>
    public event Action? MeshListenerChanged;

    /// <summary>Binds (or rebinds) the mesh admin endpoint on an explicit overlay address. Idempotent: same ip+port is a no-op;
    /// a different one stops the previous bind first (rebind = stop-then-start under the gate). The primary host is untouched.
    /// When the primary bind already serves the endpoint — a wildcard address, or exactly this address on the primary port —
    /// no second Kestrel is started (two sockets on one endpoint would fight for the port): the endpoint is recorded and the
    /// change raised like a bind, because MeshUrl, /api/server/mesh and the downloads mesh root must not care which socket
    /// answers. Throws on a wildcard address — a mesh bind of "any" would put the admin UI on public interfaces.</summary>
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

                if (_meshIp is not null && IPAddress.Equals(_meshIp, ip) && (port == 0 || _meshPort == port))
                {
                    return; // idempotent rebind — same endpoint already recorded or serving
                }

                changed = DisposeMeshLocked(); // stop-then-start: rebinding to an identical endpoint must never race the old bind for it
                if (MainCovers(ip, port, out var mainPort))
                {
                    _meshIp = ip;
                    _meshPort = mainPort;
                    _meshCoveredByMain = true;
                    changed = true;
                }
                else
                {
                    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
                    builder.Logging.ClearProviders(); // same rule as the primary host: no Kestrel noise on the CLI console
                    builder.WebHost.ConfigureKestrel(k => k.Listen(ip, port)); // explicit overlay address only — never Loopback (that host exists), never Any
                    var app = builder.Build();
                    MapRoutes(app); // identical route table + token: full parity with the primary host by construction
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
                    _meshCoveredByMain = false;
                    changed = true;
                }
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

    /// <summary>True when the primary listener already answers <paramref name="ip"/>:<paramref name="port"/>: its bind is a
    /// wildcard, or exactly that address, and the port is the primary one (0 = "whatever the primary bound"). Caller holds the
    /// gate; the primary host is started by then, so its resolved URL carries the port. <paramref name="mainPort"/> is that port.</summary>
    private bool MainCovers(IPAddress ip, int port, out int? mainPort)
    {
        mainPort = ResolveBoundPort(_app.Urls.FirstOrDefault(), fallback: 0);
        if (mainPort is null)
        {
            return false;
        }

        if (port != 0 && port != mainPort.Value)
        {
            return false;
        }

        return _bindHost.Equals(IPAddress.Any) || _bindHost.Equals(IPAddress.IPv6Any) || _bindHost.Equals(ip);
    }

    /// <summary>Stops and releases the mesh endpoint (idempotent — a no-op when nothing is served). When the primary bind covered
    /// it, only the record is dropped and the primary host keeps answering that address; otherwise the dedicated host is closed.
    /// The primary host is untouched in both cases.</summary>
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

    /// <summary>The port the mesh endpoint actually serves on (resolved for an ephemeral bind, or the primary port when the
    /// primary bind covers it), null while down — what /api/server/mesh reports.</summary>
    internal int? MeshPortSnapshot
    {
        get
        {
            lock (_meshGate)
            {
                if (_meshApp is not null)
                {
                    return _meshPort;
                }

                return _meshCoveredByMain ? _meshPort : null;
            }
        }
    }

    /// <summary>Closes the current mesh host (or drops a primary-covered record) and clears the fields; true when one was being
    /// served. Caller holds <see cref="_meshGate"/>.</summary>
    private bool DisposeMeshLocked()
    {
        var app = _meshApp;
        if (app is not null)
        {
            DisposeMeshCore(app); // best-effort close under the gate — StopAsync's 3 s grace bounds how long a rebind can block, and only Program.cs drives this path
        }

        var wasServing = app is not null || _meshCoveredByMain;
        _meshApp = null;
        _meshIp = null;
        _meshPort = null;
        _meshCoveredByMain = false;
        return wasServing;
    }

    private static void DisposeMeshCore(WebApplication app)
    {
        try { app.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); } catch { /* closing on the way down */ }
        try { app.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ }
    }

    /// <summary>The port of a resolved Kestrel URL ("http://100.64.x.y:port"), falling back to the requested one when unparseable.</summary>
    private static int? ResolveBoundPort(string? url, int fallback) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Port > 0 ? u.Port : (fallback != 0 ? fallback : null);

    /// <summary>The URL of a recorded mesh endpoint the primary listener serves (IPv6 hosts bracketed).</summary>
    private static string EndpointUrl(IPAddress ip, int port) =>
        ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"http://[{ip}]:{port}" : $"http://{ip}:{port}";

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            bool meshWasUp;
            lock (_meshGate)
            {
                meshWasUp = DisposeMeshLocked(); // mesh host down first — the overlay stops answering before the primary host goes away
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

    /// <summary>Maps the admin route table onto ANOTHER Kestrel host — the built-in TLS host uses this (spec #233, wired
    /// in Program.cs): <c>https://&lt;domain&gt;/</c>, <c>/join/</c> and <c>/downloads/</c> are then the same control
    /// plane as loopback — full route + token parity by construction, like the mesh hosts.</summary>
    public void MapAdminRoutes(WebApplication app) => MapRoutes(app);

    /// <summary>Maps every endpoint area onto one host — called for the primary app at construction, for each mesh host, and for the public TLS host (spec #233), so all serve byte-identical routes behind the same token.</summary>
    private void MapRoutes(WebApplication app)
    {
        var o = _options;
        if (o.TrustProxy is { } trust) // forwarded-headers trust (plan admin-public-exposure-hardening task 04; LIVE list since spec #236): the check must precede EVERYTHING on this host — including the session gate below — so RemoteAddress() and scheme-sensitive join links see normalized values. The snapshot is read per request (Kestrel's own middleware freezes KnownProxies at construction), which is what makes a settings change effective on the NEXT request without a restart. State absent ⇒ nothing registered, today's behavior exactly.
        {
            app.Use(async (ctx, next) =>
            {
                trust.ApplyForwardedHeaders(ctx);
                await next();
            });
        }

        AuthEndpoints.UseSessionGate(app, o); // CENTRAL session gate (plan server-web-2fa-totp task 03) — installed before every mapping so all routes on this host inherit it; inert while TOTP is off
        ServerAddressEndpoint.Map(app, o);
        ClientsEndpoints.Map(app, o, _ui);
        BackupsEndpoints.Map(app, o);
        ProxyEndpoints.Map(app, o); // GET/PUT /api/proxy — the SOCKS5 proxy on the mesh IP (plan server-socks5-proxy)
        LogsEndpoints.Map(app, o); // GET /api/logs — day files + live ring for the admin UI (plan file-logging-incident-analysis task 04)
        SettingsEndpoints.Map(app, o); // GET/PUT /api/settings/bind|trust-proxy|public-ip — the Web-UI settings cards (spec #236)
        DownloadsEndpoints.Map(app, o);
        TlsEndpoints.Map(app, o); // GET/PUT /api/tls + POST /api/tls/renew — the built-in Let's Encrypt card (spec #233)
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
