using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Client.Storage;

namespace IdNet.Client.Web;

/// <summary>The profiles area: CRUD + the UI's selection (which profile to connect with next). Wire shapes mirror
/// the server admin API.</summary>
internal static class ProfilesEndpoints
{
    // Old UIs may still send a "mode" field ("split"/"full"/"extended") — it no longer exists, so it is ignored.
    private sealed record SelectionBody(string? ProfileId);
    // dnsMode/dohProvider of a pre-move UI stay ignored too: the DNS egress choice (plan client-dns-modes) moved out of
    // the per-profile shape into GET/PUT /api/routing — machine-local state that applies to every profile, like the LAN
    // bypass. The legacy dns/doh* fields of pre-server-controlled-dns UIs stay ignored. No fullTunnel either — the mode
    // is a connection-time selection (POST /api/selection), not a profile field. A "stealth" field of an old UI is
    // accepted-and-ignored as well: sealing became unconditional (plan control-channel-stealth-always-on), so it is no
    // longer part of the profile shape and cannot be toggled here.
    private sealed record ProfileBody(string? Name, string? Host, int? TcpPort, int? UdpPort, string? PskHex);

    public static void Map(WebApplication app, WebOptions o)
    {
        // ---- profiles --------------------------------------------------------------------
        app.MapGet("/api/profiles", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, o.App.GetProfiles()) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // The UI's selection: which profile to connect with next. Persisted so a reopened window restores it. An
        // unknown target is a 400.
        app.MapPost("/api/selection", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var body = await ctx.Request.ReadFromJsonAsync<SelectionBody>(ApiResults.Json);
            var err = o.App.SetSelection(body?.ProfileId);
            if (err is null)
            {
                return ApiResults.Ok(ctx, new { ok = true });
            }

            return ApiResults.Err(ctx, err, StatusCodes.Status400BadRequest);
        });

        app.MapPost("/api/profiles", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var b = await ctx.Request.ReadFromJsonAsync<ProfileBody>(ApiResults.Json);
            if (b is null || string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.Host))
            {
                return ApiResults.Err(ctx, "'name' and 'host' are required", StatusCodes.Status400BadRequest);
            }

            try { return ApiResults.Ok(ctx, new { profile = o.App.UpsertProfile(FromBody(null, b!)) }, StatusCodes.Status201Created); }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        app.MapPut("/api/profiles/{id}", async (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var b = await ctx.Request.ReadFromJsonAsync<ProfileBody>(ApiResults.Json);
            if (b is null || string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.Host))
            {
                return ApiResults.Err(ctx, "'name' and 'host' are required", StatusCodes.Status400BadRequest);
            }

            try
            {
                // Identity fields (node key / client id / network / device name) are import-only — a hand edit
                // must not change WHO the device is.
                return o.App.UpsertProfile(FromBody(id, b)) is { } up ? ApiResults.Ok(ctx, new { profile = up }) : ApiResults.Err(ctx, $"unknown profile '{id}'", StatusCodes.Status404NotFound);
            }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        app.MapDelete("/api/profiles/{id}", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            return o.App.DeleteProfile(id) ? Results.NoContent() : ApiResults.Err(ctx, $"unknown profile '{id}'", StatusCodes.Status404NotFound);
        });

        static Profile FromBody(string? id, ProfileBody b) => new()
        {
            Id = id ?? Guid.NewGuid().ToString("N"),
            Name = b.Name!.Trim(),
            Host = b.Host!.Trim(),
            TcpPort = b.TcpPort is > 0 and < 65536 ? b.TcpPort.Value : 7443,
            UdpPort = b.UdpPort is > 0 and < 65536 ? b.UdpPort.Value : 7443,
            PskHex = (b.PskHex ?? "").Trim(),
        };
    }
}
