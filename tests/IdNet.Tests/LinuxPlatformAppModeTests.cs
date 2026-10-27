using System.Net;
using System.Text.RegularExpressions;
using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan linux-per-app-split-tunnel step 6: <see cref="LinuxPlatform"/>'s per-session app-mode decision. The kernel steps go
/// through the <see cref="ILinuxRoutingOps"/> seam (recorded here, never executed) and the scope watcher is a real
/// <see cref="LinuxAppScopeWatcher"/> on a temp-dir fake cgroup tree with a recording runner — so the tests run on any OS and prove:
/// an empty allowlist issues exactly today's steps; a non-empty one adds app mode (LAN bypass + the app rule at prio 97) on top of
/// EITHER base — the TUN base keeps its prio-100 catch-all, the LOCAL base keeps none (plan full-tunnel-app-domain-rules); the live
/// base flips never touch the app rule; teardown stops the watcher (per-scope rules flushed) before the app chains go. The host's
/// provider answers per the SESSION's route mode — a stored-mode switch mid-session never flips a live session.</summary>
public sealed class LinuxPlatformAppModeTests : IDisposable
{
    private const string Iface = "idnet0";
    private const string Lan = "192.168.1.0/24";
    private const string Firefox = "user.slice/user-1000.slice/user@1000.service/app.slice/app-gnome-firefox-111.scope";

    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.0.7");
    private static readonly IPAddress Dest = IPAddress.Parse("198.51.100.7");
    private static readonly TunnelRouting Routing = new(Iface, IPAddress.Parse("203.0.113.1"), Overlay, [Lan]);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "idnet-appmode-test-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _steps = [];
    private readonly List<string> _allowed = [];
    private readonly LinuxPlatform _platform;
    private int _watchersCreated;

    public LinuxPlatformAppModeTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, Firefox)); // one running GNOME Firefox scope
        var controllers = Path.Combine(_root, "cgroup.controllers");
        File.WriteAllText(controllers, "cpu io memory pids");
        _platform = new LinuxPlatform
        {
            Routing = new RecordingOps(Record),
            CgroupControllersFile = controllers, // cgroup v2 host
            AppScopeWatcherFactory = apps =>
            {
                _watchersCreated++;
                return new LinuxAppScopeWatcher(apps, _root, RecordWatcher, safetyRescan: TimeSpan.FromHours(1), pollInterval: TimeSpan.FromHours(1), useInotify: false);
            },
        };
        ((IAppSplitTunnel)_platform).AllowedAppsProvider = () => [.. _allowed];
    }

    public void Dispose()
    {
        _platform.TeardownFullTunnel(Routing); // never leave a watcher thread behind
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ---- empty allowlist: exactly today's steps ----------------------------------------------------

    [Fact]
    public void Empty_Allowlist_Full_Tunnel_Is_Exactly_Todays_Single_Step()
    {
        _platform.SetupFullTunnel(Routing);

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps);
        Assert.False(_platform.AppModeActive);
        Assert.Equal(0, _watchersCreated);
    }

    [Fact]
    public void Unwired_Provider_Behaves_Like_An_Empty_Allowlist()
    {
        var platform = new LinuxPlatform { Routing = new RecordingOps(Record) }; // ClientHost never set AllowedAppsProvider

        platform.SetupFullTunnel(Routing);
        platform.TeardownFullTunnel(Routing);

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}", $"TeardownFullTunnel {Lan}"], _steps);
    }

    [Fact]
    public void Empty_Allowlist_Local_Exit_Live_Members_And_Teardown_Are_Todays()
    {
        _platform.SetupLocalExitBase(Routing);
        _platform.InstallGlobalTunnelDefault();
        _platform.RemoveGlobalTunnelDefault();
        _platform.AddTunnelRoute(Dest);
        _platform.TeardownFullTunnel(Routing);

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

        _platform.SetupFullTunnel(Routing);

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps);
    }

    [Fact]
    public void Unsupported_Host_Ignores_A_Non_Empty_Allowlist()
    {
        _allowed.Add("firefox");
        _platform.CgroupControllersFile = Path.Combine(_root, "missing", "cgroup.controllers"); // cgroup v1 / hybrid

        _platform.SetupFullTunnel(Routing);

        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps);
        Assert.False(_platform.AppModeActive);
    }

    // ---- non-empty allowlist: app mode -------------------------------------------------------------

    [Fact]
    public void Non_Empty_Allowlist_Tun_Base_Keeps_The_Catch_All_And_Adds_App_Mode()
    {
        _allowed.Add("firefox.desktop");

        _platform.SetupFullTunnel(Routing);

        Assert.Equal(
        [
            $"SetupFullTunnel {Iface} {Lan}",             // the TUN base unchanged: LAN bypass at 96, idnet's escape at 99, catch-all at 100
            $"SetupAppMode {Iface} {Overlay}",            // chains, SNAT to the overlay IP, rp_filter
            $"InstallAppTunnelDefault {Lan}",             // LAN bypass (converges) + the app rule at 97 — ahead of the direct carve-outs at 98
            $"watcher {Firefox}",                         // the watcher's synchronous first scan tags the running Firefox
        ], _steps);
        Assert.DoesNotContain(_steps, s => s.StartsWith("SetupLocalExitBase", StringComparison.Ordinal)); // no catch-all replacement any more
        Assert.True(_platform.AppModeActive);
        Assert.Equal(1, _watchersCreated);
    }

    [Fact]
    public void Non_Empty_Allowlist_Local_Base_Adds_App_Mode_Too()
    {
        _allowed.Add("firefox"); // "this device" target: selected apps still enter the tunnel, everything else exits directly

        _platform.SetupLocalExitBase(Routing);

        Assert.Equal(
        [
            $"SetupLocalExitBase {Iface}",                // table 200 + idnet's 0x4944 escape, no catch-all
            $"SetupAppMode {Iface} {Overlay}",
            $"InstallAppTunnelDefault {Lan}",             // LAN bypass at 96 (the LOCAL base has none) + the app rule at 97
            $"watcher {Firefox}",
        ], _steps);
        Assert.True(_platform.AppModeActive);
        Assert.Equal(1, _watchersCreated);
    }

    [Fact]
    public void Base_Flips_In_An_App_Session_Never_Touch_The_App_Rule()
    {
        _allowed.Add("firefox");
        _platform.SetupLocalExitBase(Routing);
        _steps.Clear();

        _platform.InstallGlobalTunnelDefault(); // this device → node: the catch-all comes back
        _platform.RemoveGlobalTunnelDefault();  // node → this device: the catch-all goes again
        _platform.AddTunnelRoute(Dest);

        Assert.Equal(
        [
            $"InstallGlobalTunnelDefault {Lan}",
            "RemoveGlobalTunnelDefault",          // the LAN bypass stays: the selected apps' LAN traffic would otherwise match the app rule
            $"AddTunnelRoute {Dest}",
        ], _steps);
        Assert.DoesNotContain(_steps, s => s.Contains("App", StringComparison.Ordinal)); // no app-rule or app-chain command
        Assert.True(_platform.AppModeActive);
    }

    [Fact]
    public void Base_Flips_From_A_Tun_Base_App_Session_Never_Touch_The_App_Rule()
    {
        _allowed.Add("firefox");
        _platform.SetupFullTunnel(Routing);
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
        _platform.SetupFullTunnel(Routing);
        _allowed.Clear(); // the user unticks everything mid-session

        Assert.True(_platform.AppModeActive); // still app mode until reconnect

        _platform.TeardownFullTunnel(Routing);
        _steps.Clear();
        _platform.SetupFullTunnel(Routing);
        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps); // next connect: every app again
        Assert.False(_platform.AppModeActive);
    }

    [Fact]
    public void Provider_Answers_Per_The_Session_Mode_And_A_Stored_Mode_Switch_Mid_Session_Never_Flips_It()
    {
        // The host's provider (DesktopApp.SessionAllowedApps): the live session's mode, the stored one only while idle.
        RouteMode? live = null;
        var stored = RouteMode.Full; // plan full-tunnel-app-domain-rules: the list applies in full tunnel
        IReadOnlyList<string> list = ["firefox"];
        ((IAppSplitTunnel)_platform).AllowedAppsProvider = () => DesktopApp.SessionAllowedApps(live, () => stored, list);
        LinuxAppScopeWatcher? watcher = null;
        var inner = _platform.AppScopeWatcherFactory;
        _platform.AppScopeWatcherFactory = apps => watcher = inner(apps);

        live = RouteMode.Full; // connect: the engine's session exists before the platform's setup runs
        _platform.SetupFullTunnel(Routing);
        Assert.True(_platform.AppModeActive);

        stored = RouteMode.Mesh; // the user picks Mesh only mid-session (applies at the next connect)
        watcher!.Refresh();      // the scope watcher's ≤ 5 s safety rescan re-reads the provider
        Assert.Equal(["firefox"], _platform.CurrentAllowedApps());
        Assert.Equal([Firefox], watcher.Installed); // live app mode NOT torn down
        Assert.True(_platform.AppModeActive);

        list = []; // a list edit inside the full-tunnel session still lands live
        watcher.Refresh();
        Assert.Empty(watcher.Installed);

        _platform.TeardownFullTunnel(Routing);
        live = null; // idle: the stored mode answers
        Assert.Empty(_platform.CurrentAllowedApps());

        list = ["firefox"];
        live = RouteMode.Mesh; // the next session runs mesh only (the provider is all this test drives)…
        stored = RouteMode.Full; // …and the user switches to Full tunnel mid-session
        _steps.Clear();
        _platform.SetupFullTunnel(Routing);
        Assert.Empty(_platform.CurrentAllowedApps()); // a mesh-only session never turns app mode on
        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps);
        Assert.False(_platform.AppModeActive);
    }

    // ---- teardown ----------------------------------------------------------------------------------

    [Fact]
    public void Teardown_Stops_The_Watcher_Then_Removes_App_Chains_Then_Todays_Teardown()
    {
        _allowed.Add("firefox");
        _platform.SetupFullTunnel(Routing);
        _steps.Clear();

        _platform.TeardownFullTunnel(Routing);

        Assert.Equal(["watcher (flush)", "TeardownAppMode", $"TeardownFullTunnel {Lan}"], _steps);
        Assert.False(_platform.AppModeActive);

        _steps.Clear();
        _platform.AddTunnelRoute(Dest);
        _platform.TeardownFullTunnel(Routing); // idempotent: a second teardown is today's alone
        Assert.Equal([$"AddTunnelRoute {Dest}", $"TeardownFullTunnel {Lan}"], _steps);
    }

    [Fact]
    public void Local_Base_App_Session_Teardown_Removes_App_Mode_Then_Todays_Teardown()
    {
        _allowed.Add("firefox");
        _platform.SetupLocalExitBase(Routing);
        _steps.Clear();

        _platform.TeardownFullTunnel(Routing);

        Assert.Equal(["watcher (flush)", "TeardownAppMode", $"TeardownFullTunnel {Lan}"], _steps); // app rule + chains, then LAN bypass and both bases
        Assert.False(_platform.AppModeActive);
    }

    [Fact]
    public void Stopped_Watcher_Never_Re_Adds_Rules_After_Teardown()
    {
        _allowed.Add("firefox");
        LinuxAppScopeWatcher? watcher = null;
        var inner = _platform.AppScopeWatcherFactory;
        _platform.AppScopeWatcherFactory = apps => watcher = inner(apps);
        _platform.SetupFullTunnel(Routing);
        _platform.TeardownFullTunnel(Routing);
        _steps.Clear();

        watcher!.Refresh(); // a late allowlist edit after the session ended

        Assert.Empty(_steps);
        Assert.Empty(watcher.Installed);
        Assert.Equal("stopped", watcher.Mode);
    }

    [Fact]
    public void A_Failed_App_Mode_Setup_Is_Still_Torn_Down_Completely()
    {
        _allowed.Add("firefox");
        _platform.Routing = new RecordingOps(Record, failOn: "SetupAppMode");

        Assert.ThrowsAny<Exception>(() => _platform.SetupFullTunnel(Routing));
        _steps.Clear();
        _platform.TeardownFullTunnel(Routing); // what Engine does after a failed setup

        Assert.Equal(["TeardownAppMode", $"TeardownFullTunnel {Lan}"], _steps); // no watcher was started yet
        Assert.Equal(0, _watchersCreated);
    }

    [Fact]
    public void App_Mode_Without_An_Overlay_Ip_Refuses_Before_Installing_Anything()
    {
        _allowed.Add("firefox");

        Assert.Throws<InvalidOperationException>(() => _platform.SetupFullTunnel(Routing with { OverlayIp = null }));
        Assert.Throws<InvalidOperationException>(() => _platform.SetupLocalExitBase(Routing with { OverlayIp = null }));

        Assert.Empty(_steps);
        Assert.False(_platform.AppModeActive);
    }

    // ---- pure pieces -------------------------------------------------------------------------------

    [Fact]
    public void App_Mode_Decision_Needs_A_Non_Empty_List_On_A_Supported_Host()
    {
        Assert.Null(LinuxPlatform.AppModeApps([], null));
        Assert.Null(LinuxPlatform.AppModeApps([" "], null));
        Assert.Null(LinuxPlatform.AppModeApps(["firefox"], "needs cgroup v2"));
        Assert.Equal(["firefox", "org.gnome.Terminal"], LinuxPlatform.AppModeApps([" firefox ", "org.gnome.Terminal", "firefox"], null));
    }

    [Fact]
    public void App_Mode_Log_Line_Names_The_Apps()
    {
        Assert.Equal("app allowlist ON: 2 apps (firefox, org.gnome.Terminal) — only their new connections enter the tunnel",
            LinuxPlatform.AppModeOnMessage(["firefox", "org.gnome.Terminal"]));
        Assert.StartsWith("app allowlist ON: 1 app (firefox)", LinuxPlatform.AppModeOnMessage(["firefox"]));
    }

    [Fact]
    public void Mesh_Only_And_Exit_Node_Sessions_Say_Once_That_The_Allowlist_Is_Ignored()
    {
        var normal = new ConnectParams("p", "h", 1, 2, [], "k", "n", null);

        Assert.Contains("mesh-only", LinuxPlatform.AllowlistIgnoredMessage(normal with { MeshOnly = true }, ["firefox"]));
        Assert.Contains("exit-node", LinuxPlatform.AllowlistIgnoredMessage(normal with { ExitNode = true }, ["firefox"]));
        Assert.StartsWith("app allowlist ignored: 1 app selected", LinuxPlatform.AllowlistIgnoredMessage(normal with { MeshOnly = true }, ["firefox"]));
        Assert.Null(LinuxPlatform.AllowlistIgnoredMessage(normal, ["firefox"]));         // a routed session applies it instead
        Assert.Null(LinuxPlatform.AllowlistIgnoredMessage(normal with { MeshOnly = true }, [])); // nothing selected, nothing to say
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

    private void RecordWatcher(IReadOnlyList<NetCommand> commands)
    {
        var paths = Regex.Matches(commands[0].Stdin ?? "", "--path \"([^\"]*)\"").Select(m => m.Groups[1].Value).ToList();
        Record(paths.Count == 0 ? "watcher (flush)" : "watcher " + string.Join(",", paths));
    }

    private sealed class RecordingOps(Action<string> record, string? failOn = null) : ILinuxRoutingOps
    {
        private void Step(string name, string args = "")
        {
            record((name + " " + args).TrimEnd());
            if (name == failOn)
            {
                throw new Exception($"{name} failed (test)");
            }
        }

        private static string Subnets(IReadOnlyList<string>? s) => string.Join(",", s ?? []);

        public void SetupFullTunnel(string iface, IReadOnlyList<string>? localSubnets) => Step(nameof(SetupFullTunnel), $"{iface} {Subnets(localSubnets)}");
        public void TeardownFullTunnel(IReadOnlyList<string>? localSubnets) => Step(nameof(TeardownFullTunnel), Subnets(localSubnets));
        public void SetupLocalExitBase(string iface) => Step(nameof(SetupLocalExitBase), iface);
        public void InstallGlobalTunnelDefault(IReadOnlyList<string>? localSubnets) => Step(nameof(InstallGlobalTunnelDefault), Subnets(localSubnets));
        public void RemoveGlobalTunnelDefault(IReadOnlyList<string>? localSubnets) => Step(nameof(RemoveGlobalTunnelDefault), Subnets(localSubnets));
        public void AddTunnelRoute(IPAddress ip) => Step(nameof(AddTunnelRoute), ip.ToString());
        public void SetupAppMode(string iface, IPAddress overlayIp) => Step(nameof(SetupAppMode), $"{iface} {overlayIp}");
        public void TeardownAppMode() => Step(nameof(TeardownAppMode));
        public void InstallAppTunnelDefault(IReadOnlyList<string>? localSubnets) => Step(nameof(InstallAppTunnelDefault), Subnets(localSubnets));
        public void RemoveAppTunnelDefault() => Step(nameof(RemoveAppTunnelDefault));
    }
}
