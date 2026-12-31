using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Settings;
using IdNet.Server;
using IdNet.Server.Net;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The /api/settings area (spec #236 task 02) over the REAL web host, wired the way Program.cs wires it: a real
/// <see cref="SettingsStore"/> on a temp file, a real <see cref="PublicAddress"/> detector (fake http — no network), a real
/// <see cref="ProxyTrustState"/>, the runtime pin setter. Covers each card's GET/PUT contract: bind (persist + 204 +
/// restartRequired until restart, garbage 400 store-untouched), trust-proxy (validate-all-then-move, live snapshot swap,
/// the IDNET_WEB_TRUST_PROXY env hard-override: PUT persists, GET keeps reporting env), public-ip (pin wins for
/// ServerAddress + SSE source flips to "pin", clear restores auto-detect, malformed 400, env-pinned effective state +
/// source), the env&gt;settings&gt;default source tokens, 401 without the token and the session-gate shapes. The
/// XFF-consumes-the-live-list effect itself lives in <see cref="TrustProxyTests"/>; the downloads toggle in
/// <see cref="DownloadEndpointTests"/>. Env-touching tests set/restore the variable around themselves; because the
/// handlers read the env LIVE per request, this class shares the "web-env" collection with <see cref="TrustProxyTests"/>
/// so no in-process host of a sibling class can observe the window (the assembly runs collections in parallel).</summary>
[Collection("web-env")]
public class ServerSettingsWebApiTests : IAsyncLifetime
{
    private const string Token = "settings-api-test-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly ClientStore _clients = new(null, new byte[32]);
    private readonly List<WebServer> _servers = [];
    private string _dataDir = null!;

    private string SettingsPath => Path.Combine(_dataDir, "settings.json");

    public ValueTask InitializeAsync()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-settingsapi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var w in _servers)
        {
            await w.DisposeAsync();
        }

        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private sealed record Fixture(WebServer Web, HttpClient Http, SettingsStore Settings, ProxyTrustState Trust, PublicAddress Address);

    private Fixture Start(bool withSettings = true, PublicAddress? address = null, ServerNodeState? node = null)
    {
        var settings = withSettings ? SettingsStore.Open(SettingsPath) : null;
        var trust = new ProxyTrustState(null);
        var detector = address ?? PublicAddress.Create(null, new HttpClient(new NullHttp()));
        var opts = new WebOptions(0, Token, _registry, _clients,
            ServerAddress: detector, Settings: settings, TrustProxy: trust, SetPublicIp: detector.SetPin, ServerNode: node);
        var web = new WebServer(opts);
        _servers.Add(web);
        web.Start();
        return new Fixture(web, new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) }, settings!, trust, detector);
    }

    private sealed class NullHttp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromException<HttpResponseMessage>(new HttpRequestException("offline")); // auto-detect stays "none" unless a test feeds a value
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
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    // ---- bind address ------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Bind_Defaults_To_Loopback_And_Persists_With_Restart_Required()
    {
        var f = Start();

        var g = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/bind"));
        Assert.Equal("127.0.0.1", g.GetProperty("host").GetString());          // nothing saved → the running address
        Assert.Equal("127.0.0.1", g.GetProperty("effectiveHost").GetString());
        Assert.False(g.GetProperty("restartRequired").GetBoolean());

        using (var put = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/bind", """{"host":"0.0.0.0"}""")))
        {
            Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);            // AC: 204 — the value applies at the NEXT start
        }

        Assert.Equal("0.0.0.0", JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(SettingsPath))!["settings"].GetProperty("webHost").GetString());

        var g2 = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/bind"));
        Assert.Equal("0.0.0.0", g2.GetProperty("host").GetString());           // saved — what the next boot binds
        Assert.Equal("127.0.0.1", g2.GetProperty("effectiveHost").GetString()); // the socket that answers today
        Assert.True(g2.GetProperty("restartRequired").GetBoolean());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Bind_Rejects_Non_Literal_And_Clearing_Falls_Back_To_Loopback()
    {
        var f = Start();

        foreach (var bad in new[] { """{"host":"vpn.example.com"}""", """{"host":"10.0.0.0/8"}""", """{"host":42}""", "{}" })
        {
            using var res = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/bind", bad));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        Assert.False(File.Exists(SettingsPath) && File.ReadAllText(SettingsPath).Contains("webHost")); // every rejection left the store untouched (the file may not even exist yet)

        using (var put = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/bind", """{"host":"127.0.0.2"}""")))
        {
            Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        }

        using (var clear = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/bind", """{"host":null}""")))
        {
            Assert.Equal(HttpStatusCode.NoContent, clear.StatusCode);
        }

        var g = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/bind"));
        Assert.Equal("127.0.0.1", g.GetProperty("host").GetString());
        Assert.False(g.GetProperty("restartRequired").GetBoolean());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Bind_Rejects_An_Address_This_Server_Does_Not_Have_And_Its_Own_Overlay_Ip()
    {
        var node = new ServerNodeState();
        node.SetUp(IPAddress.Parse("100.64.0.7"));
        var f = Start(node: node);

        using (var res = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/bind", """{"host":"192.0.2.1"}""")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            var error = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();
            Assert.StartsWith("bad 'host' — 192.0.2.1 is not an address of this server (it has: ", error);
        }

        Assert.False(File.Exists(SettingsPath) && File.ReadAllText(SettingsPath).Contains("webHost")); // the rejection left the store untouched

        using (var res = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/bind", """{"host":"100.64.0.7"}""")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            var error = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();
            Assert.Equal("bad 'host' — 100.64.0.7 is this server's mesh address, which the mesh listener already serves; use 0.0.0.0 to cover it from the primary listener, or keep loopback", error);
        }

        Assert.False(File.Exists(SettingsPath) && File.ReadAllText(SettingsPath).Contains("webHost"));

        // 0.0.0.0, any loopback and null stay accepted (the pre-#409 contract).
        foreach (var ok in new[] { """{"host":"0.0.0.0"}""", """{"host":"127.0.0.2"}""", """{"host":null}""" })
        {
            using var res = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/bind", ok));
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Bind_Without_Settings_Is_503_But_Get_Still_Reports_The_Socket()
    {
        var f = Start(withSettings: false);
        var g = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/bind"));
        Assert.Equal("127.0.0.1", g.GetProperty("effectiveHost").GetString());

        using var put = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/bind", """{"host":"0.0.0.0"}"""));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, put.StatusCode);
    }

    // ---- trust proxy -------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Trust_Proxy_Roundtrips_Persists_And_Swaps_The_Live_Snapshot()
    {
        var f = Start();

        var g = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/trust-proxy"));
        Assert.Empty(g.GetProperty("entries").EnumerateArray());
        Assert.Equal("default", g.GetProperty("source").GetString());

        var body = await SendAsync(f.Http, Req(HttpMethod.Put, "/api/settings/trust-proxy", """["10.0.0.0/24","127.0.0.1"]"""));
        Assert.Equal(new[] { "10.0.0.0/24", "127.0.0.1" }, body.GetProperty("entries").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("settings", body.GetProperty("source").GetString());

        // The live effect (the NEXT request keys on the new list) is proven end-to-end in TrustProxyTests; here: the snapshot moved.
        Assert.NotNull(f.Trust.Trust);
        Assert.Contains(f.Trust.Trust!.KnownNetworks, n => n.Contains(IPAddress.Parse("10.0.0.7")));

        // persisted verbatim for the next boot:
        var reopened = SettingsStore.Open(SettingsPath);
        Assert.Equal(["10.0.0.0/24", "127.0.0.1"], reopened.Get<string[]?>(SettingsStore.TrustProxyKey, null)!);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Trust_Proxy_Rejects_Garbage_Leaving_Store_And_Snapshot_Untouched()
    {
        var f = Start();
        using (var first = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/trust-proxy", """["10.0.0.0/24"]""")))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        foreach (var bad in new[] { """["not-an-ip"]""", """["10.0.0.0/999"]""", """{"entries":["10.0.0.1"]}""", """["ok","also bad"]""", "5" })
        {
            using var res = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/trust-proxy", bad));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        var g = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/trust-proxy"));
        Assert.Equal(new[] { "10.0.0.0/24" }, g.GetProperty("entries").EnumerateArray().Select(e => e.GetString())); // the whole bad list moved NOTHING
        Assert.Contains(f.Trust.Trust!.KnownNetworks, n => n.Contains(IPAddress.Parse("10.0.0.7")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Trust_Proxy_Env_Hard_Override_Persists_But_Reports_Env_As_Effective()
    {
        var previous = Environment.GetEnvironmentVariable("IDNET_WEB_TRUST_PROXY");
        Environment.SetEnvironmentVariable("IDNET_WEB_TRUST_PROXY", " 10.1.0.0/16 , 192.168.9.9 ");
        try
        {
            var f = Start();
            // Program.cs boot semantics: env set ⇒ the snapshot is the env list (parsed at startup by Program.cs).
            f.Trust.SetEffective(ProxyTrust.Parse(TrustProxyArg.Entries("10.1.0.0/16,192.168.9.9")!));

            var g = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/trust-proxy"));
            Assert.Equal("env", g.GetProperty("source").GetString());
            Assert.Equal(new[] { "10.1.0.0/16", "192.168.9.9" }, g.GetProperty("entries").EnumerateArray().Select(e => e.GetString()));

            using (var resPut = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/trust-proxy", """["10.9.9.9"]""")))
            {
                Assert.Equal(HttpStatusCode.OK, resPut.StatusCode);
            }

            var put = await SendAsync(f.Http, Req(HttpMethod.Put, "/api/settings/trust-proxy", """["10.9.9.9"]"""));
            Assert.Equal("env", put.GetProperty("source").GetString());        // the env override stands for this process…
            Assert.Equal(new[] { "10.1.0.0/16", "192.168.9.9" }, put.GetProperty("entries").EnumerateArray().Select(e => e.GetString()));

            // …but the PUT still persisted for the next boot (without the env):
            var reopened = SettingsStore.Open(SettingsPath);
            Assert.Equal(["10.9.9.9"], reopened.Get<string[]?>(SettingsStore.TrustProxyKey, null)!);
            Assert.DoesNotContain(f.Trust.Trust!.KnownProxies, p => p.Equals(IPAddress.Parse("10.9.9.9"))); // and the live snapshot did NOT move
        }
        finally
        {
            Environment.SetEnvironmentVariable("IDNET_WEB_TRUST_PROXY", previous);
        }
    }

    // ---- public IP pin ------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Public_Ip_Pin_Set_And_Clear_Win_Immediately_And_Persist()
    {
        var f = Start();

        var g = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/public-ip"));
        Assert.False(g.TryGetProperty("ip", out _));                            // null omitted (contract) — auto-detect running
        Assert.Equal("default", g.GetProperty("source").GetString());

        var put = await SendAsync(f.Http, Req(HttpMethod.Put, "/api/settings/public-ip", """{"ip":"203.0.113.9"}"""));
        Assert.Equal("203.0.113.9", put.GetProperty("ip").GetString());
        Assert.Equal("settings", put.GetProperty("source").GetString());
        Assert.Equal("203.0.113.9", f.Address.Current);                          // join links + configs read this immediately
        Assert.Equal("pin", f.Address.Source);                                   // SSE /api/server/address stamp the pin

        var reopened = SettingsStore.Open(SettingsPath);
        Assert.Equal("203.0.113.9", reopened.Get<string?>(SettingsStore.PublicIpPinKey, null));

        foreach (var bad in new[] { """{"ip":"not-an-ip"}""", """{"ip":"::1"}""", """{"ip":5}""", "{}" })
        {
            using var res = await f.Http.SendAsync(Req(HttpMethod.Put, "/api/settings/public-ip", bad));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        Assert.Equal("203.0.113.9", f.Address.Current);                          // the rejects changed nothing

        var cleared = await SendAsync(f.Http, Req(HttpMethod.Put, "/api/settings/public-ip", """{"ip":null}"""));
        Assert.Equal("default", cleared.GetProperty("source").GetString());
        Assert.Null(f.Address.Current);                                          // unpinned — the offline detector has nothing yet…
        Assert.Equal("none", f.Address.Source);                                  // …auto-detection owns the value again

        var reopened2 = SettingsStore.Open(SettingsPath);
        Assert.Null(reopened2.Get<string?>(SettingsStore.PublicIpPinKey, null)); // clear persisted too (null stored explicitly)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Public_Ip_Env_Pin_Reports_Env_And_A_Runtime_Put_Overrides_It_For_This_Process()
    {
        var previous = Environment.GetEnvironmentVariable("IDNET_PUBLIC_IP");
        Environment.SetEnvironmentVariable("IDNET_PUBLIC_IP", "203.0.113.1");
        try
        {
            // Program.cs boot seeding (env > settings > nothing) happened BEFORE the host came up — replicate it here:
            var f = Start(address: PublicAddress.Create("203.0.113.1", new HttpClient(new NullHttp())));
            var g = await SendAsync(f.Http, Req(HttpMethod.Get, "/api/settings/public-ip"));
            Assert.Equal("env", g.GetProperty("source").GetString());           // GET reports the env-pinned effective state
            Assert.Equal("203.0.113.1", g.GetProperty("ip").GetString());

            var put = await SendAsync(f.Http, Req(HttpMethod.Put, "/api/settings/public-ip", """{"ip":"198.51.100.4"}"""));
            Assert.Equal("198.51.100.4", put.GetProperty("ip").GetString());
            Assert.Equal("settings", put.GetProperty("source").GetString());    // the running value now comes from the UI, not the env
            Assert.Equal("198.51.100.4", f.Address.Current);

            // and clearing falls to auto-detection even while the env is set (the env only re-seeds at the next boot)
            var cleared = await SendAsync(f.Http, Req(HttpMethod.Put, "/api/settings/public-ip", """{"ip":null}"""));
            Assert.Equal("default", cleared.GetProperty("source").GetString());
            Assert.Null(f.Address.Current);
        }
        finally
        {
            Environment.SetEnvironmentVariable("IDNET_PUBLIC_IP", previous);
        }
    }

    // ---- gate ---------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Every_Settings_Route_Demands_The_Token()
    {
        var f = Start();
        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "/api/settings/bind"), (HttpMethod.Put, "/api/settings/bind"),
                     (HttpMethod.Get, "/api/settings/tls"), (HttpMethod.Put, "/api/settings/tls"),
                     (HttpMethod.Get, "/api/settings/trust-proxy"), (HttpMethod.Put, "/api/settings/trust-proxy"),
                     (HttpMethod.Get, "/api/settings/public-ip"), (HttpMethod.Put, "/api/settings/public-ip"),
                 })
        {
            using var res = await f.Http.SendAsync(new HttpRequestMessage(method, path)); // no Authorization header
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }
    }
}
