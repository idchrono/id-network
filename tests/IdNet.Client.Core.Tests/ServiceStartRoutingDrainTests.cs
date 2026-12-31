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

/// <summary>Plan service-start-cleanup-drain (#148) task 01: the service start (<c>--config FILE</c> auto-connect) drains the
/// routing debris a killed previous run left BEFORE connecting — the promise the docs (deploy-run §cleanup-routing, leak-guard
/// debris table) always made while the code called cleanup-routing only from the one-shot subcommand. A real
/// <see cref="ClientHost.RunAsync"/> service run (web off, stop-request seam) against a recording platform proves the drain
/// happens exactly once and before the connect attempt reaches the kernel (CreateTun), and that the host still shuts down
/// cleanly. The host logs through the process-wide AppLog — serialized with the engine-shared collection like every
/// AppLog-touching class.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class ServiceStartRoutingDrainTests : IDisposable
{
    private const string Binary = "idnet-client-test";
    private const string Usage = "idnet-client-test  start: profiles + web UI | cleanup-routing | -h | -v";

    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-svc-drain-").FullName;
    private readonly string? _prevConfigDir = ConfigPaths.OverrideDirectory;

    public void Dispose()
    {
        ConfigPaths.OverrideDirectory = _prevConfigDir;
        try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Service_Start_Drains_Routing_Debris_Once_Before_The_Auto_Connect()
    {
        ConfigPaths.OverrideDirectory = _dir; // profiles, settings, ctl.sock, routing.json — all land here
        var cfgPath = Path.Combine(_dir, "svc.json");
        File.WriteAllText(cfgPath, new ClientConfig
        {
            Server = "127.0.0.1",
            TcpPort = 1,
            UdpPort = 1,
            ServerPubHex = Convert.ToHexString(KeyPair.Generate().Public).ToLowerInvariant(),
            Network = NetworkInfo.DefaultNetworkId,
            ClientId = "c1",
            NodeKeyHex = new string('a', 64),
        }.ToJson());

        var platform = new RecordingPlatform();
        using var stop = new CancellationTokenSource();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        int code;
        try
        {
            Console.SetOut(new StringWriter());
            Console.SetError(new StringWriter());
            var host = ClientHost.RunAsync(["--config", cfgPath, "--web", "off"], new ClientHostOptions(Binary, Usage, platform), stop.Token);

            // Service mode drives RequestConnect synchronously inside RunAsync's start; the connect attempt dies at the fake's
            // CreateTun — once that call is recorded, both the drain and the attempt the drain must precede are in the log.
            await Wait.UntilAsync(() => platform.Has("create-tun"), TimingBudget.Beat(500)); // the old 10 s deadline as a ratio of the 20 ms sampling beat

            Assert.Equal(["converge-service-artifacts", "cleanup-routing", "create-tun"], platform.Calls); // once each: the artifact converge FIRST, then the drain, both before the connect attempt reaches the kernel
            stop.Cancel();
            code = await host;
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }

        Assert.Equal(0, code); // the service stop seam still runs the exact teardown
    }

    /// <summary>Spec #319: the drain no longer keys on <c>--config</c> — #277 scrubs that argument after the first boot,
    /// so a bootstrapped service (profiles + standing desire on disk, unit carrying no --config any more) must STILL
    /// drain exactly once before its desired-state restore dials. The fake reports the service shape
    /// (<see cref="IClientPlatform.IsServiceProcess"/> — systemd parent PID 1 / the SCM entry).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Service_Start_Without_Config_Still_Drains_Once_Before_The_Restore_Dials()
    {
        ConfigPaths.OverrideDirectory = _dir;
        ProfileStore.Save([Stored("p1", "c1", new string('a', 64))], "p1"); // bootstrapped long ago: profiles.json is authoritative
        new ConnectionStateStore().MarkConnected("p1");                      // the standing desire the restart restores

        var platform = new RecordingPlatform { Service = true };
        using var stop = new CancellationTokenSource();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        int code;
        try
        {
            Console.SetOut(new StringWriter());
            Console.SetError(new StringWriter());
            var host = ClientHost.RunAsync(["--web", "off"], new ClientHostOptions(Binary, Usage, platform), stop.Token);

            await Wait.UntilAsync(() => platform.Has("create-tun"), TimingBudget.Beat(500)); // the old 10 s deadline as a ratio of the 20 ms sampling beat

            Assert.Equal(["converge-service-artifacts", "cleanup-routing", "create-tun"], platform.Calls); // the converge + the service drain each ran once, BEFORE the restore dial reached the kernel
            stop.Cancel();
            code = await host;
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }

        Assert.Equal(0, code);
    }

    /// <summary>The other half of #319's gate: an interactive start (IsServiceProcess false, no --config) never drains —
    /// an elevated second session or a sudo start must not tear down the LIVE service's state (the plan's rejected
    /// "drain on every start, any mode"). The desire restore still dials; nothing drains.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Interactive_Start_Without_Config_Never_Drains()
    {
        ConfigPaths.OverrideDirectory = _dir;
        ProfileStore.Save([Stored("p1", "c1", new string('a', 64))], "p1");
        new ConnectionStateStore().MarkConnected("p1");

        var platform = new RecordingPlatform(); // Service stays false — the plain desktop shape
        using var stop = new CancellationTokenSource();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        int code;
        try
        {
            Console.SetOut(new StringWriter());
            Console.SetError(new StringWriter());
            var host = ClientHost.RunAsync(["--web", "off"], new ClientHostOptions(Binary, Usage, platform), stop.Token);

            await Wait.UntilAsync(() => platform.Has("create-tun"), TimingBudget.Beat(500)); // the old 10 s deadline as a ratio of the 20 ms sampling beat

            Assert.Equal(["create-tun"], platform.Calls); // the restore dialed; the service drain never ran for an interactive start
            stop.Cancel();
            code = await host;
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }

        Assert.Equal(0, code);
    }

    /// <summary>Plan leak-guard-yields-this-device (#172): the same start-time drain discipline extended to the leak
    /// guard — the OS egress block survives process death (on Windows even the reboot) and only the --config path
    /// drained anything. A bare (interactive) start whose unmatched-traffic target is "this device" removes guard
    /// debris BEFORE the desire restore can dial; a tunnel-target start touches NOTHING (the #148 posture: a standing
    /// block belongs to a standing tunnel desire).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Local_Target_Start_Drains_Guard_Debris_Before_Anything_Else()
    {
        ConfigPaths.OverrideDirectory = _dir;
        File.WriteAllText(Path.Combine(_dir, "routing.json"), """{"Default":"local"}"""); // plan one-routing-table #283: the flat top-level "Default" // the target STOOD local — as in the user's repro

        var platform = new GuardRecordingPlatform();
        using var stop = new CancellationTokenSource();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        int code;
        try
        {
            Console.SetOut(new StringWriter());
            Console.SetError(new StringWriter());
            var host = ClientHost.RunAsync(["--web", "off"], new ClientHostOptions(Binary, Usage, platform), stop.Token);

            await Wait.UntilAsync(() => platform.Has("guard-remove"), TimingBudget.Beat(500)); // the old 10 s deadline as a ratio of the 20 ms sampling beat

            Assert.Equal(["guard-remove"], platform.Calls); // the predecessor's block drained once, and nothing else the fake records happened
            stop.Cancel();
            code = await host;
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }

        Assert.Equal(0, code);
    }

    /// <summary>Plan leak-guard-yields-this-device (#172) read through spec #319's second half: a STANDING connect
    /// desire on a tunnel target owns its block — such a start touches nothing. (The no-desire twin, where the start
    /// lifts the now-debris block with its reason line, is pinned in LeakGuardLifecycleTests; the AC's service-start
    /// wording is this exact reconcile.)</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Tunnel_Target_With_A_Standing_Desire_Touches_The_Guard_Not()
    {
        ConfigPaths.OverrideDirectory = _dir; // the auto (tunnel) default stands
        // issue #490: the guard is opt-in — the standing block this scenario owns was armed by a guarded run, so the
        // setting is on. A tunnel-target start with the setting OFF would lift the block as debris (the idle-toggle-off AC).
        File.WriteAllText(Path.Combine(_dir, "routing.json"), """{"LeakGuard":true}""");
        ProfileStore.Save([Stored("p1", "c1", new string('a', 64))], "p1");
        new ConnectionStateStore().MarkConnected("p1"); // the wanted connection the restore re-dials

        var platform = new GuardRecordingPlatform();
        using var stop = new CancellationTokenSource();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        int code;
        try
        {
            Console.SetOut(new StringWriter());
            Console.SetError(new StringWriter());
            var host = ClientHost.RunAsync(["--web", "off"], new ClientHostOptions(Binary, Usage, platform), stop.Token);

            await Wait.UntilAsync(() => platform.Has("create-tun"), TimingBudget.Beat(500)); // the old 10 s deadline as a ratio of the 20 ms sampling beat

            Assert.DoesNotContain("guard-remove", platform.Calls); // a tunnel intent's standing block is the desire's own — untouched at start
            stop.Cancel();
            code = await host;
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }

        Assert.Equal(0, code);
    }

    /// <summary>A stored profile shape (as in ServiceModeBootstrapTests): dead ports, placeholder server key — the
    /// restore dial records CreateTun and dies there, deterministically.</summary>
    private static Profile Stored(string id, string clientId, string nodeKey) => new()
    {
        Id = id,
        Name = id,
        Host = "127.0.0.1",
        TcpPort = 1,
        UdpPort = 1,
        ServerPubHex = ControlClient.ServerPubHexPlaceholder,
        NodeKeyHex = nodeKey,
        ClientId = clientId,
        Network = NetworkInfo.DefaultNetworkId,
    };

    /// <summary>Records the three calls this spec pins (converge, drain, connect attempt); every other kernel-touching member refuses by name (a start that
    /// walked past the connect attempt would fail the test, not simulate a tunnel). <see cref="Service"/> flips the #319
    /// service-process shape (what systemd parent-PID-1 detection and the SCM entry report in production).</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        private readonly List<string> _calls = [];

        public bool Service { get; init; }

        public IReadOnlyList<string> Calls { get { lock (_calls) { return [.. _calls]; } } }
        public bool Has(string call) { lock (_calls) { return _calls.Contains(call); } }
        private void Record(string call) { lock (_calls) { _calls.Add(call); } }

        public string Name => "test";
        public bool IsServiceProcess => Service;
        public void ConvergeServiceArtifacts() => Record("converge-service-artifacts"); // #319: the service start converges the installed unit/plist/service-args right before its drain — pinned like the drain itself
        public void CleanupRouting() => Record("cleanup-routing");
        public ITun CreateTun() { Record("create-tun"); throw new PlatformNotSupportedException("a service-start drain test never opens a TUN"); }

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

    /// <summary>The same recorder wearing the leak-guard seam: installs/removes land in the call log by name; every
    /// other kernel-touching member refuses by name.</summary>
    private sealed class GuardRecordingPlatform : IClientPlatform, ILeakGuard
    {
        private readonly List<string> _calls = [];

        public IReadOnlyList<string> Calls { get { lock (_calls) { return [.. _calls]; } } }
        public bool Has(string call) { lock (_calls) { return _calls.Contains(call); } }
        private void Record(string call) { lock (_calls) { _calls.Add(call); } }

        public string Name => "guard-test";
        public void CleanupRouting() => Record("cleanup-routing");
        public ITun CreateTun() { Record("create-tun"); throw new PlatformNotSupportedException("a guard-drain start test never opens a TUN"); }

        public void Install(GuardPolicy policy) => Record("guard-install");
        public bool Remove() { Record("guard-remove"); return true; }
        public bool GuardInstalled { get; private set; }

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
