using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Security;
using IdNet.Core.Settings;
using IdNet.Server;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The built-in admin TLS over the REAL web host (spec #640): with <c>tls.enabled</c> + a valid PEM pair the
/// primary listener serves HTTPS on the existing bind + port and a plain-http request to it fails (never a silent
/// fallback); the join link and the admin origin follow the request scheme to <c>https://</c>; the TOTP gate, the
/// login lockout and the session model behave identically over TLS (no auth semantics change); and the
/// GET/PUT /api/settings/tls card surface reports the saved-vs-serving state. The throwaway self-signed pairs are
/// generated at test time (<see cref="TlsTestCertificates"/>) and accepted by the tests' own validation callback —
/// the repo carries no real certificate. The fail-closed BOOT is pinned end to end in <see cref="TlsStartupCliTests"/>;
/// the pair-validation classes in <see cref="TlsSettingsTests"/>.</summary>
public class TlsWebApiTests : IAsyncLifetime
{
    private const string Token = "tls-web-api-test-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly List<WebServer> _servers = [];
    private readonly List<X509Certificate2> _certs = [];
    private string _root = null!;

    public ValueTask InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), $"idnet-tlsweb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var w in _servers)
        {
            await w.DisposeAsync();
        }

        foreach (var c in _certs)
        {
            c.Dispose();
        }

        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    // ---- harness -----------------------------------------------------------------------------------

    private sealed record Fixture(WebServer Web, HttpClient Http, string CertPath, string KeyPath, SettingsStore? Settings, SecurityService? Security);

    /// <summary>A loopback WebServer serving HTTPS with a fresh throwaway pair (unless <paramref name="tls"/> is
    /// false), wired the way Program.cs wires it. The HttpClient trusts only the test's own throwaway pair (pinned by
    /// thumbprint), so a wrong certificate on the port would still fail the call.</summary>
    private Fixture Start(bool tls = true, bool withSettings = true, bool withSecurity = false, JoinLinkStore? joinLinks = null, string cn = "admin.example.test", Func<DateTimeOffset>? clock = null)
    {
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var settings = withSettings ? SettingsStore.Open(Path.Combine(dir, "settings.json")) : null;
        SecurityService? security = null;
        if (withSecurity)
        {
            security = new SecurityService(Path.Combine(dir, "security.json"), clock: clock);
        }

        TlsOptions tlsOptions;
        var certPath = Path.Combine(dir, "tls", "cert.pem"); // the convention the card reports while off
        var keyPath = Path.Combine(dir, "tls", "key.pem");
        X509Certificate2? cert = null;
        if (tls)
        {
            (certPath, keyPath) = TlsTestCertificates.WritePair(dir, cn);
            cert = TlsSettings.Load(certPath, keyPath, out var failure);
            Assert.Null(failure); // the pair this test mints is always healthy
            Assert.NotNull(cert);
            _certs.Add(cert);
            settings?.Set(SettingsStore.TlsEnabledKey, true); // mirror Program.cs: the setting is on AND the pair loaded
        }

        // Program.cs always wires Tls (the paths ride even while the setting is off, so the card reports them); the
        // certificate is null unless the pair loaded — the host serves https only when it is.
        tlsOptions = new TlsOptions(certPath, keyPath, cert);
        var opts = new WebOptions(0, Token, _registry, new ClientStore(null, new byte[32]), joinLinks,
            Security: security, Settings: settings)
        {
            Tls = tlsOptions,
        };
        var web = new WebServer(opts);
        _servers.Add(web);
        web.Start();

        var http = new HttpClient(new SocketsHttpHandler
        {
            // Trust exactly this test's throwaway pair (by thumbprint) — a different certificate on the port fails.
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate?.GetCertHashString() == cert?.GetCertHashString(),
            },
        })
        {
            BaseAddress = new Uri(web.BaseUrl),
            Timeout = TimeSpan.FromSeconds(30),
        };

        return new Fixture(web, http, certPath, keyPath, settings, security);
    }

    private static HttpRequestMessage Req(HttpMethod method, string path, string? json = null)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new("Bearer", Token);
        if (json is not null)
        {
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return req;
    }

    private static async Task<JsonElement> SendAsync(HttpClient http, HttpRequestMessage req)
    {
        using var res = await http.SendAsync(req);
        var raw = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, $"expected success, got {(int)res.StatusCode}: {raw}");
        return JsonDocument.Parse(raw).RootElement.Clone();
    }

    // ---- AC: https serves, plain http refuses ------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Tls_Enabled_Serves_Https_On_The_Existing_Port_And_Plain_Http_Fails()
    {
        var f = Start();

        // The resolved URL is https on the loopback bind + the (ephemeral) web port — the same bind, the same port.
        Assert.StartsWith("https://127.0.0.1:", f.Web.BaseUrl, StringComparison.Ordinal);
        var port = f.Web.BaseUrl.Split(':').Last().TrimEnd('/');

        // https answers the static UI with the trust-pinned client.
        using (var ok = await f.Http.GetAsync("/"))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Contains("mesh control", await ok.Content.ReadAsStringAsync()); // real SPA bytes, not an error page
        }

        // …and a plain-http request to the SAME port never answers — it fails at the transport, never silently served.
        using var plain = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };
        var ex = await Record.ExceptionAsync(() => plain.GetAsync("/api/auth/status"));
        Assert.NotNull(ex); // the request fails — there is no plain-http answer to read
        Assert.True(ex is HttpRequestException or SocketException or IOException,
            $"expected a transport-level refusal, got {ex.GetType().Name}: {ex.Message}");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Without_Tls_The_Same_Host_Serves_Plain_Http_As_Before()
    {
        var f = Start(tls: false);
        Assert.StartsWith("http://127.0.0.1:", f.Web.BaseUrl, StringComparison.Ordinal);
        using var ok = await f.Http.GetAsync("/api/auth/status");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    // ---- AC: the join link follows the origin to https ---------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Join_Link_From_A_Tls_Server_Is_Https()
    {
        var f = Start(joinLinks: new JoinLinkStore());
        var body = await SendAsync(f.Http, Req(HttpMethod.Post, "/api/clients", """{"name":"tls-phone"}"""));
        var link = body.GetProperty("joinLink").GetString()!;

        // Origin-based construction (ClientsEndpoints): the scheme is the request's — https under TLS, no client change.
        Assert.StartsWith($"https://127.0.0.1:", link, StringComparison.Ordinal);
        Assert.Contains("/join/", link, StringComparison.Ordinal);
    }

    // ---- AC: the auth model is identical over TLS --------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Totp_Gate_Lockout_And_Sessions_Behave_Identically_Over_Tls()
    {
        var now = DateTimeOffset.UtcNow;
        var f = Start(withSecurity: true, clock: () => now);
        var svc = f.Security!;
        Assert.NotNull(svc);

        // Enrol 2FA through the service on a FIXED clock (the web layer sees the flip through the shared instance),
        // then log in over https — the same code the confirmation used, exactly as the http gate tests mint it.
        var (secretB32, _) = svc.Setup();
        Assert.True(Totp.TryBase32Decode(secretB32, out var secret));
        Assert.True(svc.Confirm(Totp.Code(secret, now.ToUnixTimeSeconds())));
        var goodCode = Totp.Code(secret, now.ToUnixTimeSeconds());

        // The gate is up: a gated route without a session is refused 401 even with the bare admin token.
        using (var bare = new HttpRequestMessage(HttpMethod.Get, "/api/clients"))
        {
            bare.Headers.Authorization = new("Bearer", Token);
            using var res = await f.Http.SendAsync(bare);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode); // the raw token alone no longer opens /api/
        }

        // A login with token + current code returns a session that opens the gated route.
        var login = await SendAsync(f.Http, Req(HttpMethod.Post, "/api/auth/login", JsonSerializer.Serialize(new { token = Token, code = goodCode })));
        var session = login.GetProperty("session").GetString()!;
        Assert.False(string.IsNullOrEmpty(session));

        using (var withSession = new HttpRequestMessage(HttpMethod.Get, "/api/clients"))
        {
            withSession.Headers.Authorization = new("Bearer", session);
            using var res = await f.Http.SendAsync(withSession);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode); // the session opens the gate, exactly as over http
        }

        // The lockout is identical: five wrong codes lock the source, even for the correct credentials.
        for (var i = 0; i < SecurityService.LockoutFailures; i++)
        {
            using var bad = Req(HttpMethod.Post, "/api/auth/login", JsonSerializer.Serialize(new { token = Token, code = OtherCode(goodCode) }));
            using var res = await f.Http.SendAsync(bad);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        using (var locked = Req(HttpMethod.Post, "/api/auth/login", JsonSerializer.Serialize(new { token = Token, code = goodCode })))
        {
            using var res = await f.Http.SendAsync(locked);
            Assert.Equal(HttpStatusCode.TooManyRequests, res.StatusCode); // lockout-first, as over http
        }
    }

    private static string OtherCode(string code) =>
        ((int.Parse(code, System.Globalization.CultureInfo.InvariantCulture) + 123_457) % 1_000_000).ToString("D6");

    // ---- AC: the /api/settings/tls card surface ----------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Tls_View_Reports_Serving_Subject_And_Expiry_While_The_Pair_Is_Loaded()
    {
        var f = Start();
        var g = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/tls"));

        Assert.True(g.GetProperty("enabled").GetBoolean()); // tls.enabled on (the host was wired serving)
        Assert.True(g.GetProperty("serving").GetBoolean());
        Assert.False(g.GetProperty("restartRequired").GetBoolean());
        Assert.Equal(f.CertPath, g.GetProperty("certPath").GetString());
        Assert.Equal(f.KeyPath, g.GetProperty("keyPath").GetString());
        Assert.Contains("admin.example.test", g.GetProperty("subject").GetString(), StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(g.GetProperty("notAfterUtc").GetString()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Tls_View_While_Off_Reports_The_Default_Paths_And_No_Certificate()
    {
        var f = Start(tls: false);
        var g = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/tls"));

        Assert.False(g.GetProperty("enabled").GetBoolean());
        Assert.False(g.GetProperty("serving").GetBoolean());
        Assert.False(g.GetProperty("restartRequired").GetBoolean());
        Assert.EndsWith(Path.Combine("tls", "cert.pem"), g.GetProperty("certPath").GetString(), StringComparison.Ordinal);
        Assert.False(g.TryGetProperty("subject", out _)); // null-omitted while no certificate is loaded
        Assert.False(g.TryGetProperty("notAfterUtc", out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Tls_Put_Persists_The_Enabled_Flag_And_Flips_Restart_Required_Until_The_Next_Start()
    {
        var f = Start(tls: false, withSettings: true);

        using (var put = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/tls", """{"enabled":true}""")))
        {
            Assert.Equal(HttpStatusCode.NoContent, put.StatusCode); // 204 — applies at the NEXT start, nothing live to echo
        }

        Assert.True(f.Settings!.Get(SettingsStore.TlsEnabledKey, false)); // persisted for the next boot

        var g = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/tls"));
        Assert.True(g.GetProperty("enabled").GetBoolean()); // saved — what the next start serves
        Assert.False(g.GetProperty("serving").GetBoolean()); // …this process still serves http…
        Assert.True(g.GetProperty("restartRequired").GetBoolean()); // …so the two disagree until the restart
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Tls_Put_Rejects_Garbage_Leaving_The_Store_Untouched_And_Demands_A_Known_Field()
    {
        var f = Start(tls: false);

        foreach (var bad in new[] { """{"enabled":"yes"}""", """{"enabled":42}""", """{"certPath":42}""", """{"keyPath":true}""", "{}", "5" })
        {
            using var res = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/tls", bad));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // Every rejection left the store untouched: the saved flag is still off (a GET reads it back as unset).
        var g = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/tls"));
        Assert.False(g.GetProperty("enabled").GetBoolean());
        Assert.False(f.Settings!.Get(SettingsStore.TlsEnabledKey, false));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Every_Tls_Route_Demands_The_Token_And_Put_Without_Settings_Is_503()
    {
        var f = Start(tls: false, withSettings: false);
        using (var anon = await f.Http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/settings/tls")))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        }

        using var anonPutReq = new HttpRequestMessage(HttpMethod.Put, "/api/settings/tls")
        {
            Content = new StringContent("""{"enabled":true}""", Encoding.UTF8, "application/json"),
        };
        using (var anonPutRes = await f.Http.SendAsync(anonPutReq))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonPutRes.StatusCode);
        }

        // With a token but no wired store, the PUT cannot persist → 503 (the bind/trust-proxy posture).
        using var put = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/tls", """{"enabled":true}"""));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, put.StatusCode);
    }
}
