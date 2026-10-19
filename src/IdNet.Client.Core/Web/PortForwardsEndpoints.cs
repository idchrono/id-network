using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Client.Storage;

namespace IdNet.Client.Web;

/// <summary>The port forwards area (plan port-forwarding): CRUD for the relay's listen→target rules. Mutations go
/// through the shared store, whose Changed event re-applies edits to a running session without reconnect.</summary>
internal static class PortForwardsEndpoints
{
    // POST requires all three fields; PUT treats every absent field as keep — a PUT with nothing present is a 400
    // (mirroring the CLI update subcommand's "nothing to update").
    private sealed record PortForwardBody(int? ListenPort, string? TargetIp, int? TargetPort);

    public static void Map(WebApplication app, WebOptions o)
    {
        // ---- port forwards (plan port-forwarding) ----------------------------------------------

        app.MapGet("/api/port-forwards", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, new { forwards = o.App.GetPortForwards() }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        app.MapPost("/api/port-forwards", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var b = await ctx.Request.ReadFromJsonAsync<PortForwardBody>(ApiResults.Json);
            if (b?.ListenPort is null)
            {
                return ApiResults.Err(ctx, "'listenPort' is required", StatusCodes.Status400BadRequest);
            }

            if (string.IsNullOrWhiteSpace(b.TargetIp))
            {
                return ApiResults.Err(ctx, "'targetIp' is required", StatusCodes.Status400BadRequest);
            }

            if (b.TargetPort is null)
            {
                return ApiResults.Err(ctx, "'targetPort' is required", StatusCodes.Status400BadRequest);
            }

            try
            {
                return o.App.AddPortForward(b.ListenPort.Value, b.TargetIp, b.TargetPort.Value) is { } rule
                    ? ApiResults.Ok(ctx, new { rule }, StatusCodes.Status201Created)
                    : ApiResults.Err(ctx, $"a forward on listen port {b.ListenPort.Value} already exists", StatusCodes.Status409Conflict);
            }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        app.MapPut("/api/port-forwards/{id}", async (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var b = await ctx.Request.ReadFromJsonAsync<PortForwardBody>(ApiResults.Json);
            if (b is null || (b.ListenPort is null && b.TargetIp is null && b.TargetPort is null))
            {
                return ApiResults.Err(ctx, "give at least one of 'listenPort', 'targetIp' or 'targetPort'", StatusCodes.Status400BadRequest);
            }

            try
            {
                var (rule, result) = o.App.UpdatePortForward(id, b.ListenPort, b.TargetIp, b.TargetPort);
                if (result == PortForwardUpdateResult.Updated)
                {
                    return ApiResults.Ok(ctx, new { rule });
                }
                return result == PortForwardUpdateResult.NotFound
                    ? ApiResults.Err(ctx, $"unknown rule '{id}'", StatusCodes.Status404NotFound)
                    : ApiResults.Err(ctx, "another forward already listens on that port", StatusCodes.Status409Conflict);
            }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        app.MapDelete("/api/port-forwards/{id}", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }
            return o.App.RemovePortForward(id) ? Results.NoContent() : ApiResults.Err(ctx, $"unknown rule '{id}'", StatusCodes.Status404NotFound);
        });
    }
}
