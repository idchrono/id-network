using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>Join-link re-issue (#81 item 4, extended by #197) driven through the real HTTP endpoints over a REAL
/// ClientStore (in-memory: null path) + real JoinLinkStore + the presence mock: "Add device" then
/// POST /api/clients/{clientId}/join-link must answer the never-connected admin with a fresh WORKING link whose old
/// token is atomically burned; a client that HAS connected (registry presence, or the durable assigned overlay IP) is
/// refused with 409 until the caller sends {"replace":true}, which rotates the identity in place, burns every old link,
/// keeps clientId/name/address and raises exactly one ClientIdentityRotated event; the embedded server node and revoked
/// clients stay refused, and revocation after a re-issue still blocks redemption.</summary>
public class JoinLinkReissueWebApiTests : IAsyncLifetime
{
    private const string Token = "reissue-admin-token";

    private string? _serverNodeId; // what the host's WebOptions.ServerNodeId returns (the embedded node's id once loaded)

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly ClientStore _clients = new(path: null, serverPub: KeyPair.Generate().Public);
    private readonly JoinLinkStore _joinLinks = new();
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public ValueTask InitializeAsync()
    {
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients, _joinLinks, ServerNodeId: () => _serverNodeId));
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

    /// <summary>POSTs a client and returns (clientId, token) from the one-time link in the 201 response.</summary>
    private async Task<(string ClientId, string Token)> AddDeviceAsync(string name)
    {
        using var res = await AuthAsync(HttpMethod.Post, "/api/clients", new { name });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var clientId = doc.RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
        var link = doc.RootElement.GetProperty("joinLink").GetString()!;
        return (clientId, link[(link.Length - 22)..]);
    }

    private async Task<ClientConfig> RedeemConfigAsync(string token)
    {
        using var res = await SendAsync(HttpMethod.Get, $"/join/{token}/config");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return ClientConfig.Parse(await res.Content.ReadAsStringAsync());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reissue_Pending_Link_Returns_201_New_Working_Token_Burning_The_Old_One()
    {
        var (clientId, oldToken) = await AddDeviceAsync("pending-phone");
        var nodeIdBefore = _clients.GetClients().Single(c => c.ClientId == clientId).NodeIdHex;

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, $"/api/clients/{clientId}/join-link")).StatusCode); // authorized like the rest of /api/
        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Post, "/api/clients/c-deadbe/join-link")).StatusCode); // typo'd id says so, mints nothing

        using var res = await AuthAsync(HttpMethod.Post, $"/api/clients/{clientId}/join-link");
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var newToken = ExtractToken(doc.RootElement.GetProperty("joinLink").GetString()!);
        Assert.NotEqual(oldToken, newToken);
        Assert.Equal(clientId, doc.RootElement.GetProperty("client").GetProperty("clientId").GetString());
        Assert.Equal("pending-phone", doc.RootElement.GetProperty("client").GetProperty("name").GetString());
        Assert.Equal(NetworkInfo.DefaultNetworkId, doc.RootElement.GetProperty("client").GetProperty("networkId").GetString());
        Assert.True(DateTime.Parse(doc.RootElement.GetProperty("joinExpiresAtUtc").GetString()!).ToUniversalTime() > DateTime.UtcNow.AddMinutes(9)); // fresh full TTL, AddClientResponse shape

        // The old link is dead the moment the new one exists — burned, not merely shadowed.
        using var oldStatus = await SendAsync(HttpMethod.Get, $"/join/{oldToken}/status");
        using var oldDoc = JsonDocument.Parse(await oldStatus.Content.ReadAsStringAsync());
        Assert.False(oldDoc.RootElement.GetProperty("live").GetBoolean());
        Assert.Equal("replaced", oldDoc.RootElement.GetProperty("reason").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/join/{oldToken}/config")).StatusCode);

        // The new link delivers a working config for the SAME identity (the pending config was re-minted verbatim).
        var cfg = await RedeemConfigAsync(newToken);
        Assert.Equal(clientId, cfg.ClientId);
        Assert.Equal("pending-phone", cfg.Name);
        Assert.Equal(nodeIdBefore, Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)).Id));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reissue_After_Spent_Link_Rotates_The_Never_Used_Identity()
    {
        var (clientId, oldToken) = await AddDeviceAsync("spent-phone");
        var nodeIdBefore = _clients.GetClients().Single(c => c.ClientId == clientId).NodeIdHex;
        var spent = await RedeemConfigAsync(oldToken); // the link was used before the device ever joined

        using var res = await AuthAsync(HttpMethod.Post, $"/api/clients/{clientId}/join-link");
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var newToken = ExtractToken(JsonDocument.Parse(await res.Content.ReadAsStringAsync())
            .RootElement.GetProperty("joinLink").GetString()!);

        // The spent link stays dead for the reason it died; the new link works with a FRESH keypair under the same
        // clientId/name — the identity was never used by anyone, so rotating it is safe and leaves nothing stale.
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/join/{oldToken}/config")).StatusCode);
        var cfg = await RedeemConfigAsync(newToken);
        Assert.Equal(clientId, cfg.ClientId);
        Assert.Equal("spent-phone", cfg.Name);
        Assert.NotEqual(spent.NodeKeyHex, cfg.NodeKeyHex);

        var nodeIdAfter = _clients.GetClients().Single(c => c.ClientId == clientId).NodeIdHex;
        Assert.NotEqual(nodeIdBefore, nodeIdAfter); // the record moved to the new identity in place (same clientId)
        Assert.Equal(nodeIdAfter, Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)).Id));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reissue_With_Replace_Rotates_A_Connected_Client_And_Burns_Its_Links()
    {
        var (clientId, oldToken) = await AddDeviceAsync("joined-phone");
        var oldNodeId = NodeIdOf(clientId);
        _clients.SetAssignedIp(oldNodeId, "100.64.1.7"); // a registration persisted this — the device has joined
        _registry.UpsertDevice(new DeviceStatus(oldNodeId, "joined-phone", "100.64.1.7", Online: true, LastSeenUtc: DateTime.UtcNow));
        var events = new List<ClientIdentityRotatedEvent>();
        _clients.ClientIdentityRotated += e => events.Add(e);

        using var res = await AuthAsync(HttpMethod.Post, $"/api/clients/{clientId}/join-link", new { replace = true });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var newToken = ExtractToken(JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("joinLink").GetString()!);

        // Same device, fresh identity: clientId/name/overlay IP survive, the keypair does not.
        var record = _clients.GetClients().Single(c => c.ClientId == clientId);
        Assert.Equal(("joined-phone", "100.64.1.7"), (record.Name, _clients.FindByNodeId(record.NodeIdHex)!.AssignedIp));
        Assert.NotEqual(oldNodeId, record.NodeIdHex);
        Assert.Null(_clients.FindByNodeId(oldNodeId)); // the old identity's next handshake is refused as an unknown key
        var e = Assert.Single(events); // the host wires this to session eviction + allow-list migration
        Assert.Equal((clientId, oldNodeId, record.NodeIdHex), (e.ClientId, e.OldNodeIdHex, e.NewNodeIdHex));

        // Every earlier token is dead and says why; the new one delivers the new identity.
        Assert.Equal("replaced", await StatusReasonAsync(oldToken));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/join/{oldToken}/config")).StatusCode);
        var cfg = await RedeemConfigAsync(newToken);
        Assert.Equal(clientId, cfg.ClientId);
        Assert.Equal(record.NodeIdHex, Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)).Id));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reissue_Without_Replace_Refuses_A_Connected_Client_And_Burns_Nothing()
    {
        // Online or offline, a joined client is refused until the replacement is confirmed — and the refusal changes
        // nothing: the record keeps its identity and a pending link stays redeemable.
        foreach (var online in new[] { true, false })
        {
            var name = online ? "joined-online" : "joined-offline";
            var (clientId, token) = await AddDeviceAsync(name);
            var nodeId = NodeIdOf(clientId);
            _registry.UpsertDevice(new DeviceStatus(nodeId, name, online ? "100.64.1.7" : "100.64.1.8", Online: online, LastSeenUtc: DateTime.UtcNow));

            using (var res = await AuthAsync(HttpMethod.Post, $"/api/clients/{clientId}/join-link"))
            {
                Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
                var body = await res.Content.ReadAsStringAsync();
                Assert.Contains("already connected", body);
                Assert.Contains("replacement is confirmed", body);
            }

            Assert.Equal(nodeId, NodeIdOf(clientId)); // nothing rotated
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/join/{token}/config")).StatusCode); // nothing burned
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reissue_With_Replace_Accepts_A_Record_Whose_Assigned_Ip_Outlived_The_Registry()
    {
        // The device joined once and the server restarted: the presence mock is empty and the link was spent before the
        // restart — the durable proof the identity is in use is the record's persisted overlay IP, and the confirmed
        // replacement is exactly what makes the rotation allowed.
        var (clientId, spentToken) = await AddDeviceAsync("restarted-phone");
        await RedeemConfigAsync(spentToken);
        var oldNodeId = NodeIdOf(clientId);
        _clients.SetAssignedIp(oldNodeId, "100.64.9.9");

        using var res = await AuthAsync(HttpMethod.Post, $"/api/clients/{clientId}/join-link", new { replace = true });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var record = _clients.GetClients().Single(c => c.ClientId == clientId);
        Assert.NotEqual(oldNodeId, record.NodeIdHex);
        Assert.Equal("100.64.9.9", _clients.FindByNodeId(record.NodeIdHex)!.AssignedIp); // the address stays
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reissue_With_Replace_Keeps_A_Never_Connected_Client_Non_Destructive()
    {
        // The flag only matters for a joined identity: a never-connected device still gets its pending link re-minted for
        // the SAME unused config, with no rotation and no event.
        var (clientId, oldToken) = await AddDeviceAsync("pending-replace");
        var oldNodeId = NodeIdOf(clientId);
        var events = new List<ClientIdentityRotatedEvent>();
        _clients.ClientIdentityRotated += e => events.Add(e);

        using var res = await AuthAsync(HttpMethod.Post, $"/api/clients/{clientId}/join-link", new { replace = true });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var newToken = ExtractToken(JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("joinLink").GetString()!);
        Assert.Empty(events);
        Assert.Equal(oldNodeId, NodeIdOf(clientId));
        Assert.Equal("replaced", await StatusReasonAsync(oldToken));
        var cfg = await RedeemConfigAsync(newToken);
        Assert.Equal(oldNodeId, Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)).Id));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reissue_Refuses_The_Embedded_Server_Node_By_Name_And_By_Node_Id()
    {
        // The server's own mesh identity is a client record; rotating it would orphan server-node-key.json's keypair.
        foreach (var name in new[] { "server", "server-abc12345" })
        {
            var (clientId, _) = await AddDeviceAsync(name);
            var nodeId = NodeIdOf(clientId);
            _clients.SetAssignedIp(nodeId, "100.64.0.1"); // joined — the guard must still win
            _registry.UpsertDevice(new DeviceStatus(nodeId, name, "100.64.0.1", Online: true, LastSeenUtc: DateTime.UtcNow));

            using var res = await AuthAsync(HttpMethod.Post, $"/api/clients/{clientId}/join-link", new { replace = true });
            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            Assert.Contains("embedded node", await res.Content.ReadAsStringAsync());
            Assert.Equal(nodeId, NodeIdOf(clientId));
        }

        // A renamed embedded node is caught by the node id the host supplies.
        var (routerId, _) = await AddDeviceAsync("router");
        var routerNode = NodeIdOf(routerId);
        _clients.SetAssignedIp(routerNode, "100.64.0.2");
        _serverNodeId = routerNode;

        using var byId = await AuthAsync(HttpMethod.Post, $"/api/clients/{routerId}/join-link", new { replace = true });
        Assert.Equal(HttpStatusCode.Conflict, byId.StatusCode);
        Assert.Equal(routerNode, NodeIdOf(routerId));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Clients_Rows_Carry_EverConnected()
    {
        // The SPA's row renders the destructive confirm from this bit — a never-connected row must not claim it.
        var (pendingId, _) = await AddDeviceAsync("pending-row");
        var (joinedId, _) = await AddDeviceAsync("joined-row");
        _clients.SetAssignedIp(NodeIdOf(joinedId), "100.64.2.2");

        using var res = await AuthAsync(HttpMethod.Get, "/api/clients");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var rows = doc.RootElement.GetProperty("clients").EnumerateArray()
            .ToDictionary(r => r.GetProperty("clientId").GetString()!, r => r.GetProperty("everConnected").GetBoolean());
        Assert.False(rows[pendingId]);
        Assert.True(rows[joinedId]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reissue_Refused_For_Revoked_And_Revocation_After_Reissue_Still_Blocks_Redemption()
    {
        var (revokedId, _) = await AddDeviceAsync("doomed-phone");
        Assert.Equal(HttpStatusCode.NoContent, (await AuthAsync(HttpMethod.Delete, $"/api/clients/{revokedId}")).StatusCode);
        using (var res = await AuthAsync(HttpMethod.Post, $"/api/clients/{revokedId}/join-link"))
        {
            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            Assert.Contains("revoked", await res.Content.ReadAsStringAsync());
        }

        // Re-issue for a live never-connected client, then revoke: the re-issued link is tied to the same clientId,
        // so the redemption-time revocation check keeps blocking it — re-issue cannot smuggle a revoked device in.
        var (doomedId, firstToken) = await AddDeviceAsync("later-doomed");
        string reissued;
        using (var res = await AuthAsync(HttpMethod.Post, $"/api/clients/{doomedId}/join-link"))
        {
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
            reissued = ExtractToken(JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("joinLink").GetString()!);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await AuthAsync(HttpMethod.Delete, $"/api/clients/{doomedId}")).StatusCode);
        using var cfg = await SendAsync(HttpMethod.Get, $"/join/{reissued}/config");
        Assert.Equal(HttpStatusCode.NotFound, cfg.StatusCode);
        Assert.Contains("revoked", await cfg.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/join/{firstToken}/config")).StatusCode);
    }

    private async Task<string> StatusReasonAsync(string token)
    {
        using var res = await SendAsync(HttpMethod.Get, $"/join/{token}/status");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var live = doc.RootElement.GetProperty("live").GetBoolean();
        return live ? "live" : doc.RootElement.GetProperty("reason").GetString()!;
    }

    private string NodeIdOf(string clientId) => _clients.GetClients().Single(c => c.ClientId == clientId).NodeIdHex;

    private static string ExtractToken(string joinLink) => joinLink[(joinLink.Length - 22)..];
}
