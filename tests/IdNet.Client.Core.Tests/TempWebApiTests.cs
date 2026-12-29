using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Maintenance;
using IdNet.Client.Updates;
using IdNet.Client.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The /api/temp surface (spec #237 S3) over real HTTP on the shared registry table: GET lists this machine's
/// debris with totals and per-source rows, POST clean reclaims the very selection and reports what stayed. Every
/// fixture aims the three debris sources at throwaway directories — the OS-temp artifact source through the service's
/// <c>TempDirectory</c> seam, the exe class at a fake install dir, the settings class at a fake state dir — and the
/// staged-artifact case stages a REAL verified download (signed manifest + loopback origin, the UpdateArtifactSweepTests
/// discipline) so the live-path skip is pinned against the exact file the pipeline produced, not a hand-written path.
/// The 1 h age floor, the fresh-vs-stale split and the failure list mirror the AC: in-flight bytes are never offered,
/// a locked <c>&lt;exe&gt;.old</c> is reported, and the rest still goes.</summary>
public class TempWebApiTests
{
    private const string Token = "temp-web-test-token";
    private const string Newer = "2099.12.31.235959"; // strictly newer than any real stamp (AppVersion.Compare)

    // ---- AC: listing includes a pre-existing artifact with bytes/count and omits the current StagedFile; clean removes it,
    // ----     leaves the staged one, answers the exact body; the following report is zero.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Temp_ListsStaleArtifact_OmitsStagedFile_CleanTakesTheRest_AndReportGoesZero()
    {
        using var fx = new Fixture();

        // a real staged artifact: offer + verified download through the service, landing in this fixture's temp dir…
        var payload = Encoding.UTF8.GetBytes("idnet-temp-artifact-" + Guid.NewGuid().ToString("N"));
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        using var server = new DownloadStub(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        await fx.SeedOfferAsync(server.BaseUrl, sha);
        var staged = await fx.App.Updates.DownloadAsync();
        Assert.NotNull(staged);

        // …aged out so ONLY the service's live-path set can still protect it — the age floor alone would not spare it.
        File.SetLastWriteTimeUtc(staged!, DateTime.UtcNow - TimeSpan.FromHours(2));
        var abandoned = Artifact(fx.TmpRoot, "abandoned", 1234, TimeSpan.FromHours(2)); // the debris class: a killed run's download

        using (var report = await fx.GetJsonAsync("/api/temp"))
        {
            var root = report.RootElement;
            Assert.Equal(1234, root.GetProperty("totalBytes").GetInt64()); // the staged bytes are live work, not debris
            Assert.Equal(1, root.GetProperty("totalCount").GetInt32());
            var item = Assert.Single(root.GetProperty("items").EnumerateArray());
            Assert.Equal("update-downloads", item.GetProperty("id").GetString());
            Assert.Equal("downloaded updates", item.GetProperty("label").GetString());
            Assert.Equal(fx.TmpRoot, item.GetProperty("root").GetString());
            Assert.Equal(1234, item.GetProperty("bytes").GetInt64());
            Assert.Equal(1, item.GetProperty("count").GetInt32());
        }

        using (var clean = await fx.PostJsonAsync("/api/temp/clean"))
        {
            Assert.Equal(1234, clean.RootElement.GetProperty("freedBytes").GetInt64());
            Assert.Equal(1, clean.RootElement.GetProperty("removed").GetInt32());
            Assert.Empty(clean.RootElement.GetProperty("failed").EnumerateArray());
        }

        Assert.False(File.Exists(abandoned));
        Assert.True(File.Exists(staged)); // the staged artifact survives its own class's Clean — the install step still owns it

        using var after = await fx.GetJsonAsync("/api/temp");
        Assert.Equal(0, after.RootElement.GetProperty("totalBytes").GetInt64());
        Assert.Equal(0, after.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Empty(after.RootElement.GetProperty("items").EnumerateArray());
    }

    // ---- AC: an idnet-update-* touched 10 s ago (a download still streaming) is invisible to both routes.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Temp_FreshArtifact_IsSkippedByBothRoutes()
    {
        using var fx = new Fixture();
        var running = Artifact(fx.TmpRoot, "streaming", 8192, TimeSpan.FromSeconds(10)); // bytes still arriving — never proven abandoned

        using var report = await fx.GetJsonAsync("/api/temp");
        Assert.Equal(0, report.RootElement.GetProperty("totalBytes").GetInt64());
        Assert.Equal(0, report.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Empty(report.RootElement.GetProperty("items").EnumerateArray());

        using var clean = await fx.PostJsonAsync("/api/temp/clean");
        Assert.Equal(0, clean.RootElement.GetProperty("freedBytes").GetInt64());
        Assert.Equal(0, clean.RootElement.GetProperty("removed").GetInt32());
        Assert.Empty(clean.RootElement.GetProperty("failed").EnumerateArray());
        Assert.True(File.Exists(running));
    }

    // ---- AC: <exe>.new/<exe>.old + a stale <config>/*.tmp are listed and removed; a fresh .tmp survives.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Temp_ExeLeftoversAndStaleSettingsTmp_AreListedAndRemoved_FreshTmpSurvives()
    {
        using var fx = new Fixture();
        var newBin = Leftover(fx.ExeDir, fx.ExeName + ".new", 77, TimeSpan.FromHours(2));
        var oldBin = Leftover(fx.ExeDir, fx.ExeName + ".old", 66, TimeSpan.FromHours(2));
        var staleTmp = Path.Combine(fx.StateDir, "profiles.json.tmp"); // the atomic save's sibling, left by a crash
        File.WriteAllBytes(staleTmp, new byte[55]);
        File.SetLastWriteTimeUtc(staleTmp, DateTime.UtcNow - TimeSpan.FromHours(2));
        var freshTmp = Path.Combine(fx.StateDir, "routing.json.tmp"); // a save mid-flight right now — survives
        File.WriteAllBytes(freshTmp, new byte[11]);

        using (var report = await fx.GetJsonAsync("/api/temp"))
        {
            var root = report.RootElement;
            Assert.Equal(198, root.GetProperty("totalBytes").GetInt64());
            Assert.Equal(3, root.GetProperty("totalCount").GetInt32());
            var rows = root.GetProperty("items").EnumerateArray().ToList();
            var exe = Assert.Single(rows, i => i.GetProperty("id").GetString() == "exe-leftovers");
            Assert.Equal("crashed-update binaries", exe.GetProperty("label").GetString());
            Assert.Equal(fx.ExeDir, exe.GetProperty("root").GetString());
            Assert.Equal(143, exe.GetProperty("bytes").GetInt64());
            Assert.Equal(2, exe.GetProperty("count").GetInt32());
            var tmp = Assert.Single(rows, i => i.GetProperty("id").GetString() == "settings-tmp");
            Assert.Equal("abandoned settings writes", tmp.GetProperty("label").GetString());
            Assert.Equal(55, tmp.GetProperty("bytes").GetInt64());
            Assert.Equal(1, tmp.GetProperty("count").GetInt32());
        }

        using (var clean = await fx.PostJsonAsync("/api/temp/clean"))
        {
            Assert.Equal(198, clean.RootElement.GetProperty("freedBytes").GetInt64());
            Assert.Equal(3, clean.RootElement.GetProperty("removed").GetInt32());
            Assert.Empty(clean.RootElement.GetProperty("failed").EnumerateArray());
        }

        Assert.False(File.Exists(newBin));
        Assert.False(File.Exists(oldBin));
        Assert.False(File.Exists(staleTmp));
        Assert.True(File.Exists(freshTmp));
    }

    // ---- AC: a locked <exe>.old lands in failed, the rest of the sweep still reclaims everything.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Temp_LockedExeOld_LandsInFailed_WhileTheRestIsRemoved()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the lock is built with POSIX mode bits (the suite's host is Linux; the production lock is the parked running image)
        }

        using var fx = new Fixture();
        var parked = Leftover(fx.ExeDir, fx.ExeName + ".old", 77, TimeSpan.FromHours(2));
        var abandoned = Artifact(fx.TmpRoot, "abandoned", 100, TimeSpan.FromHours(2));
        var staleTmp = Path.Combine(fx.StateDir, "profiles.json.tmp");
        File.WriteAllBytes(staleTmp, new byte[50]);
        File.SetLastWriteTimeUtc(staleTmp, DateTime.UtcNow - TimeSpan.FromHours(2));
        File.SetUnixFileMode(fx.ExeDir, UnixFileMode.UserRead | UnixFileMode.UserExecute); // 0555: the parked image of a running install refuses the unlink

        try
        {
            using var clean = await fx.PostJsonAsync("/api/temp/clean");
            Assert.Equal(150, clean.RootElement.GetProperty("freedBytes").GetInt64());
            Assert.Equal(2, clean.RootElement.GetProperty("removed").GetInt32());
            var failure = Assert.Single(clean.RootElement.GetProperty("failed").EnumerateArray());
            Assert.Equal(parked, failure.GetProperty("path").GetString());
            Assert.False(string.IsNullOrEmpty(failure.GetProperty("error").GetString()));
        }
        finally
        {
            File.SetUnixFileMode(fx.ExeDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.True(File.Exists(parked)); // reported, not thrown — the panel says what stayed and why
        Assert.False(File.Exists(abandoned));
        Assert.False(File.Exists(staleTmp));
    }

    // ---- fixture: real DesktopApp + web server; the three debris roots are throwaway dirs ---------------------------

    private sealed class Fixture : IDisposable
    {
        public readonly string Dir;
        public readonly string TmpRoot;   // pretend OS temp — UpdateService.TempDirectory seam aims downloads + inventory here
        public readonly string StateDir;  // pretend <config|state> dir — the abandoned *.tmp class
        public readonly string ExeDir;    // pretend install dir — the crashed-replace class lives next to the exe
        public readonly string ExeName = "idnet-client-linux";
        public readonly DesktopApp App;
        private readonly ClientWebServer _web;
        public readonly HttpClient Http;

        public Fixture()
        {
            Dir = Directory.CreateTempSubdirectory("idnet-tempweb-").FullName;
            TmpRoot = Path.Combine(Dir, "tmp");
            StateDir = Path.Combine(Dir, "state");
            ExeDir = Path.Combine(Dir, "bin");
            Directory.CreateDirectory(TmpRoot);
            Directory.CreateDirectory(StateDir);
            Directory.CreateDirectory(ExeDir);

            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"),
                null, Path.Combine(Dir, "update-settings.json"), Path.Combine(Dir, "connection-state.json"));
            App.Updates.RidProvider = () => "linux-x64"; // deterministic RID on any test host (internal seam)
            App.Updates.TempDirectory = TmpRoot;         // staging + inventory never touch the real OS temp (internal seam)
            App.TempFiles = new TempFilesService(App.Updates, StateDir, Path.Combine(ExeDir, ExeName)); // house seam: scan throwaway dirs, never the real install path

            _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, App));
            _web.Start();
            Http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        }

        /// <summary>Lands an offer the production way (spec #461, the UpdateArtifactSweepTests discipline): signed manifest
        /// through the fetcher seam, the base URL standing in for the official feed root; returns once the offer stands.</summary>
        public async Task SeedOfferAsync(string baseUrl, string sha256)
        {
            App.Updates.SourceProvider = () => baseUrl; // spec #461: a loopback stand-in for the official feed root (internal seam)
            App.Updates.ManifestFetcher = url => Task.FromResult<string?>(url == baseUrl + "manifest.json"
                ? TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", sha256)) : null);
            await App.Updates.CheckAsync(); // direct: the app's own start-of-life check of the real root may still be in flight (its result is dropped — the source moved)
            await ControlClient.WaitUntilAsync(() => App.Updates.Update is not null, CancellationToken.None, 10_000);
        }

        public Task<JsonDocument> GetJsonAsync(string path) => SendJsonAsync(HttpMethod.Get, path);

        public Task<JsonDocument> PostJsonAsync(string path) => SendJsonAsync(HttpMethod.Post, path);

        private async Task<JsonDocument> SendJsonAsync(HttpMethod method, string path)
        {
            var req = new HttpRequestMessage(method, path)
            {
                Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            };
            var res = await Http.SendAsync(req);
            Assert.True(res.IsSuccessStatusCode, $"{method} {path} → {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
            return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        }

        public void Dispose()
        {
            App.Dispose(); // stops the settings-file watchers
            _web.DisposeAsync().AsTask().GetAwaiter().GetResult(); // the listener goes before the dir — the UpdateWebApiTests teardown order
            try { Directory.Delete(Dir, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    // An idnet-update-* file in `dir`, sized and aged like the scenario needs; returns its path.
    private static string Artifact(string dir, string suffix, int bytes, TimeSpan age)
    {
        var path = Path.Combine(dir, $"{UpdateService.ArtifactPrefix}{Newer}-{suffix}");
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    // A named leftover (<exe>.new / <exe>.old) in `dir`, sized and aged like the scenario needs; returns its path.
    private static string Leftover(string dir, string name, int bytes, TimeSpan age)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    /// <summary>Loopback HttpListener standing in for the server's public /downloads endpoint (the UpdateArtifactSweepTests stub).</summary>
    private sealed class DownloadStub : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string BaseUrl { get; }

        public DownloadStub(Func<string, (int Status, byte[]? Body)> handler)
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); // ephemeral port reservation
            l.Start();
            var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            BaseUrl = $"http://127.0.0.1:{port}/downloads/";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; } // Stop() mid-wait
                    var (status, body) = handler(ctx.Request.Url!.AbsolutePath);
                    if (body is not null && status == 200)
                    {
                        ctx.Response.StatusCode = status;
                        await ctx.Response.OutputStream.WriteAsync(body);
                    }
                    else
                    {
                        ctx.Response.StatusCode = status;
                    }

                    ctx.Response.Close();
                }
            });
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { /* already stopped */ }
            try { _listener.Close(); } catch { /* already closed */ }
        }
    }
}
