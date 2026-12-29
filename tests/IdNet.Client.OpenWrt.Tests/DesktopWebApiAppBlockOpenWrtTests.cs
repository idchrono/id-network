using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.OpenWrt;
using IdNet.Client.Platform;
using IdNet.Client.Web;

namespace IdNet.Tests;

/// <summary>The desktop web control plane's app→block gate on OpenWrt (spec #380), the OpenWrt half of the divided
/// DesktopWebApiTests (spec #621): the shared desktop web-API surface lives in IdNet.Client.Core.Tests; what moves here
/// is the test that drives the REAL OpenWrtPlatform through the /api/routing save gate and its appBlockReason surface.
/// The PlatformWeb/FakeInventory fakes are this file's own copies (the per-file-fake pattern; the originals stay private
/// to DesktopWebApiTests).</summary>
public class DesktopWebApiAppBlockOpenWrtTests
{
    private const string Token = "test-client-token";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_App_Block_On_OpenWrt_Is_400_Naming_The_OpenWrt_Reason()
    {
        // Spec #380: the router cannot see LAN devices' apps — an app→block row is refused at save with the named
        // OpenWrt reason (the refuse-by-name convention the exit role mirrors), and the reason rides the table's own
        // surface so the SPA shows it. The platform's AppExitNodesUnsupported also mirrors to state.appExitNodesReason.
        var platform = new OpenWrtPlatform();
        var reason = ((IClientPlatform)platform).AppBlockUnsupported;
        Assert.NotNull(reason);
        Assert.Contains("OpenWrt", reason!, StringComparison.Ordinal);

        await using var openwrt = new PlatformWeb(platform);
        var put = await openwrt.PutRoutingAsync("""{"rules":[{"id":"a1","kind":"app","match":"firefox","action":"block"}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Equal($"rule #1: {reason}", await ErrorAsync(put));

        var routing = await openwrt.GetJsonAsync("/api/routing");
        Assert.Equal(reason, routing.GetProperty("appBlockReason").GetString());
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage res)
    {
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("error").GetString();
    }

    /// <summary>One launchable app — enough for <c>platform.apps</c> to turn true.</summary>
    private sealed class FakeInventory : IAppInventory
    {
        public IReadOnlyList<LaunchableApp> ListApps() => [new LaunchableApp("Firefox", "firefox")];
    }

    /// <summary>A second web server over its own <see cref="DesktopApp"/> (temp files, an app inventory) and a given platform.</summary>
    private sealed class PlatformWeb : IAsyncDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("idnet-web-platform-").FullName;
        private readonly ClientWebServer _web;
        private readonly HttpClient _http;

        public DesktopApp App { get; }

        public PlatformWeb(IClientPlatform platform)
        {
            App = TestClientApp.Create(Path.Combine(_dir, "profiles.json"), Path.Combine(_dir, "stats.json"), Path.Combine(_dir, "routing.json"), platform,
                Path.Combine(_dir, "update-settings.json"), Path.Combine(_dir, "connection-state.json"));
            App.Apps = new FakeInventory();
            _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, App));
            _web.Start();
            _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        }

        private Task<HttpResponseMessage> SendAsync(HttpMethod m, string path, string? rawBody = null)
        {
            var req = new HttpRequestMessage(m, path)
            {
                Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            };
            if (rawBody is not null)
            {
                req.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");
            }

            return _http.SendAsync(req);
        }

        public Task<HttpResponseMessage> PutRoutingAsync(string rawBody) => SendAsync(HttpMethod.Put, "/api/routing", rawBody);

        public async Task<JsonElement> GetJsonAsync(string path)
        {
            using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, path)).Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _web.DisposeAsync();
            App.Engine.Shutdown(); // idle — nothing connected; same teardown as the other DesktopApp fixtures
            App.Dispose();
            try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
        }
    }
}
