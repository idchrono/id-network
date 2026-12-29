using IdNet.Core;
using IdNet.Core.Coordination;
using IdNet.Server.Web;

namespace IdNet.Tests;

/// <summary>#279 AC 2: the baseline security trio (<c>X-Frame-Options: DENY</c>, <c>X-Content-Type-Options: nosniff</c>,
/// <c>Referrer-Policy: same-origin</c>, no CSP) on EVERY response of the server's embedded web server — the API, SPA,
/// public join path; the mesh host shares the same <c>MapRoutes</c> seam by construction. Presence is asserted on 401 and
/// 404 answers too: the middleware sits ahead of the session gate and every route, which is exactly what these tests
/// pin. Harness mirrors AuthWebApiTests (security off) — real Kestrel on port 0. Spec #621: the client web UI half moved
/// to IdNet.Client.Core.Tests — this project references no client stack.</summary>
public sealed class SecurityHeadersTests : IAsyncLifetime
{
    private const string ServerToken = "secheaders-server-token";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"idnet-secheaders-{Guid.NewGuid():N}");
    private readonly List<IDisposable> _cleanup = [];
    private WebServer _server = null!;
    private HttpClient _serverHttp = null!;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);

        _server = new WebServer(new WebOptions(0, ServerToken, new InMemoryNetworkRegistry(), new ClientStore(null, new byte[32])));
        _server.Start();
        _serverHttp = NewClient(_server.BaseUrl);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var d in _cleanup)
        {
            d.Dispose();
        }

        await _server.DisposeAsync();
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
    [InlineData("/api/clients")]   // API route without a token → 401 from the auth layer — the trio must be on it too
    [InlineData("/")]              // SPA index
    [InlineData("/index.html")]    // static asset via the catch-all
    [InlineData("/join/nonexistent-token")] // public join path (unknown token → error answer, still server-generated)
    [InlineData("/no/such/page")]  // catch-all 404
    public async Task Server_surface_carries_the_trio(string path) // meaningfulness: asserts via AssertTrio (the three security headers on the answer)
    {
        using var res = await _serverHttp.GetAsync(path);
        AssertTrio(res);
    }
}
