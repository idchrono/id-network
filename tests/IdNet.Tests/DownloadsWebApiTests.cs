using System.Net;
using System.Text;
using IdNet.Core.Coordination;
using System.Text.Json;
using IdNet.Core.Updates;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The /api/downloads surface (plan client-auto-update) over real HTTP, against a fixture downloads dir in
/// the temp space: Bearer auth 401s, the response shape ({enabled, dir, versions[{version, latest, artifacts[
/// {platform,file,sha256,size}]}], staging[{version,sizeBytes}] (plan #83 item 7)}) with newest-first ordering and
/// the latest marker, sha256/size verbatim from the manifest (here: real hashes of the fixture bytes), a manifest
/// entry without its file on disk dropped by the catalog cross-check, the staging leftovers of an interrupted upload
/// (empty array when none), and the empty/off states.</summary>
public class DownloadsWebApiTests : IAsyncLifetime
{
    private const string Token = "downloads-web-test-token";

    // Stamps are lexicographically sortable — these two order old → new regardless of manifest insertion order.
    private const string OldVersion = "2026.10.08.153000";
    private const string NewVersion = "2026.10.09.090000";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private string _dlDir = null!;
    private readonly DownloadsManifest _manifest = new() { Latest = NewVersion }; // written to disk at the end of InitializeAsync
    private DownloadsState _state = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _dlDir = Path.Combine(Path.GetTempPath(), $"idnet-dlweb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dlDir);
        // inserted old-first on purpose: the response must still come back newest-first (the catalog orders it)
        PublishRelease(OldVersion, ("linux-x64", "idnet-client-linux-x64"), ("osx-arm64", "idnet-client-mac"));
        var newest = PublishRelease(NewVersion, ("linux-x64", "idnet-client-linux-x64"), ("win-x64", "idnet-client-win.exe"));
        // listed in the manifest but absent on disk — the catalog cross-check must drop it from the response too
        newest.Artifacts.Add(new DownloadArtifact { Platform = "android", File = "idnet-client-android.apk", Sha256 = new string('0', 64), Size = 1 });
        File.WriteAllText(Path.Combine(_dlDir, "manifest.json"), _manifest.ToJson());

        _state = new DownloadsState(_dlDir);
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients, DownloadsEnabled: true, DownloadsDir: _dlDir, DownloadsState: _state));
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

    /// <summary>Writes one release into the fixture dir (real bytes on disk) and appends its entry — with real
    /// SHA-256/size of those bytes — to a manifest that is written out at the end.</summary>
    private DownloadVersionEntry PublishRelease(string version, params (string Platform, string File)[] artifacts)
    {
        var vdir = Path.Combine(_dlDir, version);
        Directory.CreateDirectory(vdir);
        var entry = new DownloadVersionEntry { Version = version };
        foreach (var (platform, file) in artifacts)
        {
            var bytes = Encoding.UTF8.GetBytes($"artifact bytes for {version}/{file}");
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

    // ---- auth ---------------------------------------------------------------------------

    [Fact]
    public async Task Get_Downloads_Without_Auth_Is_401()
    {
        using var missing = await _http.GetAsync("/api/downloads");
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        using (var doc = JsonDocument.Parse(await missing.Content.ReadAsStringAsync()))
        {
            Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
        }

        var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/downloads")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "nope") },
        };
        using var resWrong = await _http.SendAsync(wrong);
        Assert.Equal(HttpStatusCode.Unauthorized, resWrong.StatusCode);
    }

    // ---- shape ---------------------------------------------------------------------------

    [Fact]
    public async Task Get_Downloads_Returns_Versions_Newest_First_With_Latest_Marker_And_Sha256()
    {
        using var res = await _http.SendAsync(Req(HttpMethod.Get, "/api/downloads"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var d = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;

        // the pinned top-level shape — nothing else leaks out (nulls omitted by convention)
        Assert.True(d.TryGetProperty("enabled", out var enabled));
        Assert.True(enabled.GetBoolean());
        Assert.Equal(_dlDir, d.GetProperty("dir").GetString());
        Assert.Equal(5, d.EnumerateObject().Count()); // + the additive `undeleted` field (spec #236 storage surfacing).

        // no leftovers in the fixture dir: the additive staging field is present and empty (never absent-breaking)
        Assert.Empty(d.GetProperty("staging").EnumerateArray());
        Assert.Empty(d.GetProperty("undeleted").EnumerateArray());

        var versions = d.GetProperty("versions");
        Assert.Equal(2, versions.GetArrayLength());

        // newest first even though the manifest listed the old one first; only the offered release is marked latest
        var v0 = versions[0];
        Assert.Equal(NewVersion, v0.GetProperty("version").GetString());
        Assert.True(v0.GetProperty("latest").GetBoolean());
        Assert.Equal(3, v0.EnumerateObject().Count());

        // the android entry has no file on disk — dropped by the catalog cross-check; order follows the manifest
        var a0 = v0.GetProperty("artifacts");
        Assert.Equal(2, a0.GetArrayLength());
        Assert.Equal("linux-x64", a0[0].GetProperty("platform").GetString());
        Assert.Equal("idnet-client-linux-x64", a0[0].GetProperty("file").GetString());
        Assert.Equal("win-x64", a0[1].GetProperty("platform").GetString());

        // sha256/size ride verbatim from the manifest — here that is the real hash of the fixture bytes on disk
        foreach (var a in a0.EnumerateArray())
        {
            Assert.Equal(4, a.EnumerateObject().Count());
            var path = Path.Combine(_dlDir, NewVersion, a.GetProperty("file").GetString()!);
            var realSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
            Assert.Equal(realSha, a.GetProperty("sha256").GetString());
            Assert.Equal(new FileInfo(path).Length, a.GetProperty("size").GetInt64());
        }

        var v1 = versions[1];
        Assert.Equal(OldVersion, v1.GetProperty("version").GetString());
        Assert.False(v1.GetProperty("latest").GetBoolean());
        Assert.Equal(2, v1.GetProperty("artifacts").GetArrayLength());
    }

    // ---- staging leftovers (plan #83 item 7) --------------------------------------------------

    [Fact]
    public async Task Get_Downloads_Reports_Staging_Leftovers_With_Version_And_Size()
    {
        // The disk shape after an interrupted upload: <dl-dir>/.staging-<version>/ with partial bytes (nested dirs
        // included — sizeBytes sums recursively) and a stray whose suffix is no release stamp, reported raw.
        var staging = Path.Combine(_dlDir, ".staging-" + NewVersion);
        Directory.CreateDirectory(Path.Combine(staging, "parts"));
        File.WriteAllBytes(Path.Combine(staging, "idnet-client-linux-x64"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(staging, "parts", "part-2"), new byte[250]);
        var stray = Path.Combine(_dlDir, ".staging-wip-upload");
        Directory.CreateDirectory(stray);
        File.WriteAllBytes(Path.Combine(stray, "idnet-client-mac"), new byte[40]);
        try
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Get, "/api/downloads"));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var d = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;

            var entries = d.GetProperty("staging").EnumerateArray().ToList();
            Assert.Equal(2, entries.Count);

            // release stamps newest-first first, raw suffixes after; the leftover bytes are visible to the admin now
            Assert.Equal(NewVersion, entries[0].GetProperty("version").GetString());
            Assert.Equal(1250L, entries[0].GetProperty("sizeBytes").GetInt64());
            Assert.Equal(2, entries[0].EnumerateObject().Count());
            Assert.Equal("wip-upload", entries[1].GetProperty("version").GetString());
            Assert.Equal(40L, entries[1].GetProperty("sizeBytes").GetInt64());
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
            Directory.Delete(stray, recursive: true);
        }
    }

    // ---- empty / off states -----------------------------------------------------------------

    [Fact]
    public async Task Get_Downloads_With_Nothing_Published_Is_An_Empty_List()
    {
        var emptyDir = Path.Combine(Path.GetTempPath(), $"idnet-dlweb-empty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(emptyDir); // no manifest, no version dirs — nothing published yet
        try
        {
            using var state = new DownloadsState(emptyDir);
            var web = new WebServer(new WebOptions(0, Token, _registry, _clients, DownloadsEnabled: true, DownloadsDir: emptyDir, DownloadsState: state));
            web.Start();
            using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
            try
            {
                using var res = await http.SendAsync(Req(HttpMethod.Get, "/api/downloads"));
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                var d = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
                Assert.True(d.GetProperty("enabled").GetBoolean());
                Assert.Equal(emptyDir, d.GetProperty("dir").GetString());
                Assert.Empty(d.GetProperty("versions").EnumerateArray());

                // and a server with downloads off still answers (the card's "off" state) — nulls stay safe:
                // enabled=false, versions empty. Program.cs always resolves the dir even when off; here it is passed
                // explicitly to pin that contract.
                var bare = new WebServer(new WebOptions(0, Token, _registry, _clients, DownloadsEnabled: false, DownloadsDir: "/var/lib/idnet-downloads"));
                bare.Start();
                using var http2 = new HttpClient { BaseAddress = new Uri(bare.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
                try
                {
                    using var resOff = await http2.SendAsync(Req(HttpMethod.Get, "/api/downloads"));
                    Assert.Equal(HttpStatusCode.OK, resOff.StatusCode);
                    var dOff = JsonDocument.Parse(await resOff.Content.ReadAsStringAsync()).RootElement;
                    Assert.False(dOff.GetProperty("enabled").GetBoolean());
                    Assert.Equal("/var/lib/idnet-downloads", dOff.GetProperty("dir").GetString());
                    Assert.Empty(dOff.GetProperty("versions").EnumerateArray());

                    // and with nothing wired at all (no dir either) the shape still holds — dir degrades to ""
                    var unwired = new WebServer(new WebOptions(0, Token, _registry, _clients));
                    unwired.Start();
                    using var http3 = new HttpClient { BaseAddress = new Uri(unwired.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
                    try
                    {
                        using var resUnwired = await http3.SendAsync(Req(HttpMethod.Get, "/api/downloads"));
                        Assert.Equal(HttpStatusCode.OK, resUnwired.StatusCode);
                        var dUnwired = JsonDocument.Parse(await resUnwired.Content.ReadAsStringAsync()).RootElement;
                        Assert.False(dUnwired.GetProperty("enabled").GetBoolean());
                        Assert.Equal("", dUnwired.GetProperty("dir").GetString());
                        Assert.Empty(dUnwired.GetProperty("versions").EnumerateArray());
                    }
                    finally { await unwired.DisposeAsync(); }
                }
                finally { await bare.DisposeAsync(); }
            }
            finally { await web.DisposeAsync(); }
        }
        finally
        {
            try { Directory.Delete(emptyDir, recursive: true); } catch { }
        }
    }

    // ---- dir switch directory rules (spec #315) -----------------------------------------------

    [Fact]
    public async Task Put_Config_Refuses_A_Dir_Overlapping_The_Data_Or_Backup_Dir_And_Moves_Nothing()
    {
        // Program.cs wiring: the runtime knows the data dir and reads the effective backup dir per request
        var root = Path.Combine(Path.GetTempPath(), $"idnet-dlweb-rules-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(root, "idnet");
        var liveDir = Path.Combine(root, "idnet-downloads");
        var backupDir = Path.Combine(root, "idnet-backups");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(liveDir);
        var backups = new IdNet.Server.Backup.BackupService(dataDir);
        backups.UpdateConfig(directory: backupDir);
        var settingsPath = Path.Combine(dataDir, "settings.json");
        var settings = IdNet.Core.Settings.SettingsStore.Open(settingsPath);
        using var rt = new DownloadsRuntime(liveDir, dataDir, () => backups.EffectiveDirectoryPath);
        var web = new WebServer(new WebOptions(0, Token, _registry, _clients, DownloadsDir: liveDir, DownloadsState: rt.State, Downloads: rt, Settings: settings));
        web.Start();
        using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            byte[]? SettingsBytes() => File.Exists(settingsPath) ? File.ReadAllBytes(settingsPath) : null;
            var before = SettingsBytes();
            foreach (var bad in new[] { Path.Combine(dataDir, "dl"), dataDir, root, backupDir })
            {
                using var res = await http.SendAsync(PutConfig(new { dir = bad }));
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                Assert.StartsWith("bad 'dir' — ", JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
                Assert.Equal(liveDir, rt.Dir); // the live dir did not move
                Assert.Equal(before, SettingsBytes()); // and settings.json was not written
            }

            var disjoint = Path.Combine(root, "idnet-downloads-2");
            using var ok = await http.SendAsync(PutConfig(new { dir = disjoint }));
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal(disjoint, rt.Dir);
            Assert.Equal(disjoint, settings.Get<string?>(IdNet.Core.Settings.SettingsStore.DownloadsDirKey, null));
        }
        finally
        {
            await web.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private HttpRequestMessage PutConfig(object body) =>
        new(HttpMethod.Put, "/api/downloads/config")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };

    private HttpRequestMessage Req(HttpMethod m, string path) =>
        new(m, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        };

    // Stubs: the downloads tests only need the registry for auth plumbing; the admin surfaces are never hit.
    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }
}
