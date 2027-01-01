using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Client.Updates;
using IdNet.Client.Web;
using IdNet.Core.Protocol;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>The unattended auto-update path (plan client-auto-update, task 12): with autoUpdate ON and a live offer, the full
/// pipeline runs by itself — download → verify against the offer's hash (from the update source's manifest) → install through the platform seam — logging every
/// step to AppLog; with it OFF nothing moves. A hash mismatch under auto mode lands in Error state + log without touching the
/// tunnel or exiting. The update path writes no reconnect flag at all (plan client-desired-state-reconnect): restart restoration
/// is desired state's job, asserted here on the persisted settings file. Same fixture style as UpdateWebApiTests: seamed
/// LinuxPlatform (throwaway exe, no systemctl probe, recorded restart) + loopback HttpListener.
/// [Collection("engine-shared")]: these tests assert on the process-wide AppLog ring (LogBaseline/NewLogLines diff it),
/// and the lane's level-movers flip the process-wide MinimumLevel to Error mid-run — which drops an Info/Warn line at the
/// ring gate before this class can diff it (issue #628's Hash_Mismatch flake). Serialized with them so the ring this class
/// reads is never gated out from under it (spec #617 split; xUnit allows one collection per class).</summary>
[Collection("engine-shared")]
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
            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), platform, SettingsPath);
            App.Updates.RidProvider = () => "linux-x64"; // deterministic RID on any test host (internal seam)
            App.Updates.TempDirectory = Dir;             // staging + cleanup assertions land in this fixture's dir
        }

        /// <summary>Lands an offer the production way (spec #461): <paramref name="baseUrl"/> stands in for the official feed root (the
        /// internal SourceProvider seam; its manifest, answered through the fetcher seam, lists <see cref="Newer"/> with
        /// <paramref name="sha256"/>, signed with the suite's stand-in release key) and a manual check lands the offer. Returns once it stands.</summary>
        public async Task SeedOfferAsync(string baseUrl, string sha256)
        {
            App.Updates.SourceProvider = () => baseUrl;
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

    /// <summary>Loopback HttpListener standing in for the server's public /downloads endpoint (same fixture as UpdateWebApiTests).</summary>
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

    /// <summary>The client web API over one fixture's app (ephemeral port + per-run token, as in UpdateWebApiTests) — the spec #316
    /// gate cases collide the operator's presses with the unattended run.</summary>
    private sealed class WebSurface : IAsyncDisposable
    {
        private const string Token = "auto-update-path-test-token";
        private readonly ClientWebServer _web;
        private readonly HttpClient _http;

        public WebSurface(DesktopApp app)
        {
            _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, app));
            _web.Start();
            _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        }

        public Task<HttpResponseMessage> PostAsync(string path) => _http.SendAsync(new HttpRequestMessage(HttpMethod.Post, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        });

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _web.DisposeAsync();
        }
    }

    /// <summary>Waits until no pipeline holds the apply gate — the unattended run has finished — and gives it straight back. Turn
    /// auto-update off first: with it on, giving the gate back re-kicks the unattended run by design (spec #316).</summary>
    private static Task WaitForIdlePipelineAsync(UpdateService updates) => ControlClient.WaitUntilAsync(() =>
    {
        if (!updates.TryEnterPipeline())
        {
            return false;
        }

        updates.ExitPipeline();
        return true;
    }, CancellationToken.None, 10_000);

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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Enabled_Offer_Applies_Unattended_To_The_Install_Seam()
    {
        var payload = Payload();
        using var server = new DownloadStub(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        using var fx = new Fixture();
        fx.App.UpdateSettings.SetAutoUpdate(true); // the persisted opt-in — DesktopApp's hook feeds it to UpdateService with no other wiring

        var baseline = LogBaseline();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload)); // …and NOTHING else happens here: no button press, no HTTP call of ours…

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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disabled_Same_Offer_Changes_Nothing()
    {
        var payload = Payload();
        using var server = new DownloadStub(p => p == "/downloads/" + Newer + "/idnet-client-linux-x64" ? (200, payload) : (404, null));
        using var fx = new Fixture(); // autoUpdate never touched → default OFF everywhere

        var baseline = LogBaseline();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload)); // the SAME offer that applied by itself above…
        await Task.Delay(500); // margin beat — …gets a generous quiet window: an unattended run would have started immediately

        Assert.Equal(UpdateService.Status.UpdateAvailable, fx.App.Updates.State); // state stays UpdateAvailable — waiting for the manual button
        Assert.Empty(fx.Restarts);                                                // nothing reached the install seam…
        Assert.Equal(new byte[] { 0 }, File.ReadAllBytes(fx.ExePath));            // …and the installed binary is untouched
        // and no unattended run of THIS offer logged a step — matched on this fixture's own download URL, since the ring buffer also
        // carries parallel classes' update(auto) lines (cf. NewLogLines)
        Assert.DoesNotContain(NewLogLines(baseline), l => l.Contains("update(auto)") && l.Contains(server.BaseUrl));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Hash_Mismatch_Under_Auto_Mode_Errors_Without_Touching_Session_Or_Exiting()
    {
        var payload = Payload(); // served bytes…
        using var server = new DownloadStub(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        using var fx = new Fixture();
        fx.App.UpdateSettings.SetAutoUpdate(true); // auto mode ON — the mismatch must still be a quiet Error, never an exit

        const string bogus = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"; // the manifest promises a different hash (MITM swap / corrupt upload)
        var baseline = LogBaseline();
        await fx.SeedOfferAsync(server.BaseUrl, bogus);

        // Issue #693: the pipeline wait's ceiling now carries the storm's stall class. The unattended run (offer
        // lands → download from the stub → hash → Error) is pure thread-pool work, and #661's gate — two concurrent
        // full-suite runs on one host — held it past the 22 s ceiling #628 set (Beat(1000) + the load floor), green
        // in isolation: the window spans stalled continuations, so the budget carries StallClass with margin
        // (the 20 s of beats + StallClass 26 s + floor 2 s = 48 s) and the cts outlives every wait below it
        // (60 s, under the 120 s hang net). The budget only bounds how long a real regression takes to surface,
        // and the wait stays outcome-based.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await Wait.UntilAsync(() => fx.App.Updates.State == UpdateService.Status.Error, TimingBudget.BeatWithStall(1000), cts.Token); // the unattended run noticed and settled into Error…

        Assert.Contains("mismatch", fx.App.Updates.Error); // …with the actionable reason (expected vs got + manual fallback)
        var lines = NewLogLines(baseline);
        Assert.Contains(lines, l => l.Contains("update(auto)") && l.Contains("download started")); // it really ran unattended up to the download…
        Assert.Contains(lines, l => l.Contains("mismatch"));                                        // …and logged the failure
        Assert.Contains(AppLog.Entries(), e => e.Message.StartsWith("update: ", StringComparison.Ordinal) && e.Message.Contains("mismatch") && e.Level == IdNet.Core.Logging.LogLevel.Error); // a failed run is an error

        Assert.Empty(fx.Restarts);                                     // nothing was installed — the install seam was never reached
        Assert.Equal(new byte[] { 0 }, File.ReadAllBytes(fx.ExePath)); // and the installed binary is untouched
        Assert.NotNull(fx.App.Updates.Update);                         // the offer survives for a retry (next announcement / manual press)

        // Tunnel/session untouched: the pipeline only ever talks to UpdateService + the platform installer — it never calls into the
        // Engine, so there is nothing that could drop a session; and no exit path exists short of InstallSelfUpdateAsync succeeding.
        Assert.Equal(TunnelState.Idle, fx.App.Engine.State); // this fixture has no live session — and reaching this assert at all proves the process did not exit
    }

    // ---- the update path writes no reconnect flag (plan client-desired-state-reconnect) -----------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Auto_Update_On_Never_Lands_A_Manifest_The_Release_Key_Rejects()
    {
        // Spec #210 / #461: a manifest the verification gate rejects can never feed the zero-click path. The feed's manifest is
        // signed — but by another key than the release key — so the check fails closed, the unattended pipeline never starts,
        // the install seam is never called, nothing stages.
        var payload = Payload();
        using var server = new DownloadStub(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        using var fx = new Fixture();
        fx.App.UpdateSettings.SetAutoUpdate(true); // auto ON — a landed offer would apply by itself
        var foreign = UpdateSigning.Sign(TestManifests.Build(Newer, ("linux-x64", "idnet-client-linux-x64", Sha(payload))), Convert.FromHexString(new string('f', 64))).ToJson();
        fx.App.Updates.SourceProvider = () => server.BaseUrl;
        fx.App.Updates.ManifestFetcher = _ => Task.FromResult<string?>(foreign);

        var baseline = LogBaseline();
        await fx.App.Updates.CheckAsync(); // the check runs against the foreign-signed manifest

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ControlClient.WaitUntilAsync(() => fx.App.Updates.State == UpdateService.Status.Error, cts.Token); // Error, not silence

        Assert.Contains("does not verify", fx.App.Updates.Error);              // the rejection names the signature failure
        Assert.Null(fx.App.Updates.Update);                                    // no offer stood a chance to land…
        Assert.Null(fx.App.Updates.StagedFile);                                // …and no artifact was staged
        Assert.Empty(fx.Restarts);                                             // the install seam was never reached
        Assert.Equal(new byte[] { 0 }, File.ReadAllBytes(fx.ExePath));         // the installed binary is untouched
        Assert.DoesNotContain(NewLogLines(baseline), l => l.Contains("update(auto)") && l.Contains(server.BaseUrl)); // no unattended run started for this source at all
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unattended_Apply_Writes_No_Reconnect_Flag()
    {
        var payload = Payload();
        using var server = new DownloadStub(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        using var fx = new Fixture(); // restart recorded with null = ok → the process "would have restarted" here
        fx.App.UpdateSettings.SetAutoUpdate(true);

        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ControlClient.WaitUntilAsync(() => fx.Restarts.Count > 0 || fx.App.Updates.State == UpdateService.Status.Error, cts.Token);
        Assert.Single(fx.Restarts); // the update applied and triggered its restart — the exit path ran

        // The update path must not write ANY reconnect flag (plan client-desired-state-reconnect: restart restoration is
        // connection-state.json's job): the persisted update-settings.json carries ONLY the toggle and the feed-epoch marker
        // (spec #461: no update source is stored any more).
        using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(fx.SettingsPath)))
        {
            Assert.Equal(["autoUpdate", "feedEpoch"], doc.RootElement.EnumerateObject().Select(p => p.Name).Order().ToList());
            Assert.True(doc.RootElement.GetProperty("autoUpdate").GetBoolean());
        }

        Assert.True(new UpdateSettings(fx.SettingsPath).AutoUpdate); // a fresh start reads the persisted toggle — with no leftover reconnect state to consume
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

        svc.SourceProvider = () => server.BaseUrl;
        svc.ManifestFetcher = _ => Task.FromResult<string?>(TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", Sha(payload))));
        await svc.CheckAsync();
        await Task.Delay(300); // margin beat — OFF: the offer just stands — no unattended run started behind anyone's back
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
        Assert.Empty(installs);

        autoOn = true;          // …and flipping it ON (the web toggle) applies the live offer without waiting for a fresh check.
        svc.TryStartAutoApply();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ControlClient.WaitUntilAsync(() => installs.Count > 0, cts.Token);

        Assert.Single(installs);                                              // exactly one unattended run reached the install seam…
        Assert.Equal(payload, File.ReadAllBytes(installs[0]));                // …with a hash-verified staged artifact…
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);        // …and no error anywhere on the way.

        Directory.Delete(svc.TempDirectory!, true);
    }

    // ---- spec #237 S1: the unattended run installs what a Download press already staged — no second fetch --------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Auto_On_With_A_Staged_Artifact_Installs_It_Without_A_Second_Fetch()
    {
        var payload = Payload();
        var hits = 0;
        using var server = new DownloadStub(p =>
        {
            Interlocked.Increment(ref hits);
            return p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null);
        });
        using var fx = new Fixture();
        var baseline = LogBaseline();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload)); // auto OFF: the offer just stands — the guarantee of the preceding test…

        var staged = await fx.App.Updates.DownloadAsync();     // …until the operator presses Download (the fetch half of spec #237 S1)…
        Assert.NotNull(staged);
        Assert.Equal(1, Volatile.Read(ref hits));
        Assert.Empty(fx.Restarts);                             // a download alone installs nothing

        fx.App.UpdateSettings.SetAutoUpdate(true);             // …then auto-update flips ON over the standing offer…
        fx.App.Updates.TryStartAutoApply();                    // …(the POST /settings route's exact follow-up)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ControlClient.WaitUntilAsync(() => fx.Restarts.Count > 0, cts.Token);

        Assert.Single(fx.Restarts);                            // …one unattended run…
        Assert.Equal(payload, File.ReadAllBytes(fx.ExePath));  // …installed the ALREADY-STAGED artifact through the platform seam…
        Assert.Equal(1, Volatile.Read(ref hits));              // …without touching the origin again (spec #237 S1)…
        Assert.Equal(UpdateService.Status.UpdateAvailable, fx.App.Updates.State); // …and no error anywhere on the way

        var lines = NewLogLines(baseline);
        Assert.Contains(lines, l => l.Contains("already-downloaded")); // the log names which half ran: install, not download
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Auto_On_With_A_Staged_Artifact_Gone_From_Disk_Refetches_And_Installs_The_Fresh_File()
    {
        var payload = Payload();
        var hits = 0;
        using var server = new DownloadStub(p =>
        {
            Interlocked.Increment(ref hits);
            return p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null);
        });
        using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload)); // auto OFF: the offer just stands…

        var staged = await fx.App.Updates.DownloadAsync();     // …the operator presses Download…
        Assert.NotNull(staged);
        Assert.Equal(1, Volatile.Read(ref hits));
        File.Delete(staged);                                   // …and the staged file vanishes from disk (temp cleaner, operator)
        Assert.Equal(staged, fx.App.Updates.StagedFile);       // the service still names it as staged

        var installs = new List<(string Path, byte[] Bytes)>();
        var installed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.App.Updates.Installer = path =>
        {
            lock (installs) { installs.Add((path, File.ReadAllBytes(path))); }
            installed.TrySetResult();
            return Task.FromResult<string?>(null);
        };

        fx.App.UpdateSettings.SetAutoUpdate(true);             // auto-update flips ON over the standing offer…
        fx.App.Updates.TryStartAutoApply();                    // …(the POST /settings route's exact follow-up)
        await installed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        fx.App.UpdateSettings.SetAutoUpdate(false);
        await WaitForIdlePipelineAsync(fx.App.Updates);

        var install = Assert.Single(installs);                 // spec #316: one unattended run…
        Assert.NotEqual(staged, install.Path);                 // …installed a freshly downloaded file, not the vanished path…
        Assert.Equal(payload, install.Bytes);
        Assert.Equal(2, Volatile.Read(ref hits));              // …after exactly one more fetch…
        Assert.Null(fx.App.Updates.Error);                     // …with no Error on the way
        Assert.Equal(UpdateService.Status.UpdateAvailable, fx.App.Updates.State);
    }

    // ---- spec #316: one apply gate — a press and the unattended run never overlap ------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Run_Press_During_An_Unattended_Install_Is_A_Conflict_And_Installs_Nothing()
    {
        var payload = Payload();
        using var server = new DownloadStub(p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        using var fx = new Fixture();
        await using var web = new WebSurface(fx.App);

        var installs = new List<string>();
        var installing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.App.Updates.Installer = async staged =>
        {
            lock (installs) { installs.Add(staged); }
            installing.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30)); // the platform install is in flight until the test lets go
            return null;
        };

        fx.App.UpdateSettings.SetAutoUpdate(true);
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload));     // the landing starts the unattended run…
        await installing.Task.WaitAsync(TimeSpan.FromSeconds(30)); // …which is now inside the installer

        var res = await web.PostAsync("/api/update/run"); // the operator presses Install at that moment
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            Assert.Equal("an update is already being applied — wait for it to finish", doc.RootElement.GetProperty("error").GetString());
        }

        release.SetResult();
        fx.App.UpdateSettings.SetAutoUpdate(false);
        await WaitForIdlePipelineAsync(fx.App.Updates); // the unattended run finished…

        Assert.Single(installs);   // …and it was the only install: the press never reached an installer
        Assert.Empty(fx.Restarts); // (the press's platform path was never entered)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unattended_Run_Waits_For_A_Download_Press_Then_Installs_What_It_Staged()
    {
        var payload = Payload();
        var hits = 0;
        var serving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseBody = new ManualResetEventSlim(false);
        using var server = new DownloadStub(p =>
        {
            if (p != $"/downloads/{Newer}/idnet-client-linux-x64")
            {
                return (404, null);
            }

            Interlocked.Increment(ref hits);
            serving.TrySetResult();
            releaseBody.Wait(TimeSpan.FromSeconds(30)); // the press's body is held until the test lets go (this stub's handler is synchronous)
            return (200, payload);
        });
        using var fx = new Fixture();
        await using var web = new WebSurface(fx.App);

        var installs = new List<string>();
        var installed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.App.Updates.Installer = staged =>
        {
            lock (installs) { installs.Add(staged); }
            installed.TrySetResult();
            return Task.FromResult<string?>(null);
        };

        var baseline = LogBaseline();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload)); // auto OFF while the offer lands — it just stands

        var press = web.PostAsync("/api/update/download");     // the operator presses Download: the press holds the apply gate…
        await serving.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // …and only THEN does auto-update turn on (issue #628): the app's start-of-life check loop lands the offer
        // through the fixture's seam whenever the thread pool gets to it — under a loaded run that landing can arrive
        // after SeedOffer and kick the unattended pipeline while the gate still stands free. With auto OFF until the
        // press holds the gate, every such stray landing is turned away (OFF → no kick; ON → the press's gate), and
        // the check below stays the landing whose turned-away kick this test is about.
        fx.App.UpdateSettings.SetAutoUpdate(true);
        var check = await web.PostAsync("/api/update/check");  // …when the offer lands again with auto-update on — the gate turns its kick away…
        Assert.Equal(HttpStatusCode.OK, check.StatusCode);

        Assert.Empty(installs);                                // no second pipeline while the press runs: nothing installed…
        Assert.Equal(1, Volatile.Read(ref hits));              // …nothing else fetched…
        Assert.DoesNotContain(NewLogLines(baseline), l => l.Contains("update(auto)") && l.Contains(server.BaseUrl)); // …and no unattended run began

        releaseBody.Set();
        var res = await press;
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);          // the press staged its file and released the gate…
        await installed.Task.WaitAsync(TimeSpan.FromSeconds(30)); // …and the unattended run followed it
        fx.App.UpdateSettings.SetAutoUpdate(false);
        await WaitForIdlePipelineAsync(fx.App.Updates);

        var staged = Assert.Single(Directory.GetFiles(fx.Dir, "idnet-update-*"));
        Assert.Equal(staged, Assert.Single(installs));         // one run, installing the very file the press staged…
        Assert.Equal(payload, File.ReadAllBytes(staged));
        Assert.Equal(1, Volatile.Read(ref hits));              // …without a second fetch
        Assert.Contains(NewLogLines(baseline), l => l.Contains("already-downloaded") && l.Contains(staged));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unattended_Run_Whose_Download_Is_Discarded_For_A_Newer_Offer_Follows_Up_And_Installs_It()
    {
        const string v1 = "2099.01.01.000000"; // the offer the unattended run starts downloading…
        var payload1 = Payload();
        var payload2 = Payload();              // …and the newer one (Newer) that lands while v1's body is held
        var hits1 = 0;
        var hits2 = 0;
        var serving1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseBody = new ManualResetEventSlim(false);
        using var server = new DownloadStub(p =>
        {
            if (p == $"/downloads/{v1}/idnet-client-linux-x64")
            {
                Interlocked.Increment(ref hits1);
                serving1.TrySetResult();
                releaseBody.Wait(TimeSpan.FromSeconds(30)); // v1's body is held until the test lets go (this stub's handler is synchronous)
                return (200, payload1);
            }

            if (p == $"/downloads/{Newer}/idnet-client-linux-x64")
            {
                Interlocked.Increment(ref hits2);
                return (200, payload2);
            }

            return (404, null);
        });

        var installs = new List<(string Path, byte[] Bytes)>();
        var installed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var svc = new UpdateService("2026.01.01.000000") { RidProvider = () => "linux-x64", TempDirectory = Directory.CreateTempSubdirectory("idnet-autopath-svc").FullName };
        svc.AutoUpdateEnabled = () => true; // auto-update on throughout
        svc.Installer = staged =>
        {
            lock (installs) { installs.Add((staged, File.ReadAllBytes(staged))); }
            installed.TrySetResult();
            return Task.FromResult<string?>(null);
        };

        var manifest = TestManifests.SignedJson(v1, ("linux-x64", "idnet-client-linux-x64", Sha(payload1)));
        svc.SourceProvider = () => server.BaseUrl;
        svc.ManifestFetcher = _ => Task.FromResult<string?>(Volatile.Read(ref manifest));

        await svc.CheckAsync();                                   // v1 lands → the unattended run starts downloading it…
        await serving1.Task.WaitAsync(TimeSpan.FromSeconds(10));  // …and is now inside v1's held body

        Volatile.Write(ref manifest, TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", Sha(payload2))));
        await svc.CheckAsync();                                   // v2 lands mid-download — its own unattended run is turned away (one run at a time)
        Assert.Equal(Newer, svc.Update?.Version);
        Assert.Empty(installs);

        releaseBody.Set();                                        // v1 finishes: verified, but its offer was replaced → discarded…
        await installed.Task.WaitAsync(TimeSpan.FromSeconds(30)); // …and the unattended run follows up with v2 instead of waiting for the next check
        svc.AutoUpdateEnabled = () => false;
        await WaitForIdlePipelineAsync(svc);

        var install = Assert.Single(installs);                    // one install…
        Assert.Equal(payload2, install.Bytes);                    // …of the v2 file, never v1's
        Assert.Equal(1, Volatile.Read(ref hits1));
        Assert.Equal(1, Volatile.Read(ref hits2));
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // no error anywhere on the way

        Directory.Delete(svc.TempDirectory!, true);
    }
}
