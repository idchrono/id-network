using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdNet.Core;
using IdNet.Core.Coordination;
using IdNet.Core.Logging;
using IdNet.Core.Security;
using IdNet.Server;
using IdNet.Server.Web;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace IdNet.Tests;

/// <summary>The central session gate + /api/auth area (plan server-web-2fa-totp task 03) over real HTTP, on
/// a real <see cref="WebServer"/> host on port 0. Every test gets its OWN server + service (the shared
/// <see cref="AuthWebApiTestBase"/> harness) so lockout counters and fake clocks never bleed across tests.
/// Covers the disabled regression guard (bare token everywhere incl. SSE ?token=), the enabled matrix (admin
/// token 401, uniform login failures, session via header AND ?session=, expiry, lockout) and the route-
/// enumeration / public-surface structural guards. The security-management, JSON-body-hardening, #314 and
/// #439 tests live in <see cref="AuthWebApiSecurityTests"/> (spec #617 step 4 split).</summary>
public sealed class AuthWebApiTests : AuthWebApiTestBase
{
    // ---- 2FA disabled: today's behavior, byte-for-byte -----------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disabled_Security_Every_Preexisting_Flow_Works_With_Bare_Token()
    {
        var (svc, _, http) = StartServer();
        Assert.NotNull(svc);
        Assert.False(svc.Enabled);

        var (status, json, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(json.GetProperty("totpRequired").GetBoolean());

        foreach (var path in new[] { "/api/clients", "/api/logs" }) // real data endpoints must answer normally with the bare token…
        {
            var (s, _, raw) = await SendJsonAsync(http, HttpMethod.Get, path, bearer: Token);
            Assert.True(s == HttpStatusCode.OK, $"{path} → {(int)s} {raw}");
            Assert.DoesNotContain("unauthorized", raw);
        }

        await OpenSseStreamAsync(http, "?token=" + Token); // SSE ?token= fallback keeps working while disabled
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Without_Security_Service_Login_Is_503_Status_False_And_Legacy_Works()
    {
        var (_, _, http) = StartServer(wireSecurity: false);
        var (status, json, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(json.GetProperty("totpRequired").GetBoolean());
        Assert.Equal(AppVersion.Current, json.GetProperty("version").GetString()); // identity + freshness ride the status even with no security service wired
        Assert.True(json.GetProperty("uptimeSeconds").GetInt64() >= 0);

        var (ls, lj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/auth/login", new { token = Token, code = "123456" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ls);
        Assert.True(lj.GetProperty("error").GetString()!.Length > 0);

        var (cs, _, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/clients", bearer: Token); // byte-identical legacy path
        Assert.Equal(HttpStatusCode.OK, cs);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Status_Exposes_Version_And_Uptime_Alongside_TotpRequired()
    {
        var (_, _, http) = StartServer();
        var (status, json, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status"); // the SPA's boot probe, no credential
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(json.GetProperty("totpRequired").GetBoolean()); // existing field unchanged

        // camelCase lookups are case-sensitive, so these also pin the wire naming (plan #83 task 01).
        Assert.Equal(AppVersion.Current, json.GetProperty("version").GetString()); // same stamp the version-parity check uses; "dev" on unstamped builds
        Assert.True(json.GetProperty("uptimeSeconds").GetInt64() >= 0); // whole seconds since the process started
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Status_Uptime_Comes_From_The_Wired_Process_Clock()
    {
        var (_, _, http) = StartServer(uptime: () => TimeSpan.FromSeconds(42)); // #437: the wired clock is THE source
        var (status, json, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(42, json.GetProperty("uptimeSeconds").GetInt64()); // the clock's whole seconds — not the host's uptime (Environment.TickCount64)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Status_Uptime_Without_A_Wired_Clock_Counts_From_Web_Host_Construction()
    {
        var t0 = Stopwatch.GetTimestamp(); // #437: no clock wired (tests, embedders) — the host's fallback counts from its own construction
        var (_, _, http) = StartServer();
        var (status, json, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status");
        Assert.Equal(HttpStatusCode.OK, status);
        var uptime = json.GetProperty("uptimeSeconds").GetInt64();
        Assert.InRange(uptime, 0, (long)Stopwatch.GetElapsedTime(t0).TotalSeconds + 1); // the wire value truncates to whole seconds; +1 covers the boundary
    }

    // ---- enabled: the gate ----------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Enabled_Status_Stays_Public_But_Admin_Token_Gets_Gate_401()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        EnableTotp(svc!, clock: () => now);

        using (var anon = new HttpClient { BaseAddress = http.BaseAddress })
        {
            var res = await anon.GetAsync("/api/auth/status"); // no credential at all — must stay readable for the UI gate
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var anonBody = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
            Assert.True(anonBody.GetProperty("totpRequired").GetBoolean());
            Assert.Equal(AppVersion.Current, anonBody.GetProperty("version").GetString()); // the additive fields ride the same gate-exempt answer (plan #83 task 01)
            Assert.True(anonBody.GetProperty("uptimeSeconds").GetInt64() >= 0);
        }

        foreach (var path in new[] { "/api/clients", "/api/logs" })
        {
            var (s, j, _) = await SendJsonAsync(http, HttpMethod.Get, path, bearer: Token); // raw admin token → gate 401
            Assert.Equal(HttpStatusCode.Unauthorized, s);
            Assert.Equal("unauthorized", j.GetProperty("error").GetString());
        }

        var (qs, qj, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/clients?token=" + Token); // query form too
        Assert.Equal(HttpStatusCode.Unauthorized, qs);
        Assert.Equal("unauthorized", qj.GetProperty("error").GetString());

        using var sseReq = new HttpRequestMessage(HttpMethod.Get, "/api/events?token=" + Token); // SSE ?token= is NOT a session
        using var sseRes = await http.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Unauthorized, sseRes.StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Login_Wrong_Code_Or_Wrong_Token_Answer_Identical_Uniform_401()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);
        var code = Totp.Code(secret, now.ToUnixTimeSeconds());

        var (s1, j1, raw1) = await SendJsonAsync(http, HttpMethod.Post, "/api/auth/login", new { token = Token, code = OtherCode(code) });
        var (s2, _, raw2) = await SendJsonAsync(http, HttpMethod.Post, "/api/auth/login", new { token = "wrong-" + Token, code });

        Assert.Equal(HttpStatusCode.Unauthorized, s1);
        Assert.Equal(HttpStatusCode.Unauthorized, s2);
        Assert.Equal(raw1, raw2); // byte-identical bodies — neither response reveals which half failed
        Assert.Equal("invalid credentials", j1.GetProperty("error").GetString());
        Assert.DoesNotContain(Token, raw1); // the admin token never echoes back
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Login_Correct_Pair_Issues_Session_Authorizing_Header_And_Query()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);

        var (ls, lj, lraw) = await SendJsonAsync(http, HttpMethod.Post, "/api/auth/login",
            new { token = Token, code = Totp.Code(secret, now.ToUnixTimeSeconds()) });
        Assert.Equal(HttpStatusCode.OK, ls);
        var session = lj.GetProperty("session").GetString()!;
        Assert.False(string.IsNullOrEmpty(session));
        Assert.True(lj.GetProperty("expiresAt").GetDateTimeOffset() > now);
        Assert.DoesNotContain(Token, lraw); // login hands out the session only — never the admin token

        var (hs, _, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/clients", bearer: session);
        Assert.Equal(HttpStatusCode.OK, hs); // header Bearer <session> passes gate AND the legacy per-endpoint Authorized

        await OpenSseStreamAsync(http, "?session=" + Uri.EscapeDataString(session)); // SSE via ?session= through the gate

        var (as_, _, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/logs", bearer: Token); // raw admin token still 401
        Assert.Equal(HttpStatusCode.Unauthorized, as_);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Session_Expires_After_Idle_Ttl_And_Is_Rejected()
    {
        var t0 = DateTimeOffset.UtcNow;
        var now = t0;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);

        var (_, lj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/auth/login",
            new { token = Token, code = Totp.Code(secret, now.ToUnixTimeSeconds()) });
        var session = lj.GetProperty("session").GetString()!;

        now = t0 + SecurityService.SessionTtl - TimeSpan.FromMinutes(1); // activity inside the TTL slides expiry forward…
        var (live, _, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/clients", bearer: session);
        Assert.Equal(HttpStatusCode.OK, live);

        now += SecurityService.SessionTtl + TimeSpan.FromMinutes(1); // …then one idle window past the SLID expiry is fatal
        var (dead, dj, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/clients", bearer: session);
        Assert.Equal(HttpStatusCode.Unauthorized, dead);
        Assert.Equal("unauthorized", dj.GetProperty("error").GetString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Five_Failed_Logins_Lock_The_Source_Out_Even_For_Correct_Credentials()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);
        var goodCode = Totp.Code(secret, now.ToUnixTimeSeconds());

        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            var (s, _, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/auth/login", new { token = Token, code = OtherCode(goodCode) });
            Assert.Equal(HttpStatusCode.Unauthorized, s);
        }

        var (ls, lj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/auth/login", new { token = Token, code = goodCode });
        Assert.Equal(HttpStatusCode.TooManyRequests, ls); // lockout-first: correct credentials are refused while locked out
        Assert.True(lj.GetProperty("error").GetString()!.Length > 0);
    }

    // ---- structural guards ----------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Route_Enumeration_No_Api_Route_Bypasses_The_Gate()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, web, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);

        var apiRoutes = web.Routes.Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.NotEmpty(apiRoutes);

        foreach (var ep in apiRoutes)
        {
            var pattern = ep.RoutePattern.RawText!;
            if (AuthEndpoints.IsExempt(pattern))
            {
                Assert.Contains(pattern, new[] { "/api/auth/status", "/api/auth/login" }); // the exempt list is exactly these two
                continue;
            }

            Assert.True(AuthEndpoints.IsGatedPath(pattern), $"{pattern}: not under /api/ prefix — would bypass the gate");

            // Behavioral proof on top of the structural one: every method of every gated route answers 401-by-gate with no credential.
            var methods = ep.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } ms
                ? ms : new List<string> { "GET" };
            var path = Regex.Replace(pattern, @"\{(\*?[a-zA-Z_][a-zA-Z0-9_]*)\}", "x"); // fill route params with a dummy value
            foreach (var m in methods)
            {
                using var req = new HttpRequestMessage(new HttpMethod(m), path);
                using var res = await http.SendAsync(req);
                Assert.True(res.StatusCode == HttpStatusCode.Unauthorized,
                    $"{m} {pattern} without a session → {(int)res.StatusCode}, expected gate 401");
                var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal("unauthorized", body.GetProperty("error").GetString()); // the GATE's error, not an endpoint's
            }
        }

        // The exempt pair really is reachable without a session while enabled:
        using (var anon = new HttpClient { BaseAddress = http.BaseAddress })
        {
            Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/api/auth/status")).StatusCode);
            var (ls, lj, _) = await SendJsonAsync(anon, HttpMethod.Post, "/api/auth/login",
                new { token = Token, code = OtherCode(Totp.Code(secret, now.ToUnixTimeSeconds())) });
            Assert.Equal(HttpStatusCode.Unauthorized, ls); // login answers with ITS OWN uniform 401…
            Assert.Equal("invalid credentials", lj.GetProperty("error").GetString()); // …not the gate's "unauthorized"
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Enabled_Public_Surface_Stays_Public_Join_And_Static()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        EnableTotp(svc!, clock: () => now);

        using var anon = new HttpClient { BaseAddress = http.BaseAddress };

        var index = await anon.GetAsync("/"); // static UI catch-all serves HTML without any credential
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.Contains("text/html", index.Content.Headers.ContentType?.MediaType);
        Assert.Contains("<", await index.Content.ReadAsStringAsync());

        var join = await anon.GetAsync("/join/bogus-token-not-in-any-store"); // /join/… authenticates itself — never 401-by-gate
        Assert.NotEqual(HttpStatusCode.Unauthorized, join.StatusCode);
    }
}
