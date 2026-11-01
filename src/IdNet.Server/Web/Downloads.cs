using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IdNet.Server.Web;

/// <summary>Options for the public download endpoint (plan client-auto-update): a minimal second WebApplication serving ONLY /downloads/*, bound to AnyIP:<port>. It is deliberately separate from <see cref="WebServer"/> — which must never bind a
/// public or mesh interface — so no admin route can leak onto this port. Port 0 = an ephemeral one (tests). The index page is a static shell that fetches manifest.json client-side; the bytes themselves are served straight from disk.
/// <see cref="State"/> (plan release-upload-web-ui task 03) is the mutable holder shared with the admin card and the announcement; manifest.json and the artifacts are read
/// from disk per request, so a publish is public without a restart (the page's live manifest fetch sees it).</summary>
public sealed record DownloadsOptions(int Port, string Dir, DownloadsState? State = null);

/// <summary>The server's ONE public HTTP surface (plan client-auto-update): a browsable index at /downloads/, manifest.json and versioned artifacts under /downloads/{version}/{file}, all served with path-traversal guards. No auth — the
/// artifacts are public by design; integrity comes from the hashes on the authenticated control channel, not TLS. Nothing else may exist on this app.</summary>
public sealed class DownloadsServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private readonly string _dir; // full path of the downloads dir — every served byte must stay inside it
    private readonly byte[]? _indexTemplate;

    public DownloadsServer(DownloadsOptions o)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders(); // the CLI owns the console (as in WebServer — no Kestrel noise interleaving [diag] lines)
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Any, o.Port)); // public by design: this app maps ONLY /downloads/* and nothing else
        _app = builder.Build();

        _dir = Path.GetFullPath(o.Dir);
        var ui = EmbeddedUi.Load(typeof(DownloadsServer).Assembly);
        _indexTemplate = ui.TryGet("downloads.html"); // embedded like the admin UI — the single-binary deploy stays intact

        MapRoutes();
    }

    public void Start() => _app.Start();

    /// <summary>Resolved listen URL (also resolves an ephemeral port 0 — meaningful after <see cref="Start"/>).</summary>
    public string BaseUrl => _app.Urls.FirstOrDefault() ?? "http://[::]:0";

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync(TimeSpan.FromSeconds(3)); } catch { /* shutting down anyway */ }
        await _app.DisposeAsync();
    }

    // ---- route table: /downloads/* and nothing else (no admin wiring can leak onto this port) ----------------------

    private void MapRoutes()
    {
        _app.MapGet("/downloads/", () => RenderIndex());
        _app.MapGet("/downloads/manifest.json", () => ServeFromDisk("application/json; charset=utf-8", "manifest.json"));
        _app.MapGet("/downloads/{version}/{file}", (string version, string file) => ServeFromDisk("application/octet-stream", version, file));
    }

    /// <summary>The browsable index: the embedded single-file shell, served verbatim — version data is fetched by the page itself from /downloads/manifest.json.</summary>
    private IResult RenderIndex()
    {
        if (_indexTemplate is null)
        {
            return Results.NotFound(); // cannot happen — downloads.html ships in the binary; symmetry with the join page
        }

        var html = Encoding.UTF8.GetString(_indexTemplate);
        return Results.Content(html, "text/html; charset=utf-8");
    }

    /// <summary>Serves bytes straight from disk (manifest.json + artifacts): every segment is validated and the resolved path re-checked against the downloads dir, so no request can read outside it. A traversal attempt or an unknown version/file → 404, never a 500.</summary>
    private IResult ServeFromDisk(string contentType, params string[] segments)
    {
        foreach (var s in segments)
        {
            if (!IsSafeSegment(s))
            {
                return Results.NotFound(); // "..", an absolute path or extra separators — 404 like anything unknown
            }
        }

        var combined = _dir;
        foreach (var s in segments)
        {
            combined = Path.Combine(combined, s);
        }

        var full = Path.GetFullPath(combined);
        if (full == _dir || !full.StartsWith(_dir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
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
