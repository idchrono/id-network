using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Web;

/// <summary>The routing area of the web API: local-subnet LAN bypass + per-domain exit-node rules (plan
/// exit-node-domain-rules). A purely machine-local setting — it has no server-side meaning, so (unlike profiles) it is
/// never imported and lives in its own store file (<see cref="RoutingSettings"/>), hot-reloaded into the live session.</summary>
internal static class RoutingEndpoints
{
    private sealed record ExitRuleDto(string? Id, string? Pattern, string? Gateway);

    /// <summary>The PUT body. All four fields are optional and independent: a missing one is left untouched; an exitNodes
    /// object with no rules key means "no change", while `rules: []` clears the list (the UI's save sends them all).
    /// <c>exitRulesEnabled</c> is the feature's master switch — it can be flipped alone, without touching rules/default.
    /// <c>observeDns</c> turns on observe-only capture with zero rules (plan exit-node-domain-capture) — also flippable alone.</summary>
    private sealed record RoutingBody(string[]? LocalSubnets, bool? ExitRulesEnabled, bool? ObserveDns, ExitNodesDto? ExitNodes);

    private sealed record ExitNodesDto(string? Default, List<ExitRuleDto>? Rules);

    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/routing", (HttpContext ctx) => ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, new
            {
                localSubnets = o.App.Routing.LocalSubnets,
                exitRulesEnabled = o.App.Routing.ExitRoutingEnabled, // master switch; a pre-toggle file reads as true
                observeDns = o.App.Routing.ObserveDns, // capture flag; a pre-feature file reads as false (observation follows rule presence)
                exitNodes = new
                {
                    @default = o.App.Routing.DefaultExitNodeId, // 'default' is a C# keyword — the serialized key stays plain
                    rules = o.App.Routing.ExitRules.Select(r => new { r.Id, pattern = r.Pattern, gateway = r.Gateway }),
                },
            }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        app.MapPut("/api/routing", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<RoutingBody>(ApiResults.Json);
            if (b is null) return ApiResults.Err(ctx, "body is required", StatusCodes.Status400BadRequest);

            // Validate the exit block BEFORE applying anything: a bad regex must not half-save. The store re-validates on write — this just fails early with one message.
            var rules = b.ExitNodes?.Rules is { } rs ? rs.Select(r => new ExitNodeRule(r.Id ?? "", r.Pattern ?? "", r.Gateway ?? "")).ToList() : null;
            if (b.ExitNodes is not null && RoutingSettings.Validate(b.ExitNodes.Default, rules ?? []) is { } verr) return ApiResults.Err(ctx, verr, StatusCodes.Status400BadRequest); // absent rules key = "no change", validated as empty

            if (b.LocalSubnets is not null) o.App.Routing.SetLocalSubnets(b.LocalSubnets);
            if (rules is not null && b.ExitNodes is { } en) o.App.Routing.SetExitNodes(en.Default, rules); // no-op re-validation after the check above
            if (b.ObserveDns is { } observe) o.App.Routing.SetObserveDns(observe); // capture flag — independent of everything else; a live session re-applies its DNS plumbing on the policy swap it causes
            if (b.ExitRulesEnabled is { } enabled) o.App.Routing.SetExitRoutingEnabled(enabled); // master switch — independent of the block above
            return ApiResults.Ok(ctx, new { ok = true });
        });
    }
}
