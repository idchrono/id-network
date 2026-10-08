using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Client.Web;

/// <summary>The one-time import area: the web UI's "Add device" JSON (the credential) and the one-time join links
/// (plan join-links — the link is the credential, burned by the server on this fetch).</summary>
internal static class ImportEndpoints
{
    private sealed record ImportLinkBody(string? Url);

    public static void Map(WebApplication app, WebOptions o)
    {
        // ---- one-time config import (the web UI's "Add device" JSON is the credential) ----
        app.MapPost("/api/import", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var text = await new System.IO.StreamReader(ctx.Request.Body).ReadToEndAsync();
            try
            {
                var profile = o.App.ImportConfig(text);
                return ApiResults.Ok(ctx, new { profile }, StatusCodes.Status201Created);
            }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        // ---- one-time join link import (plan join-links): the link is the credential — the server burns it
        // on this fetch, so a failed import (bad/expired link) has already cost the admin a re-add ----
        app.MapPost("/api/import-link", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var body = await ctx.Request.ReadFromJsonAsync<ImportLinkBody>(ApiResults.Json);
            if (string.IsNullOrWhiteSpace(body?.Url))
            {
                return ApiResults.Err(ctx, "'url' (the one-time join link) is required", StatusCodes.Status400BadRequest);
            }

            try
            {
                var profile = await o.App.ImportFromUrlAsync(body!.Url!);
                return ApiResults.Ok(ctx, new { profile }, StatusCodes.Status201Created);
            }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });
    }
}
