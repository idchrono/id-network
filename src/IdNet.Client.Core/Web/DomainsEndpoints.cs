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
                domains = o.App.Engine.CapturedDomains.Select(d => new
                {
                    d.Domain,
                    count = d.Count,
                    firstSeenUtc = d.FirstSeenUtc,
                    lastSeenUtc = d.LastSeenUtc,
                    suggestedPattern = DomainRulePatterns.For(d.Domain),
                }),
            }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // POST /api/domains/clear — empties the live registry AND its disk mirror without reconnect (a fresh round starts now).
        app.MapPost("/api/domains/clear", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            o.App.Engine.ClearCapturedDomains();
            return ApiResults.Ok(ctx, new { ok = true });
        });
    }
}
