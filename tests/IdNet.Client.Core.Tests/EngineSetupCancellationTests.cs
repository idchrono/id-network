using System.Net;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Issue #415 — a Disconnect that lands while the pump is mid-setup must leave nothing installed and
/// nothing published after the stop. A real Engine session (MeshServerFixture + LoopbackTun) drives the seam
/// against a recording platform that can PARK each setup step on a gate the test controls: the step parks,
/// <c>DisconnectAsync</c> starts without being awaited, the gate releases, and the ordered call log + the
/// observed <c>StateChanged</c> frames + the final State tell whether the teardown waited for the step in
/// progress and whether any later step landed after the removals. Pre-#415 the pump installed unconditionally
/// after its last cancellation check: these tests fail against it (routes/NAT land after the teardown's removals
/// and a Connected frame follows the Idle one).</summary>
[Collection("engine-session")] // runs a real Engine/DesktopApp but shares no process-wide static (spec #617 inventory) — the engine-only lane
public sealed class EngineSetupCancellationTests
{
    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 20_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    private static string TempFile(string prefix) => Path.Combine(TestTempDir.Create(prefix), $"idnet-{prefix}-{Guid.NewGuid():N}.json");

    /// <summary>The OS layer under test: records every kernel-facing call in order, and can park the three setup
    /// steps this issue is about on gates the test controls (<see cref="ConfigureInterface"/>,
    /// <see cref="SetupFullTunnel"/>, <see cref="SetupExitNodeNat"/>) — the park IS the mid-setup window a
    /// Disconnect must not slip through. Never touches this machine's routing or DNS.</summary>
    private sealed class ParkingPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];

        /// <summary>Set before the test starts the disconnect: the matching setup call waits here until the test
        /// releases it — the pump parks mid-step, the stop lands on a live session.</summary>
        public ManualResetEventSlim? ParkConfigureInterface;
        public ManualResetEventSlim? ParkSetupFullTunnel;
        public ManualResetEventSlim? ParkSetupExitNodeNat;

        public string Name => "recording";
        public ITun CreateTun() { Log("create-tun"); return LoopbackTun.CreatePair().A; } // the engine owns (and disposes) its end
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) { Log($"configure-interface {ip}"); ParkConfigureInterface?.Wait(); }
        public void SetupFullTunnel(TunnelRouting r) { Log("setup-full-tunnel"); ParkSetupFullTunnel?.Wait(); }
        public void TeardownFullTunnel(TunnelRouting r) => Log("teardown-full-tunnel");
        public string? ExitNodeUnsupported => null; // the exit role is supported here — the NAT case connects with it
        public void SetupExitNodeNat() { Log("setup-exit-nat"); ParkSetupExitNodeNat?.Wait(); }
        public void TeardownExitNodeNat() => Log("teardown-exit-nat");
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => Log($"dns-redirect :{localPort}");
        public void TeardownDnsRedirect() => Log("teardown-dns-redirect");
        public string? LocalExitUnsupported => null; // per-destination routing available — the router exists and could add rows
        public void SetupLocalExitBase(TunnelRouting r) => Log("setup-local-exit-base");
        public void InstallGlobalTunnelDefault() => Log("install-global");
        public void RemoveGlobalTunnelDefault() => Log("remove-global");
        public void AddDirectRoute(IPAddress destination) => Log($"add-direct {destination}");
        public void AddTunnelRoute(IPAddress destination) => Log($"add-tunnel {destination}");
        public void RemoveDirectRoute(IPAddress destination) => Log($"remove-direct {destination}");
        public void RemoveTunnelRoute(IPAddress destination) => Log($"remove-tunnel {destination}");
        public void AddTunnelPrefixRoute(string cidr) => Log($"add-tunnel-prefix {cidr}");   // issue #622: the ip-row prefix rule
        public void RemoveTunnelPrefixRoute(string cidr) => Log($"remove-tunnel-prefix {cidr}");
        public void CleanupRouting() => Log("cleanup-routing");
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);

        private void Log(string what)
        {
            lock (_gate)
            {
                _calls.Add(what);
            }
        }

        /// <summary>Every recorded call, in order — the assertion surface for "nothing after the teardown's call".</summary>
        public IReadOnlyList<string> Calls
        {
            get { lock (_gate) { return [.. _calls]; } }
        }

        public int Count(string prefix)
        {
            lock (_gate)
            {
                return _calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal));
            }
        }
    }

    /// <summary>Connects a real session and waits until the pump parks inside the platform call named by
    /// <paramref name="parkedOn"/>. <paramref name="armPark"/> arms the platform's closed park gate BEFORE the
    /// connect — the pump then provably sits inside the gated call (the Log precedes the wait, so the count
    /// reaching 1 means the step is in progress, not yet finished).</summary>
    private static async Task<(MeshServerFixture Fx, Engine Engine, ParkingPlatform Platform, string StateFile)> ConnectParkedAsync(
        bool exitNode, string parkedOn, Action<ParkingPlatform> armPark)
    {
        var fx = MeshServerFixture.Create();
        var platform = new ParkingPlatform();
        armPark(platform);
        var stateFile = TempFile("setup-cancel");
        var engine = TestClientApp.CreateEngine(platform);
        engine.DohProviderRoutesStatePath = TempFile("setup-cancel-doh");
        engine.LocalExitStatePath = stateFile; // never the real client state dir
        engine.ProviderHostResolver = _ => throw new InvalidOperationException("plain forwarding entries are dialed by number — no hostname resolution anywhere");
        engine.SocketMarkEscapes = false; // the same session shape on every OS: host-routed provider, SO_MARK never assumed
        try
        {
            var (cfg, _) = fx.Mint(name: exitNode ? "setup-cancel-exit" : "setup-cancel");
            Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, exitNode ? "setup-cancel-exit" : "setup-cancel",
                ExitNode: exitNode, DnsMode: ClientDnsMode.DnsForwarding, DohProviders: ["192.0.2.1"])));
            await WaitUntilAsync(() => platform.Count(parkedOn) == 1); // the pump sits inside the gated platform call
            return (fx, engine, platform, stateFile);
        }
        catch
        {
            engine.Shutdown();
            await fx.DisposeAsync();
            throw;
        }
    }

    /// <summary>Starts the disconnect WITHOUT awaiting it, waits until the stop has progressed as far as it can
    /// while the step is still parked — with the fix the teardown waits on the session's install lock and the
    /// status stays "disconnecting…"; pre-#415 the removals run beside the parked step and the status settles on
    /// the final "disconnected" — then releases the park and awaits the stop to its end.</summary>
    private static async Task ParkedDisconnectAsync(Engine engine, Action release)
    {
        var disconnect = Task.Run(engine.DisconnectAsync); // the stop lands while the step is in progress…
        await WaitUntilAsync(() => engine.Status is "disconnecting…" or "disconnected", 10_000); // …the stop claimed the session…
        await Task.Delay(250); // …and its teardown reached the install-lock wait (pre-#415: the removals already ran)
        release(); // the kernel lets go — the parked step finishes under the lock it holds
        await disconnect; // the stop runs to its end (pre-#415: it ends over the still-installing pump)
    }

    /// <summary>Records every <see cref="Engine.StateChanged"/> frame's observed State and asserts the #415 rule:
    /// no frame observes Connected after a frame observed Idle for that session.</summary>
    private static void Assert_No_Connected_After_Idle(List<TunnelState> frames, object gate)
    {
        lock (gate)
        {
            var firstIdle = frames.IndexOf(TunnelState.Idle);
            if (firstIdle >= 0)
            {
                Assert.DoesNotContain(TunnelState.Connected, frames.Skip(firstIdle + 1));
            }
        }
    }

    /// <summary>The call log tail after the teardown's full-tunnel removal must hold no install call.</summary>
    private static void Assert_Nothing_Installed_After(string prefix, IReadOnlyList<string> calls)
    {
        var at = -1;
        for (var i = 0; i < calls.Count; i++)
        {
            if (calls[i] == prefix) { at = i; } // the LAST such call — the teardown's removal
        }

        Assert.True(at >= 0, $"the teardown never recorded {prefix}");
        foreach (var forbidden in new[] { "add-direct", "add-tunnel", "dns-redirect", "setup-local-exit-base" })
        {
            Assert.DoesNotContain(calls.Skip(at + 1), c => c.StartsWith(forbidden, StringComparison.Ordinal));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disconnect_During_Full_Tunnel_Setup_Leaves_Nothing_Installed()
    {
        // AC1: the pump parks inside SetupFullTunnel; the Disconnect's teardown must wait for that step, and once
        // it runs, NO install call (provider/direct routes, DNS redirection, local-exit base) may land after its
        // TeardownFullTunnel — and the session must stay Idle.
        var gate = new ManualResetEventSlim(false);
        var (fx, engine, platform, stateFile) = await ConnectParkedAsync(exitNode: false, "setup-full-tunnel", p => p.ParkSetupFullTunnel = gate);
        await using var fixture = fx; // stops the mesh server once this test is done
        var frames = new List<TunnelState>();
        var framesGate = new object();
        engine.StateChanged += () => { lock (framesGate) { frames.Add(engine.State); } };
        try
        {
            await ParkedDisconnectAsync(engine, () => gate.Set());

            Assert_Nothing_Installed_After("teardown-full-tunnel", platform.Calls);
            Assert.Equal(1, platform.Count("setup-full-tunnel"));       // the parked step ran to completion…
            Assert.Equal(1, platform.Count("teardown-full-tunnel"));    // …and the teardown removed exactly once
            Assert.Equal(TunnelState.Idle, engine.State);
            await Task.Delay(2_000); // margin beat — …and nothing re-publishes Connected afterwards
            Assert.Equal(TunnelState.Idle, engine.State);
            Assert_No_Connected_After_Idle(frames, framesGate);
        }
        finally
        {
            gate.Set();
            engine.Shutdown();
            try { File.Delete(stateFile); } catch { /* temp cleanup */ }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disconnect_During_Exit_Nat_Setup_Leaves_No_Nat()
    {
        // AC2: an exit-role session parks inside SetupExitNodeNat; the stop's NAT removal must be the LAST NAT
        // call recorded — no setup lands after it, and the session stays Idle with no Connected frame after Idle.
        var gate = new ManualResetEventSlim(false);
        var (fx, engine, platform, stateFile) = await ConnectParkedAsync(exitNode: true, "setup-exit-nat", p => p.ParkSetupExitNodeNat = gate);
        await using var fixture = fx;
        var frames = new List<TunnelState>();
        var framesGate = new object();
        engine.StateChanged += () => { lock (framesGate) { frames.Add(engine.State); } };
        try
        {
            await ParkedDisconnectAsync(engine, () => gate.Set());

            var natCalls = platform.Calls.Where(c => c.StartsWith("setup-exit-nat", StringComparison.Ordinal) || c.StartsWith("teardown-exit-nat", StringComparison.Ordinal)).ToList();
            Assert.Equal(["setup-exit-nat", "teardown-exit-nat"], natCalls); // the removal is the last (and only) NAT call after the setup
            Assert.Equal(1, platform.Count("setup-exit-nat"));
            Assert.Equal(1, platform.Count("teardown-exit-nat"));
            Assert.Equal(TunnelState.Idle, engine.State);
            await Task.Delay(2_000);  // a documented margin beat
            Assert.Equal(TunnelState.Idle, engine.State);
            Assert_No_Connected_After_Idle(frames, framesGate);
        }
        finally
        {
            gate.Set();
            engine.Shutdown();
            try { File.Delete(stateFile); } catch { /* temp cleanup */ }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disconnect_During_Interface_Setup_Installs_No_Routes()
    {
        // AC3: the pump parks inside ConfigureInterface — the FIRST install step; after the release nothing at all
        // may be installed (no full-tunnel/local-exit base, no NAT) and the session is Idle.
        var gate = new ManualResetEventSlim(false);
        var (fx, engine, platform, stateFile) = await ConnectParkedAsync(exitNode: false, "configure-interface", p => p.ParkConfigureInterface = gate);
        await using var fixture = fx;
        var frames = new List<TunnelState>();
        var framesGate = new object();
        engine.StateChanged += () => { lock (framesGate) { frames.Add(engine.State); } };
        try
        {
            await ParkedDisconnectAsync(engine, () => gate.Set());

            Assert.Equal(0, platform.Count("setup-full-tunnel"));      // the base never installs…
            Assert.Equal(0, platform.Count("setup-local-exit-base")); // …nor the local base…
            Assert.Equal(0, platform.Count("setup-exit-nat"));        // …nor any NAT
            Assert.Equal(1, platform.Count("configure-interface"));   // the parked step itself ran to completion…
            Assert.Equal(1, platform.Count("teardown-full-tunnel"));  // …and the teardown removed the session
            Assert.Equal(TunnelState.Idle, engine.State);
            await Task.Delay(2_000);  // a documented margin beat
            Assert.Equal(TunnelState.Idle, engine.State);
            Assert_No_Connected_After_Idle(frames, framesGate);
        }
        finally
        {
            gate.Set();
            engine.Shutdown();
            try { File.Delete(stateFile); } catch { /* temp cleanup */ }
        }
    }
}
