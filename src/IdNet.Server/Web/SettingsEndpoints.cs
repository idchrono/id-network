using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Core.Settings;

namespace IdNet.Server.Web;

/// <summary>The /api/settings area (spec #236 task 02): the settings cards the Web UI edits, persisted in
/// <c>&lt;data&gt;/settings.json</c> — every env var that used to be a flag stays the boot-time hard override.
/// Shape follows the <c>GET /api/logs/level</c> precedent: the current value plus a `source` token
/// (`env` &gt; `settings` &gt; `default`), a bad body → 400 with the established `bad '&lt;field&gt;' — …` wording,
/// PUT answers the GET body (bind answers 204 — it applies on the NEXT start, there is nothing live to echo).
///
/// <c>GET/PUT /api/settings/bind</c> — the admin bind address (key <see cref="SettingsStore.WebHostKey"/>): PUT persists
/// an IP literal (400 otherwise, store untouched); Kestrel binds at construction and cannot rebind, so GET reports
/// <c>effectiveHost</c> (the running socket) and <c>restartRequired</c> until the next start serves the saved value.
///
/// <c>GET/PUT /api/settings/tls</c> — the built-in admin TLS (spec #640, keys <see cref="SettingsStore.TlsEnabledKey"/>
/// / <see cref="SettingsStore.TlsCertPathKey"/> / <see cref="SettingsStore.TlsKeyPathKey"/>): GET reports the saved
/// <c>enabled</c>, whether this process <c>serving</c>s https now, the resolved cert/key paths and — while a
/// certificate is loaded — its <c>subject</c> + <c>notAfterUtc</c>; PUT persists any subset (400 otherwise, store
/// untouched) and answers 204 — a running Kestrel cannot swap its scheme live, so <c>restartRequired</c> (saved
/// enabled ≠ serving) holds until the next start, where the pair is validated fail-closed.
///
/// <c>GET/PUT /api/settings/trust-proxy</c> — the forwarded-headers trust list (key <see cref="SettingsStore.TrustProxyKey"/>,
/// a raw JSON array of IP/CIDR entries): PUT validates the WHOLE list before anything moves, persists, and swaps the
/// <see cref="ProxyTrustState"/> snapshot — the very next request on any host keys lockout + join links on the new
/// list. Env <c>IDNET_WEB_TRUST_PROXY</c> set ⇒ hard override for the process: PUT still persists, GET reports the env
/// entries as effective with <c>source:"env"</c>.
///
/// <c>GET/PUT /api/settings/public-ip</c> — the WAN pin (key <see cref="SettingsStore.PublicIpPinKey"/>): PUT applies
/// through <see cref="WebOptions.SetPublicIp"/> (pin wins immediately for join links/configs; the SSE <c>address</c>
/// event rides the detector's Changed), null/blank clears and auto-detection resumes. Malformed → 400. Env
/// <c>IDNET_PUBLIC_IP</c> seeds the pin at boot (env &gt; settings); a runtime PUT overrides it for this process —
/// the pinned source token then reads `settings`, since the running value no longer comes from the env.
///
/// Session-gated like every other /api route (the central gate in <see cref="AuthEndpoints.UseSessionGate"/> precedes the
/// mapping). Without a wired SettingsStore (bare test hosts) bind, tls and trust-proxy answer 503 on PUT — for bind there is
/// nothing live to apply, and the trust list without persistence would silently evaporate on restart. The public-IP
/// pin keeps its own posture: the live pin applies through the wired detector even with no store (nothing to
/// evaporate for this process); the persistence step is simply skipped.</summary>
internal static class SettingsEndpoints
{
    public static void Map(WebApplication app, WebOptions o)
    {
        // ---- bind address -----------------------------------------------------------------------------
        app.MapGet("/api/settings/bind", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            return ApiResults.Ok(ctx, BindView(o));
        });

        // PUT /api/settings/bind {"host": "0.0.0.0" | null} — 204 No Content on success (the value applies at the NEXT
        // start — a running Kestrel listener cannot rebind); null/blank clears the setting (loopback again next boot).
        // Unparsable host → 400 with the store untouched.
        app.MapPut("/api/settings/bind", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Settings is null)
            {
                return ApiResults.Err(ctx, "settings are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            var (kind, raw, err) = await ReadStringAsync(ctx, "host");
            if (err is not null)
            {
                return ApiResults.Err(ctx, err, StatusCodes.Status400BadRequest);
            }

            if (kind == BodyKind.BadType || kind == BodyKind.Missing)
            {
                return ApiResults.Err(ctx, "bad 'host' — expected an IP literal (e.g. \"0.0.0.0\") or null", StatusCodes.Status400BadRequest);
            }

            string? normalized = null;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                if (!IPAddress.TryParse(raw!.Trim(), out var ip))
                {
                    return ApiResults.Err(ctx, "bad 'host' — expected an IP literal (e.g. \"0.0.0.0\", \"192.168.1.5\", \"::\")", StatusCodes.Status400BadRequest);
                }

                if (!ip.Equals(IPAddress.Any))
                {
                    if (ip.Equals(IPAddress.IPv6Any))
                    {
                        if (!Socket.OSSupportsIPv6)
                        {
                            return ApiResults.Err(ctx, "bad 'host' — :: cannot be bound on this server (IPv6 is not available)", StatusCodes.Status400BadRequest);
                        }
                    }
                    else if (!IPAddress.IsLoopback(ip))
                    {
                        if (o.ServerNode?.Current.OverlayIp is { } overlay && overlay.Equals(ip))
                        {
                            return ApiResults.Err(ctx, $"bad 'host' — {ip} is this server's mesh address, which the mesh listener already serves; use 0.0.0.0 to cover it from the primary listener, or keep loopback", StatusCodes.Status400BadRequest);
                        }

                        var localAddresses = InterfaceAddresses();
                        if (!localAddresses.Any(a => a.Equals(ip)))
                        {
                            return ApiResults.Err(ctx, $"bad 'host' — {ip} is not an address of this server (it has: {string.Join(", ", localAddresses.Select(a => a.ToString()))})", StatusCodes.Status400BadRequest);
                        }
                    }
                }

                normalized = ip.ToString(); // canonical form — the next boot parses the same bytes verbatim
            }

            o.Settings.Set(SettingsStore.WebHostKey, normalized);
            return Results.NoContent();
        });

        // ---- built-in TLS (spec #640) ---------------------------------------------------------------------
        app.MapGet("/api/settings/tls", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            return ApiResults.Ok(ctx, TlsView(o));
        });

        // PUT /api/settings/tls {"enabled": bool, "certPath"?: string|null, "keyPath"?: string|null} — persists any
        // subset of the three restart-applied keys (the card's toggle sends just `enabled`; null/blank on a path
        // clears it back to the <data>/tls/ convention). The WHOLE body validates before a byte moves, like the
        // trust-proxy list; a running Kestrel cannot swap its scheme live, so the answer is 204 and the card re-GETs
        // to show restartRequired until the next start — where the pair is validated fail-closed (TlsSettings.Load).
        app.MapPut("/api/settings/tls", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Settings is null)
            {
                return ApiResults.Err(ctx, "settings are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            JsonElement body;
            try
            {
                body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ApiResults.Json, ctx.RequestAborted);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) // bad JSON / missing content-type is the caller's error, never a 500
            {
                return ApiResults.Err(ctx, $"invalid JSON body: {e.Message}", StatusCodes.Status400BadRequest);
            }

            if (body.ValueKind != JsonValueKind.Object)
            {
                return ApiResults.Err(ctx, "a JSON body with 'enabled', 'certPath' and/or 'keyPath' is required", StatusCodes.Status400BadRequest);
            }

            // Validate the WHOLE body first, write nothing until every field parses (the trust-proxy posture).
            bool? enabled = null;
            var enabledPresent = false;
            string? certPath = null;
            var certPresent = false;
            string? keyPath = null;
            var keyPresent = false;

            if (body.TryGetProperty("enabled", out var en))
            {
                enabledPresent = true;
                if (en.ValueKind is JsonValueKind.Null)
                {
                    enabled = false; // null clears — the admin ui serves plain http again at the next start
                }
                else if (en.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    enabled = en.GetBoolean();
                }
                else
                {
                    return ApiResults.Err(ctx, "bad 'enabled' — expected true, false or null", StatusCodes.Status400BadRequest);
                }
            }

            if (body.TryGetProperty("certPath", out var cp))
            {
                certPresent = true;
                if (cp.ValueKind is JsonValueKind.Null or JsonValueKind.String && string.IsNullOrWhiteSpace(cp.GetString()))
                {
                    certPath = null; // cleared — the <data>/tls/cert.pem convention answers at the next start
                }
                else if (cp.ValueKind == JsonValueKind.String)
                {
                    certPath = cp.GetString()!.Trim();
                }
                else
                {
                    return ApiResults.Err(ctx, "bad 'certPath' — expected a file path or null", StatusCodes.Status400BadRequest);
                }
            }

            if (body.TryGetProperty("keyPath", out var kp))
            {
                keyPresent = true;
                if (kp.ValueKind is JsonValueKind.Null or JsonValueKind.String && string.IsNullOrWhiteSpace(kp.GetString()))
                {
                    keyPath = null;
                }
                else if (kp.ValueKind == JsonValueKind.String)
                {
                    keyPath = kp.GetString()!.Trim();
                }
                else
                {
                    return ApiResults.Err(ctx, "bad 'keyPath' — expected a file path or null", StatusCodes.Status400BadRequest);
                }
            }

            if (!enabledPresent && !certPresent && !keyPresent)
            {
                return ApiResults.Err(ctx, "a JSON body with 'enabled', 'certPath' and/or 'keyPath' is required", StatusCodes.Status400BadRequest);
            }

            if (enabledPresent)
            {
                o.Settings.Set(SettingsStore.TlsEnabledKey, enabled!.Value);
            }

            if (certPresent)
            {
                o.Settings.Set<string?>(SettingsStore.TlsCertPathKey, certPath);
            }

            if (keyPresent)
            {
                o.Settings.Set<string?>(SettingsStore.TlsKeyPathKey, keyPath);
            }

            return Results.NoContent(); // 204 — applies at the NEXT start; nothing live to echo (the card re-GETs)
        });

        // ---- trust proxy ------------------------------------------------------------------------------
        app.MapGet("/api/settings/trust-proxy", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            return ApiResults.Ok(ctx, TrustView(o));
        });

        // PUT /api/settings/trust-proxy ["10.0.0.0/24", "127.0.0.1"] — a raw JSON array of IP/CIDR entries (empty = trust
        // nothing). The whole list validates before anything moves; on success it is persisted AND the live snapshot
        // swaps, so the NEXT request's login-lockout bucket / join-link origin already follows it — no restart. While the
        // env hard-overrides the snapshot only persists (GET keeps reporting source:"env").
        app.MapPut("/api/settings/trust-proxy", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Settings is null)
            {
                return ApiResults.Err(ctx, "settings are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            JsonElement body;
            try
            {
                body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ApiResults.Json, ctx.RequestAborted);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) // bad JSON / missing content-type is the caller's error, never a 500
            {
                return ApiResults.Err(ctx, "a JSON array of IP/CIDR entries is required", StatusCodes.Status400BadRequest);
            }

            if (body.ValueKind != JsonValueKind.Array || body.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
            {
                return ApiResults.Err(ctx, "bad 'entries' — expected a JSON array of IP/CIDR strings (e.g. [\"10.0.0.0/24\"])", StatusCodes.Status400BadRequest);
            }

            var entries = body.EnumerateArray().Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0).ToArray();
            ProxyTrust parsed;
            try
            {
                parsed = ProxyTrust.Parse(entries); // validates the WHOLE list before persisting a byte
            }
            catch (FormatException e)
            {
                return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest);
            }

            o.Settings.Set(SettingsStore.TrustProxyKey, entries);
            if (TrustProxyArg.Entries(Environment.GetEnvironmentVariable(TrustProxyArg.EnvVar)) is null)
            {
                o.TrustProxy?.SetEffective(parsed); // env-pinned ⇒ the snapshot stands; the PUT only persisted
            }

            return ApiResults.Ok(ctx, TrustView(o));
        });

        // ---- public IP pin ------------------------------------------------------------------------------
        app.MapGet("/api/settings/public-ip", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            return ApiResults.Ok(ctx, PublicIpView(o));
        });

        // PUT /api/settings/public-ip {"ip": "203.0.113.9" | null} — IPv4 only (the detector's own rule: it may be a
        // CGNAT/LAN address on purpose, IPv6 is not dial-able by the mesh). Success answers the GET shape; the pin wins
        // for join links + client configs from this very response on, and clearing falls back to auto-detection
        // immediately (an immediate http probe kicks under PublicAddress.SetPin).
        app.MapPut("/api/settings/public-ip", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var (kind, raw, err) = await ReadStringAsync(ctx, "ip");
            if (err is not null)
            {
                return ApiResults.Err(ctx, err, StatusCodes.Status400BadRequest);
            }

            if (kind == BodyKind.BadType || kind == BodyKind.Missing)
            {
                return ApiResults.Err(ctx, "bad 'ip' — expected an IPv4 address string or null", StatusCodes.Status400BadRequest);
            }

            string? pin = null;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                if (!IPAddress.TryParse(raw!.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                {
                    return ApiResults.Err(ctx, "bad 'ip' — expected an IPv4 address (e.g. \"203.0.113.9\")", StatusCodes.Status400BadRequest);
                }

                pin = ip.ToString();
            }

            if (o.SetPublicIp is null)
            {
                return ApiResults.Err(ctx, "the public address detector is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            o.SetPublicIp(pin); // cannot throw: the value is validated above and SetPin re-validates identically
            o.Settings?.Set(SettingsStore.PublicIpPinKey, pin);
            return ApiResults.Ok(ctx, PublicIpView(o));
        });
    }

    // ---- views ---------------------------------------------------------------------------------------------

    /// <summary>The bind card: <c>host</c> = what the next start will bind (the saved value, else the running one),
    /// <c>effectiveHost</c> = the socket that answers today, <c>restartRequired</c> = the two disagree, and
    /// <c>bindError</c> = why the saved value could not be bound this boot (omitted unless it IS this boot's failed
    /// value). A garbage saved value (hand-edit) reads as unset — the exact precedence the boot resolver applies.</summary>
    private static object BindView(WebOptions o)
    {
        var saved = o.Settings?.Get<string?>(SettingsStore.WebHostKey, null);
        var parsed = !string.IsNullOrWhiteSpace(saved) && IPAddress.TryParse(saved!.Trim(), out var ip) ? ip : null;
        var effective = o.Host.ToString();
        var bindError = parsed is not null && o.BindFailure is { } failure && parsed.Equals(failure.Host) ? failure.Reason : null;
        return new
        {
            host = parsed?.ToString() ?? effective,
            effectiveHost = effective,
            restartRequired = parsed is not null && !parsed.Equals(o.Host),
            bindError,
        };
    }

    /// <summary>Every unicast address currently carried by this host's network interfaces, in interface order and
    /// without duplicates — the list the bind card's save validation accepts beyond wildcard and loopback.</summary>
    private static List<IPAddress> InterfaceAddresses()
    {
        var addresses = new List<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (!addresses.Any(a => a.Equals(unicast.Address)))
                {
                    addresses.Add(unicast.Address);
                }
            }
        }

        return addresses;
    }

    /// <summary>The TLS card (spec #640): <c>enabled</c> = the saved <c>tls.enabled</c> setting (what the NEXT start
    /// serves), <c>serving</c> = whether this process serves https now, <c>restartRequired</c> = the two disagree —
    /// the same saved-vs-running shape the bind card uses. <c>certPath</c>/<c>keyPath</c> are the resolved paths (the
    /// saved settings, else the <c>&lt;data&gt;/tls/</c> convention); <c>subject</c> + <c>notAfterUtc</c> ride only
    /// while a certificate is loaded (null-omitted otherwise, and entirely while the host is unwired). The pair is
    /// validated fail-closed at the next start, never here — a PUT only persists.</summary>
    private static object TlsView(WebOptions o)
    {
        var tls = o.Tls;
        var enabled = o.Settings?.Get(SettingsStore.TlsEnabledKey, false) ?? false;
        var serving = tls?.Serving ?? false;
        return new
        {
            enabled,
            serving,
            certPath = tls?.CertPath,
            keyPath = tls?.KeyPath,
            subject = tls?.Subject,
            notAfterUtc = tls?.NotAfterUtc,
            restartRequired = enabled != serving,
        };
    }

    /// <summary>The trust-proxy card: entries + source with the precedence env &gt; settings &gt; default — env read LIVE
    /// so the card keeps naming the override for the whole process even after the UI saved its own list.</summary>
    private static object TrustView(WebOptions o)
    {
        var env = TrustProxyArg.Entries(Environment.GetEnvironmentVariable(TrustProxyArg.EnvVar));
        var stored = o.Settings?.Get<string[]?>(SettingsStore.TrustProxyKey, null);
        return env is not null
            ? new { entries = env, source = "env" }
            : stored is not null
                ? new { entries = (IReadOnlyList<string>)stored, source = "settings" }
                : new { entries = Array.Empty<string>(), source = "default" };
    }

    /// <summary>The public-IP card: the live pin (omitted while auto-detecting) + where it comes from. An env pin that a
    /// runtime PUT replaced reads `settings` — the running value genuinely does now; the boot seed stays env-first, so
    /// the next start without the PUT is pinned by the env again.</summary>
    private static object PublicIpView(WebOptions o)
    {
        var live = o.ServerAddress;
        var pinned = live?.Source == "pin";
        var ip = pinned ? live!.Current : null;
        string source;
        if (!pinned)
        {
            source = "default";
        }
        else
        {
            var envPin = Environment.GetEnvironmentVariable("IDNET_PUBLIC_IP");
            source = envPin is { Length: > 0 } && IPAddress.TryParse(envPin.Trim(), out var envIp) && envIp.ToString() == ip
                ? "env"
                : "settings";
        }

        return new { ip, source };
    }

    // ---- shared body plumbing -----------------------------------------------------------------------------

    private enum BodyKind
    {
        ValueOrClear, // a string (possibly blank ⇒ clear) or an explicit null — the caller decides between set and clear
        Missing,      // no wrapper object / the field absent
        BadType,      // the field present but not a string/null
    }

    /// <summary>Reads <c>{ "&lt;field&gt;": string | null }</c> from the request body: distinguishes a malformed body
    /// (err message), a missing/non-string field (kind), and set-vs-clear. Same one-400-wording posture as
    /// PUT /api/logs/level.</summary>
    private static async Task<(BodyKind Kind, string? Raw, string? Err)> ReadStringAsync(HttpContext ctx, string field)
    {
        JsonElement body;
        try
        {
            body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ApiResults.Json, ctx.RequestAborted);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) // bad JSON / missing content-type is a bad request, not a 500
        {
            return (BodyKind.Missing, null, $"invalid JSON body: {e.Message}");
        }

        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty(field, out var v))
        {
            return (BodyKind.Missing, null, null);
        }

        return v.ValueKind switch
        {
            JsonValueKind.String => (BodyKind.ValueOrClear, v.GetString(), null),
            JsonValueKind.Null => (BodyKind.ValueOrClear, null, null),
            _ => (BodyKind.BadType, null, null),
        };
    }
}
