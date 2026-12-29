using System.Net.Http.Headers;
using IdNet.Client.App;
using IdNet.Client.Web;

namespace IdNet.Tests;

/// <summary>#279 AC 2: the baseline security trio (<c>X-Frame-Options: DENY</c>, <c>X-Content-Type-Options: nosniff</c>,
/// <c>Referrer-Policy: same-origin</c>, no CSP) on EVERY response of the client's embedded web server — the client web UI.
/// Presence is asserted on 401 and 404 answers too: the middleware sits ahead of the session gate and every route, which
/// is exactly what these tests pin. Harness mirrors DesktopWebApiTests — real Kestrel on port 0. Spec #621: the server's
/// web surface half lives in IdNet.Server.Tests — this project references no server stack.</summary>
public sealed class SecurityHeadersTests : IAsyncLifetime
{
    private const string ClientToken = "secheaders-client-token";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"idnet-secheaders-{Guid.NewGuid():N}");
    private readonly List<IDisposable> _cleanup = [];
    private DesktopApp _clientApp = null!;
    private ClientWebServer _client = null!;
    private HttpClient _clientHttp = null!;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);

        var tmp = Path.Combine(_root, "client");
        _clientApp = TestClientApp.Create(
            tmp + "-profiles.json",
            routingPath: tmp + "-routing.json",
            updateSettingsPath: tmp + "-update-settings.json");
        _client = new ClientWebServer(new WebOptions("127.0.0.1", 0, ClientToken, _clientApp));
        _client.Start();
        _clientHttp = NewClient(_client.BaseUrl);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var d in _cleanup)
        {
            d.Dispose();
        }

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

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("/api/state")]  // unauthed 401 — the trio must be on the auth failure too
    [InlineData("/")]           // client SPA index
    [InlineData("/missing")]    // client catch-all 404
    public async Task Client_surface_carries_the_trio(string path) // meaningfulness: asserts via AssertTrio (the three security headers on the answer)
    {
        using var res = await _clientHttp.GetAsync(path);
        AssertTrio(res);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Client_ok_answer_carries_the_trio()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ClientToken);
        using var res = await _clientHttp.SendAsync(req);
        Assert.Equal(System.Net.HttpStatusCode.OK, res.StatusCode);
        AssertTrio(res);
    }
}
