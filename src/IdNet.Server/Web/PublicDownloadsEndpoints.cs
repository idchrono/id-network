using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The public download surface (plan client-auto-update; moved onto the web host by issue #40): a browsable index at
/// <c>/downloads/</c>, <c>manifest.json</c> and versioned artifacts under <c>/downloads/{version}/{file}</c>, served straight from
/// <see cref="WebOptions.DownloadsDir"/> with path-traversal guards. Mapped by <see cref="WebServer"/> on the loopback host AND the
/// mesh listener, so a reverse proxy in front of the web port serves it too. No auth — the artifacts are public by design (integrity
/// comes from the hashes on the authenticated control channel, not TLS), and the 2FA session gate never applies: it gates only
/// <c>/api/*</c> (<see cref="AuthEndpoints.IsGatedPath"/>). Mapped only when downloads are on and a dir is set; otherwise these paths
/// fall into the SPA catch-all (404). manifest.json and the artifacts are read from disk per request, so a publish is public without a restart.</summary>
internal static class PublicDownloadsEndpoints
{
    public static void Map(WebApplication app, WebOptions o, EmbeddedUi ui)
    {
        if (!o.DownloadsEnabled || string.IsNullOrEmpty(o.DownloadsDir))
        {
            return; // off — /downloads/* stays unmapped and the catch-all answers 404
        }

        var dir = Path.GetFullPath(o.DownloadsDir); // every served byte must stay inside it
        var indexTemplate = ui.TryGet("downloads.html"); // embedded like the admin UI — the single-binary deploy stays intact
        var unixInstaller = ui.TryGetInstaller("install.sh"); // spec #215: the rendered one-command installers
        var windowsInstaller = ui.TryGetInstaller("install.ps1");
        var serverInstaller = ui.TryGetInstaller("install-server.sh"); // spec #234: the server bootstrap

        app.MapGet("/downloads/", () => RenderIndex(indexTemplate));
        app.MapGet("/downloads/manifest.json", () => ServeFromDisk(dir, "application/json; charset=utf-8", "manifest.json"));
        app.MapGet("/downloads/install.sh", (HttpContext ctx) => ServeInstaller(ctx, unixInstaller, o, InstallerScripts.RenderUnix));
        app.MapGet("/downloads/install.ps1", (HttpContext ctx) => ServeInstaller(ctx, windowsInstaller, o, InstallerScripts.RenderWindows));
        app.MapGet("/downloads/install-server.sh", (HttpContext ctx) => ServeInstaller(ctx, serverInstaller, o, InstallerScripts.RenderServer));
        app.MapGet("/downloads/{version}/{file}", (string version, string file) => ServeFromDisk(dir, "application/octet-stream", version, file));
    }

    /// <summary>Serves a rendered install bootstrap (specs #215, #234): <c>?base=</c> must be an absolute https downloads root
    /// (400 otherwise), the current catalog's per-platform offers are baked in by <paramref name="render"/>, and the reply is
    /// uncacheable text so a re-fetched command always installs the current release. The page only shows these commands over
    /// https; the base itself is validated here because the server may see an <c>http</c> request scheme behind a proxy that
    /// does not forward headers (the page's <c>location.origin</c> is authoritative).</summary>
    private static IResult ServeInstaller(HttpContext ctx, byte[]? template, WebOptions o, Func<string, string, DownloadsCatalog, string> render)
    {
        if (template is null)
        {
            return Results.NotFound(); // cannot happen — all templates ship in the binary
        }

        if (!InstallerScripts.TryNormalizeBase(ctx.Request.Query["base"].ToString(), out var baseUrl))
        {
            return Results.BadRequest(new { error = "base must be an absolute https downloads root (no userinfo, query or fragment)" });
        }

        var catalog = o.DownloadsState?.Current ?? DownloadsCatalog.Load(o.DownloadsDir ?? "");
        var rendered = render(System.Text.Encoding.UTF8.GetString(template), baseUrl, catalog);
        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Text(rendered, "text/plain; charset=utf-8");
    }

    /// <summary>The browsable index: the embedded single-file shell, served verbatim — version data is fetched by the page itself from /downloads/manifest.json.</summary>
    private static IResult RenderIndex(byte[]? indexTemplate)
    {
        if (indexTemplate is null)
        {
            return Results.NotFound(); // cannot happen — downloads.html ships in the binary; symmetry with the join page
        }

        var html = Encoding.UTF8.GetString(indexTemplate);
        return Results.Content(html, "text/html; charset=utf-8");
    }

    /// <summary>Serves bytes straight from disk (manifest.json + artifacts): every segment is validated and the resolved path re-checked against the downloads dir, so no request can read outside it. A traversal attempt or an unknown version/file → 404, never a 500.</summary>
    private static IResult ServeFromDisk(string dir, string contentType, params string[] segments)
    {
        foreach (var s in segments)
        {
            if (!IsSafeSegment(s))
            {
                return Results.NotFound(); // "..", an absolute path or extra separators — 404 like anything unknown
            }
        }

        var combined = dir;
        foreach (var s in segments)
        {
            combined = Path.Combine(combined, s);
        }

        var full = Path.GetFullPath(combined);
        if (full == dir || !full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return Results.NotFound(); // belt and braces: the resolved path must stay inside the downloads dir
        }

        try
        {
            if (!File.Exists(full))
            {
                return Results.NotFound();
            }
        }
        catch (IOException)
        {
            return Results.NotFound(); // unreadable → 404 rather than a crash on the public surface
        }

        return Results.File(full, contentType, segments[^1]); // PhysicalFile under the hood — streams with an exact Content-Length; the explicit download name makes ASP.NET emit Content-Disposition: attachment, so browsers save extensionless artifacts under their real names instead of guessing .txt (issue #27)
    }

    /// <summary>A usable path segment: one name, no separators, not "." or "..". The decoded route value is untrusted input (cf. DownloadsCatalog.IsSafeName).</summary>
    private static bool IsSafeSegment(string s) =>
        !string.IsNullOrEmpty(s) &&
        s != "." &&
        s != ".." &&
        s.IndexOf('/') < 0 &&
        s.IndexOf('\\') < 0;
}
