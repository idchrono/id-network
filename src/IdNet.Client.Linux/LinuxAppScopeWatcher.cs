using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using IdNet.Client.App;
using IdNet.Core.Net;

namespace IdNet.Client.Linux;

/// <summary>One running app unit found in the cgroup tree: its cgroup path relative to the cgroup2 root ('/'-separated, the
/// form <c>-m cgroup --path</c> takes) and the desktop-id <see cref="AppScopeName.TryParse"/> derived from its name.</summary>
public readonly record struct AppScope(string Path, string DesktopId);

/// <summary>What one tick must change: the full desired path → mark set (sorted by path — the restore payload) and, for logging,
/// which scopes enter it, which paths leave it and which installed scopes need another mark (plan traffic-rules-app-groups: their
/// app group's gateway changed) relative to what is installed.</summary>
public sealed record AppScopeDiff(IReadOnlyDictionary<string, int> Desired, IReadOnlyList<AppScope> Added, IReadOnlyList<string> Removed, IReadOnlyList<AppScope> Remarked)
{
    public bool Changed => Added.Count > 0 || Removed.Count > 0 || Remarked.Count > 0;
}

/// <summary>One scan of the user managers' cgroup subtrees: the app units found and the directories to watch for changes.</summary>
public sealed record AppScopeScan(IReadOnlyList<AppScope> Scopes, IReadOnlyList<string> WatchDirs);

/// <summary>Keeps the per-scope chains (<see cref="NetConfig.AppScopeChain"/> / <see cref="NetConfig.AppV6Chain"/>) equal to "the
/// running app units an app group routes, each with its group's mark" (plan linux-per-app-split-tunnel step 7, marks by plan
/// traffic-rules-app-groups). Every tick scans each <c>user.slice/user-*.slice/user@*.service/</c> subtree (descending through
/// slices), reads the app routes fresh, updates the port slots (<see cref="AppGatewaySlots"/>), diffs path → mark against the
/// installed set and — when it changed — rewrites the chains atomically via <see cref="NetConfig.AppScopeRestoreCommands"/>
/// (never per-rule add/delete: stale rules poison iptables-legacy, spike finding 2b); a watcher built with <c>ipv6: false</c>
/// (#451 — a host without a usable ip6tables) rewrites the IPv4 chain only. A new mark tags NEW connections only: open
/// ones keep their connmark — their old slot, their old node. A failed restore (a path vanished between scan and apply) keeps the
/// old content; the watcher marks itself dirty and rewrites on the next event/tick. Change detection: inotify on every scanned
/// directory (spike finding 5) plus a slow safety rescan, which also picks up app-group edits (≤ 5 s); 500 ms polling when inotify
/// cannot be initialised (and off Linux). <see cref="Refresh"/> applies an edit at once. Never throws out of a tick;
/// <see cref="Stop"/> flushes everything it installed.</summary>
public sealed class LinuxAppScopeWatcher : IDisposable
{
    public const string DefaultCgroupRoot = "/sys/fs/cgroup";

    private const int MaxDepth = 16; // slices nest a few levels; a bound keeps a hostile delegated subtree from running us deep

    private static readonly IReadOnlyDictionary<string, int> NoScopes = ReadOnlyDictionary<string, int>.Empty;

    private readonly Func<AppRoutes> _routes;
    private readonly AppGatewaySlots _slots;
    private readonly string _cgroupRoot;
    private readonly Action<IReadOnlyList<NetCommand>> _runner;
    private readonly TimeSpan _safetyRescan;
    private readonly TimeSpan _pollInterval;
    private readonly bool _useInotify;
    private readonly bool _ipv6;
    private readonly object _gate = new();

    private Dictionary<string, int> _installed = new(StringComparer.Ordinal); // path → mark
    private bool _dirty;           // the kernel may differ from _installed (a restore failed half-way) → rewrite on the next tick
    private bool _failureLogged;   // one warning per failure streak, debug afterwards
    private IReadOnlyList<string> _lastWatchDirs = [];
    private Thread? _thread;
    private volatile bool _stopping;
    private int _wakeFd = -1;      // eventfd that interrupts the inotify poll on Stop
    private readonly ManualResetEventSlim _stopSignal = new(false);

    /// <param name="routes">Fresh read of the app groups' routes (<c>DesktopApp.SessionAppRoutes</c>), called on every tick.</param>
    /// <param name="slots">The session's port slots — updated from the routes on every tick and shared with the flow hook that reads
    /// the node back from a source port.</param>
    /// <param name="cgroupRoot">The cgroup2 mount (test seam: a temp-dir fake tree).</param>
    /// <param name="runner">Executes a command list, throwing on failure (default <see cref="NetConfig.RunAll"/>; test seam).</param>
    /// <param name="safetyRescan">Interval of the full rescan alongside inotify (default 5 s).</param>
    /// <param name="pollInterval">Rescan interval when inotify is unavailable (default 500 ms).</param>
    /// <param name="useInotify">False forces polling (tests; inotify is also skipped off Linux).</param>
    /// <param name="ipv6">False on a host without a usable ip6tables (#451, the session's one
    /// <see cref="LeakGuard.Ip6TablesAvailable"/> answer): every refresh and the stop flush run the IPv4 restore only.</param>
    public LinuxAppScopeWatcher(
        Func<AppRoutes> routes,
        AppGatewaySlots slots,
        string cgroupRoot = DefaultCgroupRoot,
        Action<IReadOnlyList<NetCommand>>? runner = null,
        TimeSpan? safetyRescan = null,
        TimeSpan? pollInterval = null,
        bool useInotify = true,
        bool ipv6 = true)
    {
        _routes = routes;
        _slots = slots;
        _cgroupRoot = cgroupRoot;
        _runner = runner ?? NetConfig.RunAll;
        _safetyRescan = safetyRescan ?? TimeSpan.FromSeconds(5);
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(500);
        _useInotify = useInotify && OperatingSystem.IsLinux();
        _ipv6 = ipv6;
    }

    /// <summary>The cgroup paths whose rules are currently installed (snapshot).</summary>
    public IReadOnlyCollection<string> Installed
    {
        get { lock (_gate) { return [.. _installed.Keys]; } }
    }

    /// <summary>The installed rules as path → mark (snapshot).</summary>
    public IReadOnlyDictionary<string, int> InstalledMarks
    {
        get { lock (_gate) { return new Dictionary<string, int>(_installed, StringComparer.Ordinal); } }
    }

    /// <summary>"inotify", "poll" or "stopped" — for logs and tests.</summary>
    public string Mode { get; private set; } = "stopped";

    /// <summary>Full scan + apply now, then watch in the background. A second call while running is a no-op.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_thread is not null)
            {
                return;
            }

            _stopping = false;
            _stopSignal.Reset();
        }

        Refresh();
        int inotifyFd = _useInotify ? TryInitInotify() : -1;
        Mode = inotifyFd >= 0 ? "inotify" : "poll";
        AppLog.Debug($"app scope watcher: started ({Mode}) on {_cgroupRoot}");
        var thread = new Thread(() => Run(inotifyFd)) { IsBackground = true, Name = "idnet-app-scopes" };
        lock (_gate) { _thread = thread; }
        thread.Start();
    }

    /// <summary>Stop watching and flush every per-scope rule this watcher installed. Idempotent, never throws.</summary>
    public void Stop()
    {
        Thread? thread;
        lock (_gate)
        {
            thread = _thread;
            _thread = null;
            _stopping = true;
        }

        _stopSignal.Set();
        Wake();
        thread?.Join(TimeSpan.FromSeconds(3));
        Mode = "stopped";

        lock (_gate)
        {
            if (_installed.Count == 0 && !_dirty)
            {
                return;
            }

            try
            {
                _runner(NetConfig.AppScopeRestoreCommands(NoScopes, _ipv6));
                foreach (var path in _installed.Keys.Order(StringComparer.Ordinal))
                {
                    AppLog.Debug($"app scope -{path} (watcher stopped)");
                }

                _installed = new(StringComparer.Ordinal);
                _dirty = false;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"app scope watcher: flushing the per-scope rules failed: {ex.Message}"); // teardown flushes the chains again
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _stopSignal.Dispose();
    }

    /// <summary>One synchronous scan → slots → diff → apply on the caller's thread (an app-group edit takes effect at once). Never
    /// throws; a failure is logged and retried on the next tick. No-op after <see cref="Stop"/> (until the next <see cref="Start"/>), so
    /// a late edit never re-adds rules to chains a teardown is removing.</summary>
    public void Refresh()
    {
        lock (_gate)
        {
            if (_stopping)
            {
                return;
            }

            try
            {
                var scan = Scan(_cgroupRoot);
                _lastWatchDirs = scan.WatchDirs;
                var routes = _routes();
                _slots.Update(routes); // first: a node's slot exists (and answers the flow hook) before any connection is marked with it
                var diff = Diff(_installed, scan.Scopes, routes, _slots);
                if (!diff.Changed && !_dirty)
                {
                    return;
                }

                _dirty = true; // until the restores went through
                _runner(NetConfig.AppScopeRestoreCommands(diff.Desired, _ipv6));
                foreach (var scope in diff.Added)
                {
                    AppLog.Debug($"app scope +{scope.Path} ({scope.DesktopId}) mark 0x{diff.Desired[scope.Path]:x}");
                }

                foreach (var scope in diff.Remarked)
                {
                    AppLog.Debug($"app scope ~{scope.Path} ({scope.DesktopId}) mark 0x{_installed[scope.Path]:x} → 0x{diff.Desired[scope.Path]:x} (new connections only)");
                }

                foreach (var path in diff.Removed)
                {
                    AppLog.Debug($"app scope -{path}");
                }

                _installed = new(diff.Desired, StringComparer.Ordinal);
                _dirty = false;
                _failureLogged = false;
            }
            catch (Exception ex)
            {
                var message = $"app scope watcher: tick failed (retrying on the next change/rescan): {ex.Message}";
                if (_failureLogged) { AppLog.Debug(message); } else { AppLog.Warn(message); }
                _failureLogged = true;
            }
        }
    }

    /// <summary>Pure over its inputs: every scope an app group routes forms the desired set, with the mark
    /// <see cref="AppGatewaySlots.MarksFor"/> gives its app under <paramref name="routes"/> and the <paramref name="slots"/> as they
    /// are; compare it with what is installed — a scope whose mark changed (its group's gateway moved) counts as a change too.</summary>
    public static AppScopeDiff Diff(IReadOnlyDictionary<string, int> installed, IEnumerable<AppScope> scopes, AppRoutes routes, AppGatewaySlots slots)
    {
        var marks = slots.MarksFor(routes);
        var wanted = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var added = new List<AppScope>();
        var remarked = new List<AppScope>();
        foreach (var scope in scopes)
        {
            if (AppGatewaySlots.Lookup(scope.DesktopId, marks) is not { } mark || !wanted.TryAdd(scope.Path, mark))
            {
                continue; // no app group routes it (or the scan listed the path twice)
            }

            if (!installed.TryGetValue(scope.Path, out var current))
            {
                added.Add(scope);
            }
            else if (current != mark)
            {
                remarked.Add(scope);
            }
        }

        return new AppScopeDiff(
            wanted,
            [.. added.OrderBy(s => s.Path, StringComparer.Ordinal)],
            [.. installed.Keys.Where(p => !wanted.ContainsKey(p)).Order(StringComparer.Ordinal)],
            [.. remarked.OrderBy(s => s.Path, StringComparer.Ordinal)]);
    }

    /// <summary>Scan every <c>user.slice/user-*.slice/user@*.service</c> subtree under <paramref name="cgroupRoot"/>: slices are
    /// descended, other directories are matched by name (<see cref="AppScopeName.TryParse"/>). Directories vanishing mid-scan are
    /// skipped. Never throws.</summary>
    public static AppScopeScan Scan(string cgroupRoot)
    {
        var scopes = new List<AppScope>();
        var watch = new List<string>();
        var userSlice = Path.Combine(cgroupRoot, "user.slice");
        if (!Directory.Exists(userSlice))
        {
            return new(scopes, watch);
        }

        watch.Add(userSlice);
        foreach (var userDir in Dirs(userSlice, "user-*.slice"))
        {
            watch.Add(userDir);
            foreach (var manager in Dirs(userDir, "user@*.service"))
            {
                Walk(manager, $"user.slice/{Path.GetFileName(userDir)}/{Path.GetFileName(manager)}", 0, scopes, watch);
            }
        }

        return new(scopes, watch);
    }

    private static void Walk(string dir, string rel, int depth, List<AppScope> scopes, List<string> watch)
    {
        watch.Add(dir);
        foreach (var child in Dirs(dir, "*"))
        {
            var name = Path.GetFileName(child);
            if (name.EndsWith(".slice", StringComparison.Ordinal))
            {
                if (depth < MaxDepth)
                {
                    Walk(child, $"{rel}/{name}", depth + 1, scopes, watch);
                }
            }
            else if (AppScopeName.TryParse(name) is { } id)
            {
                scopes.Add(new AppScope($"{rel}/{name}", id));
            }
        }
    }

    private static string[] Dirs(string dir, string pattern)
    {
        try { return Directory.GetDirectories(dir, pattern); }
        catch { return []; } // vanished or unreadable meanwhile
    }

    // ---- background loop -------------------------------------------------------------------------

    private void Run(int inotifyFd)
    {
        try
        {
            if (inotifyFd >= 0)
            {
                RunInotify(inotifyFd);
            }
            else
            {
                while (!_stopSignal.Wait(_pollInterval))
                {
                    Refresh();
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"app scope watcher: loop ended: {ex.Message}");
        }
    }

    private void RunInotify(int fd)
    {
        var watches = new Dictionary<int, string>();
        var watched = new HashSet<string>(StringComparer.Ordinal);
        var buffer = new byte[64 * 1024];
        try
        {
            SyncWatches(fd, watches, watched);
            var nextSafety = DateTime.UtcNow + _safetyRescan;
            while (!_stopping)
            {
                int timeout = (int)Math.Clamp((nextSafety - DateTime.UtcNow).TotalMilliseconds, 0, int.MaxValue);
                int ready = PollTwo(fd, _wakeFd, timeout);
                if (_stopping)
                {
                    break;
                }

                if (ready > 0 && DrainEvents(fd, buffer, watches, watched))
                {
                    Refresh();
                    SyncWatches(fd, watches, watched);
                }
                else if (DateTime.UtcNow >= nextSafety)
                {
                    Refresh(); // safety net + live allowlist edits
                    SyncWatches(fd, watches, watched);
                    nextSafety = DateTime.UtcNow + _safetyRescan;
                }
            }
        }
        finally
        {
            close(fd);
            int wake = _wakeFd;
            _wakeFd = -1;
            if (wake >= 0)
            {
                close(wake);
            }
        }
    }

    /// <summary>Add a watch for every scanned directory not watched yet; a directory created before its watch existed may already
    /// hold children, so rescan after adding any (bounded).</summary>
    private void SyncWatches(int fd, Dictionary<int, string> watches, HashSet<string> watched)
    {
        for (int round = 0; round < 4; round++)
        {
            IReadOnlyList<string> dirs;
            lock (_gate) { dirs = _lastWatchDirs; }
            bool added = false;
            foreach (var dir in dirs)
            {
                if (watched.Contains(dir))
                {
                    continue;
                }

                int wd = inotify_add_watch(fd, dir, InCreate | InDelete | InMovedFrom | InMovedTo | InOnlyDir);
                if (wd >= 0)
                {
                    watches[wd] = dir;
                    watched.Add(dir);
                    added = true;
                }
            }

            if (!added)
            {
                return;
            }

            Refresh();
        }
    }

    /// <summary>Read every queued event; true when a rescan is due (any directory create/delete/move or a queue overflow).
    /// Watches the kernel dropped (their directory is gone) are forgotten so a re-created directory is watched again.</summary>
    private static bool DrainEvents(int fd, byte[] buffer, Dictionary<int, string> watches, HashSet<string> watched)
    {
        bool rescan = false;
        while (true)
        {
            nint n;
            unsafe
            {
                fixed (byte* p = buffer) { n = read(fd, p, buffer.Length); }
            }

            if (n <= 0)
            {
                return rescan; // EAGAIN: queue drained
            }

            for (int off = 0; off + 16 <= n;)
            {
                int wd = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(off));
                uint mask = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 4));
                int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 12));
                off += 16 + len;
                if ((mask & InIgnored) != 0 && watches.Remove(wd, out var dir))
                {
                    watched.Remove(dir);
                }

                rescan |= (mask & (InCreate | InDelete | InMovedFrom | InMovedTo | InQOverflow)) != 0;
            }
        }
    }

    private int TryInitInotify()
    {
        try
        {
            int fd = inotify_init1(InNonBlock | InCloExec);
            if (fd < 0)
            {
                AppLog.Debug($"app scope watcher: inotify_init1 failed (errno {Marshal.GetLastPInvokeError()}), polling every {_pollInterval.TotalMilliseconds:0} ms");
                return -1;
            }

            _wakeFd = eventfd(0, InNonBlock | InCloExec); // EFD_* share the O_* values with IN_*
            if (_wakeFd < 0)
            {
                close(fd);
                return -1;
            }

            return fd;
        }
        catch (Exception ex) // e.g. no libc entry point
        {
            AppLog.Debug($"app scope watcher: inotify unavailable ({ex.Message}), polling every {_pollInterval.TotalMilliseconds:0} ms");
            return -1;
        }
    }

    private void Wake()
    {
        int fd = _wakeFd;
        if (fd < 0)
        {
            return;
        }

        try
        {
            ulong one = 1;
            unsafe { write(fd, &one, sizeof(ulong)); }
        }
        catch { /* the loop also checks _stopping on its next wakeup */ }
    }

    private static unsafe int PollTwo(int fd, int wakeFd, int timeoutMs)
    {
        var fds = stackalloc PollFd[2];
        fds[0] = new PollFd { Fd = fd, Events = PollIn };
        fds[1] = new PollFd { Fd = wakeFd, Events = PollIn };
        return poll(fds, wakeFd >= 0 ? 2u : 1u, timeoutMs); // nfds_t is unsigned long
    }

    // ---- libc (Linux; values identical on x86_64 and arm64) --------------------------------------

    private const int InNonBlock = 0x800;      // O_NONBLOCK
    private const int InCloExec = 0x80000;     // O_CLOEXEC
    private const uint InMovedFrom = 0x40;
    private const uint InMovedTo = 0x80;
    private const uint InCreate = 0x100;
    private const uint InDelete = 0x200;
    private const uint InQOverflow = 0x4000;
    private const uint InIgnored = 0x8000;
    private const uint InOnlyDir = 0x01000000;
    private const short PollIn = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", SetLastError = true)] private static extern int inotify_init1(int flags);
    [DllImport("libc", SetLastError = true)] private static extern int inotify_add_watch(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mask);
    [DllImport("libc", SetLastError = true)] private static extern int eventfd(uint initval, int flags);
    [DllImport("libc", SetLastError = true)] private static extern unsafe nint read(int fd, byte* buf, nint count);
    [DllImport("libc", SetLastError = true)] private static extern unsafe nint write(int fd, ulong* buf, nint count);
    [DllImport("libc", SetLastError = true)] private static extern unsafe int poll(PollFd* fds, nuint nfds, int timeout);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
}
