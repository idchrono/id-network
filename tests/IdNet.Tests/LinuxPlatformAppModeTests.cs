using System.Net;
using System.Text.RegularExpressions;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan linux-per-app-split-tunnel step 6: <see cref="LinuxPlatform"/>'s per-session app-mode decision. The kernel steps go
/// through the <see cref="ILinuxRoutingOps"/> seam (recorded here, never executed) and the scope watcher is a real
/// <see cref="LinuxAppScopeWatcher"/> on a temp-dir fake cgroup tree with a recording runner — so the tests run on any OS and prove:
/// routes that name no app issue exactly today's steps; routes naming apps add app mode (LAN bypass + the app rule at prio 97, the
/// "this device" rule at 98 and its advertised-LAN rules) on top of EITHER base — the TUN base keeps its prio-100 catch-all, the
/// LOCAL base keeps none (plan full-tunnel-app-domain-rules); the live base flips never touch the app rules; teardown stops the
/// watcher (per-scope rules flushed) before the app chains go. The host's provider answers per the SESSION's route mode — a
/// stored-mode switch mid-session never flips a live session. Plan traffic-rules-app-groups: tunnel and "this device" apps are both
/// marked (their own values), "this device" alone turns app mode on, the advertised LANs follow the directory in both bases, and the
/// flow hook reads an app's node back from its SNAT slot port.</summary>
public sealed class LinuxPlatformAppModeTests : IDisposable
{
    private const string Iface = "idnet0";
    private const string Lan = "192.168.1.0/24";
    private const string Firefox = "user.slice/user-1000.slice/user@1000.service/app.slice/app-gnome-firefox-111.scope";
    private const string Terminal = "user.slice/user-1000.slice/user@1000.service/app.slice/app-gnome-org.gnome.Terminal-222.scope";

    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.0.7");
    private static readonly IPAddress Dest = IPAddress.Parse("198.51.100.7");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "idnet-appmode-test-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _steps = [];
    private readonly List<string> _allowed = [];                                       // tunnel apps of a group without a node (a "not chosen" group)
    private readonly Dictionary<string, string> _viaNode = new(StringComparer.Ordinal); // tunnel apps pinned to a node: app → node
    private readonly List<string> _local = [];                                         // "this device" apps
    private readonly List<string> _advertised = [];                                    // the directory's advertised LANs
    private readonly LinuxPlatform _platform;
    private readonly TunnelRouting _routing;
    private int _watchersCreated;

    public LinuxPlatformAppModeTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, Firefox)); // one running GNOME Firefox scope
        var controllers = Path.Combine(_root, "cgroup.controllers");
        File.WriteAllText(controllers, "cpu io memory pids");
        _routing = new(Iface, IPAddress.Parse("203.0.113.1"), Overlay, [Lan], AdvertisedSubnets: () => [.. _advertised]);
        _platform = new LinuxPlatform
        {
            Routing = new RecordingOps(Record),
            CgroupControllersFile = controllers, // cgroup v2 host
            AppScopeWatcherFactory = (routes, slots) =>
            {
                _watchersCreated++;
                return new LinuxAppScopeWatcher(routes, slots, _root, RecordWatcher, safetyRescan: TimeSpan.FromHours(1), pollInterval: TimeSpan.FromHours(1), useInotify: false);
            },
        };
        ((IAppSplitTunnel)_platform).AppRoutesProvider = () => AppRoutes.From(
        [
            new AppGroup("Apps", "", [.. _allowed]),
            .. _viaNode.GroupBy(kv => kv.Value).Select(g => new AppGroup(g.Key, g.Key, [.. g.Select(kv => kv.Key)])),
            new AppGroup("Direct", Gateway.Local, [.. _local]),
        ]);
    }

    public void Dispose()
    {
        _platform.TeardownFullTunnel(_routing); // never leave a watcher thread behind
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ---- no routed app: exactly today's steps --------------------------------------------------------

    [Fact]
    public void Empty_Allowlist_Full_Tunnel_Is_Exactly_Todays_Single_Step()
    {
        _platform.SetupFullTunnel(_routing);

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps);
        Assert.False(_platform.AppModeActive);
        Assert.Equal(0, _watchersCreated);
    }

    [Fact]
    public void Unwired_Provider_Behaves_Like_An_Empty_Allowlist()
    {
        var platform = new LinuxPlatform { Routing = new RecordingOps(Record) }; // ClientHost never set AppRoutesProvider

        platform.SetupFullTunnel(_routing);
        platform.TeardownFullTunnel(_routing);

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}", $"TeardownFullTunnel {Lan}"], _steps);
    }

    // ---- plan service-start-cleanup-drain #148: stale prio-100 debris retried once ------------------------------

    private const string Rtnetlink = "RTNETLINK answers: File exists";

    [Fact]
    public void Stale_Prio100_Leftover_Drains_The_Own_Forms_And_Retries_The_Base_Install_Once()
    {
        _platform.Routing = new RecordingOps(Record) { FailOn = "SetupFullTunnel", FailTimes = 1, FailText = Rtnetlink };
        var warned = CountBaseInstallWarns();

        _platform.SetupFullTunnel(_routing); // the killed run's leftover must not cost the session its tunnel

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}", "CleanupRouting", $"SetupFullTunnel {Iface} {Lan}"], _steps); // exactly one drain, exactly one retry
        Assert.Equal(1, CountBaseInstallWarns() - warned); // one loud retry line
    }

    [Fact]
    public void A_Second_File_Exists_Propagates_To_The_Engine_After_Exactly_One_Drain()
    {
        _platform.Routing = new RecordingOps(Record) { FailOn = "SetupFullTunnel", FailTimes = 2, FailText = Rtnetlink };
        var warned = CountBaseInstallWarns();

        var ex = Assert.Throws<Exception>(() => _platform.SetupFullTunnel(_routing)); // the engine's loud line (plan #148 task 03) owns the failure

        Assert.Contains(Rtnetlink, ex.Message);
        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}", "CleanupRouting", $"SetupFullTunnel {Iface} {Lan}"], _steps); // no endless retry
        Assert.Equal(1, CountBaseInstallWarns() - warned);
    }

    /// <summary>The retry line is emitted by this class only — process-wide AppLog, so tests count their own delta.</summary>
    private static int CountBaseInstallWarns() =>
        AppLog.Snapshot().Split('\n').Count(l => l.Contains("full-tunnel base install hit a leftover routing rule"));

    [Fact]
    public void Empty_Allowlist_Local_Exit_Live_Members_And_Teardown_Are_Todays()
    {
        _advertised.Add("10.20.0.0/16");
        _platform.SetupLocalExitBase(_routing);
        _platform.InstallGlobalTunnelDefault();
        _platform.RemoveGlobalTunnelDefault();
        _platform.AddTunnelRoute(Dest);
        _platform.AdvertisedSubnetsChanged(); // no app session: nothing follows the advertised LANs here
        _platform.TeardownFullTunnel(_routing);

        Assert.Equal(
        [
            $"SetupLocalExitBase {Iface}",
            $"InstallGlobalTunnelDefault {Lan}",
            $"RemoveGlobalTunnelDefault {Lan}",
            $"AddTunnelRoute {Dest}",
            $"TeardownFullTunnel {Lan}", // no app-mode teardown when the session never was in app mode
        ], _steps);
        Assert.Equal(0, _watchersCreated);
    }

    [Fact]
    public void Blank_Entries_Do_Not_Turn_App_Mode_On()
    {
        _allowed.AddRange(["", "  "]);
        _local.Add(" ");

        _platform.SetupFullTunnel(_routing);

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps);
    }

    [Fact]
    public void Unsupported_Host_Ignores_A_Non_Empty_Allowlist()
    {
        _allowed.Add("firefox");
        _local.Add("org.gnome.Terminal");
        _platform.CgroupControllersFile = Path.Combine(_root, "missing", "cgroup.controllers"); // cgroup v1 / hybrid

        _platform.SetupFullTunnel(_routing);

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps);
        Assert.False(_platform.AppModeActive);
    }

    // ---- routed apps: app mode ----------------------------------------------------------------------

    [Fact]
    public void Non_Empty_Allowlist_Tun_Base_Keeps_The_Catch_All_And_Adds_App_Mode()
    {
        _allowed.Add("firefox.desktop");

        _platform.SetupFullTunnel(_routing);

        Assert.Equal(
        [
            $"SetupFullTunnel {Iface} {Lan}",             // the TUN base unchanged: LAN bypass at 96, idnet's escape at 99, catch-all at 100
            $"SetupAppMode {Iface} {Overlay}",            // chains, SNAT slots, rp_filter
            $"InstallAppTunnelDefault {Lan}",             // LAN bypass (converges) + the app rule at 97 — ahead of the direct carve-outs at 98
            "InstallAppLocalRule",                        // the "this device" rule at 98, for the whole session (a group may turn local live)
            $"watcher {Firefox}=0x4945",                  // the watcher's synchronous first scan tags the running Firefox (no node: slot 0)
        ], _steps);
        Assert.DoesNotContain(_steps, s => s.StartsWith("SetupLocalExitBase", StringComparison.Ordinal)); // no catch-all replacement any more
        Assert.True(_platform.AppModeActive);
        Assert.Equal(1, _watchersCreated);
    }

    [Fact]
    public void Non_Empty_Allowlist_Local_Base_Adds_App_Mode_Too()
    {
        _allowed.Add("firefox"); // "this device" target: tunnel apps still enter the tunnel, everything else exits directly

        _platform.SetupLocalExitBase(_routing);

        Assert.Equal(
        [
            $"SetupLocalExitBase {Iface}",                // table 200 + idnet's 0x4944 escape, no catch-all
            $"SetupAppMode {Iface} {Overlay}",
            $"InstallAppTunnelDefault {Lan}",             // LAN bypass at 96 (the LOCAL base has none) + the app rule at 97
            "InstallAppLocalRule",
            $"watcher {Firefox}=0x4945",
        ], _steps);
        Assert.True(_platform.AppModeActive);
        Assert.Equal(1, _watchersCreated);
    }

    [Fact]
    public void Base_Flips_In_An_App_Session_Never_Touch_The_App_Rule()
    {
        _allowed.Add("firefox");
        _platform.SetupLocalExitBase(_routing);
        _steps.Clear();

        _platform.InstallGlobalTunnelDefault(); // this device → node: the catch-all comes back
        _platform.RemoveGlobalTunnelDefault();  // node → this device: the catch-all goes again
        _platform.AddTunnelRoute(Dest);

        Assert.Equal(
        [
            $"InstallGlobalTunnelDefault {Lan}",
            "RemoveGlobalTunnelDefault",          // the LAN bypass stays: the tunnel apps' LAN traffic would otherwise match the app rule
            $"AddTunnelRoute {Dest}",
        ], _steps);
        Assert.DoesNotContain(_steps, s => s.Contains("App", StringComparison.Ordinal)); // no app-rule or app-chain command
        Assert.True(_platform.AppModeActive);
    }

    [Fact]
    public void Base_Flips_From_A_Tun_Base_App_Session_Never_Touch_The_App_Rule()
    {
        _allowed.Add("firefox");
        _platform.SetupFullTunnel(_routing);
        _steps.Clear();

        _platform.RemoveGlobalTunnelDefault();
        _platform.InstallGlobalTunnelDefault();

        Assert.Equal(["RemoveGlobalTunnelDefault", $"InstallGlobalTunnelDefault {Lan}"], _steps);
        Assert.True(_platform.AppModeActive);
    }

    [Fact]
    public void Mode_Is_Fixed_For_The_Session_And_Re_Decided_At_The_Next_Connect()
    {
        _allowed.Add("firefox");
        _platform.SetupFullTunnel(_routing);
        _allowed.Clear(); // the user empties every app group mid-session

        Assert.True(_platform.AppModeActive); // still app mode until reconnect

        _platform.TeardownFullTunnel(_routing);
        _steps.Clear();
        _platform.SetupFullTunnel(_routing);
        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps); // next connect: every app again
        Assert.False(_platform.AppModeActive);
    }

    [Fact]
    public void Provider_Answers_Per_The_Session_Mode_And_A_Stored_Mode_Switch_Mid_Session_Never_Flips_It()
    {
        // The host's provider (DesktopApp.SessionAppRoutes): the live session's mode, the stored one only while idle.
        RouteMode? live = null;
        var stored = RouteMode.Full; // plan full-tunnel-app-domain-rules: the list applies in full tunnel
        IReadOnlyList<string> list = ["firefox"];
        ((IAppSplitTunnel)_platform).AppRoutesProvider = () => DesktopApp.SessionAppRoutes(live, false, () => stored, [new AppGroup("Apps", "", list)]);
        LinuxAppScopeWatcher? watcher = null;
        var inner = _platform.AppScopeWatcherFactory;
        _platform.AppScopeWatcherFactory = (routes, slots) => watcher = inner(routes, slots);

        live = RouteMode.Full; // connect: the engine's session exists before the platform's setup runs
        _platform.SetupFullTunnel(_routing);
        Assert.True(_platform.AppModeActive);

        stored = RouteMode.Mesh; // the user picks Mesh only mid-session (applies at the next connect)
        watcher!.Refresh();      // the scope watcher's ≤ 5 s safety rescan re-reads the provider
        Assert.Equal(["firefox"], _platform.CurrentAppRoutes().TunnelApps.Keys);
        Assert.Equal([Firefox], watcher.Installed); // live app mode NOT torn down
        Assert.True(_platform.AppModeActive);

        list = []; // a list edit inside the full-tunnel session still lands live
        watcher.Refresh();
        Assert.Empty(watcher.Installed);

        _platform.TeardownFullTunnel(_routing);
        live = null; // idle: the stored mode answers
        Assert.True(_platform.CurrentAppRoutes().IsEmpty);

        list = ["firefox"];
        live = RouteMode.Mesh; // the next session runs mesh only (the provider is all this test drives)…
        stored = RouteMode.Full; // …and the user switches to Full tunnel mid-session
        _steps.Clear();
        _platform.SetupFullTunnel(_routing);
        Assert.True(_platform.CurrentAppRoutes().IsEmpty); // a mesh-only session never turns app mode on
        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps);
        Assert.False(_platform.AppModeActive);
    }

    // ---- app groups: marks, "this device", advertised LANs, the flow hook (plan traffic-rules-app-groups) ---

    [Fact]
    public void Tunnel_And_This_Device_Apps_Are_Marked_With_Their_Own_Values()
    {
        Directory.CreateDirectory(Path.Combine(_root, Terminal)); // a running GNOME Terminal next to Firefox
        _viaNode["firefox"] = "gw-eu";
        _local.Add("org.gnome.Terminal");

        _platform.SetupFullTunnel(_routing);

        Assert.Equal(
        [
            $"SetupFullTunnel {Iface} {Lan}",
            $"SetupAppMode {Iface} {Overlay}",
            $"InstallAppTunnelDefault {Lan}",
            "InstallAppLocalRule",
            $"watcher {Firefox}=0x14945,{Terminal}=0x4946", // gw-eu's slot 1; "this device"
        ], _steps);
        Assert.True(_platform.AppModeActive);
    }

    [Fact]
    public void Routes_With_Only_This_Device_Apps_Turn_App_Mode_On()
    {
        _local.Add("firefox"); // before this plan's Linux half such a session ran today's single step and left Firefox in the tunnel

        _platform.SetupFullTunnel(_routing);

        Assert.Empty(_platform.CurrentAppRoutes().TunnelApps);
        Assert.Equal(
        [
            $"SetupFullTunnel {Iface} {Lan}",
            $"SetupAppMode {Iface} {Overlay}",
            $"InstallAppTunnelDefault {Lan}",
            "InstallAppLocalRule",
            $"watcher {Firefox}=0x4946", // Firefox leaves by the local rule at 98
        ], _steps);
        Assert.True(_platform.AppModeActive);
        Assert.Equal(1, _watchersCreated);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void This_Device_Apps_Keep_The_Advertised_Lans_In_Either_Base_And_Follow_Directory_Changes(bool tunBase)
    {
        _local.Add("firefox");
        _advertised.AddRange(["192.168.50.0/24", "10.20.0.0/16", " "]);

        if (tunBase)
        {
            _platform.SetupFullTunnel(_routing);
        }
        else
        {
            _platform.SetupLocalExitBase(_routing);
        }

        Assert.Equal(
        [
            tunBase ? $"SetupFullTunnel {Iface} {Lan}" : $"SetupLocalExitBase {Iface}",
            $"SetupAppMode {Iface} {Overlay}",
            $"InstallAppTunnelDefault {Lan}",
            "InstallAppLocalRule",
            "AddAppLocalSubnet 10.20.0.0/16",   // one rule per advertised LAN, before any scope is marked
            "AddAppLocalSubnet 192.168.50.0/24",
            $"watcher {Firefox}=0x4946",
        ], _steps);
        _steps.Clear();

        _advertised.Remove("10.20.0.0/16");  // the directory moved: one advertiser left…
        _advertised.Add("172.16.0.0/12");    // …another joined
        _platform.AdvertisedSubnetsChanged(); // what the engine calls on the node's subnet-routes event
        Assert.Equal(["RemoveAppLocalSubnet 10.20.0.0/16", "AddAppLocalSubnet 172.16.0.0/12"], _steps);
        _steps.Clear();

        if (tunBase)
        {
            _platform.RemoveGlobalTunnelDefault(); // a live base flip leaves them alone
        }
        else
        {
            _platform.InstallGlobalTunnelDefault();
        }

        _platform.AdvertisedSubnetsChanged(); // nothing moved: nothing to do
        Assert.DoesNotContain(_steps, s => s.Contains("AppLocalSubnet", StringComparison.Ordinal));

        _platform.TeardownFullTunnel(_routing);
        _steps.Clear();
        _platform.AdvertisedSubnetsChanged(); // a late event after the session: nothing
        Assert.Empty(_steps);
    }

    [Fact]
    public void A_Failed_Advertised_Lan_Rule_Is_Retried_On_The_Next_Directory_Change()
    {
        _local.Add("firefox");
        _advertised.Add("10.20.0.0/16");
        var ops = new RecordingOps(Record) { FailOn = "AddAppLocalSubnet" };
        _platform.Routing = ops;

        _platform.SetupFullTunnel(_routing); // a failed LAN rule never fails the session

        Assert.True(_platform.AppModeActive);
        Assert.Contains($"watcher {Firefox}=0x4946", _steps);
        _steps.Clear();
        ops.FailOn = null;

        _platform.AdvertisedSubnetsChanged();
        Assert.Equal(["AddAppLocalSubnet 10.20.0.0/16"], _steps);
    }

    [Fact]
    public void Flow_Gateway_Reads_An_Apps_Node_Back_From_Its_Slot_Port()
    {
        Directory.CreateDirectory(Path.Combine(_root, Terminal));
        _viaNode["firefox"] = "gw-eu";
        _viaNode["org.gnome.Terminal"] = "gw-us";
        var self = LanCidr.ToUInt32(Overlay);
        var web = LanCidr.ToUInt32(IPAddress.Parse("93.184.216.34"));
        FlowKey Tcp(int srcPort, uint src = 0, uint dst = 0) => new(6, src == 0 ? self : src, srcPort, dst == 0 ? web : dst, 443);
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(1).First))); // no app session yet: no opinion

        _platform.SetupFullTunnel(_routing); // the watcher's first tick hands out the slots: gw-eu 1, gw-us 2 (group order)

        Assert.Equal("gw-eu", _platform.GatewayFor(Tcp(Rt.AppPortRange(1).First)));
        Assert.Equal("gw-eu", _platform.GatewayFor(new FlowKey(17, self, Rt.AppPortRange(1).Last, web, 443))); // UDP alike
        Assert.Equal("gw-us", _platform.GatewayFor(Tcp(Rt.AppPortRange(2).First + 100)));
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(0).First)));  // range 0: non-app traffic, groups without a node
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(0).Last)));
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(3).First)));  // a slot no node holds
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(1).First, dst: LanCidr.ToUInt32(IPAddress.Parse("100.64.0.9"))))); // an overlay destination: mesh traffic
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(1).First, src: LanCidr.ToUInt32(IPAddress.Parse("100.64.0.8"))))); // a foreign source: not our SNAT
        Assert.Null(_platform.GatewayFor(new FlowKey(1, self, Rt.AppPortRange(1).First, web, 0)));                               // not TCP / UDP

        _platform.TeardownFullTunnel(_routing);
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(1).First))); // the session ended: no opinion
    }

    // ---- teardown ----------------------------------------------------------------------------------

    [Fact]
    public void Teardown_Stops_The_Watcher_Then_Removes_App_Chains_Then_Todays_Teardown()
    {
        _allowed.Add("firefox");
        _platform.SetupFullTunnel(_routing);
        _steps.Clear();

        _platform.TeardownFullTunnel(_routing);

        Assert.Equal(["watcher (flush)", "TeardownAppMode", $"TeardownFullTunnel {Lan}"], _steps); // TeardownAppMode drains the app and "this device" rules too
        Assert.False(_platform.AppModeActive);

        _steps.Clear();
        _platform.AddTunnelRoute(Dest);
        _platform.TeardownFullTunnel(_routing); // idempotent: a second teardown is today's alone
        Assert.Equal([$"AddTunnelRoute {Dest}", $"TeardownFullTunnel {Lan}"], _steps);
    }

    [Fact]
    public void Local_Base_App_Session_Teardown_Removes_App_Mode_Then_Todays_Teardown()
    {
        _allowed.Add("firefox");
        _advertised.Add("10.20.0.0/16");
        _platform.SetupLocalExitBase(_routing);
        _steps.Clear();

        _platform.TeardownFullTunnel(_routing);

        Assert.Equal(["watcher (flush)", "TeardownAppMode", $"TeardownFullTunnel {Lan}"], _steps); // app rules + chains, then LAN bypass and both bases
        Assert.False(_platform.AppModeActive);

        _steps.Clear();
        _platform.SetupLocalExitBase(_routing); // the next session starts from an empty applied set: every advertised LAN again
        Assert.Contains("AddAppLocalSubnet 10.20.0.0/16", _steps);
    }

    [Fact]
    public void Stopped_Watcher_Never_Re_Adds_Rules_After_Teardown()
    {
        _allowed.Add("firefox");
        LinuxAppScopeWatcher? watcher = null;
        var inner = _platform.AppScopeWatcherFactory;
        _platform.AppScopeWatcherFactory = (routes, slots) => watcher = inner(routes, slots);
        _platform.SetupFullTunnel(_routing);
        _platform.TeardownFullTunnel(_routing);
        _steps.Clear();

        watcher!.Refresh(); // a late app-group edit after the session ended

        Assert.Empty(_steps);
        Assert.Empty(watcher.Installed);
        Assert.Equal("stopped", watcher.Mode);
    }

    [Fact]
    public void A_Failed_App_Mode_Setup_Is_Still_Torn_Down_Completely()
    {
        _allowed.Add("firefox");
        _platform.Routing = new RecordingOps(Record) { FailOn = "SetupAppMode" };

        Assert.ThrowsAny<Exception>(() => _platform.SetupFullTunnel(_routing));
        _steps.Clear();
        _platform.TeardownFullTunnel(_routing); // what Engine does after a failed setup

        Assert.Equal(["TeardownAppMode", $"TeardownFullTunnel {Lan}"], _steps); // no watcher was started yet
        Assert.Equal(0, _watchersCreated);
    }

    [Fact]
    public void App_Mode_Without_An_Overlay_Ip_Refuses_Before_Installing_Anything()
    {
        _allowed.Add("firefox");

        Assert.Throws<InvalidOperationException>(() => _platform.SetupFullTunnel(_routing with { OverlayIp = null }));
        Assert.Throws<InvalidOperationException>(() => _platform.SetupLocalExitBase(_routing with { OverlayIp = null }));

        Assert.Empty(_steps);
        Assert.False(_platform.AppModeActive);
    }

    // ---- pure pieces -------------------------------------------------------------------------------

    private static AppRoutes Routes(IReadOnlyList<string> tunnel, IReadOnlyList<string>? local = null) =>
        AppRoutes.From([new AppGroup("Apps", "", tunnel), new AppGroup("Direct", Gateway.Local, local ?? [])]);

    [Fact]
    public void App_Mode_Decision_Needs_A_Routed_App_On_A_Supported_Host()
    {
        Assert.Null(LinuxPlatform.AppModeApps(AppRoutes.Empty, null));
        Assert.Null(LinuxPlatform.AppModeApps(Routes([" "], [""]), null));
        Assert.Null(LinuxPlatform.AppModeApps(Routes(["firefox"]), "needs cgroup v2"));
        var routes = Routes([" firefox ", "org.gnome.Terminal"]);
        Assert.Same(routes, LinuxPlatform.AppModeApps(routes, null));
        var localOnly = Routes([], ["code"]);
        Assert.Same(localOnly, LinuxPlatform.AppModeApps(localOnly, null)); // "this device" alone is app mode too
    }

    [Fact]
    public void App_Mode_Log_Line_Names_The_Apps_Per_Kind()
    {
        Assert.Equal("app groups ON: 2 apps through the tunnel (firefox, org.gnome.Terminal) · 1 app on this device (code) — only their new connections follow their group",
            LinuxPlatform.AppModeOnMessage(Routes(["firefox", "org.gnome.Terminal"], ["code"])));
        Assert.Equal("app groups ON: 1 app through the tunnel (firefox) — only their new connections follow their group", LinuxPlatform.AppModeOnMessage(Routes(["firefox"])));
        Assert.StartsWith("app groups ON: 1 app on this device (code) —", LinuxPlatform.AppModeOnMessage(Routes([], ["code"])));
    }

    [Fact]
    public void Mesh_Only_And_Exit_Node_Sessions_Say_Once_That_The_App_Groups_Are_Ignored()
    {
        var normal = new ConnectParams("p", "h", 1, 2, [], "k", "n", null);

        Assert.Contains("mesh-only", LinuxPlatform.AllowlistIgnoredMessage(normal with { MeshOnly = true }, Routes(["firefox"])));
        Assert.Contains("exit-node", LinuxPlatform.AllowlistIgnoredMessage(normal with { ExitNode = true }, Routes(["firefox"])));
        Assert.StartsWith("app groups ignored: 2 apps in app groups", LinuxPlatform.AllowlistIgnoredMessage(normal with { MeshOnly = true }, Routes(["firefox"], ["code"])));
        Assert.Null(LinuxPlatform.AllowlistIgnoredMessage(normal, Routes(["firefox"])));                 // a routed session applies them instead
        Assert.Null(LinuxPlatform.AllowlistIgnoredMessage(normal with { MeshOnly = true }, AppRoutes.Empty)); // nothing routed, nothing to say
    }

    [Fact]
    public void Announce_Connect_Installs_Nothing()
    {
        _allowed.Add("firefox");

        _platform.AnnounceConnect(new ConnectParams("p", "h", 1, 2, [], "k", "n", null, MeshOnly: true));

        Assert.Empty(_steps);
        Assert.False(_platform.AppModeActive);
    }

    // ---- fakes -------------------------------------------------------------------------------------

    private void Record(string step) { lock (_steps) { _steps.Add(step); } }

    /// <summary>Records the IPv4 restore as path=mark pairs (its payload is path-sorted).</summary>
    private void RecordWatcher(IReadOnlyList<NetCommand> commands)
    {
        var scopes = Regex.Matches(commands[0].Stdin ?? "", "--path \"([^\"]*)\" -j CONNMARK --set-mark (0x[0-9a-f]+)").Select(m => $"{m.Groups[1].Value}={m.Groups[2].Value}").ToList();
        Record(scopes.Count == 0 ? "watcher (flush)" : "watcher " + string.Join(",", scopes));
    }

    private sealed class RecordingOps(Action<string> record) : ILinuxRoutingOps
    {
        /// <summary>The step that throws after being recorded (null = none).</summary>
        public string? FailOn { get; set; }

        /// <summary>How many times the <see cref="FailOn"/> step throws before it starts succeeding (plan #148: one stale
        /// leftover drained away = 1; debris that survives the drain = every attempt).</summary>
        public int FailTimes { get; set; } = int.MaxValue;

        /// <summary>The failure text appended to the throw (null = the plain test text).</summary>
        public string? FailText { get; set; }

        private void Step(string name, string args = "")
        {
            record((name + " " + args).TrimEnd());
            if (name == FailOn && FailTimes > 0)
            {
                FailTimes--;
                throw new Exception(FailText is null ? $"{name} failed (test)" : $"{name} failed: {FailText} (test)");
            }
        }

        private static string Subnets(IReadOnlyList<string>? s) => string.Join(",", s ?? []);

        public void SetupFullTunnel(string iface, IReadOnlyList<string>? localSubnets) => Step(nameof(SetupFullTunnel), $"{iface} {Subnets(localSubnets)}");
        public void TeardownFullTunnel(IReadOnlyList<string>? localSubnets) => Step(nameof(TeardownFullTunnel), Subnets(localSubnets));
        public void SetupLocalExitBase(string iface) => Step(nameof(SetupLocalExitBase), iface);
        public void InstallGlobalTunnelDefault(IReadOnlyList<string>? localSubnets) => Step(nameof(InstallGlobalTunnelDefault), Subnets(localSubnets));
        public void RemoveGlobalTunnelDefault(IReadOnlyList<string>? localSubnets) => Step(nameof(RemoveGlobalTunnelDefault), Subnets(localSubnets));
        public void AddTunnelRoute(IPAddress ip) => Step(nameof(AddTunnelRoute), ip.ToString());
        public void CleanupRouting() => Step(nameof(CleanupRouting));
        public void SetupAppMode(string iface, IPAddress overlayIp) => Step(nameof(SetupAppMode), $"{iface} {overlayIp}");
        public void TeardownAppMode() => Step(nameof(TeardownAppMode));
        public void InstallAppTunnelDefault(IReadOnlyList<string>? localSubnets) => Step(nameof(InstallAppTunnelDefault), Subnets(localSubnets));
        public void RemoveAppTunnelDefault() => Step(nameof(RemoveAppTunnelDefault));
        public void InstallAppLocalRule() => Step(nameof(InstallAppLocalRule));
        public void AddAppLocalSubnet(string cidr) => Step(nameof(AddAppLocalSubnet), cidr);
        public void RemoveAppLocalSubnet(string cidr) => Step(nameof(RemoveAppLocalSubnet), cidr);
    }
}
