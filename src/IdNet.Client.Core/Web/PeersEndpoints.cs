using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Core.Mesh;

namespace IdNet.Client.Web;

/// <summary>The mesh peers + per-peer access control area (plan mesh-inter-device-access): the live peer list and
/// the allow/block rules a running instance hot-reloads from its file.</summary>
internal static class PeersEndpoints
{
    // Per-peer access control: ports are inclusive ranges; null/absent = all ports. nodeId may be the "*" sentinel —
    // an all-nodes rule covering every mesh peer (exact-node rules outrank it); DELETE with id "*" removes them all at once.
    private sealed record AccessRulePort(int Start, int End);
    private sealed record AccessRuleBody(string? NodeId, string? Action, List<AccessRulePort>? Ports);
    private sealed record AccessRuleActionBody(string? Action);

    /// <summary>"allow"/"block" (case-insensitive) -> the enum; null for anything else.</summary>
    private static PeerAccessAction? ParsePeerAction(string? s) =>
        string.Equals(s, "allow", StringComparison.OrdinalIgnoreCase) ? PeerAccessAction.Allow
        : string.Equals(s, "block", StringComparison.OrdinalIgnoreCase) ? PeerAccessAction.Block
        : null;

    public static void Map(WebApplication app, WebOptions o)
    {
        // ---- mesh peers + per-peer access control (plan mesh-inter-device-access) --------------
        app.MapGet("/api/peers", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, o.App.GetPeers()) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        app.MapGet("/api/access-rules", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, new { rules = o.App.GetAccessRules() }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        app.MapPost("/api/access-rules", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var b = await ctx.Request.ReadFromJsonAsync<AccessRuleBody>(ApiResults.Json);
            if (string.IsNullOrWhiteSpace(b?.NodeId))
            {
                return ApiResults.Err(ctx, "'nodeId' is required", StatusCodes.Status400BadRequest);
            }

            var action = ParsePeerAction(b!.Action);
            if (action is null)
            {
                return ApiResults.Err(ctx, "'action' must be 'allow' or 'block'", StatusCodes.Status400BadRequest);
            }

            try
            {
                var ports = b.Ports?.Select(p => new PortRange(Math.Clamp(p.Start, 0, 65535), Math.Clamp(p.End, 0, 65535))).ToList();
                return o.App.AddAccessRule(b.NodeId!, action.Value, ports) is { } rule
                    ? ApiResults.Ok(ctx, new { rule }, StatusCodes.Status201Created)
                    : ApiResults.Err(ctx, "an identical rule already exists", StatusCodes.Status409Conflict);
            }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        app.MapPut("/api/access-rules/{id}", async (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var b = await ctx.Request.ReadFromJsonAsync<AccessRuleActionBody>(ApiResults.Json);
            var action = ParsePeerAction(b?.Action);
            if (action is null)
            {
                return ApiResults.Err(ctx, "'action' must be 'allow' or 'block'", StatusCodes.Status400BadRequest);
            }

            return o.App.SetAccessRuleAction(id, action.Value) is { } rule ? ApiResults.Ok(ctx, new { rule }) : ApiResults.Err(ctx, $"unknown rule '{id}'", StatusCodes.Status404NotFound);
        });

        app.MapDelete("/api/access-rules/{id}", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }
            // The id may be a rule id or a node id — the store removes every matching rule either way.
            return o.App.RemoveAccessRule(id) ? Results.NoContent() : ApiResults.Err(ctx, $"unknown rule or node '{id}'", StatusCodes.Status404NotFound);
        });
    }
}
