using System.Net;
using System.Net.Sockets;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Issue #241 — the shutdown teardown must complete before the process is allowed to exit. A real Engine
/// session (MeshServerFixture + LoopbackTun behind a recording platform, no root) drives the seam: <c>Shutdown()</c>
/// captures the teardown instead of discarding it, <c>ShutdownCompleted</c> resolves only after the platform's
/// route/DNS removal has actually run, and <c>WaitForShutdownCompletion(cap)</c> returns at the cap on a wedged
/// teardown instead of hanging the waiting ClientHost shutdown path. The end-to-end stop (Ctrl+C / SCM with the
/// real platform, spec AC1/AC2) is a manual check — this process cannot touch the machine's routing.</summary>
[Collection("engine-session")] // runs a real Engine against a live CoordinationServer — serialized with the other engine classes
public sealed class ShutdownTeardownCompletionTests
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

    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"idnet-shutdown-teardown-{Guid.NewGuid():N}.json");

    /// <summary>The OS layer under test: records every kernel-facing call, can park each teardown step on a gate the
    /// test controls (so the completion signal is proven against the REAL teardown order, never against Task.Run
    /// scheduling), and never touches this machine's routing or DNS.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];

        /// <summary>Set before <c>Shutdown()</c>: the matching teardown call waits here until the test releases it —
        /// the scripted wedge the cap must survive.</summary>
        public ManualResetEventSlim? BlockTeardownDnsRedirect;
        public ManualResetEventSlim? BlockTeardownFullTunnel;

        public string Name => "recording";
        public ITun CreateTun() { Log("create-tun"); return LoopbackTun.CreatePair().A; } // the engine owns (and disposes) its end
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => Log($"configure-interface {ip}");
        public void SetupFullTunnel(TunnelRouting r) => Log("setup-full-tunnel");
        public void TeardownFullTunnel(TunnelRouting r) { Log("teardown-full-tunnel"); BlockTeardownFullTunnel?.Wait(); }
        public string? ExitNodeUnsupported => "not needed in this test"; // never an exit node here — the NAT path stays off-limits
        public void SetupExitNodeNat() => throw new NotSupportedException();

        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => Log($"dns-redirect :{localPort}");
        public void TeardownDnsRedirect() { Log("teardown-dns-redirect"); BlockTeardownDnsRedirect?.Wait(); }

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

    /// <summary>A live full-tunnel session whose system-DNS redirection IS installed (a plain dns-forwarding list —
    /// dialed by number, so the test resolves no hostname and dials nothing real), giving both teardown calls the
    /// spec names: <c>TeardownDnsRedirect</c> and <c>TeardownFullTunnel</c>.</summary>
    private static async Task<(MeshServerFixture Fx, Engine Engine, RecordingPlatform Platform)> ConnectRedirectedSessionAsync()
    {
        var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = new Engine(platform)
        {
            DnsBindPort = TakeFreeUdpPort(),
            DohProviderRoutesStatePath = TempFile(),
            LocalExitStatePath = TempFile(), // never the real client state dir
            ProviderHostResolver = _ => throw new InvalidOperationException("plain forwarding entries are dialed by number — no hostname resolution anywhere"),
        };
        engine.SocketMarkEscapes = false; // the same session shape on every OS: host-routed provider, SO_MARK never assumed
        try
        {
            var (cfg, _) = fx.Mint(name: "teardown-witness");
            Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, "teardown-witness",
                DnsMode: ClientDnsMode.DnsForwarding, DohProviders: ["192.0.2.1"])));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true });
            return (fx, engine, platform);
        }
        catch
        {
            engine.Shutdown();
            await fx.DisposeAsync();
            throw;
        }
    }

    [Fact]
    public async Task Shutdown_Signal_Resolves_Only_After_Platform_Teardown()
    {
        // Spec AC3 (fake platform): the completion signal is tied to the real teardown, not to Task.Run timing.
        // While the LAST platform teardown call is parked, the signal must not complete; the earlier call in the
        // same sequence (the DNS-redirect removal) must already have happened by then, and by the time the signal
        // resolves both did — exactly once, even though Shutdown() was claimed twice.
        var (fx, engine, platform) = await ConnectRedirectedSessionAsync();
        await using var fixture = fx; // stops the mesh server once this test is done
        platform.BlockTeardownFullTunnel = new ManualResetEventSlim(false);
        engine.Shutdown();
        engine.Shutdown(); // idempotent: the second claim must not start a second teardown task
        await WaitUntilAsync(() => platform.Count("teardown-full-tunnel") == 1, 10_000); // the teardown thread reached the parked platform call…
        Assert.Equal(1, platform.Count("teardown-dns-redirect")); // …so the earlier step of this same teardown already ran…
        var parked = await Task.WhenAny(engine.ShutdownCompleted, Task.Delay(100)); // …and while it sits there (the gate is the only way out) the signal must not look done
        Assert.True(parked != engine.ShutdownCompleted);
        platform.BlockTeardownFullTunnel.Set(); // the kernel lets go
        await engine.ShutdownCompleted.WaitAsync(TimeSpan.FromSeconds(10)); // the signal resolves with the teardown finished — a timeout throws, failing the test
        Assert.True(engine.WaitForShutdownCompletion(TimeSpan.Zero)); // a caller arriving after completion proceeds instantly
        Assert.Equal(1, platform.Count("teardown-full-tunnel")); // no double teardown after the wait resolved
        Assert.Equal(TunnelState.Idle, engine.State); // the session is gone when the waiter proceeds
    }

    [Fact]
    public async Task Wedged_Teardown_Cap_Returns_False_Then_Shutdown_Proceeds()
    {
        // Spec AC4: a teardown that exceeds the cap must not hang the waiting shutdown. The wedge here is the
        // DNS-redirect removal — the step that runs under the engine's DNS gate, i.e. the nastiest place to stall.
        // The bounded wait returns false at the cap (ClientHost would log and proceed); once the wedge releases,
        // the SAME waiter completes cleanly and the rest of the teardown (the full-tunnel flush) runs.
        var (fx, engine, platform) = await ConnectRedirectedSessionAsync();
        await using var fixture = fx; // stops the mesh server once this test is done
        platform.BlockTeardownDnsRedirect = new ManualResetEventSlim(false);
        engine.Shutdown();
        await WaitUntilAsync(() => platform.Count("teardown-dns-redirect") == 1, 10_000); // the teardown thread sits wedged inside the redirect removal…
        Assert.False(engine.WaitForShutdownCompletion(TimeSpan.FromMilliseconds(500))); // …so the bounded wait returns AT the cap — a timeout signal, no hang
        Assert.Equal(0, platform.Count("teardown-full-tunnel")); // the teardown never got past the wedged step
        platform.BlockTeardownDnsRedirect.Set(); // the wedged kernel call lets go…
        Assert.True(engine.WaitForShutdownCompletion(TimeSpan.FromSeconds(15))); // …and the waiter that proceeded can still finish
        Assert.Equal(1, platform.Count("teardown-full-tunnel")); // the teardown ran to its end
    }

    [Fact]
    public async Task Shutdown_Rides_A_Teardown_Already_In_Flight()
    {
        // Spec "every shutdown entry point": the teardown owner clears the session BEFORE the kernel removals, so a
        // stop that races a Disconnect finds no session while the route/DNS removal is still running. The signal
        // must ride that in-flight teardown — completing at the empty session would exit mid-list, #241's failure.
        var (fx, engine, platform) = await ConnectRedirectedSessionAsync();
        await using var fixture = fx; // stops the mesh server once this test is done
        platform.BlockTeardownDnsRedirect = new ManualResetEventSlim(false);
        // The owner runs on its own thread: DisconnectAsync would otherwise drive the parked teardown synchronously
        // on THIS test thread and never reach the assertions below.
        var disconnect = Task.Run(engine.DisconnectAsync); // this caller OWNS the teardown…
        await WaitUntilAsync(() => platform.Count("teardown-dns-redirect") == 1, 10_000); // …parked mid-list, the session already cleared
        engine.Shutdown(); // finds no session — and must NOT declare the job done over the running teardown
        var parked = await Task.WhenAny(engine.ShutdownCompleted, Task.Delay(100)); // the signal rides the owner, not the empty session
        Assert.True(parked != engine.ShutdownCompleted);
        platform.BlockTeardownDnsRedirect.Set(); // the wedged kernel call lets go…
        await disconnect; // …the owner runs the teardown to its end…
        await engine.ShutdownCompleted.WaitAsync(TimeSpan.FromSeconds(10)); // …and only then does the shutdown signal resolve — a timeout throws, failing the test
        Assert.Equal(1, platform.Count("teardown-full-tunnel")); // exactly one teardown, completed after the stop waited on it
    }

    [Fact]
    public void Shutdown_Without_Session_Signal_Is_Already_Completed()
    {
        // Idle shutdown (every early-return path: no profile connected, service stopped before `up`): the waiter
        // must fall straight through — no teardown, no wait, and a second claim stays a no-op.
        var engine = new Engine(new RecordingPlatform());
        engine.Shutdown();
        Assert.True(engine.ShutdownCompleted.IsCompleted);
        Assert.True(engine.WaitForShutdownCompletion(TimeSpan.Zero));
        engine.Shutdown();
        Assert.True(engine.ShutdownCompleted.IsCompleted);
    }
}
