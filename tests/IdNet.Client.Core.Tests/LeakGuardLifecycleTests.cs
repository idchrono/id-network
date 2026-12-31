using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>
/// Plan leak-guard-desktop task 05: the guard's lifecycle IS the connect desire, driven through a real DesktopApp +
/// Engine on a fake platform that also implements the guard seam and records every call. Pinned: armed at the CONNECT
/// PRESS before any TUN exists (no leak window); mesh-only and the "this device" target never arm; a failed connect
/// KEEPS the block (a dead tunnel with a standing desire is exactly the case the guard exists for); process teardown
/// KEEPS it (only an explicit Disconnect restores internet — cleanup-routing drains it later); the edge INTO a Connected
/// session re-converges with the live TUN interface name the arm could not know; a live target switch off the tunnel
/// path lifts it. (Task 08 notes the manual live-OS counterparts.)
/// </summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class LeakGuardLifecycleTests
{
    /// <summary>One DesktopApp per test on isolated files, with the supervisor's backoff parked far out: this class
    /// pins lifecycle EDGES, and a background retry firing mid-test would only blur the install counts.</summary>
    private sealed class Fixture : IDisposable
    {
        public readonly string Dir;
        public readonly DesktopApp App;
        public readonly GuardPlatform Platform;

        public Fixture(string? defaultExitBeforeStart = null, bool leakGuardEnabled = true)
        {
            Dir = Directory.CreateTempSubdirectory("idnet-leak-guard-").FullName;
            Platform = new GuardPlatform();
            if (defaultExitBeforeStart is not null)
            {
                File.WriteAllText(Path.Combine(Dir, "routing.json"), "{\"Default\":\"" + defaultExitBeforeStart + "\"}"); // plan one-routing-table #283: the flat file — "Default" sits at the top // the target stands at start: no changed event ever fires (the #172 press-reconcile pin)
            }

            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), Platform,
                Path.Combine(Dir, "update-settings.json"), Path.Combine(Dir, "connection-state.json"),
                desiredReconnectBackoff: _ => TimeSpan.FromHours(1));

            App.Engine.DohProviderRoutesStatePath = Path.Combine(Dir, "doh-routes.json");
            App.Engine.LocalExitStatePath = Path.Combine(Dir, "local-exit.json");
            App.Engine.ProviderHostResolver = _ => [];

            if (leakGuardEnabled)
            {
                // issue #490: the guard is now opt-in (off by default) — this class pins the ENABLED lifecycle (the
                // always-on behaviour the pre-#490 tests describe), so the default fixture opts in; the off-by-default
                // and toggle paths pass leakGuardEnabled: false and enable the setting themselves.
                App.Routing.SetLeakGuard(true);
            }
        }

        /// <summary>A profile that passes every validation but points at a dead control port — the deterministic
        /// never-Connects case (refused dial), and enough of an identity for the connected test to upgrade.</summary>
        public Profile AddDeadProfile(string name, int port) => App.AddProfile(new Profile
        {
            Name = name,
            Host = "127.0.0.1",
            TcpPort = port,
            UdpPort = port,
            ServerPubHex = ControlClient.ServerPubHexPlaceholder,
            NodeKeyHex = new string('b', 64),
            Network = "default",
        });

        /// <summary>Spec #319 tests: a process restart on the SAME on-disk state and the SAME platform recorder — the
        /// connection desire and the profile store persist, the guard lifecycle fields do not (the OS block does), so
        /// the new app's start-time reconcile sees exactly what a real service restart sees.</summary>
        public DesktopApp Restart() =>
            TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), Platform,
                Path.Combine(Dir, "update-settings.json"), Path.Combine(Dir, "connection-state.json"),
                desiredReconnectBackoff: _ => TimeSpan.FromHours(1));

        public bool LeakGuardFlag() => JsonSerializer.SerializeToElement(App.GetState()).GetProperty("leakGuard").GetBoolean();
        public string Status() => JsonSerializer.SerializeToElement(App.GetState()).GetProperty("status").GetString()!;

        public void Dispose()
        {
            App.Engine.Shutdown(); // the guard must survive this line UNTESTED-REMOVED: teardown is not user intent (plan leak-guard-desktop)
            App.Dispose();
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    /// <summary>The seam twin of the supervisor suite's RecordingPlatform: loopback TUNs so sessions can start, plus a
    /// leak guard whose whole state is two counters and the policies it was handed — in call order.</summary>
    private sealed class GuardPlatform : IClientPlatform, ILeakGuard
    {
        public int TunCreations;
        public readonly List<GuardPolicy> Policies = [];
        public int Installs;
        public int Removes;
        public int TunsAtLastInstall;
        public Exception? InstallThrows; // #177: the scripted arm failure (the pfctl-bug shape)
        public bool RemoveVerified = true; // spec #349: the scripted removal verdict — false makes Remove report "NOT verified" (the OS may still hold the block)
        public readonly List<IReadOnlyList<IPAddress>> ResyncedSets = []; // spec #373: every carve-out re-sync the arm/refresh drove, in call order
        public int ParkInstallNumber; // #445: the n-th Install parks on ParkRelease until the test lets it go (0 = never) — the scripted Connected-refresh park the race test drives
        public readonly TaskCompletionSource<bool> Parked = new(TaskCreationOptions.RunContinuationsAsynchronously); // #445: set once the n-th Install HAS parked — the test launches the racing Disconnect from here
        public readonly ManualResetEventSlim ParkRelease = new(false); // #445: the test releases the parked Install with this
        public readonly TaskCompletionSource<bool> RemovedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously); // #445: set by the first Remove() — the racing Disconnect's signal, landed or waiting
        public readonly List<string> Ops = []; // #445: every seam call in order ("install" / "remove") — the race's verdict is the log's LAST entry

        public string Name => "guarded-fake";
        public ITun CreateTun() { TunCreations++; return LoopbackTun.CreatePair().A; }
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported { get; set; } // #416: settable — the Windows/OpenWrt refusal shape (a platform that refuses the exit role)
        public bool LeakGuardAlwaysOn { get; set; } // issue #490: settable — the Android always-on capability (the block IS the VPN), so the opt-in lifecycle tests can drive both hosts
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
        public void ResyncCarveAllows(IReadOnlyList<IPAddress> destinations) => ResyncedSets.Add(destinations); // spec #373: recorded so the arm/refresh re-sync is pinned
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);

        public void Install(GuardPolicy policy)
        {
            Ops.Add("install");
            Installs++;
            Policies.Add(policy);
            TunsAtLastInstall = TunCreations;
            if (ParkInstallNumber > 0 && Installs == ParkInstallNumber)
            {
                Parked.TrySetResult(true); // #445: parked inside the seam — the lifecycle transition holds its lock from here on
                ParkRelease.Wait();        // #445: until the test releases — a Disconnect must WAIT for the lock, never interleave
            }

            if (InstallThrows is { } boom)
            {
                throw boom; // #177: scripted arm failure — the lifecycle must keep the desire and mark it failed
            }
        }
        public bool Remove()
        {
            Ops.Add("remove");
            Removes++;
            RemovedSignal.TrySetResult(true); // #445: the removal landed — the race test's signal
            return RemoveVerified;
        }
        public bool GuardInstalled => Installs > Removes;
    }

    private static int FreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint!).Port;
    }

    // ---- arm at the press ---------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Connect_Press_Arms_Before_The_Tunnel_Equipment_Touches_The_Kernel()
    {
        using var fx = new Fixture();
        var port = FreeLoopbackPort();
        var p = fx.AddDeadProfile("tunnel", port);

        Assert.Null(fx.App.RequestConnect(p));

        Assert.Equal(1, fx.Platform.Installs);                 // the press armed…
        Assert.Equal(0, fx.Platform.TunsAtLastInstall);        // …BEFORE any TUN existed — no window with a plain route (the AC's core ordering)
        var policy = fx.Platform.Policies[0];
        Assert.Null(policy.TunnelInterface);                   // arm cannot know the interface — refresh supplies it
        Assert.Contains("127.0.0.1", policy.ServerAddresses);  // numeric host goes straight into the allow-list
        Assert.Equal(port, policy.ControlTcpPort);
        Assert.True(fx.LeakGuardFlag());                       // /api/state carries the lifecycle truth

        // Spec #373: the arm re-syncs the carve-out surface once — and at the press there is no session yet, so the
        // set it re-syncs FROM is empty (the router has applied nothing); the dead dial below never reaches Connected.
        Assert.Single(fx.Platform.ResyncedSets);
        Assert.Empty(fx.Platform.ResyncedSets[0]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void This_Device_Target_Never_Arms()
    {
        using var fx = new Fixture();
        Assert.Null(fx.App.Routing.MergeRules(null, setDefault: true, defaultRaw: Gateway.Local)); // the unmatched-traffic target IS the local device
        var p = fx.AddDeadProfile("local", FreeLoopbackPort());

        Assert.Null(fx.App.RequestConnect(p));
        Assert.Equal(0, fx.Platform.Installs);
        Assert.False(fx.LeakGuardFlag());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Arm_Failure_Marks_The_Intent_And_Disconnect_Clears_It()
    {
        // #177 (the incident): Install threw, the lifecycle cleared the desire and the doctor saw a quiet idle pass while
        // the session ran UNPROTECTED. The failed-arm marker now stands with the desire until an explicit Disconnect.
        using var fx = new Fixture();
        fx.Platform.InstallThrows = new Exception("`pfctl -n -f` failed: unknown command line argument (scripted)");
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());

        Assert.Null(fx.App.RequestConnect(p)); // by design (#123): the connect proceeds UNPROTECTED, the doctor must say so
        Assert.Equal(1, fx.Platform.Installs);

        var intent = fx.App.LeakGuardIntent();
        Assert.NotNull(intent);
        Assert.False(intent.Armed); // no block stands — honest
        Assert.Contains("pfctl", intent.ArmError); // …but the desire demanded one: the marker carries the failure to the check

        fx.App.RequestDisconnect(); // an explicit Disconnect IS the intent — the failed-arm story dies with it
        Assert.Null(fx.App.LeakGuardIntent()!.ArmError);
    }

    // ---- the block survives everything EXCEPT the press of Disconnect --------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Failed_Connect_Keeps_The_Block_Standing()
    {
        using var fx = new Fixture();
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p));
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000);

        Assert.Equal(0, fx.Platform.Removes); // a dead dial with a STANDING DESIRE is precisely the state the guard must hold (AC: never released by failures)
        Assert.True(fx.LeakGuardFlag());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_Keeps_The_Block_Disconnect_Clears_It()
    {
        var fx = new Fixture(); // no `using`: the teardown half runs manually below
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p));

        fx.App.Engine.Shutdown(); // a process dying is not user intent — the block stands by OS persistence…
        Assert.Equal(0, fx.Platform.Removes);
        fx.App.Dispose();
        try { Directory.Delete(fx.Dir, true); } catch { /* temp cleanup */ }

        var fx2 = new Fixture();
        var p2 = fx2.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx2.App.RequestConnect(p2));
        fx2.App.RequestDisconnect(); // …an explicit Disconnect IS the intent: THIS restores internet (AC)
        Assert.True(fx2.Platform.Removes >= 1);
        Assert.False(fx2.LeakGuardFlag());
        fx2.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unverified_Removal_Keeps_The_Flag_Standing_And_A_Later_Event_Retries()
    {
        // Spec #349 (AC3): a removal that does NOT verify is not a restoration — /api/state keeps the guard standing,
        // the #172 latch stays open so a later lift event retries, and a VERIFIED removal converges the truth once
        // the OS finally lets go. No silent success anywhere in the chain.
        using var fx = new Fixture();
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        var frames = 0;
        fx.App.StateChanged += () => Interlocked.Increment(ref frames);
        Assert.Null(fx.App.RequestConnect(p)); // armed — install #1
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the refused dial settles — no state event will blur the counts
        Assert.True(fx.LeakGuardFlag());
        var atDisconnect = Volatile.Read(ref frames);

        fx.Platform.RemoveVerified = false; // the scripted pf shape: the flush ran, the anchor read-back still shows the deny
        fx.App.RequestDisconnect();         // the explicit intent — removal attempted, NOT verified
        Assert.Equal(1, fx.Platform.Removes);
        Assert.True(fx.LeakGuardFlag());    // AC3: no silent success — /api/state keeps the guard standing

        // Drain the press's TWO frames (the synchronous app frame + the Engine no-session branch's own, spec #349)
        // before the target moves — a late engine event meeting an off-tunnel target with the latch open would retry
        // the lift and blur the counts below.
        await ControlClient.WaitUntilAsync(() => Volatile.Read(ref frames) >= atDisconnect + 2, CancellationToken.None, 5_000);

        Assert.Null(fx.App.Routing.MergeRules(null, setDefault: true, defaultRaw: Gateway.Local)); // a later lift event (the picker's persist)
        Assert.Equal(2, fx.Platform.Removes); // the latch stayed OPEN — the retry happened inside the save itself
        Assert.True(fx.LeakGuardFlag());      // still unverified → still standing

        fx.Platform.RemoveVerified = true;  // the OS converges (cleanup-routing finally lifts it)
        Assert.Null(fx.App.Routing.MergeRules(null, setDefault: true, defaultRaw: Gateway.Local)); // another save → another event (every save fires Changed)
        Assert.Equal(3, fx.Platform.Removes);
        Assert.False(fx.LeakGuardFlag());   // VERIFIED → the truth clears
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reconnect_Drop_Half_Keeps_The_Block_Through_The_Gap()
    {
        // The reconnect banner automates disconnect → connect; the user never said "stop", so the block must never
        // come off between the halves — the gap is exactly the window traffic would leak through.
        using var fx = new Fixture();
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p)); // the press armed (install #1)…
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the dead dial settled — the between-sessions state the guard holds

        fx.App.RequestDisconnect(keepLeakGuard: true); // …the banner's drop half: session falls, block STANDS
        Assert.Equal(0, fx.Platform.Removes);
        Assert.True(fx.LeakGuardFlag()); // /api/state still carries the lifecycle truth through the gap

        Assert.Null(fx.App.RequestConnect(p)); // the connect half re-arms over the standing block (idempotent converge)
        Assert.Equal(2, fx.Platform.Installs);
        Assert.Equal(0, fx.Platform.Removes);
        Assert.True(fx.LeakGuardFlag());
    }

    // ---- the live session half -----------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Session_Start_Reconverges_With_The_Live_Tunnel_Interface()
    {
        using var fx = new Fixture();
        var networks = new NetworkStore(null);
        var serverKey = KeyPair.Generate();
        var clients = new ClientStore(null, serverKey.Public);
        var cfg = clients.CreateClient("guard-live", serverHost: "127.0.0.1");
        int tcp = FreeLoopbackPort(), udp = FreeLoopbackPort();
        var p = fx.App.AddProfile(new Profile
        {
            Name = "live",
            Host = "127.0.0.1",
            TcpPort = tcp,
            UdpPort = udp,
            ServerPubHex = cfg.ServerPubHex,
            NodeKeyHex = cfg.NodeKeyHex,
            Network = cfg.Network,
        });

        var server = MeshServerFixture.Create(networks, clients, serverKey, tcp, udp);
        try
        {
            Assert.Null(fx.App.RequestConnect(p)); // arm #1: no interface name yet
            // State flips before the synchronous StateChanged handlers refresh the guard — wait for the refreshed effects.
            await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Connected && fx.Platform.Installs >= 2 && fx.Platform.ResyncedSets.Count >= 2, CancellationToken.None, 30_000);

            Assert.Equal(2, fx.Platform.Installs); // the edge INTO the session re-converged (idempotent install = refresh)
            Assert.Null(fx.Platform.Policies[0].TunnelInterface);
            Assert.False(string.IsNullOrEmpty(fx.Platform.Policies[1].TunnelInterface)); // the live name only a session can supply
            Assert.True(fx.LeakGuardFlag());

            // Spec #373: the arm re-synced once at the press (empty — no session yet) and the Connected edge's refresh
            // re-synced again — the carve surface is re-derived from the router's applied set at every stable point.
            Assert.Equal(2, fx.Platform.ResyncedSets.Count);
            Assert.Empty(fx.Platform.ResyncedSets[0]); // the press's re-sync: nothing applied yet
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #449 (AC3): a PartialGuardInstallException at the press KEEPS the arm — the intent reports Armed with the
    // error and /api/state reads standing, the Connected edge still re-installs with the live tunnel interface (the
    // retry of the v6 half), and that clean install clears the error. On the pre-fix code the generic catch dropped
    // the profile and the armed flag, so the refresh never ran and the arm-time chain — no tunnel allow — stranded.
    public async Task Partial_Arm_Keeps_The_Desire_Armed_And_The_Session_Edge_Still_Refreshes()
    {
        using var fx = new Fixture();
        var networks = new NetworkStore(null);
        var serverKey = KeyPair.Generate();
        var clients = new ClientStore(null, serverKey.Public);
        var cfg = clients.CreateClient("guard-live", serverHost: "127.0.0.1");
        int tcp = FreeLoopbackPort(), udp = FreeLoopbackPort();
        var p = fx.App.AddProfile(new Profile
        {
            Name = "live",
            Host = "127.0.0.1",
            TcpPort = tcp,
            UdpPort = udp,
            ServerPubHex = cfg.ServerPubHex,
            NodeKeyHex = cfg.NodeKeyHex,
            Network = cfg.Network,
        });

        var server = MeshServerFixture.Create(networks, clients, serverKey, tcp, udp);
        try
        {
            fx.Platform.InstallThrows = new PartialGuardInstallException(
                "the IPv4 guard stands; the IPv6 half failed: `ip6tables -t filter -A IDNETGUARD6 -d fe80::/10 -j ACCEPT` failed: scripted failure",
                new Exception("scripted")); // the press's arm (#1) throws the partial shape…
            Assert.Null(fx.App.RequestConnect(p));
            fx.Platform.InstallThrows = null; // …the Connected edge's refresh (#2) installs clean

            var intent = fx.App.LeakGuardIntent();
            Assert.NotNull(intent);
            Assert.True(intent.Armed); // the arm was KEPT — the desire still reads armed, not failed-and-dropped
            Assert.Contains("IPv6 half failed", intent.ArmError);
            Assert.True(fx.LeakGuardFlag()); // /api/state reads the block standing

            await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Connected && fx.Platform.Installs >= 2 && fx.Platform.ResyncedSets.Count >= 2, CancellationToken.None, 30_000);

            Assert.Equal(2, fx.Platform.Installs); // the Connected edge refreshed — the profile survived the partial arm
            Assert.Null(fx.Platform.Policies[0].TunnelInterface);
            Assert.False(string.IsNullOrEmpty(fx.Platform.Policies[1].TunnelInterface)); // the retry names the live interface
            Assert.Null(fx.App.LeakGuardIntent()!.ArmError); // the clean install cleared the partial-arm story
            Assert.True(fx.LeakGuardFlag());
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disconnect_Racing_The_Connected_Refresh_Leaves_No_Block()
    {
        // #445 (AC1): the Connected-edge refresh parks INSIDE the guard seam (a slow pfctl, in production) and the
        // user's Disconnect races it. Pre-fix the two interleave: the removal lands DURING the parked Install, the
        // refresh's post-Install field writes then overwrite it, and the block stands on the record with the session
        // gone and the desire cleared — the internet blocked until some later event happens to lift it. Post-fix the
        // lifecycle is serialized under one lock: the Disconnect waits for the refresh, its removal is the LAST seam
        // op, /api/state reads the block gone and Engine.State Idle.
        using var fx = new Fixture();
        var networks = new NetworkStore(null);
        var serverKey = KeyPair.Generate();
        var clients = new ClientStore(null, serverKey.Public);
        var cfg = clients.CreateClient("guard-live", serverHost: "127.0.0.1");
        int tcp = FreeLoopbackPort(), udp = FreeLoopbackPort();
        var p = fx.App.AddProfile(new Profile
        {
            Name = "live",
            Host = "127.0.0.1",
            TcpPort = tcp,
            UdpPort = udp,
            ServerPubHex = cfg.ServerPubHex,
            NodeKeyHex = cfg.NodeKeyHex,
            Network = cfg.Network,
        });

        var server = MeshServerFixture.Create(networks, clients, serverKey, tcp, udp);
        try
        {
            fx.Platform.ParkInstallNumber = 2; // the CONNECTED-edge refresh (install #2) parks — the press's arm (#1) rides straight through
            Assert.Null(fx.App.RequestConnect(p)); // arm #1, then the dial…
            await fx.Platform.Parked.Task.WaitAsync(TimeSpan.FromSeconds(30)); // …the Connected edge's refresh parks inside Install

            var disconnect = Task.Run(() => fx.App.RequestDisconnect()); // the user says STOP while the refresh is parked
            var removalLandedDuringThePark = await Task.WhenAny(fx.Platform.RemovedSignal.Task, Task.Delay(1_000)) == fx.Platform.RemovedSignal.Task;
            fx.Platform.ParkRelease.Set(); // release the parked refresh — post-fix the Disconnect has been WAITING for the lock the whole window
            await disconnect;
            await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 30_000); // the async teardown settles

            Assert.False(removalLandedDuringThePark);    // #445: the removal never interleaved with the parked Install — it waited for the lifecycle lock
            Assert.Equal("remove", fx.Platform.Ops[^1]); // the LAST seam op is the removal — nothing re-armed over it
            Assert.False(fx.LeakGuardFlag());            // AC1: internet is back and /api/state tells the truth
            Assert.Equal(TunnelState.Idle, fx.App.Engine.State);
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task This_Device_Saved_Mid_Flight_Lifts_Only_At_The_Settled_Edge()
    {
        // #347: the live switch is gone — a saved "this device" no longer lifts a LIVE session's block (the frozen
        // target keeps carrying it; the strict mid-session pin lives in FullTunnelEngineTests' AC5 test on a real
        // session). With a dead profile the session cannot stay live: whichever order the refused dial's settle and
        // the save land in, the SETTLED edge is what lifts — and the latch keeps the lift to exactly one Remove.
        using var fx = new Fixture();
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p));
        Assert.Equal(1, fx.Platform.Installs);

        Assert.Null(fx.App.Routing.MergeRules(null, setDefault: true, defaultRaw: Gateway.Local)); // saved mid-flight (or after the settle — the outcome converges either way; the seam is the RoutingSettings.Changed event)
        await ControlClient.WaitUntilAsync(() => fx.Platform.Removes >= 1, CancellationToken.None, 20_000); // the refused dial settles at Idle; the settled re-evaluation lifts the block
        Assert.Equal(1, fx.Platform.Removes);            // exactly one Remove — the latch keeps the follow-on events silent
        Assert.False(fx.LeakGuardFlag());

        Assert.Null(fx.App.Routing.MergeRules(null, setDefault: true, defaultRaw: null)); // back to the tunnel target — while IDLE the guard does not sneak back on…
        fx.App.ReevaluateLeakGuard();
        Assert.Equal(1, fx.Platform.Installs);

        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the dead dial settles first — the press must find it idle (the other tests in this class follow the same discipline)
        Assert.Null(fx.App.RequestConnect(p)); // …the next press under the tunnel target arms again (AC: back under a dial re-arms)
        Assert.Equal(2, fx.Platform.Installs);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #533: the guard-lift latch let two Removes through — pre-#445 `LiftLeakGuardBlock` checked AND
    // wrote `_guardBlockMayStand` UNLOCKED, so concurrent re-evaluation sources (the routing-Changed and the
    // engine-StateChanged subscriptions, plus every retry of each) could all pass the `!_guardBlockMayStand`
    // check before any wrote it false, and EACH call the seam's Remove — the intermittent 2≠1 failure of the
    // settled-edge test above was one instance. A stress harness over this exact sequence confirmed it: 32
    // concurrent re-evaluations against an OPEN latch produced 32 Removes pre-#445. Since #445 every lifecycle
    // transition rides one `_guardLock`, so the latch check and the Remove are atomic — this storm pins the
    // fixed behaviour: 32 threads demanding the lift at once admit EXACTLY one Remove, and the latch stays closed.
    public void Concurrent_Reevaluate_Storm_Keeps_The_Guard_Lift_To_One_Remove()
    {
        using var fx = new Fixture(defaultExitBeforeStart: Gateway.Local, leakGuardEnabled: false);
        fx.Platform.LeakGuardAlwaysOn = true; // the guard stands ON (the Android always-on shape) — with the opt-in never toggled there is no SetLeakGuard Changed at setup, so the latch stays OPEN over the "this device" target: the standing block is debris the storm must clear, exactly once
        Assert.Equal(0, fx.Platform.Removes); // nothing lifted at setup — the storm below races a genuinely open latch

        // 32 DEDICATED threads (not pool tasks — a gate-blocked pool starves and serialises them): every one
        // demands the lift at once, exactly the shape the two event sources + their retries took pre-#445.
        var threads = Enumerable.Range(0, 32).Select(_ => new Thread(() => fx.App.ReevaluateLeakGuard()) { IsBackground = true }).ToArray();
        foreach (var t in threads)
        {
            t.Start();
        }

        foreach (var t in threads)
        {
            t.Join();
        }

        Assert.Equal(1, fx.Platform.Removes); // EXACTLY one Remove — `_guardLock` serialises the latch: 31 threads find it closed and stay silent
        Assert.False(fx.LeakGuardFlag());

        fx.App.ReevaluateLeakGuard(); // the latch stays CLOSED — quiet re-evaluations after the storm are silent
        fx.App.ReevaluateLeakGuard();
        Assert.Equal(1, fx.Platform.Removes);
    }

    // ---- plan leak-guard-yields-this-device #172: convergence on the "this device" intent -------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Idle_Target_Switch_To_This_Device_Lifts_The_Block_At_Once()
    {
        // Spec AC1/AC2 (idle picker persist, no session, no engine event, no manual re-evaluation): the
        // RoutingSettings.Changed subscription lifts the standing block within the save itself.
        using var fx = new Fixture();
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p));
        Assert.Equal(1, fx.Platform.Installs);
        Assert.True(fx.LeakGuardFlag());
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the refused dial settles — the block stands through the failure, and the save below meets a truly IDLE app (#347: a mid-flight save would NOT lift)

        Assert.Null(fx.App.Routing.MergeRules(null, setDefault: true, defaultRaw: Gateway.Local)); // the picker's persist half, nothing else
        Assert.Equal(1, fx.Platform.Removes);                          // …lifted by the changed event itself…
        Assert.False(fx.LeakGuardFlag());                              // …and /api/state tells the truth
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Press_With_Local_Target_Lifts_Standing_Debris_Once_And_Keeps_Quiet()
    {
        // Spec AC3 (the orphaned-flag hole): a block armed by a predecessor meets the first "this device" press —
        // the press now CONVERGES: one best-effort Remove, zero installs; further presses/retries stay silent.
        using var fx = new Fixture(defaultExitBeforeStart: Gateway.Local); // the target stood "this device" from the start — no changed event ever fires
        var p = fx.AddDeadProfile("local", FreeLoopbackPort());

        Assert.Null(fx.App.RequestConnect(p));
        Assert.Equal(0, fx.Platform.Installs);
        Assert.Equal(1, fx.Platform.Removes);  // the process-start debris posture: the FIRST reconcile removes…
        Assert.False(fx.LeakGuardFlag());      // …and the flag was honest the whole time

        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the dead dial settles before the retry half is observed
        Assert.Null(fx.App.RequestConnect(p)); // a supervisor retry / repeated press: nothing may stand → no Remove, no Install
        Assert.Equal(1, fx.Platform.Removes);
        Assert.Equal(0, fx.Platform.Installs);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task External_Routing_Edit_To_This_Device_Lifts_The_Block_Back()
    {
        // Spec AC: the hot-reload watcher path (a CLI write / hand edit of routing.json) lifts the standing block too —
        // same event contract, no process involvement beyond the watcher.
        using var fx = new Fixture();
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p));
        Assert.Equal(1, fx.Platform.Installs);

        var path = Path.Combine(fx.Dir, "routing.json");
        File.WriteAllText(path + ".tmp", """{"Default":"local"}""");
        File.Move(path + ".tmp", path, overwrite: true); // atomic rewrite like any editor / the CLI

        await ControlClient.WaitUntilAsync(() => fx.Platform.Removes >= 1, CancellationToken.None, 10_000); // watcher debounce is 150 ms — the wait is conditional, no sleeps
        Assert.Equal(1, fx.Platform.Removes);            // exactly one Remove for the reload (+ its follow-on event — the latch keeps the rest silent)
        Assert.False(fx.LeakGuardFlag());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Tunnel_Target_Repeated_Presses_Never_Remove()
    {
        // Spec AC5: the tunnel-intent posture is untouched — presses and retries under a tunnel target arm, never lift.
        using var fx = new Fixture();
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p));
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the dead dial settles (a state event mid-test would blur the counts otherwise)
        Assert.Null(fx.App.RequestConnect(p));
        Assert.Equal(2, fx.Platform.Installs);
        Assert.Equal(0, fx.Platform.Removes);
    }

    // ---- spec #319: the start-time reconcile keys on the DESIRE, not just the target -------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Restart_With_A_Wanted_Tunnel_Connection_Keeps_The_Standing_Block()
    {
        // AC: a service start with a wanted connection and the tunnel target never calls the guard's Remove() — the
        // block that stands is that desire's own (the #148 posture), the restart's reconcile touches NOTHING.
        using var fx = new Fixture();
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p)); // the previous process's life: block armed, desire persisted

        var app2 = fx.Restart(); // same store: the desire stands on disk, the OS block still stands on the seam
        app2.ReconcileLeakGuardForLocalTarget();

        Assert.Equal(0, fx.Platform.Removes); // the exact AC: no Remove() for a wanted tunnel connection
        app2.Engine.Shutdown();
        app2.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Restart_Without_A_Connect_Desire_Lifts_The_Standing_Block_Once()
    {
        // AC: ConnectionState.ConnectOnStart == false while a block stands → one Remove() + the reason line. Real
        // sequence: the desired profile was replaced by a different device's import (#351 — that clears the desire but
        // never touches the OS block — the gap #319 closes), so the next start finds a block nobody wants and drains it, once.
        using var fx = new Fixture();
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p)); // block armed + desire stands
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the dead dial settles
        fx.App.ImportConfig(new ClientConfig // #351: a different device replaces the profile…
        {
            Server = "127.0.0.1",
            TcpPort = FreeLoopbackPort(),
            UdpPort = FreeLoopbackPort(),
            ServerPubHex = ControlClient.ServerPubHexPlaceholder,
            Name = "laptop",
            Network = "default",
            ClientId = "c-laptop",
            NodeKeyHex = new string('d', 64),
        }.ToJson());                                       // …and the desire dies with the replaced identity…
        Assert.Equal(0, fx.Platform.Removes);              // …neither the replacement nor the cleared desire ever lifts the block

        var app2 = fx.Restart(); // new process: no desire on disk, the block outlived it
        app2.ReconcileLeakGuardForLocalTarget();

        Assert.Equal(1, fx.Platform.Removes); // exactly one Remove() for the debris
        Assert.Contains(AppLog.Entries(), e => e.Message.Contains("no standing connect desire found a standing block", StringComparison.Ordinal)); // and it says WHY in the log
        app2.Engine.Shutdown();
        app2.Dispose();
    }

    // ---- #416: the exit-node role NEVER guards ----------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Exit_Role_Press_Never_Arms()
    {
        // AC: a connect press in the exit-node role on a guard-capable platform that supports the role never calls the
        // guard's Install — the role runs no full tunnel, so a block would cut the host's own internet (and, on macOS by
        // rule order, the peers' forwarded egress) with nothing to protect.
        using var fx = new Fixture();
        fx.App.ExitNode = true; // the CLI --exit-node role, set before the press
        var p = fx.AddDeadProfile("exit", FreeLoopbackPort());

        Assert.Null(fx.App.RequestConnect(p)); // the connect proceeds (the platform supports the role) — the guard stays out
        Assert.Equal(0, fx.Platform.Installs);
        Assert.False(fx.LeakGuardFlag()); // /api/state never claims a block the exit role never installs

        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the refused dial settles — no late event may arm it either
        Assert.Equal(0, fx.Platform.Installs);
        Assert.False(fx.LeakGuardFlag());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Exit_Role_Press_Lifts_Standing_Debris_Once()
    {
        // AC: the same press with a block standing from before CONVERGES (#172 posture, now keyed on the role): exactly
        // one Remove, one Info line naming the exit-node role, leakGuard false — and a second press removes nothing more.
        using var fx = new Fixture();
        fx.App.ExitNode = true;
        var p = fx.AddDeadProfile("exit", FreeLoopbackPort());

        Assert.Null(fx.App.RequestConnect(p));
        Assert.Equal(0, fx.Platform.Installs);
        Assert.Equal(1, fx.Platform.Removes); // the process-start debris posture: the press lifts the standing block once
        Assert.False(fx.LeakGuardFlag());
        Assert.Contains(AppLog.Entries(), e => e.Message.Contains("the press yields to the exit-node role", StringComparison.Ordinal)); // the log names the REAL reason (#416)

        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the dead dial settles before the retry half is observed
        Assert.Null(fx.App.RequestConnect(p)); // a supervisor retry / repeated press: nothing stands → no Remove, no Install
        Assert.Equal(1, fx.Platform.Removes);
        Assert.Equal(0, fx.Platform.Installs);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Exit_Role_Refused_By_The_Platform_Leaves_No_Block()
    {
        // AC (the Windows/OpenWrt shape): ExitNodeUnsupported set → the press returns the engine's refusal and the guard
        // never installs — #416: the arm used to run BEFORE the refusal, leaving the machine offline with no session
        // until Disconnect. The refusal is the only outcome; the seam stays clean.
        using var fx = new Fixture();
        fx.Platform.ExitNodeUnsupported = "the exit-node role is deferred to v2 (scripted)";
        fx.App.ExitNode = true;
        var p = fx.AddDeadProfile("exit", FreeLoopbackPort());

        var err = fx.App.RequestConnect(p);
        Assert.NotNull(err); // the engine's refusal, verbatim — no half-up tunnel
        Assert.Contains("exit-node mode is not supported", err, StringComparison.Ordinal);
        Assert.Equal(0, fx.Platform.Installs); // the guard was never armed — the refusal left no block standing
        Assert.False(fx.LeakGuardFlag());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Restart_In_Exit_Role_Lifts_The_Standing_Block_Once()
    {
        // AC: a start in the exit role with a STANDING connect desire (tunnel target) — the role never guards, so the
        // start's reconcile lifts the standing block ONCE (the block belongs to a full tunnel this process never runs).
        using var fx = new Fixture();
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p)); // the previous process's life (consumer role): block armed, desire persisted
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the dead dial settles

        var app2 = fx.Restart(); // same store: the desire stands on disk, the OS block still stands on the seam
        app2.ExitNode = true;    // …but the service came back up in the EXIT role
        app2.ReconcileLeakGuardForLocalTarget();

        Assert.Equal(1, fx.Platform.Removes); // exactly one Remove() — the role, not the desire, is the reason
        Assert.Contains(AppLog.Entries(), e => e.Message.Contains("start with the exit-node role found a standing block", StringComparison.Ordinal));
        app2.Engine.Shutdown();
        app2.Dispose();
    }

    // ---- issue #490: the leak-guard opt-in (off by default) ---------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Leak_Guard_Disabled_Never_Arms()
    {
        // AC: a fresh desktop install reads leakGuard off — the press installs no guard (no Install, no /api/state flag),
        // and the refusal's settle never arms it either.
        using var fx = new Fixture(leakGuardEnabled: false);
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());

        Assert.False(fx.App.Routing.LeakGuard); // the absent routing.json key is the migration: off on upgrade
        Assert.Null(fx.App.RequestConnect(p));
        Assert.Equal(0, fx.Platform.Installs);
        Assert.False(fx.LeakGuardFlag());

        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000);
        Assert.Equal(0, fx.Platform.Installs); // no late event arms it either
        Assert.False(fx.LeakGuardFlag());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Toggle_On_Arms_At_The_Connect_Press()
    {
        // AC: toggling leak guard on in settings, then Connect — the block installs before the dial, /api/state.leakGuard true.
        using var fx = new Fixture(leakGuardEnabled: false);
        Assert.False(fx.App.Routing.LeakGuard);
        Assert.Null(fx.App.Routing.SetLeakGuard(true)); // the toggle on
        Assert.True(fx.App.Routing.LeakGuard);
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());

        Assert.Null(fx.App.RequestConnect(p));
        Assert.Equal(1, fx.Platform.Installs);
        Assert.True(fx.LeakGuardFlag());

        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the refused dial settles — the block stands through the failure, like the always-on guard before it
        Assert.Equal(0, fx.Platform.Removes);
        Assert.True(fx.LeakGuardFlag());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Idle_Toggle_Off_Lifts_The_Standing_Block()
    {
        // AC: idle with a standing block (debris from a crashed guarded run), toggling off lifts it via the verified
        // removal and restores internet — the routing Changed event re-evaluates the guard within the save itself.
        using var fx = new Fixture();
        Assert.Null(fx.App.Routing.SetLeakGuard(true));
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p));
        Assert.Equal(1, fx.Platform.Installs);
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the dead dial settles — the block stands, idle
        Assert.True(fx.LeakGuardFlag());

        Assert.Null(fx.App.Routing.SetLeakGuard(false)); // the toggle off → the Changed event lifts within the save
        Assert.Equal(1, fx.Platform.Removes);
        Assert.False(fx.LeakGuardFlag());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mid_Session_Toggle_Off_Is_Frozen_At_Connect()
    {
        // AC: with the guard enabled and a live session, toggling off does NOT lift the running session's block (the
        // enablement froze at the connect press); after Disconnect the next Connect does not re-arm.
        using var fx = new Fixture();
        Assert.Null(fx.App.Routing.SetLeakGuard(true)); // enabled before the press
        var networks = new NetworkStore(null);
        var serverKey = KeyPair.Generate();
        var clients = new ClientStore(null, serverKey.Public);
        var cfg = clients.CreateClient("guard-live", serverHost: "127.0.0.1");
        int tcp = FreeLoopbackPort(), udp = FreeLoopbackPort();
        var p = fx.App.AddProfile(new Profile
        {
            Name = "live",
            Host = "127.0.0.1",
            TcpPort = tcp,
            UdpPort = udp,
            ServerPubHex = cfg.ServerPubHex,
            NodeKeyHex = cfg.NodeKeyHex,
            Network = cfg.Network,
        });

        var server = MeshServerFixture.Create(networks, clients, serverKey, tcp, udp);
        try
        {
            Assert.Null(fx.App.RequestConnect(p)); // arm #1 at the press, then the Connected edge refreshes (install #2)
            await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Connected && fx.Platform.Installs >= 2, CancellationToken.None, 30_000);
            Assert.True(fx.LeakGuardFlag());

            Assert.Null(fx.App.Routing.SetLeakGuard(false)); // toggled OFF mid-session — the routing Changed event runs ReevaluateLeakGuard synchronously
            Assert.Equal(0, fx.Platform.Removes); // …but the block FROZE at connect: nothing lifts
            Assert.True(fx.LeakGuardFlag());

            fx.App.RequestDisconnect(); // the explicit intent restores plain internet
            Assert.True(fx.Platform.Removes >= 1);
            Assert.False(fx.LeakGuardFlag());

            await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 30_000); // the async teardown settles before the next press
            Assert.Null(fx.App.RequestConnect(p)); // the setting is still off → the next connect does NOT re-arm
            Assert.Equal(2, fx.Platform.Installs);
            Assert.False(fx.LeakGuardFlag());
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Android_Always_On_Arms_Regardless_Of_The_Setting()
    {
        // AC: Android implements the guard as the blocking VpnService itself — the toggle is hidden and Connect always
        // arms whatever routing.json's leakGuard says (absent or false).
        using var fx = new Fixture(leakGuardEnabled: false);
        fx.Platform.LeakGuardAlwaysOn = true; // the Android capability
        Assert.False(fx.App.Routing.LeakGuard); // the setting is off — it must not matter on Android
        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());

        Assert.Null(fx.App.RequestConnect(p));
        Assert.Equal(1, fx.Platform.Installs);
        Assert.True(fx.LeakGuardFlag());

        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // the dead dial settles — the block stands
        Assert.Equal(0, fx.Platform.Removes);
        Assert.True(fx.LeakGuardFlag());

        // …and an explicit toggle-off does not lift it either: Android has no off.
        Assert.Null(fx.App.Routing.SetLeakGuard(false));
        Assert.Equal(0, fx.Platform.Removes);
        Assert.True(fx.LeakGuardFlag());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Android_Always_On_State_Reports_The_Hidden_Toggle_Reason()
    {
        // AC: the always-on capability projects to the GetState seam as platform.leakGuard false + leakGuardReason — the
        // shape the SPA reads to hide the toggle and say why (issue #490; the leakGuard:true branch is the recording
        // host's golden, so only this always-on branch needs a dedicated pin here).
        using var fx = new Fixture(leakGuardEnabled: false);
        fx.Platform.LeakGuardAlwaysOn = true;

        var platform = JsonSerializer.SerializeToElement(fx.App.GetState()).GetProperty("platform");
        Assert.False(platform.GetProperty("leakGuard").GetBoolean());
        Assert.Equal("the VPN itself is the block on this device", platform.GetProperty("leakGuardReason").GetString());
    }
}
