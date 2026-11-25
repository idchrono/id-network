using System.Net;
using System.Text;
using IdNet.Core.Coordination;
using IdNet.Core.Updates;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The rendered install bootstraps (specs #215, #234) over real HTTP, against a fixture downloads dir: the current
/// per-platform offers baked into <c>/downloads/install.sh</c>, <c>install.ps1</c> and <c>install-server.sh</c> (the newest
/// release carrying each platform), the https-only <c>base</c> validation (400s), the no-store reply and the empty catalog
/// (a script that refuses on its own).</summary>
public class PublicDownloadsInstallerTests : IAsyncLifetime
{
    private const string OldVersion = "2026.10.08.153000";
    private const string NewVersion = "2026.10.09.090000";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private readonly DownloadsManifest _manifest = new() { Latest = NewVersion };
    private string _dlDir = null!;
    private DownloadsState _state = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;
    private string _emptyDir = null!;
    private DownloadsState _emptyState = null!;
    private WebServer _emptyWeb = null!;

    public Task InitializeAsync()
    {
        _dlDir = Path.Combine(Path.GetTempPath(), $"idnet-installer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dlDir);
        // The mac offer is older on purpose: each platform resolves its OWN newest release (the #132 rule).
        PublishRelease(OldVersion, ("linux-x64", "idnet-client-linux-x64"), ("osx-arm64", "idnet-client-mac"), ("server-linux-arm64", "idnet-server-linux-arm64"));
        PublishRelease(NewVersion, ("linux-x64", "idnet-client-linux-x64"), ("linux-arm64", "idnet-client-linux-arm64"), ("win-x64", "idnet-client-win.exe"), ("server-linux-x64", "idnet-server-linux-x64"));
        File.WriteAllText(Path.Combine(_dlDir, "manifest.json"), _manifest.ToJson());
        _state = new DownloadsState(_dlDir);
        _web = new WebServer(new WebOptions(0, "t", _registry, _clients, DownloadsEnabled: true, DownloadsDir: _dlDir, DownloadsState: _state));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };

        _emptyDir = Path.Combine(Path.GetTempPath(), $"idnet-installer-empty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_emptyDir);
        _emptyState = new DownloadsState(_emptyDir);
        _emptyWeb = new WebServer(new WebOptions(0, "t", _registry, _clients, DownloadsEnabled: true, DownloadsDir: _emptyDir, DownloadsState: _emptyState));
        _emptyWeb.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        await _emptyWeb.DisposeAsync();
        _state.Dispose();
        _emptyState.Dispose();
        try { Directory.Delete(_dlDir, recursive: true); } catch { }
        try { Directory.Delete(_emptyDir, recursive: true); } catch { }
    }

    private DownloadVersionEntry PublishRelease(string version, params (string Platform, string File)[] artifacts)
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
        return entry;
    }

    private static string BaseParam(string url) => "?base=" + Uri.EscapeDataString(url);

    [Fact]
    public async Task Install_sh_bakes_the_current_offer_per_platform()
    {
        using var res = await _http.GetAsync("/downloads/install.sh" + BaseParam("https://vpn.example.com/downloads/"));
        var body = await res.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.StartsWith("text/plain", res.Content.Headers.ContentType!.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(res.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain("{{", body, StringComparison.Ordinal);

        var linux = _manifest.Versions.Single(v => v.Version == NewVersion).Artifacts.Single(a => a.Platform == "linux-x64");
        Assert.Contains($"OFFER_LINUX_X64_VERSION='{NewVersion}'", body, StringComparison.Ordinal);
        Assert.Contains($"OFFER_LINUX_X64_URL='https://vpn.example.com/downloads/{NewVersion}/{linux.File}'", body, StringComparison.Ordinal);
        Assert.Contains($"OFFER_LINUX_X64_SHA256='{linux.Sha256}'", body, StringComparison.Ordinal);

        // No linux-arm64 in the old release and no osx-arm64 in the new one — each platform keeps its own newest.
        Assert.Contains($"OFFER_LINUX_ARM64_VERSION='{NewVersion}'", body, StringComparison.Ordinal);
        var mac = _manifest.Versions.Single(v => v.Version == OldVersion).Artifacts.Single(a => a.Platform == "osx-arm64");
        Assert.Contains($"OFFER_OSX_ARM64_VERSION='{OldVersion}'", body, StringComparison.Ordinal);
        Assert.Contains($"OFFER_OSX_ARM64_SHA256='{mac.Sha256}'", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Install_ps1_bakes_the_windows_offer()
    {
        using var res = await _http.GetAsync("/downloads/install.ps1" + BaseParam("https://vpn.example.com/downloads/"));
        var body = await res.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.DoesNotContain("{{", body, StringComparison.Ordinal);
        var win = _manifest.Versions.Single(v => v.Version == NewVersion).Artifacts.Single(a => a.Platform == "win-x64");
        Assert.Contains($"$Version = '{NewVersion}'", body, StringComparison.Ordinal);
        Assert.Contains($"$Url = 'https://vpn.example.com/downloads/{NewVersion}/{win.File}'", body, StringComparison.Ordinal);
        Assert.Contains($"$Sha256 = '{win.Sha256}'", body, StringComparison.Ordinal);
        Assert.Contains("install-service", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Install_server_sh_bakes_the_current_server_offer()
    {
        using var res = await _http.GetAsync("/downloads/install-server.sh" + BaseParam("https://vpn.example.com/downloads/"));
        var body = await res.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.StartsWith("text/plain", res.Content.Headers.ContentType!.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(res.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain("{{", body, StringComparison.Ordinal);

        var x64 = _manifest.Versions.Single(v => v.Version == NewVersion).Artifacts.Single(a => a.Platform == "server-linux-x64");
        Assert.Contains($"OFFER_SERVER_LINUX_X64_VERSION='{NewVersion}'", body, StringComparison.Ordinal);
        Assert.Contains($"OFFER_SERVER_LINUX_X64_URL='https://vpn.example.com/downloads/{NewVersion}/{x64.File}'", body, StringComparison.Ordinal);
        Assert.Contains($"OFFER_SERVER_LINUX_X64_SHA256='{x64.Sha256}'", body, StringComparison.Ordinal);

        // The server arm64 binary only exists in the older release — the server offer follows its own newest too.
        var arm = _manifest.Versions.Single(v => v.Version == OldVersion).Artifacts.Single(a => a.Platform == "server-linux-arm64");
        Assert.Contains($"OFFER_SERVER_LINUX_ARM64_VERSION='{OldVersion}'", body, StringComparison.Ordinal);
        Assert.Contains($"OFFER_SERVER_LINUX_ARM64_SHA256='{arm.Sha256}'", body, StringComparison.Ordinal);

        // The handover the bash suite proves is safe: only after a matching sha256, with the caller's flags. Not `exec` —
        // the template's EXIT trap removes the downloaded file once install-service returns.
        Assert.Contains("\n\"$TMP\" install-service \"$@\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("exec \"$TMP\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_an_absolute_https_base_is_accepted()
    {
        foreach (var route in new[] { "/downloads/install.sh", "/downloads/install-server.sh" })
        {
            foreach (var bad in new[] { "http://vpn.example.com/downloads/", "https://user:pw@vpn.example.com/downloads/", "https://vpn.example.com/downloads/?x=1", "https://vpn.example.com/downloads/#f", "not-a-url", "" })
            {
                using var res = await _http.GetAsync(route + BaseParam(bad));
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            }

            using var missing = await _http.GetAsync(route);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        }

        using var normalized = await _http.GetAsync("/downloads/install.sh" + BaseParam("https://vpn.example.com/downloads"));
        Assert.Equal(HttpStatusCode.OK, normalized.StatusCode);
        Assert.Contains("https://vpn.example.com/downloads/'", await normalized.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_catalog_still_renders_a_script_that_refuses()
    {
        using var client = new HttpClient { BaseAddress = new Uri(_emptyWeb.BaseUrl) };
        using var res = await client.GetAsync("/downloads/install.sh" + BaseParam("https://vpn.example.com/downloads/"));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("OFFER_LINUX_X64_VERSION=''", body, StringComparison.Ordinal);
        Assert.Contains("no idnet client is published", body, StringComparison.Ordinal);

        using var server = await client.GetAsync("/downloads/install-server.sh" + BaseParam("https://vpn.example.com/downloads/"));

        Assert.Equal(HttpStatusCode.OK, server.StatusCode);
        var serverBody = await server.Content.ReadAsStringAsync();
        Assert.Contains("OFFER_SERVER_LINUX_X64_VERSION=''", serverBody, StringComparison.Ordinal);
        Assert.Contains("no idnet server is published", serverBody, StringComparison.Ordinal);
    }

    // Stub: the installer tests only need the registry for auth plumbing; the admin surface is never hit.
    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }

    [Fact]
    public void Base_validation_unit()
    {
        Assert.True(InstallerScripts.TryNormalizeBase("https://vpn.example.com/downloads", out var normalized));
        Assert.Equal("https://vpn.example.com/downloads/", normalized);

        foreach (var raw in new string?[] { null, "", "http://x/downloads/", "https://x/a?b", "https://u:p@x/a/", "ftp://x/a/" })
        {
            Assert.False(InstallerScripts.TryNormalizeBase(raw, out _), raw);
        }
    }
}
