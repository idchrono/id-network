using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdNet.Core;
using IdNet.Core.Coordination;
using IdNet.Core.Security;
using IdNet.Server;
using IdNet.Server.Web;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace IdNet.Tests;

/// <summary>The central session gate + /api/auth area (plan server-web-2fa-totp task 03) over real HTTP, following the
/// ProxyWebApiTests hosting style: a real <see cref="WebServer"/> on port 0 against a directly-constructed
/// <see cref="SecurityService"/> in a temp data dir (enabled by Setup→Confirm with a code computed via <see cref="Totp.Code"/>).
/// Every test gets its OWN server + service so lockout counters and fake clocks never bleed across tests. Covers: the
/// disabled regression guard (bare token everywhere incl. SSE ?token=), the enabled matrix (admin token 401, uniform login
/// failures, session via header AND ?session=, expiry, lockout), the route-enumeration guard walking every mapped /api/
/// route from the app's DataSource, and the public surface (/join/…, static UI) staying open while enabled.</summary>
public sealed class AuthWebApiTests : IAsyncLifetime
{
    private const string Token = "auth-gate-test-token";

    private readonly List<Func<Task>> _cleanup = [];
    private string _root = null!;

    public Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), $"idnet-authweb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var f in _cleanup)
        {
            try { await f(); } catch { /* best effort */ }
        }

        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ---- harness -------------------------------------------------------------------------------

    /// <summary>A fresh loopback WebServer + SecurityService pair with an injectable clock. Pass wireSecurity:false for the
    /// no-service shape (login 503, legacy behavior). The returned HttpClient targets that server only.</summary>
    private (SecurityService? Svc, WebServer Web, HttpClient Http) StartServer(Func<DateTimeOffset>? clock = null, bool wireSecurity = true, JoinLinkStore? joinLinks = null)
    {
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var svc = new SecurityService(Path.Combine(dir, "security.json"), clock: clock);
        var web = new WebServer(new WebOptions(0, Token, new InMemoryNetworkRegistry(), new ClientStore(null, new byte[32]),
            joinLinks, Security: wireSecurity ? svc : null));
        web.Start();
        var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        _cleanup.Add(() => { http.Dispose(); return Task.CompletedTask; });
        _cleanup.Add(async () => await web.DisposeAsync());
        _cleanup.Add(() => { svc.Dispose(); return Task.CompletedTask; });
        return (svc, web, http);
    }

    /// <summary>Drives setup→confirm against the directly-held service and returns the decoded active secret so tests can
    /// mint valid codes for their (possibly fake) clock. The web layer sees the flip through the shared instance.</summary>
    private static byte[] EnableTotp(SecurityService svc, Func<DateTimeOffset> clock)
    {
        var (secretB32, _) = svc.Setup();
        Assert.True(Totp.TryBase32Decode(secretB32, out var secret));
        Assert.True(svc.Confirm(Totp.Code(secret, clock().ToUnixTimeSeconds())));
        Assert.True(svc.Enabled);
        return secret;
    }

    private static string OtherCode(string code) => // a code guaranteed different from `code` itself
        ((int.Parse(code, System.Globalization.CultureInfo.InvariantCulture) + 123_457) % 1_000_000).ToString("D6");

    private static async Task<(HttpStatusCode Status, JsonElement Json, string Raw)> SendJsonAsync(
        HttpClient http, HttpMethod method, string path, object? body = null, string? bearer = null)
    {
        using var req = new HttpRequestMessage(method, path)
        {
            Headers = { Authorization = bearer is null ? null! : new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer) },
            Content = body is null ? null : new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        using var res = await http.SendAsync(req);
        var raw = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, JsonDocument.Parse(raw).RootElement.Clone(), raw);
    }

    /// <summary>Opens the SSE stream with the given query suffix and asserts it came up as an event-stream delivering the
    /// pinned ": connected" first line; disposes the response afterwards. Caller's HttpClient must have a finite timeout —
    /// this only ever reads the immediate connect banner.</summary>
    private static async Task OpenSseStreamAsync(HttpClient http, string query)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/events" + query);
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync());
        Assert.Equal(": connected", await reader.ReadLineAsync()); // the endpoint's flush-on-connect marker
    }

    // ---- 2FA disabled: today's behavior, byte-for-byte -----------------------------------------

    [Fact]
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

        var (ps, _, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/proxy", bearer: Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ps); // …and /api/proxy keeps its own 503-not-wired answer, NOT a gate 401

        await OpenSseStreamAsync(http, "?token=" + Token); // SSE ?token= fallback keeps working while disabled
    }

    [Fact]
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

    [Fact]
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

    // ---- enabled: the gate ----------------------------------------------------------------------

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    // ---- /api/security management endpoints (plan server-web-2fa-totp task 04) -------------------

    /// <summary>A code guaranteed outside the ±1-step accept window around <paramref name="at"/> — unlike OtherCode, which
    /// only differs from the current code and could collide with an adjacent window's value.</summary>
    private static string WrongFor(byte[] secret, DateTimeOffset at)
    {
        var live = new HashSet<string>
        {
            Totp.Code(secret, (at - TimeSpan.FromSeconds(30)).ToUnixTimeSeconds()),
            Totp.Code(secret, at.ToUnixTimeSeconds()),
            Totp.Code(secret, (at + TimeSpan.FromSeconds(30)).ToUnixTimeSeconds()),
        };
        for (int i = 0; ; i++)
        {
            var candidate = i.ToString("D6");
            if (!live.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>Logs in over HTTP with token + a code minted from the active secret and returns the session bearer token.</summary>
    private static async Task<string> LoginAsync(HttpClient http, byte[] secret, DateTimeOffset now)
    {
        var (s, j, raw) = await SendJsonAsync(http, HttpMethod.Post, "/api/auth/login",
            new { token = Token, code = Totp.Code(secret, now.ToUnixTimeSeconds()) });
        Assert.True(s == HttpStatusCode.OK, $"login failed: {(int)s} {raw}");
        return j.GetProperty("session").GetString()!;
    }

    [Fact]
    public async Task Security_Setup_Then_Confirm_Flips_Auth_Status_To_Totp_Required()
    {
        var now = DateTimeOffset.UtcNow;
        var (_, _, http) = StartServer(clock: () => now); // service on its own temp security.json path, disabled at boot

        var (s0, j0, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/security/status", bearer: Token);
        Assert.Equal(HttpStatusCode.OK, s0); // bare token reaches it while 2FA is off
        Assert.False(j0.GetProperty("enabled").GetBoolean());
        Assert.False(j0.GetProperty("hasPendingSetup").GetBoolean());

        var (s1, j1, raw1) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/setup", bearer: Token);
        Assert.Equal(HttpStatusCode.OK, s1);
        var secretB32 = j1.GetProperty("secretBase32").GetString()!;
        Assert.False(string.IsNullOrEmpty(secretB32));
        Assert.StartsWith("otpauth://totp/", j1.GetProperty("otpauthUri").GetString());
        Assert.DoesNotContain(Token, raw1); // the admin token never echoes in a management response

        var (sp, jp, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/security/status", bearer: Token);
        Assert.Equal(HttpStatusCode.OK, sp);
        Assert.False(jp.GetProperty("enabled").GetBoolean());     // setup alone enrolls nothing…
        Assert.True(jp.GetProperty("hasPendingSetup").GetBoolean()); // …but the pending state is visible for the UI
        var (ap, aj, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status");
        Assert.Equal(HttpStatusCode.OK, ap);
        Assert.False(aj.GetProperty("totpRequired").GetBoolean()); // a pending setup must NOT raise the gate

        Assert.True(Totp.TryBase32Decode(secretB32, out var secret));
        var (c1, cj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/confirm",
            new { code = Totp.Code(secret, now.ToUnixTimeSeconds()) }, bearer: Token);
        Assert.Equal(HttpStatusCode.OK, c1);
        Assert.True(cj.GetProperty("enabled").GetBoolean());

        var (_, pub, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status"); // public status flipped…
        Assert.True(pub.GetProperty("totpRequired").GetBoolean());

        var session = await LoginAsync(http, secret, now); // …and from here on only sessions pass the gate
        var (s2, j2, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/security/status", bearer: session);
        Assert.Equal(HttpStatusCode.OK, s2);
        Assert.True(j2.GetProperty("enabled").GetBoolean());
        Assert.False(j2.GetProperty("hasPendingSetup").GetBoolean());
    }

    [Fact]
    public async Task Security_Confirm_Wrong_Code_Keeps_Disabled_And_Correct_Retry_Succeeds()
    {
        var now = DateTimeOffset.UtcNow;
        var (_, _, http) = StartServer(clock: () => now);
        var (_, sj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/setup", bearer: Token);
        Assert.True(Totp.TryBase32Decode(sj.GetProperty("secretBase32").GetString()!, out var secret));

        var (ws, wj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/confirm",
            new { code = WrongFor(secret, now) }, bearer: Token);
        Assert.Equal(HttpStatusCode.BadRequest, ws);
        Assert.True(wj.GetProperty("error").GetString()!.Length > 0); // { "error": msg } convention

        var (as1, aj1, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status");
        Assert.Equal(HttpStatusCode.OK, as1);
        Assert.False(aj1.GetProperty("totpRequired").GetBoolean()); // still off after a failed confirm…
        var (ps, pj, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/security/status", bearer: Token);
        Assert.Equal(HttpStatusCode.OK, ps); // …and the gate never went up, so the bare token still works
        Assert.False(pj.GetProperty("enabled").GetBoolean());
        Assert.True(pj.GetProperty("hasPendingSetup").GetBoolean()); // pending survives for an immediate retry

        var (c2, _, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/confirm",
            new { code = Totp.Code(secret, now.ToUnixTimeSeconds()) }, bearer: Token);
        Assert.Equal(HttpStatusCode.OK, c2);
        var (_, aj2, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status");
        Assert.True(aj2.GetProperty("totpRequired").GetBoolean());
    }

    [Fact]
    public async Task Security_Setup_Is_Refused_While_Enabled()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);
        var session = await LoginAsync(http, secret, now); // only a session can reach the endpoint at all while enabled

        var (s, j, raw) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/setup", bearer: session);
        Assert.Equal(HttpStatusCode.Conflict, s);
        Assert.Contains("already enabled", j.GetProperty("error").GetString());
        Assert.DoesNotContain("secretBase32", raw); // refused setup mints nothing — no secret material in the body
        Assert.True(svc!.Enabled);                   // and the live factor is untouched
    }

    [Fact]
    public async Task Security_Disable_Requires_Valid_Code_And_Flips_Back()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);
        var session = await LoginAsync(http, secret, now);

        var (ws, wj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/disable",
            new { code = WrongFor(secret, now) }, bearer: session);
        Assert.Equal(HttpStatusCode.BadRequest, ws);
        Assert.True(wj.GetProperty("error").GetString()!.Length > 0);
        var (_, aj1, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status");
        Assert.True(aj1.GetProperty("totpRequired").GetBoolean()); // wrong code disabled nothing

        var (ds, dj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/disable",
            new { code = Totp.Code(secret, now.ToUnixTimeSeconds()) }, bearer: session);
        Assert.Equal(HttpStatusCode.OK, ds);
        Assert.False(dj.GetProperty("enabled").GetBoolean());

        var (_, aj2, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status");
        Assert.False(aj2.GetProperty("totpRequired").GetBoolean()); // gate down again…
        var (ts, tj, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/security/status", bearer: Token);
        Assert.Equal(HttpStatusCode.OK, ts); // …and the bare token is back in charge
        Assert.False(tj.GetProperty("enabled").GetBoolean());
        Assert.False(tj.GetProperty("hasPendingSetup").GetBoolean());
    }

    [Fact]
    public async Task Security_Endpoints_Anonymous_401_Always_Bare_Token_Works_When_Off()
    {
        var routes = new (HttpMethod M, string Path)[]
        {
            (HttpMethod.Post, "/api/security/totp/setup"),
            (HttpMethod.Post, "/api/security/totp/confirm"),
            (HttpMethod.Post, "/api/security/totp/disable"),
            (HttpMethod.Get, "/api/security/status"),
        };

        // 2FA off: no credential → the endpoint's own 401; bare admin token → every route answers (setup/status 200,
        // confirm/disable 400 for their missing pending state / code — never a 401).
        var (_, _, httpOff) = StartServer();
        using (var anon = new HttpClient { BaseAddress = httpOff.BaseAddress })
        {
            foreach (var (m, path) in routes)
            {
                var (s, j, _) = await SendJsonAsync(anon, m, path, body: new { });
                Assert.Equal(HttpStatusCode.Unauthorized, s);
                Assert.Equal("unauthorized", j.GetProperty("error").GetString());
            }
        }

        foreach (var (m, path) in routes)
        {
            var (s, _, _) = await SendJsonAsync(httpOff, m, path, body: new { }, bearer: Token);
            Assert.True(s != HttpStatusCode.Unauthorized, $"{m} {path} with the bare token while off → {(int)s}");
        }

        // 2FA on: neither anonymous nor raw-admin-token requests reach any security route — gate 401 on all four.
        var now = DateTimeOffset.UtcNow;
        var (svc, _, httpOn) = StartServer(clock: () => now);
        EnableTotp(svc!, clock: () => now);
        using (var anon = new HttpClient { BaseAddress = httpOn.BaseAddress })
        {
            foreach (var (m, path) in routes)
            {
                var (sa, ja, _) = await SendJsonAsync(anon, m, path, body: new { });
                Assert.Equal(HttpStatusCode.Unauthorized, sa);
                Assert.Equal("unauthorized", ja.GetProperty("error").GetString());

                var (st, jt, _) = await SendJsonAsync(httpOn, m, path, body: new { }, bearer: Token);
                Assert.Equal(HttpStatusCode.Unauthorized, st); // admin token is NOT a session anymore
                Assert.Equal("unauthorized", jt.GetProperty("error").GetString());
            }
        }
    }

    // ---- JSON-body hardening: no Content-Type must never reach a 500 (plan admin-public-exposure-hardening task 03) --

    /// <summary>Sends raw text with NO Content-Type header at all — what curl does without -H. ReadFromJsonAsync throws
    /// InvalidOperationException on such requests; the widened catches must route that into each endpoint's defined
    /// client error instead of escaping as HTTP 500.</summary>
    private static async Task<(HttpStatusCode Status, JsonElement Json, string Raw)> SendRawNoContentTypeAsync(
        HttpClient http, HttpMethod method, string path, string rawBody, string? bearer = null)
    {
        using var req = new HttpRequestMessage(method, path)
        {
            Headers = { Authorization = bearer is null ? null! : new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer) },
            Content = new StringContent(rawBody),
        };
        req.Content.Headers.ContentType = null; // strip even the default "text/plain" media type — truly header-less
        using var res = await http.SendAsync(req);
        var raw = await res.Content.ReadAsStringAsync();
        JsonElement json;
        try { json = JsonDocument.Parse(raw).RootElement.Clone(); } catch (JsonException) { json = default; } // tolerate a pre-fix empty-bodied 500 so assertions can name the status
        return (res.StatusCode, json, raw);
    }

    [Fact]
    public async Task Login_Without_Content_Type_Fails_Like_Any_Bad_Login_And_Counts_Toward_Lockout()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);

        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            var (s, j, _) = await SendRawNoContentTypeAsync(http, HttpMethod.Post, "/api/auth/login",
                "{\"token\":\"" + Token + "\",\"code\":\"123456\"}");
            Assert.Equal(HttpStatusCode.Unauthorized, s); // never a 500: body=null flows into the uniform failure path
            Assert.Equal("invalid credentials", j.GetProperty("error").GetString());
        }

        // The proof they were COUNTED (RecordFailureAsync ran): correct credentials over normal JSON are now locked out.
        var (ls, lj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/auth/login", new { token = Token, code = Totp.Code(secret, now.ToUnixTimeSeconds()) });
        Assert.Equal(HttpStatusCode.TooManyRequests, ls);
        Assert.True(lj.GetProperty("error").GetString()!.Length > 0);
    }

    [Fact]
    public async Task Security_Confirm_And_Disable_Without_Content_Type_Answer_Their_400_Not_500()
    {
        var (_, _, http) = StartServer(); // 2FA off: bare admin token reaches both endpoints; null body → missing-code branch
        foreach (var path in new[] { "/api/security/totp/confirm", "/api/security/totp/disable" })
        {
            var (s, j, raw) = await SendRawNoContentTypeAsync(http, HttpMethod.Post, path, "{\"code\":\"123456\"}", bearer: Token);
            Assert.True(s == HttpStatusCode.BadRequest, $"{path} without Content-Type → {(int)s} {raw}");
            Assert.Contains("is required", j.GetProperty("error").GetString()); // the endpoint's own defined 400 message
        }
    }

    [Fact]
    public async Task Create_Client_Without_Content_Type_Is_The_Name_400_Not_500()
    {
        var (_, _, http) = StartServer(joinLinks: new JoinLinkStore()); // audited non-auth site: previously escaped as 500
        var (s, j, _) = await SendRawNoContentTypeAsync(http, HttpMethod.Post, "/api/clients", "{\"name\":\"phone\"}", bearer: Token);
        Assert.Equal(HttpStatusCode.BadRequest, s); // null body → empty name → the existing DNS-safe-label 400
        Assert.Contains("DNS-safe label", j.GetProperty("error").GetString());
    }
}
