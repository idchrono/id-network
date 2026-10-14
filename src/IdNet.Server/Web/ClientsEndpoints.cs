using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Core.Coordination;

namespace IdNet.Server.Web;

/// <summary>The client (device) lifecycle area: live devices, "Add device" (plan SPLIT T6), the one-time join links
/// (plan join-links — PUBLIC endpoints, the URL token IS the credential), and revoke. Wire shapes:
/// knowledge-base/server/web-api-contract.md.</summary>
internal static class ClientsEndpoints
{
    // No ServerHost field (plan auto-server-address): the address comes from the server's own detection, not the UI.
    private sealed record ClientBody(string? Name, bool Stealth);

    public static void Map(WebApplication app, WebOptions o, EmbeddedUi ui)
    {
        // ---- devices (live) + clients (configured, plan SPLIT T6) ---------------------------
        app.MapGet("/api/networks/{id}/devices", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Registry.FindNetwork(id) is null)
            {
                return ApiResults.Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            }

            return ApiResults.Ok(ctx, new { devices = o.Registry.GetDevices(id) });
        });

        // "Add device": mints the client's node keypair (its identity) server-side, stores the record, and returns
        // a ONE-TIME JOIN LINK (201, plan join-links) — the link is the credential now; the response no longer
        // carries the config, so the device's private key never reaches the admin UI or the clipboard.
        app.MapPost("/api/networks/{id}/clients", async (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Registry.FindNetwork(id) is null)
            {
                return ApiResults.Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            }

            if (o.JoinLinks is null)
            {
                return ApiResults.Err(ctx, "join links are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            var body = await ctx.Request.ReadFromJsonAsync<ClientBody>(ApiResults.Json);
            var name = body?.Name?.Trim() ?? "";
            if (!NetworkInfo.IsSafeLabel(name))
            {
                return ApiResults.Err(ctx, "'name' must be a DNS-safe label: a-z, 0-9 and '-' (1..32 chars, no leading/trailing '-')", StatusCodes.Status400BadRequest);
            }
            // The device dials the server's own WAN address (plan auto-server-address: pin > http > observed);
            // the request's Host header is only the last resort (a tunnel where the Host is a loopback) — the
            // UI shows that case as a warning, and the body field is gone from the API.
            var serverHost = o.ServerAddress?.Current ?? ctx.Request.Host.Host;
            ClientConfig cfg;
            try { cfg = o.Clients.CreateClient(id, name, body!.Stealth, serverHost); }
            catch (KeyNotFoundException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status404NotFound); }
            catch (ArgumentException e) { return ApiResults.Err(ctx, e.Message, e.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase) ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest); }
            (string Token, DateTime ExpiresAtUtc) link;
            try { link = o.JoinLinks.Create(cfg, o.JoinLinkTtl); }
            catch (InvalidOperationException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status503ServiceUnavailable); }
            var webPort = Uri.TryCreate(app.Urls.FirstOrDefault(), UriKind.Absolute, out var listen) ? listen.Port : o.Port; // resolved listen port (port 0 is real after Start), same source as WebServer.BaseUrl
            var linkUrl = $"{ctx.Request.Scheme}://{serverHost}:{webPort}/join/{link.Token}";
            return ApiResults.Ok(ctx, new
            {
                client = new { cfg.ClientId, name = cfg.Name ?? name, networkId = cfg.Network },
                joinLink = linkUrl,
                joinExpiresAtUtc = link.ExpiresAtUtc,
            }, StatusCodes.Status201Created);
        });

        // ---- one-time join links (plan join-links; PUBLIC — the URL token IS the credential, Bearer not accepted) ----
        // The page never contains config and viewing it does not consume the link; the redemption endpoint below
        // burns the token atomically. Both are no-store (the token is a bearer credential in the url). Dead links
        // (unknown/expired/used) 404 on the page too — the phone's browser lands on a 404, not a page whose buttons fail.
        app.MapGet("/join/{token}", (HttpContext ctx, string token) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (o.JoinLinks is null || !o.JoinLinks.IsLive(token))
            {
                return Results.NotFound();
            }

            if (ui.TryGet("join.html") is not { } page)
            {
                return Results.NotFound();
            }

            // Verbatim bytes — the generated single-file page reads its own token from location.pathname.
            return Results.Content(System.Text.Encoding.UTF8.GetString(page), "text/html; charset=utf-8");
        });

        app.MapGet("/join/{token}/config", (HttpContext ctx, string token) =>
        {
            if (o.JoinLinks is null)
            {
                return ApiResults.Err(ctx, "join links are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }
            // Revocation check at redemption: the record must exist and not be revoked (over IClientAdmin — no interface change).
            var (cfg, error) = o.JoinLinks.Redeem(token, (net, cid) => o.Clients.GetClients(net).Any(c => c.ClientId == cid && !c.Revoked));
            if (cfg is null)
            {
                return ApiResults.Err(ctx, error!, StatusCodes.Status404NotFound); // never logged: the token is the credential
            }

            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"idnet-{cfg.Name ?? "device"}.json\"";
            return Results.File(System.Text.Encoding.UTF8.GetBytes(cfg.ToJson()), "application/json");
        });

        // Configured clients merged with live presence (joined by nodeIdHex): the UI's clients table.
        app.MapGet("/api/networks/{id}/clients", (HttpContext ctx, string id) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Registry.FindNetwork(id) is null)
            {
                return ApiResults.Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            }

            var live = o.Registry.GetDevices(id).Where(d => !string.IsNullOrEmpty(d.NodeIdHex)).ToDictionary(d => d.NodeIdHex);
            var clients = o.Clients.GetClients(id).Select(r =>
            {
                live.TryGetValue(r.NodeIdHex, out var d);
                var exitTraffic = (o.Registry as ITrafficRegistry)?.GetExitTrafficForClient(id, r.NodeIdHex) ?? new Dictionary<string, ExitTrafficStats>();
                return new ClientStatus(r.ClientId, r.Name, r.NetworkId,
                    Online: d?.Online ?? false,
                    OverlayIp: d?.OverlayIp,
                    LastSeenUtc: d?.LastSeenUtc,
                    CreatedAtUtc: r.CreatedAtUtc,
                    Revoked: r.Revoked,
                    ClientVersion: d?.ClientVersion ?? "",
                    Gateway: d?.Gateway ?? false,
                    ExitTraffic: exitTraffic.Count > 0 ? exitTraffic : null,
                    Transport: d is { Online: true } ? d.Transport : null); // offline rows carry no transport (null-omitted)
            }).ToArray();
            return ApiResults.Ok(ctx, new { clients });
        });

        // Revoke: the store marks the record (persisted) and the server-side wiring evicts the live session.
        app.MapDelete("/api/networks/{id}/clients/{clientId}", (HttpContext ctx, string id, string clientId) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Registry.FindNetwork(id) is null)
            {
                return ApiResults.Err(ctx, $"unknown network '{id}'", StatusCodes.Status404NotFound);
            }

            return o.Clients.RevokeClient(id, clientId) ? Results.NoContent() : ApiResults.Err(ctx, $"unknown client '{clientId}'", StatusCodes.Status404NotFound);
        });
    }
}
