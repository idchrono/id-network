using IdNet.Client.Tunnel;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral captured-domains surface (plan exit-node-domain-capture, task 03): the live session's full capture registry — every
/// unique name resolved this round with its count and first/last-seen, each carrying the rule pattern it would become. The
/// UI turns selections into rules through the EXISTING routing save path; only reading/clearing the list lives here.</summary>
internal static class DomainsApi
{
    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        // GET /api/domains — the working surface behind "add rules for gateway X". suggestedPattern comes from the ONE shared
        // generator (DomainRulePatterns), so what the UI shows is exactly what lands in routing.json.
        new("GET", "/api/domains", (_, app) => Task.FromResult(ApiResponse.Ok(new
        {
            domains = Project(app.Engine.CapturedDomains),
        }))),

        // POST /api/domains/clear — empties the live registry AND its disk mirror without reconnect (a fresh round starts now).
        new("POST", "/api/domains/clear", (_, app) =>
        {
            app.Engine.ClearCapturedDomains();
            return Task.FromResult(ApiResponse.Ok(new { ok = true }));
        }),
    ];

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
