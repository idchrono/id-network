using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The server-APPROVED gateway device property (plan server-admission-hardening #213, migration option (a)):
/// the store defaults every record to NOT approved — an old clients.json row without the field reads false — and
/// <see cref="ClientStore.SetApprovedGateway"/> behaves like the rename path (unknown id → KeyNotFound, revoked →
/// InvalidOperation, same-value → silent no-op) raising <see cref="ClientGatewayApprovalChanged"/> exactly once per real
/// transition. Over HTTP: PATCH {"approvedGateway":true} → 204 + the flag projected by GET /api/clients, {"name":…}
/// alone keeps its exact old semantics, and the central token gate refuses the write without a token (spec AC 8 + AC 9).</summary>
public class ApprovedGatewayApiTests : IAsyncLifetime
{
    private const string Token = "gateway-approval-token";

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

    private async Task<string> AddDeviceAsync(string name)
    {
        using var res = await SendAsync(HttpMethod.Post, "/api/clients", new { name });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("client").GetProperty("clientId").GetString()!;
    }

    private async Task<JsonElement> GetClientAsync(string clientId)
    {
        using var res = await SendAsync(HttpMethod.Get, "/api/clients");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var row = doc.RootElement.GetProperty("clients").EnumerateArray().FirstOrDefault(c => c.GetProperty("clientId").GetString() == clientId);
        return row.Clone();
    }

    // ---- store level -------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Record_Defaults_To_Not_Approved_And_Set_Approves_With_One_Event_Per_Transition()
    {
        var store = new ClientStore(path: null, serverPub: KeyPair.Generate().Public);
        var cfg = store.CreateClient("exit-node", "example:7443");

        var record = store.GetClients().Single(c => c.ClientId == cfg.ClientId);
        Assert.False(record.ApprovedGateway); // migration (a): nothing approved by default

        var events = new List<ClientGatewayApprovalChanged>();
        store.ClientGatewayApprovalChanged += events.Add;

        store.SetApprovedGateway(cfg.ClientId!, true);
        Assert.True(store.GetClients().Single(c => c.ClientId == cfg.ClientId).ApprovedGateway);
        Assert.Single(events);
        Assert.Equal(cfg.ClientId, events[0].ClientId);
        Assert.Equal(record.NodeIdHex, events[0].NodeIdHex);
        Assert.True(events[0].Approved);

        store.SetApprovedGateway(cfg.ClientId!, true); // same value: silent no-op — no persist, no second event
        Assert.Single(events);

        store.SetApprovedGateway(cfg.ClientId!, false); // revoking the approval is a real transition, too
        Assert.Equal(2, events.Count);
        Assert.False(events[1].Approved);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SetApprovedGateway_Refuses_Unknown_And_Revoked_Records()
    {
        var store = new ClientStore(path: null, serverPub: KeyPair.Generate().Public);
        var cfg = store.CreateClient("laptop", "example:7443");
        Assert.Throws<KeyNotFoundException>(() => store.SetApprovedGateway("c-deadbeef", true));
        store.RevokeClient(cfg.ClientId!);
        Assert.Throws<InvalidOperationException>(() => store.SetApprovedGateway(cfg.ClientId!, true)); // audit rows stay as-is
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Old_Clients_Json_Without_The_Field_Loads_As_Not_Approved()
    {
        // A clients.json written BEFORE #213: no approvedGateway field anywhere in the row.
        var path = Path.Combine(TestTempDir.Create("clients"), $"idnet-clients-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
            { "clients": [ { "clientId": "c-legacy01", "name": "old-router", "nodeIdHex": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "pubKeyHex": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "createdAtUtc": "2026-01-01T00:00:00Z", "revoked": false } ] }
            """);
        try
        {
            var store = new ClientStore(path, KeyPair.Generate().Public);
            Assert.False(store.GetClients().Single().ApprovedGateway); // migration (a) default — no silent approvals from an old file
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- HTTP level --------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Patch_Approved_Gateway_204_Then_Get_Projects_It()
    {
        var clientId = await AddDeviceAsync("exit-box");
        Assert.False((await GetClientAsync(clientId)).GetProperty("approvedGateway").GetBoolean()); // absent until approved

        // Same token gate as every other verb on the route: without the bearer token the approval is not even read (AC 9).
        using (var anon = await SendAsync(HttpMethod.Patch, $"/api/clients/{clientId}", new { approvedGateway = true }, auth: false))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        }

        using (var res = await SendAsync(HttpMethod.Patch, $"/api/clients/{clientId}", new { approvedGateway = true }))
        {
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        }

        Assert.True((await GetClientAsync(clientId)).GetProperty("approvedGateway").GetBoolean());

        // Revoke the approval the same way, and confirm the name half of the route is untouched by the new field.
        using (var both = await SendAsync(HttpMethod.Patch, $"/api/clients/{clientId}", new { name = "exit-box-2", approvedGateway = false }))
        {
            Assert.Equal(HttpStatusCode.NoContent, both.StatusCode);
        }

        var after = await GetClientAsync(clientId);
        Assert.Equal("exit-box-2", after.GetProperty("name").GetString());
        Assert.False(after.GetProperty("approvedGateway").GetBoolean());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Patch_Errors_Map_Like_Rename_And_Name_Only_Keeps_Old_Behaviour()
    {
        var alpha = await AddDeviceAsync("alpha");
        await AddDeviceAsync("bravo");

        async Task<HttpStatusCode> PatchAsync(string id, object? body)
        {
            using var res = await SendAsync(HttpMethod.Patch, $"/api/clients/{id}", body);
            return res.StatusCode;
        }

        Assert.Equal(HttpStatusCode.NoContent, await PatchAsync(alpha, new { name = "renamed" })); // {"name":…} alone: exact old behaviour (204)
        Assert.Equal(HttpStatusCode.BadRequest, await PatchAsync(alpha, new { approvedGateway = true, name = "Bad Name" })); // name validated as before
        Assert.Equal(HttpStatusCode.BadRequest, await PatchAsync(alpha, new { })); // neither field: still the old 400
        Assert.Equal(HttpStatusCode.BadRequest, await PatchAsync(alpha, null)); // no body at all: a 400, not a 500
        Assert.Equal(HttpStatusCode.NotFound, await PatchAsync("c-deadbe", new { approvedGateway = true })); // unknown id
        Assert.Equal(HttpStatusCode.Conflict, await PatchAsync(alpha, new { name = "bravo" })); // a name an ACTIVE client already holds — old 409 rule intact
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Patch_Approve_On_Revoked_Row_Conflicts()
    {
        var clientId = await AddDeviceAsync("zombie");
        using (var del = await SendAsync(HttpMethod.Delete, $"/api/clients/{clientId}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        }

        using var res = await SendAsync(HttpMethod.Patch, $"/api/clients/{clientId}", new { approvedGateway = true });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode); // revoked audit rows change nothing, not even the flag
    }
}
