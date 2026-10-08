using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Client.Web;

/// <summary>The observability area: traffic/drop statistics (persisted by the StatsStore) + the log tail.</summary>
internal static class StatsLogEndpoints
{
    public static void Map(WebApplication app, WebOptions o)
    {
        // ---- statistics (traffic, speed, drops — persisted by the StatsStore) ---------------
        app.MapGet("/api/stats", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, o.App.Stats.Snapshot()) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // POST /api/stats/clear — resets the journal (cumulative + drop/session history, memory AND disk); a live session keeps counting from its own start.
        app.MapPost("/api/stats/clear", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            o.App.Stats.Clear();
            return ApiResults.Ok(ctx, new { ok = true });
        });

        // ---- log tail ----------------------------------------------------------------------
        app.MapGet("/api/logs", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, new { lines = AppLog.Snapshot() }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));
    }
}
