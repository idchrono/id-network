using System.Net;
using System.Security.Cryptography;
using System.Text;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>Update hygiene (spec #237 S2): the start sweep reclaims abandoned <c>idnet-update-*</c> downloads from the
/// OS temp through the shared TempFiles path — 2 h-old debris goes, a 10 min in-flight download and unrelated temp files
/// stay, the 1 h floor cannot be shrunk by a caller, and undeletable entries are reported in <c>Failed</c> instead of
/// throwing at start. And the install path itself: a successful install deletes the downloaded artifact where it stands,
/// a failed install keeps it so the retry needs no re-fetch. The pipeline fixture follows AutoUpdatePathTests: seamed
/// LinuxPlatform (throwaway exe, recorded restart — CI never restarts anything) + loopback HttpListener.</summary>
public class UpdateArtifactSweepTests
{
    private const string Newer = "2099.12.31.235959"; // strictly newer than any real stamp (AppVersion.Compare)

    private static byte[] Payload() => Encoding.UTF8.GetBytes("idnet-client-artifact-" + Guid.NewGuid().ToString("N"));
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // ---- the start sweep over the temp dir ------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sweep_RemovesStaleArtifacts_KeepsFreshAndUnrelated()
    {
        var temp = Directory.CreateTempSubdirectory("idnet-sweep-").FullName;
        try
        {
            var abandoned = Artifact(temp, "abc", 1234, TimeSpan.FromHours(2)); // the debris class: a killed run's download
            var inFlight = Artifact(temp, "def", 7, TimeSpan.FromMinutes(10));  // another (or this) instance's running download
            var unrelated = Path.Combine(temp, "someone-elses.tmp");            // temp neighbours are never this sweep's business
            File.WriteAllBytes(unrelated, new byte[9]);
            File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow - TimeSpan.FromHours(5));

            var result = SelfInstall.SweepUpdateArtifacts(tempDirectory: temp);

            Assert.Equal(1, result.Removed);
            Assert.Equal(1234, result.FreedBytes);
            Assert.Empty(result.Failed);
            Assert.False(File.Exists(abandoned));
            Assert.True(File.Exists(inFlight));
            Assert.True(File.Exists(unrelated));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sweep_HonoursTheOneHourFloor_ACallerShrinksNothing_AndWideningIsHonest()
    {
        var temp = Directory.CreateTempSubdirectory("idnet-sweep-floor-").FullName;
        var wide = Directory.CreateTempSubdirectory("idnet-sweep-wide-").FullName;
        try
        {
            var halfHour = Artifact(temp, "aaa", 4, TimeSpan.FromMinutes(30));
            // A sloppy caller asking for a 10 s window still gets the floor: 30 min-old debris may belong to a live
            // download, and no argument may talk the sweep into eating it (spec: "a 1 h floor plus the exact live-path set is safe").
            var tight = SelfInstall.SweepUpdateArtifacts(TimeSpan.FromSeconds(10), temp);
            Assert.Equal(0, tight.Removed);
            Assert.True(File.Exists(halfHour));

            var twoHours = Artifact(wide, "bbb", 4, TimeSpan.FromHours(2));
            // …while a caller honestly widening the window is obeyed: 2 h-old debris waits for the wider scan.
            var wider = SelfInstall.SweepUpdateArtifacts(TimeSpan.FromHours(48), wide);
            Assert.Equal(0, wider.Removed);
            Assert.True(File.Exists(twoHours));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
            Directory.Delete(wide, recursive: true);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sweep_ReportsUndeletableEntries_InFailed_AndStillReclaimsTheRest()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the undeletable entry is built with POSIX mode bits (the suite's host is Linux; the production analogue is a foreign user's /tmp file or the parked Windows running image)
        }

        var stuck = Directory.CreateTempSubdirectory("idnet-sweep-stuck-").FullName;
        var healthy = Directory.CreateTempSubdirectory("idnet-sweep-healthy-").FullName;
        try
        {
            var locked = Artifact(stuck, "old", 5, TimeSpan.FromHours(2));
            File.SetUnixFileMode(stuck, UnixFileMode.UserRead | UnixFileMode.UserExecute); // 0555: unlinks inside are refused — the sweep must report, not throw

            var result = SelfInstall.SweepUpdateArtifacts(tempDirectory: stuck);
            Assert.Equal(0, result.Removed);
            var failure = Assert.Single(result.Failed);
            Assert.Equal(locked, failure.Path);
            Assert.NotEmpty(failure.Error);
            Assert.True(File.Exists(locked));

            // and the debris that CAN go still goes: the next start's sweep over a healthy root is unbothered
            Artifact(healthy, "p", 3, TimeSpan.FromHours(3));
            Artifact(healthy, "q", 3, TimeSpan.FromHours(3));
            var rest = SelfInstall.SweepUpdateArtifacts(tempDirectory: healthy);
            Assert.Equal(2, rest.Removed);
            Assert.Equal(6, rest.FreedBytes);
            Assert.Empty(rest.Failed);
        }
        finally
        {
            File.SetUnixFileMode(stuck, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(stuck, recursive: true);
            Directory.Delete(healthy, recursive: true);
        }
    }

    // ---- the install path deletes (success) / keeps (failure) its artifact ----------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task SuccessfulInstall_LeavesNoDownloadedArtifact()
    {
        var payload = Payload();
        using var server = new DownloadStub(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        using var fx = new Fixture(); // restart recorded with null = ok — the installer seam answers success
        fx.App.UpdateSettings.SetAutoUpdate(true);

        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload)); // the real pipeline: download → verify → install → restart seam…
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ControlClient.WaitUntilAsync(() => fx.Restarts.Count > 0, cts.Token);
        Assert.Empty(fx.App.Updates.Error ?? "");
        Assert.Equal(payload, File.ReadAllBytes(fx.ExePath)); // the artifact really installed

        // …and spec #237 S2: the install success path deletes the downloaded artifact instead of leaving tens of MB
        // behind "forever" — the temp dir holds no idnet-update-* file once the seam has been passed.
        await ControlClient.WaitUntilAsync(() => Directory.GetFiles(fx.Dir, "idnet-update-*").Length == 0, cts.Token, 10_000);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task FailedInstall_KeepsTheArtifact_SoRetryNeedsNoRefetch()
    {
        const string boom = "cannot write /usr/bin/idnet: the install path is not writable by this user — run as root (or an administrator) and retry";
        using var fx = new Fixture(restartResult: _ => boom); // the platform install seam answers failure
        var staged = Artifact(fx.Dir, "staged", 42, TimeSpan.Zero); // a downloaded artifact as the Download press staged it

        var err = await fx.App.ApplyStagedUpdateAsync(staged); // the exact call POST /api/update/run and the unattended run share

        Assert.Equal(boom, err); // the actionable error is surfaced verbatim…
        Assert.True(File.Exists(staged)); // …and the artifact stays on disk — the retry (root shell, fixed perms) re-installs without re-downloading (spec #237 S2)
    }

    // ---- fixture: one DesktopApp (seamed platform, isolated settings + temp), same shape as AutoUpdatePathTests ------

    private sealed class Fixture : IDisposable
    {
        public readonly string Dir;
        public readonly string ExePath;                 // the fake installed binary the seamed platform installs over
        public readonly List<SelfRestart> Restarts = []; // captured by the RestartRunner seam — nothing is ever restarted in CI

        /// <param name="restartResult">what the recorded restart answers (null = ok; non-null simulates an install/restart failure).</param>
        public Fixture(Func<SelfRestart, string?>? restartResult = null)
        {
            Dir = Directory.CreateTempSubdirectory("idnet-sweepapp-").FullName;
            ExePath = Path.Combine(Dir, "idnet-client-linux");
            File.WriteAllBytes(ExePath, new byte[] { 0 });

            var platform = new LinuxPlatform
            {
                ExecutablePathProvider = () => ExePath,   // installs aim at the throwaway copy…
                UnitActiveProbe = _ => false,             // …no systemctl probe runs in CI…
                RestartRunner = p => { Restarts.Add(p); return (restartResult ?? (_ => null))(p); }, // …and the restart is recorded, never executed
            };

            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), platform, Path.Combine(Dir, "update-settings.json"));
            App.Updates.RidProvider = () => "linux-x64"; // deterministic RID on any test host (internal seam)
            App.Updates.TempDirectory = Dir;             // staging lands in this fixture's dir — that is the temp dir the hygiene asserts move through
        }

        public DesktopApp App { get; }

        /// <summary>Lands an offer the production way (spec #461): the base URL stands in for the official feed root and its signed
        /// manifest (answered through the fetcher seam) lists <see cref="Newer"/> with the given sha; returns once the offer stands.</summary>
        public async Task SeedOfferAsync(string baseUrl, string sha256)
        {
            App.Updates.SourceProvider = () => baseUrl; // spec #461: a loopback stand-in for the official feed root (internal seam)
            App.Updates.ManifestFetcher = url => Task.FromResult<string?>(url == baseUrl + "manifest.json"
                ? TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", sha256)) : null);
            await App.Updates.CheckAsync(); // direct: the app's own start-of-life check of the real root may still be in flight (its result is dropped — the source moved)
            await ControlClient.WaitUntilAsync(() => App.Updates.Update is not null, CancellationToken.None, 10_000);
        }

        public void Dispose()
        {
            App.Dispose(); // stops the settings-file watchers
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    /// <summary>Loopback HttpListener standing in for the server's public /downloads endpoint (same fixture as AutoUpdatePathTests).</summary>
    private sealed class DownloadStub : IDisposable
    {
        private readonly HttpListener _listener;
        public string BaseUrl { get; }

        public DownloadStub(Func<string, (int Status, byte[]? Body)> handler)
        {
            // Reserve an OS-assigned ephemeral port and bind the listener — retrying while a PARALLEL test's
            // reservation wins the port in the gap between this reservation's release and the bind (the
            // "Address already in use" HttpListenerException the suite's loaded runs reported, issue #628). Each
            // attempt reserves a fresh port; the bound keeps a genuinely exhausted range from looping forever.
            HttpListener listener;
            for (var attempt = 0; ; attempt++)
            {
                var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); // ephemeral port reservation
                l.Start();
                var port = ((IPEndPoint)l.LocalEndpoint).Port;
                l.Stop();
                var candidate = new HttpListener();
                candidate.Prefixes.Add($"http://127.0.0.1:{port}/");
                try
                {
                    candidate.Start();
                    listener = candidate;
                    BaseUrl = $"http://127.0.0.1:{port}/downloads/";
                    break;
                }
                catch (HttpListenerException) when (attempt < 9)
                {
                    candidate.Close(); // the gap was taken — reserve a fresh port and try again
                }
            }

            _listener = listener;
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

    // An idnet-update-* file in `dir`, sized and aged like the sweep test's scenario; returns its path.
    private static string Artifact(string dir, string suffix, int bytes, TimeSpan age)
    {
        var path = Path.Combine(dir, $"idnet-update-{Newer}-{suffix}");
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }
}
