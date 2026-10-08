using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The /api/server/address endpoint (plan auto-server-address): the WAN host the server stamps into new
/// client configs and join links — pin &gt; http echo &gt; observed UDP source. Host absent = nothing detected yet:
/// POSTs fall back to the request's Host header (warned in the UI).</summary>
internal static class ServerAddressEndpoint
{
    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/server/address", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var a = o.ServerAddress;
            return ApiResults.Ok(ctx, new { host = a?.Current, source = a?.Current is null ? "none" : a.Source });
        });
    }
}
