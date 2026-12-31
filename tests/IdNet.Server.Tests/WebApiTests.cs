using System.Net;
using System.Text;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using System.Text.Json;
using IdNet.Server.Net;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The embedded web control plane (plan T3/T4, clients per plan SPLIT T6, join links per plan join-links,
/// single-network collapse per plan server-embedded-exit-node) over real HTTP, fed by InMemoryNetworkRegistry
/// (T0 mock) + an in-memory IClientAdmin — pins the wire shapes from knowledge-base/server/web-api-contract.md:
/// auth, camelCase, null omission, 401/404/409 classes, and the one-time /join/{token} + /join/{token}/config
/// redemption flow. The multi-network routes are GONE: /api/networks* answers 404 and /api/clients serves the same
/// data flat.</summary>
public class WebApiTests : IAsyncLifetime
{
    private const string Token = "test-admin-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private readonly JoinLinkStore _joinLinks = new();
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public ValueTask InitializeAsync()
    {
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients, _joinLinks));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Missing_Token_Gets_401_Json()
    {
        var res = await SendAsync(HttpMethod.Get, "/api/clients");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Wrong_Token_Gets_401()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/clients")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "nope") },
        };
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(req)).StatusCode);
    }

    // ---- the multi-network routes are gone (single-network collapse) ------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("/api/networks")]
    [InlineData("/api/networks/default/devices")]
    [InlineData("/api/networks/default/clients")]
    public async Task Network_Read_Routes_Are_Gone_404_Even_With_The_Token(string path)
    {
        // The whole /api/networks area is unmapped now — the catch-all serves the static UI, which 404s these.
        // With the token present too, so only the missing route (not auth) explains the 404.
        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Get, path)).StatusCode);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("POST", "/api/networks")]
    [InlineData("PATCH", "/api/networks/default")]
    [InlineData("DELETE", "/api/networks/default")]
    public async Task Network_Write_Routes_Are_Gone_405_Even_With_The_Token(string method, string path)
    {
        // Writes hit the catch-all's route pattern but not its GET method — endpoint routing answers 405,
        // which still proves the admin route no longer exists (and no longer mutates anything).
        var res = await AuthAsync(new HttpMethod(method), path, new { name = "x" });
        Assert.Equal(HttpStatusCode.MethodNotAllowed, res.StatusCode);
    }

    // ---- clients (plan SPLIT T6, now flat) --------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task CreateClient_Returns_201_JoinLink_And_No_Key_Material()
    {
        // The body still carries a `dns` field on purpose: old UIs keep sending it and the server must ignore it
        // (plan server-controlled-dns — the config no longer carries resolvers).
        using var res = await AuthAsync(HttpMethod.Post, "/api/clients",
            new { name = "phone", dns = new[] { "100.64.0.1" } });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        // the response shape: client summary + one-time link + expiry — the config itself is gone
        var client = root.GetProperty("client");
        Assert.Matches("c-[0-9a-f]{6}", client.GetProperty("clientId").GetString() ?? "");
        Assert.Equal("phone", client.GetProperty("name").GetString());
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task CreateClient_JoinLink_Follows_The_Request_Origin()
    {
        // The link is built from the origin the admin used (scheme + Host as sent), not the WAN address and
        // listen port — behind a reverse proxy that is the public origin (issue #13).
        var post = new HttpRequestMessage(HttpMethod.Post, "/api/clients")
        {
            Headers =
            {
                Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token),
                Host = "admin.example.com",
            },
            Content = new StringContent("""{"name":"origin"}""", Encoding.UTF8, "application/json"),
        };
        using var created = await _http.SendAsync(post);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var link = doc.RootElement.GetProperty("joinLink").GetString()!;
        var token = link[(link.Length - 22)..];
        Assert.Equal("http://admin.example.com/join/" + token, link);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task CreateClient_Rejects_Bad_Names_With_400_And_Duplicates_With_409()
    {
        foreach (var bad in new[] { "", "UPPER", "bad name", "-lead", "trail-" })
        {
            var res = await AuthAsync(HttpMethod.Post, "/api/clients", new { name = bad });
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        Assert.Equal(HttpStatusCode.Created, (await AuthAsync(HttpMethod.Post, "/api/clients", new { name = "dup" })).StatusCode);
        // safe labels are lowercase-only, so a duplicate is an exact match (the store's check is case-insensitive anyway)
        Assert.Equal(HttpStatusCode.Conflict, (await AuthAsync(HttpMethod.Post, "/api/clients", new { name = "dup" })).StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_Clients_Merges_Records_With_Live_Presence()
    {
        string clientId;
        using (var created = await AuthAsync(HttpMethod.Post, "/api/clients", new { name = "office-phone" }))
        {
            clientId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        }

        // The client's node id is not live yet — the record in the store carries it; then simulate its registration.
        var liveId = _clients.GetClients().Single(c => c.ClientId == clientId).NodeIdHex;
        _registry.UpsertDevice(new DeviceStatus(liveId, "office-phone", "100.64.1.2",
            Online: true, LastSeenUtc: new DateTime(2026, 9, 16, 4, 40, 0, DateTimeKind.Utc),
            Gateway: false, ClientVersion: "2026.09.16"));

        using var res = await AuthAsync(HttpMethod.Get, "/api/clients");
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_Clients_Carries_The_V6_Overlay_Address_Beside_The_V4_One() // spec #639 AC 1: the web API device list carries both
    {
        string clientId;
        using (var created = await AuthAsync(HttpMethod.Post, "/api/clients", new { name = "dual-stack" }))
        {
            clientId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        }

        var liveId = _clients.GetClients().Single(c => c.ClientId == clientId).NodeIdHex;
        _registry.UpsertDevice(new DeviceStatus(liveId, "dual-stack", "100.64.1.2",
            Online: true, LastSeenUtc: new DateTime(2026, 9, 16, 4, 40, 0, DateTimeKind.Utc),
            Gateway: false, ClientVersion: "2026.09.16", OverlayIpv6: "fd6a:f42c:9107::2"));

        using var res = await AuthAsync(HttpMethod.Get, "/api/clients");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            var row = doc.RootElement.GetProperty("clients")[0];
            Assert.Equal("100.64.1.2", row.GetProperty("overlayIp").GetString());
            Assert.Equal("fd6a:f42c:9107::2", row.GetProperty("overlayIpv6").GetString()); // the /128 rides beside the v4 address
        }

        // Offline rows carry neither: nulls are omitted by the WhenWritingNull convention — the v4-only wire shape is unchanged.
        Assert.True(_registry.RemoveDevice(liveId));
        using var res2 = await AuthAsync(HttpMethod.Get, "/api/clients");
        using var doc2 = JsonDocument.Parse(await res2.Content.ReadAsStringAsync());
        var row2 = doc2.RootElement.GetProperty("clients")[0];
        Assert.False(row2.TryGetProperty("overlayIpv6", out _));
        Assert.False(row2.TryGetProperty("overlayIp", out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_Clients_Reports_Transport_For_Online_Rows_Only()
    {
        string tcpId, offId;
        using (var created = await AuthAsync(HttpMethod.Post, "/api/clients", new { name = "tcp-laptop" }))
        {
            tcpId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        }

        using (var created = await AuthAsync(HttpMethod.Post, "/api/clients", new { name = "sleepy" }))
        {
            offId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        }

        var records = _clients.GetClients();
        _registry.UpsertDevice(new DeviceStatus(records.Single(c => c.ClientId == tcpId).NodeIdHex, "tcp-laptop", "100.64.1.3",
            Online: true, LastSeenUtc: DateTime.UtcNow, Transport: "tcp"));
        _registry.UpsertDevice(new DeviceStatus(records.Single(c => c.ClientId == offId).NodeIdHex, "sleepy", "100.64.1.4",
            Online: false, LastSeenUtc: DateTime.UtcNow.AddHours(-1), Transport: "tcp"));

        using var res = await AuthAsync(HttpMethod.Get, "/api/clients");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var rows = doc.RootElement.GetProperty("clients").EnumerateArray().ToArray();
        Assert.Equal("tcp", rows.Single(r => r.GetProperty("clientId").GetString() == tcpId).GetProperty("transport").GetString());
        Assert.False(rows.Single(r => r.GetProperty("clientId").GetString() == offId).TryGetProperty("transport", out _)); // offline: null, omitted
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Delete_Client_Is_204_Marks_Revoked_And_Unknown_Is_404()
    {
        string clientId;
        using (var created = await AuthAsync(HttpMethod.Post, "/api/clients", new { name = "doomed" }))
        {
            clientId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        }

        Assert.Equal(HttpStatusCode.NoContent, (await AuthAsync(HttpMethod.Delete, $"/api/clients/{clientId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await AuthAsync(HttpMethod.Delete, $"/api/clients/{clientId}")).StatusCode); // idempotent

        using var list = await AuthAsync(HttpMethod.Get, "/api/clients");
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var row = doc.RootElement.GetProperty("clients").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "doomed");
        Assert.True(row.GetProperty("revoked").GetBoolean());
        Assert.False(row.GetProperty("online").GetBoolean()); // no live session — presence fields are off while revoked

        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Delete, "/api/clients/c-deadbe")).StatusCode);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("server")]
    [InlineData("server-0a1b2c3d")]
    public async Task Delete_Embedded_Server_Node_Is_409_And_Nothing_Is_Revoked(string serverName)
    {
        // #315: the same guard the join-link route enforces (#197) — revocation cannot be undone and would kill the mesh
        // listener, so the API refuses before the store (and the host's eviction wiring behind it) is ever called.
        string serverId, deviceId;
        using (var created = await AuthAsync(HttpMethod.Post, "/api/clients", new { name = serverName }))
        {
            serverId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        }

        using (var created = await AuthAsync(HttpMethod.Post, "/api/clients", new { name = "server-room" })) // a user device, not the node (#189)
        {
            deviceId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        }

        using (var refused = await AuthAsync(HttpMethod.Delete, $"/api/clients/{serverId}"))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            using var err = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
            Assert.Equal("the server's embedded node is not a device — it cannot be revoked", err.RootElement.GetProperty("error").GetString());
        }

        Assert.Equal(0, _clients.RevokeCalls); // no store revoke → no eviction
        Assert.False(_clients.GetClients().Single(c => c.ClientId == serverId).Revoked);

        Assert.Equal(HttpStatusCode.NoContent, (await AuthAsync(HttpMethod.Delete, $"/api/clients/{deviceId}")).StatusCode);
        Assert.True(_clients.GetClients().Single(c => c.ClientId == deviceId).Revoked);
        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Delete, "/api/clients/c-deadbe")).StatusCode);
    }

    // ---- one-time join links (plan join-links; public — the URL token is the credential) ----

    private const string Key32 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    /// <summary>POSTs a client and returns (clientId, token) from the one-time link in the response.</summary>
    private async Task<(string ClientId, string Token)> CreateClientWithLinkAsync(string name)
    {
        using var res = await AuthAsync(HttpMethod.Post, "/api/clients", new { name });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var clientId = doc.RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        var link = doc.RootElement.GetProperty("joinLink").GetString()!;
        return (clientId, link[(link.Length - 22)..]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
        Assert.Equal(NetworkInfo.DefaultNetworkId, cfg.Network); // the single hosted network, still on the wire
        Assert.Equal(32, Convert.FromHexString(cfg.NodeKeyHex).Length); // the private key travels only here
        Assert.Equal(StubClientAdmin.ServerPubHex, cfg.ServerPubHex); // plan per-client-keys #17: the join link serves the minted config's server key verbatim

        var second = await SendAsync(HttpMethod.Get, $"/join/{token}/config"); // single-use: burned by the first fetch
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Join_Expired_Link_Is_404()
    {
        var (token, _) = _joinLinks.Create(new ClientConfig
        {
            Server = "127.0.0.1",
            ServerPubHex = StubClientAdmin.ServerPubHex,
            Network = NetworkInfo.DefaultNetworkId,
            ClientId = "c-expired",
            NodeKeyHex = Key32,
        }, TimeSpan.FromMilliseconds(200));
        Thread.Sleep(400);
        var res = await SendAsync(HttpMethod.Get, $"/join/{token}/config");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("expired", await res.Content.ReadAsStringAsync());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Join_Revoked_Before_Redemption_Is_404()
    {
        var (clientId, token) = await CreateClientWithLinkAsync("doomed-qr");
        Assert.Equal(HttpStatusCode.NoContent, (await AuthAsync(HttpMethod.Delete, $"/api/clients/{clientId}")).StatusCode);
        var res = await SendAsync(HttpMethod.Get, $"/join/{token}/config");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("revoked", await res.Content.ReadAsStringAsync());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Join_Unknown_Token_Is_404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, "/join/AAAAAAAAAAAAAAAAAAAAAAAA/config")).StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Join_Page_Viewing_Does_Not_Consume_The_Link()
    {
        // The phone's camera opens the page first; tapping through afterwards must still deliver the config.
        var (_, token) = await CreateClientWithLinkAsync("view-phone");
        using var page = await SendAsync(HttpMethod.Get, $"/join/{token}");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        using var cfg = await SendAsync(HttpMethod.Get, $"/join/{token}/config"); // viewing left the link unspent
        Assert.Equal(HttpStatusCode.OK, cfg.StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Join_Page_Is_Served_For_Dead_Tokens_With_A_Stated_Reason()
    {
        // Plan #81 item 2 replaces the old contract ("dead links 404 on the page too"): the phone lands on the join
        // shell — served verbatim — and the page renders WHY the link is dead from the /status probe. The reason
        // strings are wire contract (pinned by the page): expired / already used / unknown / replaced.
        using (var unknown = await SendAsync(HttpMethod.Get, "/join/AAAAAAAAAAAAAAAAAAAAAAAA"))
        {
            Assert.Equal(HttpStatusCode.OK, unknown.StatusCode); // was: 404 — consciously updated with plan #81
            Assert.Contains("text/html", unknown.Content.Headers.ContentType?.ToString());
            Assert.Equal("no-store", unknown.Headers.CacheControl?.ToString());
        }

        using (var unknownStatus = await SendAsync(HttpMethod.Get, "/join/AAAAAAAAAAAAAAAAAAAAAAAA/status"))
        {
            using var doc = JsonDocument.Parse(await unknownStatus.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("live").GetBoolean());
            Assert.Equal("unknown", doc.RootElement.GetProperty("reason").GetString());
        }

        var (token, _) = _joinLinks.Create(new ClientConfig
        {
            Server = "127.0.0.1",
            ServerPubHex = StubClientAdmin.ServerPubHex,
            Network = NetworkInfo.DefaultNetworkId,
            ClientId = "c-page-expired",
            NodeKeyHex = Key32,
        }, TimeSpan.FromMilliseconds(200));
        Thread.Sleep(400);
        using var page = await SendAsync(HttpMethod.Get, $"/join/{token}");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode); // was: 404 — the shell itself explains expiry now
        using var status = await SendAsync(HttpMethod.Get, $"/join/{token}/status");
        using var statusDoc = JsonDocument.Parse(await status.Content.ReadAsStringAsync());
        Assert.False(statusDoc.RootElement.GetProperty("live").GetBoolean());
        Assert.Equal("expired", statusDoc.RootElement.GetProperty("reason").GetString()); // swept-out expiry stays honest
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Join_Status_Probe_Reports_Live_And_Does_Not_Consume()
    {
        // The page's (and anything holding the url's) cheap liveness question: public, no Bearer, no-store, and
        // NON-consuming — the device's only copy of its key must survive any number of probes.
        var (_, token) = await CreateClientWithLinkAsync("probe-phone");
        using var res = await SendAsync(HttpMethod.Get, $"/join/{token}/status");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("live").GetBoolean());
        Assert.False(doc.RootElement.TryGetProperty("reason", out _)); // null-omitted while live

        var probeWithBearer = new HttpRequestMessage(HttpMethod.Get, $"/join/{token}/status")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "wrong-admin-token") },
        };
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(probeWithBearer)).StatusCode); // Bearer neither helps nor hurts

        using (var cfg = await SendAsync(HttpMethod.Get, $"/join/{token}/config"))
        {
            Assert.Equal(HttpStatusCode.OK, cfg.StatusCode); // the very same token still redeems after the probes
        }

        using var after = await SendAsync(HttpMethod.Get, $"/join/{token}/status");
        using var afterDoc = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
        Assert.False(afterDoc.RootElement.GetProperty("live").GetBoolean());
        Assert.Equal("already used", afterDoc.RootElement.GetProperty("reason").GetString()); // redeemed -> honest why
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Join_Endpoints_Report_Not_Wired_As_503()
    {
        // A server started without the store (JoinLinks = null) must fail loudly, not hand out dead links.
        var web = new WebServer(new WebOptions(0, Token, _registry, _clients));
        web.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
            var post = new HttpRequestMessage(HttpMethod.Post, "/api/clients")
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

            using (var status = await http.GetAsync("/join/AAAAAAAAAAAAAAAAAAAAAAAA/status"))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, status.StatusCode); // the page's probe fails loudly too
            }

            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/join/AAAAAAAAAAAAAAAAAAAAAAAA")).StatusCode); // page: nothing can be live
        }
        finally { await web.DisposeAsync(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Join_Ttl_From_Options_Is_Honored()
    {
        // WebOptions.JoinLinkTtl overrides the store's 10-min default (injectable per the plan).
        var web = new WebServer(new WebOptions(0, Token, _registry, _clients,
            new JoinLinkStore(), TimeSpan.FromMilliseconds(300)));
        web.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
            var post = new HttpRequestMessage(HttpMethod.Post, "/api/clients")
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Server_Address_Endpoint_Reports_A_Wired_Detector()
    {
        var web = new WebServer(new WebOptions(0, Token, _registry, _clients,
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task CreateClient_Stamps_The_Detected_Address_And_Ignores_A_ServerHost_Body_Field()
    {
        // The config's server is the detected WAN address — it beats the request Host (the test client dials
        // 127.0.0.1) AND the body field, which is no longer part of the API (old UIs sending it are ignored).
        // The join link, by contrast, follows the request origin (issue #13).
        var web = new WebServer(new WebOptions(0, Token, _registry, _clients,
            new JoinLinkStore(), null, PublicAddress.Create("203.0.113.7")));
        web.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
            var post = new HttpRequestMessage(HttpMethod.Post, "/api/clients")
            {
                Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
                Content = new StringContent("""{"name":"auto-host","serverHost":"198.51.100.99"}""", Encoding.UTF8, "application/json"),
            };
            using var created = await http.SendAsync(post);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            var link = doc.RootElement.GetProperty("joinLink").GetString()!;
            Assert.StartsWith(web.BaseUrl.TrimEnd('/') + "/join/", link); // the request origin, not the detected address
            var token = link[(link.Length - 22)..];
            using var cfg = await http.GetAsync($"/join/{token}/config");
            Assert.Equal(HttpStatusCode.OK, cfg.StatusCode);
            Assert.Equal("203.0.113.7", ClientConfig.Parse(await cfg.Content.ReadAsStringAsync()).Server);
        }
        finally { await web.DisposeAsync(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ServerHost_Body_Field_Is_Ignored_When_No_Detector_Is_Wired()
    {
        var post = new HttpRequestMessage(HttpMethod.Post, "/api/clients")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            Content = new StringContent("""{"name":"no-det","serverHost":"198.51.100.99"}""", Encoding.UTF8, "application/json"),
        };
        using var created = await _http.SendAsync(post);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        Assert.StartsWith(_web.BaseUrl.TrimEnd('/') + "/join/", doc.RootElement.GetProperty("joinLink").GetString()!); // request Host, as before
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Sse_Stream_Delivers_An_Address_Event_When_The_Detector_Changes()
    {
        var detector = PublicAddress.Create(null); // no http in tests — drive it through the pin
        var web = new WebServer(new WebOptions(0, Token, _registry, _clients,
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
            detector.SetPin("203.0.113.21");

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
            Assert.Equal("pin", doc.RootElement.GetProperty("source").GetString());
        }
        finally { await web.DisposeAsync(); }
    }

    // ---- SSE -----------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Sse_Stream_Delivers_Presence_Event()
    {
        using var sseClient = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = Timeout.InfiniteTimeSpan };
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/events?token=" + Token); // EventSource cannot set headers — query token
        using var res = await sseClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);

        using var stream = await res.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        _registry.UpsertDevice(new DeviceStatus("cc", "phone", "100.64.1.9",
            Online: true, LastSeenUtc: DateTime.UtcNow));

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
        Assert.Equal("phone", e.GetProperty("name").GetString());
        Assert.Equal("100.64.1.9", e.GetProperty("overlayIp").GetString());
        Assert.False(e.TryGetProperty("networkId", out _)); // no network dimension on the event anymore
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Sse_Without_Token_Is_401()
    {
        using var res = await SendAsync(HttpMethod.Get, "/api/events");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    // ---- static UI ------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Favicon_Is_Served_As_A_Valid_Icon()
    {
        // Browsers request /favicon.ico on every page load — until plan #83 item 8 that was a silent 404 on every
        // start. The icon rides the same embedded flat catch-all as the index, so the browser gets a real image.
        using var res = await SendAsync(HttpMethod.Get, "/favicon.ico");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("image/x-icon", res.Content.Headers.ContentType?.MediaType);
        var bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.NotEmpty(bytes);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x01, 0x00 }, bytes[..4]); // ICONDIR: reserved 0, type 1 (icon)
        Assert.True(BitConverter.ToUInt16(bytes, 4) >= 1); // ICONDIRENTRY.wCount — at least one image entry
    }

    /// <summary>In-memory IClientAdmin (plan SPLIT T1) for the web tests: mirrors ClientStore's semantics — name
    /// uniqueness among active clients, idempotent revoke, one-time config with a REAL keypair so the node id the
    /// server will expect matches what the web layer joins presence on.</summary>
    private sealed class StubClientAdmin : IClientAdmin
    {
        /// <summary>The server static public key every minted config carries (ClientStore stamps the real one).</summary>
        public static readonly string ServerPubHex = KeyPair.Generate().Public.ToHex();

        private readonly object _gate = new();
        private readonly List<ClientRecord> _records = new();
        private int _n;

        public ClientConfig CreateClient(string name, string serverHost)
        {
            lock (_gate)
            {
                if (_records.Any(r => !r.Revoked && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException($"a client named '{name}' already exists (revoke it first)");
                }

                var kp = KeyPair.Generate();
                var id = $"c-{(++_n).ToString("x")}{Guid.NewGuid():N}"[..8]; // "c-" + 6 hex
                _records.Add(new ClientRecord(id, name, Identity.Display(kp.Id), DateTime.UtcNow, false));
                return new ClientConfig
                {
                    Server = serverHost,
                    TcpPort = 7443,
                    UdpPort = 7443,
                    ServerPubHex = ServerPubHex,
                    Name = name,
                    Network = NetworkInfo.DefaultNetworkId,
                    ClientId = id,
                    NodeKeyHex = kp.Private.ToHex(),
                };
            }
        }

        public IReadOnlyList<ClientRecord> GetClients()
        {
            lock (_gate)
            {
                return _records.ToArray();
            }
        }

        /// <summary>Every store revoke call, found or not — the host's eviction hangs off the real store's revoke.</summary>
        public int RevokeCalls { get; private set; }

        public bool RevokeClient(string clientId)
        {
            lock (_gate)
            {
                RevokeCalls++;
                var at = _records.FindIndex(r => r.ClientId == clientId);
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
