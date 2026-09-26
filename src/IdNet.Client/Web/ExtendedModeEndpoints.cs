using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Client.Web;

/// <summary>The extended-mode area: running processes, app rules + domain rules (via the DesktopApp's
/// <see cref="ExtendedRules"/>), and the live DNS cache.</summary>
internal static class ExtendedModeEndpoints
{
    private sealed record AppRuleBody(string? Name, string? ExePath);
    private sealed record DomainRuleBody(string? Pattern, string? Type);

    public static void Map(WebApplication app, WebOptions o)
    {
        // ---- extended mode: processes -------------------------------------------------------
        app.MapGet("/api/processes", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, new { processes = ProcessWatcher.ListRunningProcesses() }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // ---- extended mode: app rules -------------------------------------------------------
        app.MapGet("/api/app-rules", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, new { rules = o.App.ExtendedRules.GetAppRules() }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        app.MapPost("/api/app-rules", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<AppRuleBody>(ApiResults.Json);
            if (string.IsNullOrWhiteSpace(b?.Name)) return ApiResults.Err(ctx, "'name' is required", StatusCodes.Status400BadRequest);
            var rule = o.App.ExtendedRules.AddAppRule(b!.Name!.Trim(), b.ExePath?.Trim());
            return ApiResults.Ok(ctx, new { rule }, StatusCodes.Status201Created);
        });

        app.MapPut("/api/app-rules/{id}", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            return o.App.ExtendedRules.ToggleAppRule(id) ? ApiResults.Ok(ctx, new { ok = true }) : ApiResults.Err(ctx, $"unknown rule '{id}'", StatusCodes.Status404NotFound);
        });

        app.MapDelete("/api/app-rules/{id}", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            return o.App.ExtendedRules.DeleteAppRule(id) ? Results.NoContent() : ApiResults.Err(ctx, $"unknown rule '{id}'", StatusCodes.Status404NotFound);
        });

        // ---- extended mode: domain rules ----------------------------------------------------
        app.MapGet("/api/domain-rules", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, new { rules = o.App.ExtendedRules.GetDomainRules() }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        app.MapPost("/api/domain-rules", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<DomainRuleBody>(ApiResults.Json);
            if (string.IsNullOrWhiteSpace(b?.Pattern)) return ApiResults.Err(ctx, "'pattern' is required", StatusCodes.Status400BadRequest);
            var type = string.Equals(b.Type, "exclude", StringComparison.OrdinalIgnoreCase) ? DomainRuleType.Exclude : DomainRuleType.Include;
            var rule = o.App.ExtendedRules.AddDomainRule(b!.Pattern!.Trim(), type);
            return ApiResults.Ok(ctx, new { rule }, StatusCodes.Status201Created);
        });

        app.MapPut("/api/domain-rules/{id}", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            return o.App.ExtendedRules.ToggleDomainRule(id) ? ApiResults.Ok(ctx, new { ok = true }) : ApiResults.Err(ctx, $"unknown rule '{id}'", StatusCodes.Status404NotFound);
        });

        app.MapDelete("/api/domain-rules/{id}", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            return o.App.ExtendedRules.DeleteDomainRule(id) ? Results.NoContent() : ApiResults.Err(ctx, $"unknown rule '{id}'", StatusCodes.Status404NotFound);
        });

        // The live extended-mode DNS cache: resolved include-domain IPs with their TTLs (empty when the interceptor is not running).
        app.MapGet("/api/dns-cache", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, new { entries = o.App.GetDnsCache() }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));
    }
}
