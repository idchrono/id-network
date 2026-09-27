using System.Net;
using Microsoft.AspNetCore.Builder;
using IdNet.Core.Coordination;
using IdNet.Server.Backup;
using IdNet.Server.Dns;
using IdNet.Server.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IdNet.Server.Web;

/// <summary>Options for the embedded web control plane. Plain HTTP bound to the given host — the server passes
/// 127.0.0.1, or the exit gateway's overlay IP when the exit node is up (the loopback is kept too, for the
/// ssh -L admin path) — and never anything else.
/// <see cref="Clients"/> is the clients.json admin (plan SPLIT) — "Add device" / "Revoke" live here, not in the
/// CLI; <see cref="Admin"/> is the networks.json admin; <see cref="JoinLinks"/> is the
/// one-time join-link store (plan join-links) — the "Add device" response carries a link into it instead of the
/// config, and the public <c>/join/…</c> endpoints redeem from it (null only in tests that don't wire it).
/// <see cref="JoinLinkTtl"/> is null by default = the store's own default (10 minutes); <see cref="ServerAddress"/>
/// is the auto-detected WAN address (plan auto-server-address) stamped into new configs and join links — null in
/// tests that don't wire it, which keeps the request-Host fallback. <see cref="DnsStore"/> / <see cref="DnsCtl"/>
/// are the DNS settings (dns.json) + runtime listener (plan server-controlled-dns) — the <c>/api/dns</c> endpoints
/// read/apply them (null only in tests that don't wire DNS). <see cref="Backups"/> is the in-server backup
/// service (plan container-deploy) — the <c>/api/backups*</c> endpoints manage it and its <c>Completed</c> event
/// feeds the SSE <c>backup</c> event (null only in tests that don't wire it). <see cref="DnsBroadcast"/> is the
/// runtime DNS-policy push to members after a settings change — null = no live broadcaster wired (tests).</summary>
public sealed record WebOptions(string Host, int Port, string Token, INetworkRegistry Registry, INetworkAdmin Admin, IClientAdmin Clients, JoinLinkStore? JoinLinks = null, TimeSpan? JoinLinkTtl = null, IServerAddress? ServerAddress = null, DnsStore? DnsStore = null, DnsController? DnsCtl = null, BackupService? Backups = null, IDnsPolicyBroadcaster? DnsBroadcast = null);

/// <summary>Minimal ASP.NET Core control plane embedded in the server binary (plan T3/T4, clients per plan SPLIT
/// T6): static UI + REST + SSE. The endpoint areas are mapped by dedicated mappers (<c>*Endpoints</c>, one file
/// each) coded exclusively against the management contracts (INetworkRegistry / INetworkAdmin / IClientAdmin), so
/// the live server and the data-dir stores can be swapped in without touching them; this class only owns Kestrel,
/// the route table order, and disposal. Static files are embedded resources — the single-binary deploy stays
/// intact. Wire shapes: knowledge-base/web-api-contract.md.</summary>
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
            k.Limits.MaxRequestBodySize = 100L * 1024 * 1024; // reasonable default for admin uploads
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

    // ---- route table (order preserved from the original single MapApi) ----------------------

    private void MapApi(WebOptions o)
    {
        var ui = EmbeddedUi.Load(typeof(WebServer).Assembly); // the join page and the catch-all static UI both serve from it
        NetworksEndpoints.Map(_app, o);
        ServerAddressEndpoint.Map(_app, o);
        ClientsEndpoints.Map(_app, o, ui);
        DnsEndpoints.Map(_app, o);
        BackupsEndpoints.Map(_app, o);
        EventsEndpoint.Map(_app, o);

        // ---- Static UI (embedded; the catch-all loses to the more specific /api and /join routes) ----
        _app.MapGet("/", () => ui.Serve("index.html"));
        _app.MapGet("/{*file}", (string file) => ui.Serve(file));
    }
}
