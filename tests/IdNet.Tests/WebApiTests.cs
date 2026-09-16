using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Cli.Web;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>The embedded web control plane (plan T3/T4) over real HTTP, fed by InMemoryNetworkRegistry (T0 mock) —
/// pins the wire shapes from knowledge-base/web-api-contract.md: auth, camelCase, null omission, 404/409/501 classes.</summary>
public class WebApiTests : IAsyncLifetime
{
    private const string Token = "test-admin-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubAdmin _admin = new();
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _registry.AddNetwork(new NetworkInfo(NetworkInfo.DefaultNetworkId, "Default", "100.64.0.0/16"));
        _registry.AddNetwork(new NetworkInfo("home-net", "Home", "100.64.1.0/24"));
        _web = new WebServer(new WebOptions("127.0.0.1", 0, Token, _registry, _admin));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod m, string path, object? body = null)
    {
        var req = new HttpRequestMessage(m, path);
        if (body is not null)
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return _http.SendAsync(req);
    }

    private Task<HttpResponseMessage> AuthAsync(HttpMethod m, string path, object? body = null)
    {
        var req = new HttpRequestMessage(m, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        };
        if (body is not null)
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return _http.SendAsync(req);
    }

    // ---- auth ---------------------------------------------------------------------------

    [Fact]
    public async Task Missing_Token_Gets_401_Json()
    {
        var res = await SendAsync(HttpMethod.Get, "/api/networks");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Wrong_Token_Gets_401()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/networks")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "nope") },
        };
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(req)).StatusCode);
    }

    // ---- networks (reads) ------------------------------------------------------------------

    [Fact]
    public async Task Get_Networks_Returns_CamelCase_With_Nulls_Omitted()
    {
        using var res = await AuthAsync(HttpMethod.Get, "/api/networks");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var nets = doc.RootElement.GetProperty("networks");
        Assert.Equal(2, nets.GetArrayLength());
        var first = nets[0];
        Assert.Equal(NetworkInfo.DefaultNetworkId, first.GetProperty("networkId").GetString());
        Assert.Equal("100.64.0.0/16", first.GetProperty("subnet").GetString());
        // only the three NetworkInfo fields — no envelope leakage, no nulls
        Assert.Equal(3, first.EnumerateObject().Count());
    }

    [Fact]
    public async Task Get_Unknown_Network_Is_404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Get, "/api/networks/nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Get, "/api/networks/nope/devices")).StatusCode);
    }

    // ---- devices ---------------------------------------------------------------------------

    [Fact]
    public async Task Devices_Endpoint_Shapes_Match_Contract()
    {
        _registry.UpsertDevice("home-net", new DeviceStatus("aa", "alice-laptop", "100.64.1.2",
            Online: true, LastSeenUtc: new DateTime(2026, 9, 16, 4, 40, 0, DateTimeKind.Utc),
            PublicEndpoint: null, Gateway: false, ClientVersion: ""));
        _registry.UpsertDevice("home-net", new DeviceStatus("bb", "gw", "100.64.1.1",
            Online: true, LastSeenUtc: new DateTime(2026, 9, 16, 4, 40, 0, DateTimeKind.Utc),
            PublicEndpoint: "203.0.113.7:51234", Gateway: true, ClientVersion: "2026.09.16"));

        using var res = await AuthAsync(HttpMethod.Get, "/api/networks/home-net/devices");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var devices = doc.RootElement.GetProperty("devices");
        Assert.Equal(2, devices.GetArrayLength());

        var gw = devices[1]; // insertion order is stable
        Assert.Equal("gw", gw.GetProperty("name").GetString());
        Assert.True(gw.GetProperty("online").GetBoolean());
        Assert.Equal("203.0.113.7:51234", gw.GetProperty("publicEndpoint").GetString());
        Assert.True(gw.GetProperty("gateway").GetBoolean());

        var alice = devices[0];
        Assert.False(alice.TryGetProperty("publicEndpoint", out _)); // null omitted, per contract
        Assert.True(alice.TryGetProperty("clientVersion", out _));  // "" is a value (not null) — present as empty
        Assert.Equal("", alice.GetProperty("clientVersion").GetString());
    }

    // ---- invites -----------------------------------------------------------------------------

    [Fact]
    public async Task Invite_Returns_ClientConfig_With_Psk_And_Server_Defaults()
    {
        using var res = await AuthAsync(HttpMethod.Post, "/api/networks/default/invite",
            new { deviceName = "phone", stealth = true });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("127.0.0.1", doc.RootElement.GetProperty("server").GetString()); // Host header of the test request
        Assert.Equal("ab", doc.RootElement.GetProperty("pskHex").GetString());
        Assert.True(doc.RootElement.GetProperty("stealth").GetBoolean());
        Assert.Equal("phone", doc.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Invite_Rejects_Bad_Device_Names_With_400()
    {
        foreach (var bad in new[] { "", "UPPER", "bad name", "-lead", "trail-" })
        {
            var res = await AuthAsync(HttpMethod.Post, "/api/networks/default/invite", new { deviceName = bad });
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
    }

    [Fact]
    public async Task Invite_On_Unknown_Network_Is_404()
    {
        var res = await AuthAsync(HttpMethod.Post, "/api/networks/nope/invite", new { deviceName = "phone" });
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    // ---- network writes: 501 until T2 ---------------------------------------------------------

    [Theory]
    [InlineData("POST", "/api/networks")]
    [InlineData("PATCH", "/api/networks/home-net")]
    [InlineData("DELETE", "/api/networks/home-net")]
    public async Task Admin_Writes_Are_501_Before_T2(string method, string path)
    {
        var res = await AuthAsync(new HttpMethod(method), path, new { name = "x" });
        Assert.Equal(HttpStatusCode.NotImplemented, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Delete_Default_Network_Is_409_Even_Before_T2()
    {
        var res = await AuthAsync(HttpMethod.Delete, "/api/networks/" + NetworkInfo.DefaultNetworkId);
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
    }

    // ---- SSE -----------------------------------------------------------------------------------

    [Fact]
    public async Task Sse_Stream_Delivers_Presence_Event()
    {
        using var sseClient = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = Timeout.InfiniteTimeSpan };
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/events?token=" + Token); // EventSource cannot set headers — query token
        using var res = await sseClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);

        using var stream = await res.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        _registry.UpsertDevice("home-net", new DeviceStatus("cc", "phone", "100.64.1.9",
            Online: true, LastSeenUtc: DateTime.UtcNow, PublicEndpoint: null));

        var buf = "";
        string? line;
        do
        {
            line = await reader.ReadLineAsync();
            Assert.NotNull(line); // the stream stays open
            buf += line + "\n";
        } while (!line!.StartsWith("data:"));

        Assert.Contains("event: presence", buf);
        using var doc = JsonDocument.Parse(buf.Split("data: ", 2)[1].Trim());
        var e = doc.RootElement;
        Assert.True(e.GetProperty("joined").GetBoolean());
        Assert.Equal("home-net", e.GetProperty("networkId").GetString());
        Assert.Equal("phone", e.GetProperty("name").GetString());
        Assert.Equal("100.64.1.9", e.GetProperty("overlayIp").GetString());
    }

    [Fact]
    public async Task Sse_Without_Token_Is_401()
    {
        using var res = await SendAsync(HttpMethod.Get, "/api/events");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    // ---- static UI ------------------------------------------------------------------------------

    [Fact]
    public async Task Index_Page_Is_Served_Without_Auth()
    {
        using var res = await SendAsync(HttpMethod.Get, "/");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var html = await res.Content.ReadAsStringAsync();
        Assert.Contains("mesh control", html);
        Assert.Contains("app.js", html);
    }

    /// <summary>Stand-in for the T2 networks.json admin: writes are 501 until track A lands them, invites work
    /// (they only need a PSK, which T2's implementation will take from the stored network).</summary>
    private sealed class StubAdmin : INetworkAdmin
    {
        public NetworkInfo Create(string name) => throw new NotSupportedException("needs T2");
        public NetworkInfo Rename(string networkId, string newName) => throw new NotSupportedException("needs T2");
        public bool Delete(string networkId) => throw new NotSupportedException("needs T2");
        public ClientConfig CreateDeviceConfig(string networkId, string deviceName, bool stealth = false, string? serverHost = null) =>
            new() { Server = serverHost ?? "127.0.0.1", PskHex = "ab", TcpPort = 7443, UdpPort = 7443, Stealth = stealth, Name = deviceName };
    }
}
