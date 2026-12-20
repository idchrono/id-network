using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Client.Updates;
using IdNet.Client.Web;
using IdNet.Core;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>The desktop update-check trigger loop (plan #28; single announcement-fed source since plan #53): one long-lived
/// task in DesktopApp runs UpdateService.CheckAsync against the update source once at start, on an injected periodic cadence
/// and right away when the source changes — no fetch at all while no source has ever been announced, never stacking checks.
/// The source is seeded through the real <see cref="UpdateSettings"/> file before the app opens; fetches are observed through the
/// manifest fetcher seam wired straight through the ctor, so even the start-of-life check lands in the recorder. The POST
/// /api/update/check half drives the real HTTP surface (ephemeral port + token, the UpdateWebApiTests pattern).</summary>
public class DesktopOffMeshTriggerTests
{
    private const string Newer = "2099.12.31.235959"; // strictly newer than any real stamp (and than a dev build's "dev")
    private const string SourceA = "https://dl-a.example.test/downloads/";
    private const string SourceB = "https://dl-b.example.test/downloads/";

    /// <summary>update-settings.json carrying <paramref name="url"/> as its single source — written BEFORE the app opens so
    /// its start-of-life check already sees it.</summary>
    private static void SeedSource(string dir, string url)
    {
        new UpdateSettings(Path.Combine(dir, "update-settings.json")).SetSource(url);
    }

    /// <summary>One DesktopApp per scenario over temp paths with the recorder + interval seams injected; Dispose stops every long-lived task.
    /// <paramref name="manifest"/> answers per manifest URL (default: a newer linux-x64 release — every check of a selected source lands an offer);
    /// <paramref name="offMeshChecker"/> rides the ctor seam (assigned BEFORE the trigger task starts) so the start-of-life check already
    /// runs the platform checker instead of the service's own.</summary>
    private static DesktopApp NewApp(string dir, TimeSpan interval, ConcurrentQueue<string> fetched, Func<string, string?>? manifest = null, Func<Task>? offMeshChecker = null) => new(
        Path.Combine(dir, "profiles.json"), Path.Combine(dir, "stats.json"),
        Path.Combine(dir, "routing.json"),
        updateSettingsPath: Path.Combine(dir, "update-settings.json"), connectionStatePath: Path.Combine(dir, "connection-state.json"),
        updateCheckInterval: interval, // tests never wait on production's ~6 h cadence
        manifestFetcher: url =>
        {
            fetched.Enqueue(url);
            return Task.FromResult(manifest is null ? TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", "aa")) : manifest(url)); // #210: default manifests vouch with the shared test signature…
        },
        offMeshChecker: offMeshChecker)
    { Updates = { RidProvider = () => "linux-x64", PinnedKeyProvider = () => TestManifests.PinnedHex } }; // …against the pinned test key (internal seams)

    [Fact]
    public async Task Idle_App_Runs_Exactly_One_Check_Of_The_Update_Source_Shortly_After_Start()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-update-trigger-").FullName;
        DesktopApp? app = null; // owns the long-lived trigger task — disposed with the scenario, before the temp dir goes away
        try
        {
            SeedSource(dir, SourceA);
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromSeconds(30), fetched); // 30 s period: only the start-of-life check can fire inside this window

            await ControlClient.WaitUntilAsync(() => !fetched.IsEmpty, CancellationToken.None, 10_000); // one check ran shortly after start…
            Assert.Equal([SourceA + "manifest.json"], fetched.ToArray());                                 // …exactly one so far, at the update source
            await Task.Delay(200);                                                                        // a beat of margin — nothing else may have stacked onto it
            Assert.Single(fetched);
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task No_Announced_Source_Falls_Back_To_The_Official_Feed()
    {
        // Spec #378: a fresh install (or the pre-feed migration) has no announced source — the trigger loop checks the
        // built-in official feed instead of staying silent. The official root's manifest is answered with a not-newer
        // document, so this stays a pure fallback-fetch proof (no signature involved — seam-agnostic).
        var dir = Directory.CreateTempSubdirectory("idnet-update-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromMilliseconds(100), fetched, _ => TestManifests.Json(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "aa"))); // never connected → Source == null; tiny interval — several periodic cycles pass below
            Assert.Null(app.UpdateSettings.Source);

            await Task.Delay(500);
            await app.CheckForUpdatesNowAsync(); // the manual press too

            Assert.NotEmpty(fetched); // the fallback leg exists: checks happened without any announced source…
            Assert.All(fetched.ToArray(), url => Assert.Equal(UpdateFeeds.OfficialRoot + "manifest.json", url)); // …every one of them — periodic and the manual press — aimed at the built-in official feed
            Assert.Equal(UpdateService.Status.UpToDate, app.Updates.State); // a not-newer manifest offers nothing, and the silence contract holds
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Replacing_The_Source_Resets_The_Standing_Offer_And_Checks_The_New_Source_At_Once()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-update-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            var fetched = new ConcurrentQueue<string>();
            // A publishes a newer release for this RID; B publishes only this build's own stamp — nothing to offer from B.
            app = NewApp(dir, TimeSpan.FromHours(6), fetched, url => url == SourceA + "manifest.json"
                ? TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", "aa"))
                : TestManifests.SignedJson(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "bb")));

            app.UpdateSettings.SetSource(SourceA); // the announced root → its own immediate check lands the offer (set after the RID seam is pinned)
            await ControlClient.WaitUntilAsync(() => app.Updates.State == UpdateService.Status.UpdateAvailable, CancellationToken.None, 10_000);
            Assert.StartsWith(SourceA, app.Updates.Update!.Url); // A's offer stands

            app.UpdateSettings.SetSource(SourceB); // a second server announces its own root (the announcement handler calls exactly this)

            await ControlClient.WaitUntilAsync(() => fetched.Contains(SourceB + "manifest.json"), CancellationToken.None, 10_000); // B is checked right away — no 6 h wait…
            Assert.Equal(UpdateService.Status.UpToDate, app.Updates.State); // …and A's offer is gone: it belonged to the old source
            Assert.Null(app.Updates.Update);
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task The_Periodic_Timer_Rechecks_Again_On_Its_Window()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-update-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            SeedSource(dir, SourceA);
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromMilliseconds(150), fetched); // tiny injected interval: several periods fit in the wait below

            await ControlClient.WaitUntilAsync(() => fetched.Count >= 3, CancellationToken.None, 10_000); // start check + at least two periodic re-fires…
            Assert.All(fetched.ToArray(), url => Assert.Equal(SourceA + "manifest.json", url));            // …all of them aimed at the update source
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    // ---- POST /api/update/check over the real HTTP surface ---------------------------------------------------------

    private const string Token = "update-check-token";

    /// <summary>DesktopApp + ClientWebServer per test (the UpdateWebApiTests fixture minus the install seams — nothing installs here).</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        public readonly string Dir;
        public readonly ConcurrentQueue<string> Fetched = new();
        public readonly DesktopApp App;
        private readonly ClientWebServer _web;
        public readonly HttpClient Http;

        public Fixture()
        {
            Dir = Directory.CreateTempSubdirectory("idnet-update-web-").FullName;
            App = NewApp(Dir, TimeSpan.FromHours(6), Fetched); // production cadence: only the start check and manual presses fire inside a test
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
    public async Task Post_Update_Check_Lands_The_Update_Sources_Offer_And_Get_Mirrors_It()
    {
        await using var fx = new Fixture();
        fx.App.UpdateSettings.SetSource(SourceA); // the announced root → its own immediate check lands the offer…
        await ControlClient.WaitUntilAsync(() => fx.App.Updates.State == UpdateService.Status.UpdateAvailable, CancellationToken.None, 10_000);

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/check"); // …and "check now" through the real HTTP surface…
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("update-available", body.GetProperty("state").GetString()); // …answers with the offer — same snapshot body as GET…
        Assert.Equal(Newer, body.GetProperty("version").GetString());
        Assert.Equal($"{SourceA}{Newer}/idnet-client-linux-x64", body.GetProperty("url").GetString());
        // The start-of-life check (before SetSource) already fell back to the official feed (spec #378) — every OTHER fetch is the source's.
        Assert.All(fx.Fetched.ToArray().Where(u => u != UpdateFeeds.OfficialRoot + "manifest.json"), url => Assert.Equal(SourceA + "manifest.json", url));

        var getRes = await fx.SendAsync(HttpMethod.Get, "/api/update"); // …and the subsequent GET shows it too
        var get = JsonDocument.Parse(await getRes.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("update-available", get.GetProperty("state").GetString());
        Assert.Equal($"{SourceA}{Newer}/idnet-client-linux-x64", get.GetProperty("url").GetString());
    }

    [Fact]
    public async Task An_OffMeshChecker_Override_Replaces_The_Service_Check()
    {
        // Plan #28 task 06 (Android's wiring): a platform checker rides the SAME trigger loop instead of UpdateService's own check. No source
        // seeded here — the checker rides the ctor seam (assigned BEFORE the trigger task starts, so even the start-of-life cycle runs the
        // override), and every observed probe is the override's.
        var dir = Directory.CreateTempSubdirectory("idnet-update-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            var fetched = new ConcurrentQueue<string>();
            int probes = 0;
            app = NewApp(dir, TimeSpan.FromMilliseconds(150), fetched,
                offMeshChecker: () => { Interlocked.Increment(ref probes); return Task.CompletedTask; }); // tiny interval: periodic cycles fire through whichever path won the start race

            await ControlClient.WaitUntilAsync(() => Volatile.Read(ref probes) >= 2, CancellationToken.None, 10_000); // the loop drives the platform checker, repeatedly

            Assert.Empty(fetched); // UpdateService's own fetcher NEVER ran — with an override standing the trigger replaces that check, never doubles up
            Assert.Equal(UpdateService.Status.UpToDate, app.Updates.State); // and nothing landed in the desktop service either
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }
}

/// <summary>Plan #53 with a REAL live session (DesktopApp → Engine → CoordinationServer on loopback, the
/// DesktopAlwaysSealedTests fixture): the server's announcement (registration and update-notify) stores its downloads root as
/// THE persisted update source in update-settings.json — replacing whatever root a previous server left — and wakes an
/// immediate check of it, but never lands an offer itself; the source's manifest is the only origin of offers, and a session
/// end no longer resets the standing offer. Manifests are answered through the manifest fetcher seam.</summary>
[Collection("engine-session")] // runs a real Engine against a live CoordinationServer — serialized with the other engine classes
public sealed class DesktopUpdateSourceSessionTests
{
    private const string Announced = "2099.12.31.235959";   // what the connected server announces — newer than any real stamp
    private const string ServerRoot = "http://203.0.113.7:8789/downloads/";   // the server's announced BaseUrl (TEST-NET-3, never dialed: fetches go through the seam)
    private const string MovedRoot = "http://198.51.100.9:8789/downloads/";   // a second server's announced root
    private const string AnnouncedSha = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee"; // the linux-x64 hash every announcement here carries

    private static UpdateAnnouncement Announcement(string version, string baseUrl) => new()
    {
        Version = version,
        BaseUrl = baseUrl,
        Artifacts = new Dictionary<string, string> { ["linux-x64"] = AnnouncedSha },
    };

    private sealed class Scenario : IAsyncDisposable
    {
        public readonly string Dir = Directory.CreateTempSubdirectory("idnet-update-session-").FullName;
        public readonly ConcurrentQueue<string> Fetched = new();
        public MeshServerFixture Fx = null!;
        public DesktopApp App = null!;
        public string SettingsPath => Path.Combine(Dir, "update-settings.json");

        /// <summary>Starts the server (announcing <paramref name="announcement"/>), stores <paramref name="seedSource"/> as the
        /// update source (when given) and opens the app; nothing connects yet.</summary>
        public void Start(UpdateAnnouncement announcement, Func<string, string?> manifest, string? seedSource = null) =>
            Start(() => announcement, manifest, seedSource is null ? null : settings => settings.SetSource(seedSource));

        /// <summary>The core of the overload above: the server announces whatever <paramref name="announcement"/> resolves per
        /// registration; <paramref name="seed"/> writes update-settings.json before the app opens.
        /// A null <paramref name="manifest"/> leaves the production manifest fetcher (a real HTTP GET) in place.</summary>
        public void Start(Func<UpdateAnnouncement?> announcement, Func<string, string?>? manifest, Action<UpdateSettings>? seed = null)
        {
            Fx = MeshServerFixture.Create(updateAnnouncement: announcement);
            var (cfg, _) = Fx.Mint("update-src");
            var profile = ProfileStore.FromClientConfig(cfg with { TcpPort = Fx.Server.TcpPort, UdpPort = Fx.Server.UdpPort });
            ProfileStore.Save([profile], profile.Id, Path.Combine(Dir, "profiles.json"));

            seed?.Invoke(new UpdateSettings(SettingsPath));

            App = new DesktopApp(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), new RecordingPlatform(),
                updateSettingsPath: SettingsPath, connectionStatePath: Path.Combine(Dir, "connection-state.json"),
                updateCheckInterval: TimeSpan.FromHours(6), // no timer fire inside a test: every check below is event-driven
                manifestFetcher: manifest is null ? null : url => { Fetched.Enqueue(url); return Task.FromResult(manifest(url)); });
            App.Updates.RidProvider = () => "linux-x64";
            App.Engine.DohProviderRoutesStatePath = Path.Combine(Dir, "doh-routes.json");
            App.Engine.LocalExitStatePath = Path.Combine(Dir, "local-exit.json");
            App.Engine.ProviderHostResolver = _ => [];
            App.Engine.DnsBindPort = FreeLoopbackPort(); // never collide with a running client's local resolver port
        }

        public async Task ConnectAsync()
        {
            Assert.Null(App.RequestConnect());
            await ControlClient.WaitUntilAsync(() => App.Engine.State == TunnelState.Connected, CancellationToken.None, 20_000);
        }

        public int FetchesOf(string root) => Fetched.Count(u => u == root + "manifest.json");

        // ---- issue #40: the server half wired as Program.cs does with --web --dl and no public update source ----

        public IdNet.Server.Web.WebServer? Web;
        private IdNet.Server.Web.DownloadsState? _downloads;

        /// <summary>The root the server announces for its bound mesh listener (Program.cs's PublicDownloadsSource mesh-root lambda).</summary>
        public string MeshRoot => $"{Web!.MeshUrl}/downloads/";

        /// <summary>Publishes <paramref name="artifact"/> as <paramref name="version"/>'s linux-x64 client into a temp downloads dir
        /// (the upload kernel), then starts the server whose announcement is a PublicDownloadsSource with no pin and nothing stored —
        /// so its BaseUrl is the mesh root of a real web host whose mesh listener binds <paramref name="meshIp"/> (port 0) and serves
        /// /downloads/ — and opens the app with the production manifest fetcher.</summary>
        public void StartMeshServed(IPAddress meshIp, string version, byte[] artifact, Action<UpdateSettings> seed)
        {
            var dlDir = Path.Combine(Dir, "server-downloads");
            // #210: a real publisher always carries a signing key — the scenario's dir hosts the server, the key rides beside it (never in the served downloads dir).
            var publisher = new IdNet.Server.Web.ReleasePublisher(dlDir, signingKeyPath: Path.Combine(Dir, "update-sign-key.json"));
            publisher.Stage(version, UpdateService.FileNameForRid("linux-x64"), new MemoryStream(artifact));
            publisher.Publish(version);

            var settings = IdNet.Core.Settings.SettingsStore.Open(Path.Combine(Dir, "server-settings.json"));
            var state = _downloads = new IdNet.Server.Web.DownloadsState(dlDir);
            IdNet.Server.Web.WebServer? web = null;
            var source = new IdNet.Server.Web.PublicDownloadsSource(pin: null, settings, () => web?.MeshUrl is { } meshUrl ? $"{meshUrl}/downloads/" : null); // Program.cs verbatim
            Start(() => source.Announcement(state), manifest: null, seed);
            web = Web = new IdNet.Server.Web.WebServer(new IdNet.Server.Web.WebOptions(0, "mesh-root-token", Fx.Server, new StubClientAdmin(),
                DownloadsEnabled: true, DownloadsDir: dlDir, DownloadsState: state, Settings: settings, DownloadsSource: source));
            web.Start();
            web.StartMeshListener(meshIp, 0); // the exit node is up: its overlay IP (a loopback alias here) is bound before the client connects
        }

        public async ValueTask DisposeAsync()
        {
            if (App is not null)
            {
                await App.Engine.DisconnectAsync();
                App.Engine.Shutdown();
                App.Dispose();
            }

            if (Web is not null)
            {
                await Web.DisposeAsync();
            }

            _downloads?.Dispose();

            if (Fx is not null)
            {
                await Fx.DisposeAsync();
            }

            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public async Task An_Announcement_Sets_The_Persisted_Source_Its_Manifest_Is_Fetched_And_The_Announcement_Itself_Offers_Nothing()
    {
        await using var sc = new Scenario();
        sc.Start(Announcement(Announced, ServerRoot), _ => TestManifests.Json(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "aa"))); // no source yet
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(UpdateFeeds.OfficialRoot) >= 1, CancellationToken.None, 10_000); // spec #378: Source == null → the start-of-life check fell back to the official feed (a not-newer manifest — nothing lands, nothing rejects)

        await sc.ConnectAsync(); // registration announces ServerRoot → stored as THE source and checked at once
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(ServerRoot) >= 1, CancellationToken.None, 10_000);
        AssertSettingsFile(sc, ServerRoot);

        await Task.Delay(200); // let that check settle
        Assert.Equal(Announced, sc.App.Updates.LastAnnouncement?.Version); // the announcement is only recorded…
        Assert.Equal(UpdateService.Status.UpToDate, sc.App.Updates.State); // …its own version is NOT an offer — only the source's manifest can land one
        Assert.Null(sc.App.Updates.Update);

        sc.Fx.Server.SendToAll(new UpdateNotify { Announcement = Announcement(Announced, MovedRoot) }); // a second server announces its own root
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(MovedRoot) >= 1, CancellationToken.None, 10_000); // the new root is checked right away (6 h timer)
        AssertSettingsFile(sc, MovedRoot); // the persisted source REPLACED — the old root is gone from the file

        await sc.App.Engine.DisconnectAsync(); // the session ends…
        await ControlClient.WaitUntilAsync(() => sc.App.Engine.State == TunnelState.Idle, CancellationToken.None, 10_000);
        await Task.Delay(300);
        Assert.Equal(MovedRoot, sc.App.UpdateSettings.Source); // …and the learned source stands for the next off-mesh check
    }

    [Fact]
    public async Task A_Second_Announced_Root_Replaces_The_Source_Drops_The_Stale_Offer_And_Checks_The_New_Root()
    {
        await using var sc = new Scenario();
        sc.Start(Announcement(Announced, ServerRoot),
            url => url == ServerRoot + "manifest.json"
                ? TestManifests.Json(Announced, ("linux-x64", "idnet-client-linux-x64", AnnouncedSha)) // server 1's root offers, agreeing with its announcement
                : TestManifests.Json(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "aa"))); // server 2's root publishes nothing newer
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(UpdateFeeds.OfficialRoot) >= 1, CancellationToken.None, 10_000); // spec #378: no source yet → the start-of-life check fell back to the official feed (not-newer answer — nothing lands)

        await sc.ConnectAsync(); // source = ServerRoot; its manifest lands the offer the cross-check agrees with
        await ControlClient.WaitUntilAsync(() => sc.App.Updates.State == UpdateService.Status.UpdateAvailable, CancellationToken.None, 20_000);
        AssertSettingsFile(sc, ServerRoot);
        Assert.Equal($"{ServerRoot}{Announced}/idnet-client-linux-x64", sc.App.Updates.Update!.Url);

        sc.Fx.Server.SendToAll(new UpdateNotify { Announcement = Announcement(Announced, MovedRoot) }); // connecting on to a second server: its root replaces

        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(MovedRoot) >= 1, CancellationToken.None, 10_000); // the new root is checked right away…
        Assert.Equal(UpdateService.Status.UpToDate, sc.App.Updates.State); // …and the stale offer is gone: UpdateService.Reset dropped it with the old root
        Assert.Null(sc.App.Updates.Update);
        AssertSettingsFile(sc, MovedRoot);
    }

    [Fact]
    public async Task An_Announcement_With_A_Blank_Root_Keeps_The_Source_But_Vouches_For_Nothing()
    {
        await using var sc = new Scenario();
        sc.Start(Announcement(Announced, ServerRoot), _ => TestManifests.Json(Announced, ("linux-x64", "idnet-client-linux-x64", AnnouncedSha))); // no source yet
        await sc.ConnectAsync(); // source = ServerRoot, its offer lands (cross-check agrees)
        await ControlClient.WaitUntilAsync(() => sc.App.Updates.State == UpdateService.Status.UpdateAvailable, CancellationToken.None, 20_000);
        AssertSettingsFile(sc, ServerRoot);
        var checks = sc.Fetched.Count(u => u == ServerRoot + "manifest.json");

        sc.Fx.Server.SendToAll(new UpdateNotify { Announcement = Announcement(Announced, " ") }); // a server that publishes no root (e.g. --dl off)

        await ControlClient.WaitUntilAsync(() => sc.Fetched.Count(u => u == ServerRoot + "manifest.json") > checks, CancellationToken.None, 10_000); // the announcement still woke a check — of the standing root
        await ControlClient.WaitUntilAsync(() => sc.App.Updates.State == UpdateService.Status.Error, CancellationToken.None, 10_000); // #210: a blank-root announcement vouches for no root and this client has no key pinned — the check fails closed…
        Assert.Equal(0, sc.FetchesOf(MovedRoot));                                                                                                          // nothing else was fetched
        AssertSettingsFile(sc, ServerRoot);                                                                                                                // the source was never cleared…
        Assert.Null(sc.App.Updates.Update);                                                                                                                // …but the standing offer drops with its last vouch (RejectOffer discipline)
        Assert.Contains("connect to your server once", sc.App.Updates.Error);                                                                              // the fix is named right in the message
    }

    [Fact]
    public async Task An_Announcement_Naming_The_Already_Stored_Root_Still_Triggers_The_Check()
    {
        await using var sc = new Scenario();
        sc.Start(Announcement(Announced, ServerRoot), _ => TestManifests.Json(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "aa")), ServerRoot); // the root was learned from a previous connect
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(ServerRoot) >= 1, CancellationToken.None, 10_000);

        await sc.ConnectAsync();
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(ServerRoot) >= 2, CancellationToken.None, 10_000); // the announcement still woke a check

        AssertSettingsFile(sc, ServerRoot);                       // the same root changed nothing in the file…
        Assert.Equal(TunnelState.Connected, sc.App.Engine.State); // …and the quiet announcement did not hurt the session
    }

    /// <summary>Plan #38 "HTTP sources" (kept by plan #53): the connected server's own (cleartext) root is stored as the source and
    /// its manifest offers the very version the server announces — the manifest hash must match the announced one for this RID. A
    /// swapped hash is an Error naming the mismatch with nothing to download; an agreeing manifest lands its offer — which a session
    /// end then leaves standing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_Connected_Servers_Http_Source_Is_Cross_Checked_Against_The_Announced_Hash(bool tampered)
    {
        await using var sc = new Scenario();
        var manifestSha = tampered ? new string('b', 64) : AnnouncedSha;
        sc.Start(Announcement(Announced, ServerRoot), url => url == UpdateFeeds.OfficialRoot + "manifest.json"
            ? TestManifests.Json(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "aa")) // spec #378: the start-of-life check falls back to the official feed — answered not-newer so nothing lands or rejects before the connect
            : TestManifests.Json(Announced, ("linux-x64", "idnet-client-linux-x64", manifestSha))); // no source yet: the connect stores the server's http root

        await sc.ConnectAsync();
        await ControlClient.WaitUntilAsync(() => sc.App.Updates.State != UpdateService.Status.UpToDate, CancellationToken.None, 10_000);
        Assert.Equal(ServerRoot, sc.App.UpdateSettings.Source);

        if (tampered)
        {
            Assert.Equal(UpdateService.Status.Error, sc.App.Updates.State);
            var error = sc.App.Updates.Error!;
            Assert.Contains("sha256 mismatch", error);
            Assert.Contains(manifestSha, error);   // what the manifest claims…
            Assert.Contains(AnnouncedSha, error);  // …against what the server announced
            Assert.Null(sc.App.Updates.Update);     // nothing landed…
            Assert.Null(sc.App.Updates.StagedFile);
            Assert.Null(await sc.App.Updates.DownloadAsync()); // …so the Download button has nothing to fetch
            Assert.Contains("nothing to download", sc.App.Updates.Error);
        }
        else
        {
            Assert.Equal(UpdateService.Status.UpdateAvailable, sc.App.Updates.State);
            Assert.Equal(new UpdateService.Available(Announced, AnnouncedSha, $"{ServerRoot}{Announced}/idnet-client-linux-x64", Size: 7), sc.App.Updates.Update); // Size = 7: the fixed artifact size the shared TestManifests builder stamps (spec #278 carry)

            await sc.App.Engine.DisconnectAsync(); // the session ends…
            await ControlClient.WaitUntilAsync(() => sc.App.Engine.State == TunnelState.Idle, CancellationToken.None, 10_000);
            await Task.Delay(300);
            Assert.Equal(UpdateService.Status.UpdateAvailable, sc.App.Updates.State); // …and the standing offer survives it
        }
    }

    // ---- issue #40: the announced mesh root end to end, over the real transport (no fetch seam) ---------------------------

    private const string MeshAlias = "127.0.0.2";                        // stands in for the server node's overlay IP the web host's mesh listener binds
    private const string OldDlRoot = "http://127.0.0.4:8789/downloads/"; // the pre-#40 dedicated downloads port — nothing listens there any more

    /// <summary>A connected desktop client with no update source: the server (--web --dl, no public source) announces the mesh root
    /// of its web host; the client stores it as THE update source, its real manifest fetch finds the newer published
    /// release, the announcement cross-check agrees, and the artifact is downloaded from the mesh listener and hash-verified.</summary>
    [Fact]
    public async Task The_Announced_Mesh_Root_Becomes_The_Source_Is_Checked_And_Its_Artifact_Downloaded_From_The_Mesh_Listener()
    {
        if (!LoopAliasAvailable(MeshAlias))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        var artifact = new byte[200_000]; // larger than one 80 KiB read buffer — the streamed hash crosses chunk boundaries
        for (int i = 0; i < artifact.Length; i++)
        {
            artifact[i] = (byte)(i * 31 % 251);
        }

        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(artifact)).ToLowerInvariant();
        await using var sc = new Scenario();
        sc.StartMeshServed(IPAddress.Parse(MeshAlias), Announced, artifact, _ => { }); // no source yet
        sc.App.Updates.TempDirectory = sc.Dir;

        await sc.ConnectAsync(); // registration announces the mesh root → stored as the source, checked over HTTP at once
        await ControlClient.WaitUntilAsync(() => sc.App.Updates.State != UpdateService.Status.UpToDate, CancellationToken.None, 20_000);

        var root = sc.MeshRoot;
        Assert.StartsWith($"http://{MeshAlias}:", root);
        AssertSettingsFile(sc, root); // the announced root is the persisted source
        Assert.Equal(UpdateService.Status.UpdateAvailable, sc.App.Updates.State); // not Error: the cross-check below agreed
        Assert.Equal(new UpdateService.Available(Announced, sha, $"{root}{Announced}/idnet-client-linux-x64", artifact.Length), sc.App.Updates.Update); // Size carries the real publisher's declared artifact size (spec #278) — the download cap below holds the stream to it
        var announcement = sc.App.Updates.LastAnnouncement!; // the cross-check applied: same root and version as the offer, same hash
        Assert.Equal(root, announcement.BaseUrl);
        Assert.Equal(Announced, announcement.Version);
        Assert.Equal(sha, announcement.Artifacts["linux-x64"]);

        var staged = await sc.App.Updates.DownloadAsync(); // the Download button: a real GET from the mesh listener, hashed as it streams
        Assert.NotNull(staged);
        Assert.Null(sc.App.Updates.Error);
        Assert.Equal(artifact, await File.ReadAllBytesAsync(staged));
        Assert.Equal(staged, sc.App.Updates.StagedFile);
        Assert.Equal(UpdateService.Status.UpdateAvailable, sc.App.Updates.State);
    }

    /// <summary>A client whose persisted source still points at a pre-#40 server's dedicated :8789 downloads port. Registering
    /// with that server announces its mesh root — the stored source is replaced and the woken check reaches the new root.</summary>
    [Fact]
    public async Task A_Stored_8789_Source_Is_Replaced_By_The_Announced_Mesh_Root()
    {
        if (!LoopAliasAvailable(MeshAlias))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        await using var sc = new Scenario();
        sc.StartMeshServed(IPAddress.Parse(MeshAlias), Announced, [1, 2, 3, 4, 5], settings => settings.SetSource(OldDlRoot));
        Assert.Equal(OldDlRoot, sc.App.UpdateSettings.Source);

        await sc.ConnectAsync();
        await ControlClient.WaitUntilAsync(() => sc.App.Updates.State == UpdateService.Status.UpdateAvailable, CancellationToken.None, 20_000); // only the mesh root can offer — :8789 refuses

        AssertSettingsFile(sc, sc.MeshRoot); // the announced root replaced the stored source
        Assert.StartsWith(sc.MeshRoot, sc.App.Updates.Update!.Url);
    }

    /// <summary>Escape clause (as in MeshListenerWebApiTests): Linux and Windows bind any 127.0.0.x unprivileged; macOS only
    /// explicitly aliased lo0 addresses — probe once, skip the mesh-root tests when absent.</summary>
    private static bool LoopAliasAvailable(string ip)
    {
        try
        {
            var probe = new TcpListener(IPAddress.Parse(ip), 0);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    // The server web host only needs an IClientAdmin for its plumbing — no admin surface is hit here.
    private sealed class StubClientAdmin : IdNet.Core.Coordination.IClientAdmin
    {
        public IdNet.Core.Coordination.ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<IdNet.Core.Coordination.ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }

    /// <summary>update-settings.json on disk carries <c>"source": root</c> and the spec #378 feed epoch — and none of the legacy list keys survived the save.</summary>
    private static void AssertSettingsFile(Scenario sc, string root)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(sc.SettingsPath));
        Assert.Equal(root, doc.RootElement.GetProperty("source").GetString());
        Assert.Equal(["autoUpdate", "source", "feedEpoch"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToList());
    }

    private static int FreeLoopbackPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    /// <summary>Minimal recording platform (the supervisor-fixture pattern): loopback TUN pair so sessions start, everything else no-op.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        public string Name => "recording";
        public ITun CreateTun() => LoopbackTun.CreatePair().A;
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => null;
        public void SetupExitNodeNat() { }
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) { }
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) { }
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) { }
        public void AddTunnelRoute(IPAddress d) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
