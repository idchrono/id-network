using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Platform;
using IdNet.Client.Web;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>The desktop web control plane's app→block gate on a kernel-split (Linux) host (plan refuse-app-block-on-linux
/// #285), the Linux half of the divided DesktopWebApiTests (spec #621): the shared desktop web-API surface lives in
/// IdNet.Client.Core.Tests; what moves here are the two tests that assert THE Linux platform's own sentence
/// (LinuxPlatform.KernelSplitBlockReason — the AC5 wording pin, not a copy) through the /api/routing save + check gates.
/// The PlatformWeb/AppNodesPlatform/FakeInventory fakes are this file's own copies (the per-file-fake pattern; the
/// originals stay private to DesktopWebApiTests).</summary>
public class DesktopWebApiAppBlockKernelSplitTests
{
    private const string Token = "test-client-token";

    private const string KernelSplitBlockReason = LinuxPlatform.KernelSplitBlockReason; // the AC5 wording pin: the test asserts THE platform's sentence, not a copy

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_App_Block_On_A_Kernel_Split_Host_Is_400_Naming_The_Reason()
    {
        // AC1/#285: the Linux cgroup-v2 shape — per-app exit nodes work, the data path names no flow — refuses the row nothing
        // could enforce at save, naming the dedicated AppBlockUnsupported reason (AC5 wording pin); the destination-only block
        // rows need no app identity and keep saving.
        await using var gated = new PlatformWeb(new AppNodesPlatform(null, appBlockUnsupported: () => KernelSplitBlockReason));

        var put = await gated.PutRoutingAsync("""{"rules":[{"id":"a1","kind":"app","match":"firefox","action":"block"}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Equal($"rule #1: {KernelSplitBlockReason}", await ErrorAsync(put));

        var ok = await gated.PutRoutingAsync("""{"rules":[{"id":"i1","kind":"ip","match":"9.9.9.9/32","action":"block"},{"id":"d1","kind":"domain","match":"^bad[.]","action":"block"}]}""");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode); // AC1: ip/domain refusals are unaffected

        var routing = await gated.GetJsonAsync("/api/routing");
        Assert.Equal(KernelSplitBlockReason, routing.GetProperty("appBlockReason").GetString()); // AC3: the reason rides the table's own surface
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_Check_Answers_The_Block_Refusal_For_The_Draft()
    {
        // AC4/#285: the dry run never shows the editor an app→block draft the save would 400 — the reason rides that row's error,
        // and the domain block row in the same draft stays clean.
        await using var gated = new PlatformWeb(new AppNodesPlatform(null, appBlockUnsupported: () => KernelSplitBlockReason));

        var check = await gated.CheckRoutingAsync("""{"rules":[{"id":"a1","kind":"app","match":"firefox","action":"block"},{"id":"d1","kind":"domain","match":"^bad[.]","action":"block"}]}""");
        var err = Assert.Single(check.GetProperty("errors").EnumerateArray());
        Assert.Equal(0, err.GetProperty("index").GetInt32());
        Assert.Equal(KernelSplitBlockReason, err.GetProperty("message").GetString());

        var clean = await gated.CheckRoutingAsync("""{"rules":[{"id":"d1","kind":"domain","match":"^bad[.]","action":"block"}]}""");
        Assert.Equal(0, clean.GetProperty("errors").GetArrayLength());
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

    /// <summary>A second web server over its own <see cref="DesktopApp"/> (temp files, an app inventory) and a given platform — for
    /// the per-app exit-node capability this fixture's platformless app cannot show (plan traffic-rules-app-groups).</summary>
    private sealed class PlatformWeb : IAsyncDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("idnet-web-platform-").FullName;
        private readonly ClientWebServer _web;
        private readonly HttpClient _http;

        public DesktopApp App { get; }

        /// <summary>The routing store's file — for "and on disk" checks.</summary>
        public string RoutingPath => Path.Combine(_dir, "routing.json");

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

        public async Task<JsonElement> CheckRoutingAsync(string rawBody)
        {
            var res = await SendAsync(HttpMethod.Post, "/api/routing/check", rawBody);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }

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

    /// <summary>A platform that only answers the per-app capabilities — exit node per app (plan traffic-rules-app-groups); "this
    /// device", path ids and the app-id normalizer (plan macos-app-groups, default = the interface defaults); the dedicated block
    /// gate (plan refuse-app-block-on-linux #285 — when the callback is not given the interface default mirrors the exit-node gate,
    /// the callback says what the block gate answers on its own); the system-DNS detection answer (plan system-dns #167, default =
    /// the interface default "cannot know"); nothing here connects, so every kernel-touching member refuses.</summary>
    private sealed class AppNodesPlatform(string? appExitNodesUnsupported, string? appLocalUnsupported = null, bool appPaths = false,
        Func<string, (string? Id, string? Error)>? normalizeAppId = null, IReadOnlyList<SystemDnsServer>? systemDns = null,
        Func<string?>? appBlockUnsupported = null, int? appExitNodeSlots = null, IReadOnlyList<string>? appFlowSlotOverflow = null) : IClientPlatform
    {
        public string Name => "app-nodes";
        public string? AppExitNodesUnsupported => appExitNodesUnsupported;
        public int? AppExitNodeSlots => appExitNodeSlots;                       // spec #370: the host's slot ceiling (null = no slot mechanism)
        public IReadOnlyList<string>? AppFlowSlotOverflow => appFlowSlotOverflow; // spec #370: the live session's slotless ids (null when idle)
        public string? AppBlockUnsupported => appBlockUnsupported is not null ? appBlockUnsupported()
            : AppExitNodesUnsupported is { } noFlow ? $"{noFlow} — and a “block” row for an app needs exactly that flow identity" : null; // mirrors the interface default verbatim (plan refuse-app-block-on-linux #285) — the callback answers the gate on its own
        public string? AppLocalUnsupported => appLocalUnsupported;
        public bool AppPaths => appPaths;
        public (string? Id, string? Error) NormalizeAppId(string id) => normalizeAppId?.Invoke(id) ?? (id, null);
        public IReadOnlyList<SystemDnsServer> DetectSystemDns() => systemDns ?? [];
        public ITun CreateTun() => throw new NotSupportedException();
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) => throw new NotSupportedException();
        public void SetupFullTunnel(TunnelRouting routing) => throw new NotSupportedException();
        public void TeardownFullTunnel(TunnelRouting routing) { }
        public string? ExitNodeUnsupported => "not needed in this test";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => throw new NotSupportedException();
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => "not needed in this test";
        public void SetupLocalExitBase(TunnelRouting routing) => throw new NotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new NotSupportedException();
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress destination) => throw new NotSupportedException();
        public void AddTunnelRoute(IPAddress destination) => throw new NotSupportedException();
        public void RemoveDirectRoute(IPAddress destination) => throw new NotSupportedException();
        public void RemoveTunnelRoute(IPAddress destination) => throw new NotSupportedException();
        public void AddTunnelPrefixRoute(string cidr) => throw new NotSupportedException();
        public void RemoveTunnelPrefixRoute(string cidr) => throw new NotSupportedException();
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new NotSupportedException();
    }
}
