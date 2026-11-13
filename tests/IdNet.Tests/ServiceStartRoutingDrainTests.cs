using System.Net;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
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
/// cleanly. The host logs through the process-wide AppLog — serialized with the engine-session collection like every
/// AppLog-touching class.</summary>
[Collection("engine-session")]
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

    [Fact]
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
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!platform.Has("create-tun") && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.Equal(["cleanup-routing", "create-tun"], platform.Calls); // once each, the drain FIRST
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

    /// <summary>Plan leak-guard-yields-this-device (#172): the same start-time drain discipline extended to the leak
    /// guard — the OS egress block survives process death (on Windows even the reboot) and only the --config path
    /// drained anything. A bare (interactive) start whose unmatched-traffic target is "this device" removes guard
    /// debris BEFORE the desire restore can dial; a tunnel-target start touches NOTHING (the #148 posture: a standing
    /// block belongs to a standing tunnel desire).</summary>
    [Fact]
    public async Task Local_Target_Start_Drains_Guard_Debris_Before_Anything_Else()
    {
        ConfigPaths.OverrideDirectory = _dir;
        File.WriteAllText(Path.Combine(_dir, "routing.json"), "{\"ExitNodes\":{\"Default\":\"local\"}}"); // the target STOOD local — as in the user's repro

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

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!platform.Has("guard-remove") && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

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

    [Fact]
    public async Task Tunnel_Target_Start_Touches_The_Guard_Not()
    {
        ConfigPaths.OverrideDirectory = _dir; // no routing.json — the auto (tunnel) default stands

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
            await Task.WhenAny(host, Task.Delay(500)); // the reconcile is the first thing RunAsync does after building the app — any drift would show by now
            Assert.False(host.IsCompleted);
            Assert.Empty(platform.Calls); // a tunnel intent's standing block is the desire's own — untouched at start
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

    /// <summary>Records the two calls this spec is about; every other kernel-touching member refuses by name (a start that
    /// walked past the connect attempt would fail the test, not simulate a tunnel).</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        private readonly List<string> _calls = [];

        public IReadOnlyList<string> Calls { get { lock (_calls) { return [.. _calls]; } } }
        public bool Has(string call) { lock (_calls) { return _calls.Contains(call); } }
        private void Record(string call) { lock (_calls) { _calls.Add(call); } }

        public string Name => "test";
        public void CleanupRouting() => Record("cleanup-routing");
        public ITun CreateTun() { Record("create-tun"); throw new PlatformNotSupportedException("a service-start drain test never opens a TUN"); }

        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => throw new PlatformNotSupportedException();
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
        public void AddTunnelSubnet(string cidr) => throw new PlatformNotSupportedException();
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
        public void RemoveTunnelSubnet(string cidr) { }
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
        public void Remove() => Record("guard-remove");
        public bool GuardInstalled { get; private set; }

        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => throw new PlatformNotSupportedException();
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
        public void AddTunnelSubnet(string cidr) => throw new PlatformNotSupportedException();
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
        public void RemoveTunnelSubnet(string cidr) { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new PlatformNotSupportedException();
    }
}
