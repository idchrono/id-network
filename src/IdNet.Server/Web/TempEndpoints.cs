using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The /api/temp area (spec #237 S4): the client's S3 surface on the server — GET lists the temporary-files
/// inventory (totals plus one row per debris class: id, label, root, bytes, count — abandoned release staging dirs,
/// crashed-backup <c>.part</c> survivors, abandoned <c>*.tmp</c> in the data and downloads dirs) and POST
/// /api/temp/clean reclaims exactly the selection the report counted. Junk-only by construction: the live sets (a
/// registered staging retry, an in-progress write) are skipped by the sources, published version dirs and
/// <c>bundle-extract/</c> match no pattern. Auth is the Bearer admin token like every other gated area; the service
/// unwired answers 503 — the <see cref="BackupsEndpoints"/> posture. Both routes are pure disk walks: the SPA loads
/// the card on open and refreshes after a clean, it never polls.</summary>
internal static class TempEndpoints
{
    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/temp", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Temp is not { } t)
            {
                return ApiResults.Err(ctx, "temporary-files inventory is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            var report = t.Inspect();
            return ApiResults.Ok(ctx, new
            {
                totalBytes = report.TotalBytes,
                totalCount = report.TotalCount,
                items = report.Items.Select(i => new { id = i.Id, label = i.Label, root = i.Root, bytes = i.Bytes, count = i.Count }).ToList(),
            });
        });

        // Over the very entries the report counted: freedBytes uses the selection-time sizes; failed lists what stayed
        // and why (a parked image, a foreign file) — reported, never thrown.
        app.MapPost("/api/temp/clean", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Temp is not { } t)
            {
                return ApiResults.Err(ctx, "temporary-files inventory is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            var result = t.Clean();
            return ApiResults.Ok(ctx, new
            {
                freedBytes = result.FreedBytes,
                removed = result.Removed,
                failed = result.Failed.Select(f => new { path = f.Path, error = f.Error }).ToList(),
            });
        });
    }
}
