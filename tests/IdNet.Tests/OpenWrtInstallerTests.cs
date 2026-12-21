using System.Net;
using System.Text;
using IdNet.Core.Coordination;
using IdNet.Core.Updates;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The rendered OpenWrt install bootstrap (spec #380, Approach §6; spec #387 arm64-only) over real HTTP: the
/// current openwrt-arm64 offer baked into <c>/downloads/install-openwrt.sh</c> (no x64 offer left), the https-only base
/// validation, the no-store reply, the OpenWrt-floor + dependency refusals (before any host state changes), the
/// explicit x86_64 refusal, and the empty catalog. The on-device install itself (24.10+ check, opkg deps, sha256
/// verify, install-service) stays on the manual-checks list.</summary>
public class OpenWrtInstallerTests : IAsyncLifetime
{
    private const string Version = "2026.10.09.090000";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private readonly DownloadsManifest _manifest = new() { Latest = Version };
    private string _dlDir = null!;
    private DownloadsState _state = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _dlDir = Path.Combine(Path.GetTempPath(), $"idnet-openwrt-installer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dlDir);
        PublishRelease(Version, ("openwrt-arm64", "idnet-client-openwrt-arm64")); // spec #387: arm64-only publish
        File.WriteAllText(Path.Combine(_dlDir, "manifest.json"), _manifest.ToJson());
        _state = new DownloadsState(_dlDir);
        _web = new WebServer(new WebOptions(0, "t", _registry, _clients, DownloadsEnabled: true, DownloadsDir: _dlDir, DownloadsState: _state));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        _state.Dispose();
        try { Directory.Delete(_dlDir, recursive: true); } catch { }
    }

    private void PublishRelease(string version, params (string Platform, string File)[] artifacts)
    {
        var vdir = Path.Combine(_dlDir, version);
        Directory.CreateDirectory(vdir);
        var entry = new DownloadVersionEntry { Version = version };
        foreach (var (platform, file) in artifacts)
        {
            var bytes = Encoding.UTF8.GetBytes($"{version}/{file}");
            File.WriteAllBytes(Path.Combine(vdir, file), bytes);
            entry.Artifacts.Add(new DownloadArtifact
            {
                Platform = platform,
                File = file,
                Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(),
                Size = bytes.Length,
            });
        }

        _manifest.Versions.Add(entry);
    }

    private static string BaseParam(string url) => "?base=" + Uri.EscapeDataString(url);

    [Fact]
    public async Task Install_openwrt_sh_bakes_the_openwrt_offers()
    {
        using var res = await _http.GetAsync("/downloads/install-openwrt.sh" + BaseParam("https://vpn.example.com/downloads/"));
        var body = await res.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.StartsWith("text/plain", res.Content.Headers.ContentType!.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(res.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain("{{", body, StringComparison.Ordinal);

        var arm = _manifest.Versions.Single().Artifacts.Single(a => a.Platform == "openwrt-arm64");
        Assert.Contains($"OFFER_OPENWRT_ARM64_VERSION='{Version}'", body, StringComparison.Ordinal);
        Assert.Contains($"OFFER_OPENWRT_ARM64_URL='https://vpn.example.com/downloads/{Version}/{arm.File}'", body, StringComparison.Ordinal);
        Assert.Contains($"OFFER_OPENWRT_ARM64_SHA256='{arm.Sha256}'", body, StringComparison.Ordinal);

        // Spec #387: the x64 offer is gone — no OFFER_OPENWRT_X64_* left in the rendered bootstrap.
        Assert.DoesNotContain("OFFER_OPENWRT_X64", body, StringComparison.Ordinal);
        Assert.DoesNotContain("openwrt-x64", body, StringComparison.Ordinal);

        // Spec #387: an x86_64 router is refused explicitly — and before any host state change (the refusal sits in
        // the hardware check, far ahead of the mktemp/download/install-service steps).
        Assert.Contains("x86_64 targets are no longer published", body, StringComparison.Ordinal);
        Assert.True(body.IndexOf("x86_64 targets are no longer published", StringComparison.Ordinal)
            < body.IndexOf("mktemp", StringComparison.Ordinal));

        // The refusals happen BEFORE any host state changes; the handover is the verified install-service.
        Assert.Contains("OpenWrt 24.10+", body, StringComparison.Ordinal);
        Assert.Contains("/etc/openwrt_release", body, StringComparison.Ordinal);
        Assert.Contains("ip-full", body, StringComparison.Ordinal);
        Assert.Contains("iptables-nft", body, StringComparison.Ordinal);
        Assert.Contains("kmod-tun", body, StringComparison.Ordinal);
        Assert.Contains("\n\"$TMP\" install-service \"$@\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_an_absolute_https_base_is_accepted()
    {
        foreach (var bad in new[] { "http://vpn.example.com/downloads/", "https://user:pw@vpn.example.com/downloads/", "not-a-url", "" })
        {
            using var res = await _http.GetAsync("/downloads/install-openwrt.sh" + BaseParam(bad));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        using var missing = await _http.GetAsync("/downloads/install-openwrt.sh");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [Fact]
    public async Task An_empty_catalog_still_renders_a_script_that_refuses()
    {
        var emptyDir = Path.Combine(Path.GetTempPath(), $"idnet-openwrt-empty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(emptyDir);
        var emptyState = new DownloadsState(emptyDir);
        var emptyWeb = new WebServer(new WebOptions(0, "t", _registry, _clients, DownloadsEnabled: true, DownloadsDir: emptyDir, DownloadsState: emptyState));
        emptyWeb.Start();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(emptyWeb.BaseUrl) };
            using var res = await client.GetAsync("/downloads/install-openwrt.sh" + BaseParam("https://vpn.example.com/downloads/"));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = await res.Content.ReadAsStringAsync();
            Assert.Contains("OFFER_OPENWRT_ARM64_VERSION=''", body, StringComparison.Ordinal);
            Assert.Contains("no idnet OpenWrt client is published", body, StringComparison.Ordinal);
        }
        finally
        {
            await emptyWeb.DisposeAsync();
            emptyState.Dispose();
            try { Directory.Delete(emptyDir, recursive: true); } catch { }
        }
    }

    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }
}
