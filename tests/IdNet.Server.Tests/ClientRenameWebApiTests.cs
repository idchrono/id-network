using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>Rename (plan server-ux-mesh-tiles-device-tools #83 item 4) driven through the real HTTP endpoints over a
/// REAL ClientStore + the T0 presence mock: PATCH /api/clients/{clientId} {"name": …} answers the token-carrying admin
/// with 204 and the next GET /api/clients projects the new name under the SAME clientId and node id (metadata-only —
/// the identity is untouched); a request without the token stays unauthorized like every other verb on the route, and
/// missing/unsafe names, unknown ids, duplicate active names and revoked records map to 400/404/409 without disturbing
/// the row. Persistence of the renamed record across a restart is the store's own AC (ClientStoreTests).</summary>
public class ClientRenameWebApiTests : IAsyncLifetime
{
    private const string Token = "rename-admin-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly ClientStore _clients = new(path: null, serverPub: KeyPair.Generate().Public);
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

    private Task<HttpResponseMessage> SendAsync(HttpMethod m, string path, object? body = null, bool auth = true)
    {
        var req = new HttpRequestMessage(m, path);
        if (auth)
        {
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
        }

        if (body is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        return _http.SendAsync(req);
    }

    /// <summary>POSTs a client ("Add device") and returns its clientId from the 201 response.</summary>
    private async Task<string> AddDeviceAsync(string name)
    {
        using var res = await SendAsync(HttpMethod.Post, "/api/clients", new { name });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
    }

    /// <summary>GETs /api/clients and returns the row of the given clientId (JsonValueKind.Undefined when absent).</summary>
    private async Task<JsonElement> GetClientAsync(string clientId)
    {
        using var res = await SendAsync(HttpMethod.Get, "/api/clients");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var row = doc.RootElement.GetProperty("clients").EnumerateArray().FirstOrDefault(c => c.GetProperty("clientId").GetString() == clientId);
        return row.Clone(); // detach: the doc dies with this method, the element must outlive it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Rename_Patch_204_Then_Get_Shows_New_Name_Same_Identity()
    {
        var clientId = await AddDeviceAsync("old-phone");
        var before = await GetClientAsync(clientId);
        Assert.Equal(JsonValueKind.Object, before.ValueKind);
        var nodeIdBefore = before.GetProperty("nodeIdHex").GetString();

        // Same token gate as every other verb on /api/clients: without the bearer token the rename is not even read.
        using (var anon = await SendAsync(HttpMethod.Patch, $"/api/clients/{clientId}", new { name = "sneaky" }, auth: false))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        }

        using (var res = await SendAsync(HttpMethod.Patch, $"/api/clients/{clientId}", new { name = "nana-phone" }))
        {
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode); // the DELETE-revoke idiom: 204, the UI refetches
        }

        var after = await GetClientAsync(clientId);
        Assert.Equal("nana-phone", after.GetProperty("name").GetString());
        Assert.Equal(clientId, after.GetProperty("clientId").GetString());
        Assert.Equal(nodeIdBefore, after.GetProperty("nodeIdHex").GetString()); // metadata-only: the identity is untouched
        Assert.False(after.GetProperty("revoked").GetBoolean());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Rename_Rejects_Missing_Unknown_Duplicate_And_Revoked_With_400_404_409()
    {
        var alpha = await AddDeviceAsync("alpha");
        var bravo = await AddDeviceAsync("bravo");

        async Task<HttpStatusCode> PatchAsync(string id, object? body)
        {
            using var res = await SendAsync(HttpMethod.Patch, $"/api/clients/{id}", body);
            return res.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await PatchAsync(bravo, new { name = "Bad Name" })); // not a DNS-safe label (uppercase is refused here, as by POST)
        Assert.Equal(HttpStatusCode.BadRequest, await PatchAsync(bravo, new { })); // missing name
        Assert.Equal(HttpStatusCode.BadRequest, await PatchAsync(bravo, null)); // no body at all: a 400, not a 500
        Assert.Equal(HttpStatusCode.NotFound, await PatchAsync("c-deadbe", new { name = "free-name" })); // unknown id
        Assert.Equal(HttpStatusCode.Conflict, await PatchAsync(bravo, new { name = "alpha" })); // a name an ACTIVE client already holds

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/clients/{alpha}")).StatusCode);
        using (var revoked = await SendAsync(HttpMethod.Patch, $"/api/clients/{alpha}", new { name = "zombie-name" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, revoked.StatusCode); // a revoked audit row cannot be renamed
            Assert.Contains("revoked", await revoked.Content.ReadAsStringAsync());
        }

        Assert.Equal("bravo", (await GetClientAsync(bravo)).GetProperty("name").GetString()); // none of the refusals disturbed the row
    }
}
