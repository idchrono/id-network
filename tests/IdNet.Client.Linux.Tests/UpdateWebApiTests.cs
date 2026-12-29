using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Updates;
using IdNet.Client.Web;
using IdNet.Client.Web.Api;
using IdNet.Core.Protocol;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>The /api/update surface (plan client-auto-update) over real HTTP, following the DesktopWebApiTests pattern:
/// ephemeral port + per-run token. Each test gets its own DesktopApp whose UpdateService is seeded directly and whose
/// platform is a LinuxPlatform with task 09's documented seams — ExecutablePathProvider aims self-replace at a throwaway
/// copy, UnitActiveProbe answers without systemctl, RestartRunner records the plan instead of restarting anything — so CI
/// never replaces a real binary or restarts. The download runs against a loopback HttpListener standing in for the
/// server's public /downloads endpoint.</summary>
public class UpdateWebApiTests
{
    private const string Token = "update-web-test-token";
    private const string Newer = "2099.12.31.235959"; // strictly newer than any real stamp and the dev fallback (AppVersion.Compare)

    private static byte[] Payload() => Encoding.UTF8.GetBytes("idnet-client-artifact-" + Guid.NewGuid().ToString("N"));
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // ---- fixture: one DesktopApp (seamed platform) + web server per test, so update state never leaks between tests -----

    private sealed class Fixture : IAsyncDisposable
    {
        public readonly string Dir;
        public readonly string ExePath;                    // the fake installed binary ExecutablePathProvider aims at
        public readonly string UpdateSettingsPath;         // isolated update-settings.json — POST /api/update/settings writes here, never into ~/.config
        public readonly List<SelfRestart> Restarts = [];   // captured by the RestartRunner seam — nothing is ever restarted in CI
        public Func<SelfRestart, string?>? RestartHook;    // per-test hook into the install seam — a blocking hook pins an "install in flight" so the shared apply gate can be collided with (spec #237 S1, #316)
        public readonly DesktopApp App;
        private readonly ClientWebServer _web;
        public readonly HttpClient Http;

        public Fixture()
        {
            Dir = Directory.CreateTempSubdirectory("idnet-update-web-").FullName;
            ExePath = Path.Combine(Dir, "idnet-client-linux"); // a fake installed binary — the install seam writes here instead of the real one
            File.WriteAllBytes(ExePath, new byte[] { 0 });

            var platform = new LinuxPlatform
            {
                ExecutablePathProvider = () => ExePath,                       // task-09 seam: self-replace targets the throwaway copy…
                UnitActiveProbe = _ => false,                                 // …no systemctl probe runs in CI…
                RestartRunner = p => { Restarts.Add(p); return RestartHook?.Invoke(p); }, // …and the restart is recorded, never executed (a hook may hold the seam to model an in-flight install)
            };

            UpdateSettingsPath = Path.Combine(Dir, "update-settings.json");
            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), platform, UpdateSettingsPath);
            App.Updates.RidProvider = () => "linux-x64"; // deterministic RID on any test host (internal seam)
            App.Updates.TempDirectory = Dir;             // staging + cleanup assertions land in this fixture's dir

            _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, App));
            _web.Start();
            Http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) }; // a run includes the loopback download
        }

        /// <summary>Lands an offer the production way (spec #461): <paramref name="baseUrl"/> stands in for the official feed root (its
        /// manifest, answered through the fetcher seam, lists <see cref="Newer"/> with <paramref name="sha256"/>, signed with the suite's
        /// stand-in release key) and a check lands the offer. Returns once it stands.</summary>
        public async Task SeedOfferAsync(string baseUrl, string sha256)
        {
            App.Updates.SourceProvider = () => baseUrl; // spec #461: a loopback stand-in for the official feed root (internal seam)
            App.Updates.ManifestFetcher = url => Task.FromResult<string?>(url == baseUrl + "manifest.json"
                ? TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", sha256)) : null);
            await App.Updates.CheckAsync(); // direct: the app's own start-of-life check of the real root may still be in flight (its result is dropped — the source moved)
            await ControlClient.WaitUntilAsync(() => App.Updates.Update is not null, CancellationToken.None, 10_000);
        }

        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path) => Http.SendAsync(new HttpRequestMessage(method, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        });

        /// <summary>A JSON-body POST with the Bearer token (the settings endpoint's shape).</summary>
        public Task<HttpResponseMessage> PostJsonAsync(string path, string jsonBody) => Http.SendAsync(new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        });

        /// <summary>The same request without the Bearer token — every endpoint must answer 401.</summary>
        public Task<HttpResponseMessage> UnauthAsync(string path) => Http.SendAsync(new HttpRequestMessage(HttpMethod.Get, path));

        public async Task<JsonElement> GetUpdateAsync()
        {
            var res = await SendAsync(HttpMethod.Get, "/api/update");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await _web.DisposeAsync();
            App.Dispose(); // stops the settings-file watchers
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    /// <summary>Loopback HttpListener standing in for the server's public /downloads endpoint; the handler is async so a
    /// test can hold one response open (the concurrent-run 409 needs an actually-running pipeline to collide with).</summary>
    private sealed class DownloadStub : IDisposable
    {
        private readonly HttpListener _listener;

        /// <summary>The announcement-shaped root: http://127.0.0.1:&lt;port&gt;/downloads/.</summary>
        public string BaseUrl { get; }

        public DownloadStub(Func<string, Task<(int Status, byte[]? Body)>> handler)
        {
            // Reserve an OS-assigned ephemeral port and bind the listener — retrying while a PARALLEL test's
            // reservation wins the port in the gap between this reservation's release and the bind (the
            // "Address already in use" HttpListenerException the suite's loaded runs reported, issue #628). Each
            // attempt reserves a fresh port; the bound keeps a genuinely exhausted range from looping forever.
            HttpListener listener;
            for (var attempt = 0; ; attempt++)
            {
                var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); // ephemeral port reservation (same trick as DesktopWebApiTests.FreePort)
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
                    var (status, body) = await handler(ctx.Request.Url!.AbsolutePath);
                    ctx.Response.StatusCode = status; // before any write — the header is gone once bytes are on the wire
                    if (body is not null && status == 200)
                    {
                        await ctx.Response.OutputStream.WriteAsync(body);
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

    // ---- GET /api/update ------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_Update_Defaults_To_Up_To_Date_And_Requires_A_Token()
    {
        await using var fx = new Fixture();
        var root = await fx.GetUpdateAsync();
        Assert.Equal("up-to-date", root.GetProperty("state").GetString());
        Assert.False(string.IsNullOrEmpty(root.GetProperty("currentVersion").GetString())); // this build's stamp, whatever it is
        Assert.False(root.TryGetProperty("latestVersion", out _)); // null properties are omitted (the WhenWritingNull contract)
        Assert.False(root.TryGetProperty("version", out _));
        Assert.False(root.TryGetProperty("url", out _));
        Assert.False(root.TryGetProperty("error", out _));
        Assert.False(root.TryGetProperty("sources", out _));        // the list projection is gone (plan #53)…
        Assert.False(root.TryGetProperty("selectedSource", out _));
        Assert.Equal(UpdateFeeds.OfficialRoot, root.GetProperty("source").GetString()); // spec #461: a fresh install's one source is the official feed…
        Assert.False(root.TryGetProperty("sourceInsecure", out _));                      // …and the http-insecure badge field is gone
        Assert.False(root.GetProperty("staged").GetBoolean());     // spec #237 S1: the two-step flags ALWAYS ride — idle reads as neither
        Assert.False(root.GetProperty("downloading").GetBoolean());
        Assert.False(root.TryGetProperty("stagedBytes", out _));   // the byte fields ride only while their phase does
        Assert.False(root.TryGetProperty("downloadedBytes", out _));

        var res = await fx.UnauthAsync("/api/update"); // and the run endpoint shares the gate
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("unauthorized", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_Update_Reflects_The_Update_Sources_Offer_Without_Fetching()
    {
        var payload = Payload();
        var hits = 0;
        using var server = new DownloadStub(async p => { Interlocked.Increment(ref hits); return p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null); });
        await using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload)); // the origin is reachable — and landing the offer alone must never touch it

        var root = await fx.GetUpdateAsync();
        Assert.Equal("update-available", root.GetProperty("state").GetString());
        Assert.Equal(Newer, root.GetProperty("version").GetString());
        Assert.Equal(Newer, root.GetProperty("latestVersion").GetString());
        Assert.Equal($"{server.BaseUrl}{Newer}/idnet-client-linux-x64", root.GetProperty("url").GetString()); // the manifest's file name appended to the source root + stamp dir
        Assert.Equal(UpdateFeeds.OfficialRoot, root.GetProperty("source").GetString()); // the snapshot names the official feed whatever the seam points at (spec #461)
        Assert.False(root.TryGetProperty("sourceInsecure", out _));
        Assert.False(root.TryGetProperty("sources", out _));
        Assert.False(root.TryGetProperty("selectedSource", out _)); // the list keys are gone
        Assert.False(root.GetProperty("staged").GetBoolean());     // spec #237 S1: an offer with nothing fetched yet is neither staged nor downloading…
        Assert.False(root.GetProperty("downloading").GetBoolean());
        Assert.Empty(Directory.GetFiles(fx.Dir, "idnet-update-*")); // …and nothing was written to the temp dir (auto-update OFF downloads on press only)
        Assert.Equal(0, Volatile.Read(ref hits));                  // …not one byte fetched by the manifest check (spec #237 S1 AC)

        // without a token even the triggers are closed — the new download route included
        var unauth = await fx.Http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/update/download"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        unauth = await fx.Http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/update/run"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
    }

    // ---- spec #301: the last check's outcome rides the snapshot (additive wire shape) -------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_Update_Omits_LastCheck_Until_One_Runs_Then_Carries_The_Unreachable_Outcome()
    {
        await using var fx = new Fixture();
        // The trigger loop runs a start-of-life check in the constructor; wait for it, then reset the service: a reset clears
        // the recorded outcome, so this is deterministically the "no check recorded" state the key must omit.
        await ControlClient.WaitUntilAsync(() => fx.App.Updates.LastCheck is not null, CancellationToken.None, 10_000);
        fx.App.Updates.Reset();

        var root = await fx.GetUpdateAsync();
        Assert.False(root.TryGetProperty("lastCheck", out _)); // spec #301: no recorded outcome → no key (not a JSON null)
        using (var sse = JsonDocument.Parse(EventStreams.UpdateJson(fx.App)))
        {
            Assert.False(sse.RootElement.TryGetProperty("lastCheck", out _)); // …the SSE "update" frame says the same…
            Assert.Equal(root.GetRawText(), sse.RootElement.GetRawText());   // …because it IS the GET snapshot
        }

        fx.App.Updates.ManifestFetcher = _ => Task.FromResult<string?>(null); // the source answers nothing — no real network
        await fx.App.Updates.CheckAsync();                                   // a fresh check of the (stand-in) feed records the outcome
        await ControlClient.WaitUntilAsync(() => fx.App.Updates.LastCheck?.Outcome == UpdateService.OutcomeUnreachable,
            CancellationToken.None, 10_000);

        var checkedRes = await fx.SendAsync(HttpMethod.Post, "/api/update/check"); // "check now" answers the same snapshot
        Assert.Equal(HttpStatusCode.OK, checkedRes.StatusCode);
        using (var doc = JsonDocument.Parse(await checkedRes.Content.ReadAsStringAsync()))
        {
            var body = doc.RootElement;
            var lastCheck = body.GetProperty("lastCheck"); // spec #301: a failed check is VISIBLE — no silent "up-to-date"
            Assert.True(DateTimeOffset.TryParse(lastCheck.GetProperty("atUtc").GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out _));                                // when it ran
            Assert.Equal("unreachable", lastCheck.GetProperty("outcome").GetString()); // which arm it ended in
            Assert.False(string.IsNullOrWhiteSpace(lastCheck.GetProperty("detail").GetString())); // …and why the fetch got nothing
            Assert.Equal("up-to-date", body.GetProperty("state").GetString()); // the silence contract stands: never Error state
        }

        root = await fx.GetUpdateAsync(); // GET mirrors the recorded outcome…
        var recorded = root.GetProperty("lastCheck");
        Assert.Equal("unreachable", recorded.GetProperty("outcome").GetString());
        Assert.False(string.IsNullOrWhiteSpace(recorded.GetProperty("detail").GetString()));
        using (var sse = JsonDocument.Parse(EventStreams.UpdateJson(fx.App)))
        {
            Assert.Equal(root.GetRawText(), sse.RootElement.GetRawText()); // …and the SSE frame still matches it verbatim
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Check_With_An_Invalid_Pinned_Key_Lands_A_Visible_Rejection()
    {
        // #429: an invalid release key (valid hex, NOT a valid Ed25519 point) must reject a correctly signed
        // manifest VISIBLY. Before the fix the check threw out of UpdateSigning.TryVerify, DesktopApp caught it
        // at Debug level with no RecordCheck, and "check now" answered the stale snapshot instead of the
        // documented rejection — the card never learned the pin was broken.
        await using var fx = new Fixture();
        // The start-of-life check of the guarded real root settles first (its result is recorded; the press below drives its own).
        await ControlClient.WaitUntilAsync(() => fx.App.Updates.LastCheck is not null, CancellationToken.None, 10_000);
        fx.App.Updates.ReleaseKeyProvider = () => new string('f', 64); // ff…ff — decodes to 32 bytes, is not an Ed25519 point
        fx.App.Updates.SourceProvider = () => "https://dl.example.test/downloads/";
        fx.App.Updates.ManifestFetcher = _ => Task.FromResult<string?>(TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", "aa")));
        await fx.App.Updates.CheckAsync(); // the service-level rejection stands before the endpoint is pressed (settle → drive → press)

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/check"); // "check now" — the trigger answers the snapshot, whatever a check stands
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            var body = doc.RootElement;
            Assert.Equal("error", body.GetProperty("state").GetString()); // the rejection is VISIBLE — not a stale "up-to-date"…
            Assert.Contains("does not verify", body.GetProperty("error").GetString(), StringComparison.Ordinal); // …naming the signature failure…
            Assert.Equal("rejected", body.GetProperty("lastCheck").GetProperty("outcome").GetString()); // …with the recorded outcome behind it
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_Update_Strips_Credentials_Out_Of_A_Failed_Fetch_Detail()
    {
        await using var fx = new Fixture();
        // The start-of-life check runs first — the throwing check below must be the one whose outcome is recorded.
        await ControlClient.WaitUntilAsync(() => fx.App.Updates.LastCheck is not null, CancellationToken.None, 10_000);
        fx.App.Updates.ManifestFetcher = _ => throw new HttpRequestException(
            "cannot connect to https://alice:secret@example.com/downloads/manifest.json"); // a source root that carries userinfo in the failure message
        fx.App.Updates.SourceProvider = () => "https://example.com/downloads/";         // the feed root the failure names
        await fx.App.Updates.CheckAsync();
        await ControlClient.WaitUntilAsync(() => fx.App.Updates.LastCheck?.Outcome == UpdateService.OutcomeUnreachable,
            CancellationToken.None, 10_000);

        var root = await fx.GetUpdateAsync();
        var detail = root.GetProperty("lastCheck").GetProperty("detail").GetString()!;
        Assert.Contains("https://example.com/downloads/", detail); // spec #301: the failing URL survives…
        Assert.DoesNotContain("alice", detail);                    // …but its userinfo never rides the snapshot (or the SSE frame behind it)
        Assert.DoesNotContain("secret", detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Run_Without_An_Offer_Is_A_Conflict_And_Leaves_State_Clean()
    {
        await using var fx = new Fixture(); // nothing announced — the install-only press has nothing to apply (spec #237 S1)
        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/run");
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("no downloaded update — press Download first", await res.Content.ReadAsStringAsync());

        var root = await fx.GetUpdateAsync(); // the refused press did not pollute the state machine with an Error
        Assert.Equal("up-to-date", root.GetProperty("state").GetString());
    }

    // ---- POST /api/update/download — the fetch half of the two-step flow (spec #237 S1) ------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Download_Stages_Exactly_One_Verified_File_And_Reports_Its_Size()
    {
        var payload = Payload();
        using var server = new DownloadStub(async p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        await using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload));

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/download");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("staged").GetBoolean());          // the snapshot rides the answer verbatim — staged flips…
            Assert.Equal(payload.LongLength, root.GetProperty("stagedBytes").GetInt64()); // …and names the artifact's size
            Assert.False(root.GetProperty("downloading").GetBoolean());    // the fetch is over — only the install half is left
            Assert.Equal("update-available", root.GetProperty("state").GetString());
        }

        var file = Assert.Single(Directory.GetFiles(fx.Dir, "idnet-update-*")); // exactly one artifact in the effective temp dir…
        Assert.StartsWith($"idnet-update-{Newer}-", Path.GetFileName(file));     // …under the pinned name shape…
        Assert.Equal(payload, File.ReadAllBytes(file));                          // …whose bytes are exactly what was served (hash-verified before it was kept)
        Assert.Equal(payload.LongLength, new FileInfo(file).Length);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Download_Again_While_Staged_Reuses_The_Artifact_Without_A_Second_Fetch()
    {
        var payload = Payload();
        var hits = 0;
        using var server = new DownloadStub(async p => { Interlocked.Increment(ref hits); return p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null); });
        await using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload));

        var first = await fx.SendAsync(HttpMethod.Post, "/api/update/download");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(1, Volatile.Read(ref hits));

        var second = await fx.SendAsync(HttpMethod.Post, "/api/update/download"); // a repeat press…
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using (var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("staged").GetBoolean()); // …answers from the staged artifact…
        }

        Assert.Equal(1, Volatile.Read(ref hits)); // …the origin saw exactly one request (spec #237 S1)
        Assert.Single(Directory.GetFiles(fx.Dir, "idnet-update-*"));          // …and still exactly one artifact stands on disk
    }

    // ---- POST /api/update/run — the install half, against a local HttpListener ---------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Run_After_A_Download_Installs_The_Staged_Artifact_Up_To_The_Restart_Seam()
    {
        var payload = Payload();
        using var server = new DownloadStub(async p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        await using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload)); // the ANNOUNCEMENT hash matches what is served

        var stagedRes = await fx.SendAsync(HttpMethod.Post, "/api/update/download"); // the Download press first…
        Assert.Equal(HttpStatusCode.OK, stagedRes.StatusCode);

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/run"); // …then Install applies what stands on disk — no second fetch
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean()); // the install ran: staged path → platform seam → restart plan
        }

        Assert.Equal(payload, File.ReadAllBytes(fx.ExePath)); // the verified artifact is now the (fake) installed binary…
        var restart = Assert.Single(fx.Restarts);             // …and exactly one restart was PLANNED through the seam — CI never restarted anything
        Assert.False(restart.ViaService);                     // UnitActiveProbe said no unit → re-exec branch with this process's own args
        Assert.Equal(SelfInstall.OwnArguments(), restart.Args);

        var root = await fx.GetUpdateAsync(); // after a successful install the offer stands (the new binary takes over)…
        Assert.Equal("update-available", root.GetProperty("state").GetString());
        Assert.False(root.GetProperty("staged").GetBoolean()); // …but the consumed artifact no longer reports as staged (spec #237 S1)
        Assert.False(root.TryGetProperty("stagedBytes", out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Run_Before_Anything_Is_Downloaded_Is_A_Conflict_And_Never_Calls_The_Installer()
    {
        var payload = Payload();
        using var server = new DownloadStub(async p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        await using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload)); // a standing offer, but the Download press was skipped

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/run");
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("no downloaded update — press Download first", await res.Content.ReadAsStringAsync()); // the two-step wording (spec #237 S1)…
        Assert.Empty(Directory.GetFiles(fx.Dir, "idnet-update-*"));                                              // …and the refused press fetched nothing
        Assert.Empty(fx.Restarts);                                                                                // the installer seam was never reached
        Assert.Equal(new byte[] { 0 }, File.ReadAllBytes(fx.ExePath));

        var root = await fx.GetUpdateAsync(); // the state machine stays clean — an early press is not an Error
        Assert.Equal("update-available", root.GetProperty("state").GetString());
        Assert.False(root.GetProperty("staged").GetBoolean());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Run_When_The_Staged_File_Was_Removed_Is_A_Conflict()
    {
        var payload = Payload();
        using var server = new DownloadStub(async p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        await using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload));

        var stagedRes = await fx.SendAsync(HttpMethod.Post, "/api/update/download");
        Assert.Equal(HttpStatusCode.OK, stagedRes.StatusCode);
        File.Delete(Assert.Single(Directory.GetFiles(fx.Dir, "idnet-update-*"))); // something (a cleaner, an operator) removed the artifact underneath us

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/run");
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("the downloaded update is gone — download it again", await res.Content.ReadAsStringAsync()); // actionable: re-download (spec #237 S1)
        Assert.Empty(fx.Restarts); // nothing was installed

        var root = await fx.GetUpdateAsync(); // the snapshot still reports the (now vanished) staged flag — derived from StagedFile, honest about what a run would answer
        Assert.True(root.GetProperty("staged").GetBoolean());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Run_While_A_Download_Is_In_Flight_Gets_An_In_Progress_Conflict()
    {
        var payload = Payload();
        var serving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);   // signals: the download reached the origin…
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);    // …and holds it there until the test lets go
        using var server = new DownloadStub(async p =>
        {
            if (p != $"/downloads/{Newer}/idnet-client-linux-x64")
            {
                return (404, null);
            }

            serving.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15)); // stall mid-download so the Install press collides with a genuinely running pipeline
            return (200, payload);
        });

        await using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload));

        var first = fx.SendAsync(HttpMethod.Post, "/api/update/download"); // the Download press: in flight inside the fetch…
        await serving.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = await fx.SendAsync(HttpMethod.Post, "/api/update/run"); // …so an early Install press gets the clear in-progress answer immediately (spec #316: UpdateService's apply gate covers both routes)
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("already being applied", await second.Content.ReadAsStringAsync());

        release.SetResult(); // let the download finish — it completes normally and frees the gate for the install press
        var firstRes = await first;
        Assert.Equal(HttpStatusCode.OK, firstRes.StatusCode);
        using (var doc = JsonDocument.Parse(await firstRes.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("staged").GetBoolean()); // and the artifact stands staged for the retry
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Download_While_An_Install_Is_In_Flight_Gets_An_In_Progress_Conflict()
    {
        var payload = Payload();
        using var server = new DownloadStub(async p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        await using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload));
        var stagedRes = await fx.SendAsync(HttpMethod.Post, "/api/update/download"); // stage first — this test is about the INSTALL being the running pipeline
        Assert.Equal(HttpStatusCode.OK, stagedRes.StatusCode);

        var enterInstall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); // signals the seam was reached…
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);      // …and holds it until the test lets go
        fx.RestartHook = _ =>
        {
            enterInstall.TrySetResult();
            release.Task.Wait(TimeSpan.FromSeconds(15)); // model the platform install/restart being in flight — the route never returned yet
            return null;
        };

        var run = fx.SendAsync(HttpMethod.Post, "/api/update/run");
        await enterInstall.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the install is mid-flight…

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/download"); // spec #237 S1 + #316: the shared apply gate answers the Download press with the in-progress 409
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("already being applied", await res.Content.ReadAsStringAsync());

        release.SetResult(); // let the install finish — it completes normally and frees the gate
        var runRes = await run;
        Assert.Equal(HttpStatusCode.OK, runRes.StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Run_After_A_Recheck_Of_The_Same_Offer_Installs_The_Downloaded_Artifact()
    {
        // Spec #316: every reconnect / 6-hourly / "check now" check re-lands the offer — the same artifact must not lose the file the
        // operator downloaded, or Install answers "press Download first" right after a Download.
        var payload = Payload();
        var hits = 0;
        using var server = new DownloadStub(async p => { Interlocked.Increment(ref hits); return p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null); });
        await using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload));

        var stagedRes = await fx.SendAsync(HttpMethod.Post, "/api/update/download"); // the Download press…
        Assert.Equal(HttpStatusCode.OK, stagedRes.StatusCode);
        var downloaded = Assert.Single(Directory.GetFiles(fx.Dir, "idnet-update-*"));

        var seeded = fx.App.Updates.ManifestFetcher!;
        var checks = 0;
        fx.App.Updates.ManifestFetcher = url => { Interlocked.Increment(ref checks); return seeded(url); }; // the SAME manifest, counted
        var checkRes = await fx.SendAsync(HttpMethod.Post, "/api/update/check"); // …then a re-check lands the unchanged offer again…
        Assert.Equal(HttpStatusCode.OK, checkRes.StatusCode);
        Assert.Equal(1, Volatile.Read(ref checks)); // (it really ran — not skipped behind another check)
        using (var doc = JsonDocument.Parse(await checkRes.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("staged").GetBoolean()); // …and the card still offers Install
        }

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/run"); // …which installs the file the press downloaded
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        Assert.Single(fx.Restarts);                           // one install through the platform seam…
        Assert.Equal(payload, File.ReadAllBytes(fx.ExePath)); // …of the downloaded bytes…
        Assert.False(File.Exists(downloaded));                // …consumed from the path the press staged (the install deletes it on success)…
        Assert.Equal(1, Volatile.Read(ref hits));             // …with no second fetch
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Download_Whose_Offer_Was_Reset_Mid_Flight_Is_A_Conflict_And_Stages_Nothing()
    {
        // Spec #316: the update source changed (Reset) while the artifact streamed — the verified file belongs to no offer any more.
        var payload = Payload();
        var serving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new DownloadStub(async p =>
        {
            if (p != $"/downloads/{Newer}/idnet-client-linux-x64")
            {
                return (404, null);
            }

            serving.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15)); // hold the body until the reset happened
            return (200, payload);
        });
        await using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload));

        var press = fx.SendAsync(HttpMethod.Post, "/api/update/download");
        await serving.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the download is in flight…
        fx.App.Updates.Reset();                                  // …when the source changes underneath it
        release.SetResult();

        var res = await press;
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            Assert.Equal("the update offer was withdrawn or replaced during the download — nothing was staged", doc.RootElement.GetProperty("error").GetString());
        }

        var root = await fx.GetUpdateAsync(); // the state is what the reset left — no offer, no error, nothing staged
        Assert.Equal("up-to-date", root.GetProperty("state").GetString());
        Assert.False(root.TryGetProperty("error", out _));
        Assert.False(root.GetProperty("staged").GetBoolean());
        Assert.False(root.GetProperty("downloading").GetBoolean());
        Assert.Empty(Directory.GetFiles(fx.Dir, "idnet-update-*")); // and the discarded file is gone from disk
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Download_Wrong_Hash_Surfaces_The_Error_And_State_Becomes_Error()
    {
        var payload = Payload(); // served bytes…
        using var server = new DownloadStub(async p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        await using var fx = new Fixture();
        const string bogus = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"; // …but the announcement promises a different hash (MITM swap / corrupt upload)
        await fx.SeedOfferAsync(server.BaseUrl, bogus);

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/download");
        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode); // upstream fetch/verification failure — the fetch half's own answer
        var bodyText = await res.Content.ReadAsStringAsync();
        Assert.Contains("mismatch", bodyText); // the actionable message verbatim from UpdateService (expected vs got + manual fallback)

        var root = await fx.GetUpdateAsync(); // and GET now mirrors the Error state…
        Assert.Equal("error", root.GetProperty("state").GetString());
        Assert.Contains("mismatch", root.GetProperty("error").GetString());
        Assert.Equal(Newer, root.GetProperty("version").GetString()); // …with the offer surviving for a retry
        Assert.False(root.GetProperty("staged").GetBoolean());        // …and nothing staged…
        Assert.False(root.GetProperty("downloading").GetBoolean());   // …and the phase settled back to idle (spec #237 S1)

        Assert.Empty(Directory.GetFiles(fx.Dir, "idnet-update-*")); // no unverified artifact survived on disk…
        Assert.Equal(new byte[] { 0 }, File.ReadAllBytes(fx.ExePath)); // …and the installed binary is untouched — nothing was applied
    }

    // ---- POST /api/update/settings — the autoUpdate switch (plan client-auto-update task 11) ---------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_Update_Includes_AutoUpdate_Off_By_Default()
    {
        await using var fx = new Fixture(); // no update-settings.json in the fixture dir → default OFF everywhere
        var root = await fx.GetUpdateAsync();
        Assert.False(root.GetProperty("autoUpdate").GetBoolean());
        Assert.False(root.TryGetProperty("autoUpdatePinned", out _)); // no deploy pin → the field is omitted (WhenWritingNull)

        var unauth = await fx.Http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/update/settings")); // the settings endpoint shares the token gate
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
    }

    // Issue #183: the deploy pin behind the effective switch — --auto-update / IDNET_AUTO_UPDATE resolved into
    // DesktopApp.AutoUpdateOverride. The field rides ONLY while such a pin stands (JSON nulls are omitted), so the
    // unpinned snapshot keeps its byte-identical golden, and the desktop panel can disable its switch instead of
    // letting the user write a file value the deploy would overrule.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_Update_Reports_The_Deploy_Pin_Only_While_An_Override_Stands()
    {
        await using var fx = new Fixture();
        var root = await fx.GetUpdateAsync();
        Assert.False(root.TryGetProperty("autoUpdatePinned", out _)); // no override — exactly the pre-#183 snapshot shape

        fx.App.AutoUpdateOverride = true; // what ClientHost sets from --auto-update on / IDNET_AUTO_UPDATE=on
        root = await fx.GetUpdateAsync();
        Assert.True(root.GetProperty("autoUpdate").GetBoolean());       // the effective value follows the pin…
        Assert.True(root.GetProperty("autoUpdatePinned").GetBoolean()); // …and the pin itself rides along

        fx.App.UpdateSettings.SetAutoUpdate(true); // file ON, deploy pin OFF — the pin still wins
        fx.App.AutoUpdateOverride = false;
        root = await fx.GetUpdateAsync();
        Assert.False(root.GetProperty("autoUpdate").GetBoolean());
        Assert.True(root.GetProperty("autoUpdatePinned").GetBoolean());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Settings_Toggles_The_Persisted_Value_And_Get_Reflects_It()
    {
        await using var fx = new Fixture();

        var on = await fx.PostJsonAsync("/api/update/settings", """{ "autoUpdate": true }""");
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        using (var doc = JsonDocument.Parse(await on.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("autoUpdate").GetBoolean()); // the stored state comes back from the write itself
        }

        using (var file = JsonDocument.Parse(File.ReadAllText(fx.UpdateSettingsPath)))
        {
            Assert.True(file.RootElement.GetProperty("autoUpdate").GetBoolean()); // persisted to update-settings.json…
        }

        var root = await fx.GetUpdateAsync(); // …and GET reflects it without a restart
        Assert.True(root.GetProperty("autoUpdate").GetBoolean());

        var off = await fx.PostJsonAsync("/api/update/settings", """{ "autoUpdate": false }"""); // toggling back persists too — the file is not write-once
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        root = await fx.GetUpdateAsync();
        Assert.False(root.GetProperty("autoUpdate").GetBoolean());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Settings_Rejects_Bad_Bodies_Cleanly_And_Persists_Nothing()
    {
        await using var fx = new Fixture();
        Assert.False(File.Exists(fx.UpdateSettingsPath)); // start-up writes no file any more (plan #53: no seeding) — and nothing below may create one

        foreach (var bad in new[] { "{}", """{ "autoUpdate": "yes" }""", """{ "autoUpdate": null }""", "{ not json" })
        {
            var res = await fx.PostJsonAsync("/api/update/settings", bad); // missing key / wrong type / garbage — the routing PUT's 400 contract, nothing saved
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString())); // a clean { error } message every time
        }

        Assert.False(File.Exists(fx.UpdateSettingsPath)); // no rejected body reached disk — not even a file was created…
        var root = await fx.GetUpdateAsync();
        Assert.False(root.GetProperty("autoUpdate").GetBoolean()); // …and the switch still reads OFF
    }

    // ---- source-editing routes gone (plan #53): the update source is the connected server's announcement — read-only, nothing to edit --

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Source_Editing_Routes_Answer_Method_Not_Allowed_And_Nothing_Is_Edited()
    {
        // Yesterday's add/select/remove presses hit unregistered routes. The SPA catch-all makes every path "known", so the desktop
        // adapter's unknown-route answer is the 405 the profile-create-gone golden pins for POST /api/profiles (the plan's "404" is the
        // Android dispatcher's answer — this host cannot produce it without redesigning the fallback); no snapshot rides back.
        await using var fx = new Fixture();
        foreach (var path in new[] { "/api/update/sources", "/api/update/sources/select", "/api/update/sources/remove" })
        {
            var res = await fx.PostJsonAsync(path, """{ "url": "https://vpn.example.com/downloads/" }""");
            Assert.True(res.StatusCode == HttpStatusCode.MethodNotAllowed, $"{path} → {(int)res.StatusCode}");
            Assert.Empty(await res.Content.ReadAsStringAsync()); // nothing ran, nothing persisted, no snapshot in the body
        }
    }
}
