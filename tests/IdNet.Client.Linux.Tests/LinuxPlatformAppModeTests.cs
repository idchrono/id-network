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
/// "this device" rule at 98) on top of EITHER base — the TUN base keeps its prio-100 catch-all, the
/// LOCAL base keeps none (plan full-tunnel-app-domain-rules); the live base flips never touch the app rules; teardown stops the
/// watcher (per-scope rules flushed) before the app chains go. The host's provider answers per the SESSION's route mode — a
/// stored-mode switch mid-session never flips a live session. Plan traffic-rules-app-groups: tunnel and "this device" apps are both
/// marked (their own values), "this device" alone turns app mode on, and the
/// flow hook reads an app's node back from its SNAT slot port.
/// [Collection("engine-shared")]: the #451/#148 warning counts below diff the process-wide AppLog ring, and the lane's
/// level-movers flip the process-wide MinimumLevel to Error mid-run — which drops a product Warn line at the ring gate
/// before the delta can see it (issue #628's Stale_Prio100 / ip6tables flakes). Serialized with them (spec #617 split;
/// xUnit allows one collection per class).</summary>
[Collection("engine-shared")]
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
    private readonly List<string> _allowed = [];                                       // tunnel apps with no node yet (the shape rows never produce, still answered)
    private readonly Dictionary<string, string> _viaNode = new(StringComparer.Ordinal); // tunnel apps pinned to a node: app → node
    private readonly List<string> _local = [];                                         // "this device" apps
    private readonly LinuxPlatform _platform;
    private readonly TunnelRouting _routing;
    private int _watchersCreated;

    public LinuxPlatformAppModeTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, Firefox)); // one running GNOME Firefox scope
        var controllers = Path.Combine(_root, "cgroup.controllers");
        File.WriteAllText(controllers, "cpu io memory pids");
        _routing = new(Iface, IPAddress.Parse("203.0.113.1"), Overlay, [Lan]);
        _platform = new LinuxPlatform
        {
            Routing = new RecordingOps(Record),
            CgroupControllersFile = controllers, // cgroup v2 host
            AppScopeWatcherFactory = (routes, slots, ipv6) =>
            {
                _watchersCreated++;
                return new LinuxAppScopeWatcher(routes, slots, _root, RecordWatcher, safetyRescan: TimeSpan.FromHours(1), pollInterval: TimeSpan.FromHours(1), useInotify: false, ipv6: ipv6);
            },
        };
        ((IAppSplitTunnel)_platform).AppRoutesProvider = () => RoutesView(_allowed, _viaNode, _local);
    }

    public void Dispose()
    {
        _platform.TeardownFullTunnel(_routing); // never leave a watcher thread behind
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ---- no routed app: exactly today's steps --------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Empty_Allowlist_Full_Tunnel_Is_Exactly_Todays_Single_Step()
    {
        _platform.SetupFullTunnel(_routing);

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps);
        Assert.False(_platform.AppModeActive);
        Assert.Equal(0, _watchersCreated);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unwired_Provider_Behaves_Like_An_Empty_Allowlist()
    {
        var platform = new LinuxPlatform { Routing = new RecordingOps(Record) }; // ClientHost never set AppRoutesProvider

        platform.SetupFullTunnel(_routing);
        platform.TeardownFullTunnel(_routing);

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}", $"TeardownFullTunnel {Lan}"], _steps);
    }

    // ---- plan service-start-cleanup-drain #148: stale prio-100 debris retried once ------------------------------

    private const string Rtnetlink = "RTNETLINK answers: File exists";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Stale_Prio100_Leftover_Drains_The_Own_Forms_And_Retries_The_Base_Install_Once()
    {
        _platform.Routing = new RecordingOps(Record) { FailOn = "SetupFullTunnel", FailTimes = 1, FailText = Rtnetlink };
        var warned = CountBaseInstallWarns();

        _platform.SetupFullTunnel(_routing); // the killed run's leftover must not cost the session its tunnel

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}", "CleanupRouting", $"SetupFullTunnel {Iface} {Lan}"], _steps); // exactly one drain, exactly one retry
        Assert.Equal(1, CountBaseInstallWarns() - warned); // one loud retry line
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Empty_Allowlist_Local_Exit_Live_Members_And_Teardown_Are_Todays()
    {
        _platform.SetupLocalExitBase(_routing);
        _platform.InstallGlobalTunnelDefault();
        _platform.RemoveGlobalTunnelDefault();
        _platform.AddTunnelRoute(Dest);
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Blank_Entries_Do_Not_Turn_App_Mode_On()
    {
        _allowed.AddRange(["", "  "]);
        _local.Add(" ");

        _platform.SetupFullTunnel(_routing);

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Provider_Answers_The_Live_Group_Edits_And_An_Exit_Node_Session_Has_No_App_Routes()
    {
        // The host's provider (DesktopApp.SessionAppRoutes): the active app groups, re-read on every call —
        // plan full-tunnel-app-domain-rules: every non-exit-node session applies the list.
        var exitNode = false;
        IReadOnlyList<string> list = ["firefox"];
        ((IAppSplitTunnel)_platform).AppRoutesProvider = () => DesktopApp.SessionAppRoutes(exitNode, [.. list.Select(app => new RoutingSettings.RuleRecord("a-" + app, "app", app, "gateway", "gw-1"))]); // the table's app rows, re-read on every call — like the live store behind DesktopApp.SessionAppRoutes
        LinuxAppScopeWatcher? watcher = null;
        var inner = _platform.AppScopeWatcherFactory;
        _platform.AppScopeWatcherFactory = (routes, slots, ipv6) => watcher = inner(routes, slots, ipv6);

        _platform.SetupFullTunnel(_routing); // connect: the engine's session exists before the platform's setup runs
        Assert.True(_platform.AppModeActive);
        Assert.Equal(["firefox"], _platform.CurrentAppRoutes().TunnelApps.Keys);

        list = []; // an app-row edit inside the session still lands live (the watcher's ≤ 5 s rescan re-reads the provider)
        watcher!.Refresh();
        Assert.Empty(watcher.Installed);
        Assert.True(_platform.AppModeActive); // the mode itself holds until reconnect

        list = ["firefox"]; // …and so does adding one back
        watcher.Refresh();
        Assert.Equal([Firefox], watcher.Installed);

        exitNode = true; // the next session is an exit node (the provider is all this test drives)
        _platform.TeardownFullTunnel(_routing);
        _steps.Clear();
        _platform.SetupFullTunnel(_routing);
        Assert.True(_platform.CurrentAppRoutes().IsEmpty); // an exit-node session never turns app mode on
        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps);
        Assert.False(_platform.AppModeActive);
    }

    // ---- app groups: marks, "this device", the flow hook (plan traffic-rules-app-groups) ---

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    /// <summary>The #451 warning line, counted process-wide like the retry line above (AppLog is process-wide).</summary>
    private static int CountIp6UnavailableWarns() =>
        AppLog.Snapshot().Split('\n').Count(l => l.Contains("app groups: ip6tables is unavailable"));

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #451: a host without a usable ip6tables starts app mode WITHOUT its IPv6 half — the flag reaches
    // SetupAppMode and the watcher factory, one warning names the missing reject, and nothing throws (f4a65376:
    // the failing ip6tables hook tore the full tunnel down and the session ran mesh-only)
    public void App_Mode_On_A_Host_Without_Ip6tables_Starts_Without_The_Ipv6_Half()
    {
        _allowed.Add("firefox");
        _platform.Routing = new RecordingOps(Record) { Ip6TablesAvailableValue = false };
        bool? watcherIpv6 = null;
        var inner = _platform.AppScopeWatcherFactory;
        _platform.AppScopeWatcherFactory = (routes, slots, ipv6) => { watcherIpv6 = ipv6; return inner(routes, slots, ipv6); };
        var warned = CountIp6UnavailableWarns();

        _platform.SetupFullTunnel(_routing); // must not throw — the engine keeps the tunnel up, app rules and all

        Assert.Equal(
        [
            $"SetupFullTunnel {Iface} {Lan}",
            $"SetupAppMode {Iface} {Overlay} ipv6:false",     // the setup's IPv6 half skipped at the source
            $"InstallAppTunnelDefault {Lan}",
            "InstallAppLocalRule",
            $"watcher {Firefox}=0x4945",                      // the watcher runs on — IPv4-only restores (pinned in LinuxAppScopeWatcherTests)
        ], _steps);
        Assert.False(watcherIpv6 is null);                    // the factory got the session's one decision…
        Assert.False(watcherIpv6!.Value);                     // …and it is "no usable ip6tables"
        Assert.Equal(1, CountIp6UnavailableWarns() - warned); // exactly one warning names the missing IPv6 reject
        Assert.True(_platform.AppModeActive);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(true)]
    [InlineData(false)]
    public void This_Device_Apps_Install_Nothing_Advertised_In_Either_Base(bool tunBase)
    {
        // Issue #180: the advertised-LAN rules are gone — the exact install list of both bases carries no priority-101
        // into-tunnel subnet rule and no per-CIDR priority-97 "this device" rule; only the drained selector in
        // InstallAppLocalRule still clears such stale rules of a pre-upgrade host.
        _local.Add("firefox");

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
            $"watcher {Firefox}=0x4946", // Firefox leaves by the local rule at 98 — nothing per-CIDR in front of it
        ], _steps);
        Assert.DoesNotContain(_steps, s => s.Contains("Subnet", StringComparison.Ordinal)); // no advertised rule in either base

        _steps.Clear();
        if (tunBase)
        {
            _platform.RemoveGlobalTunnelDefault(); // a live base flip changes the global default only — no app rule, nothing advertised-shaped
        }
        else
        {
            _platform.InstallGlobalTunnelDefault();
        }

        Assert.DoesNotContain(_steps, s => s.Contains("App", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Flow_Gateway_Reads_An_Apps_Node_Back_From_Its_Slot_Port()
    {
        Directory.CreateDirectory(Path.Combine(_root, Terminal));
        _viaNode["firefox"] = "gw-eu";
        _viaNode["org.gnome.Terminal"] = "gw-us";
        var self = Ipv4Cidr.ToUInt32(Overlay);
        var web = Ipv4Cidr.ToUInt32(IPAddress.Parse("93.184.216.34"));
        FlowKey Tcp(int srcPort, uint src = 0, uint dst = 0) => new(6, src == 0 ? self : src, srcPort, dst == 0 ? web : dst, 443);
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(1).First))); // no app session yet: no opinion

        _platform.SetupFullTunnel(_routing); // the watcher's first tick hands out the slots: gw-eu 1, gw-us 2 (group order)

        Assert.Equal("gw-eu", _platform.GatewayFor(Tcp(Rt.AppPortRange(1).First)));
        Assert.Equal("gw-eu", _platform.GatewayFor(new FlowKey(17, self, Rt.AppPortRange(1).Last, web, 443))); // UDP alike
        Assert.Equal("gw-us", _platform.GatewayFor(Tcp(Rt.AppPortRange(2).First + 100)));
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(0).First)));  // range 0: non-app traffic, groups without a node
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(0).Last)));
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(3).First)));  // a slot no node holds
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(1).First, dst: Ipv4Cidr.ToUInt32(IPAddress.Parse("100.64.0.9"))))); // an overlay destination: mesh traffic
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(1).First, src: Ipv4Cidr.ToUInt32(IPAddress.Parse("100.64.0.8"))))); // a foreign source: not our SNAT
        Assert.Null(_platform.GatewayFor(new FlowKey(1, self, Rt.AppPortRange(1).First, web, 0)));                               // not TCP / UDP

        _platform.TeardownFullTunnel(_routing);
        Assert.Null(_platform.GatewayFor(Tcp(Rt.AppPortRange(1).First))); // the session ended: no opinion
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void AppExitNodeSlots_Answers_The_Hosts_Slot_Capability_Even_While_Idle() // spec #370
    {
        Assert.Equal(Rt.AppSlots - 1, _platform.AppExitNodeSlots); // cgroup v2 host: 15 node slots — the draft-time advisory needs it before any session
        Assert.Null(_platform.AppFlowSlotOverflow);                // …but the runtime list is a session state: null while idle

        var v1 = new LinuxPlatform { CgroupControllersFile = Path.Combine(_root, "no-cgroup.controllers") };
        Assert.Null(v1.AppExitNodeSlots); // cgroup v1/hybrid: no slot mechanism at all

        Assert.Null(((IClientPlatform)NoClientPlatform.Instance).AppExitNodeSlots); // every other platform answers null by default
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void AppFlowSlotOverflow_Lists_The_Slotless_Nodes_Of_A_Live_Overflown_Session() // spec #370 AC4 at the platform surface
    {
        for (var i = 1; i <= 25; i++) // a hand-edited routing.json naming 25 nodes: 15 hold slots, 10 ride slot 0
        {
            _viaNode[$"org.example.app{i}"] = $"gw-{i}";
        }

        _platform.SetupFullTunnel(_routing); // the watcher's first tick hands out the slots synchronously

        Assert.Equal(Enumerable.Range(16, 10).Select(i => $"gw-{i}"), _platform.AppFlowSlotOverflow); // the 10 slotless ids, in group order

        _platform.TeardownFullTunnel(_routing);
        Assert.Null(_platform.AppFlowSlotOverflow); // the session ended: null again
    }

    // ---- teardown ----------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Local_Base_App_Session_Teardown_Removes_App_Mode_Then_Todays_Teardown()
    {
        _allowed.Add("firefox");
        _platform.SetupLocalExitBase(_routing);
        _steps.Clear();

        _platform.TeardownFullTunnel(_routing);

        Assert.Equal(["watcher (flush)", "TeardownAppMode", $"TeardownFullTunnel {Lan}"], _steps); // app rules + chains, then LAN bypass and both bases
        Assert.False(_platform.AppModeActive);

        _steps.Clear();
        _platform.SetupLocalExitBase(_routing); // the next session installs the app rules again — and since #180, nothing advertised-shaped with them
        Assert.DoesNotContain(_steps, s => s.Contains("Subnet", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Stopped_Watcher_Never_Re_Adds_Rules_After_Teardown()
    {
        _allowed.Add("firefox");
        LinuxAppScopeWatcher? watcher = null;
        var inner = _platform.AppScopeWatcherFactory;
        _platform.AppScopeWatcherFactory = (routes, slots, ipv6) => watcher = inner(routes, slots, ipv6);
        _platform.SetupFullTunnel(_routing);
        _platform.TeardownFullTunnel(_routing);
        _steps.Clear();

        watcher!.Refresh(); // a late app-group edit after the session ended

        Assert.Empty(_steps);
        Assert.Empty(watcher.Installed);
        Assert.Equal("stopped", watcher.Mode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void App_Mode_Without_An_Overlay_Ip_Refuses_Before_Installing_Anything()
    {
        _allowed.Add("firefox");

        Assert.Throws<InvalidOperationException>(() => _platform.SetupFullTunnel(_routing with { OverlayIp = null }));
        Assert.Throws<InvalidOperationException>(() => _platform.SetupLocalExitBase(_routing with { OverlayIp = null }));

        Assert.Empty(_steps);
        Assert.False(_platform.AppModeActive);
    }

    // ---- pure pieces -------------------------------------------------------------------------------

    /// <summary>The routes view these tests fake: no-node tunnelled apps (<c>""</c>), apps pinned to a node (in first-use
    /// group order) and "this device" apps. Built as the record itself (plan one-routing-table #283): the ONE table's
    /// rows never produce the "" shape, but the kernel-side halves still have to answer it.</summary>
    private static AppRoutes RoutesView(IReadOnlyList<string> noNode, IReadOnlyDictionary<string, string> viaNode, IReadOnlyList<string> local)
    {
        var tunnel = new OrderedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var app in noNode)
        {
            tunnel[app] = "";
        }

        foreach (var group in viaNode.GroupBy(kv => kv.Value))
        {
            foreach (var kv in group)
            {
                tunnel[kv.Key] = kv.Value;
            }
        }

        var localSet = local.ToHashSet(StringComparer.Ordinal);
        return tunnel.Count == 0 && localSet.Count == 0
            ? AppRoutes.Empty
            : new AppRoutes(tunnel, localSet, tunnel.Keys.Concat(localSet).ToHashSet(StringComparer.Ordinal));
    }

    private static AppRoutes Routes(IReadOnlyList<string> tunnel, IReadOnlyList<string>? local = null) =>
        RoutesView(tunnel, new Dictionary<string, string>(), local ?? []);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void App_Mode_Log_Line_Names_The_Apps_Per_Kind()
    {
        Assert.Equal("app groups ON: 2 apps through the tunnel (firefox, org.gnome.Terminal) · 1 app on this device (code) — only their new connections follow their group",
            LinuxPlatform.AppModeOnMessage(Routes(["firefox", "org.gnome.Terminal"], ["code"])));
        Assert.Equal("app groups ON: 1 app through the tunnel (firefox) — only their new connections follow their group", LinuxPlatform.AppModeOnMessage(Routes(["firefox"])));
        Assert.StartsWith("app groups ON: 1 app on this device (code) —", LinuxPlatform.AppModeOnMessage(Routes([], ["code"])));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Exit_Node_Sessions_Say_Once_That_The_App_Groups_Are_Ignored()
    {
        var normal = new ConnectParams("p", "h", 1, 2, [], "k", "n", null);

        Assert.Contains("exit-node", LinuxPlatform.AllowlistIgnoredMessage(normal with { ExitNode = true }, Routes(["firefox"])));
        Assert.StartsWith("app groups ignored: 2 apps in app groups", LinuxPlatform.AllowlistIgnoredMessage(normal with { ExitNode = true }, Routes(["firefox"], ["code"])));
        Assert.Null(LinuxPlatform.AllowlistIgnoredMessage(normal, Routes(["firefox"])));                 // a routed session applies them instead
        Assert.Null(LinuxPlatform.AllowlistIgnoredMessage(normal with { ExitNode = true }, AppRoutes.Empty)); // nothing routed, nothing to say
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Announce_Connect_Installs_Nothing()
    {
        _allowed.Add("firefox");

        _platform.AnnounceConnect(new ConnectParams("p", "h", 1, 2, [], "k", "n", null));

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

        /// <summary>The scripted answer of <see cref="Ip6TablesAvailable"/> (#451; default true — a host with a usable ip6tables).</summary>
        public bool Ip6TablesAvailableValue { get; set; } = true;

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

        public void SetupFullTunnel(string iface, IReadOnlyList<string>? localSubnets, string? subnetIpv6 = null) => Step(nameof(SetupFullTunnel), $"{iface} {Subnets(localSubnets)}{(subnetIpv6 is null ? "" : " " + subnetIpv6)}"); // spec #639: the session's /48 rides the recorded step when the server assigned one
        public void TeardownFullTunnel(IReadOnlyList<string>? localSubnets) => Step(nameof(TeardownFullTunnel), Subnets(localSubnets));
        public void SetupLocalExitBase(string iface, string? subnetIpv6 = null) => Step(nameof(SetupLocalExitBase), $"{iface}{(subnetIpv6 is null ? "" : " " + subnetIpv6)}");
        public void InstallGlobalTunnelDefault(IReadOnlyList<string>? localSubnets, string? subnetIpv6 = null) => Step(nameof(InstallGlobalTunnelDefault), $"{Subnets(localSubnets)}{(subnetIpv6 is null ? "" : " " + subnetIpv6)}");
        public void RemoveGlobalTunnelDefault(IReadOnlyList<string>? localSubnets) => Step(nameof(RemoveGlobalTunnelDefault), Subnets(localSubnets));
        public void AddTunnelRoute(IPAddress ip) => Step(nameof(AddTunnelRoute), ip.ToString());
        public void CleanupRouting() => Step(nameof(CleanupRouting));
        public bool Ip6TablesAvailable() => Ip6TablesAvailableValue; // the probe pair itself is LeakGuard's own pinned contract; here it is the scripted session answer (#451)
        public void SetupAppMode(string iface, IPAddress overlayIp, bool ipv6) => Step(nameof(SetupAppMode), $"{iface} {overlayIp}{(ipv6 ? "" : " ipv6:false")}"); // the flag rides the recorded step (#451)
        public void TeardownAppMode() => Step(nameof(TeardownAppMode));
        public void InstallAppTunnelDefault(IReadOnlyList<string>? localSubnets) => Step(nameof(InstallAppTunnelDefault), Subnets(localSubnets));
        public void RemoveAppTunnelDefault() => Step(nameof(RemoveAppTunnelDefault));
        public void InstallAppLocalRule() => Step(nameof(InstallAppLocalRule));
    }
}
