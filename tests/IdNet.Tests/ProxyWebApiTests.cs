using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Server;
using IdNet.Server.Proxy;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The /api/proxy surface (plan server-socks5-proxy step 4) over real HTTP, against a real
/// <see cref="ProxyService"/> in a temp data dir (no exit node attached — the listener never binds): the 401 gate,
/// the GET shape with no password/hash/salt on the wire, partial PUT semantics, the hasPassword flip, the
/// validation 400s, and the 503 not-wired convention.</summary>
public class ProxyWebApiTests : IAsyncLifetime
{
    private const string Token = "proxy-web-test-token";
    private const string Password = "correct-horse-battery";
    private const string NodeA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly ClientStore _clients = new(null, new byte[32]); // the proxy's device directory and the web admin surface
    private string _dataDir = null!;
    private ProxyService _svc = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-proxyweb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        _svc = new ProxyService(_dataDir, () => [], _clients, pbkdf2Iterations: 1_000);
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients, Proxy: _svc));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        await _svc.DisposeAsync();
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private HttpRequestMessage Req(HttpMethod m, string path, string? json = null) =>
        new(m, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private async Task<(HttpStatusCode Status, string Raw)> SendAsync(HttpMethod m, string path, string? json = null)
    {
        using var res = await _http.SendAsync(Req(m, path, json));
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> PutOkAsync(string json)
    {
        var (status, raw) = await SendAsync(HttpMethod.Put, "/api/proxy", json);
        Assert.True(status == HttpStatusCode.OK, $"PUT {json} → {(int)status} {raw}");
        return JsonDocument.Parse(raw).RootElement.Clone();
    }

    [Fact]
    public async Task Get_And_Put_Without_A_Token_Are_401()
    {
        using var get = await _http.GetAsync("/api/proxy");
        Assert.Equal(HttpStatusCode.Unauthorized, get.StatusCode);
        using var put = await _http.PutAsync("/api/proxy", new StringContent("""{"port":2080}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, put.StatusCode);
        Assert.Equal(ProxyConfig.DefaultPort, _svc.Config.Port); // the unauthorized PUT changed nothing
    }

    [Fact]
    public async Task Get_Returns_The_Documented_Shape_For_A_Fresh_Install()
    {
        var (status, raw) = await SendAsync(HttpMethod.Get, "/api/proxy");
        Assert.Equal(HttpStatusCode.OK, status);
        var j = JsonDocument.Parse(raw).RootElement;
        Assert.False(j.GetProperty("enabled").GetBoolean());
        Assert.Equal(ProxyConfig.DefaultPort, j.GetProperty("port").GetInt32());
        Assert.False(j.TryGetProperty("username", out _)); // null → omitted (the API contract)
        Assert.False(j.GetProperty("hasPassword").GetBoolean());
        Assert.Equal("all", j.GetProperty("allowMode").GetString());
        Assert.Equal(0, j.GetProperty("allowedDevices").GetArrayLength());
        Assert.False(j.GetProperty("httpEnabled").GetBoolean()); // the HTTP side (plan server-http-proxy) ships off on its default port…
        Assert.Equal(ProxyConfig.DefaultHttpPort, j.GetProperty("httpPort").GetInt32());
        var st = j.GetProperty("status");
        Assert.Equal("stopped", st.GetProperty("state").GetString());
        Assert.Equal(0, st.GetProperty("listeners").GetArrayLength()); // …and nothing is bound yet
    }

    [Fact]
    public async Task Password_Hash_And_Salt_Never_Appear_On_The_Wire()
    {
        var put = await PutOkAsync($$"""{"username":"alice","password":"{{Password}}"}""");
        Assert.True(put.GetProperty("hasPassword").GetBoolean());

        var stored = _svc.Config.Password!;
        foreach (var (status, raw) in new[] { (HttpStatusCode.OK, put.GetRawText()), await SendAsync(HttpMethod.Get, "/api/proxy") })
        {
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.DoesNotContain(Password, raw);
            Assert.DoesNotContain(stored.HashB64, raw);
            Assert.DoesNotContain(stored.SaltB64, raw);
            Assert.DoesNotContain("\"password\"", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("hashB64", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("salt", raw, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Partial_Put_Keeps_The_Other_Fields()
    {
        await PutOkAsync($$"""{"port":2080,"username":"alice","password":"{{Password}}","allowMode":"selected","allowedDevices":["{{NodeA}}"]}""");

        var j = await PutOkAsync("""{"port":3080}""");
        Assert.Equal(3080, j.GetProperty("port").GetInt32());
        Assert.Equal("alice", j.GetProperty("username").GetString());
        Assert.True(j.GetProperty("hasPassword").GetBoolean());
        Assert.Equal("selected", j.GetProperty("allowMode").GetString());
        Assert.Equal(NodeA, j.GetProperty("allowedDevices")[0].GetString());
        Assert.False(j.GetProperty("enabled").GetBoolean());

        var get = JsonDocument.Parse((await SendAsync(HttpMethod.Get, "/api/proxy")).Raw).RootElement;
        Assert.Equal(j.GetRawText(), get.GetRawText()); // the PUT response is the same shape as GET
    }

    [Fact]
    public async Task Setting_A_Password_Flips_HasPassword()
    {
        var before = await PutOkAsync("""{"username":"alice"}""");
        Assert.False(before.GetProperty("hasPassword").GetBoolean());

        var after = await PutOkAsync($$"""{"password":"{{Password}}"}""");
        Assert.True(after.GetProperty("hasPassword").GetBoolean());
    }

    [Fact]
    public async Task Enabling_With_Credentials_Reports_Enabled_And_Unavailable_Without_An_Exit_Node()
    {
        var j = await PutOkAsync($$"""{"enabled":true,"username":"alice","password":"{{Password}}"}""");
        Assert.True(j.GetProperty("enabled").GetBoolean());
        var st = j.GetProperty("status");
        Assert.Equal("unavailable", st.GetProperty("state").GetString());
        Assert.False(string.IsNullOrEmpty(st.GetProperty("reason").GetString()));
        Assert.Equal(0, st.GetProperty("listeners").GetArrayLength()); // bound listeners appear only as status.listeners[] entries
    }

    [Theory]
    [InlineData("""{"port":80}""", "port")]
    [InlineData("""{"port":70000}""", "port")]
    [InlineData("""{"password":"short"}""", "password")]
    [InlineData("""{"enabled":true}""", "username and a password")]
    [InlineData("{\"httpPort\":80}", "port")]
    [InlineData("{\"httpPort\":1080}", "share a port")] // the default socks port — both protocols on one port is refused
    [InlineData("""{"allowMode":"some"}""", "allowMode")]
    [InlineData("""{"port":"x"}""", "JSON body")]
    public async Task Invalid_Settings_Are_400_With_An_Error_And_Change_Nothing(string json, string fragment)
    {
        var (status, raw) = await SendAsync(HttpMethod.Put, "/api/proxy", json);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        var err = JsonDocument.Parse(raw).RootElement.GetProperty("error").GetString();
        Assert.Contains(fragment, err);
        var cfg = _svc.Config; // a fresh snapshot each read — compare its list by content, the rest by value
        Assert.Empty(cfg.AllowedDevices);
        Assert.Equal(ProxyConfig.Default with { AllowedDevices = cfg.AllowedDevices }, cfg);
    }

    [Fact]
    public async Task Routes_Are_503_When_The_Service_Is_Not_Wired()
    {
        var bare = new WebServer(new WebOptions(0, Token, _registry, _clients));
        bare.Start();
        using var http = new HttpClient { BaseAddress = new Uri(bare.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            foreach (var m in new[] { HttpMethod.Get, HttpMethod.Put })
            {
                using var res = await http.SendAsync(Req(m, "/api/proxy", m == HttpMethod.Put ? """{"port":2080}""" : null));
                Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
            }
        }
        finally
        {
            await bare.DisposeAsync();
        }
    }
}
