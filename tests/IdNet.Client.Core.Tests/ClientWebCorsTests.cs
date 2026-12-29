using System.Net;
using System.Net.Http.Headers;
using IdNet.Client.App;
using IdNet.Client.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The client web control plane's CORS origin allowlist (spec #380, Approach §5): one small boundary addition
/// for a native admin shell on another origin (the OpenWrt LuCI view). An allowlisted Origin gets the matching
/// Access-Control-Allow-Origin and a preflight OPTIONS answers 204 before auth; a non-allowlisted Origin gets no CORS
/// headers; the per-request Bearer check is unchanged. Over real HTTP, the same pattern as DesktopWebApiTests.</summary>
public class ClientWebCorsTests : IAsyncLifetime
{
    private const string Token = "test-client-token";
    private const string Allowed = "http://192.168.1.1";

    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-cors-").FullName;
    private DesktopApp _app = null!;
    private ClientWebServer _web = null!;
    private HttpClient _http = null!;

    public ValueTask InitializeAsync()
    {
        _app = TestClientApp.Create(Path.Combine(_dir, "profiles.json"), statsPath: Path.Combine(_dir, "stats.json"),
            routingPath: Path.Combine(_dir, "routing.json"), updateSettingsPath: Path.Combine(_dir, "update-settings.json"));
        _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, _app, CorsOrigins: [Allowed, "https://192.168.1.1"]));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        _app.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string? origin, bool auth = true)
    {
        var req = new HttpRequestMessage(method, path);
        if (auth)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        }

        if (origin is not null)
        {
            req.Headers.TryAddWithoutValidation("Origin", origin);
        }

        return req;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Preflight_From_An_Allowed_Origin_Answers_204_With_The_Cors_Headers()
    {
        var res = await _http.SendAsync(Request(HttpMethod.Options, "/api/state", Allowed, auth: false));

        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        Assert.Equal(Allowed, res.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("Origin", res.Headers.GetValues("Vary"));
        Assert.Contains("Authorization", res.Headers.GetValues("Access-Control-Allow-Headers").Single());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Allowed_Origin_Get_Carries_The_Matching_Allow_Origin()
    {
        var res = await _http.SendAsync(Request(HttpMethod.Get, "/api/state", Allowed));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(Allowed, res.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Non_Allowed_Origin_Gets_No_Cors_Header()
    {
        var res = await _http.SendAsync(Request(HttpMethod.Get, "/api/state", "http://evil.example.com"));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode); // the Bearer check still passes — CORS is the browser's boundary
        Assert.False(res.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Bearer_Check_Is_Unchanged_Missing_Token_Is_401_Even_For_An_Allowed_Origin()
    {
        var res = await _http.SendAsync(Request(HttpMethod.Get, "/api/state", Allowed, auth: false));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Preflight_From_A_Non_Allowed_Origin_Is_Not_Short_Circuited()
    {
        var res = await _http.SendAsync(Request(HttpMethod.Options, "/api/state", "http://evil.example.com", auth: false));
        Assert.False(res.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.NotEqual(HttpStatusCode.NoContent, res.StatusCode);
    }
}
