using System.Net;
using System.Security.Cryptography;
using IdNet.Client;
using IdNet.Client.Updates;
using IdNet.Core.Logging;
using IdNet.Core.Protocol;
using IdNet.Core.Updates;

namespace IdNet.Tests;

/// <summary>The off-mesh update check in UpdateService (plan #28 off-mesh updates, task 04): offers land from a fetched public
/// manifest.json through the SAME landing semantics as live-session announcements — offer selection via injected ManifestFetcher +
/// RidProvider seams, resolution of the profile-stamped downloadsUrl vs the well-known serverHost fallback leg, the silence matrix
/// (unreachable / malformed / no-RID-artifact / equal / older → silently UpToDate, never Error), precedence against standing
/// announcement offers, snapshot dedup on repeated checks, and end-to-end flow through the UNTOUCHED download/auto-apply pipelines
/// against a local HttpListener.</summary>
public class UpdateServiceOffMeshTests
{
    private const string Current = "2026.01.01.000000"; // pinned current stamp: the newer/equal/older matrix is deterministic no matter how this build was stamped
    private const string Newer = "2099.12.31.235959";   // strictly newer than any real stamp (and than a dev build's "dev")
    private const string Middle = "2098.06.01.120000";  // newer than Current but older than Newer — the precedence comparator
    private const string Older = "2025.12.31.235959";

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>One release marked latest with the given artifacts, serialized through the shared wire model — exactly what deploy-server.sh serves at manifest.json.</summary>
    private static string ManifestJson(string version, params (string Platform, string File, string Sha)[] artifacts) => new DownloadsManifest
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

    private static UpdateAnnouncement MakeAnnouncement(string version, string sha) => new()
    {
        Version = version,
        BaseUrl = "http://203.0.113.7:8789/downloads/", // live-session announcements always carry the server's /downloads/ endpoint
        Artifacts = new Dictionary<string, string> { ["linux-x64"] = sha },
    };

    // ---- landing an offer from the manifest ---------------------------------------------------------------------

    [Fact]
    public async Task Newer_Manifest_Release_Lands_Update_Available_With_The_Manifest_Hash_And_Url()
    {
        const string downloadsUrl = "https://dl.example.test/downloads/"; // the profile-stamped root (always ends with /downloads/)
        const string linuxSha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var fetched = new List<string>();
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
        svc.SetOffMeshSource(downloadsUrl, "srv.example.test");
        svc.ManifestFetcher = url =>
        {
            fetched.Add(url);
            return Task.FromResult<string?>(ManifestJson(Newer, ("win-x64", "idnet-client-win.exe", "ff"), ("linux-x64", "idnet-client-linux-x64", linuxSha)));
        };

        await svc.CheckOffMeshAsync();

        Assert.Equal(["https://dl.example.test/downloads/manifest.json"], fetched); // explicit source: exactly one fetch, at <downloadsUrl>manifest.json — never the serverHost fallback
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
        var u = svc.Update!;
        Assert.Equal(Newer, u.Version);
        Assert.Equal(linuxSha, u.Sha256); // THIS machine's RID entry — not another platform's hash
        Assert.StartsWith(downloadsUrl, u.Url);
        Assert.Equal($"https://dl.example.test/downloads/{Newer}/idnet-client-linux-x64", u.Url);
        Assert.Null(svc.Error);
        Assert.Equal(Newer, svc.LatestVersion); // the UI's "server latest" tracks manifest landings too
    }

    [Fact]
    public async Task No_Explicit_Downloads_Url_Checks_The_Well_Known_Fallback_Leg()
    {
        const string sha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var fetched = new List<string>();
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
        svc.SetOffMeshSource(null, "srv.example.test"); // profile without a stamped root (old mint / hand-written config) → best-effort fallback
        svc.ManifestFetcher = url =>
        {
            fetched.Add(url);
            return Task.FromResult<string?>(ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", sha)));
        };

        await svc.CheckOffMeshAsync();

        Assert.Equal(["https://srv.example.test/downloads/manifest.json"], fetched); // the well-known path under the server host…
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);               // …and success from this leg proceeds identically:
        Assert.Equal($"https://srv.example.test/downloads/{Newer}/idnet-client-linux-x64", svc.Update!.Url);
        Assert.Equal(sha, svc.Update!.Sha256);
    }

    [Fact]
    public async Task Failed_Checks_Stay_Silently_Up_To_Date_And_A_Explicit_Source_Never_Falls_Back()
    {
        // Fallback leg fails (TLS failure, dead origin — the fetcher's null answer): silently up-to-date, no Error, no offer.
        var fetchedFallback = new List<string>();
        var fallbackSvc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
        fallbackSvc.SetOffMeshSource(null, "srv.example.test");
        fallbackSvc.ManifestFetcher = url => { fetchedFallback.Add(url); return Task.FromResult<string?>(null); };
        await fallbackSvc.CheckOffMeshAsync();
        Assert.Equal(["https://srv.example.test/downloads/manifest.json"], fetchedFallback); // exactly one attempt at the fallback leg
        Assert.Equal(UpdateService.Status.UpToDate, fallbackSvc.State);
        Assert.Null(fallbackSvc.Update);
        Assert.Null(fallbackSvc.Error);

        // An EXPLICIT downloadsUrl that fails does NOT fall through to the guessed path: the stamped source IS the configured truth.
        var fetchedExplicit = new List<string>();
        var explicitSvc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
        explicitSvc.SetOffMeshSource("https://dl.example.test/downloads/", "srv.example.test");
        explicitSvc.ManifestFetcher = url => { fetchedExplicit.Add(url); return Task.FromResult<string?>(null); };
        await explicitSvc.CheckOffMeshAsync();
        Assert.Equal(["https://dl.example.test/downloads/manifest.json"], fetchedExplicit); // only the explicit URL was ever tried…
        Assert.Equal(UpdateService.Status.UpToDate, explicitSvc.State);                     // …and the service stayed silently up-to-date
        Assert.Null(explicitSvc.Error);
    }

    [Fact]
    public async Task Silence_Matrix_Every_Case_Stays_Up_To_Date_Without_Error()
    {
        string[] cases = ["unreachable", "garbage-json", "no-artifact-for-rid", "equal-stamp", "older-stamp"];
        foreach (var name in cases)
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
            svc.SetOffMeshSource($"https://{name}.example.test/downloads/", "srv.example.test");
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

            await svc.CheckOffMeshAsync();

            Assert.Equal(UpdateService.Status.UpToDate, svc.State); // every case: silently up-to-date…
            Assert.Null(svc.Update);                                 // …no offer to retry or press a button for…
            Assert.Null(svc.Error);                                  // …and never the Error state
            Assert.Equal(0, fired);                                  // …the observable snapshot never moved
        }

        // Debug-level logging at most: no ERROR-level line anywhere names one of these check hosts (SetErrorLocked's lines would).
        Assert.DoesNotContain(AppLog.Entries(), e => e.Level == LogLevel.Error && cases.Any(c => e.Message.Contains(c)));
    }

    // ---- precedence through the real entry points -----------------------------------------------------------------

    [Fact]
    public async Task Off_Mesh_Landing_Never_Clobbers_A_Strictly_Newer_Standing_Offer()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
        const string announcedSha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        svc.OnAnnouncement(MakeAnnouncement(Newer, announcedSha)); // a live session holds an offer for Newer…
        int fired = 0;
        svc.StateChanged += () => fired++;

        // …an off-mesh manifest offering only Middle must not clobber it — even though Middle alone WOULD have landed.
        svc.SetOffMeshSource("https://dl.example.test/downloads/", "srv.example.test");
        svc.ManifestFetcher = _ => Task.FromResult<string?>(ManifestJson(Middle, ("linux-x64", "idnet-client-linux-x64", "beef")));
        await svc.CheckOffMeshAsync();

        Assert.Equal(0, fired); // the suppression is fully silent: same snapshot stands
        Assert.Equal(Newer, svc.Update!.Version);
        Assert.Equal(announcedSha, svc.Update!.Sha256); // still the announcement-backed offer, hash and all

        // The other direction keeps the NEWER: a manifest stamp above the standing one lands over it (one visible transition).
        svc.OnAnnouncement(MakeAnnouncement(Middle, announcedSha)); // stand down to a Middle offer first (announcements overwrite freely)…
        Assert.Equal(1, fired);
        svc.ManifestFetcher = _ => Task.FromResult<string?>(ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", "beef")));
        await svc.CheckOffMeshAsync();                              // …now a Newer manifest beats the Middle offer → UpdateAvailable moves up…
        Assert.Equal(2, fired);
        Assert.Equal(Newer, svc.Update!.Version);
    }

    [Fact]
    public async Task Announcements_Replace_Off_Mesh_Offers_And_Reset_Opens_Relanding()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
        const string manifestSha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        svc.SetOffMeshSource("https://dl.example.test/downloads/", "srv.example.test");
        svc.ManifestFetcher = _ => Task.FromResult<string?>(ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", manifestSha)));
        int fired = 0;
        svc.StateChanged += () => fired++;

        await svc.CheckOffMeshAsync();                                 // an off-mesh offer lands → 1…
        Assert.Equal(1, fired);
        Assert.Equal(Newer, svc.Update!.Version);

        svc.OnAnnouncement(MakeAnnouncement(Middle, "cafe"));          // a live session takes over: announcements overwrite freely, even with an older stamp → 2…
        Assert.Equal(2, fired);
        Assert.Equal(Middle, svc.Update!.Version);
        Assert.StartsWith("http://203.0.113.7:8789/downloads/", svc.Update!.Url); // …and the offer is fully announcement-backed now (url + hash)

        svc.Reset();                                                   // session ended → UpToDate again → 3…
        Assert.Equal(3, fired);
        Assert.Equal(UpdateService.Status.UpToDate, svc.State);

        await svc.CheckOffMeshAsync();                                 // …and the next off-mesh check can land again → 4…
        Assert.Equal(4, fired);
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
        Assert.Equal(Newer, svc.Update!.Version);
    }

    [Fact]
    public async Task Repeated_Identical_Off_Mesh_Checks_Are_Snapshot_Silent()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
        svc.SetOffMeshSource("https://dl.example.test/downloads/", "srv.example.test");
        var json = ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", "aa"));
        svc.ManifestFetcher = _ => Task.FromResult<string?>(json);
        int fired = 0;
        svc.StateChanged += () => fired++;

        await svc.CheckOffMeshAsync();                          // first check: offer lands — one real transition…
        Assert.Equal(1, fired);

        await svc.CheckOffMeshAsync();                          // repeated identical checks re-land on the same snapshot (Available is a record): silent, cf. content-equal announcements…
        await svc.CheckOffMeshAsync();
        Assert.Equal(1, fired);

        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // …with the offer standing all along
        Assert.NotNull(svc.Update);
    }

    // ---- end-to-end through the EXISTING download + auto-apply pipelines ------------------------------------------

    private static byte[] Payload() // 300 KB of deterministic pseudo-random bytes — larger than the read buffer, so several chunks flow through
    {
        var p = new byte[300_000];
        new Random(42).NextBytes(p);
        return p;
    }

    /// <summary>Loopback HttpListener serving the /downloads layout — stands in for the stamped public origin (same fixture as UpdateServiceTests).</summary>
    private sealed class DownloadServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Func<string, (int Status, byte[]? Body)> _handler;

        public string BaseUrl { get; } // http://127.0.0.1:<port>/downloads/ — what a profile's downloadsUrl looks like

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

    [Fact]
    public async Task Off_Mesh_Offer_Downloads_And_Stages_Verified_Bytes()
    {
        var payload = Payload();
        using var server = new DownloadServer(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));

        var tempDir = Directory.CreateTempSubdirectory("idnet-offmesh-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            svc.SetOffMeshSource(server.BaseUrl, "srv.example.test");
            svc.ManifestFetcher = _ => Task.FromResult<string?>(ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", Sha(payload))));

            await svc.CheckOffMeshAsync(); // the offer arrives with NO session and no announcement ever made…
            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);

            var staged = await svc.DownloadAsync(); // …and flows through the UNTOUCHED manual download pipeline:
            try
            {
                Assert.True(staged is not null, $"download failed — state={svc.State}, error={svc.Error}");
                Assert.Equal(payload, File.ReadAllBytes(staged!)); // bytes verified against the manifest's own sha256…
                Assert.Equal(staged!, svc.StagedFile);             // …recorded for the install step exactly like an announcement-backed run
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
    public async Task Off_Mesh_Offer_Hash_Mismatch_Errors_And_Deletes_The_Staged_File()
    {
        var payload = Payload(); // served bytes…
        using var server = new DownloadServer(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));

        const string bogus = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"; // the manifest promises a different hash — a swapped artifact on the public origin
        var tempDir = Directory.CreateTempSubdirectory("idnet-offmesh-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            svc.SetOffMeshSource(server.BaseUrl, "srv.example.test");
            svc.ManifestFetcher = _ => Task.FromResult<string?>(ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", bogus)));

            await svc.CheckOffMeshAsync();
            Assert.Null(await svc.DownloadAsync());                    // the download completes… and is rejected by the offer-hash check
            Assert.Equal(UpdateService.Status.Error, svc.State);       // the DOWNLOAD pipeline may Error — only CHECK failures are silent
            Assert.Contains("mismatch", svc.Error!);
            Assert.Empty(Directory.GetFiles(tempDir));                 // an unverified artifact must not survive on disk
            Assert.NotNull(svc.Update);                                // the offer survives for a retry, same discipline as announcement-backed offers
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Auto_Update_On_Lands_From_An_Off_Mesh_Check_Unattended_To_The_Install_Seam()
    {
        var payload = Payload();
        using var server = new DownloadServer(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));

        var tempDir = Directory.CreateTempSubdirectory("idnet-offmesh-test").FullName;
        try
        {
            var installs = new List<string>(); // recorder Installer — CI never replaces a binary or restarts anything
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            svc.AutoUpdateEnabled = () => true;
            svc.Installer = staged => { installs.Add(staged); return Task.FromResult<string?>(null); };
            svc.SetOffMeshSource(server.BaseUrl, "srv.example.test");
            svc.ManifestFetcher = _ => Task.FromResult<string?>(ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", Sha(payload))));

            await svc.CheckOffMeshAsync(); // the landing itself kicks the unattended pipeline — no button, and NO session ever announced anything…

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await ControlClient.WaitUntilAsync(() => installs.Count > 0 || svc.State == UpdateService.Status.Error, cts.Token); // …the run drives itself to the install seam

            Assert.Null(svc.Error);                                     // no failure on this path
            var installed = Assert.Single(installs);                    // exactly one unattended download→verify→install from a manifest offer…
            Assert.Equal(payload, File.ReadAllBytes(installed));        // …with bytes verified against the MANIFEST's hash (TLS-fetched-origin trust)…
            Assert.Equal(installed, svc.StagedFile);                    // …and the same staged-artifact bookkeeping as the announcement path
            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // a successful run leaves the offer standing (the new binary takes over)
        }
        finally { Directory.Delete(tempDir, true); }
    }
}
