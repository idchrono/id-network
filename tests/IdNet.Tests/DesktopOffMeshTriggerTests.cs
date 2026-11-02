using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Client.Updates;
using IdNet.Client.Web;
using IdNet.Core.Coordination;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>The desktop off-mesh update trigger loop (plan #28 off-mesh updates, task 05): one long-lived task in DesktopApp runs
/// CheckOffMeshAsync once at start while idle, right after every session end, and on an injected periodic cadence — suppressed with
/// zero fetches while a session is considered live (AC 4), never stacking checks. Liveness rides the internal TrackSessionLiveness
/// seam (the exact code path Engine.SessionStarted/SessionEnded drive); the manifest source is observed through UpdateService's
/// ManifestFetcher seam wired straight through the ctor, so even the start-of-life check lands in the recorder. The POST /api/update/check
/// half drives the real HTTP surface (ephemeral port + token, the UpdateWebApiTests pattern).</summary>
public class DesktopOffMeshTriggerTests
{
    private const string Newer = "2099.12.31.235959"; // strictly newer than any real stamp (and than a dev build's "dev")
    private const string DownloadsA = "https://dl-a.example.test/downloads/";
    private const string DownloadsB = "https://dl-b.example.test/downloads/";

    private static ClientConfig Cfg(string downloadsUrl) => new()
    {
        Server = "192.0.2.50",
        TcpPort = 7443,
        UdpPort = 7443,
        ServerPubHex = new string('e', 64),
        Name = "office-pc",
        Network = "work",
        ClientId = "c-1",
        NodeKeyHex = Convert.ToHexString(new byte[32]).ToLowerInvariant(),
        DownloadsUrl = downloadsUrl, // the server-stamped public origin (plan #28 task 02)
    };

    /// <summary>One release marked latest for linux-x64, serialized through the shared wire model — exactly what manifest.json carries.</summary>
    private static string ManifestJson() => new DownloadsManifest
    {
        Latest = Newer,
        Versions =
        [
            new DownloadVersionEntry
            {
                Version = Newer,
                Artifacts = [new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = "aa", Size = 7 }],
            },
        ],
    }.ToJson();

    /// <summary>A profiles.json carrying exactly this stamped profile as its ACTIVE entry — so a DesktopApp opened on the path has the
    /// off-mesh source configured from its first cycle (importing after construction would land too late to observe the start-of-life check).</summary>
    private static void SeedProfile(string profilesPath, string downloadsUrl)
    {
        var p = ProfileStore.FromClientConfig(Cfg(downloadsUrl));
        ProfileStore.Save([p], p.Id, profilesPath);
    }

    /// <summary>One DesktopApp per scenario over temp paths with the recorder + interval seams injected; Dispose stops every long-lived task.
    /// The store file is NOT created here — scenarios seed it BEFORE opening the app when the start-of-life check must already see a source.</summary>
    private static DesktopApp NewApp(string dir, TimeSpan interval, ConcurrentQueue<string> fetched) => new(
        Path.Combine(dir, "profiles.json"), Path.Combine(dir, "stats.json"),
        Path.Combine(dir, "rules.json"), Path.Combine(dir, "port-forwards.json"), Path.Combine(dir, "routing.json"),
        updateSettingsPath: Path.Combine(dir, "update-settings.json"), connectionStatePath: Path.Combine(dir, "connection-state.json"),
        offMeshCheckInterval: interval, // tests never wait on production's ~6 h cadence
        offMeshManifestFetcher: url =>
        {
            fetched.Enqueue(url);
            return Task.FromResult<string?>(ManifestJson()); // always a newer linux-x64 release — every allowed check lands an offer
        })
    { Updates = { RidProvider = () => "linux-x64" } }; // deterministic RID on any test host (internal seam)

    [Fact]
    public async Task Idle_App_Runs_Exactly_One_Off_Mesh_Check_Shortly_After_Start()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-offmesh-trigger-").FullName;
        DesktopApp? app = null; // owns the long-lived trigger task — disposed with the scenario, before the temp dir goes away
        try
        {
            SeedProfile(Path.Combine(dir, "profiles.json"), DownloadsA);
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromSeconds(30), fetched); // 30 s period: only the start-of-life check can fire inside this window

            await ControlClient.WaitUntilAsync(() => !fetched.IsEmpty, CancellationToken.None, 10_000); // one check ran shortly after start while idle…
            Assert.Equal([DownloadsA + "manifest.json"], fetched.ToArray());                              // …exactly one so far, at the profile-stamped origin
            await Task.Delay(200);                                                                        // a beat of margin — nothing else may have stacked onto it
            Assert.Single(fetched);
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task No_Check_Fires_While_A_Session_Is_Live_And_One_Right_After_It_Ends()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-offmesh-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            SeedProfile(Path.Combine(dir, "profiles.json"), DownloadsA);
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromSeconds(30), fetched); // the periodic leg stays out of the picture — every fetch below is event-driven

            await ControlClient.WaitUntilAsync(() => fetched.Count >= 1, CancellationToken.None, 10_000); // the start-of-life check ran…

            app.TrackSessionLiveness(true); // AC 4: a session stands → announcements own offers, no manifest fetch may happen AT ALL
            await Task.Delay(400);          // well past any scheduling jitter for this wake-free window
            Assert.Single(fetched);         // …and none fired while it was live — still just the start-of-life check

            app.TrackSessionLiveness(false); // session ended (the real handler also runs Updates.Reset() first) → the next trigger IS that check
            await ControlClient.WaitUntilAsync(() => fetched.Count >= 2, CancellationToken.None, 10_000);
            Assert.Equal(2, fetched.Count); // exactly one more right after SessionEnded — not a burst
            Assert.All(fetched.ToArray(), url => Assert.Equal(DownloadsA + "manifest.json", url));
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task The_Periodic_Timer_Rechecks_Again_On_Its_Window()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-offmesh-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            SeedProfile(Path.Combine(dir, "profiles.json"), DownloadsA);
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromMilliseconds(150), fetched); // tiny injected interval: several periods fit in the wait below

            await ControlClient.WaitUntilAsync(() => fetched.Count >= 3, CancellationToken.None, 10_000); // start check + at least two periodic re-fires…
            Assert.Contains(DownloadsA + "manifest.json", fetched.ToArray());                              // …all of them still aimed at the stamped origin (production's default stays ~6 h — only tests shorten it)
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Reimporting_A_Config_With_A_New_DownloadsUrl_Redirects_Subsequent_Checks()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-offmesh-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            SeedProfile(Path.Combine(dir, "profiles.json"), DownloadsA);
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromSeconds(30), fetched);

            await ControlClient.WaitUntilAsync(() => !fetched.IsEmpty, CancellationToken.None, 10_000); // checks ran against A…
            Assert.StartsWith(DownloadsA, fetched.ToArray()[^1]);

            app.ImportConfig(Cfg(DownloadsB).ToJson()); // same device, freshly minted config with a NEW stamped origin → active profile refreshed in place
            await app.CheckForUpdatesNowAsync();        // no restart: the very next check must hit B

            Assert.Equal([DownloadsA + "manifest.json", DownloadsB + "manifest.json"], fetched.ToArray()); // exactly one more fetch, at the redirected URL (the seam counter observes the origin change)
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    // ---- POST /api/update/check over the real HTTP surface ---------------------------------------------------------

    private const string Token = "offmesh-check-token";

    /// <summary>DesktopApp + ClientWebServer per test (the UpdateWebApiTests fixture minus the install seams — nothing installs here).
    /// The store starts EMPTY, so the start-of-life check finds no source and stays silent: every recorded fetch afterwards is attributable.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        public readonly string Dir;
        public readonly ConcurrentQueue<string> Fetched = new();
        public readonly DesktopApp App;
        private readonly ClientWebServer _web;
        public readonly HttpClient Http;

        public Fixture()
        {
            Dir = Directory.CreateTempSubdirectory("idnet-offmesh-web-").FullName;
            App = NewApp(Dir, TimeSpan.FromHours(6), Fetched); // production cadence: only manual presses fire inside a test
            _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, App));
            _web.Start();
            Http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        }

        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path) => Http.SendAsync(new HttpRequestMessage(method, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        });

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await _web.DisposeAsync();
            App.Dispose();
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public async Task Post_Update_Check_While_Disconnected_Lands_Offer_And_Get_Mirrors_It()
    {
        await using var fx = new Fixture();
        Assert.True(fx.Fetched.IsEmpty); // no source configured → the start-of-life check fetched nothing (silence, not an error)

        fx.App.ImportConfig(Cfg(DownloadsA).ToJson()); // disconnected: this is what a stamped profile gives an idle client

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/check"); // one immediate off-mesh check through the real HTTP surface…
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("update-available", body.GetProperty("state").GetString()); // …lands the offer right in the response — same snapshot body as GET…
        Assert.Equal(Newer, body.GetProperty("version").GetString());
        Assert.Equal($"{DownloadsA}{Newer}/idnet-client-linux-x64", body.GetProperty("url").GetString()); // https url at the stamped origin
        Assert.Single(fx.Fetched);

        var getRes = await fx.SendAsync(HttpMethod.Get, "/api/update"); // …and the subsequent GET shows it too
        var get = JsonDocument.Parse(await getRes.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("update-available", get.GetProperty("state").GetString());
        Assert.Equal($"{DownloadsA}{Newer}/idnet-client-linux-x64", get.GetProperty("url").GetString());
    }

    [Fact]
    public async Task Pressing_Check_While_A_Session_Stands_Performs_No_Fetch()
    {
        await using var fx = new Fixture();
        fx.App.ImportConfig(Cfg(DownloadsA).ToJson());
        await fx.SendAsync(HttpMethod.Post, "/api/update/check"); // one landed press first so a standing offer is visible in both answers
        Assert.Single(fx.Fetched);

        fx.App.TrackSessionLiveness(true); // session live → announcements own offers: the route must NOT fetch
        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/check");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode); // honest no-op: the CURRENT snapshot comes back unchanged…
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("update-available", body.GetProperty("state").GetString());
        Assert.Single(fx.Fetched); // …with the fetch counter untouched (AC 4)
    }

    [Fact]
    public async Task An_OffMeshChecker_Override_Replaces_The_Service_Check_Under_The_Same_Rules()
    {
        // Plan #28 task 06 (Android's wiring): a platform checker rides the SAME trigger loop instead of UpdateService's own check. No profile
        // seeded here — with no source configured even a pre-override service cycle costs zero fetches, so every observed probe is the override's.
        var dir = Directory.CreateTempSubdirectory("idnet-offmesh-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            var fetched = new ConcurrentQueue<string>();
            int probes = 0;
            app = NewApp(dir, TimeSpan.FromMilliseconds(150), fetched); // tiny interval: periodic cycles fire through whichever path won the start race
            app.OffMeshChecker = () => { Interlocked.Increment(ref probes); return Task.CompletedTask; };

            await ControlClient.WaitUntilAsync(() => Volatile.Read(ref probes) >= 1, CancellationToken.None, 10_000); // the loop drives the platform checker…

            app.TrackSessionLiveness(true); // identical suppression rules: while a session stands the override must not run either
            var duringLive = Volatile.Read(ref probes);
            await Task.Delay(400); // several injected periods pass — none may reach the checker
            Assert.Equal(duringLive, Volatile.Read(ref probes));

            app.TrackSessionLiveness(false); // and the post-session wake fires it again (the resume point Android relies on for its APK check)
            await ControlClient.WaitUntilAsync(() => Volatile.Read(ref probes) > duringLive, CancellationToken.None, 10_000);

            Assert.Empty(fetched); // UpdateService's own fetcher NEVER ran — with an override standing the trigger replaces that check, never doubles up
            Assert.Equal(UpdateService.Status.UpToDate, app.Updates.State); // and nothing landed in the desktop service either
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }
}
