using IdNet.Core.Mesh;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral mesh peers + per-peer access control area (plan mesh-inter-device-access, task 03): the live peer list and
/// the allow/block rules a running instance hot-reloads from its file, moved verbatim out of <c>PeersEndpoints</c>' lambdas.</summary>
internal static class PeersApi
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

    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        // ---- mesh peers + per-peer access control (plan mesh-inter-device-access) --------------
        new("GET", "/api/peers", (_, app) => Task.FromResult(ApiResponse.Ok(app.GetPeers()))),

        new("GET", "/api/access-rules", (_, app) => Task.FromResult(ApiResponse.Ok(new { rules = app.GetAccessRules() }))),

        new("POST", "/api/access-rules", (req, app) =>
        {
            var b = req.Bind<AccessRuleBody>();
            if (string.IsNullOrWhiteSpace(b?.NodeId))
            {
                return Task.FromResult(ApiResponse.Err("'nodeId' is required", ApiStatus.BadRequest));
            }

            var action = ParsePeerAction(b!.Action);
            if (action is null)
            {
                return Task.FromResult(ApiResponse.Err("'action' must be 'allow' or 'block'", ApiStatus.BadRequest));
            }

            try
            {
                var ports = b.Ports?.Select(p => new PortRange(Math.Clamp(p.Start, 0, 65535), Math.Clamp(p.End, 0, 65535))).ToList();
                return Task.FromResult(app.AddAccessRule(b.NodeId!, action.Value, ports) is { } rule
                    ? ApiResponse.Ok(new { rule }, ApiStatus.Created)
                    : ApiResponse.Err("an identical rule already exists", ApiStatus.Conflict));
            }
            catch (Exception e) { return Task.FromResult(ApiResponse.Err(e.Message, ApiStatus.BadRequest)); }
        })
        { ConsumesJson = true },

        new("PUT", "/api/access-rules/{id}", (req, app) =>
        {
            var id = req.IdPath!;
            var b = req.Bind<AccessRuleActionBody>();
            var action = ParsePeerAction(b?.Action);
            if (action is null)
            {
                return Task.FromResult(ApiResponse.Err("'action' must be 'allow' or 'block'", ApiStatus.BadRequest));
            }

            return Task.FromResult(app.SetAccessRuleAction(id, action.Value) is { } rule ? ApiResponse.Ok(new { rule }) : ApiResponse.Err($"unknown rule '{id}'", ApiStatus.NotFound));
        })
        { ConsumesJson = true },

        new("DELETE", "/api/access-rules/{id}", (req, app) =>
        {
            // The id may be a rule id or a node id — the store removes every matching rule either way.
            var id = req.IdPath!;
            return Task.FromResult(app.RemoveAccessRule(id) ? new ApiResponse(ApiStatus.NoContent, null) : ApiResponse.Err($"unknown rule or node '{id}'", ApiStatus.NotFound));
        }),
    ];
}
