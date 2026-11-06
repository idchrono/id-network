using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>Join-link re-issue (plan server-ux-silent-state-traps #81 item 4) driven through the real HTTP endpoints
/// over a REAL ClientStore (in-memory: null path) + real JoinLinkStore + the T0 presence mock: "Add device" then
/// POST /api/clients/{clientId}/join-link must answer the never-connected admin with a fresh WORKING link whose old
/// token is atomically burned; a client whose identity is in use (registry presence, or an assigned overlay IP that
/// survives a restart the registry does not) is refused with 409 while its existing links stay valid; a revoked
/// client stays refused, and revocation after a re-issue still blocks redemption.</summary>
public class JoinLinkReissueWebApiTests : IAsyncLifetime
{
    private const string Token = "reissue-admin-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly ClientStore _clients = new(path: null, serverPub: KeyPair.Generate().Public);
    private readonly JoinLinkStore _joinLinks = new();
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients, _joinLinks));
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

    [Fact]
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

    [Fact]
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

    [Fact]
    public async Task Reissue_Refused_For_Connected_Client_And_Its_Existing_Link_Stays_Valid()
    {
        var (liveId, liveToken) = await AddDeviceAsync("joined-phone");
        _registry.UpsertDevice(new DeviceStatus(_clients.GetClients().Single(c => c.ClientId == liveId).NodeIdHex,
            "joined-phone", "100.64.1.7", Online: true, LastSeenUtc: DateTime.UtcNow));

        using (var res = await AuthAsync(HttpMethod.Post, $"/api/clients/{liveId}/join-link"))
        {
            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            Assert.Contains("already connected", await res.Content.ReadAsStringAsync());
        }

        // A refusal burns nothing — the pending link still redeems.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/join/{liveToken}/config")).StatusCode);

        // Offline but still in the registry = the identity has been used; refused the same way.
        var (offId, offToken) = await AddDeviceAsync("dropped-phone");
        _registry.UpsertDevice(new DeviceStatus(_clients.GetClients().Single(c => c.ClientId == offId).NodeIdHex,
            "dropped-phone", "100.64.1.8", Online: false, LastSeenUtc: DateTime.UtcNow.AddHours(-1)));
        Assert.Equal(HttpStatusCode.Conflict, (await AuthAsync(HttpMethod.Post, $"/api/clients/{offId}/join-link")).StatusCode);
        Assert.Equal("live", await StatusReasonAsync(offToken)); // untouched: still pending, just not re-issue-able
    }

    [Fact]
    public async Task Reissue_Refused_When_The_Record_Carries_An_Assigned_Ip_A_Registrar_Restart_Forgot()
    {
        // The device joined once and the server restarted: the presence mock is empty and the link was spent before
        // the restart — the durable proof the identity is in use is the record's persisted overlay IP, so the store
        // refuses the identity-rotating re-issue even though the registry forgot everything.
        var (clientId, spentToken) = await AddDeviceAsync("restarted-phone");
        await RedeemConfigAsync(spentToken);
        _clients.SetAssignedIp(_clients.GetClients().Single(c => c.ClientId == clientId).NodeIdHex, "100.64.9.9");

        using var res = await AuthAsync(HttpMethod.Post, $"/api/clients/{clientId}/join-link");
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("already joined", await res.Content.ReadAsStringAsync());
    }

    [Fact]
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

    private static string ExtractToken(string joinLink) => joinLink[(joinLink.Length - 22)..];
}
