using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Tunnel;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan linux-per-app-split-tunnel step 7: the scope watcher's pure diff, its scan over a temp-dir fake cgroup tree and its
/// apply/retry/stop behaviour with a fake command runner (the per-scope chains are rewritten as a whole via
/// <see cref="NetConfig.AppScopeRestoreCommands"/>, spike finding 2b). Plan traffic-rules-app-groups: every routed scope carries its
/// app group's mark — its node's port slot, slot 0 without a node, the local mark for "this device" — a gateway change re-marks it,
/// and only tunnel-app scopes reach the IPv6 reject chain. Runs on any OS — inotify is never touched (polling or
/// <see cref="LinuxAppScopeWatcher.Refresh"/> drive the ticks), no iptables is ever executed.</summary>
public sealed class LinuxAppScopeWatcherTests : IDisposable
{
    private const string Mgr = "user.slice/user-1000.slice/user@1000.service";
    private const string Firefox = Mgr + "/app.slice/app-gnome-firefox-111.scope";
    private const string Terminal = Mgr + "/app.slice/app-org.gnome.Terminal.slice/app-gnome-org.gnome.Terminal-222.scope";
    private const string Code = "user.slice/user-0.slice/user@0.service/app.slice/app-flatpak-com.visualstudio.code-333.scope";

    private static readonly int NoNode = Rt.AppTunnelMark(0); // a group that names no node: slot 0

    private readonly string _root = Path.Combine(Path.GetTempPath(), "idnet-cgroup-test-" + Guid.NewGuid().ToString("N"));
    private readonly List<IReadOnlyList<NetCommand>> _runs = [];
    private readonly Dictionary<string, string> _tunnel = new(StringComparer.Ordinal); // app → its group's node ("" = none chosen)
    private readonly List<string> _local = [];                                         // "this device" apps
    private readonly AppGatewaySlots _slots = new();
    private readonly object _lock = new();
    private Exception? _failNext;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ---- pure diff -------------------------------------------------------------------------------

    private static readonly AppScope FirefoxScope = new(Firefox, "firefox");
    private static readonly AppScope TerminalScope = new(Terminal, "org.gnome.Terminal");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Diff_Adds_Only_Routed_Scopes()
    {
        Tunnel("firefox.desktop");

        var diff = Diff(Marks(), [FirefoxScope, TerminalScope]);

        Assert.True(diff.Changed);
        Assert.Equal(Marks((Firefox, NoNode)), diff.Desired);
        Assert.Equal([FirefoxScope], diff.Added);
        Assert.Empty(diff.Removed);
        Assert.Empty(diff.Remarked);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Diff_Live_Edit_Adds_And_Removes_Rules_For_Existing_Scopes()
    {
        Tunnel("org.gnome.Terminal");

        var diff = Diff(Marks((Firefox, NoNode)), [FirefoxScope, TerminalScope]);

        Assert.Equal(Marks((Terminal, NoNode)), diff.Desired);
        Assert.Equal([TerminalScope], diff.Added);
        Assert.Equal([Firefox], diff.Removed);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Diff_Removes_A_Vanished_Scope()
    {
        Tunnel("firefox");
        Tunnel("org.gnome.Terminal");

        var diff = Diff(Marks((Firefox, NoNode), (Terminal, NoNode)), [TerminalScope]);

        Assert.Equal(Marks((Terminal, NoNode)), diff.Desired);
        Assert.Empty(diff.Added);
        Assert.Equal([Firefox], diff.Removed);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Diff_Is_Unchanged_When_Installed_Matches_And_Empty_Routes_Remove_Everything()
    {
        Tunnel("firefox");
        Assert.False(Diff(Marks((Firefox, NoNode)), [FirefoxScope, TerminalScope]).Changed);

        Unroute("firefox");
        var cleared = Diff(Marks((Firefox, NoNode)), [FirefoxScope, TerminalScope]);
        Assert.Empty(cleared.Desired);
        Assert.Equal([Firefox], cleared.Removed);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Diff_Desired_Is_Sorted_And_Covers_Several_Scopes_Of_One_App()
    {
        var second = new AppScope(Mgr + "/app.slice/app-gnome-firefox-000.scope", "firefox");
        Tunnel("firefox");

        var diff = Diff(Marks(), [FirefoxScope, second]);

        Assert.Equal([second.Path, Firefox], diff.Desired.Keys);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Diff_Gives_Each_App_Kind_Its_Mark()
    {
        Tunnel("firefox", "gw-eu");
        Local("org.gnome.Terminal");

        var diff = Diff(Marks(), [FirefoxScope, TerminalScope]);

        Assert.Equal(Marks((Firefox, Rt.AppTunnelMark(1)), (Terminal, Rt.AppLocalMark)), diff.Desired); // its node's slot / "this device"
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Diff_A_Gateway_Change_Of_An_Apps_Group_Changes_Its_Desired_Mark_And_Reports_Changed()
    {
        Tunnel("firefox", "gw-eu");
        Assert.False(Diff(Marks((Firefox, Rt.AppTunnelMark(1))), [FirefoxScope]).Changed); // gw-eu took slot 1

        Tunnel("firefox", "gw-us"); // the group's gateway moved

        var diff = Diff(Marks((Firefox, Rt.AppTunnelMark(1))), [FirefoxScope]);
        Assert.True(diff.Changed);
        Assert.Equal(Marks((Firefox, Rt.AppTunnelMark(2))), diff.Desired); // gw-us: the next unused slot
        Assert.Equal([FirefoxScope], diff.Remarked);
        Assert.Empty(diff.Added);
        Assert.Empty(diff.Removed);

        Local("firefox"); // …and on to "this device"
        var local = Diff(Marks((Firefox, Rt.AppTunnelMark(2))), [FirefoxScope]);
        Assert.Equal(Marks((Firefox, Rt.AppLocalMark)), local.Desired);
        Assert.Equal([FirefoxScope], local.Remarked);
    }

    // ---- scan over a fake cgroup tree -------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Scan_Finds_App_Units_Under_Every_User_Manager_Including_Nested_Slices()
    {
        Mk(Firefox);
        Mk(Terminal);
        Mk(Code);
        Mk(Mgr + "/app.slice/dbus.service");
        Mk(Mgr + "/session.slice/org.gnome.Shell@wayland.service");
        Mk(Mgr + "/init.scope");
        Mk("user.slice/user-1000.slice/session-2.scope");
        Mk("user.slice/user-1000.slice/app-gnome-outside-9.scope"); // not under user@*.service → not scanned
        Mk("system.slice/app-gnome-system-9.scope");

        var scan = LinuxAppScopeWatcher.Scan(_root);

        Assert.Equal(
            [(Code, "com.visualstudio.code"), (Firefox, "firefox"), (Terminal, "org.gnome.Terminal")],
            scan.Scopes.Select(s => (s.Path, s.DesktopId)).OrderBy(s => s.Path, StringComparer.Ordinal));
        Assert.Contains(Path.Combine(_root, "user.slice"), scan.WatchDirs);
        Assert.Contains(Path.Combine(_root, "user.slice", "user-1000.slice"), scan.WatchDirs);
        Assert.Contains(Abs(Mgr), scan.WatchDirs);
        Assert.Contains(Abs(Mgr + "/app.slice/app-org.gnome.Terminal.slice"), scan.WatchDirs);
        Assert.DoesNotContain(Abs(Firefox), scan.WatchDirs); // scope dirs are matched, not watched
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Scan_Of_A_Missing_Root_Is_Empty()
    {
        var scan = LinuxAppScopeWatcher.Scan(Path.Combine(_root, "nope"));

        Assert.Empty(scan.Scopes);
        Assert.Empty(scan.WatchDirs);
    }

    // ---- tick / apply ----------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tick_Rewrites_Both_Chains_With_The_Desired_Set_And_Skips_When_Nothing_Changed()
    {
        Mk(Firefox);
        Mk(Terminal);
        Tunnel("firefox");
        using var w = Watcher();

        w.Refresh();
        w.Refresh(); // unchanged → no command

        var run = Assert.Single(Runs());
        Assert.Equal(NetConfig.AppScopeRestoreCommands(Marks((Firefox, NoNode))), run);
        Assert.Contains($"--path \"{Firefox}\" -j CONNMARK --set-mark 0x4945", run[0].Stdin);
        Assert.Equal([Firefox], w.Installed);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tick_Marks_Each_Scope_By_Its_Group_And_Rejects_Ipv6_Only_For_Tunnel_App_Scopes()
    {
        Mk(Firefox);
        Mk(Terminal);
        Tunnel("firefox", "gw-eu");
        Local("org.gnome.Terminal");
        using var w = Watcher();

        w.Refresh();

        var run = Assert.Single(Runs());
        Assert.Contains($"--path \"{Firefox}\" -j CONNMARK --set-mark 0x14945", run[0].Stdin);
        Assert.Contains($"--path \"{Terminal}\" -j CONNMARK --set-mark 0x4946", run[0].Stdin);
        Assert.Contains($"--path \"{Firefox}\"", run[1].Stdin);      // IDNETAPP6: the tunnel app's IPv6 is refused…
        Assert.Contains($"-m mark --mark 0 -m cgroup --path \"{Terminal}\" -j MARK --set-mark 0x4946", run[1].Stdin); // …a "this device" app's IPv6 is MARKed 0x4946 for the leak guard (issue #418)…
        Assert.DoesNotContain($"-m cgroup --path \"{Terminal}\" -j REJECT", run[1].Stdin); // …and never rejected: the IPv6 rejects are the tunnel apps' only
        Assert.Equal(Marks((Firefox, Rt.AppTunnelMark(1)), (Terminal, Rt.AppLocalMark)), w.InstalledMarks);
        Assert.Equal("gw-eu", _slots.GatewayForPort(Rt.AppPortRange(1).First)); // the slot the engine reads back exists before any connection is marked with it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #451: a watcher on a host without a usable ip6tables rewrites the IPv4 chain only — every refresh
    // and the stop flush (f4a65376: the second command was the ip6tables-restore, which failed every tick and kept the watcher dirty)
    public void Without_Ipv6_The_Watcher_Restores_Only_Ipv4()
    {
        Mk(Firefox);
        Mk(Terminal);
        Tunnel("firefox");
        var w = Watcher(ipv6: false);

        w.Refresh();
        Tunnel("org.gnome.Terminal"); // a live edit applies through the same single restore
        w.Refresh();
        w.Stop();

        Assert.Equal(3, Runs().Count); // the first scan, the live edit, the stop flush
        foreach (var run in Runs())
        {
            var command = Assert.Single(run); // no ip6tables-restore anywhere
            Assert.Equal("iptables-restore", command.Tool);
        }

        Assert.Contains($"--path \"{Firefox}\"", Runs()[0][0].Stdin);
        Assert.Contains($"--path \"{Terminal}\"", Runs()[1][0].Stdin);
        Assert.Equal("*mangle\n-F IDNETAPPS\nCOMMIT\n", Runs()[^1][0].Stdin); // the flush is the empty IPv4 restore
        Assert.Empty(w.Installed);
        w.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Live_Gateway_Change_Re_Marks_The_Scope_While_The_Old_Slot_Keeps_Answering_Its_Node()
    {
        Mk(Firefox);
        Tunnel("firefox", "gw-eu");
        using var w = Watcher();
        w.Refresh();

        Tunnel("firefox", "gw-us"); // the user moves the group to another node mid-session
        w.Refresh();                // the ≤ 5 s safety rescan

        Assert.Equal(2, Runs().Count);
        Assert.Equal(NetConfig.AppScopeRestoreCommands(Marks((Firefox, Rt.AppTunnelMark(2)))), Runs()[^1]); // new connections → slot 2
        Assert.Equal("gw-eu", _slots.GatewayForPort(Rt.AppPortRange(1).Last));  // open connections keep their connmark → slot 1 → gw-eu
        Assert.Equal("gw-us", _slots.GatewayForPort(Rt.AppPortRange(2).First));
        w.Refresh();
        Assert.Equal(2, Runs().Count); // settled
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Live_Allowlist_Edit_Adds_And_Removes_Rules_Without_Restart()
    {
        Mk(Firefox);
        Mk(Terminal);
        Tunnel("firefox");
        using var w = Watcher();
        w.Refresh();

        Tunnel("org.gnome.Terminal.desktop");
        w.Refresh();
        Assert.Equal(NetConfig.AppScopeRestoreCommands(Marks((Firefox, NoNode), (Terminal, NoNode))), Runs()[^1]);
        Assert.Equal([Firefox, Terminal], w.Installed.Order(StringComparer.Ordinal));

        Unroute("firefox");
        w.Refresh();
        Assert.Equal(NetConfig.AppScopeRestoreCommands(Marks((Terminal, NoNode))), Runs()[^1]);
        Assert.Equal([Terminal], w.Installed);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Vanished_Scope_Loses_Its_Rules()
    {
        Mk(Firefox);
        Mk(Terminal);
        Tunnel("firefox");
        Tunnel("org.gnome.Terminal");
        using var w = Watcher();
        w.Refresh();

        Directory.Delete(Abs(Firefox));
        w.Refresh();

        Assert.Equal(NetConfig.AppScopeRestoreCommands(Marks((Terminal, NoNode))), Runs()[^1]);
        Assert.Equal([Terminal], w.Installed);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Failed_Restore_Never_Throws_And_Is_Rewritten_On_The_Next_Tick_Even_If_The_Diff_Is_Gone()
    {
        Mk(Firefox);
        Tunnel("firefox");
        using var w = Watcher();
        w.Refresh();
        Mk(Terminal);
        Tunnel("org.gnome.Terminal");
        lock (_lock) { _failNext = new Exception("iptables-restore: line 3 failed"); }

        w.Refresh(); // the restore naming Terminal fails (e.g. it vanished meanwhile)
        Assert.Equal([Firefox], w.Installed);

        Directory.Delete(Abs(Terminal));
        w.Refresh(); // desired == installed again, but the kernel may hold a half-applied state → rewrite anyway

        Assert.Equal(3, Runs().Count);
        Assert.Equal(NetConfig.AppScopeRestoreCommands(Marks((Firefox, NoNode))), Runs()[^1]);
        Assert.Equal([Firefox], w.Installed);
        w.Refresh();
        Assert.Equal(3, Runs().Count); // clean again → quiet
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Throwing_Routes_Provider_Is_Contained()
    {
        Mk(Firefox);
        using var w = new LinuxAppScopeWatcher(() => throw new IOException("routing.json unreadable"), new AppGatewaySlots(), _root, Run, useInotify: false);

        w.Refresh();

        Assert.Empty(Runs());
        Assert.Empty(w.Installed);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Stop_Removes_Every_Rule_It_Installed_And_Later_Refreshes_Do_Nothing()
    {
        Mk(Firefox);
        Mk(Terminal);
        Tunnel("firefox");
        Local("org.gnome.Terminal");
        var w = Watcher();
        w.Refresh();

        w.Stop();

        Assert.Equal(NetConfig.AppScopeRestoreCommands(Marks()), Runs()[^1]);
        Assert.Empty(w.Installed);
        w.Refresh();
        w.Stop();
        w.Dispose();
        Assert.Equal(2, Runs().Count);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Stop_Without_Installed_Rules_Runs_Nothing()
    {
        Mk(Firefox);
        using var w = Watcher(); // no app routed

        w.Refresh();
        w.Stop();

        Assert.Empty(Runs());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Started_Watcher_Polls_New_And_Vanished_Scopes_And_Stop_Flushes()
    {
        Mk(Firefox);
        Tunnel("firefox");
        Tunnel("org.gnome.Terminal");
        using var w = Watcher(poll: TimeSpan.FromMilliseconds(20));

        w.Start();
        Assert.Equal("poll", w.Mode);
        Assert.Equal([Firefox], w.Installed); // Start applies synchronously

        Mk(Terminal);
        await Wait.UntilAsync(() => w.Installed.Count == 2, TimingBudget.Beat(500)); // the old 10 s WaitUntil deadline as a ratio of the sampling beat
        Directory.Delete(Abs(Firefox));
        await Wait.UntilAsync(() => w.Installed.Count == 1, TimingBudget.Beat(500));
        Assert.Equal([Terminal], w.Installed);

        w.Stop();
        Assert.Equal("stopped", w.Mode);
        Assert.Equal(NetConfig.AppScopeRestoreCommands(Marks()), Runs()[^1]);
        Assert.Empty(w.Installed);
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private void Tunnel(string app, string node = "")
    {
        lock (_lock)
        {
            _local.Remove(app);
            _tunnel[app] = node;
        }
    }

    private void Local(string app)
    {
        lock (_lock)
        {
            _tunnel.Remove(app);
            if (!_local.Contains(app))
            {
                _local.Add(app);
            }
        }
    }

    private void Unroute(string app)
    {
        lock (_lock)
        {
            _tunnel.Remove(app);
            _local.Remove(app);
        }
    }

    /// <summary>The routes the test's app lists make: tunnel apps per node (in first-use order), then "this device". Built as the
    /// view itself (plan one-routing-table #283): these fake inventory routes include tunnelled apps with NO node yet ("") —
    /// a shape the ONE table's rows never produce, which the kernel-side halves still have to answer.</summary>
    private AppRoutes Routes()
    {
        lock (_lock)
        {
            var tunnel = new OrderedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var g in _tunnel.GroupBy(kv => kv.Value))
            {
                foreach (var kv in g)
                {
                    tunnel[kv.Key] = kv.Value;
                }
            }

            var local = _local.ToHashSet(StringComparer.Ordinal);
            return tunnel.Count == 0 && local.Count == 0
                ? AppRoutes.Empty
                : new AppRoutes(tunnel, local, tunnel.Keys.Concat(local).ToHashSet(StringComparer.Ordinal));
        }
    }

    /// <summary>The watcher's own tick order: the slots follow the routes, then the pure diff.</summary>
    private AppScopeDiff Diff(IReadOnlyDictionary<string, int> installed, IEnumerable<AppScope> scopes)
    {
        var routes = Routes();
        _slots.Update(routes);
        return LinuxAppScopeWatcher.Diff(installed, scopes, routes, _slots);
    }

    private static Dictionary<string, int> Marks(params (string Path, int Mark)[] scopes) =>
        new(scopes.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => KeyValuePair.Create(s.Path, s.Mark)), StringComparer.Ordinal);

    private LinuxAppScopeWatcher Watcher(TimeSpan? poll = null, bool ipv6 = true) =>
        new(Routes, _slots, _root, Run, pollInterval: poll, useInotify: false, ipv6: ipv6);

    private void Run(IReadOnlyList<NetCommand> commands)
    {
        lock (_lock)
        {
            _runs.Add(commands);
            if (_failNext is { } ex)
            {
                _failNext = null;
                throw ex;
            }
        }
    }

    private List<IReadOnlyList<NetCommand>> Runs()
    {
        lock (_lock) { return [.. _runs]; }
    }

    private string Abs(string rel) => Path.Combine([_root, .. rel.Split('/')]);

    private void Mk(string rel) => Directory.CreateDirectory(Abs(rel));
}
