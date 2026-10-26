using IdNet.Client.Linux;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan linux-per-app-split-tunnel step 7: the scope watcher's pure diff, its scan over a temp-dir fake cgroup tree and its
/// apply/retry/stop behaviour with a fake command runner (the per-scope chains are rewritten as a whole via
/// <see cref="NetConfig.AppScopeRestoreCommands"/>, spike finding 2b). Runs on any OS — inotify is never touched (polling or
/// <see cref="LinuxAppScopeWatcher.Refresh"/> drive the ticks), no iptables is ever executed.</summary>
public sealed class LinuxAppScopeWatcherTests : IDisposable
{
    private const string Mgr = "user.slice/user-1000.slice/user@1000.service";
    private const string Firefox = Mgr + "/app.slice/app-gnome-firefox-111.scope";
    private const string Terminal = Mgr + "/app.slice/app-org.gnome.Terminal.slice/app-gnome-org.gnome.Terminal-222.scope";
    private const string Code = "user.slice/user-0.slice/user@0.service/app.slice/app-flatpak-com.visualstudio.code-333.scope";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "idnet-cgroup-test-" + Guid.NewGuid().ToString("N"));
    private readonly List<IReadOnlyList<NetCommand>> _runs = [];
    private readonly List<string> _allowed = [];
    private readonly object _lock = new();
    private Exception? _failNext;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ---- pure diff -------------------------------------------------------------------------------

    private static readonly AppScope FirefoxScope = new(Firefox, "firefox");
    private static readonly AppScope TerminalScope = new(Terminal, "org.gnome.Terminal");

    [Fact]
    public void Diff_Adds_Only_Allowed_Scopes()
    {
        var diff = LinuxAppScopeWatcher.Diff([], [FirefoxScope, TerminalScope], ["firefox.desktop"]);

        Assert.True(diff.Changed);
        Assert.Equal([Firefox], diff.Desired);
        Assert.Equal([FirefoxScope], diff.Added);
        Assert.Empty(diff.Removed);
    }

    [Fact]
    public void Diff_Live_Allowlist_Edit_Adds_And_Removes_Rules_For_Existing_Scopes()
    {
        var installed = new HashSet<string> { Firefox };

        var diff = LinuxAppScopeWatcher.Diff(installed, [FirefoxScope, TerminalScope], ["org.gnome.Terminal"]);

        Assert.Equal([Terminal], diff.Desired);
        Assert.Equal([TerminalScope], diff.Added);
        Assert.Equal([Firefox], diff.Removed);
    }

    [Fact]
    public void Diff_Removes_A_Vanished_Scope()
    {
        var installed = new HashSet<string> { Firefox, Terminal };

        var diff = LinuxAppScopeWatcher.Diff(installed, [TerminalScope], ["firefox", "org.gnome.Terminal"]);

        Assert.Equal([Terminal], diff.Desired);
        Assert.Empty(diff.Added);
        Assert.Equal([Firefox], diff.Removed);
    }

    [Fact]
    public void Diff_Is_Unchanged_When_Installed_Matches_And_Empty_Allowlist_Removes_Everything()
    {
        var installed = new HashSet<string> { Firefox };

        Assert.False(LinuxAppScopeWatcher.Diff(installed, [FirefoxScope, TerminalScope], ["firefox"]).Changed);
        var cleared = LinuxAppScopeWatcher.Diff(installed, [FirefoxScope, TerminalScope], []);
        Assert.Empty(cleared.Desired);
        Assert.Equal([Firefox], cleared.Removed);
    }

    [Fact]
    public void Diff_Desired_Is_Sorted_And_Covers_Several_Scopes_Of_One_App()
    {
        var second = new AppScope(Mgr + "/app.slice/app-gnome-firefox-000.scope", "firefox");

        var diff = LinuxAppScopeWatcher.Diff([], [FirefoxScope, second], ["firefox"]);

        Assert.Equal([second.Path, Firefox], diff.Desired);
    }

    // ---- scan over a fake cgroup tree -------------------------------------------------------------

    [Fact]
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

    [Fact]
    public void Scan_Of_A_Missing_Root_Is_Empty()
    {
        var scan = LinuxAppScopeWatcher.Scan(Path.Combine(_root, "nope"));

        Assert.Empty(scan.Scopes);
        Assert.Empty(scan.WatchDirs);
    }

    // ---- tick / apply ----------------------------------------------------------------------------

    [Fact]
    public void Tick_Rewrites_Both_Chains_With_The_Desired_Set_And_Skips_When_Nothing_Changed()
    {
        Mk(Firefox);
        Mk(Terminal);
        _allowed.Add("firefox");
        using var w = Watcher();

        w.Refresh();
        w.Refresh(); // unchanged → no command

        var run = Assert.Single(Runs());
        Assert.Equal(NetConfig.AppScopeRestoreCommands([Firefox]), run);
        Assert.Contains($"--path \"{Firefox}\"", run[0].Stdin);
        Assert.Equal([Firefox], w.Installed);
    }

    [Fact]
    public void Live_Allowlist_Edit_Adds_And_Removes_Rules_Without_Restart()
    {
        Mk(Firefox);
        Mk(Terminal);
        _allowed.Add("firefox");
        using var w = Watcher();
        w.Refresh();

        _allowed.Add("org.gnome.Terminal.desktop");
        w.Refresh();
        Assert.Equal(NetConfig.AppScopeRestoreCommands([Firefox, Terminal]), Runs()[^1]);
        Assert.Equal([Firefox, Terminal], w.Installed.Order(StringComparer.Ordinal));

        _allowed.Remove("firefox");
        w.Refresh();
        Assert.Equal(NetConfig.AppScopeRestoreCommands([Terminal]), Runs()[^1]);
        Assert.Equal([Terminal], w.Installed);
    }

    [Fact]
    public void A_Vanished_Scope_Loses_Its_Rules()
    {
        Mk(Firefox);
        Mk(Terminal);
        _allowed.AddRange(["firefox", "org.gnome.Terminal"]);
        using var w = Watcher();
        w.Refresh();

        Directory.Delete(Abs(Firefox));
        w.Refresh();

        Assert.Equal(NetConfig.AppScopeRestoreCommands([Terminal]), Runs()[^1]);
        Assert.Equal([Terminal], w.Installed);
    }

    [Fact]
    public void A_Failed_Restore_Never_Throws_And_Is_Rewritten_On_The_Next_Tick_Even_If_The_Diff_Is_Gone()
    {
        Mk(Firefox);
        _allowed.Add("firefox");
        using var w = Watcher();
        w.Refresh();
        Mk(Terminal);
        _allowed.Add("org.gnome.Terminal");
        lock (_lock) { _failNext = new Exception("iptables-restore: line 3 failed"); }

        w.Refresh(); // the restore naming Terminal fails (e.g. it vanished meanwhile)
        Assert.Equal([Firefox], w.Installed);

        Directory.Delete(Abs(Terminal));
        w.Refresh(); // desired == installed again, but the kernel may hold a half-applied state → rewrite anyway

        Assert.Equal(3, Runs().Count);
        Assert.Equal(NetConfig.AppScopeRestoreCommands([Firefox]), Runs()[^1]);
        Assert.Equal([Firefox], w.Installed);
        w.Refresh();
        Assert.Equal(3, Runs().Count); // clean again → quiet
    }

    [Fact]
    public void A_Throwing_Allowlist_Provider_Is_Contained()
    {
        Mk(Firefox);
        using var w = new LinuxAppScopeWatcher(() => throw new IOException("routing.json unreadable"), _root, Run, useInotify: false);

        w.Refresh();

        Assert.Empty(Runs());
        Assert.Empty(w.Installed);
    }

    [Fact]
    public void Stop_Removes_Every_Rule_It_Installed_And_Later_Refreshes_Do_Nothing()
    {
        Mk(Firefox);
        Mk(Terminal);
        _allowed.AddRange(["firefox", "org.gnome.Terminal"]);
        var w = Watcher();
        w.Refresh();

        w.Stop();

        Assert.Equal(NetConfig.AppScopeRestoreCommands([]), Runs()[^1]);
        Assert.Empty(w.Installed);
        w.Refresh();
        w.Stop();
        w.Dispose();
        Assert.Equal(2, Runs().Count);
    }

    [Fact]
    public void Stop_Without_Installed_Rules_Runs_Nothing()
    {
        Mk(Firefox);
        using var w = Watcher(); // allowlist empty

        w.Refresh();
        w.Stop();

        Assert.Empty(Runs());
    }

    [Fact]
    public void Started_Watcher_Polls_New_And_Vanished_Scopes_And_Stop_Flushes()
    {
        Mk(Firefox);
        _allowed.AddRange(["firefox", "org.gnome.Terminal"]);
        using var w = Watcher(poll: TimeSpan.FromMilliseconds(20));

        w.Start();
        Assert.Equal("poll", w.Mode);
        Assert.Equal([Firefox], w.Installed); // Start applies synchronously

        Mk(Terminal);
        WaitUntil(() => w.Installed.Count == 2);
        Directory.Delete(Abs(Firefox));
        WaitUntil(() => w.Installed.Count == 1);
        Assert.Equal([Terminal], w.Installed);

        w.Stop();
        Assert.Equal("stopped", w.Mode);
        Assert.Equal(NetConfig.AppScopeRestoreCommands([]), Runs()[^1]);
        Assert.Empty(w.Installed);
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private LinuxAppScopeWatcher Watcher(TimeSpan? poll = null) =>
        new(() => { lock (_lock) { return [.. _allowed]; } }, _root, Run, pollInterval: poll, useInotify: false);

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

    private static void WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached within 10 s");
            Thread.Sleep(10);
        }
    }
}
