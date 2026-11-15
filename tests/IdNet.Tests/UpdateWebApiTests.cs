using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Updates;
using IdNet.Client.Web;
using IdNet.Core.Protocol;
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
                RestartRunner = p => { Restarts.Add(p); return null; },       // …and the restart is recorded, never executed
            };

            UpdateSettingsPath = Path.Combine(Dir, "update-settings.json");
            App = new DesktopApp(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "rules.json"), Path.Combine(Dir, "port-forwards.json"), Path.Combine(Dir, "routing.json"), platform, UpdateSettingsPath);
            App.Updates.RidProvider = () => "linux-x64"; // deterministic RID on any test host (internal seam)
            App.Updates.TempDirectory = Dir;             // staging + cleanup assertions land in this fixture's dir

            _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, App));
            _web.Start();
            Http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) }; // a run includes the loopback download
        }

        /// <summary>Lands an offer the production way (plan #53): <paramref name="baseUrl"/> becomes the update source (its manifest,
        /// answered through the fetcher seam, lists <see cref="Newer"/> with <paramref name="sha256"/>); the source change wakes the
        /// app's own check, which lands the offer. Returns once it stands.</summary>
        public async Task SeedOfferAsync(string baseUrl, string sha256)
        {
            App.Updates.PinnedKeyProvider = () => TestManifests.PinnedHex; // #210: the manifest vouches with the shared test signature
            App.Updates.ManifestFetcher = url => Task.FromResult<string?>(url == baseUrl + "manifest.json"
                ? TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", sha256)) : null);
            App.UpdateSettings.SetSource(baseUrl);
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
        private readonly HttpListener _listener = new();

        /// <summary>The announcement-shaped root: http://127.0.0.1:&lt;port&gt;/downloads/.</summary>
        public string BaseUrl { get; }

        public DownloadStub(Func<string, Task<(int Status, byte[]? Body)>> handler)
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); // ephemeral port reservation (same trick as DesktopWebApiTests.FreePort)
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

    [Fact]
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
        Assert.False(root.TryGetProperty("selectedSource", out _)); // …and with no source the source pair is absent too
        Assert.False(root.TryGetProperty("source", out _));
        Assert.False(root.TryGetProperty("sourceInsecure", out _));

        var res = await fx.UnauthAsync("/api/update"); // and the run endpoint shares the gate
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("unauthorized", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Get_Update_Reflects_The_Update_Sources_Offer()
    {
        await using var fx = new Fixture();
        await fx.SeedOfferAsync("http://203.0.113.7:8789/downloads/", Sha(new byte[] { 1 })); // no download needed to read state

        var root = await fx.GetUpdateAsync();
        Assert.Equal("update-available", root.GetProperty("state").GetString());
        Assert.Equal(Newer, root.GetProperty("version").GetString());
        Assert.Equal(Newer, root.GetProperty("latestVersion").GetString());
        Assert.Equal($"http://203.0.113.7:8789/downloads/{Newer}/idnet-client-linux-x64", root.GetProperty("url").GetString()); // the manifest's file name appended to the source root + stamp dir
        Assert.Equal("http://203.0.113.7:8789/downloads/", root.GetProperty("source").GetString()); // the ONE source rides the snapshot (plan #53)…
        Assert.True(root.GetProperty("sourceInsecure").GetBoolean()); // …http:// → the card's "not protected by TLS" badge
        Assert.False(root.TryGetProperty("sources", out _));
        Assert.False(root.TryGetProperty("selectedSource", out _)); // the list keys are gone
        Assert.False(root.TryGetProperty("error", out _));

        // without a token even the trigger is closed
        var unauth = await fx.Http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/update/run"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
    }

    [Fact]
    public async Task Post_Run_Without_An_Offer_Is_A_Conflict_And_Leaves_State_Clean()
    {
        await using var fx = new Fixture(); // nothing announced — pressing update has no meaning here
        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/run");
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("no update available", await res.Content.ReadAsStringAsync());

        var root = await fx.GetUpdateAsync(); // the refused press did not pollute the state machine with an Error
        Assert.Equal("up-to-date", root.GetProperty("state").GetString());
    }

    // ---- POST /api/update/run — full pipeline against a local HttpListener -----------------------------------

    [Fact]
    public async Task Post_Run_Downloads_Verifies_And_Installs_Up_To_The_Restart_Seam()
    {
        var payload = Payload();
        using var server = new DownloadStub(async p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        await using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload)); // the ANNOUNCEMENT hash matches what is served

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/run");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean()); // success — the whole pipeline ran: download → verify → install
        }

        Assert.Equal(payload, File.ReadAllBytes(fx.ExePath)); // the verified artifact is now the (fake) installed binary…
        var restart = Assert.Single(fx.Restarts);             // …and exactly one restart was PLANNED through the seam — CI never restarted anything
        Assert.False(restart.ViaService);                     // UnitActiveProbe said no unit → re-exec branch with this process's own args
        Assert.Equal(SelfInstall.OwnArguments(), restart.Args);

        var root = await fx.GetUpdateAsync(); // after a successful run the offer stands (the new binary takes over from here)
        Assert.Equal("update-available", root.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Post_Run_Wrong_Hash_Surfaces_The_Error_And_State_Becomes_Error()
    {
        var payload = Payload(); // served bytes…
        using var server = new DownloadStub(async p => p == $"/downloads/{Newer}/idnet-client-linux-x64" ? (200, payload) : (404, null));
        await using var fx = new Fixture();
        const string bogus = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"; // …but the announcement promises a different hash (MITM swap / corrupt upload)
        await fx.SeedOfferAsync(server.BaseUrl, bogus);

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/run");
        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        var bodyText = await res.Content.ReadAsStringAsync();
        Assert.Contains("mismatch", bodyText); // the actionable message verbatim from UpdateService (expected vs got + manual fallback)

        var root = await fx.GetUpdateAsync(); // and GET now mirrors the Error state…
        Assert.Equal("error", root.GetProperty("state").GetString());
        Assert.Contains("mismatch", root.GetProperty("error").GetString());
        Assert.Equal(Newer, root.GetProperty("version").GetString()); // …with the offer surviving for a retry

        Assert.Empty(Directory.GetFiles(fx.Dir, "idnet-update-*")); // no unverified artifact survived on disk…
        Assert.Equal(new byte[] { 0 }, File.ReadAllBytes(fx.ExePath)); // …and the installed binary is untouched — nothing was applied
    }

    [Fact]
    public async Task Post_Run_While_One_Is_Running_Gets_An_In_Progress_Conflict()
    {
        var payload = Payload();
        var serving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);   // signals: the pipeline reached the download…
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);    // …and holds it there until the test lets go
        using var server = new DownloadStub(async p =>
        {
            if (p != $"/downloads/{Newer}/idnet-client-linux-x64")
            {
                return (404, null);
            }

            serving.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15)); // stall mid-download so the second POST collides with a genuinely running pipeline
            return (200, payload);
        });

        await using var fx = new Fixture();
        await fx.SeedOfferAsync(server.BaseUrl, Sha(payload));

        var first = fx.SendAsync(HttpMethod.Post, "/api/update/run"); // run #1: in flight inside the download…
        await serving.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = await fx.SendAsync(HttpMethod.Post, "/api/update/run"); // …so a repeat call gets the clear in-progress answer immediately
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("already being applied", await second.Content.ReadAsStringAsync());

        release.SetResult(); // let run #1 finish — it completes normally and frees the gate for later runs
        var firstRes = await first;
        Assert.Equal(HttpStatusCode.OK, firstRes.StatusCode);
    }

    // ---- POST /api/update/settings — the autoUpdate switch (plan client-auto-update task 11) ---------------------

    [Fact]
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
    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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
