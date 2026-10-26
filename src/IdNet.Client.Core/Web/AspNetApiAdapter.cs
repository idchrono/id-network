using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using IdNet.Client.Web.Api;

namespace IdNet.Client.Web;

/// <summary>The desktop adapter for the OS-neutral route table (plan android-web-ui-parity task 02): registers each
/// <see cref="ApiClientRoute"/> as a Kestrel endpoint while preserving today's behavior exactly — the per-request Bearer check (with its
/// ?token= fallback) runs inside the delegate just like the old inline lambda did, the body is read verbatim and bound by the handler via
/// <see cref="ApiJson.Options"/>, and responses go through <see cref="ApiResults.Ok"/> so the wire bytes match byte-for-byte. A wrong
/// Content-Type on a JSON-consuming route fails with 415 before the handler runs, mirroring the guard the lambdas' ReadFromJsonAsync call
/// carried; routes flagged <c>ReadsRawBody</c> get their stream read without that guard (POST /api/import). Task 03 added the streaming
/// result path: an <see cref="ApiResponse.StreamBody"/> provider renders straight onto the response after the status/content-type/
/// content-disposition headers, exactly where the old download lambda wrote its StreamWriter. SSE stays hand-mapped in
/// <c>EventsEndpoint</c>; this file compiles only for the desktop TFM.</summary>
internal static class AspNetApiAdapter
{
    public static void MapApiRoutes(this WebApplication app, WebOptions o, IEnumerable<ApiClientRoute> routes)
    {
        foreach (var route in routes)
        {
            // The registry's path patterns use ASP.NET minimal-API template syntax verbatim ({id} included), so both hosts share one path language;
            // the id value comes back through RouteValues regardless of the delegate shape.
            app.MapMethods(route.Path, [route.Method], async (HttpContext ctx) =>
                await RunAsync(ctx, route, o, ctx.Request.RouteValues.TryGetValue("id", out var v) ? v as string : null));
        }
    }

    private static async Task RunAsync(HttpContext ctx, ApiClientRoute route, WebOptions o, string? idPath)
    {
        IResult result;
        if (!ApiResults.Authorized(ctx, o.Token))
        {
            result = ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
        }
        else
        {
            string? body = null;
            if (route.ConsumesJson || route.ReadsRawBody)
            {
                if (route.ConsumesJson && !ctx.Request.HasJsonContentType())
                {
                    throw new BadHttpRequestException("Invalid content-type parameter for 'application/json' media type.", StatusCodes.Status415UnsupportedMediaType);
                }

                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8, leaveOpen: true);
                body = await reader.ReadToEndAsync(ctx.RequestAborted);
            }

            var query = new Dictionary<string, string>(); // multi-values collapse like a comma-joined header — no current handler reads the query beyond ?token=, which Authorized already consumed
            foreach (var q in ctx.Request.Query)
            {
                query[q.Key] = q.Value.ToString();
            }

            var res = await route.Handler(new ApiRequest(route.Method, ctx.Request.Path.Value ?? "/", query, body, idPath), o.App);
            if (res.StreamBody is { } write)
            {
                // Streamed response (GET /api/logs/download): headers first, then the provider straight onto Kestrel's body —
                // same order and bytes as the old hand-written streaming lambda.
                ctx.Response.StatusCode = res.Status;
                ctx.Response.ContentType = res.ContentType;
                if (res.ContentDisposition is not null)
                {
                    ctx.Response.Headers.ContentDisposition = res.ContentDisposition;
                }

                await write(ctx.Response.Body, ctx.RequestAborted);
                return;
            }

            result = res.Body is null ? Results.StatusCode(res.Status) : ApiResults.Ok(ctx, res.Body, res.Status);
        }

        await result.ExecuteAsync(ctx); // same write path the pipeline would take for an IResult returned from a lambda — byte-for-byte today's response
    }
}
