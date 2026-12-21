using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The public download surface (plan client-auto-update; moved onto the web host by issue #40): a browsable index at
/// <c>/downloads/</c>, <c>manifest.json</c> and versioned artifacts under <c>/downloads/{version}/{file}</c>, served straight from
/// the downloads dir with path-traversal guards — an artifact only when the catalog lists it (spec #315). Mapped by
/// <see cref="WebServer"/> on the loopback host AND the mesh listener, so a reverse proxy in front of the web port serves it too. No auth — the artifacts are public by design (integrity
/// comes from the hashes on the authenticated control channel, not TLS), and the 2FA session gate never applies: it gates only
/// <c>/api/*</c> (<see cref="AuthEndpoints.IsGatedPath"/>). Spec #236 task 02: the routes are mapped unconditionally and every
/// handler answers 404 while the runtime reports disabled — enabling is a per-request gate flip, never a re-map. manifest.json and
/// the artifacts are read from disk per request, so a publish is public without a restart — and so is the dir switch.</summary>
internal static class PublicDownloadsEndpoints
{
    public static void Map(WebApplication app, WebOptions o, EmbeddedUi ui)
    {
        // Routes stay mapped even when downloads are off (spec #236 live toggle): the off state answers 404 exactly like
        // the old unmapped fall-through to the SPA catch-all, but a runtime enable answers on the next request.
        var indexTemplate = ui.TryGet("downloads.html"); // embedded like the admin UI — the single-binary deploy stays intact
        var unixInstaller = ui.TryGetInstaller("install.sh"); // spec #215: the rendered one-command installers
        var windowsInstaller = ui.TryGetInstaller("install.ps1");
        var serverInstaller = ui.TryGetInstaller("install-server.sh"); // spec #234: the server bootstrap
        var openwrtInstaller = ui.TryGetInstaller("install-openwrt.sh"); // spec #380: the OpenWrt bootstrap

        app.MapGet("/downloads/", () => IsOn(o) ? RenderIndex(indexTemplate) : Results.NotFound());
        app.MapGet("/downloads/manifest.json", () => IsOn(o)
            ? ServeFromDisk(DirOf(o)!, "application/json; charset=utf-8", "manifest.json")
            : Results.NotFound());
        app.MapGet("/downloads/install.sh", (HttpContext ctx) => IsOn(o)
            ? ServeInstaller(ctx, unixInstaller, o, InstallerScripts.RenderUnix)
            : Results.NotFound());
        app.MapGet("/downloads/install.ps1", (HttpContext ctx) => IsOn(o)
            ? ServeInstaller(ctx, windowsInstaller, o, InstallerScripts.RenderWindows)
            : Results.NotFound());
        app.MapGet("/downloads/install-server.sh", (HttpContext ctx) => IsOn(o)
            ? ServeInstaller(ctx, serverInstaller, o, InstallerScripts.RenderServer)
            : Results.NotFound());
        app.MapGet("/downloads/install-openwrt.sh", (HttpContext ctx) => IsOn(o)
            ? ServeInstaller(ctx, openwrtInstaller, o, InstallerScripts.RenderOpenWrt)
            : Results.NotFound());
        app.MapGet("/downloads/{version}/{file}", (string version, string file) => IsOn(o)
            ? ServeArtifact(o, version, file)
            : Results.NotFound());
    }

    /// <summary>Spec #315: only a published artifact is public — the <c>(version, file)</c> pair must be listed by the
    /// catalog (which already cross-checks the manifest against disk), so <c>.staging-&lt;version&gt;/</c> uploads, a
    /// subfolder the operator dropped under the dir, or an unlisted file in a published version folder all answer 404.
    /// The in-memory catalog answers first; on a miss a fresh <see cref="DownloadsCatalog.LoadQuiet"/> of the served dir
    /// decides, so an external publish (rsync, manual) is public before the debounced file watcher reloads — silent, so
    /// anonymous misses against a broken manifest cannot flood the log.</summary>
    private static IResult ServeArtifact(WebOptions o, string version, string file)
    {
        if (!IsSafeSegment(version) || !IsSafeSegment(file))
        {
            return Results.NotFound();
        }

        var dir = DirOf(o)!;
        var current = o.Downloads?.State.Current ?? o.DownloadsState?.Current;
        if ((current is null || !Lists(current, version, file)) && !Lists(DownloadsCatalog.LoadQuiet(dir), version, file))
        {
            return Results.NotFound(); // not a published artifact — never served, whatever sits on disk
        }

        return ServeFromDisk(dir, "application/octet-stream", version, file);
    }

    /// <summary>True when <paramref name="catalog"/> lists <paramref name="file"/> under <paramref name="version"/> —
    /// exact (ordinal) names, the ones clients take from manifest.json.</summary>
    private static bool Lists(DownloadsCatalog catalog, string version, string file) =>
        catalog.Versions.Any(v => string.Equals(v.Version, version, StringComparison.Ordinal) &&
            v.Artifacts.Any(a => string.Equals(a.File, file, StringComparison.Ordinal)));

    /// <summary>Live enable check (spec #236): the runtime answers per request; without one the boot snapshot keeps the
    /// old contract (enabled AND a dir set, or the surface never existed).</summary>
    private static bool IsOn(WebOptions o) =>
        o.Downloads is { } dl ? dl.Enabled && !string.IsNullOrEmpty(dl.Dir) : o.DownloadsEnabled && !string.IsNullOrEmpty(o.DownloadsDir);

    /// <summary>The dir served by THIS request — follows a live dir switch; the caller checks <see cref="IsOn"/> first,
    /// which guarantees non-empty.</summary>
    private static string? DirOf(WebOptions o)
    {
        var dir = o.Downloads?.Dir ?? o.DownloadsDir;
        return string.IsNullOrEmpty(dir) ? null : Path.GetFullPath(dir); // every served byte must stay inside it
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

        var catalog = o.Downloads?.State.Current ?? o.DownloadsState?.Current ?? DownloadsCatalog.Load(o.DownloadsDir ?? "");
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
