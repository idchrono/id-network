using System.Net.Http.Headers;
using IdNet.Client.App;
using IdNet.Core;
using IdNet.Core.Coordination;
using Xunit;
using ServerWebOptions = IdNet.Server.Web.WebOptions;
using ClientWebOptions = IdNet.Client.Web.WebOptions;
using ServerWeb = IdNet.Server.Web.WebServer;
using ClientWeb = IdNet.Client.Web.ClientWebServer;

namespace IdNet.Tests;

/// <summary>#279 AC 2: the baseline security trio (<c>X-Frame-Options: DENY</c>, <c>X-Content-Type-Options: nosniff</c>,
/// <c>Referrer-Policy: same-origin</c>, no CSP) on EVERY response of both embedded web servers — the server's web surface
/// (API, SPA, public join path; the mesh host shares the same <c>MapRoutes</c> seam by construction) and the client web UI.
/// Presence is asserted on 401 and 404 answers too: the middleware sits ahead of the session gate and every route, which is
/// exactly what these tests pin. Harnesses mirror AuthWebApiTests (server, security off) and DesktopWebApiTests (client) —
/// real Kestrel on port 0.</summary>
public sealed class SecurityHeadersTests : IAsyncLifetime
{
    private const string ServerToken = "secheaders-server-token";
    private const string ClientToken = "secheaders-client-token";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"idnet-secheaders-{Guid.NewGuid():N}");
    private readonly List<IDisposable> _cleanup = [];
    private ServerWeb _server = null!;
    private HttpClient _serverHttp = null!;
    private DesktopApp _clientApp = null!;
    private ClientWeb _client = null!;
    private HttpClient _clientHttp = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);

        _server = new ServerWeb(new ServerWebOptions(0, ServerToken, new InMemoryNetworkRegistry(), new ClientStore(null, new byte[32])));
        _server.Start();
        _serverHttp = NewClient(_server.BaseUrl);

        var tmp = Path.Combine(_root, "client");
        _clientApp = new DesktopApp(
            tmp + "-profiles.json",
            accessRulesPath: tmp + "-rules.json",
            routingPath: tmp + "-routing.json",
            portForwardsPath: tmp + "-forwards.json",
            updateSettingsPath: tmp + "-update-settings.json");
        _client = new ClientWeb(new ClientWebOptions("127.0.0.1", 0, ClientToken, _clientApp));
        _client.Start();
        _clientHttp = NewClient(_client.BaseUrl);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var d in _cleanup)
        {
            d.Dispose();
        }

        await _server.DisposeAsync();
        await _client.DisposeAsync();
        _clientApp.Dispose();
        try { Directory.Delete(_root, true); } catch { /* temp cleanup */ }
    }

    private HttpClient NewClient(string baseUrl)
    {
        var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };
        _cleanup.Add(http);
        return http;
    }

    private static void AssertTrio(HttpResponseMessage res)
    {
        Assert.Equal("DENY", Assert.Single(res.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("nosniff", Assert.Single(res.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("same-origin", Assert.Single(res.Headers.GetValues("Referrer-Policy")));
        Assert.False(res.Headers.Contains("Content-Security-Policy")); // deliberately no CSP (single-file bundles; spec #279)
    }

    [Theory]
    [InlineData("/api/clients")]   // API route without a token → 401 from the auth layer — the trio must be on it too
    [InlineData("/")]              // SPA index
    [InlineData("/index.html")]    // static asset via the catch-all
    [InlineData("/join/nonexistent-token")] // public join path (unknown token → error answer, still server-generated)
    [InlineData("/no/such/page")]  // catch-all 404
    public async Task Server_surface_carries_the_trio(string path)
    {
        using var res = await _serverHttp.GetAsync(path);
        AssertTrio(res);
    }

    [Theory]
    [InlineData("/api/state")]  // unauthed 401 — the trio must be on the auth failure too
    [InlineData("/")]           // client SPA index
    [InlineData("/missing")]    // client catch-all 404
    public async Task Client_surface_carries_the_trio(string path)
    {
        using var res = await _clientHttp.GetAsync(path);
        AssertTrio(res);
    }

    [Fact]
    public async Task Client_ok_answer_carries_the_trio()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ClientToken);
        using var res = await _clientHttp.SendAsync(req);
        Assert.Equal(System.Net.HttpStatusCode.OK, res.StatusCode);
        AssertTrio(res);
    }
}
