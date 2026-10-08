using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Web;

/// <summary>The captured-domains surface (plan exit-node-domain-capture): the live session's full capture registry — every
/// unique name resolved this round with its count and first/last-seen, each carrying the rule pattern it would become. The
/// UI turns selections into rules through the EXISTING routing save path; only reading/clearing the list lives here.</summary>
internal static class DomainsEndpoints
{
    public static void Map(WebApplication app, WebOptions o)
    {
        // GET /api/domains — the working surface behind "add rules for gateway X". suggestedPattern comes from the ONE shared
        // generator (DomainRulePatterns), so what the UI shows is exactly what lands in routing.json.
        app.MapGet("/api/domains", (HttpContext ctx) => ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, new
        {
            domains = Project(o.App.Engine.CapturedDomains),
        }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // POST /api/domains/clear — empties the live registry AND its disk mirror without reconnect (a fresh round starts now).
        app.MapPost("/api/domains/clear", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            o.App.Engine.ClearCapturedDomains();
            return ApiResults.Ok(ctx, new { ok = true });
        });
    }

    /// <summary>One <c>GET /api/domains</c> item (camelCased on the wire). Besides its own narrow pattern every name carries
    /// its family (plan captured-domains-grouping): <c>domainGroup</c> = the registrable domain from the embedded Public
    /// Suffix List, <c>groupSuggestedPattern</c> = the SAME generator applied to that key — one rule for the whole tree.</summary>
    internal sealed record CapturedDomainItem(string Domain, int Count, DateTime FirstSeenUtc, DateTime LastSeenUtc,
        string SuggestedPattern, string DomainGroup, string GroupSuggestedPattern);

    /// <summary>The response projection, server order kept (newest first); grouping itself is the UI's job.</summary>
    internal static IEnumerable<CapturedDomainItem> Project(IEnumerable<IpDomainMap.CapturedDomain> captured) => captured.Select(d =>
    {
        var group = PublicSuffixList.Registrable(d.Domain);
        return new CapturedDomainItem(d.Domain, d.Count, d.FirstSeenUtc, d.LastSeenUtc,
            DomainRulePatterns.For(d.Domain), group, DomainRulePatterns.For(group));
    });
}
