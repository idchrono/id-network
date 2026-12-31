using System.Net;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Core;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan #205 (service-mode --config re-import resurrected a deleted profile): <c>--config</c> is bootstrap-only —
/// it imports and connects ONLY into an empty profile store; once profiles.json holds anything it is authoritative and the
/// config is never read again (a deleted profile stays deleted across restarts, self-updates and reboots, and a one-time
/// join link is not burned again). Reconnect on later service starts is the desired-state restore from the store, and the
/// #148 cleanup-routing drain keeps running on EVERY service start, import or not. Real <see cref="ClientHost.RunAsync"/>
/// service runs (web off, stop-request seam) against the ServiceStartRoutingDrainTests-style recording platform — the
/// process-wide <see cref="ConfigPaths"/> override is why the class rides the engine-session collection. #279: every
/// assertion reads the recording platform and the on-disk store — test-owned state that no parallel suite can evict —
/// never the shared AppLog ring (a 500-line ring under load evicted even this class's own marker, and the wait then lost
/// its deadline); the drain lands on the platform synchronously right before the skip/import branch, so waiting for it
/// plus a grace that exits early on a WRONG dial replaces the log marker without weakening the regression guard.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class ServiceModeBootstrapTests : IDisposable
{
    private const string Binary = "idnet-client-test";
    private const string Usage = "idnet-client-test  start: profiles + web UI | cleanup-routing | -h | -v";

    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-svc-boot-").FullName;
    private readonly string? _prevConfigDir = ConfigPaths.OverrideDirectory;

    public void Dispose()
    {
        ConfigPaths.OverrideDirectory = _prevConfigDir;
        try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
    }

    /// <summary>First boot (today's behavior, preserved): an empty store imports --config, activates the profile and
    /// connects — the #148 drain still first, before the connect reaches the kernel.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task First_Boot_With_An_Empty_Store_Imports_Connects_And_Drains_First()
    {
        ConfigPaths.OverrideDirectory = _dir;
        var cfgPath = WriteConfig();
        var platform = new RecordingPlatform();

        var code = await RunService(cfgPath, platform, () => platform.Has("create-tun"));

        Assert.Equal(["cleanup-routing", "create-tun"], platform.Calls); // once each, the drain FIRST
        var (profiles, activeId) = ProfileStore.Load();
        var imported = Assert.Single(profiles); // the config became a stored profile…
        Assert.Equal("c1", imported.ClientId);
        Assert.Equal(imported.Id, activeId);    // …and it is the active selection
        Assert.Equal(0, code);
    }

    /// <summary>The issue's repro: the old profile was deleted, the store holds a DIFFERENT one, the unit still carries
    /// --config naming the deleted identity. A restart (self-update, crash, reboot) must not re-import it: profiles.json
    /// stays byte-identical, nothing dials — the skip proven by state (platform + store), #279.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Restart_With_A_Non_Empty_Store_Never_Reimports_The_Deleted_Profile()
    {
        ConfigPaths.OverrideDirectory = _dir;
        ProfileStore.Save([Stored("kept1", "kept-client", new string('c', 64))], "kept1");
        var cfgPath = WriteConfig(clientId: "deleted-old", nodeKey: new string('d', 64));
        var bytesBefore = File.ReadAllBytes(ConfigPaths.File("profiles.json"));
        var platform = new RecordingPlatform();

        var code = await RunService(cfgPath, platform, () => platform.Has("cleanup-routing"), settleMs: 2000);

        Assert.Equal(["cleanup-routing"], platform.Calls); // the drain still runs — but NO connect for the deleted identity
        Assert.Equal(bytesBefore, File.ReadAllBytes(ConfigPaths.File("profiles.json"))); // untouched: no resurrection, no selection steal
        Assert.Equal(0, code);
    }

    /// <summary>No churn for kept profiles: the store holds the --config profile itself plus another one that is active —
    /// a restart adds no duplicate, renames nothing and does not steal the selection back to the config's profile.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Restart_With_The_Config_Profile_Kept_Sees_No_Churn()
    {
        ConfigPaths.OverrideDirectory = _dir;
        ProfileStore.Save(
            [Stored("cfg1", "c1", new string('a', 64)), Stored("other", "other-client", new string('e', 64))],
            "other"); // the user's selection — the old re-import would have flipped it to the config's profile
        var cfgPath = WriteConfig(); // the same identity as "cfg1" (client id c1, node key a*64)
        var bytesBefore = File.ReadAllBytes(ConfigPaths.File("profiles.json"));
        var platform = new RecordingPlatform();

        var code = await RunService(cfgPath, platform, () => platform.Has("cleanup-routing"), settleMs: 2000);

        Assert.Equal(["cleanup-routing"], platform.Calls);
        Assert.Equal(bytesBefore, File.ReadAllBytes(ConfigPaths.File("profiles.json"))); // no duplicate, no rename, active id unchanged
        Assert.Equal(0, code);
    }

    /// <summary>Reconnect still works after the fix: the store holds the profile and a standing desire, --config is still
    /// on the unit — the import is skipped but the desired-state restore dials with the STORED profile (and keeps the
    /// desire for the next start, whatever this attempt's later outcome).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Restart_With_A_Standing_Desire_Restores_From_The_Store()
    {
        ConfigPaths.OverrideDirectory = _dir;
        ProfileStore.Save([Stored("p1", "c1", new string('a', 64))], "p1");
        new ConnectionStateStore().MarkConnected("p1"); // the desire from the previous process's life, found on disk at start
        var cfgPath = WriteConfig(clientId: "deleted-old", nodeKey: new string('d', 64)); // present but no longer read
        var platform = new RecordingPlatform();

        var code = await RunService(cfgPath, platform, () => platform.Has("create-tun"));

        Assert.Equal(["cleanup-routing", "create-tun"], platform.Calls); // skip the import, drain, then the restore dials
        Assert.Single(ProfileStore.Load().Profiles); // the skip proven by state: a re-import would have added the config's
        // "deleted-old" identity to the store BEFORE dialing — the import branch never ran (#279; was: an AppLog marker)
        var desire = new ConnectionStateStore(); // re-read the raw file: the restore kept the desire for the next start
        Assert.True(desire.ConnectOnStart);
        Assert.Equal("p1", desire.ProfileId);
        Assert.Equal(0, code);
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    /// <summary>#277: the import that consumes the join token also scrubs the artifact that carried it — the first boot
    /// (empty store) must hand the platform exactly one scrub; the token is one-time, a standing artifact must not keep it.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task First_Boot_Scrubs_The_One_Time_Bootstrap_Arg_From_The_Service_Artifact()
    {
        ConfigPaths.OverrideDirectory = _dir;
        var cfgPath = WriteConfig();
        var platform = new RecordingPlatform();

        var code = await RunService(cfgPath, platform, () => platform.Has("create-tun"));

        Assert.Equal(1, platform.ScrubCount); // once, and before the connect could have raced a restart
        Assert.Equal(0, code);
    }

    /// <summary>#277: nothing scrubs on a skipped re-import (store authoritative) — no write, no daemon-reload churn.
    /// (Kept apart from the corrupt-config case on purpose: that one exits 2 through the single-instance gate without
    /// the graceful teardown, so it runs below with the documented inert-channel opt-in and a fresh empty store.)</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Skipped_Reimport_Never_Scrubs()
    {
        ConfigPaths.OverrideDirectory = _dir;
        ProfileStore.Save([Stored("kept1", "kept-client", new string('c', 64))], "kept1");
        new ConnectionStateStore().MarkConnected("kept1"); // a standing desire so the skip dials — the state wait the #279 rewrite uses
        var cfgPath = WriteConfig(clientId: "deleted-old", nodeKey: new string('d', 64)); // present, but never read again
        var platform = new RecordingPlatform();

        var code = await RunService(cfgPath, platform, () => platform.Has("create-tun"), settleMs: 200); // the skip dials with the STORED profile (#279 state wait): once it dialed, the import — the scrub's only companion — is proven skipped

        Assert.Equal(0, code);
        Assert.Equal(0, platform.ScrubCount); // bootstrap already done — scrubbing is the import's companion, not every start's
    }

    /// <summary>#277: a broken <c>--config</c> exits before any import consumed a token — the artifact must keep its
    /// (still unburned) argument: the scrub belongs to the successful import, never to a failed fetch or parse.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Broken_Bootstrap_Config_Exits_2_And_Never_Scrubs()
    {
        ConfigPaths.OverrideDirectory = _dir;
        var cfgPath = Path.Combine(_dir, "svc.json");
        File.WriteAllText(cfgPath, "not json{{{");
        var broken = new RecordingPlatform();
        var brokenCode = await RunService(cfgPath, broken, () => broken.Has("cleanup-routing"), settleMs: 400);

        Assert.Equal(2, brokenCode); // "bad --config" — never reached the import
        Assert.Equal(0, broken.ScrubCount);
    }

    private string WriteConfig(string clientId = "c1", string? nodeKey = null)
    {
        var path = Path.Combine(_dir, "svc.json");
        File.WriteAllText(path, new ClientConfig
        {
            Server = "127.0.0.1",
            TcpPort = 1,
            UdpPort = 1,
            ServerPubHex = Convert.ToHexString(KeyPair.Generate().Public).ToLowerInvariant(),
            Network = NetworkInfo.DefaultNetworkId,
            ClientId = clientId,
            NodeKeyHex = nodeKey ?? new string('a', 64),
        }.ToJson());
        return path;
    }

    private static Profile Stored(string id, string clientId, string nodeKey) => new()
    {
        Id = id,
        Name = id,
        Host = "127.0.0.1",
        TcpPort = 1, // a deliberately dead control port: deterministic "never really connects" without a server fixture
        UdpPort = 1,
        ServerPubHex = ControlClient.ServerPubHexPlaceholder,
        NodeKeyHex = nodeKey,
        ClientId = clientId,
        Network = NetworkInfo.DefaultNetworkId,
    };

    /// <summary>One service-mode <see cref="ClientHost.RunAsync"/> (web off, console captured): poll <paramref name="seen"/>
    /// until the start reached the point the test asserts on (generous deadline, #279 — the old 30 s lost under full-suite
    /// thread-pool contention), then keep the run alive for <paramref name="settleMs"/> so anything WRONG the start might
    /// still do would land — the grace exits the moment a dial appears, so catching the re-import regression stops costing
    /// wall-clock, and a slow loaded start cannot smuggle a late dial past a fixed grace. Then stop through the seam and
    /// return the exit code.</summary>
    private static async Task<int> RunService(string cfgPath, RecordingPlatform platform, Func<bool> seen, int settleMs = 0)
    {
        using var stop = new CancellationTokenSource();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        int code;
        try
        {
            Console.SetOut(new StringWriter());
            Console.SetError(new StringWriter());
            var host = ClientHost.RunAsync(["--config", cfgPath, "--web", "off"], new ClientHostOptions(Binary, Usage, platform), stop.Token);

            // A quiet host boots a service-mode ClientHost in well under a second, but this wait lost the old 10 s budget in
            // ~1 of 3 runs even at a pristine HEAD (reproduced 2/5 isolated) — real starts stall on shared-host contention
            // (ThreadPool/IO under parallel collections), not on product logic. 60 s (#279): a start that never reaches its
            // marker is still a bug, just a slower-to-report one — and the marker is now platform state that no parallel
            // suite can evict, so a lost wait means lost start, not lost log lines.
            await Wait.UntilAsync(seen, TimingBudget.Beat(3000)); // the old 60 s deadline as a ratio of the 20 ms sampling beat (#279)

            Assert.True(seen(), "the service start never reached the expected point within 60 s");
            if (settleMs > 0)
            {
                try
                {
                    await Wait.UntilAsync(() => platform.Has("create-tun"), TimingBudget.Beat((settleMs + Wait.PollMs - 1) / Wait.PollMs)); // a wrongful re-import would show as this very dial — bail out the moment it lands
                }
                catch (TimeoutException)
                {
                    // the wrongful dial never landed — that's the expected outcome; the settle window just elapsed
                }
            }

            stop.Cancel();
            code = await host;
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }

        return code;
    }

    /// <summary>Records the calls this spec is about; every other kernel-touching member refuses by name (a start that
    /// walked past the connect attempt would fail the test, not simulate a tunnel). Same shape as the drain tests' fake:
    /// CreateTun records, then refuses — the recorded intent is what these tests assert.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        private readonly List<string> _calls = [];

        public IReadOnlyList<string> Calls { get { lock (_calls) { return [.. _calls]; } } }
        public bool Has(string call) { lock (_calls) { return _calls.Contains(call); } }
        private void Record(string call) { lock (_calls) { _calls.Add(call); } }

        public string Name => "test";
        public void CleanupRouting() => Record("cleanup-routing");
        public ITun CreateTun() { Record("create-tun"); throw new PlatformNotSupportedException("a service-bootstrap test never opens a TUN"); }

        private int _scrubs;

        /// <summary>#277: the artifact scrub runs after the import consumed its one-time token — counted apart from the
        /// kernel-call list so this spec's exact <see cref="Calls"/> assertions stay what they always pinned.</summary>
        public int ScrubCount => Volatile.Read(ref _scrubs);

        public void ScrubBootstrapArgs() => Interlocked.Increment(ref _scrubs);

        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) => throw new PlatformNotSupportedException();
        public void SetupFullTunnel(TunnelRouting routing) => throw new PlatformNotSupportedException();
        public void TeardownFullTunnel(TunnelRouting routing) { }
        public string? ExitNodeUnsupported => "test platform";
        public void SetupExitNodeNat() => throw new PlatformNotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => throw new PlatformNotSupportedException();
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => "test platform";
        public void SetupLocalExitBase(TunnelRouting routing) => throw new PlatformNotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new PlatformNotSupportedException();
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress destination) => throw new PlatformNotSupportedException();
        public void AddTunnelRoute(IPAddress destination) => throw new PlatformNotSupportedException();
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
        public void AddTunnelPrefixRoute(string cidr) => throw new PlatformNotSupportedException();
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new PlatformNotSupportedException();
    }
}
