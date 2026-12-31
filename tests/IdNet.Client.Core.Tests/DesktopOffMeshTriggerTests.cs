using System.Collections.Concurrent;
using System.Net;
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

/// <summary>The desktop update-check trigger loop (plan #28; official feed only since spec #461): one long-lived task in
/// DesktopApp runs UpdateService.CheckAsync against the official feed (<see cref="UpdateFeeds.OfficialRoot"/>) once at
/// start, on an injected periodic cadence and on a manual press — never stacking checks. Fetches are observed through the
/// manifest fetcher seam wired straight through the ctor, so even the start-of-life check lands in the recorder. The POST
/// /api/update/check half drives the real HTTP surface (ephemeral port + token, the UpdateWebApiTests pattern).</summary>
public class DesktopOffMeshTriggerTests
{
    private const string Newer = "2099.12.31.235959"; // strictly newer than any real stamp (and than a dev build's "dev")
    private const string OfficialManifest = UpdateFeeds.OfficialRoot + "manifest.json";

    /// <summary>One DesktopApp per scenario over temp paths with the recorder + interval seams injected; Dispose stops every long-lived task.
    /// <paramref name="manifest"/> answers per manifest URL (default: a newer linux-x64 release signed with the suite's stand-in release
    /// key — every check lands an offer); <paramref name="offMeshChecker"/> rides the ctor seam (assigned BEFORE the trigger task starts)
    /// so the start-of-life check already runs the platform checker instead of the service's own.</summary>
    private static DesktopApp NewApp(string dir, TimeSpan interval, ConcurrentQueue<string> fetched, Func<string, string?>? manifest = null, Func<Task>? offMeshChecker = null)
    {
        var app = TestClientApp.Create(
            Path.Combine(dir, "profiles.json"), Path.Combine(dir, "stats.json"),
            Path.Combine(dir, "routing.json"),
            updateSettingsPath: Path.Combine(dir, "update-settings.json"), connectionStatePath: Path.Combine(dir, "connection-state.json"),
            updateCheckInterval: interval, // tests never wait on production's ~6 h cadence
            manifestFetcher: url =>
            {
                fetched.Enqueue(url);
                return Task.FromResult(manifest is null ? TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", "aa")) : manifest(url));
            },
            offMeshChecker: offMeshChecker);
        app.Updates.RidProvider = () => "linux-x64";
        return app;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Idle_App_Runs_Exactly_One_Check_Of_The_Official_Feed_Shortly_After_Start()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-update-trigger-").FullName;
        DesktopApp? app = null; // owns the long-lived trigger task — disposed with the scenario, before the temp dir goes away
        try
        {
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromSeconds(30), fetched); // 30 s period: only the start-of-life check can fire inside this window

            await ControlClient.WaitUntilAsync(() => !fetched.IsEmpty, CancellationToken.None, 10_000); // one check ran shortly after start…
            Assert.Equal([OfficialManifest], fetched.ToArray());                                          // …exactly one so far, at the official feed
            await Task.Delay(200);                                                                        // margin beat — a beat of margin — nothing else may have stacked onto it
            Assert.Single(fetched);
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Legacy_Source_In_Update_Settings_Is_Dropped_And_The_First_Check_Fetches_The_Official_Manifest()
    {
        // Spec #461 acceptance: an epoch-1 file still naming a server's downloads root loads, drops the source, persists
        // feedEpoch 2 on the spot, and the start-of-life check reads the official feed — never the old root.
        var dir = Directory.CreateTempSubdirectory("idnet-update-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            var settingsPath = Path.Combine(dir, "update-settings.json");
            File.WriteAllText(settingsPath, """{"autoUpdate":true,"source":"https://srv/downloads/","feedEpoch":1}""");
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromSeconds(30), fetched, _ => TestManifests.SignedJson(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "aa")));

            using (var doc = JsonDocument.Parse(File.ReadAllText(settingsPath)))
            {
                Assert.Equal(["autoUpdate", "feedEpoch"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToList()); // source gone from disk…
                Assert.Equal(2, doc.RootElement.GetProperty("feedEpoch").GetInt32());                                      // …the epoch stamped at once
                Assert.True(doc.RootElement.GetProperty("autoUpdate").GetBoolean());                                       // the switch survives the migration
            }

            await ControlClient.WaitUntilAsync(() => !fetched.IsEmpty, CancellationToken.None, 10_000);
            Assert.Equal(OfficialManifest, fetched.ToArray()[0]);
            Assert.DoesNotContain(fetched.ToArray(), u => u.StartsWith("https://srv/", StringComparison.Ordinal));
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Periodic_Timer_Rechecks_Again_On_Its_Window()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-update-trigger-").FullName;
        DesktopApp? app = null;
        try
        {
            var fetched = new ConcurrentQueue<string>();
            app = NewApp(dir, TimeSpan.FromMilliseconds(150), fetched); // tiny injected interval: several periods fit in the wait below

            await ControlClient.WaitUntilAsync(() => fetched.Count >= 3, CancellationToken.None, 10_000); // start check + at least two periodic re-fires…
            Assert.All(fetched.ToArray(), url => Assert.Equal(OfficialManifest, url));                    // …all of them aimed at the official feed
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_Update_Check_Lands_The_Official_Feeds_Offer_And_Get_Mirrors_It()
    {
        await using var fx = new Fixture();
        await ControlClient.WaitUntilAsync(() => fx.App.Updates.State == UpdateService.Status.UpdateAvailable, CancellationToken.None, 10_000); // the start-of-life check lands the offer…

        var res = await fx.SendAsync(HttpMethod.Post, "/api/update/check"); // …and "check now" through the real HTTP surface…
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("update-available", body.GetProperty("state").GetString()); // …answers with the offer — same snapshot body as GET…
        Assert.Equal(Newer, body.GetProperty("version").GetString());
        Assert.Equal($"{UpdateFeeds.OfficialRoot}{Newer}/idnet-client-linux-x64", body.GetProperty("url").GetString());
        Assert.Equal(UpdateFeeds.OfficialRoot, body.GetProperty("source").GetString()); // the one source, read-only
        Assert.False(body.TryGetProperty("sourceInsecure", out _));
        Assert.All(fx.Fetched.ToArray(), url => Assert.Equal(OfficialManifest, url));

        var getRes = await fx.SendAsync(HttpMethod.Get, "/api/update"); // …and the subsequent GET shows it too
        var get = JsonDocument.Parse(await getRes.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("update-available", get.GetProperty("state").GetString());
        Assert.Equal($"{UpdateFeeds.OfficialRoot}{Newer}/idnet-client-linux-x64", get.GetProperty("url").GetString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_OffMeshChecker_Override_Replaces_The_Service_Check()
    {
        // Plan #28 task 06 (Android's wiring): a platform checker rides the SAME trigger loop instead of UpdateService's own check —
        // the checker rides the ctor seam (assigned BEFORE the trigger task starts, so even the start-of-life cycle runs the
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

/// <summary>Spec #461 with a REAL live session (DesktopApp → Engine → CoordinationServer on loopback, the
/// DesktopAlwaysSealedTests fixture): an <c>update-notify</c> frame an old server would push mid-session is parsed and
/// ignored — the session stays up, update-settings.json never gains a source, no check is woken, and the next check
/// still fetches the official feed's manifest only. Manifests are answered through the manifest fetcher seam.</summary>
[Collection("engine-session")] // runs a real Engine/DesktopApp but shares no process-wide static (spec #617 inventory) — the engine-only lane
public sealed class DesktopOldServerFramesSessionTests
{
    private const string OldRoot = "https://srv/downloads/";

    private sealed class Scenario : IAsyncDisposable
    {
        public readonly string Dir = Directory.CreateTempSubdirectory("idnet-update-session-").FullName;
        public readonly ConcurrentQueue<string> Fetched = new();
        public MeshServerFixture Fx = null!;
        public DesktopApp App = null!;
        public string SettingsPath => Path.Combine(Dir, "update-settings.json");

        public void Start()
        {
            Fx = MeshServerFixture.Create();
            var (cfg, _) = Fx.Mint("update-src");
            var profile = ProfileStore.FromClientConfig(cfg with { TcpPort = Fx.Server.TcpPort, UdpPort = Fx.Server.UdpPort });
            ProfileStore.Save([profile], profile.Id, Path.Combine(Dir, "profiles.json"));

            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), new RecordingPlatform(),
                updateSettingsPath: SettingsPath, connectionStatePath: Path.Combine(Dir, "connection-state.json"),
                updateCheckInterval: TimeSpan.FromHours(6), // no timer fire inside a test: every check below is the start one or a manual press
                manifestFetcher: url => { Fetched.Enqueue(url); return Task.FromResult<string?>(TestManifests.SignedJson(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "aa"))); });
            App.Updates.RidProvider = () => "linux-x64";
            App.Engine.DohProviderRoutesStatePath = Path.Combine(Dir, "doh-routes.json");
            App.Engine.LocalExitStatePath = Path.Combine(Dir, "local-exit.json");
            App.Engine.ProviderHostResolver = _ => [];
        }

        public async Task ConnectAsync()
        {
            Assert.Null(App.RequestConnect());
            await ControlClient.WaitUntilAsync(() => App.Engine.State == TunnelState.Connected, CancellationToken.None, 20_000);
        }

        public async ValueTask DisposeAsync()
        {
            if (App is not null)
            {
                await App.Engine.DisconnectAsync();
                App.Engine.Shutdown();
                App.Dispose();
            }

            if (Fx is not null)
            {
                await Fx.DisposeAsync();
            }

            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Old_Servers_Update_Notify_Changes_No_Source_Wakes_No_Check_And_The_Next_Check_Reads_The_Official_Feed()
    {
        await using var sc = new Scenario();
        sc.Start();
        await ControlClient.WaitUntilAsync(() => !sc.Fetched.IsEmpty, CancellationToken.None, 10_000); // the start-of-life check
        await sc.ConnectAsync();
        var before = sc.Fetched.Count;

        sc.Fx.Server.SendToAll(new UpdateNotify
        {
            Announcement = new UpdateAnnouncement { Version = "2099.12.31.235959", BaseUrl = OldRoot, Artifacts = new Dictionary<string, string> { ["linux-x64"] = new string('e', 64) } },
        });
        await Task.Delay(500); // margin beat — a woken check would land well inside this window

        Assert.Equal(TunnelState.Connected, sc.App.Engine.State); // the frame parsed and the session carried on
        Assert.Equal(before, sc.Fetched.Count);                   // no check was woken by it
        Assert.Equal(UpdateService.Status.UpToDate, sc.App.Updates.State);
        if (File.Exists(sc.SettingsPath)) // a fresh machine keeps no file at all until a save — either way no source lands on disk
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(sc.SettingsPath));
            Assert.False(doc.RootElement.TryGetProperty("source", out _));
        }

        await sc.App.CheckForUpdatesNowAsync(); // the next check…
        Assert.All(sc.Fetched.ToArray(), url => Assert.Equal(UpdateFeeds.OfficialRoot + "manifest.json", url)); // …and every one before it: the official feed only
        Assert.True(sc.Fetched.Count > before);
    }

    /// <summary>Minimal recording platform (the supervisor-fixture pattern): loopback TUN pair so sessions start, everything else no-op.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        public string Name => "recording";
        public ITun CreateTun() => LoopbackTun.CreatePair().A;
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) { }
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
        public void AddTunnelPrefixRoute(string cidr) { }
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
