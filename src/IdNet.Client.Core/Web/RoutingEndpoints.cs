using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Client.Web;

/// <summary>The routing area of the web API: local-subnet LAN bypass. A purely machine-local setting — it has no
/// server-side meaning, so (unlike profiles) it is never imported and lives in its own store file
/// (<see cref="RoutingSettings"/>), applied at connect time.</summary>
internal static class RoutingEndpoints
{
    private sealed record RoutingBody(string[]? LocalSubnets);

    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/routing", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, new { localSubnets = o.App.Routing.LocalSubnets }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // Replaces the whole list (the UI sends back what it shows). Entries are trimmed; empties dropped.
        app.MapPut("/api/routing", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<RoutingBody>(ApiResults.Json);
            if (b is null || b.LocalSubnets is null) return ApiResults.Err(ctx, "'localSubnets' is required", StatusCodes.Status400BadRequest);
            o.App.Routing.SetLocalSubnets(b.LocalSubnets);
            return ApiResults.Ok(ctx, new { ok = true });
        });
    }
}
