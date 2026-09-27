using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Core.Coordination;
using IdNet.Server.Dns;

namespace IdNet.Server.Web;

/// <summary>The /api/dns area (plan server-controlled-dns): the server is the mesh's single DNS authority. GET
/// reports the persisted settings + live listener state (served endpoint, counters, DoH errors, warnings); PUT
/// validates, persists, applies at runtime (start/stop/rebind the listener) and pushes the new policy to the served
/// network's members through IDnsPolicyBroadcaster — no dependency on a concrete server class. Wire shapes:
/// knowledge-base/web-api-contract.md.</summary>
internal static class DnsEndpoints
{
    // The full DNS settings (plan server-controlled-dns): the UI always submits the complete form, so PUT is a
    // whole-state replace, not a merge. PlainUpstream is optional ("ip" or "ip:port"); null/empty = no plain upstream.
    private sealed record DnsBody(bool Enabled, int Port, bool UseDoh, string? DohUrl, string? PlainUpstream);

    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/dns", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.DnsStore is not { } store || o.DnsCtl is not { } ctl) return ApiResults.Err(ctx, "dns is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            return ApiResults.Ok(ctx, DnsState(store, ctl));
        });

        app.MapPut("/api/dns", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            if (o.DnsStore is not { } store || o.DnsCtl is not { } ctl) return ApiResults.Err(ctx, "dns is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            var body = await ctx.Request.ReadFromJsonAsync<DnsBody>(ApiResults.Json);
            if (body is null) return ApiResults.Err(ctx, "a JSON body with the dns settings is required", StatusCodes.Status400BadRequest);
            var dohUrl = body.DohUrl?.Trim() ?? "";
            var plain = string.IsNullOrWhiteSpace(body.PlainUpstream) ? null : body.PlainUpstream.Trim();
            if (body.Port is < 1 or > 65535) return ApiResults.Err(ctx, "port must be 1..65535", StatusCodes.Status400BadRequest);
            if (body.UseDoh && (!Uri.TryCreate(dohUrl, UriKind.Absolute, out var dohUri) || dohUri.Scheme != Uri.UriSchemeHttps))
                return ApiResults.Err(ctx, "the DoH url must be an absolute https:// url", StatusCodes.Status400BadRequest);
            try { DnsController.ParsePlainUpstream(plain); }
            catch (ArgumentException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }

            var s = new DnsSettings(body.Enabled, body.Port, body.UseDoh, dohUrl, plain);
            store.Save(s); // persisted FIRST: a bind failure below must not lose the operator's intent
            var err = ctl.Apply(s);
            if (err is not null)
                return ApiResults.Err(ctx, $"{err} — the settings were saved, the listener is down until the port is fixed", StatusCodes.Status409Conflict);
            // Push the new policy to the served network's members (the endpoint may have moved or switched off).
            o.DnsBroadcast?.SendDnsPolicy(NetworkInfo.DefaultNetworkId, ctl.EndpointFor(s));
            return ApiResults.Ok(ctx, DnsState(store, ctl));
        });

        static object DnsState(DnsStore store, DnsController ctl)
        {
            var settings = store.Current;
            var ep = ctl.EndpointFor(settings);
            var warnings = new List<string>();
            if (settings.Enabled && !ctl.Running)
                warnings.Add($"DNS is enabled but the listener is not running: {ctl.LastError ?? "unknown reason"}");
            else if (settings.Enabled && ctl.Running && ep is null)
                warnings.Add("DNS is running but no endpoint is served — no gateway is registered (start the exit node), so members get no mesh DNS");
            return new
            {
                settings,
                endpoint = ep,
                warnings,
                counters = ctl.Counters,
                doh = ctl.Doh,
                lastError = ctl.LastError,
            };
        }
    }
}
