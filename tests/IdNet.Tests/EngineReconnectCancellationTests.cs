using System.Net;
using System.Net.Sockets;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Issue #414 — the session swap must honour every stop. When the TUN pump dies, <c>ArmReconnect</c> tears the
/// dead session down and dials again; nothing between that teardown and the new connect used to look at the loop's
/// cancellation, and <c>ConnectCore</c> installed a session whenever <c>_session</c> was empty — so a Disconnect (or a
/// service stop) landing while the loop was tearing down or dialing found no session, returned, and the loop built a
/// brand-new session that reached Connected with nothing left to stop it. The fix records every stop where the swap can
/// see it: a stop epoch bumped by <c>DisconnectAsync</c>/<c>Shutdown()</c> that every <c>ConnectCore</c> carries, the
/// loop's own owner token checked at the swap, a token check between the teardown and the connect, and a stopped loop
/// (or a no-session Disconnect with nothing in flight) settling to Idle. Driven through a real Engine on a recording
/// platform with park gates — the <c>ShutdownTeardownCompletionTests</c> pattern — against a live in-process server.</summary>
[Collection("engine-session")] // runs a real Engine against a live CoordinationServer — serialized with the other engine classes
public sealed class EngineReconnectCancellationTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 20_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20);
        }
    }

    /// <summary>A free loopback UDP port for this test's engine (a running client on this machine may hold LocalDnsPort).</summary>
    private static int TakeFreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port; // released here — the engine binds it moments later (test-only race window)
    }

    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"idnet-recon-cancel-{Guid.NewGuid():N}.json");

    /// <summary>The OS layer under test: records every kernel-facing call, parks the two calls the spec names on gates
    /// the test controls (<c>TeardownFullTunnel</c> — the loop's teardown of the dead session; <c>CreateTun</c> — a
    /// connect build), can fail exactly ONE <c>CreateTun</c> (the scripted failed reconnect attempt that paces the
    /// loop's backoff), and hands out its TUNs so the test can dispose one mid-session — the pump-death signal that
    /// arms the reconnect loop. Never touches this machine's routing or DNS.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];

        /// <summary>Set before the stop lands: the matching teardown call waits here until the test releases it —
        /// the parked window the swap must honour.</summary>
        public ManualResetEventSlim? BlockTeardownFullTunnel;
        public ManualResetEventSlim? BlockCreateTun;

        /// <summary>Set to make the NEXT CreateTun throw (and only that one) — the failed reconnect attempt.</summary>
        public bool FailNextCreateTun;

        /// <summary>The TUN handed out last — disposing it mid-session kills the session's pump and arms the loop.</summary>
        public ITun? LastTun;

        public string Name => "recording";
        public ITun CreateTun()
        {
            Log("create-tun");
            BlockCreateTun?.Wait(); // the parked window a Connect build must survive — the test releases it
            if (FailNextCreateTun)
            {
                FailNextCreateTun = false;
                throw new InvalidOperationException("scripted TUN failure");
            }

            var tun = LoopbackTun.CreatePair().A;
            lock (_gate) { LastTun = tun; }
            return tun;
        }

        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => Log($"configure-interface {ip}");
        public void SetupFullTunnel(TunnelRouting r) => Log("setup-full-tunnel");
        public void TeardownFullTunnel(TunnelRouting r) { Log("teardown-full-tunnel"); BlockTeardownFullTunnel?.Wait(); }
        public string? ExitNodeUnsupported => "not needed in this test"; // never an exit node here — the NAT path stays off-limits
        public void SetupExitNodeNat() => throw new NotSupportedException();

        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => Log($"dns-redirect :{localPort}");
        public void TeardownDnsRedirect() { Log("teardown-dns-redirect"); }

        // The per-destination machinery is out of scope here — refuse by name so the engine degrades to plain routing.
        public string? LocalExitUnsupported => "not needed in this test";
        public void SetupLocalExitBase(TunnelRouting r) => throw new NotSupportedException();
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress destination) => Log($"add-direct {destination}");
        public void AddTunnelRoute(IPAddress destination) { }
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
        public void CleanupRouting() => Log("cleanup-routing");
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) { Log("install-self-update"); return Task.FromResult<string?>(null); }

        private void Log(string what)
        {
            lock (_gate)
            {
                _calls.Add(what);
            }
        }

        public int Count(string prefix)
        {
            lock (_gate)
            {
                return _calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal));
            }
        }
    }

    /// <summary>A live full-tunnel session on the recording platform (system DNS — nothing is dialed for resolution),
    /// plus the exact ConnectParams it was built with, so a test can press a user Connect with the same shape.</summary>
    private static async Task<(MeshServerFixture Fx, Engine Engine, RecordingPlatform Platform, ConnectParams Params)> ConnectSessionAsync(string name)
    {
        var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = new Engine(platform)
        {
            DnsBindPort = TakeFreeUdpPort(),
            DohProviderRoutesStatePath = TempFile(),
            LocalExitStatePath = TempFile(), // never the real client state dir
            ProviderHostResolver = _ => throw new InvalidOperationException("system DNS mode — no hostname resolution anywhere"),
        };
        engine.SocketMarkEscapes = false; // the same session shape on every OS: host-routed provider, SO_MARK never assumed
        var (cfg, _) = fx.Mint(name: name); // ONE mint — the config's pub key, node key and network all belong to the same record
        var p = new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort,
            Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, name);
        try
        {
            Assert.Null(engine.Connect(p));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected);
            return (fx, engine, platform, p);
        }
        catch
        {
            engine.Shutdown();
            await fx.DisposeAsync();
            throw;
        }
    }

    /// <summary>Kills the live session's TUN — the pump dies without cancellation, the engine's watch arms the
    /// reconnect loop, and the loop's teardown of the dead session parks on the platform gate the test set.</summary>
    private static async Task ArmLoopParkedInTeardownAsync(Engine engine, RecordingPlatform platform)
    {
        platform.BlockTeardownFullTunnel = new ManualResetEventSlim(false);
        platform.LastTun!.Dispose(); // the device goes away mid-session — the death signal
        await WaitUntilAsync(() => engine.AutoReconnectActive); // the loop is armed…
        await WaitUntilAsync(() => platform.Count("teardown-full-tunnel") == 1, 10_000); // …its teardown of the dead session parked on the platform call
    }

    [Fact]
    public async Task Disconnect_During_Reconnect_Teardown_Starts_No_Session()
    {
        // AC1: the user's stop lands while the loop's teardown of the dead session is parked — after the release the
        // loop must build NOTHING: no second TUN, and the engine settles to Idle / "disconnected" within 5 s.
        var (fx, engine, platform, _) = await ConnectSessionAsync("recon-disconnect-teardown");
        await using var fixture = fx; // stops the mesh server once this test is done
        await ArmLoopParkedInTeardownAsync(engine, platform);

        await engine.DisconnectAsync(); // THE stop — it disarms the loop and bumps the epoch the swap reads
        platform.BlockTeardownFullTunnel!.Set(); // the kernel lets go — the teardown finishes

        await WaitUntilAsync(() => engine.State == TunnelState.Idle && engine.Status == "disconnected" && !engine.AutoReconnectActive, 5_000);
        Assert.Equal(1, platform.Count("create-tun")); // the original session only — no second TUN was created
        Assert.Equal(TunnelState.Idle, engine.State);
        Assert.Equal("disconnected", engine.Status);
        Assert.False(engine.AutoReconnectActive);
    }

    [Fact]
    public async Task Shutdown_During_Reconnect_Teardown_Starts_No_Session()
    {
        // AC2: the same parked window, but the stop is the service's — ShutdownCompleted must resolve (riding the
        // in-flight teardown) and the platform must record no CreateTun/SetupFullTunnel after it: the loop builds
        // nothing once the process is on its way out (#241's debris class, closed at the swap).
        var (fx, engine, platform, _) = await ConnectSessionAsync("recon-shutdown-teardown");
        await using var fixture = fx;
        await ArmLoopParkedInTeardownAsync(engine, platform);

        var tunBefore = platform.Count("create-tun");
        var fullTunnelBefore = platform.Count("setup-full-tunnel");
        engine.Shutdown(); // THE stop — the loop's cts cancels and the epoch bumps before the gate releases
        platform.BlockTeardownFullTunnel!.Set(); // the kernel lets go
        await engine.ShutdownCompleted.WaitAsync(TimeSpan.FromSeconds(10)); // the signal resolves with the teardown finished — a timeout throws, failing the test
        await Task.Delay(500); // give a broken loop ample time to walk into ConnectCore — nothing may follow the stop
        Assert.Equal(tunBefore, platform.Count("create-tun")); // no second TUN after the shutdown
        Assert.Equal(fullTunnelBefore, platform.Count("setup-full-tunnel")); // and no new session's routing either
        Assert.Equal(TunnelState.Idle, engine.State);
    }

    [Fact]
    public async Task Disconnect_During_Backoff_Settles_Idle()
    {
        // AC3: a failed reconnect attempt leaves the UI on "reconnecting… (attempt 1/10)" for good when the user
        // disconnects mid-backoff — the stopped loop must settle to Idle / "disconnected" and fire a frame for it.
        var (fx, engine, platform, _) = await ConnectSessionAsync("recon-disconnect-backoff");
        await using var fixture = fx;
        var frames = 0;
        engine.StateChanged += () => Interlocked.Increment(ref frames);

        platform.FailNextCreateTun = true; // the loop's first attempt dies at the platform call…
        platform.LastTun!.Dispose(); // …the pump death arms the loop
        await WaitUntilAsync(() => platform.Count("create-tun") == 2, 10_000); // …the attempt reached CreateTun and failed — the loop is now pacing its backoff
        Assert.StartsWith("reconnecting", engine.Status); // the frozen hero this issue is about

        int atPress = Volatile.Read(ref frames);
        await engine.DisconnectAsync(); // THE stop — it lands inside the backoff window (1 s after attempt #1)
        await WaitUntilAsync(() => engine.State == TunnelState.Idle && !engine.Status.StartsWith("reconnecting", StringComparison.Ordinal), 5_000);
        Assert.Equal("disconnected", engine.Status);
        Assert.True(Volatile.Read(ref frames) > atPress); // a StateChanged frame fired for the settle
    }

    [Fact]
    public async Task Disconnect_During_Connect_Build_Supersedes_It()
    {
        // AC4: a user Connect parked inside the platform's CreateTun, with the user's Disconnect landing meanwhile —
        // the build must come back "superseded", install nothing, and leave the state the stop settled to alone.
        var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = new Engine(platform)
        {
            DnsBindPort = TakeFreeUdpPort(),
            DohProviderRoutesStatePath = TempFile(),
            LocalExitStatePath = TempFile(),
            ProviderHostResolver = _ => throw new InvalidOperationException("system DNS mode — no hostname resolution anywhere"),
        };
        engine.SocketMarkEscapes = false;
        var (cfg, _) = fx.Mint(name: "recon-superseded-build");
        var p = new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort,
            Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, "recon-superseded-build");
        try
        {
            platform.BlockCreateTun = new ManualResetEventSlim(false);
            var connect = Task.Run(() => engine.Connect(p)); // parked inside the platform's CreateTun…
            await WaitUntilAsync(() => platform.Count("create-tun") == 1, 10_000);
            await engine.DisconnectAsync(); // THE stop — the epoch bumps while the build is still resolving
            platform.BlockCreateTun!.Set(); // the platform lets go — the build walks into the swap

            var err = await connect;
            Assert.Contains("superseded", err, StringComparison.Ordinal); // the spec's exact loser message
            Assert.Equal(TunnelState.Idle, engine.State); // nothing installed — the state the stop settled to stays
            Assert.Null(engine.ProfileLabel); // no session exists
            Assert.False(engine.AutoReconnectActive);
        }
        finally
        {
            engine.Shutdown();
            await fx.DisposeAsync();
        }
    }

    [Fact]
    public async Task User_Connect_During_Backoff_Supersedes_The_Loop()
    {
        // AC5 (the behaviour-preservation half): a user Connect during the loop's backoff still supersedes it — its
        // own session starts and the loop makes no further attempt. The epoch the connect captures is the CURRENT one
        // (a connect never bumps it), and the swap's owner check passes for the build that disarmed the loop.
        var (fx, engine, platform, p) = await ConnectSessionAsync("recon-user-connect-supersedes");
        await using var fixture = fx;
        platform.FailNextCreateTun = true; // the loop's first attempt dies at the platform call…
        platform.LastTun!.Dispose(); // …the pump death arms the loop
        await WaitUntilAsync(() => platform.Count("create-tun") == 2, 10_000); // …the attempt failed — the loop is pacing its backoff

        Assert.Null(engine.Connect(p)); // THE user's press — disarms the loop and builds its own session
        await WaitUntilAsync(() => engine.State == TunnelState.Connected);
        Assert.Equal(3, platform.Count("create-tun")); // original + the failed loop attempt + the user's connect
        await Task.Delay(1_500); // past any backoff the loop could still have been pacing
        Assert.Equal(3, platform.Count("create-tun")); // …and no fourth attempt fired
        Assert.Equal(TunnelState.Connected, engine.State);
        Assert.False(engine.AutoReconnectActive);
        engine.Shutdown(); // leave nothing running for the next test
    }

    [Fact]
    public async Task Pump_Death_In_The_Stop_Window_Arms_No_Session()
    {
        // FU1 (the residual revival path): a pump death landing BETWEEN DisconnectAsync's DisarmReconnectLoop and its
        // teardown clearing _session — the stop already bumped the epoch, the session is still current, its Cts not yet
        // cancelled — used to arm a loop carrying the POST-stop epoch: the attempt passed the swap (epoch matched, the
        // disarm had run before the arm) and installed a fresh session after the user's Disconnect. The test pins
        // DisconnectAsync inside that window: its "disconnecting…" frame kills the TUN (the pump-death signal) and holds
        // the thread, the pump watch judges with the stop already recorded, then the stop is released — the engine must
        // settle Idle with nothing installed: AutoReconnectActive never true, no second TUN, no session.
        var (fx, engine, platform, _) = await ConnectSessionAsync("recon-pump-death-stop-window");
        await using var fixture = fx; // stops the mesh server once this test is done
        platform.BlockTeardownFullTunnel = new ManualResetEventSlim(false); // the stop's teardown parks here once the window closes

        using var hold = new ManualResetEventSlim(false);      // the test releases it once the watch has judged
        using var tunKilled = new ManualResetEventSlim(false); // the handler's TUN dispose has happened
        var fired = 0;
        engine.StateChanged += () =>
        {
            if (engine.Status != "disconnecting…" || Interlocked.Exchange(ref fired, 1) != 0) { return; }
            platform.LastTun!.Dispose(); // the pump dies INSIDE the window — after the epoch bump, before the stop's Cts.Cancel
            tunKilled.Set();
            hold.Wait(TimeSpan.FromSeconds(15)); // pin DisconnectAsync between the bump and the cancel — bounded, never wedged
        };

        try
        {
            _ = Task.Run(() => engine.DisconnectAsync()); // the stop runs on a worker thread — the handler below pins it inside the window
            Assert.True(tunKilled.Wait(TimeSpan.FromSeconds(10)), "the stop's disconnecting frame never fired"); // the device is gone — the pump watch is about to judge

            var armed = true;
            try { await WaitUntilAsync(() => engine.AutoReconnectActive, 2_000); }
            catch (TimeoutException) { armed = false; } // the fix refuses the arm — nothing flips, the bounded wait simply elapses

            Assert.False(armed, "a pump death inside the stop window armed a reconnect loop — the session was orphaned by the stop");
            hold.Set(); // the window closes — the stop walks on to its teardown
            await WaitUntilAsync(() => platform.Count("teardown-full-tunnel") == 1, 10_000); // the stop's teardown parks on the platform gate
            platform.BlockTeardownFullTunnel!.Set();
            await WaitUntilAsync(() => engine.State == TunnelState.Idle && engine.Status == "disconnected" && !engine.AutoReconnectActive, 5_000);
            Assert.Equal(1, platform.Count("create-tun")); // the original session only — no second session was built after the stop
            Assert.Null(engine.ProfileLabel); // nothing installed
            Assert.Equal(TunnelState.Idle, engine.State);
            Assert.False(engine.AutoReconnectActive);
        }
        finally
        {
            hold.Set(); // never leave the handler parked if an assertion above failed
            platform.BlockTeardownFullTunnel!.Set();
            engine.Shutdown(); // leave nothing running for the next test
        }
    }
}
