using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Core.Net;
using IdNet.Client.App;
using IdNet.Client.Mac;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>The macOS client's platform layer (<c>idnet-client-mac</c>), verified off-macOS: everything asserted here is
/// either pure construction (the resolver file, the routing inputs) or a refusal, so no utun and no
/// ifconfig/route are ever touched. The real Darwin syscalls are covered by <see cref="MacTunFramingTests"/> /
/// <see cref="MacNetConfigTests"/> on the command-string level.</summary>
public class MacPlatformTests
{
    private static readonly MacPlatform Platform = new();

    // ---- the exit-node role: supported on macOS (pf NAT), refused only off-platform ------------------------

    [Fact]
    public void Exit_Node_Is_Supported_By_Name() => Assert.Null(Platform.ExitNodeUnsupported); // plan desktop-platform-parity: pf marker block + ip forwarding, no iptables needed

    [Fact]
    public void Setup_Exit_Node_Nat_Refuses_Off_MacOS_Before_Touching_Anything()
    {
        if (OperatingSystem.IsMacOS())
        {
            return; // on a real Mac the off-platform gate never fires and Install() would run sysctl/pfctl for root — covered by the manual macOS battery
        }

        Assert.Throws<PlatformNotSupportedException>(() => Platform.SetupExitNodeNat()); // the OS gate fires before route/pfctl/sysctl — safe to assert off-macOS
    }

    // ---- full tunnel needs both addresses (macOS has no fwmark to exempt idnet's own traffic) --

    [Theory]
    [InlineData(null, "100.64.0.5", "server IP")]
    [InlineData("203.0.113.10", null, "overlay IP")]
    public void Full_Tunnel_Refuses_Without_The_Loop_Avoidance_Inputs(string? serverIp, string? overlayIp, string expected)
    {
        var routing = new TunnelRouting("utun7",
            serverIp is null ? null : IPAddress.Parse(serverIp),
            overlayIp is null ? null : IPAddress.Parse(overlayIp),
            null);

        var ex = Assert.Throws<Exception>(() => Platform.SetupFullTunnel(routing));
        Assert.Contains(expected, ex.Message);
    }

    // ---- the mesh DNS zone: /etc/resolver/idnet, the only macOS form that carries a port -------

    [Fact]
    public void Resolver_File_Points_The_Mesh_Zone_At_The_Local_Resolver()
    {
        var content = MacNetConfig.ResolverFile(5353);

        Assert.Equal("/etc/resolver/idnet", MacNetConfig.ResolverPath);
        Assert.Contains("nameserver 127.0.0.1", content);
        Assert.Contains("port 5353", content);
        Assert.DoesNotContain("\r", content); // libresolv reads it line by line — LF on every build host
    }

    [Fact]
    public void Remove_Resolver_Is_Safe_When_Nothing_Was_Installed() =>
        MacNetConfig.RemoveResolver(); // idempotent: teardown and crash recovery both call it unconditionally

    // ---- the shared web UI asks the platform what it can do ------------------------------------

    [Fact]
    public void State_Reports_The_Platform_Capabilities_To_The_Shared_Ui()
    {
        var app = NewApp(out _);

        var platform = JsonSerializer.SerializeToElement(app.GetState()).GetProperty("platform");

        Assert.Equal("macOS", platform.GetProperty("name").GetString());
        Assert.True(platform.GetProperty("exitNode").GetBoolean()); // plan desktop-platform-parity: pf NAT block, no iptables needed
        Assert.True(platform.GetProperty("localExit").GetBoolean());
        Assert.False(platform.GetProperty("apps").GetBoolean()); // not wired by ClientHost here → no inventory published yet (see the app-group tests below)
    }

    // ---- traffic-rule app groups (plan macos-app-groups, phase 1) -----------------------------------------------

    private const byte Tcp = 6;
    private const byte Icmp = 1;
    private static readonly uint Overlay = LanCidr.ToUInt32(IPAddress.Parse("100.64.0.7"));
    private static readonly uint Remote = LanCidr.ToUInt32(IPAddress.Parse("93.184.216.34"));

    [Fact]
    public void App_Group_Capabilities_Are_Node_Pinning_And_Paths_But_Not_This_Device_Yet()
    {
        Assert.Null(Platform.AppSplitUnsupported);
        Assert.Null(Platform.AppExitNodesUnsupported);
        Assert.True(Platform.AppPaths);
        Assert.Equal(MacPlatform.AppLocalPendingReason, Platform.AppLocalUnsupported);
        Assert.Equal("this device for app groups on macOS is awaiting verification on macOS 26", MacPlatform.AppLocalPendingReason);
    }

    [Fact]
    public void Inventory_Is_The_App_Bundle_Scanner_Built_Once()
    {
        var platform = new MacPlatform();

        Assert.IsType<MacAppInventory>(platform.Inventory);
        Assert.Same(platform.Inventory, platform.Inventory);
    }

    [Fact]
    public void Bundle_Ids_Pass_Through_Without_Touching_The_File_System()
    {
        var (id, error) = MacPlatform.NormalizeAppId("com.google.Chrome",
            _ => throw new InvalidOperationException("resolver must not run"), _ => throw new InvalidOperationException("probe must not run"));

        Assert.Equal("com.google.Chrome", id);
        Assert.Null(error);
    }

    [Fact]
    public void A_Path_Is_Stored_As_Its_Resolved_Target()
    {
        var (id, error) = MacPlatform.NormalizeAppId("/usr/local/bin/tool",
            p => p == "/usr/local/bin/tool" ? "/opt/homebrew/Cellar/tool/1.0/bin/tool" : p,
            p => p == "/opt/homebrew/Cellar/tool/1.0/bin/tool");

        Assert.Equal("/opt/homebrew/Cellar/tool/1.0/bin/tool", id);
        Assert.Null(error);
    }

    [Fact]
    public void A_Missing_Path_Or_A_Directory_Is_Refused_With_The_Callers_Spelling()
    {
        var (id, error) = MacPlatform.NormalizeAppId("/usr/bin/nope", p => p, _ => false);

        Assert.Null(id);
        Assert.Equal("app “/usr/bin/nope” does not exist on this Mac", error);
    }

    [Fact]
    public void An_Unresolvable_Path_Is_Refused_Not_Thrown()
    {
        var (id, error) = MacPlatform.NormalizeAppId("/loop/tool", _ => throw new IOException("too many levels of symbolic links"), _ => true);

        Assert.Null(id);
        Assert.Contains("cannot be resolved on this Mac", error);
        Assert.Contains("too many levels", error);
    }

    [Fact]
    public void The_Real_Normalizer_Refuses_A_Path_That_Does_Not_Exist() // host-agnostic: GetFullPath roots it on any OS, and nothing is there
    {
        var missing = "/idnet-missing-" + Guid.NewGuid().ToString("N") + "/tool";

        var (id, error) = Platform.NormalizeAppId(missing);

        Assert.Null(id);
        Assert.Equal($"app “{missing}” does not exist on this Mac", error);
    }

    [Fact]
    public void Real_Path_Resolves_A_Symlinked_Directory_And_File()
    {
        var root = Path.Combine(Path.GetTempPath(), "idnet-mac-realpath-" + Guid.NewGuid().ToString("N"));
        var bin = Directory.CreateDirectory(Path.Combine(root, "cellar", "bin")).FullName;
        var tool = Path.Combine(bin, "tool");
        File.WriteAllText(tool, "#!/bin/sh\n");
        // $TMPDIR may itself run through a symlink (/var → /private/var on macOS) — compare against the resolved target
        var realTool = MacPlatform.RealPath(Path.GetFullPath(tool));
        try
        {
            Assert.Equal(realTool, MacPlatform.RealPath(tool)); // no link anywhere → the full path itself
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(root, "linked"), Path.Combine(root, "cellar"));
                File.CreateSymbolicLink(Path.Combine(root, "cellar", "alias"), tool);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return; // Windows without Developer Mode cannot create symlinks — the macOS / Linux hosts cover the link walk
            }

            Assert.Equal(realTool, MacPlatform.RealPath(Path.Combine(root, "linked", "bin", "tool")));     // a linked directory
            Assert.Equal(realTool, MacPlatform.RealPath(Path.Combine(root, "linked", "alias")));           // a linked dir + a linked file
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Gateway_For_A_Non_Tcp_Udp_Flow_Asks_No_Owner()
    {
        var sysctlReads = 0;
        var platform = new MacPlatform { SocketOwner = new MacSocketOwner(readSysctl: _ => { sysctlReads++; return []; }, nowMs: () => 0) };
        platform.AppRoutesProvider = () => AppRoutes.From([new AppGroup("Work", "abcd", ["com.google.Chrome"])]);

        Assert.Null(platform.GatewayFor(new FlowKey(Icmp, Overlay, 0, Remote, 0)));
        Assert.Equal(0, sysctlReads);
    }

    [Fact]
    public void Gateway_For_Without_App_Routes_Asks_No_Owner()
    {
        var sysctlReads = 0;
        var platform = new MacPlatform { SocketOwner = new MacSocketOwner(readSysctl: _ => { sysctlReads++; return []; }, nowMs: () => 0) };

        Assert.Null(platform.GatewayFor(new FlowKey(Tcp, Overlay, 50_123, Remote, 443))); // not wired = AppRoutes.Empty
        platform.AppRoutesProvider = () => AppRoutes.Empty;
        Assert.Null(platform.GatewayFor(new FlowKey(Tcp, Overlay, 50_124, Remote, 443)));
        Assert.Equal(0, sysctlReads);
    }

    [Fact]
    public void Gateway_For_Pins_The_Owning_Apps_Flow_To_Its_Groups_Node()
    {
        var blob = new MacSocketOwnerTests.PcbBlob().Socket(Overlay, 50_123, Remote, 443, lastPid: 812, ePid: 0, tcp: true).Build();
        var platform = new MacPlatform
        {
            SocketOwner = new MacSocketOwner(
                readSysctl: name => name == MacSocketOwner.TcpPcbListSysctl ? blob : new MacSocketOwnerTests.PcbBlob().Build(),
                nowMs: () => 0,
                executableOf: pid => pid == 812 ? "/Applications/Google Chrome.app/Contents/Frameworks/Helpers/Google Chrome Helper.app/Contents/MacOS/Google Chrome Helper" : null,
                bundleIdOf: bundle => bundle == "/Applications/Google Chrome.app" ? "com.google.Chrome" : null),
        };
        platform.AppRoutesProvider = () => AppRoutes.From([new AppGroup("Work", "abcd", ["com.google.Chrome"])]);

        Assert.Equal("abcd", platform.GatewayFor(new FlowKey(Tcp, Overlay, 50_123, Remote, 443))); // helper inside the bundle → the app's group
        Assert.Null(platform.GatewayFor(new FlowKey(Tcp, Overlay, 50_999, Remote, 443)));          // no socket → no opinion
    }

    [Fact]
    public void Gateway_For_Answers_Null_When_The_Owner_Lookup_Fails()
    {
        var platform = new MacPlatform { SocketOwner = new MacSocketOwner(readSysctl: _ => throw new IOException("sysctlbyname failed"), nowMs: () => 0) };
        platform.AppRoutesProvider = () => AppRoutes.From([new AppGroup("Work", "abcd", ["/usr/bin/curl"])]);

        Assert.Null(platform.GatewayFor(new FlowKey(Tcp, Overlay, 50_123, Remote, 443))); // never throws into the packet path
    }

    [Fact]
    public void Host_Wiring_Publishes_The_Inventory_And_The_App_Group_Capabilities()
    {
        var platform = new MacPlatform();
        var app = new DesktopApp(TempPath(), statsPath: TempPath(), accessRulesPath: TempPath(), platform: platform);

        Assert.True(platform.CurrentAppRoutes().IsEmpty); // not wired yet
        ClientHost.WireAppSplitTunnel(app, platform);

        Assert.Same(platform.Inventory, app.Apps);
        var state = JsonSerializer.SerializeToElement(app.GetState()).GetProperty("platform");
        Assert.True(state.GetProperty("apps").GetBoolean());
        Assert.True(state.GetProperty("appExitNodes").GetBoolean());
        Assert.True(state.GetProperty("appPaths").GetBoolean());
        Assert.False(state.GetProperty("appLocal").GetBoolean());
        Assert.Equal(MacPlatform.AppLocalPendingReason, state.GetProperty("appLocalReason").GetString());
        Assert.Null(app.Routing.SetAllowedApps(["com.google.Chrome"]));
        Assert.Equal(["com.google.Chrome"], platform.CurrentAppRoutes().TunnelApps.Keys); // read fresh, not captured at wiring time
    }

    // ---- "this device" for app groups: the local relay (plan macos-app-groups, phase 2 — shipped gated off) -------------------

    private static readonly IPAddress OverlayIp = IPAddress.Parse("100.64.0.7");
    private static readonly IPAddress RemoteIp = IPAddress.Parse("93.184.216.34");
    private static readonly TunnelRouting AppRouting = new("utun7", IPAddress.Parse("203.0.113.10"), OverlayIp, null);

    [Fact]
    public void Implements_App_Local_Egress_But_This_Device_Stays_Gated_Off()
    {
        Assert.IsAssignableFrom<IAppLocalEgress>(Platform);
        Assert.Equal(MacPlatform.AppLocalPendingReason, Platform.AppLocalUnsupported); // phase 2 disabled until the relay spike passes on macOS 26 (plan step 9)
    }

    [Fact]
    public void Install_App_Direct_Starts_The_Relay_Then_Writes_The_Block_With_Its_Port_Then_Answers_Local()
    {
        var calls = new List<string>();
        var installs = new List<(string Utun, IPAddress Overlay, int Port)>();
        var removes = 0;
        var platform = RelayingPlatform(installs, () => removes++, calls: calls);

        var mapsFlow = new FlowKey(Tcp, Overlay, 50_123, Remote, 443);
        Assert.Null(platform.GatewayFor(mapsFlow)); // before the relay: a "this device" app has no answer
        Assert.Null(platform.Relay);

        platform.InstallAppDirect(AppRouting);

        var relay = Assert.IsType<MacLocalRelay>(platform.Relay);
        Assert.Equal(["relay on en0", $"block utun7 100.64.0.7 → {relay.Port}"], calls); // the relay first (scoped to the escape route's WAN), then the block naming ITS port
        Assert.Equal([("utun7", OverlayIp, relay.Port)], installs);
        Assert.True(platform.AppDirectInstalled);
        Assert.Equal(Gateway.Local, platform.GatewayFor(mapsFlow)); // the flow resolver now reports "this device"

        platform.InstallAppDirect(AppRouting with { OverlayIp = IPAddress.Parse("100.64.0.9") }); // overlay reassigned: re-install

        Assert.Same(relay, platform.Relay); // the running relay is kept …
        Assert.Equal(("utun7", IPAddress.Parse("100.64.0.9"), relay.Port), installs[1]); // … only the block is rewritten
        Assert.Single(calls, c => c.StartsWith("relay", StringComparison.Ordinal));
        Assert.Equal(RelayAction.WriteBack, relay.Handle(MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x10))); // still running

        platform.RemoveAppDirect();
    }

    [Fact]
    public void Remove_App_Direct_Switches_Back_Removes_The_Block_And_Disposes_The_Relay()
    {
        var removes = 0;
        var platform = RelayingPlatform([], () => removes++);
        var mapsFlow = new FlowKey(Tcp, Overlay, 50_123, Remote, 443);
        platform.InstallAppDirect(AppRouting);
        var relay = platform.Relay!;

        platform.RemoveAppDirect();

        Assert.Equal(1, removes);
        Assert.False(platform.AppDirectInstalled);
        Assert.Null(platform.GatewayFor(mapsFlow)); // back to no opinion — never "local" without the relay
        Assert.Null(platform.Relay);
        Assert.Equal(RelayAction.Dropped, relay.Handle(MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x10))); // disposed: a racing Reflect drops, never throws
        platform.Reflect(MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x10)); // no relay any more: dropped quietly
    }

    [Fact]
    public void Install_App_Direct_Refuses_Without_Server_Or_Overlay_Before_Starting_Anything()
    {
        var calls = new List<string>();
        var installs = new List<(string, IPAddress, int)>();
        var platform = RelayingPlatform(installs, () => { }, calls: calls);

        Assert.Throws<Exception>(() => platform.InstallAppDirect(AppRouting with { OverlayIp = null }));
        Assert.Throws<Exception>(() => platform.InstallAppDirect(AppRouting with { ServerIp = null }));

        Assert.Empty(calls);
        Assert.Empty(installs);
        Assert.Null(platform.Relay);
        Assert.False(platform.AppDirectInstalled);
    }

    [Fact]
    public void A_Failed_Install_Disposes_The_Relay_And_Leaves_The_Resolver_Off()
    {
        MacLocalRelay? started = null;
        var platform = RelayingPlatform([], () => { }, install: (_, _, _) => throw new Exception("pfctl: Rules must be in order"), started: r => started = r);

        var ex = Assert.Throws<Exception>(() => platform.InstallAppDirect(AppRouting));

        Assert.Contains("Rules must be in order", ex.Message); // rethrown as is
        Assert.NotNull(started);
        Assert.Equal(RelayAction.Dropped, started.Handle(MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x02))); // disposed
        Assert.Null(platform.Relay);
        Assert.False(platform.AppDirectInstalled);
        Assert.Null(platform.GatewayFor(new FlowKey(Tcp, Overlay, 50_123, Remote, 443)));
        platform.RemoveAppDirect(); // the engine's follow-up after a failed install: never throws
    }

    [Fact]
    public void Remove_App_Direct_Never_Throws()
    {
        new MacPlatform { AppDirectRemover = () => throw new IOException("pf.conf is read-only") }.RemoveAppDirect();
        new MacPlatform().RemoveAppDirect(); // the real remover off-macOS: a quiet no-op
    }

    [Fact]
    public void Reflect_Writes_Tcp_Back_Into_The_Tun_But_Hands_Udp_To_The_Relay()
    {
        var tun = new RecordingTun();
        var platform = RelayingPlatform([], () => { }, tun: tun);
        platform.InstallAppDirect(AppRouting);
        using var server = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); // a silent UDP destination
        server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var tcp = MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x02);
        var udp = UdpOverIpv4.Build(OverlayIp, IPAddress.Loopback, 50_124, ((IPEndPoint)server.LocalEndPoint!).Port, [1, 2, 3]);

        platform.Reflect(udp);
        platform.Reflect(tcp);

        Assert.Equal([tcp], tun.Written); // TCP is written back for pf's route-to; the UDP datagram is not
        Assert.True(platform.Relay!.HasUdpSession(50_124)); // … the relay took it over on its own socket
        platform.RemoveAppDirect();
    }

    [Fact]
    public void The_Relays_Replies_Go_Into_The_Sessions_Tun()
    {
        var tun = new RecordingTun();
        Action<byte[]>? sink = null;
        var platform = new MacPlatform
        {
            Tun = tun,
            WanResolver = _ => "en0",
            RelayFactory = (_, reply) => { sink = reply; return LoopbackRelay(reply); },
            AppDirectInstaller = (_, _, _) => { },
            AppDirectRemover = () => { },
        };
        platform.InstallAppDirect(AppRouting);
        byte[] reply = [0x45, 0, 0, 20, 9, 9, 9, 9];

        sink!(reply);

        Assert.Equal([reply], tun.Written);
        platform.RemoveAppDirect();
    }

    [Fact]
    public void Reflect_Never_Throws_Without_A_Relay_Without_A_Tun_Or_On_A_Failed_Write()
    {
        var tcp = MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x10);
        var noRelay = new RecordingTun();
        new MacPlatform { Tun = noRelay }.Reflect(tcp); // not installed: dropped, not written
        Assert.Empty(noRelay.Written);

        var noTun = RelayingPlatform([], () => { });
        noTun.InstallAppDirect(AppRouting);
        noTun.Reflect(tcp);
        noTun.RemoveAppDirect();

        var platform = RelayingPlatform([], () => { }, tun: new RecordingTun { Fail = true });
        platform.InstallAppDirect(AppRouting);
        for (var i = 0; i < 100; i++)
        {
            platform.Reflect(tcp); // a dead utun under load: dropped quietly (the warning is rate-limited)
        }

        platform.RemoveAppDirect();
    }

    [Fact]
    public void Doctor_Flags_A_Leftover_App_Direct_Block_Outside_App_Mode()
    {
        var conf = PfAppDirect.BuildFileContent("", "utun7", OverlayIp, 51_234);
        var platform = new MacPlatform { PfConfReader = () => conf };

        var result = platform.RoutingProbe(null, IdNet.Client.Storage.RouteModes.Mesh);

        Assert.False(result.Ok);
        Assert.Contains("leftover app-direct pf block", result.Detail);
        Assert.True(new MacPlatform { PfConfReader = () => "" }.RoutingProbe(null, IdNet.Client.Storage.RouteModes.Mesh).Ok); // no block, no app mode: untouched
    }

    [Fact]
    public void Doctor_Expects_The_App_Direct_Block_In_App_Mode()
    {
        var conf = "";
        var platform = new MacPlatform
        {
            WanResolver = _ => "en0",
            RelayFactory = (_, reply) => LoopbackRelay(reply),
            AppDirectInstaller = (_, _, _) => { },
            AppDirectRemover = () => { },
            PfConfReader = () => conf,
        };
        platform.InstallAppDirect(AppRouting);

        var missing = platform.RoutingProbe(null, IdNet.Client.Storage.RouteModes.Mesh);
        Assert.False(missing.Ok);
        Assert.Contains("no app-direct block", missing.Detail);

        conf = PfAppDirect.BuildFileContent("", "utun7", OverlayIp, platform.Relay!.Port);
        var present = platform.RoutingProbe(null, IdNet.Client.Storage.RouteModes.Mesh);
        Assert.True(present.Ok);
        Assert.Contains("app-direct pf block installed", present.Detail);
        platform.RemoveAppDirect();
    }

    /// <summary>A relay whose upstream sockets are plain IPv4 sockets (no <c>IP_BOUND_IF</c> off macOS) and whose warnings go nowhere.</summary>
    private static MacLocalRelay LoopbackRelay(Action<byte[]> reply) =>
        new((type, protocol) => new Socket(AddressFamily.InterNetwork, type, protocol), reply, diag: _ => { });

    /// <summary>A platform whose Maps app (pid 812, owner of the flow 100.64.0.7:50123 → 93.184.216.34:443) sits in a "this device"
    /// group, with the WAN and the pf installer / remover replaced by recorders and the relay by a loopback one (recorded in
    /// <paramref name="calls"/> as "relay on &lt;wan&gt;", the block as "block &lt;utun&gt; &lt;overlay&gt; → &lt;port&gt;").</summary>
    private static MacPlatform RelayingPlatform(List<(string, IPAddress, int)> installs, Action remove,
        Action<string, IPAddress, int>? install = null, List<string>? calls = null, Action<MacLocalRelay>? started = null,
        IdNet.Core.Tun.ITun? tun = null)
    {
        var blob = new MacSocketOwnerTests.PcbBlob().Socket(Overlay, 50_123, Remote, 443, lastPid: 812, ePid: 0, tcp: true).Build();
        var platform = new MacPlatform
        {
            SocketOwner = new MacSocketOwner(
                readSysctl: name => name == MacSocketOwner.TcpPcbListSysctl ? blob : new MacSocketOwnerTests.PcbBlob().Build(),
                nowMs: () => 0,
                executableOf: pid => pid == 812 ? "/System/Applications/Maps.app/Contents/MacOS/Maps" : null,
                bundleIdOf: bundle => bundle == "/System/Applications/Maps.app" ? "com.apple.Maps" : null),
            Tun = tun,
            WanResolver = _ => "en0",
            RelayFactory = (wan, reply) =>
            {
                calls?.Add($"relay on {wan}");
                var relay = LoopbackRelay(reply);
                started?.Invoke(relay);
                return relay;
            },
            AppDirectInstaller = install ?? ((u, o, p) =>
            {
                calls?.Add($"block {u} {o} → {p}");
                installs.Add((u, o, p));
            }),
            AppDirectRemover = remove,
        };
        platform.AppRoutesProvider = () => AppRoutes.From([new AppGroup("Direct", Gateway.Local, ["com.apple.Maps"])]);
        return platform;
    }

    private sealed class RecordingTun : IdNet.Core.Tun.ITun
    {
        public List<byte[]> Written { get; } = [];
        public bool Fail { get; init; }
        public string Name => "utun7";
        public Task RunAsync(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct) => Task.CompletedTask;

        public void Write(ReadOnlySpan<byte> ipPacket)
        {
            if (Fail)
            {
                throw new ObjectDisposedException("MacTun");
            }

            Written.Add(ipPacket.ToArray());
        }

        public void Dispose() { }
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static DesktopApp NewApp(out string profilesPath)
    {
        profilesPath = TempPath();
        return new DesktopApp(profilesPath, statsPath: TempPath(), accessRulesPath: TempPath(), platform: new MacPlatform());
    }

    private static string TempPath() => Path.Combine(Path.GetTempPath(), "idnet-client-mac-test-" + Guid.NewGuid().ToString("N") + ".json");
}
