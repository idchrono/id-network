using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using System.Text;
using System.Text.Json;
using IdNet.Server.Dns;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The /api/dns surface (plan server-controlled-dns) over real HTTP, fed by InMemoryNetworkRegistry +
/// the real DnsStore/DnsController: response shape (camelCase, nulls omitted), validation 400s, runtime apply
/// (the listener really starts/stops/rebinds), bind-failure 409 with the settings kept persisted, and the served
/// endpoint appearing/disappearing with the gateway's presence. The policy PUSH on save needs a CoordinationServer
/// (InMemory has no live members to push to) — DnsPolicyTests covers that side.</summary>
public class DnsWebApiTests : IAsyncLifetime
{
    private const string Token = "dns-web-test-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubAdmin _admin = new();
    private readonly StubClientAdmin _clients = new();
    private DnsStore _store = null!;
    private DnsController _ctl = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _registry.AddNetwork(new NetworkInfo(NetworkInfo.DefaultNetworkId, "Default", "100.64.0.0/16"));
        _store = new DnsStore(null);
        _ctl = new DnsController(_registry, _registry); // the in-memory registry is both capabilities (INetworkRegistry + IDeviceDirectory)
        _web = new WebServer(new WebOptions("127.0.0.1", 0, Token, _registry, _admin, _clients,
            null, null, null, DnsStore: _store, DnsCtl: _ctl));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _ctl.DisposeAsync();
        await _web.DisposeAsync();
    }

    private async Task<JsonElement> GetAsync()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/dns")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        };
        using var res = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private async Task<HttpResponseMessage> PutAsync(object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, "/api/dns")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        return await _http.SendAsync(req);
    }

    private sealed record DnsReq(bool Enabled, int Port, bool UseDoh, string DohUrl, string? PlainUpstream);

    private DnsReq Req(bool enabled, int port, bool useDoh, string? plainUpstream = null) =>
        new(enabled, port, useDoh, "https://dns.google/dns-query", plainUpstream);

    /// <summary>A UDP port nothing else holds: the controller binds 0.0.0.0, so probe by binding loopback, reading
    /// the real port, and releasing it before the controller takes it.</summary>
    private static int FreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    [Fact]
    public async Task Get_Without_A_Token_Is_401()
    {
        using var res = await _http.GetAsync("/api/dns");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Get_Before_Any_Save_Returns_Defaults_Listener_Down()
    {
        var d = await GetAsync();
        var s = d.GetProperty("settings");
        Assert.True(s.GetProperty("enabled").GetBoolean());
        Assert.Equal(5353, s.GetProperty("port").GetInt32());
        Assert.True(s.GetProperty("useDoh").GetBoolean());
        Assert.Equal("https://cloudflare-dns.com/dns-query", s.GetProperty("dohUrl").GetString());
        Assert.False(s.TryGetProperty("plainUpstream", out _)); // null omitted
        Assert.False(d.TryGetProperty("endpoint", out _)); // no listener -> no endpoint
        Assert.False(d.TryGetProperty("lastError", out _));
        // enabled but not running (never applied in this fixture) -> the warning says so
        Assert.Contains(d.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()), w => w!.Contains("not running"));
        Assert.False(d.TryGetProperty("doh", out _)); // no listener -> no DoH stats
    }

    [Fact]
    public async Task Put_With_Free_Port_Starts_The_Listener_And_Endpoint_Follows_The_Gateway()
    {
        var port = FreeUdpPort();
        using var res = await PutAsync(Req(enabled: true, port, useDoh: false));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(_ctl.Running);

        var d = await GetAsync();
        Assert.False(d.TryGetProperty("endpoint", out _)); // listener up, but no gateway registered
        Assert.Contains(d.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()), w => w!.Contains("no gateway"));
        Assert.False(d.TryGetProperty("doh", out _)); // DoH off -> no DoH stats
        Assert.Equal(0, d.GetProperty("counters").GetProperty("queries").GetInt64());

        // The gateway registers (as the built-in exit node does): the endpoint appears — its overlay IP + the port.
        _registry.UpsertDevice("default", new DeviceStatus("gw01", "exit-node", "100.64.0.1",
            Online: true, LastSeenUtc: DateTime.UtcNow, PublicEndpoint: null, Gateway: true));
        d = await GetAsync();
        var ep = d.GetProperty("endpoint");
        Assert.Equal("100.64.0.1", ep.GetProperty("ip").GetString());
        Assert.Equal(port, ep.GetProperty("port").GetInt32());
        Assert.Empty(d.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));

        // The gateway leaves: the endpoint goes away again.
        _registry.RemoveDevice("default", "gw01");
        d = await GetAsync();
        Assert.False(d.TryGetProperty("endpoint", out _));
    }

    [Fact]
    public async Task Put_Toggling_Off_Stops_The_Listener()
    {
        var port = FreeUdpPort();
        using (var res = await PutAsync(Req(true, port, useDoh: true)))
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(_ctl.Running);
        var d = await GetAsync();
        Assert.True(d.TryGetProperty("doh", out _)); // DoH on -> the error-only stats block is present (zeros)

        using (var res = await PutAsync(Req(false, port, useDoh: true)))
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.False(_ctl.Running);

        d = await GetAsync();
        Assert.False(d.TryGetProperty("endpoint", out _));
        Assert.Empty(d.GetProperty("warnings").EnumerateArray().Select(w => w.GetString())); // disabled -> no warnings
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public async Task Put_Rejects_Bad_Ports_With_400(int port)
    {
        using var res = await PutAsync(Req(true, port, useDoh: false));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("port", await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://insecure.example/dns-query")]
    [InlineData("not a url")]
    public async Task Put_Rejects_Bad_Doh_Urls_With_400(string url)
    {
        var port = FreeUdpPort();
        var req = new DnsReq(true, port, true, url, null);
        using var res = await PutAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("https", await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("2001:db8::1")] // IPv6 is not supported for the plain upstream
    [InlineData("198.51.100.999")]
    [InlineData("198.51.100.5:70000")]
    public async Task Put_Rejects_Bad_Plain_Upstreams_With_400(string upstream)
    {
        using var res = await PutAsync(Req(true, FreeUdpPort(), useDoh: false, plainUpstream: upstream));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("IPv4", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Failed_Puts_Leave_The_Settings_Untouched()
    {
        var port = FreeUdpPort();
        using (var res = await PutAsync(Req(true, port, useDoh: false)))
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        using (var bad = await PutAsync(Req(true, 0, useDoh: false)))
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var s = (await GetAsync()).GetProperty("settings");
        Assert.Equal(port, s.GetProperty("port").GetInt32()); // the good settings survived
        Assert.False(s.GetProperty("useDoh").GetBoolean());
    }

    [Fact]
    public async Task Put_Bind_Failure_Is_409_And_The_Settings_Stay_Persisted()
    {
        var port = FreeUdpPort();
        using var blocker = new UdpClient(new IPEndPoint(IPAddress.Any, port)); // someone else owns the port (or: not root on 53)

        using var res = await PutAsync(Req(true, port, useDoh: false));
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("cannot bind", await res.Content.ReadAsStringAsync());
        Assert.False(_ctl.Running);

        // The operator's intent is persisted (so it survives a restart / port freed up) — the status shows the error.
        var d = await GetAsync();
        Assert.Equal(port, d.GetProperty("settings").GetProperty("port").GetInt32());
        Assert.True(d.TryGetProperty("lastError", out _));
        Assert.Contains(d.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()), w => w!.Contains("cannot bind"));

        // Free the port and retry: the same now-valid settings come up clean.
        blocker.Dispose();
        using var ok = await PutAsync(Req(true, port, useDoh: false));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.True(_ctl.Running);
        d = await GetAsync();
        Assert.False(d.TryGetProperty("lastError", out _));
    }

    // Stubs: the /api/dns tests only need the registry; the admin surfaces are never hit.
    private sealed class StubAdmin : INetworkAdmin
    {
        public NetworkInfo Create(string name) => throw new NotSupportedException();
        public NetworkInfo Rename(string networkId, string newName) => throw new NotSupportedException();
        public bool Delete(string networkId) => throw new NotSupportedException();
    }

    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string networkId, string name, bool stealth, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients(string networkId) => [];
        public bool RevokeClient(string networkId, string clientId) => false;
    }
}
