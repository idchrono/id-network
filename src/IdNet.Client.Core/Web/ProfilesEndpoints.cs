using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Client.Web;

/// <summary>The profiles area: CRUD + the UI's selection (which profile to connect with next, in which mode). Wire
/// shapes mirror the server admin API.</summary>
internal static class ProfilesEndpoints
{
    private sealed record SelectionBody(string? ProfileId, string? Mode);
    // No dns/doh fields (plan server-controlled-dns): the server is the DNS authority. Old UIs that still send
    // them are ignored by the deserializer and dropped on the next save. No fullTunnel either — the mode is a
    // connection-time selection (POST /api/selection), not a profile field.
    private sealed record ProfileBody(string? Name, string? Host, int? TcpPort, int? UdpPort, string? PskHex,
        bool? Stealth, string[]? LocalSubnets);

    public static void Map(WebApplication app, WebOptions o)
    {
        // ---- profiles --------------------------------------------------------------------
        app.MapGet("/api/profiles", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, o.App.GetProfiles()) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // The UI's selection: which profile to connect with next and in which mode. Persisted so a reopened window
        // restores both. The mode cannot change while the tunnel is active (409 — disconnect first); an unknown
        // target is a 400.
        app.MapPost("/api/selection", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var body = await ctx.Request.ReadFromJsonAsync<SelectionBody>(ApiResults.Json);
            var err = o.App.SetSelection(body?.ProfileId, ProfileStore.ParseMode(body?.Mode ?? "split"));
            if (err is null) return ApiResults.Ok(ctx, new { ok = true });
            var status = o.App.Engine.State != TunnelState.Idle ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest;
            return ApiResults.Err(ctx, err, status);
        });

        app.MapPost("/api/profiles", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            var b = await ctx.Request.ReadFromJsonAsync<ProfileBody>(ApiResults.Json);
            if (b is null || string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.Host))
                return ApiResults.Err(ctx, "'name' and 'host' are required", StatusCodes.Status400BadRequest);
            try { return ApiResults.Ok(ctx, new { profile = o.App.UpsertProfile(FromBody(null, b!)) }, StatusCodes.Status201Created); }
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
                return o.App.UpsertProfile(FromBody(id, b)) is { } up ? ApiResults.Ok(ctx, new { profile = up }) : ApiResults.Err(ctx, $"unknown profile '{id}'", StatusCodes.Status404NotFound);
            }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        app.MapDelete("/api/profiles/{id}", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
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
            Stealth = true,
            LocalSubnets = b.LocalSubnets is not null
                ? [.. b.LocalSubnets.Select(s => s.Trim()).Where(s => s.Length > 0)]
                : ["192.168.1.0/24"],
        };
    }
}
