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

/// <summary>The /api/security management endpoints, JSON-body hardening, the #314 web-admin 2FA gaps and the
/// #439 fail-closed-on-unusable-security.json tests — split out of the former single AuthWebApiTests so they
/// run in their own xUnit collection (spec #617 step 4). Rides the shared <see cref="AuthWebApiTestBase"/>
/// harness: every test gets its OWN server + SecurityService in a temp data dir.</summary>
public sealed class AuthWebApiSecurityTests : AuthWebApiTestBase
{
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

        var (ds, dj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/disable", // the login spent the current
            new { code = Totp.Code(secret, now.ToUnixTimeSeconds() + Totp.PeriodSeconds) }, bearer: session); // step's code, so the next one
        Assert.Equal(HttpStatusCode.OK, ds);
        Assert.False(dj.GetProperty("enabled").GetBoolean());

        var (_, aj2, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status");
        Assert.False(aj2.GetProperty("totpRequired").GetBoolean()); // gate down again…
        var (ts, tj, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/security/status", bearer: Token);
        Assert.Equal(HttpStatusCode.OK, ts); // …and the bare token is back in charge
        Assert.False(tj.GetProperty("enabled").GetBoolean());
        Assert.False(tj.GetProperty("hasPendingSetup").GetBoolean());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

        // The proof they were COUNTED (EndLoginFailedAsync ran): correct credentials over normal JSON are now locked out.
        var (ls, lj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/auth/login", new { token = Token, code = Totp.Code(secret, now.ToUnixTimeSeconds()) });
        Assert.Equal(HttpStatusCode.TooManyRequests, ls);
        Assert.True(lj.GetProperty("error").GetString()!.Length > 0);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Create_Client_Without_Content_Type_Is_The_Name_400_Not_500()
    {
        var (_, _, http) = StartServer(joinLinks: new JoinLinkStore()); // audited non-auth site: previously escaped as 500
        var (s, j, _) = await SendRawNoContentTypeAsync(http, HttpMethod.Post, "/api/clients", "{\"name\":\"phone\"}", bearer: Token);
        Assert.Equal(HttpStatusCode.BadRequest, s); // null body → empty name → the existing DNS-safe-label 400
        Assert.Contains("DNS-safe label", j.GetProperty("error").GetString());
    }

    // ---- #314: closing the web-admin 2FA gaps ------------------------------------------------------------

    /// <summary>The test peer is always 127.0.0.1, so trusting 127.0.0.0/8 makes the X-Forwarded-For client the lockout
    /// source key (the <see cref="TrustProxyTests"/> pattern): one test can log in from many distinct sources.</summary>
    private static ProxyTrustState TrustLoopbackProxy() => new(ProxyTrust.Parse(["127.0.0.0/8"]));

    /// <summary>POSTs a login {token, code}, forwarded for <paramref name="xff"/> when given, and returns its status and body.</summary>
    private static async Task<(HttpStatusCode Status, JsonElement Json)> PostLoginAsync(HttpClient http, string? token, string? code, string? xff = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { token, code }), Encoding.UTF8, "application/json"),
        };
        if (xff is not null)
        {
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", xff);
        }

        using var res = await http.SendAsync(req);
        return (res.StatusCode, JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone());
    }

    private static string CodeAt(byte[] secret, DateTimeOffset at) => Totp.Code(secret, at.ToUnixTimeSeconds());

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Confirm_Kills_Sessions_Minted_While_Two_Factor_Was_Off()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);

        var (ps, pj) = await PostLoginAsync(http, Token, code: null); // 2FA off: the leaked-token case — the token alone mints S
        Assert.Equal(HttpStatusCode.OK, ps);
        var preSession = pj.GetProperty("session").GetString()!;
        Assert.Equal(1, svc!.ActiveSessions);

        var (_, sj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/setup", bearer: Token);
        Assert.True(Totp.TryBase32Decode(sj.GetProperty("secretBase32").GetString()!, out var secret));
        var code = CodeAt(secret, now);
        var (cs, _, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/confirm", new { code }, bearer: Token);
        Assert.Equal(HttpStatusCode.OK, cs);

        var (stale, staleJson, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/clients", bearer: preSession);
        Assert.Equal(HttpStatusCode.Unauthorized, stale); // S did not survive the gate going up
        Assert.Equal("unauthorized", staleJson.GetProperty("error").GetString());

        var (ls, lj) = await PostLoginAsync(http, Token, code); // a session minted with token + code after confirm works
        Assert.Equal(HttpStatusCode.OK, ls);
        var (fresh, _, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/clients", bearer: lj.GetProperty("session").GetString());
        Assert.Equal(HttpStatusCode.OK, fresh);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Twelve_Concurrent_Wrong_Code_Logins_From_One_Source_Get_At_Most_Five_Evaluated()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);
        var wrong = WrongFor(secret, now);

        // All twelve are in flight at once (each failure is held for the 1 s uniform delay), so a check-then-record
        // lockout would evaluate every one of them.
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => PostLoginAsync(http, Token, wrong)));

        Assert.All(results, r => Assert.True(r.Status is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests, $"unexpected {(int)r.Status}"));
        Assert.InRange(results.Count(r => r.Status == HttpStatusCode.Unauthorized), 1, SecurityService.LockoutFailures);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Ipv6_Sources_In_One_64_Share_A_Lockout_Bucket_And_The_Next_64_Does_Not()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now, trust: TrustLoopbackProxy());
        var secret = EnableTotp(svc!, clock: () => now);
        var wrong = WrongFor(secret, now);

        var failures = await Task.WhenAll(Enumerable.Range(1, SecurityService.LockoutFailures)
            .Select(i => PostLoginAsync(http, "wrong-" + Token, wrong, xff: $"2001:db8:0:1::{i}"))); // five interface ids, one /64
        Assert.All(failures, f => Assert.Equal(HttpStatusCode.Unauthorized, f.Status));

        var code = CodeAt(secret, now);
        var (neighbour, _) = await PostLoginAsync(http, Token, code, xff: "2001:db8:0:1::99");
        Assert.Equal(HttpStatusCode.TooManyRequests, neighbour); // a fresh address in the same /64 is locked out, even with valid credentials

        var (other, _) = await PostLoginAsync(http, Token, code, xff: "2001:db8:0:2::1");
        Assert.Equal(HttpStatusCode.OK, other); // the next /64 is its own bucket and is evaluated normally
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Ten_Wrong_Codes_With_The_Right_Token_Across_Sources_Suspend_Login_For_Fifteen_Minutes()
    {
        var now = DateTimeOffset.UtcNow;
        var lines = new ConcurrentQueue<string>(); // the sink runs on request threads
        var (svc, _, http) = StartServer(clock: () => now, trust: TrustLoopbackProxy(), log: (lvl, msg) => lines.Enqueue($"{lvl}:{msg}"));
        var secret = EnableTotp(svc!, clock: () => now);
        var wrong = WrongFor(secret, now);

        // One failure per source, so no per-source lockout ever trips — only the server-wide budget can stop the guessing.
        var guesses = await Task.WhenAll(Enumerable.Range(1, SecurityService.CodeFailureBudget)
            .Select(i => PostLoginAsync(http, Token, wrong, xff: $"203.0.113.{i}")));
        Assert.All(guesses, g => Assert.Equal(HttpStatusCode.Unauthorized, g.Status));

        var (suspended, _) = await PostLoginAsync(http, Token, CodeAt(secret, now), xff: "203.0.113.11");
        Assert.Equal(HttpStatusCode.Unauthorized, suspended); // correct token AND code: every code check is suspended

        var warn = Assert.Single(lines, l => l.StartsWith("Warn:", StringComparison.Ordinal) && l.Contains("[security]"));
        Assert.Contains("admin token is likely compromised", warn);
        Assert.DoesNotContain(wrong, warn);

        now += SecurityService.CodeSuspension;
        var (released, _) = await PostLoginAsync(http, Token, CodeAt(secret, now), xff: "203.0.113.11");
        Assert.Equal(HttpStatusCode.OK, released);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fifty_Wrong_Token_Logins_Never_Spend_The_Code_Budget()
    {
        var now = DateTimeOffset.UtcNow;
        var lines = new ConcurrentQueue<string>();
        var (svc, _, http) = StartServer(clock: () => now, trust: TrustLoopbackProxy(), log: (lvl, msg) => lines.Enqueue($"{lvl}:{msg}"));
        var secret = EnableTotp(svc!, clock: () => now);
        var wrong = WrongFor(secret, now);

        var anonymous = await Task.WhenAll(Enumerable.Range(1, 50)
            .Select(i => PostLoginAsync(http, "wrong-" + Token, wrong, xff: $"198.51.100.{i}"))); // an anonymous flood from 50 sources
        Assert.All(anonymous, a => Assert.Equal(HttpStatusCode.Unauthorized, a.Status));

        var (operatorLogin, _) = await PostLoginAsync(http, Token, CodeAt(secret, now), xff: "198.51.100.51");
        Assert.Equal(HttpStatusCode.OK, operatorLogin); // the flood could not lock the operator out
        Assert.DoesNotContain(lines, l => l.StartsWith("Warn:", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Used_Login_Code_Is_Rejected_On_Replay_And_The_Next_Step_Logs_In()
    {
        var t = DateTimeOffset.UtcNow;
        var now = t;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);
        var code = CodeAt(secret, t);

        Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(http, Token, code)).Status);

        now = t + TimeSpan.FromSeconds(10); // C is still inside the ±1-step window — only the replay guard refuses it
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostLoginAsync(http, Token, code)).Status);

        now = t + TimeSpan.FromSeconds(Totp.PeriodSeconds);
        Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(http, Token, CodeAt(secret, now))).Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Wrong_Token_Never_Uses_Up_The_Code_It_Carried()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);
        var code = CodeAt(secret, now);

        Assert.Equal(HttpStatusCode.Unauthorized, (await PostLoginAsync(http, "wrong-" + Token, code)).Status); // e.g. an observer racing the operator
        Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(http, Token, code)).Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Confirm_Code_Logs_In_Once_Then_Counts_As_Used()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now); // confirms with the current step's code C
        var code = CodeAt(secret, now);

        Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(http, Token, code)).Status); // the sign-in right after enabling works…
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostLoginAsync(http, Token, code)).Status); // …and spends C
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disable_Rejects_The_Code_A_Login_Already_Used()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);
        var session = await LoginAsync(http, secret, now); // spends the current step's code C

        var (rs, rj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/disable", new { code = CodeAt(secret, now) }, bearer: session);
        Assert.Equal(HttpStatusCode.BadRequest, rs); // a sniffed login code cannot switch 2FA off
        Assert.True(rj.GetProperty("error").GetString()!.Length > 0);
        Assert.True(svc!.Enabled);

        var (ds, dj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/security/totp/disable",
            new { code = Totp.Code(secret, now.ToUnixTimeSeconds() + Totp.PeriodSeconds) }, bearer: session);
        Assert.Equal(HttpStatusCode.OK, ds);
        Assert.False(dj.GetProperty("enabled").GetBoolean());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Login_Body_Over_The_4KiB_Cap_Fails_After_The_Uniform_Delay_And_Counts_Toward_Lockout()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, _, http) = StartServer(clock: () => now);
        var secret = EnableTotp(svc!, clock: () => now);

        // Valid credentials padded to 64 KiB: only the cap can turn this into a failure.
        var oversized = JsonSerializer.Serialize(new { token = Token, code = CodeAt(secret, now), pad = new string('x', 64 * 1024) });
        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            var sw = Stopwatch.StartNew();
            using var res = await http.PostAsync("/api/auth/login", new StringContent(oversized, Encoding.UTF8, "application/json"));
            sw.Stop();
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Equal("invalid credentials", JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
            Assert.True(sw.Elapsed >= SecurityService.FailedLoginDelay - TimeSpan.FromMilliseconds(100), $"answered after {sw.Elapsed}, before the uniform delay");
        }

        var (ls, _) = await PostLoginAsync(http, Token, CodeAt(secret, now)); // the five were counted: the source is locked out
        Assert.Equal(HttpStatusCode.TooManyRequests, ls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Login_Advertising_A_50MB_Body_Is_Refused_Without_Reading_It()
    {
        var now = DateTimeOffset.UtcNow;
        var (svc, web, _) = StartServer(clock: () => now);
        EnableTotp(svc!, clock: () => now);
        var server = new Uri(web.BaseUrl);

        // Raw socket: announce 50 MB and send no body byte at all. A handler that read the body would wait for it forever.
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(server.Host, server.Port);
        var stream = tcp.GetStream();
        var head = $"POST /api/auth/login HTTP/1.1\r\nHost: {server.Authority}\r\nContent-Type: application/json\r\nContent-Length: {50L * 1024 * 1024}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));

        using var reader = new StreamReader(stream, Encoding.ASCII);
        var statusLine = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.StartsWith("HTTP/1.1 401", statusLine);
    }

    // ---- #439: fail-closed on an unusable security.json -----------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unreadable_Security_File_Keeps_The_Gate_Up_And_Answers_Login_503()
    {
        // Seed a corrupt security.json before the service is built — the fail-closed state (#439).
        var (svc, _, http) = StartServer(seedSecurity: "{ this is not json");
        Assert.NotNull(svc);
        Assert.True(svc!.Enabled); // gate is up
        Assert.NotNull(svc.LoadError); // fail-closed state is active

        // Status shows totpRequired: true — the gate is up even though the file is corrupt.
        var (status, json, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/auth/status");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(json.GetProperty("totpRequired").GetBoolean());

        // Bare admin token gets gate 401 — the fail-open is gone.
        var (cs, _, _) = await SendJsonAsync(http, HttpMethod.Get, "/api/clients", bearer: Token);
        Assert.Equal(HttpStatusCode.Unauthorized, cs);

        // Login with the right token and any code → 503 with the recovery text (not 401, not 200).
        var (ls, lj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/auth/login", new { token = Token, code = "123456" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ls);
        var errorMsg = lj.GetProperty("error").GetString()!;
        Assert.Contains("unreadable", errorMsg);
        Assert.Contains("security.json", errorMsg);

        // Login with a wrong token → same 503 (no oracle: the answer does not reveal whether the token was right).
        var (ws, wj, _) = await SendJsonAsync(http, HttpMethod.Post, "/api/auth/login", new { token = "wrong-" + Token, code = "123456" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ws);
        Assert.Equal(errorMsg, wj.GetProperty("error").GetString()); // byte-identical — no token oracle
    }
}
