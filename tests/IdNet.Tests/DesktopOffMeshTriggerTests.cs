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
using Xunit;

namespace IdNet.Tests;

/// <summary>The desktop update-check trigger loop (plan #28; single selected source since plan client-update-sources #38): one
/// long-lived task in DesktopApp runs UpdateService.CheckAsync against the SELECTED source once at start, on an injected periodic
/// cadence and right away when the selection changes — no fetch at all without a selected source, never stacking checks. The
/// sources are seeded through the real <see cref="UpdateSettings"/> file before the app opens; fetches are observed through the
/// manifest fetcher seam wired straight through the ctor, so even the start-of-life check lands in the recorder. The POST
/// /api/update/check half drives the real HTTP surface (ephemeral port + token, the UpdateWebApiTests pattern).</summary>
public class DesktopOffMeshTriggerTests
{
    private const string Newer = "2099.12.31.235959"; // strictly newer than any real stamp (and than a dev build's "dev")
    private const string SourceA = "https://dl-a.example.test/downloads/";
    private const string SourceB = "https://dl-b.example.test/downloads/";

    /// <summary>update-settings.json carrying these manual sources, the first one selected (first added auto-selects) — written BEFORE
    /// the app opens so its start-of-life check already sees the selection.</summary>
    private static void SeedSources(string dir, params string[] urls)
    {
        var settings = new UpdateSettings(Path.Combine(dir, "update-settings.json"));
        foreach (var url in urls)
        {
            settings.Add(url);
        }
    }

    /// <summary>One DesktopApp per scenario over temp paths with the recorder + interval seams injected; Dispose stops every long-lived task.
    /// <paramref name="manifest"/> answers per manifest URL (default: a newer linux-x64 release — every check of a selected source lands an offer).</summary>
    private static DesktopApp NewApp(string dir, TimeSpan interval, ConcurrentQueue<string> fetched, Func<string, string?>? manifest = null) => new(
        Path.Combine(dir, "profiles.json"), Path.Combine(dir, "stats.json"),
        Path.Combine(dir, "rules.json"), Path.Combine(dir, "port-forwards.json"), Path.Combine(dir, "routing.json"),
        updateSettingsPath: Path.Combine(dir, "update-settings.json"), connectionStatePath: Path.Combine(dir, "connection-state.json"),
        updateCheckInterval: interval, // tests never wait on production's ~6 h cadence
        manifestFetcher: url =>
        {
            fetched.Enqueue(url);
            return Task.FromResult(manifest is null ? TestManifests.Json(Newer, ("linux-x64", "idnet-client-linux-x64", "aa")) : manifest(url));
        })
    { Updates = { RidProvider = () => "linux-x64" } }; // deterministic RID on any test host (internal seam)

    [Fact]
    public async Task Idle_App_Runs_Exactly_One_Check_Of_The_Selected_Source_Shortly_After_Start()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-update-trigger-").FullName;
        DesktopApp? app = null; // owns the long-lived trigger task — disposed with the scenario, before the temp dir goes away
        try
        {
            SeedSources(dir, SourceA);
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromSeconds(30), fetched); // 30 s period: only the start-of-life check can fire inside this window

            await ControlClient.WaitUntilAsync(() => !fetched.IsEmpty, CancellationToken.None, 10_000); // one check ran shortly after start…
            Assert.Equal([SourceA + "manifest.json"], fetched.ToArray());                                 // …exactly one so far, at the selected source
            await Task.Delay(200);                                                                        // a beat of margin — nothing else may have stacked onto it
            Assert.Single(fetched);
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task No_Selected_Source_Means_Zero_Fetches()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-update-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromMilliseconds(100), fetched); // empty source list; tiny interval — several periodic cycles pass below

            await Task.Delay(500);
            await app.CheckForUpdatesNowAsync(); // the manual press too

            Assert.Empty(fetched); // no selection → no request at all (no host fallback leg)
            Assert.Equal(UpdateService.Status.UpToDate, app.Updates.State);
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Selecting_Another_Source_Resets_The_Standing_Offer_And_Checks_The_New_Source_At_Once()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-update-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            var fetched = new ConcurrentQueue<string>();
            // A publishes a newer release for this RID; B publishes only this build's own stamp — nothing to offer from B.
            app = NewApp(dir, TimeSpan.FromHours(6), fetched, url => url == SourceA + "manifest.json"
                ? TestManifests.Json(Newer, ("linux-x64", "idnet-client-linux-x64", "aa"))
                : TestManifests.Json(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "bb")));

            app.UpdateSettings.Add(SourceA); // the first source auto-selects → checked at once (added after the RID seam is pinned)
            app.UpdateSettings.Add(SourceB); // a second source keeps the selection — no reset, no extra check needed
            await ControlClient.WaitUntilAsync(() => app.Updates.State == UpdateService.Status.UpdateAvailable, CancellationToken.None, 10_000);
            Assert.StartsWith(SourceA, app.Updates.Update!.Url); // A's offer stands

            app.UpdateSettings.Select(SourceB); // the user picks B (the web route calls exactly this)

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
            SeedSources(dir, SourceA);
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromMilliseconds(150), fetched); // tiny injected interval: several periods fit in the wait below

            await ControlClient.WaitUntilAsync(() => fetched.Count >= 3, CancellationToken.None, 10_000); // start check + at least two periodic re-fires…
            Assert.All(fetched.ToArray(), url => Assert.Equal(SourceA + "manifest.json", url));            // …all of them aimed at the selected source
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
    public async Task Post_Update_Check_Lands_The_Selected_Sources_Offer_And_Get_Mirrors_It()
    {
        await using var fx = new Fixture();
        fx.App.UpdateSettings.Add(SourceA); // selected → its own immediate check lands the offer…
        await ControlClient.WaitUntilAsync(() => fx.App.Updates.State == UpdateService.Status.UpdateAvailable, CancellationToken.None, 10_000);

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/check"); // …and "check now" through the real HTTP surface…
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("update-available", body.GetProperty("state").GetString()); // …answers with the offer — same snapshot body as GET…
        Assert.Equal(Newer, body.GetProperty("version").GetString());
        Assert.Equal($"{SourceA}{Newer}/idnet-client-linux-x64", body.GetProperty("url").GetString());
        Assert.All(fx.Fetched.ToArray(), url => Assert.Equal(SourceA + "manifest.json", url));

        var getRes = await fx.SendAsync(HttpMethod.Get, "/api/update"); // …and the subsequent GET shows it too
        var get = JsonDocument.Parse(await getRes.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("update-available", get.GetProperty("state").GetString());
        Assert.Equal($"{SourceA}{Newer}/idnet-client-linux-x64", get.GetProperty("url").GetString());
    }

    [Fact]
    public async Task An_OffMeshChecker_Override_Replaces_The_Service_Check()
    {
        // Plan #28 task 06 (Android's wiring): a platform checker rides the SAME trigger loop instead of UpdateService's own check. No source
        // seeded here — even a pre-override service cycle costs zero fetches, so every observed probe is the override's.
        var dir = Directory.CreateTempSubdirectory("idnet-update-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            var fetched = new ConcurrentQueue<string>();
            int probes = 0;
            app = NewApp(dir, TimeSpan.FromMilliseconds(150), fetched); // tiny interval: periodic cycles fire through whichever path won the start race
            app.OffMeshChecker = () => { Interlocked.Increment(ref probes); return Task.CompletedTask; };

            await ControlClient.WaitUntilAsync(() => Volatile.Read(ref probes) >= 2, CancellationToken.None, 10_000); // the loop drives the platform checker, repeatedly

            Assert.Empty(fetched); // UpdateService's own fetcher NEVER ran — with an override standing the trigger replaces that check, never doubles up
            Assert.Equal(UpdateService.Status.UpToDate, app.Updates.State); // and nothing landed in the desktop service either
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }
}

/// <summary>Plan client-update-sources #38 with a REAL live session (DesktopApp → Engine → CoordinationServer on loopback, the
/// DesktopAlwaysSealedTests fixture): the server's announcement (registration and update-notify) upserts that server's source —
/// keyed by the profile's server key — into update-settings.json and wakes an immediate check of the SELECTED source, but never
/// lands an offer itself; the selected source's manifest is the only origin while a session is live, and a session end no longer
/// resets the standing offer. Manifests are answered through the manifest fetcher seam.</summary>
[Collection("engine-session")] // runs a real Engine against a live CoordinationServer — serialized with the other engine classes
public sealed class DesktopUpdateSourceSessionTests
{
    private const string Announced = "2099.12.31.235959";   // what the connected server announces — newer than any real stamp
    private const string ANewer = "2099.06.01.120000";      // what source A publishes later — also strictly newer than this build
    private const string ServerRoot = "http://203.0.113.7:8789/downloads/";   // the server's announced BaseUrl (TEST-NET-3, never dialed: fetches go through the seam)
    private const string MovedRoot = "http://198.51.100.9:8789/downloads/";   // the same server after its address / public update source moved
    private const string SourceA = "https://dl-a.example.test/downloads/";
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
        public string ServerKey = "";
        public string SettingsPath => Path.Combine(Dir, "update-settings.json");

        /// <summary>Starts the server (announcing <paramref name="announcement"/>), seeds <paramref name="sources"/> (first = selected),
        /// stores the minted profile as the active one and opens the app; nothing connects yet.</summary>
        public void Start(UpdateAnnouncement announcement, Func<string, string?> manifest, params string[] sources) =>
            Start(() => announcement, manifest, (settings, _) =>
            {
                foreach (var s in sources)
                {
                    settings.Add(s);
                }
            });

        /// <summary>The core of the overload above: the server announces whatever <paramref name="announcement"/> resolves per
        /// registration; <paramref name="seed"/> writes update-settings.json (given the profile's server key) before the app opens.
        /// A null <paramref name="manifest"/> leaves the production manifest fetcher (a real HTTP GET) in place.</summary>
        public void Start(Func<UpdateAnnouncement?> announcement, Func<string, string?>? manifest, Action<UpdateSettings, string> seed)
        {
            Fx = MeshServerFixture.Create(updateAnnouncement: announcement);
            var (cfg, _) = Fx.Mint("update-src");
            ServerKey = cfg.ServerPubHex;
            var profile = ProfileStore.FromClientConfig(cfg with { TcpPort = Fx.Server.TcpPort, UdpPort = Fx.Server.UdpPort });
            ProfileStore.Save([profile], profile.Id, Path.Combine(Dir, "profiles.json"));

            seed(new UpdateSettings(SettingsPath), ServerKey);

            App = new DesktopApp(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "rules.json"), Path.Combine(Dir, "port-forwards.json"), Path.Combine(Dir, "routing.json"), new RecordingPlatform(),
                updateSettingsPath: SettingsPath, connectionStatePath: Path.Combine(Dir, "connection-state.json"),
                updateCheckInterval: TimeSpan.FromHours(6), // no timer fire inside a test: every check below is event-driven
                manifestFetcher: manifest is null ? null : url => { Fetched.Enqueue(url); return Task.FromResult(manifest(url)); });
            App.Updates.RidProvider = () => "linux-x64";
            App.Engine.CapturedDomainsPath = Path.Combine(Dir, "captured-domains.json"); // keep engine-side state out of the real user config dir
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
        public void StartMeshServed(IPAddress meshIp, string version, byte[] artifact, Action<UpdateSettings, string> seed)
        {
            var dlDir = Path.Combine(Dir, "server-downloads");
            var publisher = new IdNet.Server.Web.ReleasePublisher(dlDir);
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
    public async Task Selected_Source_Is_The_Only_Origin_While_A_Session_Is_Live_And_Session_End_Keeps_The_Offer()
    {
        await using var sc = new Scenario();
        var aManifest = TestManifests.Json(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "aa")); // A lists nothing newer than this build
        const string aSha = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
        sc.Start(Announcement(Announced, ServerRoot),
            url => url == SourceA + "manifest.json" ? Volatile.Read(ref aManifest)
                 : TestManifests.Json(Announced, ("linux-x64", "idnet-client-linux-x64", "ee")), // the server's own root WOULD offer — it must never be consulted while A is selected
            SourceA);
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(SourceA) >= 1, CancellationToken.None, 10_000); // start-of-life check

        await sc.ConnectAsync(); // registration carries the newer announcement…
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(SourceA) >= 2 && sc.App.UpdateSettings.Sources.Count == 2, CancellationToken.None, 10_000); // …which added the server's source and woke a check of A
        await Task.Delay(200); // let that check settle

        Assert.Equal(SourceA, sc.App.UpdateSettings.SelectedSource);             // an existing selection is never moved by a connect
        Assert.Equal(UpdateService.Status.UpToDate, sc.App.Updates.State);      // the announced newer version is NOT an offer — A does not list it
        Assert.Null(sc.App.Updates.Update);
        Assert.Equal(Announced, sc.App.Updates.LastAnnouncement?.Version);      // it is only recorded
        Assert.Equal(0, sc.FetchesOf(ServerRoot));                               // and the server's root was never fetched

        Volatile.Write(ref aManifest, TestManifests.Json(ANewer, ("linux-x64", "idnet-client-linux-x64", aSha))); // A publishes a strictly newer release…
        sc.Fx.Server.SendToAll(new UpdateNotify { Announcement = Announcement("2099.12.31.235958", ServerRoot) }); // …and the next update-notify wakes a check of A
        await ControlClient.WaitUntilAsync(() => sc.App.Updates.State == UpdateService.Status.UpdateAvailable, CancellationToken.None, 10_000);

        Assert.Equal(TunnelState.Connected, sc.App.Engine.State);   // with the session live all along
        var offer = sc.App.Updates.Update!;
        Assert.Equal(ANewer, offer.Version);
        Assert.Equal(aSha, offer.Sha256);                            // A's hash — not the announcement's
        Assert.Equal($"{SourceA}{ANewer}/idnet-client-linux-x64", offer.Url);

        await sc.App.Engine.DisconnectAsync(); // the session ends…
        await ControlClient.WaitUntilAsync(() => sc.App.Engine.State == TunnelState.Idle, CancellationToken.None, 10_000);
        await Task.Delay(300);
        Assert.Equal(UpdateService.Status.UpdateAvailable, sc.App.Updates.State); // …and the standing offer survives it
        Assert.Equal(offer, sc.App.Updates.Update);
    }

    [Fact]
    public async Task An_Announcement_Upserts_The_Servers_Source_And_Triggers_An_Immediate_Check()
    {
        await using var sc = new Scenario();
        sc.Start(Announcement(Announced, ServerRoot), _ => TestManifests.Json(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "aa"))); // empty list
        await Task.Delay(300);
        Assert.Empty(sc.Fetched); // no source yet → the start-of-life check fetched nothing

        await sc.ConnectAsync(); // registration announces ServerRoot → added, auto-selected (the list had no selection), checked at once
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(ServerRoot) >= 1, CancellationToken.None, 10_000);
        AssertSettingsFile(sc, ServerRoot);

        sc.Fx.Server.SendToAll(new UpdateNotify { Announcement = Announcement(Announced, MovedRoot) }); // the server's root moved: update-notify
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(MovedRoot) >= 1, CancellationToken.None, 10_000); // the moved root is checked right away (6 h timer)
        AssertSettingsFile(sc, MovedRoot); // the SAME entry updated in place, and the selection followed it
    }

    [Fact]
    public async Task An_Announced_Root_Already_Held_By_A_Manual_Source_Still_Triggers_The_Check()
    {
        await using var sc = new Scenario();
        sc.Start(Announcement(Announced, ServerRoot), _ => TestManifests.Json(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "aa")), ServerRoot); // the user added the same root by hand
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(ServerRoot) >= 1, CancellationToken.None, 10_000);

        await sc.ConnectAsync();
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(ServerRoot) >= 2, CancellationToken.None, 10_000); // the announcement still woke a check

        var only = Assert.Single(sc.App.UpdateSettings.Sources); // the clash was not stored as a second entry…
        Assert.Equal(UpdateSourceKind.Manual, only.Kind);
        Assert.Equal(TunnelState.Connected, sc.App.Engine.State); // …and the rejected upsert did not hurt the session
    }

    /// <summary>Plan #38 "HTTP sources": the connected server's own (cleartext) root is selected and its manifest offers the very
    /// version the server announces — the manifest hash must match the announced one for this RID. A swapped hash is an Error naming
    /// the mismatch with nothing to download; an agreeing manifest lands its offer.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_Connected_Servers_Http_Source_Is_Cross_Checked_Against_The_Announced_Hash(bool tampered)
    {
        await using var sc = new Scenario();
        var manifestSha = tampered ? new string('b', 64) : AnnouncedSha;
        sc.Start(Announcement(Announced, ServerRoot), _ => TestManifests.Json(Announced, ("linux-x64", "idnet-client-linux-x64", manifestSha))); // empty list: the connect auto-adds + selects the server's http root

        await sc.ConnectAsync();
        await ControlClient.WaitUntilAsync(() => sc.App.Updates.State != UpdateService.Status.UpToDate, CancellationToken.None, 10_000);
        Assert.Equal(ServerRoot, sc.App.UpdateSettings.SelectedSource);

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
            Assert.Equal(new UpdateService.Available(Announced, AnnouncedSha, $"{ServerRoot}{Announced}/idnet-client-linux-x64"), sc.App.Updates.Update);
        }
    }

    /// <summary>The cross-check applies only to the root the connected server announced: a selected source owned by another server,
    /// or added by hand, whose manifest lists the announced version under a different hash is not compared — its offer lands.</summary>
    [Theory]
    [InlineData(UpdateSourceKind.Manual)]
    [InlineData(UpdateSourceKind.Server)]
    public async Task A_Selected_Source_The_Connected_Server_Did_Not_Announce_Is_Not_Cross_Checked(UpdateSourceKind kind)
    {
        const string OtherRoot = "http://192.0.2.44:8789/downloads/"; // another server's cleartext root (TEST-NET-1, never dialed)
        var foreignSha = new string('c', 64);
        await using var sc = new Scenario();
        var seeded = new UpdateSettings(sc.SettingsPath); // selected before the app opens (first source auto-selects)
        if (kind == UpdateSourceKind.Manual)
        {
            seeded.Add(OtherRoot);
        }
        else
        {
            seeded.UpsertServer(new string('a', 64), OtherRoot);
        }

        sc.Start(Announcement(Announced, ServerRoot), _ => TestManifests.Json(Announced, ("linux-x64", "idnet-client-linux-x64", foreignSha)));
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(OtherRoot) >= 1, CancellationToken.None, 10_000); // start-of-life check, no announcement yet

        await sc.ConnectAsync(); // the announcement (same version, hash eee…) is recorded and wakes a re-check of OtherRoot
        await ControlClient.WaitUntilAsync(() => sc.FetchesOf(OtherRoot) >= 2, CancellationToken.None, 10_000);
        await Task.Delay(200); // let that check settle

        Assert.Equal(Announced, sc.App.Updates.LastAnnouncement?.Version);
        Assert.Equal(OtherRoot, sc.App.UpdateSettings.SelectedSource); // the connect added the server's root but kept the selection
        Assert.Equal(UpdateService.Status.UpdateAvailable, sc.App.Updates.State);
        Assert.Equal(new UpdateService.Available(Announced, foreignSha, $"{OtherRoot}{Announced}/idnet-client-linux-x64"), sc.App.Updates.Update);
        Assert.Equal(0, sc.FetchesOf(ServerRoot));
    }

    // ---- issue #40: the announced mesh root end to end, over the real transport (no fetch seam) ---------------------------

    private const string MeshAlias = "127.0.0.2";                        // stands in for the exit node's overlay IP the web host's mesh listener binds
    private const string OldDlRoot = "http://127.0.0.4:8789/downloads/"; // the pre-#40 dedicated downloads port — nothing listens there any more

    /// <summary>A connected desktop client with no update source: the server (--web --dl, no public source) announces the mesh root
    /// of its web host; the client adds it as the server's source and selects it, its real manifest fetch finds the newer published
    /// release, the announcement cross-check agrees, and the artifact is downloaded from the mesh listener and hash-verified.</summary>
    [Fact]
    public async Task The_Announced_Mesh_Root_Is_Added_Checked_And_Its_Artifact_Downloaded_From_The_Mesh_Listener()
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
        sc.StartMeshServed(IPAddress.Parse(MeshAlias), Announced, artifact, (_, _) => { }); // empty source list
        sc.App.Updates.TempDirectory = sc.Dir;

        await sc.ConnectAsync(); // registration announces the mesh root → added, auto-selected, checked over HTTP at once
        await ControlClient.WaitUntilAsync(() => sc.App.Updates.State != UpdateService.Status.UpToDate, CancellationToken.None, 20_000);

        var root = sc.MeshRoot;
        Assert.StartsWith($"http://{MeshAlias}:", root);
        AssertSettingsFile(sc, root); // the one server entry, keyed by the profile's server key, selected
        Assert.Equal(UpdateService.Status.UpdateAvailable, sc.App.Updates.State); // not Error: the cross-check below agreed
        Assert.Equal(new UpdateService.Available(Announced, sha, $"{root}{Announced}/idnet-client-linux-x64"), sc.App.Updates.Update);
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

    /// <summary>A client upgraded from a pre-#40 server: its selected server source still points at the dedicated :8789 downloads
    /// port. Registering with that server (same key) rewrites the entry in place to the announced mesh root — still selected, no
    /// second entry — and the woken check reaches the new root.</summary>
    [Fact]
    public async Task A_Selected_8789_Server_Source_Is_Rewritten_In_Place_To_The_Announced_Mesh_Root()
    {
        if (!LoopAliasAvailable(MeshAlias))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        await using var sc = new Scenario();
        sc.StartMeshServed(IPAddress.Parse(MeshAlias), Announced, [1, 2, 3, 4, 5], (settings, serverKey) => settings.UpsertServer(serverKey, OldDlRoot));
        Assert.Equal(OldDlRoot, sc.App.UpdateSettings.SelectedSource);

        await sc.ConnectAsync();
        await ControlClient.WaitUntilAsync(() => sc.App.Updates.State == UpdateService.Status.UpdateAvailable, CancellationToken.None, 20_000); // only the mesh root can offer — :8789 refuses

        AssertSettingsFile(sc, sc.MeshRoot); // the same server entry, rewritten in place; the selection followed it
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

    /// <summary>update-settings.json on disk holds exactly one server entry for <paramref name="root"/> keyed by the profile's server key, and selects it.</summary>
    private static void AssertSettingsFile(Scenario sc, string root)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(sc.SettingsPath));
        var entry = Assert.Single(doc.RootElement.GetProperty("sources").EnumerateArray().ToList());
        Assert.Equal(root, entry.GetProperty("url").GetString());
        Assert.Equal("server", entry.GetProperty("kind").GetString());
        Assert.Equal(sc.ServerKey, entry.GetProperty("serverKey").GetString());
        Assert.Equal(root, doc.RootElement.GetProperty("selectedSource").GetString());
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
        public void AddTunnelSubnet(string cidr) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void RemoveTunnelSubnet(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
