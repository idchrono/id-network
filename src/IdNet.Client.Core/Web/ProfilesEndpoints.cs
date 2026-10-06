using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Web;

/// <summary>The profiles area: CRUD + the UI's selection (which profile to connect with next). Wire shapes mirror
/// the server admin API.</summary>
internal static class ProfilesEndpoints
{
    // Old UIs may still send a "mode" field ("split"/"full"/"extended") — it no longer exists, so it is ignored.
    private sealed record SelectionBody(string? ProfileId);
    // DNS egress (plan client-dns-modes): dnsMode ("direct-doh" | "tunnel-doh" | "gateway") + dohProvider (preset name or
    // https URL) — omitted on an update = keep the stored values, on a create = the defaults; invalid values are a 400. The
    // legacy dns/doh* fields of pre-server-controlled-dns UIs stay ignored. No fullTunnel either — the mode is a
    // connection-time selection (POST /api/selection), not a profile field. And no localSubnets: LAN bypass is
    // machine-local routing state, configured via GET/PUT /api/routing, never per server config.
    private sealed record ProfileBody(string? Name, string? Host, int? TcpPort, int? UdpPort, string? PskHex,
        bool? Stealth, string? DnsMode = null, string? DohProvider = null);

    public static void Map(WebApplication app, WebOptions o)
    {
        // ---- profiles --------------------------------------------------------------------
        app.MapGet("/api/profiles", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, o.App.GetProfiles()) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // The UI's selection: which profile to connect with next. Persisted so a reopened window restores it. An
        // unknown target is a 400.
        app.MapPost("/api/selection", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var body = await ctx.Request.ReadFromJsonAsync<SelectionBody>(ApiResults.Json);
            var err = o.App.SetSelection(body?.ProfileId);
            if (err is null) return ApiResults.Ok(ctx, new { ok = true });
            return ApiResults.Err(ctx, err, StatusCodes.Status400BadRequest);
        });

        app.MapPost("/api/profiles", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<ProfileBody>(ApiResults.Json);
            if (b is null || string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.Host))
                return ApiResults.Err(ctx, "'name' and 'host' are required", StatusCodes.Status400BadRequest);
            try { return ApiResults.Ok(ctx, new { profile = o.App.UpsertProfile(FromBody(null, b!, null)) }, StatusCodes.Status201Created); }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        app.MapPut("/api/profiles/{id}", async (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<ProfileBody>(ApiResults.Json);
            if (b is null || string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.Host))
                return ApiResults.Err(ctx, "'name' and 'host' are required", StatusCodes.Status400BadRequest);
            try
            {
                // Identity fields (node key / client id / network / device name) are import-only — a hand edit
                // must not change WHO the device is.
                return o.App.UpsertProfile(FromBody(id, b, o.App.FindProfile(id))) is { } up ? ApiResults.Ok(ctx, new { profile = up }) : ApiResults.Err(ctx, $"unknown profile '{id}'", StatusCodes.Status404NotFound);
            }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        app.MapDelete("/api/profiles/{id}", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            return o.App.DeleteProfile(id) ? Results.NoContent() : ApiResults.Err(ctx, $"unknown profile '{id}'", StatusCodes.Status404NotFound);
        });

        static Profile FromBody(string? id, ProfileBody b, Profile? existing)
        {
            var mode = b.DnsMode is null ? ClientDnsModes.ParseOrDefault(existing?.DnsMode)
                : ClientDnsModes.TryParse(b.DnsMode) ?? throw new ArgumentException($"unknown dnsMode '{b.DnsMode}' — use direct-doh, tunnel-doh or gateway");
            var provider = string.IsNullOrWhiteSpace(b.DohProvider) ? existing?.DohProvider ?? new Profile().DohProvider : b.DohProvider.Trim();
            if (DohProviders.Resolve(provider) is null) throw new ArgumentException($"unknown DoH provider '{provider}' — use cloudflare, google, adguard or an https URL");
            return FromBodyCore(id, b) with { DnsMode = mode.ToWire(), DohProvider = provider };
        }

        static Profile FromBodyCore(string? id, ProfileBody b) => new()
        {
            Id = id ?? Guid.NewGuid().ToString("N"),
            Name = b.Name!.Trim(),
            Host = b.Host!.Trim(),
            TcpPort = b.TcpPort is > 0 and < 65536 ? b.TcpPort.Value : 7443,
            UdpPort = b.UdpPort is > 0 and < 65536 ? b.UdpPort.Value : 7443,
            PskHex = (b.PskHex ?? "").Trim(),
            Stealth = true,
        };
    }
}
