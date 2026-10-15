using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The /api/server/mesh endpoint (plan server-mesh-web-ui task 03 + server-embedded-exit-node step 2.3): whether
/// the self-node is on the mesh and where its admin UI answers — { state, overlayIp?, port? } from the task-02
/// <see cref="SelfNodeState"/> plus this WebServer's live mesh bind (port omitted while no listener runs) — and the embedded
/// exit node's view under <c>exit</c> ({ state, overlayIp?, reason? } from the task-04 <see cref="ExitNodeState"/>).
/// Unwired holders (tests without the nodes) report disabled with nothing to say about them. Same token gate and rejection
/// shape as every other /api route — see ServerAddressEndpoint for the pattern.</summary>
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
            var e = o.Exit?.Current; // the embedded exit node's view (always launched in production — unwired only in tests)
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
                exit = new
                {
                    state = e is null ? "disabled" : e.Status switch
                    {
                        ExitNodeStatus.Up => "up",
                        ExitNodeStatus.Starting => "starting",
                        _ => "disabled",
                    },
                    overlayIp = e is { Status: ExitNodeStatus.Up } ? e.OverlayIp?.ToString() : null, // only while registered — a starting/disabled exit has no serving address
                    reason = e is { Status: ExitNodeStatus.Disabled } ? e.Reason : null,             // why the exit is disabled — nothing to say while starting or up
                },
            });
        });
    }
}