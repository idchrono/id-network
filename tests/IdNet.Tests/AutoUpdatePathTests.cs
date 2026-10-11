using System.Net;
using System.Security.Cryptography;
using System.Text;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Client.Updates;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>The unattended auto-update path (plan client-auto-update, task 12): with autoUpdate ON and a live offer, the full
/// pipeline runs by itself — download → verify against the ANNOUNCEMENT hash → install through the platform seam — logging every
/// step to AppLog; with it OFF nothing moves. A hash mismatch under auto mode lands in Error state + log without touching the
/// tunnel or exiting. The update-triggered exit marks the one-shot was-connected flag, which is consumed exactly once at the next
/// start (store-level semantics asserted directly here; full process restart stays a manual check). Same fixture style as
/// UpdateWebApiTests: seamed LinuxPlatform (throwaway exe, no systemctl probe, recorded restart) + loopback HttpListener.</summary>
public class AutoUpdatePathTests
{
    private const string Newer = "2099.12.31.235959"; // strictly newer than any real stamp and the dev fallback (AppVersion.Compare)

    private static byte[] Payload() => Encoding.UTF8.GetBytes("idnet-client-artifact-" + Guid.NewGuid().ToString("N"));
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // ---- fixture: one DesktopApp (seamed platform, isolated settings file), no web server needed -------------------

    private sealed class Fixture : IDisposable
    {
        public readonly string Dir;
        public readonly string ExePath;              // the fake installed binary ExecutablePathProvider aims at
        public readonly string SettingsPath;         // isolated update-settings.json — never ~/.config
        public readonly List<SelfRestart> Restarts = []; // captured by the RestartRunner seam — nothing is ever restarted in CI
        public readonly DesktopApp App;

        /// <param name="restartResult">what the recorded restart answers (null = ok; non-null simulates an install/restart failure).</param>
        public Fixture(Func<SelfRestart, string?>? restartResult = null)
        {
            Dir = Directory.CreateTempSubdirectory("idnet-autopath-").FullName;
            ExePath = Path.Combine(Dir, "idnet-client-linux"); // a fake installed binary — self-replace writes here instead of the real one
            File.WriteAllBytes(ExePath, new byte[] { 0 });

            var platform = new LinuxPlatform
            {
                ExecutablePathProvider = () => ExePath,                                        // task-09 seam: aim installs at the throwaway copy…
                UnitActiveProbe = _ => false,                                                  // …no systemctl probe runs in CI…
                RestartRunner = p => { Restarts.Add(p); return (restartResult ?? (_ => null))(p); }, // …and the restart is recorded, never executed
            };

            SettingsPath = Path.Combine(Dir, "update-settings.json");
            App = new DesktopApp(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "rules.json"), Path.Combine(Dir, "routing.json"), platform, Path.Combine(Dir, "gateway-dns.json"), SettingsPath);
            App.Updates.RidProvider = () => "linux-x64"; // deterministic RID on any test host (internal seam)
            App.Updates.TempDirectory = Dir;             // staging + cleanup assertions land in this fixture's dir
        }

        public void SeedOffer(string baseUrl, string sha256) => App.Updates.OnAnnouncement(new UpdateAnnouncement
        {
            Version = Newer,
            BaseUrl = baseUrl,
            Artifacts = new Dictionary<string, string> { ["linux-x64"] = sha256 },
        });

        public void Dispose()
        {
            App.Dispose(); // stops the settings-file watchers
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    /// <summary>Loopback HttpListener standing in for the server's public /downloads endpoint (same fixture as UpdateWebApiTests).</summary>
    private sealed class DownloadStub : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string BaseUrl { get; }

        public DownloadStub(Func<string, (int Status, byte[]? Body)> handler)
        {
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
                    var (status, body) = handler(ctx.Request.Url!.AbsolutePath);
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

    // ---- AppLog capture: snapshot before, diff after (the log is a process-wide ring buffer) ------------------------

    private static string[] LogBaseline() => AppLog.Snapshot().Split('\n');

    /// <summary>Lines logged since the baseline — every line carries its own timestamp so set-difference is exact. Other test
    /// classes may interleave their lines (parallel collections), which is why assertions filter on this feature's prefixes.</summary>
    private static List<string> NewLogLines(string[] baseline)
    {
        var seen = new HashSet<string>(baseline);
        return AppLog.Snapshot().Split('\n').Where(l => !seen.Contains(l)).ToList();
    }

    // ---- enabled: the pipeline runs unattended to the install seam --------------------------------------------------

    [Fact]
    public async Task Enabled_Offer_Applies_Unattended_To_The_Install_Seam()
    {
        var payload = Payload();
        using var server = new DownloadStub(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        using var fx = new Fixture();
        fx.App.UpdateSettings.SetAutoUpdate(true); // the persisted opt-in — DesktopApp's hook feeds it to UpdateService with no other wiring

        var baseline = LogBaseline();
        fx.SeedOffer(server.BaseUrl, Sha(payload)); // …and NOTHING else happens here: no button press, no HTTP call of ours…

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ControlClient.WaitUntilAsync(() => fx.Restarts.Count > 0 || fx.App.Updates.State == UpdateService.Status.Error, cts.Token); // …the run drives itself to the seam (or errors visibly)

        Assert.Empty(fx.App.Updates.Error ?? ""); // no failure on this path
        var restart = Assert.Single(fx.Restarts); // reached exactly one install through the platform seam…
        Assert.False(restart.ViaService);         // …with the recorded re-exec plan — CI never restarted anything
        Assert.Equal(payload, File.ReadAllBytes(fx.ExePath)); // and the verified artifact really replaced the (fake) installed binary

        var lines = NewLogLines(baseline);
        Assert.Contains(lines, l => l.Contains("update(auto)") && l.Contains("download started") && l.Contains(server.BaseUrl)); // step: download start (+ url)
        Assert.Contains(lines, l => l.Contains("hash-verified") && l.Contains("sha256 ok") && l.Contains("bytes"));              // step: bytes + hash-ok (DownloadAsync's own line)
        Assert.Contains(lines, l => l.Contains("update(auto)") && l.Contains("installing over"));                                // step: install target named before the platform call
        Assert.Contains(lines, l => l.Contains($"self-update installed at {fx.ExePath}"));                                       // step: the platform's own install-target confirmation
        Assert.Contains(lines, l => l.Contains("update(auto)") && l.Contains("restart triggered"));                              // step: restart handed to the platform runner

        Assert.Equal(UpdateService.Status.UpdateAvailable, fx.App.Updates.State); // a successful run leaves the offer standing (the new binary takes over) — nothing consumed it away
    }

    [Fact]
    public async Task Disabled_Same_Offer_Changes_Nothing()
    {
        var payload = Payload();
        using var server = new DownloadStub(p => p == "/downloads/" + Newer + "/idnet-client-linux-x64" ? (200, payload) : (404, null));
        using var fx = new Fixture(); // autoUpdate never touched → default OFF everywhere

        var baseline = LogBaseline();
        fx.SeedOffer(server.BaseUrl, Sha(payload)); // the SAME offer that applied by itself above…
        await Task.Delay(500); // …gets a generous quiet window: an unattended run would have started immediately

        Assert.Equal(UpdateService.Status.UpdateAvailable, fx.App.Updates.State); // state stays UpdateAvailable — waiting for the manual button
        Assert.Empty(fx.Restarts);                                                // nothing reached the install seam…
        Assert.Equal(new byte[] { 0 }, File.ReadAllBytes(fx.ExePath));            // …and the installed binary is untouched
        Assert.DoesNotContain(NewLogLines(baseline), l => l.Contains("update(auto)")); // and no unattended run logged a single step
    }

    [Fact]
    public async Task Hash_Mismatch_Under_Auto_Mode_Errors_Without_Touching_Session_Or_Exiting()
    {
        var payload = Payload(); // served bytes…
        using var server = new DownloadStub(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        using var fx = new Fixture();
        fx.App.UpdateSettings.SetAutoUpdate(true); // auto mode ON — the mismatch must still be a quiet Error, never an exit

        const string bogus = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"; // the announcement promises a different hash (MITM swap / corrupt upload)
        var baseline = LogBaseline();
        fx.SeedOffer(server.BaseUrl, bogus);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ControlClient.WaitUntilAsync(() => fx.App.Updates.State == UpdateService.Status.Error, cts.Token); // the unattended run noticed and settled into Error…

        Assert.Contains("mismatch", fx.App.Updates.Error); // …with the actionable reason (expected vs got + manual fallback)
        var lines = NewLogLines(baseline);
        Assert.Contains(lines, l => l.Contains("update(auto)") && l.Contains("download started")); // it really ran unattended up to the download…
        Assert.Contains(lines, l => l.Contains("mismatch"));                                        // …and logged the failure

        Assert.Empty(fx.Restarts);                                     // nothing was installed — the install seam was never reached
        Assert.Equal(new byte[] { 0 }, File.ReadAllBytes(fx.ExePath)); // and the installed binary is untouched
        Assert.NotNull(fx.App.Updates.Update);                         // the offer survives for a retry (next announcement / manual press)

        // Tunnel/session untouched: the pipeline only ever talks to UpdateService + the platform installer — it never calls into the
        // Engine, so there is nothing that could drop a session; and no exit path exists short of InstallSelfUpdateAsync succeeding.
        Assert.Equal(TunnelState.Idle, fx.App.Engine.State); // this fixture has no live session — and reaching this assert at all proves the process did not exit
    }

    // ---- one-shot was-connected flag on the update-triggered exit ---------------------------------------------------

    [Fact]
    public async Task Update_Triggered_Exit_Marks_One_Shot_Reconnect_Consumed_Exactly_Once()
    {
        var payload = Payload();
        using var server = new DownloadStub(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        using var fx = new Fixture(); // restart recorded with null = ok → the process "would have restarted" here
        fx.App.UpdateSettings.SetAutoUpdate(true);

        fx.SeedOffer(server.BaseUrl, Sha(payload));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ControlClient.WaitUntilAsync(() => fx.Restarts.Count > 0 || fx.App.Updates.State == UpdateService.Status.Error, cts.Token);
        Assert.Single(fx.Restarts); // the update applied and triggered its restart — the exit path ran

        // The marker must already be on disk BEFORE that restart (a successful install kills this process mid-call): read it with a FRESH store, like the next start would.
        var nextStart = new UpdateSettings(fx.SettingsPath);
        Assert.True(nextStart.ConsumeAutoConnectOnce());  // first start after the update: consumed once → ClientHost auto-connects…
        Assert.False(nextStart.ConsumeAutoConnectOnce()); // …and a second consume on that same store says no.

        var secondStart = new UpdateSettings(fx.SettingsPath); // "second start" — fresh instance reading what survived on disk
        Assert.False(secondStart.ConsumeAutoConnectOnce());    // the flag is gone from disk too: the SECOND start does NOT auto-connect
        using (var file = System.Text.Json.JsonDocument.Parse(File.ReadAllText(fx.SettingsPath)))
        {
            Assert.False(file.RootElement.GetProperty("autoConnectOnce").GetBoolean()); // cleared on disk too — a second start reads the raw file as "not set"
        }
    }

    [Fact]
    public async Task Failed_Install_Discards_the_One_Shot_Marker()
    {
        var payload = Payload();
        using var server = new DownloadStub(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        using var fx = new Fixture(_ => "restart boom"); // install reaches the restart step and FAILS there → no update-triggered exit follows
        fx.App.UpdateSettings.SetAutoUpdate(true);

        fx.SeedOffer(server.BaseUrl, Sha(payload));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ControlClient.WaitUntilAsync(() => fx.App.Updates.State == UpdateService.Status.Error && fx.Restarts.Count > 0, cts.Token); // Error state + the boom logged

        Assert.Contains("restart boom", fx.App.Updates.Error);            // surfaced verbatim as always
        var nextStart = new UpdateSettings(fx.SettingsPath);              // a normal restart of this (still-running) process…
        Assert.False(nextStart.ConsumeAutoConnectOnce());                 // …must NOT auto-connect: the update never applied, so ApplyStagedUpdateAsync discarded its marker again
    }

    [Fact]
    public async Task Toggling_Auto_On_Over_A_Live_Offer_Starts_The_Run()
    {
        var payload = Payload();
        using var server = new DownloadStub(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));

        // Service-level pair for the trigger itself (the POST /api/update/settings hook): an offer that landed while OFF must sit still…
        var installs = new List<string>();
        var svc = new UpdateService("2026.01.01.000000") { RidProvider = () => "linux-x64", TempDirectory = Directory.CreateTempSubdirectory("idnet-autopath-svc").FullName };
        bool autoOn = false;
        svc.AutoUpdateEnabled = () => autoOn;
        svc.Installer = staged => { installs.Add(staged); return Task.FromResult<string?>(null); };

        svc.OnAnnouncement(new UpdateAnnouncement { Version = Newer, BaseUrl = server.BaseUrl, Artifacts = new Dictionary<string, string> { ["linux-x64"] = Sha(payload) } });
        await Task.Delay(300); // OFF: the offer just stands — no unattended run started behind anyone's back
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
        Assert.Empty(installs);

        autoOn = true;          // …and flipping it ON (the web toggle) applies the live offer without waiting for a fresh announcement.
        svc.TryStartAutoApply();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ControlClient.WaitUntilAsync(() => installs.Count > 0, cts.Token);

        Assert.Single(installs);                                              // exactly one unattended run reached the install seam…
        Assert.Equal(payload, File.ReadAllBytes(installs[0]));                // …with a hash-verified staged artifact…
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);        // …and no error anywhere on the way.

        Directory.Delete(svc.TempDirectory!, true);
    }
}
