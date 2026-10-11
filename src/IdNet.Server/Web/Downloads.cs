using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IdNet.Server.Web;

/// <summary>Options for the public download endpoint (plan client-auto-update): a minimal second WebApplication serving ONLY /downloads/*, bound to AnyIP:<port>. It is deliberately separate from <see cref="WebServer"/> — which must never bind a
/// public or mesh interface — so no admin route can leak onto this port. Port 0 = an ephemeral one (tests). The catalog feeds the index page; the bytes themselves are served straight from disk.
/// <see cref="State"/> (plan release-upload-web-ui task 03) is the mutable holder shared with the admin card and the announcement — when set, the index renders the <em>current</em> catalog per request, so a publish is public without a
/// restart; when null, <see cref="Catalog"/> is the fixed view (the pre-holder shape, still used by tests).</summary>
public sealed record DownloadsOptions(int Port, string Dir, DownloadsCatalog Catalog, DownloadsState? State = null);

/// <summary>The server's ONE public HTTP surface (plan client-auto-update): a browsable index at /downloads/, manifest.json and versioned artifacts under /downloads/{version}/{file}, all served with path-traversal guards. No auth — the
/// artifacts are public by design; integrity comes from the hashes on the authenticated control channel, not TLS. Nothing else may exist on this app.</summary>
public sealed class DownloadsServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private readonly string _dir; // full path of the downloads dir — every served byte must stay inside it
    private readonly Func<DownloadsCatalog> _currentCatalog; // the per-request read: the holder's Current when wired, the fixed catalog otherwise
    private readonly byte[]? _indexTemplate;

    public DownloadsServer(DownloadsOptions o)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders(); // the CLI owns the console (as in WebServer — no Kestrel noise interleaving [diag] lines)
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Any, o.Port)); // public by design: this app maps ONLY /downloads/* and nothing else
        _app = builder.Build();

        _dir = Path.GetFullPath(o.Dir);
        _currentCatalog = o.State is { } st ? () => st.Current : () => o.Catalog;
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

    /// <summary>The browsable index: the embedded template with {{VERSIONS}} substituted from the catalog — versions newest-first, latest marked.</summary>
    private IResult RenderIndex()
    {
        if (_indexTemplate is null)
        {
            return Results.NotFound(); // cannot happen — downloads.html ships in the binary; symmetry with the join page
        }

        var html = Encoding.UTF8.GetString(_indexTemplate).Replace("{{VERSIONS}}", VersionsHtml());
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private string VersionsHtml()
    {
        var catalog = _currentCatalog(); // per-request read of the CURRENT catalog (plan task 03) — a publish changes this page without a restart

        if (catalog.IsEmpty)
        {
            return "<p class=\"empty\">nothing published yet</p>";
        }

        var sb = new StringBuilder();
        foreach (var v in catalog.Versions) // newest first — the catalog's contract
        {
            bool latest = catalog.Latest is not null && v.Version == catalog.Latest.Version;
            sb.Append("<section class=\"ver\"><h2>").Append(EscapeHtml(v.Version));
            if (latest)
            {
                sb.Append(" <span class=\"badge\">latest</span>");
            }

            sb.Append("</h2><table><tr><th>platform</th><th>file</th><th>size</th><th>sha256</th></tr>");
            foreach (var a in v.Artifacts)
            {
                var href = $"/downloads/{Uri.EscapeDataString(v.Version)}/{Uri.EscapeDataString(a.File)}";
                sb.Append("<tr><td>").Append(EscapeHtml(a.Platform))
                  .Append("</td><td class=\"mono\"><a href=\"").Append(href).Append("\">").Append(EscapeHtml(a.File)).Append("</a></td>")
                  .Append("<td class=\"num\">").Append(FormatSize(a.Size)).Append("</td>")
                  .Append("<td class=\"sha\" title=\"").Append(EscapeHtml(a.Sha256)).Append("\">").Append(EscapeHtml(a.Sha256))
                  .Append("</td></tr>");
            }

            sb.Append("</table></section>");
        }

        return sb.ToString();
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

        return Results.File(full, contentType); // PhysicalFile under the hood — streams with an exact Content-Length
    }

    /// <summary>A usable path segment: one name, no separators, not "." or "..". The decoded route value is untrusted input (cf. DownloadsCatalog.IsSafeName).</summary>
    private static bool IsSafeSegment(string s) =>
        !string.IsNullOrEmpty(s) &&
        s != "." &&
        s != ".." &&
        s.IndexOf('/') < 0 &&
        s.IndexOf('\\') < 0;

    /// <summary>HTML-escape for the substituted page (same set as ClientsEndpoints' join page).</summary>
    private static string EscapeHtml(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    /// <summary>Human-readable size for the index table (display only — manifest.json carries the exact byte count).</summary>
    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (double)(1024 * 1024):F1} MB",
        >= 1024 => $"{bytes / 1024.0:F0} KB",
        _ => $"{bytes} B",
    };
}
