using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdNet.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace IdNet.Server.Web;

/// <summary>The /api/auth area + the authenticated /api/security management surface (task 04) + the CENTRAL session gate
/// (plan server-web-2fa-totp task 03), mapped inside <c>WebServer.MapRoutes</c> so the loopback host and any mesh host get
/// identical routes and an identical gate.
///
/// The gate (<see cref="UseSessionGate"/>) is one middleware installed before every endpoint mapping: while TOTP is
/// enabled it accepts a request whose path starts with <c>/api/</c> only on a live session (Authorization: Bearer or
/// the SSE-friendly <c>?session=</c> query), marks the context so the legacy per-endpoint
/// <c>ApiResults.Authorized(ctx, o.Token)</c> calls pass unchanged, and otherwise answers 401 — no future endpoint can
/// forget to opt in because enforcement precedes routing entirely. With the security service absent or disabled nothing
/// here runs beyond one flag check: today's bare-token behavior stays byte-for-byte intact. Exempt API paths are exactly
/// status + login (the raw admin token authenticates ONLY login); the static UI catch-all and <c>/join/…</c> never match
/// the <c>/api/</c> prefix and stay public regardless of 2FA state (join links authenticate themselves).
/// Never log or echo a token, code or session from this file.</summary>
internal static class AuthEndpoints
{
    /// <summary>The only two /api/ paths the gate lets through unauthenticated; compared case-insensitively like routing is.</summary>
    private static readonly string[] ExemptPaths = ["/api/auth/status", "/api/auth/login"];

    /// <summary>Login body cap (#314): a body is two short strings, and the read happens before any credential check.</summary>
    private const long MaxLoginBodyBytes = 4096;

    /// <summary>True for the two auth routes the gate exempts (route-enumeration guard test reads this list).</summary>
    public static bool IsExempt(string path) => ExemptPaths.Any(p => string.Equals(path, p, StringComparison.OrdinalIgnoreCase));

    /// <summary>True iff the gate must see a live session for this request path: everything under <c>/api/</c> except the
    /// exempt pair — so any route added under that prefix inherits enforcement with no per-endpoint work.</summary>
    public static bool IsGatedPath(string path) =>
        path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) && !IsExempt(path);

    /// <summary>Installs the gate middleware. MUST be called before ANY endpoint mapping in MapRoutes so every route on
    /// this host — mapped now or later — runs behind it (the raw admin token alone never passes while TOTP is enabled).</summary>
    public static void UseSessionGate(WebApplication app, WebOptions o)
    {
        app.Use(async (ctx, next) =>
        {
            var security = o.Security;
            if (security is not { Enabled: true })
            {
                await next(); // service absent or 2FA off: today's behavior exactly — endpoints keep their own token checks
                return;
            }

            var path = ctx.Request.Path.HasValue ? ctx.Request.Path.Value! : "/";
            if (!IsGatedPath(path))
            {
                await next(); // auth routes, /join/…, static UI: public by design
                return;
            }

            if (security.ValidateSession(SessionCredential(ctx)))
            {
                ctx.Items[ApiResults.SessionAuthorizedKey] = true; // downstream Authorized() calls honor the live session
                await next();
                return;
            }

            await ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized).ExecuteAsync(ctx);
        });
    }

    /// <summary>Maps GET /api/auth/status + POST /api/auth/login (both gate-exempt) and the four /api/security/* management
    /// routes (behind the gate like every other API path). Login answers 503 when no security service is wired (test-only
    /// shape — Program.cs always wires it); the security routes follow suit.</summary>
    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/auth/status", (HttpContext ctx) =>
            ApiResults.Ok(ctx, new
            {
                totpRequired = o.Security?.Enabled ?? false,
                version = AppVersion.Current, // the same build stamp clients verify version parity against (plan #83: UI header)
                uptimeSeconds = (long)o.Uptime!().TotalSeconds, // whole seconds on the wired process clock (#437 — the WebServer ctor guarantees one, falling back to its own construction), monotonic, never negative
            })); // public, and secret-free by construction

        app.MapPost("/api/auth/login", async (HttpContext ctx) =>
        {
            if (o.Security is not { } security)
            {
                return ApiResults.Err(ctx, "the security service is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            // Atomic admission (#314): a locked source, or one whose window failures plus attempts in flight already reach
            // the threshold, is refused before the body is read — concurrent requests cannot all get past the count.
            var source = RemoteAddress(ctx);
            if (!security.TryBeginLogin(source))
            {
                return ApiResults.Err(ctx, "too many failed logins from this address — wait before trying again", StatusCodes.Status429TooManyRequests);
            }

            var ended = false;
            try
            {
                // A login body is two short strings: cap it before the read so an unauthenticated caller cannot make the
                // server buffer megabytes. Too large (advertised or streamed) throws BadHttpRequestException → a failed login.
                if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
                {
                    bodyLimit.MaxRequestBodySize = MaxLoginBodyBytes;
                }

                LoginBody? body;
                try { body = await ctx.Request.ReadFromJsonAsync<LoginBody>(ApiResults.Json); }
                catch (Exception e) when (e is JsonException or InvalidOperationException or BadHttpRequestException) { body = null; } // malformed JSON, a missing/uninferable Content-Type OR an oversized body counts as a failed login, never a 500 that bypasses failure accounting

                // Fail-closed (#439): security.json exists but cannot be used — the gate is up, no code can be
                // accepted, and the answer must not reveal whether the token was right. End through the uniform
                // delay (counts toward the per-source lockout) and name the recovery.
                if (security.LoadError is not null)
                {
                    ended = true;
                    await security.EndLoginFailedAsync(source);
                    return ApiResults.Err(ctx,
                        $"two-factor state on this server is unreadable — sign-in is disabled until an operator on the host fixes {security.FilePath} and restarts the server",
                        StatusCodes.Status503ServiceUnavailable);
                }

                // Both halves always run: the token compare is constant-time and the code check always scans, so wrong-token
                // and wrong-code responses cost the same time and carry the same body. While 2FA is off the token alone
                // logs in (the gate ignores sessions until it goes up, and Confirm clears them when it does). A login
                // accepted before a Confirm or Disable mints no session after it: the epoch check fails it like any other.
                bool tokenOk = ConstantTimeMatches(o.Token, body?.Token);
                if (security.TryAcceptLoginCode(body?.Code, tokenOk, out var epoch)
                    && security.TryCreateSession(source, epoch) is { } created)
                {
                    ended = true;
                    security.EndLogin(source, success: true); // reset-on-success: valid credentials clear this source's failure history
                    return ApiResults.Ok(ctx, new { session = created.Token, expiresAt = created.ExpiresAt });
                }

                ended = true;
                await security.EndLoginFailedAsync(source); // uniform FailedLoginDelay before any rejection leaves
                return ApiResults.Err(ctx, "invalid credentials", StatusCodes.Status401Unauthorized);
            }
            finally
            {
                if (!ended)
                {
                    security.EndLogin(source, success: false); // an aborted or faulted request still counts as a failure
                }
            }
        });
        // ---- TOTP management (plan server-web-2fa-totp task 04) -----------------------------------------
        // Behind the central gate like every other API path: while 2FA is on these need a live session (the raw admin token
        // alone gets the gate's 401); while it is off the per-endpoint Authorized() check admits the bare token, which is
        // exactly what the enable flow needs to run before there are any sessions. Neither secret nor codes are ever logged.

        // POST /api/security/totp/setup — mint a pending secret + provisioning URI; nothing is enabled or persisted yet,
        // so walking away mid-enrollment costs nothing. SecurityService.Setup refuses while 2FA is already on (enrolling
        // over a live factor must be disable-then-setup), surfaced as 409 Conflict with its message.
        app.MapPost("/api/security/totp/setup", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Security is not { } security)
            {
                return ApiResults.Err(ctx, "the security service is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            try
            {
                var (secretBase32, otpauthUri) = security.Setup();
                return ApiResults.Ok(ctx, new { secretBase32, otpauthUri });
            }
            catch (InvalidOperationException ex)
            {
                return ApiResults.Err(ctx, ex.Message, StatusCodes.Status409Conflict);
            }
        });

        // POST /api/security/totp/confirm { code } — validate the authenticator's current code ONCE against the pending
        // secret; success promotes it and persists security.json (this instant is when 2FA turns on). A wrong or absent
        // code changes nothing so the operator can retry within their window; the message names clock drift because that
        // is what repeated inexplicable failures almost always are.
        app.MapPost("/api/security/totp/confirm", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Security is not { } security)
            {
                return ApiResults.Err(ctx, "the security service is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            CodeBody? body;
            try { body = await ctx.Request.ReadFromJsonAsync<CodeBody>(ApiResults.Json); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { body = null; } // missing Content-Type reads as "no code" → the existing 400 below, not a 500

            if (string.IsNullOrWhiteSpace(body?.Code))
            {
                return ApiResults.Err(ctx, "a JSON body with the 6-digit \"code\" from your authenticator app is required", StatusCodes.Status400BadRequest);
            }

            if (!security.Confirm(body!.Code))
            {
                return ApiResults.Err(ctx, "that code did not match — use the current one from your authenticator app"
                    + " (if it keeps failing, check for clock drift between the phone and this server: TOTP depends on both clocks)", StatusCodes.Status400BadRequest);
            }

            return ApiResults.Ok(ctx, new { enabled = true });
        });

        // POST /api/security/totp/disable { code } — a currently-valid code proves the operator still holds the device;
        // SecurityService.Disable then clears flag + secret (RAM and file) and drops every session. Wrong/absent codes change nothing.
        app.MapPost("/api/security/totp/disable", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Security is not { } security)
            {
                return ApiResults.Err(ctx, "the security service is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            CodeBody? body;
            try { body = await ctx.Request.ReadFromJsonAsync<CodeBody>(ApiResults.Json); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { body = null; } // missing Content-Type reads as "no code" → the existing 400 below, not a 500

            if (string.IsNullOrWhiteSpace(body?.Code))
            {
                return ApiResults.Err(ctx, "a JSON body with the current 6-digit \"code\" from your authenticator app is required to disable two-factor authentication", StatusCodes.Status400BadRequest);
            }

            if (!security.Disable(body!.Code))
            {
                return ApiResults.Err(ctx, "that code is not currently valid — disabling two-factor authentication requires the code your authenticator app shows right now", StatusCodes.Status400BadRequest);
            }

            return ApiResults.Ok(ctx, new { enabled = false });
        });

        // GET /api/security/status — what the Security tab renders: is 2FA on, and is a setup awaiting confirmation.
        app.MapGet("/api/security/status", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Security is not { } security)
            {
                return ApiResults.Err(ctx, "the security service is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            return ApiResults.Ok(ctx, new { enabled = security.Enabled, hasPendingSetup = security.HasPendingSetup });
        });
    }

    private sealed record LoginBody(string? Token, string? Code);

    /// <summary>Request body of the confirm/disable routes: just the 6-digit authenticator <see cref="Code"/>.</summary>
    private sealed record CodeBody(string? Code);

    /// <summary>The session credential: Authorization: Bearer first, ?session= query fallback for EventSource (SSE cannot set
    /// headers — the same reason Authorized() has its ?token= fallback). The admin token is never consulted here.</summary>
    internal static string? SessionCredential(HttpContext ctx)
    {
        if (System.Net.Http.Headers.AuthenticationHeaderValue.TryParse(ctx.Request.Headers.Authorization, out var auth)
            && string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            return auth.Parameter;
        }

        return ctx.Request.Query["session"]; // empty StringValues converts to null when absent
    }

    /// <summary>Constant-time compare against the shared admin token (same shape as ApiResults.Authorized).</summary>
    private static bool ConstantTimeMatches(string expected, string? provided) =>
        !string.IsNullOrEmpty(provided) && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected));

    /// <summary>The lockout source key of the real peer: both listeners bind explicit endpoints, so RemoteIpAddress IS the
    /// source unless the trusted-proxy list (env IDNET_WEB_TRUST_PROXY / the settings card, #236) installed forwarded-headers
    /// processing (then it was already rewritten to the client
    /// behind a trusted proxy before this runs — see WebServer.MapRoutes). IPv4-mapped IPv6 forms collapse to their IPv4
    /// text so one client can't get two buckets; an IPv4 address is its own key. An IPv6 address keys on its /64 prefix
    /// (#314, "2001:db8:0:1::/64"): one subscriber usually holds a whole /64, so per-address buckets would hand an attacker
    /// 2^64 fresh lockout budgets.</summary>
    private static string RemoteAddress(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip is null)
        {
            return "unknown";
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return ip.ToString();
        }

        var bytes = ip.GetAddressBytes();
        Array.Clear(bytes, 8, 8); // keep the network half; the interface identifier (and any scope id) is dropped
        return new System.Net.IPAddress(bytes) + "/64";
    }
}
