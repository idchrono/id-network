using System.Text.Json;
using IdNet.Server.Proxy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The /api/proxy area (plan server-socks5-proxy): read and change the SOCKS5 proxy the server runs on its
/// mesh IP. The password is write-only — responses carry <c>hasPassword</c>, never the plaintext, hash or salt.
/// Both routes answer 503 when the service is not wired (test-only — the shipped server always wires it).</summary>
internal static class ProxyEndpoints
{
    // Partial proxy config: nulls keep the current values; allowMode is "all" | "selected". The service throws
    // ArgumentException on invalid values, which the endpoint maps to 400.
    private sealed record ProxyConfigBody(bool? Enabled, int? Port, string? Username, string? Password, string? AllowMode, List<string>? AllowedDevices, bool? HttpEnabled, int? HttpPort);

    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/proxy", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Proxy is not { } p)
            {
                return ApiResults.Err(ctx, "the proxy is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            return ApiResults.Ok(ctx, View(p.Config, p.Status));
        });

        app.MapPut("/api/proxy", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Proxy is not { } p)
            {
                return ApiResults.Err(ctx, "the proxy is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            ProxyConfigBody? body;
            try { body = await ctx.Request.ReadFromJsonAsync<ProxyConfigBody>(ApiResults.Json); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { body = null; } // a mistyped field (e.g. "port": "x") or a missing Content-Type is the caller's error → the existing 400 below, not a 500
            if (body is null)
            {
                return ApiResults.Err(ctx, "a JSON body with the proxy settings is required", StatusCodes.Status400BadRequest);
            }

            if (body.AllowMode is not (null or "all" or "selected"))
            {
                return ApiResults.Err(ctx, $"allowMode must be \"all\" or \"selected\", got \"{body.AllowMode}\"", StatusCodes.Status400BadRequest);
            }

            ProxyAllowMode? mode = body.AllowMode switch
            {
                "all" => ProxyAllowMode.All,
                "selected" => ProxyAllowMode.Selected,
                _ => null,
            };
            try
            {
                var cfg = p.UpdateConfig(body.Enabled, body.Port, body.Username, body.Password, mode, body.AllowedDevices, body.HttpEnabled, body.HttpPort);
                return ApiResults.Ok(ctx, View(cfg, p.Status));
            }
            catch (ArgumentException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });
    }

    // The wire shape — built field by field so the stored hash can never leak through a record serialization.
    private static object View(ProxyConfig c, ProxyStatus s) => new
    {
        enabled = c.Enabled,
        port = c.Port,
        httpEnabled = c.HttpEnabled,
        httpPort = c.HttpPort,
        username = c.Username,
        hasPassword = c.Password is not null,
        allowMode = c.AllowMode == ProxyAllowMode.Selected ? "selected" : "all",
        allowedDevices = c.AllowedDevices,
        status = new
        {
            state = s.State,
            reason = s.Reason,
            listeners = s.Listeners.Select(l => new { protocol = l.Protocol, endpoint = l.Endpoint, activeConnections = l.ActiveConnections }),
        },
    };
}
