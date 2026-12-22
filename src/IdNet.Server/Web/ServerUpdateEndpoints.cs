using IdNet.Server.Updates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The /api/server/update area (spec #461): the Server updates card's surface over <see cref="ServerUpdateService"/>.
/// <c>GET /api/server/update</c> answers the snapshot <c>{ currentVersion, latestVersion?, state, version?, error?, lastCheck?,
/// canInstall, installUnavailable? }</c>; <c>POST /api/server/update/check</c> runs a check at once (joining one already
/// running) and answers the fresh snapshot; <c>POST /api/server/update/run</c> answers 202 with the <c>updating</c> snapshot,
/// 409 <c>{ error }</c> with no offer, a run in flight or no install capability, and 502 <c>{ error }</c> for a download,
/// verify or replace failure. Bearer-gated (and behind the 2FA session gate) like every <c>/api</c> route; 503 while the
/// service is unwired. Contract: knowledge-base/server/web-api-contract.md.</summary>
internal static class ServerUpdateEndpoints
{
    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/server/update", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.ServerUpdate is not { } updates)
            {
                return ApiResults.Err(ctx, "server updates are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            return ApiResults.Ok(ctx, Wire(updates.Snapshot()));
        });

        app.MapPost("/api/server/update/check", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.ServerUpdate is not { } updates)
            {
                return ApiResults.Err(ctx, "server updates are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            // Not bound to the request: an overlapping trigger joins this check, so a browser that goes away must not cancel it for them.
            return ApiResults.Ok(ctx, Wire(await updates.CheckAsync(CancellationToken.None)));
        });

        app.MapPost("/api/server/update/run", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.ServerUpdate is not { } updates)
            {
                return ApiResults.Err(ctx, "server updates are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            var result = await updates.ApplyAsync(CancellationToken.None); // a closed tab must not abort a half-done install
            return result.Error is { } error
                ? ApiResults.Err(ctx, error, result.Status)
                : ApiResults.Ok(ctx, Wire(result.Snapshot), result.Status);
        });
    }

    /// <summary>The wire projection — camelCase via <see cref="ApiResults.Json"/>, nulls omitted (the contract).</summary>
    private static object Wire(ServerUpdateSnapshot s) => new
    {
        currentVersion = s.CurrentVersion,
        latestVersion = s.LatestVersion,
        state = s.State,
        version = s.Version,
        error = s.Error,
        lastCheck = s.LastCheck is { } c ? new { atUtc = c.AtUtc, outcome = c.Outcome, detail = c.Detail } : null, // the client card's #301 shape
        canInstall = s.CanInstall,
        installUnavailable = s.InstallUnavailable,
    };
}
