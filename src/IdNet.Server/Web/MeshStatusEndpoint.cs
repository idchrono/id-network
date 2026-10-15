using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The /api/server/mesh endpoint (plan server-mesh-web-ui task 03): whether the self-node is on the mesh and where its
/// admin UI answers — { state: "up"|"starting"|"disabled", overlayIp?, port? } from the task-02 <see cref="SelfNodeState"/> plus this
/// WebServer's live mesh bind (port omitted while no listener runs). Unwired state (tests without a self-node) reports disabled.
/// Same token gate and rejection shape as every other /api route — see ServerAddressEndpoint for the pattern.</summary>
internal static class MeshStatusEndpoint
{
    public static void Map(WebApplication app, WebOptions o, Func<int?> boundPort)
    {
        app.MapGet("/api/server/mesh", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var v = o.Self?.Current; // null holder = no self-node wired at all — disabled with nothing to say about it
            var up = v is not null && v.Status == SelfNodeStatus.Up;
            return ApiResults.Ok(ctx, new
            {
                state = v switch
                {
                    null => "disabled",
                    _ => v.Status switch
                    {
                        SelfNodeStatus.Up => "up",
                        SelfNodeStatus.Starting => "starting",
                        _ => "disabled",
                    },
                },
                overlayIp = up ? v!.OverlayIp?.ToString() : null, // ip/port only while actually registered — a starting/disabled node has no serving address
                port = up ? boundPort() : null,
            });
        });
    }
}
