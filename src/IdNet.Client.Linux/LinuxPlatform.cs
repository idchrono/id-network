using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using IdNet.Client.App;
using IdNet.Core;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using IdNet.Client.Platform;
using IdNet.Client.Updates;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Linux;

/// <summary>The Linux OS layer of <see cref="ClientHost"/>: a <see cref="LinuxTun"/> device via
/// <c>/dev/net/tun</c>, <c>ip</c> addressing and full-tunnel policy routing, iptables MASQUERADE for the exit-node
/// role. Everything here needs root or CAP_NET_ADMIN — exactly what the binary already required. No behavioural
/// change: each member forwards to the helper the engine used to call directly. Also the per-app tunnel capability
/// (<see cref="IAppSplitTunnel"/>, plan linux-per-app-split-tunnel) on hosts with the unified cgroup v2 hierarchy: a non-empty
/// allowlist adds app mode to either base (plan full-tunnel-app-domain-rules): the selected apps' cgroup-marked traffic enters the
/// tunnel by the app rule at prio 97, ahead of the direct domain carve-outs (98), while the base (TUN catch-all at 100, or the LOCAL
/// base) decides for everything else — an empty one keeps every step as before. The provider answers non-empty in every full-tunnel
/// session. And the read-only doctor probes (<see cref="IClientDiagnostics"/>, plan diagnostics-doctor-page).</summary>
public sealed class LinuxPlatform : IClientPlatform, IAppSplitTunnel, IClientDiagnostics
{
    // LAN bypass CIDRs of the current session (plan local-exit-node): a live mode switch must install/remove them with the global rule.
    private IReadOnlyList<string>? _localSubnets;

    public string Name => "Linux";

    public ITun CreateTun()
    {
        try { return new LinuxTun("idnet%d", diag: m => AppLog.Debug(m)); }
        catch (Exception ex) { throw new Exception($"{ex.Message} (run as root or grant CAP_NET_ADMIN)", ex); }
    }

    public void ConfigureInterface(string iface, IPAddress ip, string subnet) => NetConfig.ConfigureInterface(iface, ip, subnet);

    /// <summary>The TUN base (catch-all at prio 100), plus app mode on top when the allowlist is non-empty.</summary>
    public void SetupFullTunnel(TunnelRouting r)
    {
        _localSubnets = r.LocalSubnets;
        var appMode = BeginAppSession(r); // decided (and refused without an overlay IP) before anything is installed
        Routing.SetupFullTunnel(r.Interface, r.LocalSubnets);
        if (appMode)
        {
            StartAppMode(r);
        }
    }

    /// <summary>Converges both bases (full tunnel and local exit); in app mode the watcher stops (flushing its per-scope rules)
    /// and the app-mode chains + app rule go first (plan linux-per-app-split-tunnel). Best effort, never throws.</summary>
    public void TeardownFullTunnel(TunnelRouting r)
    {
        EndAppSession();
        Routing.TeardownFullTunnel(r.LocalSubnets);
    }

    public string? ExitNodeUnsupported => null;

    public void SetupExitNodeNat() => ExitNode.SetupNat();

    /// <summary>The IDNETDNS nat chain (plan exit-node-domain-rules): the host's udp/tcp 53 → local resolver, with a mark
    /// exclusion so idnet's own marked sockets escape it. Needs CAP_NET_ADMIN — throws on failure, as the interface says.
    /// <paramref name="serverAddress"/> (the Windows marker-alias pick) is ignored: the nft rules match on PORT, whatever
    /// loopback address the resolver bound.</summary>
    public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => DnsRedirect.Install(localPort);

    public void TeardownDnsRedirect() => DnsRedirect.Remove(); // best effort by contract; cleanup-routing covers crashes too

    /// <summary>Per-destination local-exit routing (plan local-exit-node): dynamic ip-rule management — the exact commands live in NetConfig.</summary>
    public string? LocalExitUnsupported => null;
    // Plan full-tunnel-app-domain-rules: a full-tunnel session applies the app list AND the domain rules, so app mode runs on
    // either base and is independent of it — the app rule (prio 97) sits before the direct carve-outs (98) and lives for the
    // whole session; the live base flips below only toggle the prio-100 catch-all (and the LAN bypass that comes with it).

    /// <summary>The LOCAL base (no catch-all; remembers the CIDRs for a later live switch to full tunnel — see IClientPlatform docs),
    /// plus app mode on top when the allowlist is non-empty.</summary>
    public void SetupLocalExitBase(TunnelRouting r)
    {
        _localSubnets = r.LocalSubnets;
        var appMode = BeginAppSession(r);
        Routing.SetupLocalExitBase(r.Interface);
        if (appMode)
        {
            StartAppMode(r);
        }
    }

    // LAN bypass rules come with the catch-all — captured at setup time (see IClientPlatform docs). Never the app rule. In an app
    // session the LAN bypass stays on a TUN → LOCAL flip: the selected apps' LAN traffic would otherwise match the app rule.
    public void InstallGlobalTunnelDefault() => Routing.InstallGlobalTunnelDefault(_localSubnets);
    public void RemoveGlobalTunnelDefault() => Routing.RemoveGlobalTunnelDefault(_appMode ? null : _localSubnets);
    public void AddDirectRoute(IPAddress ip) => NetConfig.AddDirectRoute(ip);
    public void AddTunnelRoute(IPAddress ip) => Routing.AddTunnelRoute(ip);
    public void AddTunnelSubnet(string cidr) => NetConfig.AddTunnelSubnet(cidr); // plan exit-node-lan-access: own priority slot, see Rt.PrioTunnelSubnet
    public void RemoveDirectRoute(IPAddress ip) => NetConfig.RemoveDirectRoute(ip);
    public void RemoveTunnelRoute(IPAddress ip) => NetConfig.RemoveTunnelRoute(ip); // selector-less delete: also removes an older build's fwmark-scoped app-mode /32 (crash recovery)
    public void RemoveTunnelSubnet(string cidr) => NetConfig.RemoveTunnelSubnet(cidr); // best effort by contract — destination-matched delete needs no stored state

    // ---- per-app tunnel selection (plan linux-per-app-split-tunnel) ----------------------------------------------

    /// <summary>The file that exists only on a unified cgroup v2 hierarchy (the per-app match is iptables' <c>-m cgroup --path</c>).</summary>
    internal const string CgroupControllersPath = "/sys/fs/cgroup/cgroup.controllers";

    private LinuxDesktopAppInventory? _inventory;
    private Func<IReadOnlyList<string>>? _allowedAppsProvider; // set by ClientHost when the capability is usable; read fresh at every connect

    /// <inheritdoc />
    public string? AppSplitUnsupported => AppSplitUnsupportedFor(CgroupControllersFile);

    internal string CgroupControllersFile { get; set; } = CgroupControllersPath; // test seam (house style, cf. ExecutablePathProvider): tests aim the probe at a temp file

    /// <summary>Pure half of <see cref="AppSplitUnsupported"/> (tests point it at temp files): null when
    /// <paramref name="cgroupControllersPath"/> exists, otherwise the reason the UI/log can show.</summary>
    internal static string? AppSplitUnsupportedFor(string cgroupControllersPath) =>
        File.Exists(cgroupControllersPath) ? null
            : $"per-app tunnel selection needs the unified cgroup v2 hierarchy ({cgroupControllersPath} is missing — cgroup v1/hybrid host)";

    /// <inheritdoc />
    public IAppInventory Inventory => _inventory ??= new LinuxDesktopAppInventory();

    /// <inheritdoc />
    public Func<IReadOnlyList<string>>? AllowedAppsProvider { set => _allowedAppsProvider = value; }

    /// <summary>The persisted allowlist right now (empty until wired, = every app routed).</summary>
    internal IReadOnlyList<string> CurrentAllowedApps() => _allowedAppsProvider?.Invoke() ?? [];

    // Session state: the mode is decided once at setup (empty <-> non-empty takes effect on the next connect, like Android) and read by the teardown.
    private readonly object _appGate = new();
    private volatile bool _appMode;
    private LinuxAppScopeWatcher? _appWatcher;

    // Test seams (house style, cf. ExecutablePathProvider): production runs NetConfig and watches the real cgroup2 tree; tests record the steps and aim the watcher at a temp dir.
    internal ILinuxRoutingOps Routing { get; set; } = NetConfigRoutingOps.Instance;
    internal Func<Func<IReadOnlyList<string>>, LinuxAppScopeWatcher> AppScopeWatcherFactory { get; set; } = apps => new LinuxAppScopeWatcher(apps);

    /// <summary>Whether the current session runs in app mode.</summary>
    internal bool AppModeActive => _appMode;

    /// <summary>The app-mode decision (pure): the allowlist's desktop-ids when it is non-empty AND the capability is usable,
    /// otherwise null (= every app routed, today's commands).</summary>
    internal static IReadOnlyList<string>? AppModeApps(IReadOnlyList<string> allowedApps, string? unsupported)
    {
        var ids = allowedApps.Select(a => a.Trim()).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return ids.Count > 0 && unsupported is null ? ids : null;
    }

    /// <summary>The info line of an app-mode session.</summary>
    internal static string AppModeOnMessage(IReadOnlyList<string> apps) =>
        $"app allowlist ON: {apps.Count} app{(apps.Count == 1 ? "" : "s")} ({string.Join(", ", apps)}) — only their new connections enter the tunnel";

    /// <summary>The one info line for a session shape that never routes by app (mesh-only, exit node) while an allowlist is
    /// stored; null when there is nothing to say.</summary>
    internal static string? AllowlistIgnoredMessage(ConnectParams p, IReadOnlyList<string> allowedApps)
    {
        var count = allowedApps.Count(a => a.Trim().Length > 0);
        if (count == 0 || (!p.MeshOnly && !p.ExitNode))
        {
            return null;
        }

        return $"app allowlist ignored: {count} app{(count == 1 ? "" : "s")} selected, but a {(p.MeshOnly ? "mesh-only" : "exit-node")} session never routes this host's own internet traffic through the tunnel";
    }

    /// <summary>MeshOnly / exit-node sessions never reach the setup paths, so the allowlist cannot apply there — say so once per
    /// connect (plan linux-per-app-split-tunnel). Replaces the interface's default no-op; nothing is installed here.</summary>
    public void AnnounceConnect(ConnectParams p)
    {
        if (AllowlistIgnoredMessage(p, SafeAllowedApps()) is { } note)
        {
            AppLog.Info(note);
        }
    }

    private IReadOnlyList<string> SafeAllowedApps()
    {
        try { return CurrentAllowedApps(); }
        catch (Exception ex) { AppLog.Warn($"app allowlist unreadable ({ex.Message}) — treated as empty (every app routed)"); return []; }
    }

    /// <summary>Decide this session's mode from a fresh allowlist read. True = app mode: the flag is set BEFORE anything is
    /// installed, so the teardown the engine runs after a failed setup removes the app-mode state too.</summary>
    private bool BeginAppSession(TunnelRouting r)
    {
        EndAppSession(); // never two sessions' state at once (the engine always tears down first; this only guards a missed teardown)
        var allowed = SafeAllowedApps();
        var unsupported = allowed.Count > 0 ? AppSplitUnsupported : null; // the cgroup probe only when it can matter
        if (AppModeApps(allowed, unsupported) is not { } apps)
        {
            if (unsupported is not null)
            {
                AppLog.Warn($"app allowlist ignored: {unsupported} — every app is routed this session");
            }

            return false;
        }

        if (r.OverlayIp is null)
        {
            throw new InvalidOperationException("per-app tunnel selection needs the overlay IP (the SNAT source) — routing not installed");
        }

        _appMode = true;
        AppLog.Info(AppModeOnMessage(apps));
        return true;
    }

    /// <summary>App mode on top of the base just installed: the marking chains, the LAN bypass + app rule, then the scope watcher.</summary>
    private void StartAppMode(TunnelRouting r)
    {
        Routing.SetupAppMode(r.Interface, r.OverlayIp!); // BeginAppSession refused a null overlay IP
        Routing.InstallAppTunnelDefault(r.LocalSubnets);
        StartAppScopeWatcher();
    }

    /// <summary>Start the scope watcher on the live provider (allowlist edits apply at its next safety rescan, at most 5 s later).
    /// Its first scan + apply runs synchronously, so already running selected apps are tagged before the setup returns.</summary>
    private void StartAppScopeWatcher()
    {
        var watcher = AppScopeWatcherFactory(SafeAllowedApps);
        lock (_appGate) { _appWatcher = watcher; }
        watcher.Start();
    }

    /// <summary>App-mode half of the teardown: stop the watcher (flushes its per-scope rules), then remove the app-mode chains and
    /// app rule. No-op outside app mode, so an empty allowlist keeps exactly today's teardown. Never throws.</summary>
    private void EndAppSession()
    {
        LinuxAppScopeWatcher? watcher;
        bool wasAppMode;
        lock (_appGate)
        {
            watcher = _appWatcher;
            _appWatcher = null;
            wasAppMode = _appMode;
            _appMode = false;
        }

        if (!wasAppMode)
        {
            return;
        }

        try { watcher?.Dispose(); } catch (Exception ex) { AppLog.Warn($"app scope watcher: stop failed: {ex.Message}"); } // Stop never throws by contract — belt and braces on a teardown path
        try { Routing.TeardownAppMode(); } catch (Exception ex) { AppLog.Warn($"app-mode teardown failed: {ex.Message} (cleanup-routing removes the leftovers)"); }
    }

    public void CleanupRouting() { NetConfig.CleanupRouting(); LocalExitRouter.CleanupLeftovers(this); DohProviderRoutes.CleanupLeftovers(this); } // per-destination routes a killed run left behind (plan local-exit-node) + direct-doh provider routes (plan client-dns-modes)

    // ---- read-only diagnostics probes (plan diagnostics-doctor-page task 04) -----------------------------------------
    // Observation only: `ip` invocations here never mutate anything (all installs live in NetConfig). Parsing is pure and
    // unit-tested off-host in LinuxProbe; these methods just capture stdout and phrase the verdict for the doctor report.

    /// <inheritdoc />
    public DiagProbeResult TunProbe()
    {
        try
        {
            var overlay = LinuxProbe.FindOverlayAddress(LinuxProbe.ParseAddresses(Capture("ip", "-o addr show")));
            return overlay is null
                ? new(false, $"no '{LinuxProbe.TunPrefix}*' TUN interface carries an IPv4 address")
                : new(true, $"'{overlay.Iface}' up with {overlay.Ip}");
        }
        catch (Exception ex)
        {
            return new(false, $"TUN probe failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    /// <remarks>Linux reads the kernel's rule table directly — <paramref name="active"/> needs no consulting because the idnet
    /// rules are identified by priority alone; <paramref name="routeMode"/> selects WHICH shape is healthy (plan
    /// route-mode-selector), an unknown mode judging as full tunnel.</remarks>
    public DiagProbeResult RoutingProbe(TunnelRouting? active, string? routeMode = null)
    {
        _ = active; // the rule identities do not depend on session parameters
        try
        {
            var (ok, detail) = LinuxProbe.Assess(LinuxProbe.ParseRules(Capture("ip", "rule show")), routeMode);
            return new(ok, detail);
        }
        catch (Exception ex)
        {
            return new(false, $"routing probe failed: {ex.Message}");
        }
    }

    /// <summary>Run a read-only command and hand back its stdout; throws with stderr on a nonzero exit (cf. RunTool below —
    /// same failure shape, but capturing output instead of discarding it).</summary>
    private static string Capture(string fileName, string arguments)
    {
        var psi = new ProcessStartInfo(fileName, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd();
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit(); // .NET 10: WaitForExit() is void — the exit code comes from ExitCode
        if (p.ExitCode != 0)
        {
            throw new Exception($"`{fileName} {arguments}` failed: {err.Trim()}");
        }

        return output;
    }

    // ---- self-update install + restart (plan client-auto-update) --------------------------------------------------

    /// <summary>The systemd unit that manages this binary: `<basename>.service` — scripts/install-service-linux.sh installs the desktop role exactly so by default; a custom `--unit NAME` simply fails the is-active check and takes the re-exec branch instead.</summary>
    internal static string ServiceUnitFor(string executable) => Path.GetFileName(executable) + ".service";

    /// <summary>The restart after an in-place self-update (plan client-auto-update): when this binary's systemd unit is active, `systemctl restart` it — otherwise re-exec the new binary with exactly the args that started this process. Pure: tests assert both branches without touching systemctl.</summary>
    internal static SelfRestart PlanSelfRestart(string executable, string[] args, bool unitActive) =>
        unitActive ? SelfRestart.Service(executable, ServiceUnitFor(executable)) : SelfRestart.Reexec(executable, args);

    // Test seams (house style, cf. UpdateService's): production keeps the real executable / probe / runner; tests aim installs at throwaway paths and record restarts so CI never touches a live service or replaces a running binary.
    internal Func<string?>? ExecutablePathProvider { get; set; }   // where this process thinks its own exe is (tests: a temp-dir copy)
    internal Func<string, bool>? UnitActiveProbe { get; set; }     // whether the systemd unit for that path is active (production: `systemctl is-active --quiet <unit>`)
    internal Func<SelfRestart, string?>? RestartRunner { get; set; } // executes the restart plan and returns an optional error (tests record it instead of restarting anything)

    /// <inheritdoc />
    public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); // honored before any destructive step — once the rename has happened there is no half-restart to abort into
        var target = ExecutablePathProvider?.Invoke() ?? SelfInstall.CurrentExecutablePath();
        if (target is null || !File.Exists(target))
        {
            return Task.FromResult<string?>("cannot determine this process's executable path — install the update manually from your idnet server's /downloads page");
        }

        var replaceError = SelfInstall.ReplaceExecutable(stagedFile, target); // write-new + chmod 0755 + rename-over (atomic)
        if (replaceError is not null) { return Task.FromResult<string?>(replaceError); } // a non-root install gets an actionable error, never a crash

        AppLog.Info($"self-update installed at {target}");
        var plan = PlanSelfRestart(target, SelfInstall.OwnArguments(), (UnitActiveProbe ?? IsUnitActive)(ServiceUnitFor(target)));
        return Task.FromResult((RestartRunner ?? RunRestartPlan)(plan)); // the old instance exits itself as part of this — nothing must follow a successful call
    }

    private static bool IsUnitActive(string unit) // `systemctl is-active --quiet` exits 0 only when the unit exists AND is active — anything else (no systemd, custom unit name, stopped) takes the re-exec branch
    {
        try
        {
            var psi = new ProcessStartInfo("systemctl", $"is-active --quiet {unit}") { RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            p.StandardError.ReadToEnd(); // drain so a full buffer can't stall us — the exit code is all we read (--quiet prints nothing either way)
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch { return false; } // no systemctl at all (container, non-systemd distro) → re-exec branch
    }

    private string? RunRestartPlan(SelfRestart plan) // production path — tests replace RestartRunner so nothing here ever runs in CI
    {
        if (!plan.ViaService)
        {
            try
            {
                var psi = new ProcessStartInfo(plan.Executable) { UseShellExecute = false }; // the environment is inherited — the re-exec keeps exactly what started this process
                foreach (var a in plan.Args) { psi.ArgumentList.Add(a); }
                using var spawned = Process.Start(psi)!; // not waited on: it must outlive us, and disposing the handle does not terminate the child
            }
            catch (Exception ex) { return $"installed, but could not start the new binary ({plan.Executable}): {ex.Message} — start it manually"; }

            RaiseSigterm(); // our own SIGTERM handler does the graceful teardown + exit (ClientHost); the spawned child is a separate process and keeps running
            AppLog.Info("self-update: re-exec started, shutting down this instance");
        }
        else
        {
            try { RunTool("systemctl", $"restart --no-block {plan.ServiceName}"); } // enqueued with systemd — its stop phase then sends us KillSignal=SIGINT (the unit's own config), which our handler turns into a graceful shutdown; the new binary starts right after
            catch (Exception ex) { return $"installed, but could not restart the service ({plan.ServiceName}): {ex.Message}"; }

            AppLog.Info($"self-update: restarting via systemctl ({plan.ServiceName})");
        }

        return null; // installed + restart triggered — the old instance exits itself as part of this
    }

    private static void RunTool(string fileName, string arguments) // throws with stderr when it fails (cf. NetConfig.RunIpc — one helper so both fail the same way)
    {
        var psi = new ProcessStartInfo(fileName, arguments) { RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit(); // .NET 10: WaitForExit() is void — the exit code comes from ExitCode (cf. NetConfig.RunIpc)
        if (p.ExitCode != 0)
        {
            throw new Exception($"`{fileName} {arguments}` failed: {err.Trim()}");
        }
    }

    private const int Sigterm = 15; // SIGTERM (signal.h)

    [DllImport("libc", SetLastError = true)] private static extern int Raise(int signal); // raise(2): the signal reaches our own PosixSignalRegistration handler, which does graceful teardown + exit — a hard exit only when delivery is impossible
    private static void RaiseSigterm() { if (Raise(Sigterm) != 0) { Environment.Exit(Sigterm); } }
}
