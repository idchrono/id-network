using System.Net;
using System.Security.Cryptography;
using IdNet.Client;
using IdNet.Client.Updates;
using IdNet.Core.Logging;
using IdNet.Core.Updates;

namespace IdNet.Tests;

/// <summary>Shared manifest builder for the update tests: one release marked latest with the given artifacts, serialized through the
/// shared wire model — exactly what deploy-server.sh serves at manifest.json.</summary>
internal static class TestManifests
{
    public static string Json(string version, params (string Platform, string File, string Sha)[] artifacts) => new DownloadsManifest
    {
        Latest = version,
        Versions =
        [
            new DownloadVersionEntry
            {
                Version = version,
                Artifacts = artifacts.Select(a => new DownloadArtifact { Platform = a.Platform, File = a.File, Sha256 = a.Sha, Size = 7 }).ToList(),
            },
        ],
    }.ToJson();
}

/// <summary>The update check in UpdateService (plan #28, single selected source since plan client-update-sources #38): offers land
/// only from the selected source's manifest.json — offer selection via the injected SourceProvider + ManifestFetcher + RidProvider
/// seams, no fetch without a selected source, the silence matrix (unreachable / malformed / no-RID-artifact / equal / older →
/// silently UpToDate, never Error), snapshot dedup on repeated checks, a selection change mid-fetch dropping the result, and
/// end-to-end flow through the download/auto-apply pipelines against a local cleartext HttpListener (http sources are accepted).</summary>
public class UpdateServiceOffMeshTests
{
    private const string Current = "2026.01.01.000000"; // pinned current stamp: the newer/equal/older matrix is deterministic no matter how this build was stamped
    private const string Newer = "2099.12.31.235959";   // strictly newer than any real stamp (and than a dev build's "dev")
    private const string Older = "2025.12.31.235959";

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string ManifestJson(string version, params (string Platform, string File, string Sha)[] artifacts) => TestManifests.Json(version, artifacts);

    // ---- landing an offer from the selected source's manifest ----------------------------------------------------

    [Fact]
    public async Task Newer_Manifest_Release_Lands_Update_Available_With_The_Manifest_Hash_And_Url()
    {
        const string source = "https://dl.example.test/downloads/"; // the selected source (normalized: ends with /)
        const string linuxSha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var fetched = new List<string>();
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => source };
        svc.ManifestFetcher = url =>
        {
            fetched.Add(url);
            return Task.FromResult<string?>(ManifestJson(Newer, ("win-x64", "idnet-client-win.exe", "ff"), ("linux-x64", "idnet-client-linux-x64", linuxSha)));
        };

        await svc.CheckAsync();

        Assert.Equal(["https://dl.example.test/downloads/manifest.json"], fetched); // exactly one fetch, at <source>manifest.json
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
        var u = svc.Update!;
        Assert.Equal(Newer, u.Version);
        Assert.Equal(linuxSha, u.Sha256); // THIS machine's RID entry — not another platform's hash
        Assert.Equal($"https://dl.example.test/downloads/{Newer}/idnet-client-linux-x64", u.Url);
        Assert.Null(svc.Error);
        Assert.Equal(Newer, svc.LatestVersion); // the UI's "latest" is what the selected source publishes
    }

    [Fact]
    public async Task No_Selected_Source_Fetches_Nothing()
    {
        var fetched = new List<string>();
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => null }; // the list is empty or nothing is selected
        svc.ManifestFetcher = url => { fetched.Add(url); return Task.FromResult<string?>(ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", "aa"))); };

        await svc.CheckAsync();

        Assert.Empty(fetched); // no host fallback leg any more — no selection, no request at all
        Assert.Equal(UpdateService.Status.UpToDate, svc.State);
        Assert.Null(svc.Error);
    }

    [Fact]
    public async Task Silence_Matrix_Every_Case_Stays_Up_To_Date_Without_Error()
    {
        string[] cases = ["unreachable", "garbage-json", "no-artifact-for-rid", "equal-stamp", "older-stamp"];
        foreach (var name in cases)
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => $"https://{name}.example.test/downloads/" };
            int fired = 0; // subscribe BEFORE acting: silence means not even a StateChanged ripple
            svc.StateChanged += () => fired++;
            svc.ManifestFetcher = _ => name switch
            {
                "unreachable" => Task.FromResult<string?>(null),
                "garbage-json" => Task.FromResult<string?>("this is { not: json"),
                "no-artifact-for-rid" => Task.FromResult<string?>(ManifestJson(Newer, ("win-x64", "idnet-client-win.exe", "aa"))), // newer release, nothing for linux-x64
                "equal-stamp" => Task.FromResult<string?>(ManifestJson(Current, ("linux-x64", "idnet-client-linux-x64", "bb"))),
                _ => Task.FromResult<string?>(ManifestJson(Older, ("linux-x64", "idnet-client-linux-x64", "cc"))),
            };

            await svc.CheckAsync();

            Assert.Equal(UpdateService.Status.UpToDate, svc.State); // every case: silently up-to-date…
            Assert.Null(svc.Update);                                 // …no offer to retry or press a button for…
            Assert.Null(svc.Error);                                  // …and never the Error state
            Assert.Equal(0, fired);                                  // …the observable snapshot never moved
        }

        // Debug-level logging at most: no ERROR-level line anywhere names one of these check hosts (SetErrorLocked's lines would).
        Assert.DoesNotContain(AppLog.Entries(), e => e.Level == LogLevel.Error && cases.Any(c => e.Message.Contains(c)));
    }

    [Fact]
    public async Task Repeated_Identical_Checks_Are_Snapshot_Silent()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => "https://dl.example.test/downloads/" };
        var json = ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", "aa"));
        svc.ManifestFetcher = _ => Task.FromResult<string?>(json);
        int fired = 0;
        svc.StateChanged += () => fired++;

        await svc.CheckAsync();                          // first check: offer lands — one real transition…
        Assert.Equal(1, fired);

        await svc.CheckAsync();                          // repeated identical checks re-land on the same snapshot (Available is a record): silent…
        await svc.CheckAsync();
        Assert.Equal(1, fired);

        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // …with the offer standing all along
        Assert.NotNull(svc.Update);
    }

    [Fact]
    public async Task A_Selection_Change_While_The_Fetch_Runs_Drops_The_Old_Sources_Offer()
    {
        // The user selects source B while A's manifest is still in flight: A's answer must not land an offer that B never published.
        var selected = "https://a.example.test/downloads/";
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => selected };
        svc.ManifestFetcher = _ =>
        {
            selected = "https://b.example.test/downloads/"; // the selection moves mid-fetch
            return Task.FromResult<string?>(ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", "aa")));
        };

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.UpToDate, svc.State);
        Assert.Null(svc.Update);
    }

    // ---- end-to-end through the download + auto-apply pipelines, over a cleartext http source ------------------------

    private static byte[] Payload() // 300 KB of deterministic pseudo-random bytes — larger than the read buffer, so several chunks flow through
    {
        var p = new byte[300_000];
        new Random(42).NextBytes(p);
        return p;
    }

    /// <summary>Loopback HttpListener serving the /downloads layout (manifest.json + version dirs) — stands in for an http update source.</summary>
    private sealed class DownloadServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Func<string, (int Status, byte[]? Body)> _handler;

        public string BaseUrl { get; } // http://127.0.0.1:<port>/downloads/ — what a source entry looks like

        public DownloadServer(Func<string, (int Status, byte[]? Body)> handler)
        {
            _handler = handler;
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); // ephemeral port reservation
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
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
                    var (status, body) = _handler(ctx.Request.Url!.AbsolutePath);
                    if (body is not null && status == 200)
                    {
                        ctx.Response.StatusCode = status;
                        await ctx.Response.OutputStream.WriteAsync(body);
                    }
                    else
                    {
                        ctx.Response.StatusCode = status; // unknown path: a bare error response, like the real endpoint's 404s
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

    /// <summary>Serves manifest.json (Newer, linux-x64 with <paramref name="manifestSha"/>) and the artifact bytes at their versioned path.</summary>
    private static DownloadServer SourceServing(byte[] payload, string manifestSha)
    {
        var manifest = System.Text.Encoding.UTF8.GetBytes(ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", manifestSha)));
        return new DownloadServer(p => p switch
        {
            "/downloads/manifest.json" => (200, manifest),
            _ when p == $"/downloads/{Newer}/idnet-client-linux-x64" => (200, payload),
            _ => (404, null),
        });
    }

    [Fact]
    public async Task Http_Source_Offer_Downloads_And_Stages_Verified_Bytes()
    {
        var payload = Payload();
        using var server = SourceServing(payload, Sha(payload));

        var tempDir = Directory.CreateTempSubdirectory("idnet-source-test").FullName;
        try
        {
            // No ManifestFetcher seam: the production fetch reads the manifest over cleartext http (plan #38 accepts http sources).
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir, SourceProvider = () => server.BaseUrl };

            await svc.CheckAsync();
            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
            Assert.Equal($"{server.BaseUrl}{Newer}/idnet-client-linux-x64", svc.Update!.Url);

            var staged = await svc.DownloadAsync(); // …and flows through the manual download pipeline:
            try
            {
                Assert.True(staged is not null, $"download failed — state={svc.State}, error={svc.Error}");
                Assert.Equal(payload, File.ReadAllBytes(staged!)); // bytes verified against the manifest's own sha256…
                Assert.Equal(staged!, svc.StagedFile);             // …recorded for the install step
                Assert.Null(svc.Error);
            }
            finally
            {
                if (staged is not null && File.Exists(staged))
                {
                    File.Delete(staged);
                }
            }
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Source_Offer_Hash_Mismatch_Errors_And_Deletes_The_Staged_File()
    {
        var payload = Payload(); // served bytes…
        const string bogus = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"; // …but the manifest promises a different hash — a swapped artifact on the source
        using var server = SourceServing(payload, bogus);

        var tempDir = Directory.CreateTempSubdirectory("idnet-source-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir, SourceProvider = () => server.BaseUrl };

            await svc.CheckAsync();
            Assert.Null(await svc.DownloadAsync());                    // the download completes… and is rejected by the offer-hash check
            Assert.Equal(UpdateService.Status.Error, svc.State);       // the DOWNLOAD pipeline may Error — only CHECK failures are silent
            Assert.Contains("mismatch", svc.Error!);
            Assert.Empty(Directory.GetFiles(tempDir));                 // an unverified artifact must not survive on disk
            Assert.NotNull(svc.Update);                                // the offer survives for a retry
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Auto_Update_On_Lands_From_A_Check_Unattended_To_The_Install_Seam()
    {
        var payload = Payload();
        using var server = SourceServing(payload, Sha(payload));

        var tempDir = Directory.CreateTempSubdirectory("idnet-source-test").FullName;
        try
        {
            var installs = new List<string>(); // recorder Installer — CI never replaces a binary or restarts anything
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir, SourceProvider = () => server.BaseUrl };
            svc.AutoUpdateEnabled = () => true;
            svc.Installer = staged => { installs.Add(staged); return Task.FromResult<string?>(null); };

            await svc.CheckAsync(); // the landing itself kicks the unattended pipeline — no button…

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await ControlClient.WaitUntilAsync(() => installs.Count > 0 || svc.State == UpdateService.Status.Error, cts.Token); // …the run drives itself to the install seam

            Assert.Null(svc.Error);                                     // no failure on this path
            var installed = Assert.Single(installs);                    // exactly one unattended download→verify→install from a manifest offer…
            Assert.Equal(payload, File.ReadAllBytes(installed));        // …with bytes verified against the manifest's hash…
            Assert.Equal(installed, svc.StagedFile);                    // …and the staged-artifact bookkeeping
            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // a successful run leaves the offer standing (the new binary takes over)
        }
        finally { Directory.Delete(tempDir, true); }
    }
}
