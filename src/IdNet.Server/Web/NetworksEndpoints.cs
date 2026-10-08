using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Core.Coordination;

namespace IdNet.Server.Web;

/// <summary>The /api/networks area (wire shapes: knowledge-base/server/web-api-contract.md): reads go through
/// INetworkRegistry, writes through INetworkAdmin — the data-dir networks.json store in production.</summary>
internal static class NetworksEndpoints
{
    private sealed record NameBody(string? Name);

    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/networks", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, new { networks = o.Registry.GetNetworks() }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        app.MapGet("/api/networks/{id}", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            return o.Registry.FindNetwork(id) is NetworkInfo info
                ? ApiResults.Ok(ctx, info)
                : ApiResults.Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
        });

        app.MapPost("/api/networks", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var body = await ctx.Request.ReadFromJsonAsync<NameBody>(ApiResults.Json);
            if (string.IsNullOrWhiteSpace(body?.Name))
            {
                return ApiResults.Err(ctx, "'name' is required", StatusCodes.Status400BadRequest);
            }

            try { return ApiResults.Ok(ctx, new { network = o.Admin.Create(body.Name.Trim()) }, StatusCodes.Status201Created); }
            catch (NotSupportedException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status501NotImplemented); }
            catch (KeyNotFoundException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status404NotFound); }
            catch (ArgumentException e) { return ApiResults.Err(ctx, e.Message, e.Message.Contains("exists", StringComparison.OrdinalIgnoreCase) ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest); }
        });

        app.MapPatch("/api/networks/{id}", async (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Registry.FindNetwork(id) is null)
            {
                return ApiResults.Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            }

            var body = await ctx.Request.ReadFromJsonAsync<NameBody>(ApiResults.Json);
            if (string.IsNullOrWhiteSpace(body?.Name))
            {
                return ApiResults.Err(ctx, "'name' is required", StatusCodes.Status400BadRequest);
            }

            try { return ApiResults.Ok(ctx, new { network = o.Admin.Rename(id, body.Name.Trim()) }); }
            catch (NotSupportedException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status501NotImplemented); }
            catch (KeyNotFoundException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status404NotFound); }
            catch (ArgumentException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        app.MapDelete("/api/networks/{id}", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Registry.FindNetwork(id) is null)
            {
                return ApiResults.Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            }

            if (id == NetworkInfo.DefaultNetworkId)
            {
                return ApiResults.Err(ctx, "the implicit 'default' network cannot be deleted", StatusCodes.Status409Conflict);
            }

            try { return o.Admin.Delete(id) ? Results.NoContent() : ApiResults.Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound); }
            catch (NotSupportedException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status501NotImplemented); }
        });
    }
}
