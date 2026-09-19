using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Core;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The embedded web control plane (plan T3/T4, clients per plan SPLIT T6) over real HTTP, fed by
/// InMemoryNetworkRegistry (T0 mock) + an in-memory IClientAdmin — pins the wire shapes from
/// knowledge-base/web-api-contract.md: auth, camelCase, null omission, 401/404/409 classes.</summary>
public class WebApiTests : IAsyncLifetime
{
    private const string Token = "test-admin-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubAdmin _admin = new();
    private readonly StubClientAdmin _clients = new();
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _registry.AddNetwork(new NetworkInfo(NetworkInfo.DefaultNetworkId, "Default", "100.64.0.0/16"));
        _registry.AddNetwork(new NetworkInfo("home-net", "Home", "100.64.1.0/24"));
        _web = new WebServer(new WebOptions("127.0.0.1", 0, Token, _registry, _admin, _clients));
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

    // ---- clients (plan SPLIT T6) -----------------------------------------------------------------

    [Fact]
    public async Task CreateClient_Returns_201_Config_With_NodeKey_And_Server_Defaults()
    {
        using var res = await AuthAsync(HttpMethod.Post, "/api/networks/default/clients",
            new { name = "phone", stealth = true, dns = new[] { "100.64.0.1" } });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("127.0.0.1", doc.RootElement.GetProperty("server").GetString()); // Host header of the test request
        Assert.Equal("ab", doc.RootElement.GetProperty("pskHex").GetString());
        Assert.True(doc.RootElement.GetProperty("stealth").GetBoolean());
        Assert.Equal("phone", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal("default", doc.RootElement.GetProperty("network").GetString());
        Assert.Matches(new System.Text.RegularExpressions.Regex(@"^c-[0-9a-f]{6}$"), doc.RootElement.GetProperty("clientId").GetString());
        Assert.Matches(new System.Text.RegularExpressions.Regex(@"^[0-9a-f]{64}$"), doc.RootElement.GetProperty("nodeKeyHex").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("dns").GetArrayLength());
    }

    [Fact]
    public async Task CreateClient_Rejects_Bad_Names_With_400_And_Duplicates_With_409()
    {
        foreach (var bad in new[] { "", "UPPER", "bad name", "-lead", "trail-" })
        {
            var res = await AuthAsync(HttpMethod.Post, "/api/networks/default/clients", new { name = bad });
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
        Assert.Equal(HttpStatusCode.Created, (await AuthAsync(HttpMethod.Post, "/api/networks/home-net/clients", new { name = "dup" })).StatusCode);
        // safe labels are lowercase-only, so a duplicate is an exact match (the store's check is case-insensitive anyway)
        Assert.Equal(HttpStatusCode.Conflict, (await AuthAsync(HttpMethod.Post, "/api/networks/home-net/clients", new { name = "dup" })).StatusCode);
    }

    [Fact]
    public async Task CreateClient_On_Unknown_Network_Is_404()
    {
        var res = await AuthAsync(HttpMethod.Post, "/api/networks/nope/clients", new { name = "phone" });
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Get_Clients_Merges_Records_With_Live_Presence()
    {
        ClientConfig cfg;
        using (var created = await AuthAsync(HttpMethod.Post, "/api/networks/home-net/clients", new { name = "office-phone" }))
            cfg = JsonSerializer.Deserialize<ClientConfig>(await created.Content.ReadAsStringAsync())!;
        // The client's node id (derived from the stub's nodeKey) is not live yet — then simulate its registration.
        var liveId = Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex!)).Id);
        _registry.UpsertDevice("home-net", new DeviceStatus(liveId, "office-phone", "100.64.1.2",
            Online: true, LastSeenUtc: new DateTime(2026, 9, 16, 4, 40, 0, DateTimeKind.Utc),
            PublicEndpoint: null, Gateway: false, ClientVersion: "2026.09.16"));

        using var res = await AuthAsync(HttpMethod.Get, "/api/networks/home-net/clients");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var row = doc.RootElement.GetProperty("clients")[0];
        Assert.Equal(cfg.ClientId, row.GetProperty("clientId").GetString());
        Assert.Equal("office-phone", row.GetProperty("name").GetString());
        Assert.True(row.GetProperty("online").GetBoolean());
        Assert.Equal("100.64.1.2", row.GetProperty("overlayIp").GetString());
        Assert.False(row.GetProperty("revoked").GetBoolean());
        Assert.Equal("2026.09.16", row.GetProperty("clientVersion").GetString());
        Assert.False(row.GetProperty("gateway").GetBoolean()); // not an exit node
        Assert.True(row.TryGetProperty("createdAtUtc", out _));
        Assert.True(row.TryGetProperty("lastSeenUtc", out _));
    }

    [Fact]
    public async Task Delete_Client_Is_204_Marks_Revoked_And_Unknown_Is_404()
    {
        ClientConfig cfg;
        using (var created = await AuthAsync(HttpMethod.Post, "/api/networks/home-net/clients", new { name = "doomed" }))
            cfg = JsonSerializer.Deserialize<ClientConfig>(await created.Content.ReadAsStringAsync())!;
        Assert.Equal(HttpStatusCode.NoContent, (await AuthAsync(HttpMethod.Delete, $"/api/networks/home-net/clients/{cfg.ClientId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await AuthAsync(HttpMethod.Delete, $"/api/networks/home-net/clients/{cfg.ClientId}")).StatusCode); // idempotent

        using var list = await AuthAsync(HttpMethod.Get, "/api/networks/home-net/clients");
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var row = doc.RootElement.GetProperty("clients").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "doomed");
        Assert.True(row.GetProperty("revoked").GetBoolean());
        Assert.False(row.GetProperty("online").GetBoolean()); // no live session — presence fields are off while revoked

        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Delete, "/api/networks/home-net/clients/c-deadbe")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Get, "/api/networks/nope/clients")).StatusCode);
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

    // ---- exit routing ------------------------------------------------------------------------

    [Fact]
    public async Task Routing_Endpoint_Round_Trips_Clears_And_404s()
    {
        // unset -> the routing property is omitted (contract: null properties are omitted)
        using (var res = await AuthAsync(HttpMethod.Get, "/api/networks/home-net/routing"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.TryGetProperty("routing", out _));
        }

        // set -> the stored policy comes back
        var policy = new { defaultExit = "gw-eu", rules = new[] { new { kind = "zone", match = "ru", exit = "gw-ru" } } };
        using (var res = await AuthAsync(HttpMethod.Put, "/api/networks/home-net/routing", policy))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var r = doc.RootElement.GetProperty("routing");
            Assert.Equal("gw-eu", r.GetProperty("defaultExit").GetString());
            Assert.Equal("ru", r.GetProperty("rules")[0].GetProperty("match").GetString());
        }
        using (var res = await AuthAsync(HttpMethod.Get, "/api/networks/home-net/routing"))
        {
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal("gw-ru", doc.RootElement.GetProperty("routing").GetProperty("rules")[0].GetProperty("exit").GetString());
        }

        // empty body clears it
        using (var res = await AuthAsync(HttpMethod.Put, "/api/networks/home-net/routing", new { }))
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using (var res = await AuthAsync(HttpMethod.Get, "/api/networks/home-net/routing"))
        {
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.TryGetProperty("routing", out _));
        }

        // unknown network -> 404 both ways
        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Get, "/api/networks/nope/routing")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Put, "/api/networks/nope/routing", policy)).StatusCode);
    }

    [Fact]
    public async Task Routing_Put_With_Bad_Policy_Is_400_With_Reason()
    {
        var badExit = new { defaultExit = "Bad Exit!", rules = Array.Empty<object>() };
        using (var res = await AuthAsync(HttpMethod.Put, "/api/networks/home-net/routing", badExit))
        {
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Contains("not a valid device name", doc.RootElement.GetProperty("error").GetString());
        }

        var badKind = new { rules = new[] { new { kind = "carrier-pigeon", match = "ru", exit = "gw-ru" } } };
        Assert.Equal(HttpStatusCode.BadRequest, (await AuthAsync(HttpMethod.Put, "/api/networks/home-net/routing", badKind)).StatusCode);

        var missingRequired = new { rules = new[] { new { match = "ru", exit = "gw-ru" } } }; // no kind -> malformed shape
        Assert.Equal(HttpStatusCode.BadRequest, (await AuthAsync(HttpMethod.Put, "/api/networks/home-net/routing", missingRequired)).StatusCode);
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

    /// <summary>Stand-in for the transitional single-network admin: network writes are 501 (the real deployment
    /// always has a NetworkStore now, but the web layer must still tolerate a throwing admin). Exit routing is
    /// stored in-memory so the routing endpoints can be exercised end to end.</summary>
    private sealed class StubAdmin : INetworkAdmin
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, RoutingPolicy?> _routing = new();
        public event Action<string, RoutingPolicy?>? RoutingChanged;

        public NetworkInfo Create(string name) => throw new NotSupportedException("needs a networks store");
        public NetworkInfo Rename(string networkId, string newName) => throw new NotSupportedException("needs a networks store");
        public bool Delete(string networkId) => throw new NotSupportedException("needs a networks store");
        public ClientConfig CreateDeviceConfig(string networkId, string deviceName, bool stealth = false, string? serverHost = null) =>
            throw new NotSupportedException("legacy invites are removed (plan SPLIT): use POST /clients");
        public RoutingPolicy? GetRouting(string networkId)
        {
            lock (_gate) return _routing.TryGetValue(networkId, out var p) ? p : null;
        }
        public RoutingPolicy? SetRouting(string networkId, RoutingPolicy? policy)
        {
            if (policy is not null) RoutingPolicy.Validate(policy);
            lock (_gate) { _routing[networkId] = policy; }
            RoutingChanged?.Invoke(networkId, policy);
            return policy;
        }
    }

    /// <summary>In-memory IClientAdmin (plan SPLIT T1) for the web tests: mirrors ClientStore's semantics — name
    /// uniqueness among active clients, idempotent revoke, one-time config with a REAL keypair so the node id the
    /// server will expect matches what the web layer joins presence on.</summary>
    private sealed class StubClientAdmin : IClientAdmin
    {
        private readonly object _gate = new();
        private readonly List<ClientRecord> _records = new();
        private int _n;

        public ClientConfig CreateClient(string networkId, string name, bool stealth, IReadOnlyList<string>? dns, string serverHost)
        {
            lock (_gate)
            {
                if (_records.Any(r => !r.Revoked && r.NetworkId == networkId && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException($"a client named '{name}' already exists in network '{networkId}' (revoke it first)");
                var kp = KeyPair.Generate();
                var id = $"c-{(++_n).ToString("x")}{Guid.NewGuid():N}"[..8]; // "c-" + 6 hex
                _records.Add(new ClientRecord(id, name, networkId, Identity.Display(kp.Id), DateTime.UtcNow, false));
                return new ClientConfig
                {
                    Server = serverHost, TcpPort = 7443, UdpPort = 7443, PskHex = "ab", Stealth = stealth, Name = name,
                    Dns = dns is null or { Count: 0 } ? null : [.. dns], Network = networkId,
                    ClientId = id, NodeKeyHex = kp.Private.ToHex(),
                };
            }
        }

        public IReadOnlyList<ClientRecord> GetClients(string networkId)
        {
            lock (_gate) return _records.Where(r => r.NetworkId == networkId).ToArray();
        }

        public bool RevokeClient(string networkId, string clientId)
        {
            lock (_gate)
            {
                var at = _records.FindIndex(r => r.NetworkId == networkId && r.ClientId == clientId);
                if (at < 0) return false;
                _records[at] = _records[at] with { Revoked = true };
                return true;
            }
        }
    }
}
