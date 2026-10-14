using System.Net;
using System.Text;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using System.Text.Json;
using IdNet.Server.Net;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The embedded web control plane (plan T3/T4, clients per plan SPLIT T6, join links per plan join-links)
/// over real HTTP, fed by InMemoryNetworkRegistry (T0 mock) + an in-memory IClientAdmin — pins the wire shapes from
/// knowledge-base/server/web-api-contract.md: auth, camelCase, null omission, 401/404/409 classes, and the one-time
/// /join/{token} + /join/{token}/config redemption flow.</summary>
public class WebApiTests : IAsyncLifetime
{
    private const string Token = "test-admin-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubAdmin _admin = new();
    private readonly StubClientAdmin _clients = new();
    private readonly JoinLinkStore _joinLinks = new();
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _registry.AddNetwork(new NetworkInfo(NetworkInfo.DefaultNetworkId, "Default", "100.64.0.0/16"));
        _registry.AddNetwork(new NetworkInfo("home-net", "Home", "100.64.1.0/24"));
        _web = new WebServer(new WebOptions(0, Token, _registry, _admin, _clients, _joinLinks));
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
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        return _http.SendAsync(req);
    }

    private Task<HttpResponseMessage> AuthAsync(HttpMethod m, string path, object? body = null)
    {
        var req = new HttpRequestMessage(m, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        };
        if (body is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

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
    public async Task CreateClient_Returns_201_JoinLink_And_No_Key_Material()
    {
        // The body still carries a `dns` field on purpose: old UIs keep sending it and the server must ignore it
        // (plan server-controlled-dns — the config no longer carries resolvers).
        using var res = await AuthAsync(HttpMethod.Post, "/api/networks/default/clients",
            new { name = "phone", stealth = true, dns = new[] { "100.64.0.1" } });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        // the response shape: client summary + one-time link + expiry — the config itself is gone
        var client = root.GetProperty("client");
        Assert.Matches("c-[0-9a-f]{6}", client.GetProperty("clientId").GetString() ?? "");
        Assert.Equal("phone", client.GetProperty("name").GetString());
        Assert.Equal("default", client.GetProperty("networkId").GetString());
        var link = root.GetProperty("joinLink").GetString()!;
        Assert.StartsWith(_web.BaseUrl.TrimEnd('/') + "/join/", link); // same serverHost resolution as the config (request Host), resolved web port
        var token = link[(link.Length - 22)..]; // 128-bit base64url token
        Assert.Matches("^[A-Za-z0-9_-]{22}$", token);
        var expires = DateTime.Parse(root.GetProperty("joinExpiresAtUtc").GetString()!).ToUniversalTime();
        Assert.InRange(expires - DateTime.UtcNow, TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(11)); // default TTL is 10 min
        // the private key and PSK no longer reach the admin UI / clipboard (hardening vs the old response)
        Assert.DoesNotContain("nodeKeyHex", body);
        Assert.DoesNotContain("pskHex", body);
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
        string clientId;
        using (var created = await AuthAsync(HttpMethod.Post, "/api/networks/home-net/clients", new { name = "office-phone" }))
        {
            clientId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        }
        // The client's node id is not live yet — the record in the store carries it; then simulate its registration.
        var liveId = _clients.GetClients("home-net").Single(c => c.ClientId == clientId).NodeIdHex;
        _registry.UpsertDevice("home-net", new DeviceStatus(liveId, "office-phone", "100.64.1.2",
            Online: true, LastSeenUtc: new DateTime(2026, 9, 16, 4, 40, 0, DateTimeKind.Utc),
            PublicEndpoint: null, Gateway: false, ClientVersion: "2026.09.16"));

        using var res = await AuthAsync(HttpMethod.Get, "/api/networks/home-net/clients");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var row = doc.RootElement.GetProperty("clients")[0];
        Assert.Equal(clientId, row.GetProperty("clientId").GetString());
        Assert.Equal("office-phone", row.GetProperty("name").GetString());
        Assert.True(row.GetProperty("online").GetBoolean());
        Assert.Equal("100.64.1.2", row.GetProperty("overlayIp").GetString());
        Assert.False(row.GetProperty("revoked").GetBoolean());
        Assert.Equal("2026.09.16", row.GetProperty("clientVersion").GetString());
        Assert.False(row.GetProperty("gateway").GetBoolean()); // not an exit node
        Assert.True(row.TryGetProperty("createdAtUtc", out _));
        Assert.True(row.TryGetProperty("lastSeenUtc", out _));
        Assert.Equal("udp", row.GetProperty("transport").GetString()); // default data-plane path of a live session
    }

    [Fact]
    public async Task Get_Clients_Reports_Transport_For_Online_Rows_Only()
    {
        string tcpId, offId;
        using (var created = await AuthAsync(HttpMethod.Post, "/api/networks/home-net/clients", new { name = "tcp-laptop" }))
        {
            tcpId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        }

        using (var created = await AuthAsync(HttpMethod.Post, "/api/networks/home-net/clients", new { name = "sleepy" }))
        {
            offId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        }

        var records = _clients.GetClients("home-net");
        _registry.UpsertDevice("home-net", new DeviceStatus(records.Single(c => c.ClientId == tcpId).NodeIdHex, "tcp-laptop", "100.64.1.3",
            Online: true, LastSeenUtc: DateTime.UtcNow, PublicEndpoint: null, Transport: "tcp"));
        _registry.UpsertDevice("home-net", new DeviceStatus(records.Single(c => c.ClientId == offId).NodeIdHex, "sleepy", "100.64.1.4",
            Online: false, LastSeenUtc: DateTime.UtcNow.AddHours(-1), PublicEndpoint: null, Transport: "tcp"));

        using var res = await AuthAsync(HttpMethod.Get, "/api/networks/home-net/clients");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var rows = doc.RootElement.GetProperty("clients").EnumerateArray().ToArray();
        Assert.Equal("tcp", rows.Single(r => r.GetProperty("clientId").GetString() == tcpId).GetProperty("transport").GetString());
        Assert.False(rows.Single(r => r.GetProperty("clientId").GetString() == offId).TryGetProperty("transport", out _)); // offline: null, omitted
    }

    [Fact]
    public async Task Delete_Client_Is_204_Marks_Revoked_And_Unknown_Is_404()
    {
        string clientId;
        using (var created = await AuthAsync(HttpMethod.Post, "/api/networks/home-net/clients", new { name = "doomed" }))
        {
            clientId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        }

        Assert.Equal(HttpStatusCode.NoContent, (await AuthAsync(HttpMethod.Delete, $"/api/networks/home-net/clients/{clientId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await AuthAsync(HttpMethod.Delete, $"/api/networks/home-net/clients/{clientId}")).StatusCode); // idempotent

        using var list = await AuthAsync(HttpMethod.Get, "/api/networks/home-net/clients");
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var row = doc.RootElement.GetProperty("clients").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "doomed");
        Assert.True(row.GetProperty("revoked").GetBoolean());
        Assert.False(row.GetProperty("online").GetBoolean()); // no live session — presence fields are off while revoked

        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Delete, "/api/networks/home-net/clients/c-deadbe")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Get, "/api/networks/nope/clients")).StatusCode);
    }

    // ---- one-time join links (plan join-links; public — the URL token is the credential) ----

    private const string Key32 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    /// <summary>POSTs a client and returns (clientId, token) from the one-time link in the response.</summary>
    private async Task<(string ClientId, string Token)> CreateClientWithLinkAsync(string name, string network = "home-net")
    {
        using var res = await AuthAsync(HttpMethod.Post, $"/api/networks/{network}/clients", new { name });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var clientId = doc.RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        var link = doc.RootElement.GetProperty("joinLink").GetString()!;
        return (clientId, link[(link.Length - 22)..]);
    }

    [Fact]
    public async Task Join_Config_Delivers_The_Config_And_Consumes_The_Link()
    {
        var (clientId, token) = await CreateClientWithLinkAsync("qr-phone");
        // No admin token on the request — the URL token is the credential (the phone's camera opens it).
        using var res = await SendAsync(HttpMethod.Get, $"/join/{token}/config");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        Assert.Contains("attachment", res.Content.Headers.ContentDisposition?.ToString());
        Assert.Contains($"idnet-qr-phone.json", res.Content.Headers.ContentDisposition?.ToString());
        var cfg = ClientConfig.Parse(await res.Content.ReadAsStringAsync()); // the body IS the full ClientConfig
        Assert.Equal(clientId, cfg.ClientId);
        Assert.Equal("qr-phone", cfg.Name);
        Assert.Equal("home-net", cfg.Network);
        Assert.Equal(32, Convert.FromHexString(cfg.NodeKeyHex).Length); // the private key travels only here

        var second = await SendAsync(HttpMethod.Get, $"/join/{token}/config"); // single-use: burned by the first fetch
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
    }

    [Fact]
    public async Task Join_Expired_Link_Is_404()
    {
        var (token, _) = _joinLinks.Create(new ClientConfig
        {
            Server = "127.0.0.1",
            PskHex = "ab",
            Network = "home-net",
            ClientId = "c-expired",
            NodeKeyHex = Key32,
        }, TimeSpan.FromMilliseconds(200));
        Thread.Sleep(400);
        var res = await SendAsync(HttpMethod.Get, $"/join/{token}/config");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("expired", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Join_Revoked_Before_Redemption_Is_404()
    {
        var (clientId, token) = await CreateClientWithLinkAsync("doomed-qr");
        Assert.Equal(HttpStatusCode.NoContent, (await AuthAsync(HttpMethod.Delete, $"/api/networks/home-net/clients/{clientId}")).StatusCode);
        var res = await SendAsync(HttpMethod.Get, $"/join/{token}/config");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("revoked", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Join_Unknown_Token_Is_404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, "/join/AAAAAAAAAAAAAAAAAAAAAAAA/config")).StatusCode);
    }

    [Fact]
    public async Task Join_Page_Is_Public_Html_Without_Key_Material()
    {
        var (_, token) = await CreateClientWithLinkAsync("page-phone");
        using var res = await SendAsync(HttpMethod.Get, $"/join/{token}"); // no admin token — public by design
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        var html = await res.Content.ReadAsStringAsync();
        Assert.Contains("text/html", res.Content.Headers.ContentType?.ToString());
        // No server-side token substitution anymore: the generated page reads its own token from location.pathname.
        Assert.Contains("Open in idnet app", html);
        Assert.Contains("idnet://join?url=", html); // the deep link the page builds
        Assert.DoesNotContain("nodeKeyHex", html);
        Assert.DoesNotContain("pskHex", html); // never any key material on the public page
    }

    [Fact]
    public async Task Join_Page_Viewing_Does_Not_Consume_The_Link()
    {
        // The phone's camera opens the page first; tapping through afterwards must still deliver the config.
        var (_, token) = await CreateClientWithLinkAsync("view-phone");
        using var page = await SendAsync(HttpMethod.Get, $"/join/{token}");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        using var cfg = await SendAsync(HttpMethod.Get, $"/join/{token}/config"); // viewing left the link unspent
        Assert.Equal(HttpStatusCode.OK, cfg.StatusCode);
    }

    [Fact]
    public async Task Join_Page_Unknown_Or_Expired_Token_Is_404()
    {
        // The contract: dead links 404 on the page too — the browser lands on a 404, not a page whose buttons fail.
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, "/join/AAAAAAAAAAAAAAAAAAAAAAAA")).StatusCode);
        var (token, _) = _joinLinks.Create(new ClientConfig
        {
            Server = "127.0.0.1",
            PskHex = "ab",
            Network = "home-net",
            ClientId = "c-page-expired",
            NodeKeyHex = Key32,
        }, TimeSpan.FromMilliseconds(200));
        Thread.Sleep(400);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/join/{token}")).StatusCode);
    }

    [Fact]
    public async Task Join_Config_Ignores_A_Bearer_Token()
    {
        // "No Bearer is accepted" on the /join routes: the URL token is the credential, an admin token neither helps nor hurts.
        var (_, token) = await CreateClientWithLinkAsync("bearer-phone");
        var req = new HttpRequestMessage(HttpMethod.Get, $"/join/{token}/config")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "wrong-admin-token") },
        };
        using var res = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Concurrent_Config_Fetches_Deliver_Exactly_One_Config()
    {
        // Two importers racing (phone + desktop, or two tabs) — the private key leaves exactly once.
        var (_, token) = await CreateClientWithLinkAsync("race-phone");
        var tasks = Enumerable.Range(0, 16).Select(_ => SendAsync(HttpMethod.Get, $"/join/{token}/config")).ToArray();
        var responses = await Task.WhenAll(tasks);
        try
        {
            var codes = responses.Select(r => r.StatusCode).ToArray();
            Assert.Equal(1, codes.Count(HttpStatusCode.OK));
            Assert.Equal(15, codes.Count(HttpStatusCode.NotFound));
        }
        finally
        {
            foreach (var r in responses)
            {
                r.Dispose();
            }
        }
    }

    [Fact]
    public async Task Join_Endpoints_Report_Not_Wired_As_503()
    {
        // A server started without the store (JoinLinks = null) must fail loudly, not hand out dead links.
        var web = new WebServer(new WebOptions(0, Token, _registry, _admin, _clients));
        web.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
            var post = new HttpRequestMessage(HttpMethod.Post, "/api/networks/home-net/clients")
            {
                Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
                Content = new StringContent("""{"name":"nowired"}""", Encoding.UTF8, "application/json"),
            };
            using (var created = await http.SendAsync(post))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, created.StatusCode);
                Assert.Contains("not wired", await created.Content.ReadAsStringAsync());
            }
            using (var cfg = await http.GetAsync("/join/AAAAAAAAAAAAAAAAAAAAAAAA/config"))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, cfg.StatusCode);
            }
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/join/AAAAAAAAAAAAAAAAAAAAAAAA")).StatusCode); // page: nothing can be live
        }
        finally { await web.DisposeAsync(); }
    }

    [Fact]
    public async Task Join_Ttl_From_Options_Is_Honored()
    {
        // WebOptions.JoinLinkTtl overrides the store's 10-min default (injectable per the plan).
        var web = new WebServer(new WebOptions(0, Token, _registry, _admin, _clients,
            new JoinLinkStore(), TimeSpan.FromMilliseconds(300)));
        web.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
            var post = new HttpRequestMessage(HttpMethod.Post, "/api/networks/home-net/clients")
            {
                Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
                Content = new StringContent("""{"name":"ttl-phone"}""", Encoding.UTF8, "application/json"),
            };
            using var created = await http.SendAsync(post);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var body = await created.Content.ReadAsStringAsync();
            var link = JsonDocument.Parse(body).RootElement.GetProperty("joinLink").GetString()!;
            var expires = DateTime.Parse(JsonDocument.Parse(body).RootElement.GetProperty("joinExpiresAtUtc").GetString()!).ToUniversalTime();
            Assert.InRange(expires - DateTime.UtcNow, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(500)); // 300 ms, not 10 min

            Thread.Sleep(700);
            using var cfg = await http.GetAsync(link + "/config"); // the link URL is absolute (serverHost = request Host) — it works
            Assert.Equal(HttpStatusCode.NotFound, cfg.StatusCode);
            Assert.Contains("expired", await cfg.Content.ReadAsStringAsync());
        }
        finally { await web.DisposeAsync(); }
    }

    // ---- server address (plan auto-server-address) --------------------------------------------

    [Fact]
    public async Task Server_Address_Endpoint_Reports_The_Detector_And_401_Without_A_Token()
    {
        // Unwired (this fixture): host omitted (null-omission convention), source "none" — the request-Host
        // fallback stays in effect, exactly as before the feature.
        using var res = await AuthAsync(HttpMethod.Get, "/api/server/address");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.TryGetProperty("host", out _));
        Assert.Equal("none", doc.RootElement.GetProperty("source").GetString());

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/server/address")).StatusCode);
    }

    [Fact]
    public async Task Server_Address_Endpoint_Reports_A_Wired_Detector()
    {
        var web = new WebServer(new WebOptions(0, Token, _registry, _admin, _clients,
            new JoinLinkStore(), null, PublicAddress.Create("203.0.113.7")));
        web.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
            var req = new HttpRequestMessage(HttpMethod.Get, "/api/server/address")
            {
                Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            };
            using var res = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal("203.0.113.7", doc.RootElement.GetProperty("host").GetString());
            Assert.Equal("pin", doc.RootElement.GetProperty("source").GetString());
        }
        finally { await web.DisposeAsync(); }
    }

    [Fact]
    public async Task CreateClient_Stamps_The_Detected_Address_And_Ignores_A_ServerHost_Body_Field()
    {
        // The detected WAN address beats the request Host (the test client dials 127.0.0.1) AND the body field,
        // which is no longer part of the API — old UIs sending it are simply ignored.
        var web = new WebServer(new WebOptions(0, Token, _registry, _admin, _clients,
            new JoinLinkStore(), null, PublicAddress.Create("203.0.113.7")));
        web.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
            var post = new HttpRequestMessage(HttpMethod.Post, "/api/networks/home-net/clients")
            {
                Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
                Content = new StringContent("""{"name":"auto-host","serverHost":"198.51.100.99"}""", Encoding.UTF8, "application/json"),
            };
            using var created = await http.SendAsync(post);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            var link = doc.RootElement.GetProperty("joinLink").GetString()!;
            Assert.StartsWith("http://203.0.113.7:", link); // detected address in the link too, not the request host
            var token = link[(link.Length - 22)..];
            using var cfg = await http.GetAsync($"/join/{token}/config");
            Assert.Equal(HttpStatusCode.OK, cfg.StatusCode);
            Assert.Equal("203.0.113.7", ClientConfig.Parse(await cfg.Content.ReadAsStringAsync()).Server);
        }
        finally { await web.DisposeAsync(); }
    }

    [Fact]
    public async Task ServerHost_Body_Field_Is_Ignored_When_No_Detector_Is_Wired()
    {
        var post = new HttpRequestMessage(HttpMethod.Post, "/api/networks/home-net/clients")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            Content = new StringContent("""{"name":"no-det","serverHost":"198.51.100.99"}""", Encoding.UTF8, "application/json"),
        };
        using var created = await _http.SendAsync(post);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        Assert.StartsWith(_web.BaseUrl.TrimEnd('/') + "/join/", doc.RootElement.GetProperty("joinLink").GetString()!); // request Host, as before
    }

    [Fact]
    public async Task Sse_Stream_Delivers_An_Address_Event_When_The_Detector_Changes()
    {
        var detector = PublicAddress.Create(null); // no http in tests — drive it through Observe
        var web = new WebServer(new WebOptions(0, Token, _registry, _admin, _clients,
            new JoinLinkStore(), null, detector));
        web.Start();
        try
        {
            using var sseClient = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = Timeout.InfiniteTimeSpan };
            var req = new HttpRequestMessage(HttpMethod.Get, "/api/events?token=" + Token);
            using var res = await sseClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            using var stream = await res.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(stream);
            detector.Observe(new System.Net.IPEndPoint(System.Net.IPAddress.Parse("203.0.113.21"), 40000));

            var buf = "";
            string? line;
            do
            {
                line = await reader.ReadLineAsync();
                Assert.NotNull(line);
                buf += line + "\n";
            } while (!line!.Contains("203.0.113.21"));

            Assert.Contains("event: address", buf);
            using var doc = JsonDocument.Parse(buf.Split("data: ", 2)[1].Split('\n')[0]);
            Assert.Equal("203.0.113.21", doc.RootElement.GetProperty("host").GetString());
            Assert.Equal("observed", doc.RootElement.GetProperty("source").GetString());
        }
        finally { await web.DisposeAsync(); }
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
        Assert.Contains("text/html", res.Content.Headers.ContentType?.ToString());
        Assert.Contains("mesh control", html); // masthead/title survives inside the inlined bundle
        Assert.Contains("<script", html);      // self-contained shell: JS is inline, no sibling assets (task 05 swap)
        Assert.DoesNotContain("app.js", html); // the vanilla siblings are gone from the served page
    }

    /// <summary>Stand-in for the transitional single-network admin: network writes are 501 (the real deployment
    /// always has a NetworkStore now, but the web layer must still tolerate a throwing admin).</summary>
    private sealed class StubAdmin : INetworkAdmin
    {
        public NetworkInfo Create(string name) => throw new NotSupportedException("needs a networks store");
        public NetworkInfo Rename(string networkId, string newName) => throw new NotSupportedException("needs a networks store");
        public bool Delete(string networkId) => throw new NotSupportedException("needs a networks store");
    }

    /// <summary>In-memory IClientAdmin (plan SPLIT T1) for the web tests: mirrors ClientStore's semantics — name
    /// uniqueness among active clients, idempotent revoke, one-time config with a REAL keypair so the node id the
    /// server will expect matches what the web layer joins presence on.</summary>
    private sealed class StubClientAdmin : IClientAdmin
    {
        private readonly object _gate = new();
        private readonly List<ClientRecord> _records = new();
        private int _n;

        public ClientConfig CreateClient(string networkId, string name, bool stealth, string serverHost)
        {
            lock (_gate)
            {
                if (_records.Any(r => !r.Revoked && r.NetworkId == networkId && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException($"a client named '{name}' already exists in network '{networkId}' (revoke it first)");
                }

                var kp = KeyPair.Generate();
                var id = $"c-{(++_n).ToString("x")}{Guid.NewGuid():N}"[..8]; // "c-" + 6 hex
                _records.Add(new ClientRecord(id, name, networkId, Identity.Display(kp.Id), DateTime.UtcNow, false));
                return new ClientConfig
                {
                    Server = serverHost,
                    TcpPort = 7443,
                    UdpPort = 7443,
                    PskHex = "ab",
                    Stealth = stealth,
                    Name = name,
                    Network = networkId,
                    ClientId = id,
                    NodeKeyHex = kp.Private.ToHex(),
                };
            }
        }

        public IReadOnlyList<ClientRecord> GetClients(string networkId)
        {
            lock (_gate)
            {
                return _records.Where(r => r.NetworkId == networkId).ToArray();
            }
        }

        public bool RevokeClient(string networkId, string clientId)
        {
            lock (_gate)
            {
                var at = _records.FindIndex(r => r.NetworkId == networkId && r.ClientId == clientId);
                if (at < 0)
                {
                    return false;
                }

                _records[at] = _records[at] with { Revoked = true };
                return true;
            }
        }
    }
}
