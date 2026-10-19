using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using IdNet.Client.App;

namespace IdNet.Client.Web;

/// <summary>Options for the desktop client's embedded web control plane. Plain HTTP bound to the given host —
/// 127.0.0.1 by default (reach it from elsewhere via an SSH tunnel, exactly like the server's admin UI);
/// <c>--web-host 0.0.0.0</c> is an explicit operator choice and the per-run token then matters.</summary>
public sealed record WebOptions(string Host, int Port, string Token, DesktopApp App);

/// <summary>Minimal ASP.NET Core control plane embedded in the desktop binary — the same pattern (and the same
/// look) as the server's admin UI, but driving the LOCAL tunnel: profile CRUD + one-time config import,
/// connect/disconnect, live state + presence over SSE, and the log tail. The endpoint areas are mapped by dedicated
/// mappers (<c>*Endpoints</c>, one file each); this class only owns Kestrel, the route table order, and disposal.
/// Static files are embedded resources, so the single-file deploy stays intact.</summary>
public sealed class ClientWebServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Microsoft.Extensions.Configuration.ConfigurationManager _config;

    public ClientWebServer(WebOptions o)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders(); // the app owns stderr (journal/log panel); no Kestrel noise
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Parse(o.Host), o.Port));
        // The host never disposes the builder's configuration root, so its appsettings PhysicalFileProvider — and
        // the inotify instance behind it — would linger until a finalizer pass. Test suites spin up dozens of these
        // and exhaust the shared per-user inotify budget; capture and dispose it ourselves (below).
        _config = builder.Configuration;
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
        try { _config.Dispose(); } catch { /* stops the config file providers' watchers — idempotent, best effort */ }
    }

    // ---- route table (order preserved from the original single MapApi) ----------------------

    private void MapApi(WebOptions o)
    {
        TunnelEndpoints.Map(_app, o);
        ProfilesEndpoints.Map(_app, o);
        RoutingEndpoints.Map(_app, o);
        DomainsEndpoints.Map(_app, o); // captured domains (plan exit-node-domain-capture) — reads/clears the live session's registry
        ImportEndpoints.Map(_app, o);
        StatsLogEndpoints.Map(_app, o);
        PeersEndpoints.Map(_app, o);
        PortForwardsEndpoints.Map(_app, o); // port forwards (plan port-forwarding): CRUD for the relay's listen→target rules
        UpdatesEndpoints.Map(_app, o); // client self-update (plan client-auto-update): state mirror + manual apply pipeline
        EventsEndpoint.Map(_app, o);

        // ---- Static UI (embedded; the catch-all loses to the more specific /api routes) ----
        var ui = EmbeddedUi.Load(typeof(ClientWebServer).Assembly, "IdNet.Client.Web.static.");
        _app.MapGet("/", () => ui.Serve("index.html"));
        _app.MapGet("/{*file}", (string file) => ui.Serve(file));
    }
}
