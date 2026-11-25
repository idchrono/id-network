using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The /api/server/mesh endpoint (plan single-server-mesh-identity — merges server-mesh-web-ui task 03 +
/// server-embedded-exit-node step 2.3): the server's ONE embedded mesh node (device <c>server</c>, the admin UI's
/// overlay host and the mesh's built-in internet exit since spec #334) as { state, overlayIp?, port?, reason?, gateway,
/// exitNat? } — state/overlayIp/reason/exitNat from the <see cref="ServerNodeState"/> holder, port from this WebServer's
/// live mesh bind (omitted while no listener runs), gateway from the node being up AND its device record approved (#213).
/// Unwired holder (tests without the node) reports disabled with nothing to say about it. Same token gate and rejection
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

            var e = o.ServerNode?.Current; // null holder = no server node wired at all — disabled with nothing to say about it
            var up = e is { Status: ServerNodeStatus.Up };
            return ApiResults.Ok(ctx, new
            {
                state = e is null ? "disabled" : e.Status switch
                {
                    ServerNodeStatus.Up => "up",
                    ServerNodeStatus.Starting => "starting",
                    _ => "disabled",
                },
                overlayIp = up ? e!.OverlayIp?.ToString() : null, // ip only while actually registered — a starting/disabled node has no serving address
                port = boundPort(),                               // the mesh listener's bound port — null (omitted) while nothing is bound, whatever the node's state
                reason = e is { Status: ServerNodeStatus.Disabled } ? e.Reason : null, // why the node is disabled — nothing to say while starting or up
                gateway = up && o.ServerNodeGatewayApproved?.Invoke() == true, // spec #334: claim && approval — the effective exit role, never a bare claim
                exitNat = e?.ExitNat is { } nat ? new { ok = nat.Ok, reason = nat.Reason } : null, // null reason omitted; the whole object omitted until the setup ran
            });
        });
    }
}
