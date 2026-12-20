using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using IdNet.Client.App;
using IdNet.Client.Web.Api;
using IdNet.Core.Web; // SecurityHeaders (#279 baseline trio)

namespace IdNet.Client.Web;

/// <summary>Options for the desktop client's embedded web control plane. Plain HTTP bound to the given host —
/// 127.0.0.1 by default (reach it from elsewhere via an SSH tunnel, exactly like the server's admin UI);
/// <c>--web-host 0.0.0.0</c> is an explicit operator choice and the per-run token then matters.
/// <paramref name="CorsOrigins"/> (spec #380) is the explicit cross-origin allowlist for a native admin shell that
/// speaks the same <c>/api/*</c> from another origin (the OpenWrt LuCI view); null/empty = no cross-origin allow.
/// The per-request Bearer check is unchanged — this only widens the browser CORS boundary.</summary>
public sealed record WebOptions(string Host, int Port, string Token, DesktopApp App, IReadOnlyList<string>? CorsOrigins = null);

/// <summary>Minimal ASP.NET Core control plane embedded in the desktop binary — the same pattern (and the same
/// look) as the server's admin UI, but driving the LOCAL tunnel: profile CRUD + one-time config import,
/// connect/disconnect, live state + presence over SSE, and the log tail. Since task 03 (plan android-web-ui-parity) every REST
/// route is served from the OS-neutral registry through <c>AspNetApiAdapter</c>; this class only owns Kestrel, the route table order,
/// the hand-mapped SSE stream, and disposal. Static files are embedded resources, so the single-file deploy stays intact.</summary>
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
        // #279 baseline security headers for EVERY response — ahead of every route, so auth failures and the static
        // catch-all carry them too. The trio's values are shared with the server via SecurityHeaders; no CSP by design.
        _app.Use(async (ctx, next) =>
        {
            foreach (var (name, value) in SecurityHeaders.Trio)
            {
                ctx.Response.Headers[name] = value;
            }

            await next();
        });
        // Spec #380: one small CORS origin allowlist for a native admin shell on another origin (the OpenWrt LuCI
        // view). An allowlisted Origin gets the matching Access-Control-Allow-Origin (+ Vary: Origin) and a preflight
        // OPTIONS answers 204 here — BEFORE the per-request Bearer check, which never sees OPTIONS. A non-allowlisted
        // Origin gets no CORS headers (the browser blocks the read); the Bearer check itself is unchanged.
        if (o.CorsOrigins is { Count: > 0 } origins)
        {
            _app.Use(async (ctx, next) =>
            {
                var origin = ctx.Request.Headers.Origin.ToString();
                if (origin.Length > 0 && origins.Contains(origin, StringComparer.Ordinal))
                {
                    ctx.Response.Headers.AccessControlAllowOrigin = origin;
                    ctx.Response.Headers.Append("Vary", "Origin");
                    ctx.Response.Headers.AccessControlAllowHeaders = "Authorization, Content-Type";
                    ctx.Response.Headers.AccessControlAllowMethods = "GET, POST, PUT, DELETE, OPTIONS";
                    if (HttpMethods.IsOptions(ctx.Request.Method))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                        return;
                    }
                }

                await next();
            });
        }

        // Task 03 (plan android-web-ui-parity): every REST area now lives in the OS-neutral registry; the desktop adapter maps the whole
        // table verbatim, keeping the historical registration order. Only SSE stays hand-mapped here (task 04 decides its Android transport).
        _app.MapApiRoutes(o, ClientApiRegistry.All);
        EventsEndpoint.Map(_app, o);

        // ---- Static UI (embedded; the catch-all loses to the more specific /api routes) ----
        var ui = EmbeddedUi.Load(typeof(ClientWebServer).Assembly, "IdNet.Client.Web.static.");
        _app.MapGet("/", () => ui.Serve("index.html"));
        _app.MapGet("/{*file}", (string file) => ui.Serve(file));
    }
}
