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

        /// <summary>Lands an offer the production way (plan #38): <paramref name="baseUrl"/> becomes the selected source (its manifest,
        /// answered through the fetcher seam, lists <see cref="Newer"/> with <paramref name="sha256"/>); the selection change wakes the
        /// app's own check, which lands the offer. Returns once it stands.</summary>
        public async Task SeedOfferAsync(string baseUrl, string sha256)
        {
            App.Updates.ManifestFetcher = url => Task.FromResult<string?>(url == baseUrl + "manifest.json"
                ? TestManifests.Json(Newer, ("linux-x64", "idnet-client-linux-x64", sha256)) : null);
            App.UpdateSettings.Add(baseUrl);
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

        var res = await fx.UnauthAsync("/api/update"); // and the run endpoint shares the gate
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("unauthorized", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Get_Update_Reflects_The_Selected_Sources_Offer()
    {
        await using var fx = new Fixture();
        await fx.SeedOfferAsync("http://203.0.113.7:8789/downloads/", Sha(new byte[] { 1 })); // no download needed to read state

        var root = await fx.GetUpdateAsync();
        Assert.Equal("update-available", root.GetProperty("state").GetString());
        Assert.Equal(Newer, root.GetProperty("version").GetString());
        Assert.Equal(Newer, root.GetProperty("latestVersion").GetString());
        Assert.Equal($"http://203.0.113.7:8789/downloads/{Newer}/idnet-client-linux-x64", root.GetProperty("url").GetString()); // the manifest's file name appended to the source root + stamp dir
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

        var unauth = await fx.Http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/update/settings")); // the settings endpoint shares the token gate
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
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
        var before = File.ReadAllText(fx.UpdateSettingsPath); // start-up wrote the initialized (empty) source list (plan #38 migration)

        foreach (var bad in new[] { "{}", """{ "autoUpdate": "yes" }""", """{ "autoUpdate": null }""", "{ not json" })
        {
            var res = await fx.PostJsonAsync("/api/update/settings", bad); // missing key / wrong type / garbage — the routing PUT's 400 contract, nothing saved
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString())); // a clean { error } message every time
        }

        Assert.Equal(before, File.ReadAllText(fx.UpdateSettingsPath)); // no rejected body reached disk…
        var root = await fx.GetUpdateAsync();
        Assert.False(root.GetProperty("autoUpdate").GetBoolean()); // …and the switch still reads OFF
    }

    // ---- POST /api/update/sources[/select|/remove] — the update-source list (plan client-update-sources #38) ------------------

    private static async Task<JsonElement> OkSnapshotAsync(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"{(int)res.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string[] SourceUrls(JsonElement snapshot) => [.. snapshot.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("url").GetString()!)];

    [Fact]
    public async Task Add_Lists_The_Source_As_Selected_Persists_It_And_Marks_Http_Insecure()
    {
        await using var fx = new Fixture();
        var fresh = await fx.GetUpdateAsync();
        Assert.Empty(fresh.GetProperty("sources").EnumerateArray()); // fresh client: an empty list, nothing selected
        Assert.False(fresh.TryGetProperty("selectedSource", out _));

        var root = await OkSnapshotAsync(await fx.PostJsonAsync("/api/update/sources", """{ "url": "HTTPS://Vpn.Example.com/downloads" }"""));
        var first = Assert.Single(root.GetProperty("sources").EnumerateArray());
        Assert.Equal("https://vpn.example.com/downloads/", first.GetProperty("url").GetString()); // normalized: scheme/host lower-cased, trailing slash
        Assert.Equal("manual", first.GetProperty("kind").GetString());
        Assert.False(first.GetProperty("insecure").GetBoolean());
        Assert.Equal("https://vpn.example.com/downloads/", root.GetProperty("selectedSource").GetString()); // the first source auto-selects

        root = await OkSnapshotAsync(await fx.PostJsonAsync("/api/update/sources", """{ "url": "http://203.0.113.7:8789/downloads/" }"""));
        var http = root.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("url").GetString() == "http://203.0.113.7:8789/downloads/");
        Assert.True(http.GetProperty("insecure").GetBoolean()); // the card's "HTTP — not protected by TLS" badge
        Assert.Equal("https://vpn.example.com/downloads/", root.GetProperty("selectedSource").GetString()); // a second add keeps the selection

        var reloaded = new IdNet.Client.Storage.UpdateSettings(fx.UpdateSettingsPath); // what the next client start reads
        Assert.Equal(["https://vpn.example.com/downloads/", "http://203.0.113.7:8789/downloads/"], reloaded.Sources.Select(s => s.Url));
        Assert.Equal("https://vpn.example.com/downloads/", reloaded.SelectedSource);
    }

    [Fact]
    public async Task Invalid_Duplicate_Or_Unknown_Urls_Are_Rejected_And_Nothing_Is_Persisted()
    {
        await using var fx = new Fixture();
        await OkSnapshotAsync(await fx.PostJsonAsync("/api/update/sources", """{ "url": "https://vpn.example.com/downloads/" }"""));
        var before = File.ReadAllText(fx.UpdateSettingsPath);

        var rejected = new (string Path, string Body)[]
        {
            ("/api/update/sources", """{ "url": "ftp://vpn.example.com/downloads/" }"""),   // not http(s)
            ("/api/update/sources", """{ "url": "downloads/" }"""),                         // relative
            ("/api/update/sources", """{ "url": "" }"""),
            ("/api/update/sources", """{ "url": 5 }"""),                                    // wrong type
            ("/api/update/sources", "{}"),                                                  // missing key
            ("/api/update/sources", "{ not json"),                                          // garbage
            ("/api/update/sources", """{ "url": "HTTPS://VPN.example.com/downloads" }"""),  // duplicate after normalization
            ("/api/update/sources/select", """{ "url": "https://other.example.com/downloads/" }"""), // unknown
            ("/api/update/sources/remove", """{ "url": "https://other.example.com/downloads/" }"""), // unknown
            ("/api/update/sources/select", """{ "url": "not a url" }"""),
        };
        foreach (var (path, body) in rejected)
        {
            var res = await fx.PostJsonAsync(path, body);
            Assert.True(res.StatusCode == HttpStatusCode.BadRequest, $"{path} {body} → {(int)res.StatusCode}");
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString())); // a clean { error } message every time
        }

        Assert.Equal(before, File.ReadAllText(fx.UpdateSettingsPath)); // no rejected request reached disk…
        var root = await fx.GetUpdateAsync();
        Assert.Equal(["https://vpn.example.com/downloads/"], SourceUrls(root)); // …and the list is as it was
        Assert.Equal("https://vpn.example.com/downloads/", root.GetProperty("selectedSource").GetString());
    }

    [Fact]
    public async Task Select_Answers_After_A_Check_Of_The_New_Source()
    {
        await using var fx = new Fixture();
        const string a = "https://a.example.com/downloads/";
        const string b = "http://203.0.113.7:8789/downloads/";
        var fetched = new System.Collections.Concurrent.ConcurrentQueue<string>();
        fx.App.Updates.ManifestFetcher = url =>
        {
            fetched.Enqueue(url);
            return Task.FromResult<string?>(url == b + "manifest.json" ? TestManifests.Json(Newer, ("linux-x64", "idnet-client-linux-x64", Sha(new byte[] { 2 }))) : null); // A publishes nothing newer, B does
        };
        await OkSnapshotAsync(await fx.PostJsonAsync("/api/update/sources", $$"""{ "url": "{{a}}" }"""));
        await OkSnapshotAsync(await fx.PostJsonAsync("/api/update/sources", $$"""{ "url": "{{b}}" }"""));

        var root = await OkSnapshotAsync(await fx.PostJsonAsync("/api/update/sources/select", $$"""{ "url": "{{b}}" }"""));
        Assert.Equal(b, root.GetProperty("selectedSource").GetString());
        Assert.Contains(b + "manifest.json", fetched); // the new source was fetched before the answer…
        Assert.Equal("update-available", root.GetProperty("state").GetString()); // …so the reply already carries its offer
        Assert.Equal($"{b}{Newer}/idnet-client-linux-x64", root.GetProperty("url").GetString());

        using var file = JsonDocument.Parse(File.ReadAllText(fx.UpdateSettingsPath));
        Assert.Equal(b, file.RootElement.GetProperty("selectedSource").GetString()); // the selection is persisted
    }

    [Fact]
    public async Task Removing_The_Selected_Source_Leaves_No_Selection_And_No_Check_Fetches_Anything()
    {
        await using var fx = new Fixture();
        const string kept = "https://kept.example.com/downloads/";
        const string stub = "http://203.0.113.7:8789/downloads/";
        await fx.SeedOfferAsync(stub, Sha(new byte[] { 3 })); // stub becomes the selected source and its offer stands
        await OkSnapshotAsync(await fx.PostJsonAsync("/api/update/sources", $$"""{ "url": "{{kept}}" }"""));

        var root = await OkSnapshotAsync(await fx.PostJsonAsync("/api/update/sources/remove", $$"""{ "url": "{{stub}}" }"""));
        Assert.Equal([kept], SourceUrls(root));
        Assert.False(root.TryGetProperty("selectedSource", out _)); // null → omitted: nothing is selected
        Assert.Equal("up-to-date", root.GetProperty("state").GetString()); // the removed source's offer went with it
        Assert.False(root.TryGetProperty("version", out _));

        var fetches = 0;
        fx.App.Updates.ManifestFetcher = _ => { Interlocked.Increment(ref fetches); return Task.FromResult<string?>(null); };
        await OkSnapshotAsync(await fx.SendAsync(HttpMethod.Post, "/api/update/check"));
        Assert.Equal(0, fetches); // with no selection a check fetches nothing
    }
}
