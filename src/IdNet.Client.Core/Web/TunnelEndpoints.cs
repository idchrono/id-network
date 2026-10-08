using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Core.Protocol;
using IdNet.Client.App;

namespace IdNet.Client.Web;

/// <summary>The tunnel lifecycle area: live state, exit-node gateway selection, connect/disconnect. All handlers are
/// coded against the local <see cref="DesktopApp"/>.</summary>
internal static class TunnelEndpoints
{
    // Old UIs may still send a "fullTunnel" field — it no longer exists (every connection is full tunnel), so it is ignored.
    private sealed record ConnectBody(string? ProfileId);
    private sealed record SelectGatewayBody(string? NodeIdHex);

    public static void Map(WebApplication app, WebOptions o)
    {
        // ---- tunnel state ----------------------------------------------------------------
        app.MapGet("/api/state", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, o.App.GetState()) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // ---- exit-node gateway selection ---------------------------------------------------
        app.MapGet("/api/gateways", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token)
                ? ApiResults.Ok(ctx, new { gateways = o.App.Engine.AvailableGateways.Select(g => new { g.NodeIdHex, g.Name, g.OverlayIp, g.Version }), activeGateway = o.App.Engine.ActiveGatewayNodeId })
                : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        app.MapPost("/api/gateway/select", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var body = await ctx.Request.ReadFromJsonAsync<SelectGatewayBody>(ApiResults.Json);
            var err = o.App.Engine.SelectGateway(body?.NodeIdHex);
            return err is null ? ApiResults.Ok(ctx, new { ok = true }) : ApiResults.Err(ctx, err, StatusCodes.Status400BadRequest);
        });

        app.MapPost("/api/connect", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var body = await ctx.Request.ReadFromJsonAsync<ConnectBody>(ApiResults.Json);
            var err = o.App.RequestConnect(body?.ProfileId);
            return err is null ? ApiResults.Ok(ctx, new { ok = true }, StatusCodes.Status202Accepted) : ApiResults.Err(ctx, err, StatusCodes.Status409Conflict);
        });

        app.MapPost("/api/disconnect", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            _ = Task.Run(() => o.App.RequestDisconnect()); // teardown is async (cancellation + dispose); the UI follows state via SSE
            return ApiResults.Ok(ctx, new { ok = true }, StatusCodes.Status202Accepted);
        });
    }
}
