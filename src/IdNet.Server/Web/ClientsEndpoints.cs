using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Core.Coordination;

namespace IdNet.Server.Web;

/// <summary>The client (device) lifecycle area: configured clients merged with live presence, "Add device"
/// (plan SPLIT T6), the one-time join links (plan join-links — PUBLIC endpoints, the URL token IS the credential),
/// re-issue/replace (#81, #197) and revoke. A join link follows the origin the admin used (behind a trusted proxy: the
/// public https origin), while the client config still dials the detected WAN address. Wire shapes:
/// knowledge-base/server/web-api-contract.md.</summary>
internal static class ClientsEndpoints
{
    // No ServerHost field (plan auto-server-address): the address comes from the server's own detection, not the UI.
    private sealed record ClientBody(string? Name, bool? ApprovedGateway);

    // The re-issue endpoint's optional destructive intent (#197): a joined device's config is replaced only when the
    // caller says so. A missing or malformed body means false — the safe direction.
    private sealed record JoinLinkBody(bool? Replace);

    /// <summary>The embedded server node is a client record too, but rotating it would orphan the server's own mesh identity
    /// (its keypair lives in server-node-key.json, not in the rotated record) — never a device to regenerate. The name
    /// forms catch it before the embedded identity has loaded; the node id is the real guard once it has (#197). The
    /// suffix form is exact — a broad <c>server-</c> prefix would swallow a user device like <c>server-room</c> (#189).</summary>
    private static readonly System.Text.RegularExpressions.Regex ServerNodeSuffix = new(@"^server-[0-9a-f]{8}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool IsEmbeddedServerNode(WebOptions o, ClientRecord record) =>
        record.Name.Equals("server", StringComparison.OrdinalIgnoreCase)
        || ServerNodeSuffix.IsMatch(record.Name)
        || (o.ServerNodeId?.Invoke() is { } id && string.Equals(record.NodeIdHex, id, StringComparison.OrdinalIgnoreCase));

    public static void Map(WebApplication app, WebOptions o, EmbeddedUi ui)
    {
        // The 201 body of both link-minting endpoints (add + re-issue): client summary + one-time link + expiry.
        // The link follows the origin the admin used (scheme + Host as sent; HostString carries a port only when the
        // client sent one) — behind a trusted proxy (the trusted-proxy setting, #236) that is the public https origin. Not
        // serverHost: the WAN address is for the tunnel, the web host may only be reachable via the proxy.
        static IResult CreatedLink(HttpContext ctx, string clientId, string name, (string Token, DateTime ExpiresAtUtc) link) =>
            ApiResults.Ok(ctx, new
            {
                client = new { clientId, name, networkId = NetworkInfo.DefaultNetworkId },
                joinLink = $"{ctx.Request.Scheme}://{ctx.Request.Host}/join/{link.Token}",
                joinExpiresAtUtc = link.ExpiresAtUtc,
            }, StatusCodes.Status201Created);

        // ---- clients (configured, merged with live presence) --------------------------------
        // "Add device": mints the client's node keypair (its identity) server-side, stores the record, and returns
        // a ONE-TIME JOIN LINK (201, plan join-links) — the link is the credential now; the response no longer
        // carries the config, so the device's private key never reaches the admin UI or the clipboard.
        app.MapPost("/api/clients", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.JoinLinks is null)
            {
                return ApiResults.Err(ctx, "join links are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            ClientBody? body;
            try { body = await ctx.Request.ReadFromJsonAsync<ClientBody>(ApiResults.Json); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { body = null; } // missing Content-Type or malformed JSON → empty name → the existing 400 below, not a 500
            var name = body?.Name?.Trim() ?? "";
            if (!NetworkInfo.IsSafeLabel(name))
            {
                return ApiResults.Err(ctx, "'name' must be a DNS-safe label: a-z, 0-9 and '-' (1..32 chars, no leading/trailing '-')", StatusCodes.Status400BadRequest);
            }
            // The device dials the server's own WAN address (plan auto-server-address: pin > http);
            // the request's Host header is only the last resort (a tunnel where the Host is a loopback) — the
            // UI shows that case as a warning, and the body field is gone from the API.
            var serverHost = o.ServerAddress?.Current ?? ctx.Request.Host.Host;
            ClientConfig cfg;
            try { cfg = o.Clients.CreateClient(name, serverHost); }
            catch (ArgumentException e) { return ApiResults.Err(ctx, e.Message, e.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase) ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest); }
            (string Token, DateTime ExpiresAtUtc) link;
            try { link = o.JoinLinks.Create(cfg, o.JoinLinkTtl); }
            catch (InvalidOperationException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status503ServiceUnavailable); }
            return CreatedLink(ctx, cfg.ClientId, cfg.Name ?? name, link);
        });

        // Configured clients merged with live presence (joined by nodeIdHex): the UI's clients table.
        app.MapGet("/api/clients", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var live = o.Registry.GetDevices().Where(d => !string.IsNullOrEmpty(d.NodeIdHex)).ToDictionary(d => d.NodeIdHex);
            var clients = o.Clients.GetClients().Select(r =>
            {
                live.TryGetValue(r.NodeIdHex, out var d);
                var exitTraffic = (o.Registry as ITrafficRegistry)?.GetExitTrafficForClient(r.NodeIdHex) ?? new Dictionary<string, ExitTrafficStats>();
                return new ClientStatus(r.ClientId, r.Name,
                    Online: d?.Online ?? false,
                    OverlayIp: d?.OverlayIp,
                    LastSeenUtc: d?.LastSeenUtc,
                    CreatedAtUtc: r.CreatedAtUtc,
                    Revoked: r.Revoked,
                    ClientVersion: d?.ClientVersion ?? "",
                    Gateway: d?.Gateway ?? false,
                    GatewayClaimed: d?.GatewayClaimed ?? false, // plan #213: an unapproved claim must be visible to the UI so it can offer the toggle
                    ExitTraffic: exitTraffic.Count > 0 ? exitTraffic : null,
                    Transport: d is { Online: true } ? d.Transport : null, // offline rows carry no transport (null-omitted)
                    NodeIdHex: r.NodeIdHex, // always present — the proxy tab's device checklist keys on it
                    EverConnected: r.EverConnected || d is not null, // #197: a persisted overlay IP is the durable joined proof
                    ApprovedGateway: r.ApprovedGateway); // plan #213: the record's server-approved gateway flag — the UI toggle's source
            }).ToArray();
            return ApiResults.Ok(ctx, new { clients });
        });

        // Revoke: the store marks the record (persisted) and the server-side wiring evicts the live session. The embedded
        // server node is refused first (#315, the join-link route's #197 guard): revocation cannot be undone, and it would
        // kill the mesh listener and the mesh downloads address for good.
        app.MapDelete("/api/clients/{clientId}", (HttpContext ctx, string clientId) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Clients.GetClients().FirstOrDefault(c => c.ClientId == clientId) is { } record && IsEmbeddedServerNode(o, record))
            {
                return ApiResults.Err(ctx, "the server's embedded node is not a device — it cannot be revoked", StatusCodes.Status409Conflict);
            }

            return o.Clients.RevokeClient(clientId) ? Results.NoContent() : ApiResults.Err(ctx, $"unknown client '{clientId}'", StatusCodes.Status404NotFound);
        });

        // Rename (plan #83 item 4): control-plane metadata only — the persisted record's name changes (the UI label and
        // the DNS label of the NEXT registration); the node identity and the live session are untouched, and the live
        // device keeps answering under the name it registered with until it rejoins. 204 like DELETE (the UI refetches
        // the list); token-gated exactly like every other verb on the route.
        app.MapPatch("/api/clients/{clientId}", async (HttpContext ctx, string clientId) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            ClientBody? body;
            try { body = await ctx.Request.ReadFromJsonAsync<ClientBody>(ApiResults.Json); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { body = null; } // missing Content-Type or malformed JSON → the existing 400 below, not a 500

            // Plan server-admission-hardening #213: PATCH carries name and/or approvedGateway — a name-only body behaves
            // exactly as before (same 400/404/409 map); a body with neither field stays the 400 it always was.
            if (body is null || (body.Name is null && body.ApprovedGateway is null))
            {
                return ApiResults.Err(ctx, "'name' must be a DNS-safe label: a-z, 0-9 and '-' (1..32 chars, no leading/trailing '-')", StatusCodes.Status400BadRequest);
            }

            try
            {
                if (body.Name is not null)
                {
                    var name = body.Name.Trim();
                    if (!NetworkInfo.IsSafeLabel(name))
                    {
                        return ApiResults.Err(ctx, "'name' must be a DNS-safe label: a-z, 0-9 and '-' (1..32 chars, no leading/trailing '-')", StatusCodes.Status400BadRequest);
                    }

                    o.Clients.RenameClient(clientId, name);
                }

                if (body.ApprovedGateway is { } approved)
                {
                    o.Clients.SetApprovedGateway(clientId, approved);
                }
            }
            catch (KeyNotFoundException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status404NotFound); } // unknown id (KNFE derives from InvalidOperationException — catch order matters)
            catch (InvalidOperationException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status409Conflict); } // revoked: audit row stays as-is
            catch (ArgumentException e) { return ApiResults.Err(ctx, e.Message, e.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase) ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest); }
            return Results.NoContent();
        });

        // Re-issue (#81 item 4; #197 adds the already-connected case): mints a fresh join link for a client. A client
        // whose identity has never been used gets the old treatment — its live pending link is burned and re-minted for
        // the same config, or its never-used node keypair is rotated. A client that HAS connected keeps its clientId,
        // name, created date and overlay IP and gets a FRESH keypair only when the caller sends {"replace":true}: the
        // old config stops working immediately (its next handshake is refused as an unknown key) and the host's rotation
        // wiring evicts the live session and moves the proxy allow-list. Without that explicit intent a joined device is
        // refused before anything is burned, so the expired-link card's regenerate button can never kill a live device.
        // Same 201 shape as POST /api/clients (AddClientResponse).
        app.MapPost("/api/clients/{clientId}/join-link", async (HttpContext ctx, string clientId) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.JoinLinks is null)
            {
                return ApiResults.Err(ctx, "join links are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            var record = o.Clients.GetClients().FirstOrDefault(c => c.ClientId == clientId);
            if (record is null)
            {
                return ApiResults.Err(ctx, $"unknown client '{clientId}'", StatusCodes.Status404NotFound);
            }

            if (record.Revoked)
            {
                return ApiResults.Err(ctx, "the device was revoked — its identity is in use and cannot be rotated; add a new device instead", StatusCodes.Status409Conflict);
            }

            if (IsEmbeddedServerNode(o, record))
            {
                return ApiResults.Err(ctx, "the server's embedded node is not a device — its identity cannot be rotated", StatusCodes.Status409Conflict);
            }

            // The destructive intent is explicit; a malformed or missing body means "no replacement" (the safe direction).
            JoinLinkBody? body;
            try { body = await ctx.Request.ReadFromJsonAsync<JoinLinkBody>(ApiResults.Json); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { body = null; } // missing Content-Type or malformed JSON → no replacement
            var replace = body?.Replace == true;

            // "Has connected" = a registration persisted an overlay IP (durable across restarts) or the registry still
            // holds the node id. Checked live-or-ever BEFORE anything is burned, so a refusal changes nothing.
            var joined = record.EverConnected || o.Registry.GetDevices().Any(d => d.NodeIdHex == record.NodeIdHex);
            if (joined && !replace)
            {
                return ApiResults.Err(ctx, "the device has already connected — its current config is in use; regenerate its join link from the device row, where the replacement is confirmed", StatusCodes.Status409Conflict);
            }

            var serverHost = o.ServerAddress?.Current ?? ctx.Request.Host.Host;
            if (!joined)
            {
                // A pending link still in the store: burn + re-mint for the same config, atomically (nothing to rotate).
                var reissued = o.JoinLinks.ReissueFor(clientId, o.JoinLinkTtl);
                if (reissued is { } reused)
                {
                    return CreatedLink(ctx, record.ClientId, record.Name, reused);
                }

                // No pending link (expired / used / lost): mint a fresh identity for the never-connected client. The
                // store re-checks the durable signals (revoked — survives the registry the restart forgets).
                ClientConfig fresh;
                try { fresh = o.Clients.RotateClientIdentity(clientId, serverHost); }
                catch (KeyNotFoundException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status404NotFound); }
                catch (InvalidOperationException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status409Conflict); }
                catch (ArgumentException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
                (string Token, DateTime ExpiresAtUtc) link;
                try { link = o.JoinLinks.Create(fresh, o.JoinLinkTtl); }
                catch (InvalidOperationException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status503ServiceUnavailable); }
                return CreatedLink(ctx, record.ClientId, record.Name, link);
            }

            // Joined + confirmed: replace the identity. The rotation persists and raises the host's eviction +
            // allow-list migration synchronously, then every old token is burned and the new config's token is minted.
            ClientConfig rotated;
            try { rotated = o.Clients.RotateClientIdentity(clientId, serverHost); }
            catch (KeyNotFoundException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status404NotFound); }
            catch (InvalidOperationException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status409Conflict); } // revoked between the classify and the rotation
            catch (ArgumentException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
            (string Token, DateTime ExpiresAtUtc) replaced;
            try { replaced = o.JoinLinks.ReplaceFor(clientId, rotated, o.JoinLinkTtl); }
            catch (InvalidOperationException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status503ServiceUnavailable); } // pending cap
            return CreatedLink(ctx, record.ClientId, record.Name, replaced);
        });

        // ---- one-time join links (plan join-links; PUBLIC — the URL token IS the credential, Bearer not accepted) ----
        // The page never contains config and viewing it does not consume the link; the redemption endpoint below
        // burns the token atomically. All join routes are no-store (the token is a bearer credential in the url).
        // The page is served for DEAD tokens too (plan #81 item 2): the phone lands on the kit shell stating WHY the
        // link is dead (expired / already used / replaced / unknown, from the /status probe) instead of a bare 404.
        app.MapGet("/join/{token}", (HttpContext ctx, string token) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (o.JoinLinks is null)
            {
                return Results.NotFound(); // nothing wired: no link can be live or dead — stay silent at the http level
            }

            if (ui.TryGet("join.html") is not { } page)
            {
                return Results.NotFound();
            }

            // Verbatim bytes — the generated single-file page reads its own token from location.pathname.
            return Results.Content(System.Text.Encoding.UTF8.GetString(page), "text/html; charset=utf-8");
        });

        // Liveness probe the page uses: answers { live, reason? } and NEVER consumes — the page (and anything else
        // holding the url) can ask repeatedly without burning the device's only copy of its key.
        app.MapGet("/join/{token}/status", (HttpContext ctx, string token) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (o.JoinLinks is null)
            {
                return ApiResults.Err(ctx, "join links are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            var (live, reason) = o.JoinLinks.Status(token); // never logged: the token is the credential
            return ApiResults.Ok(ctx, new { live, reason });
        });

        app.MapGet("/join/{token}/config", (HttpContext ctx, string token) =>
        {
            if (o.JoinLinks is null)
            {
                return ApiResults.Err(ctx, "join links are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }
            // Revocation check at redemption: the record must exist and not be revoked (over IClientAdmin — no interface change).
            var (cfg, error) = o.JoinLinks.Redeem(token, cid => o.Clients.GetClients().Any(c => c.ClientId == cid && !c.Revoked));
            if (cfg is null)
            {
                return ApiResults.Err(ctx, error!, StatusCodes.Status404NotFound); // never logged: the token is the credential
            }

            ctx.Response.Headers.CacheControl = "no-store";
            // Spec #210: the update-signing public key is stamped at REDEMPTION, not minting — a key rotation (or a server that
            // minted after the link was created) hands the device the CURRENT key; null Func / no key = field omitted, v1 shape.
            var stamped = cfg with { UpdateSignPublicHex = o.UpdateSignPublicKey?.Invoke() ?? cfg.UpdateSignPublicHex };
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"idnet-{stamped.Name ?? "device"}.json\"";
            return Results.File(System.Text.Encoding.UTF8.GetBytes(stamped.ToJson()), "application/json");
        });
    }
}
