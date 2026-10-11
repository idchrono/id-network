using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The /api/downloads area (plan client-auto-update): a read-only view of the published-artifact catalog —
/// versions newest-first with per-artifact platform/file/sha256/size and the latest marker, plus whether the public
/// endpoint is on (<c>enabled</c>) and where its dir lives. Publishing happens by deploy (deploy-server.sh uploads
/// artifacts + manifest.json), not from here: there is deliberately no upload/delete surface in v1, and the loopback
/// bind of WebServer stays untouched. Bearer-gated like every other /api route.</summary>
internal static class DownloadsEndpoints
{
    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/downloads", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            // The catalog is null when the download endpoint is off — nothing published to show. Its versions are
            // already newest-first and cross-checked against disk (a manifest entry without its files on disk never
            // appears), so this just reshapes them for the wire; sha256/size ride verbatim from the manifest.
            var latest = o.Downloads?.Latest?.Version; // null when off or nothing published — no version is marked then
            var versions = new List<object>();
            foreach (var v in o.Downloads?.Versions ?? Array.Empty<DownloadVersionEntry>())
            {
                versions.Add(new
                {
                    version = v.Version,
                    latest = v.Version == latest,
                    artifacts = v.Artifacts.Select(a => new { platform = a.Platform, file = a.File, sha256 = a.Sha256, size = a.Size }),
                });
            }

            return ApiResults.Ok(ctx, new { enabled = o.DownloadsEnabled, dir = o.DownloadsDir ?? "", versions });
        });
    }
}
