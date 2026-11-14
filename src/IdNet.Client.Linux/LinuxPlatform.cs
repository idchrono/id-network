using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using IdNet.Client.App;
using IdNet.Core;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using IdNet.Client.Platform;
using IdNet.Client.Updates;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Linux;

/// <summary>The Linux OS layer of <see cref="ClientHost"/>: a <see cref="LinuxTun"/> device via
/// <c>/dev/net/tun</c>, <c>ip</c> addressing and full-tunnel policy routing, iptables MASQUERADE for the exit-node
/// role. Everything here needs root or CAP_NET_ADMIN — exactly what the binary already required. No behavioural
/// change: each member forwards to the helper the engine used to call directly. Also the per-app tunnel capability
/// (<see cref="IAppSplitTunnel"/>, plan linux-per-app-split-tunnel) on hosts with the unified cgroup v2 hierarchy: app groups that
/// route any app add app mode to either base (plan full-tunnel-app-domain-rules; app groups by plan traffic-rules-app-groups): a
/// tunnel app's cgroup-marked traffic enters the tunnel by the app rule at prio 97, ahead of the direct domain carve-outs (98),
/// SNATed into its group node's port slot — which the engine reads back per flow (<see cref="IAppFlowGateways"/>); a "this device"
/// app's leaves physically by the local rule at 98 (its advertised LANs stay in the tunnel at 97); the base (TUN catch-all at 100,
/// or the LOCAL base) decides for everything else — no routed app keeps every step as before. The provider answers non-empty in
/// every full-tunnel session. And the read-only doctor probes (<see cref="IClientDiagnostics"/>, plan diagnostics-doctor-page).</summary>
public sealed class LinuxPlatform : IClientPlatform, IAppSplitTunnel, IAppFlowGateways, IClientDiagnostics, ILeakGuard
{
    // LAN bypass CIDRs of the current session (plan local-exit-node): a live mode switch must install/remove them with the global rule.
    private IReadOnlyList<string>? _localSubnets;

    public string Name => "Linux";

    /// <summary>Opens the TUN as-is: <see cref="LinuxTun"/>'s failures already name their translated errno (root/CAP_NET_ADMIN
    /// for EPERM/EACCES, <c>sudo modprobe tun</c> for a missing module), so a blanket root suffix here only misleads.</summary>
    public ITun CreateTun() => new LinuxTun("idnet%d", diag: m => AppLog.Debug(m));

    public void ConfigureInterface(string iface, IPAddress ip, string subnet) => NetConfig.ConfigureInterface(iface, ip, subnet);

    /// <summary>The TUN base (catch-all at prio 100), plus app mode on top when the allowlist is non-empty. Plan
    /// service-start-cleanup-drain #148: a killed run can leave the prio-100 slot holding more than the idempotent teardown's
    /// single delete converges (the catch-all plus per-domain into-tunnel /32s), so the catch-all re-add can die with
    /// <c>File exists</c> — drain idnet's own rule forms once (foreign prio-100 rules survive) and retry; a second failure
    /// surfaces to the engine's loud line.</summary>
    public void SetupFullTunnel(TunnelRouting r)
    {
        _localSubnets = r.LocalSubnets;
        var appMode = BeginAppSession(r); // decided (and refused without an overlay IP) before anything is installed
        try
        {
            Routing.SetupFullTunnel(r.Interface, r.LocalSubnets);
        }
        catch (Exception ex) when (ex.Message.Contains("File exists", StringComparison.Ordinal))
        {
            AppLog.Warn($"full-tunnel base install hit a leftover routing rule ({ex.Message}) — draining idnet's own routing leftovers and retrying once");
            Routing.CleanupRouting(); // best effort, never throws; drains only the command forms idnet owns
            Routing.SetupFullTunnel(r.Interface, r.LocalSubnets); // converges; a second File exists propagates to the engine
        }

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

    /// <summary>The machine's current system DNS (plan system-dns #167): resolv.conf, upstreams behind a resolved stub
    /// via resolvectl — see <see cref="LinuxSystemDns"/> (cached there, never throws).</summary>
    public IReadOnlyList<SystemDnsServer> DetectSystemDns() => LinuxSystemDns.Detect();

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
    public void RemoveTunnelRoute(IPAddress ip) => NetConfig.RemoveTunnelRoute(ip);
    public void RemoveTunnelSubnet(string cidr) => NetConfig.RemoveTunnelSubnet(cidr); // best effort by contract — destination-matched delete needs no stored state

    // ---- per-app tunnel selection (plan linux-per-app-split-tunnel) ----------------------------------------------

    /// <summary>The file that exists only on a unified cgroup v2 hierarchy (the per-app match is iptables' <c>-m cgroup --path</c>).</summary>
    internal const string CgroupControllersPath = "/sys/fs/cgroup/cgroup.controllers";

    private LinuxDesktopAppInventory? _inventory;
    private Func<AppRoutes>? _appRoutesProvider; // set by ClientHost when the capability is usable; read fresh at every connect

    /// <inheritdoc />
    public string? AppSplitUnsupported => AppSplitUnsupportedFor(CgroupControllersFile);

    internal string CgroupControllersFile { get; set; } = CgroupControllersPath; // test seam (house style, cf. ExecutablePathProvider): tests aim the probe at a temp file

    /// <summary>Pure half of <see cref="AppSplitUnsupported"/> (tests point it at temp files): null when
    /// <paramref name="cgroupControllersPath"/> exists, otherwise the reason the UI/log can show.</summary>
    internal static string? AppSplitUnsupportedFor(string cgroupControllersPath) =>
        File.Exists(cgroupControllersPath) ? null
            : $"per-app tunnel selection needs the unified cgroup v2 hierarchy ({cgroupControllersPath} is missing — cgroup v1/hybrid host)";

    /// <summary>Plan traffic-rules-app-groups: an app group can name its own exit node wherever apps can be selected at all (cgroup v2 —
    /// the group's node rides the SNAT port-range slot of its cgroup mark); otherwise the same reason as <see cref="AppSplitUnsupported"/>.</summary>
    public string? AppExitNodesUnsupported => AppSplitUnsupported;

    /// <inheritdoc />
    public IAppInventory Inventory => _inventory ??= new LinuxDesktopAppInventory();

    /// <inheritdoc />
    public Func<AppRoutes>? AppRoutesProvider { set => _appRoutesProvider = value; }

    /// <summary>The app groups' routes right now (empty until wired, = every app follows the base): the tunnel apps with their group's
    /// node (or <c>""</c>) and the "this device" apps (plan traffic-rules-app-groups).</summary>
    internal AppRoutes CurrentAppRoutes() => _appRoutesProvider?.Invoke() ?? AppRoutes.Empty;

    // Session state: the mode is decided once at setup (empty <-> non-empty takes effect on the next connect, like Android) and read by the teardown.
    private readonly object _appGate = new();
    private volatile bool _appMode;
    private LinuxAppScopeWatcher? _appWatcher;
    private volatile AppFlowSource? _appFlow;                // what the flow hook reads (null outside app mode = no opinion)
    private Func<IReadOnlyList<string>>? _advertisedSubnets; // this session's live advertised LANs (TunnelRouting) — under _appGate
    private readonly HashSet<string> _appLocalSubnets = new(StringComparer.Ordinal); // "this device" advertised-LAN rules installed — under _appGate

    /// <summary>What <see cref="GatewayFor"/> needs of an app session: its port slots and the SNAT source they ride on — the session's
    /// overlay IP as the <see cref="FlowKey"/> big-endian <see cref="uint"/>.</summary>
    private sealed record AppFlowSource(AppGatewaySlots Slots, uint Source);

    // Test seams (house style, cf. ExecutablePathProvider): production runs NetConfig and watches the real cgroup2 tree; tests record the steps and aim the watcher at a temp dir.
    internal ILinuxRoutingOps Routing { get; set; } = NetConfigRoutingOps.Instance;
    internal Func<Func<AppRoutes>, AppGatewaySlots, LinuxAppScopeWatcher> AppScopeWatcherFactory { get; set; } = (routes, slots) => new LinuxAppScopeWatcher(routes, slots);

    /// <summary>Whether the current session runs in app mode.</summary>
    internal bool AppModeActive => _appMode;

    /// <summary>The app ids the routes name (trimmed, blanks and repeats dropped): the tunnel apps in group order, the "this device"
    /// apps sorted.</summary>
    private static (List<string> Tunnel, List<string> Local) RoutedApps(AppRoutes routes) =>
        ([.. routes.TunnelApps.Keys.Select(a => a.Trim()).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal)],
         [.. routes.LocalApps.Select(a => a.Trim()).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);

    private static string Apps(int count) => $"{count} app{(count == 1 ? "" : "s")}";

    /// <summary>The app-mode decision (pure): the routes when they name at least one app — through the tunnel OR on this device
    /// (plan traffic-rules-app-groups), blank ids ignored — AND the capability is usable; otherwise null (= every app follows the
    /// base, today's commands).</summary>
    internal static AppRoutes? AppModeApps(AppRoutes routes, string? unsupported)
    {
        var (tunnel, local) = RoutedApps(routes);
        return (tunnel.Count > 0 || local.Count > 0) && unsupported is null ? routes : null;
    }

    /// <summary>The info line of an app-mode session.</summary>
    internal static string AppModeOnMessage(AppRoutes routes)
    {
        var (tunnel, local) = RoutedApps(routes);
        var parts = new List<string>();
        if (tunnel.Count > 0)
        {
            parts.Add($"{Apps(tunnel.Count)} through the tunnel ({string.Join(", ", tunnel)})");
        }

        if (local.Count > 0)
        {
            parts.Add($"{Apps(local.Count)} on this device ({string.Join(", ", local)})");
        }

        return $"app groups ON: {string.Join(" · ", parts)} — only their new connections follow their group";
    }

    /// <summary>The one info line for a session shape that never routes by app (exit node) while app groups route apps;
    /// null when there is nothing to say.</summary>
    internal static string? AllowlistIgnoredMessage(ConnectParams p, AppRoutes routes)
    {
        var (tunnel, local) = RoutedApps(routes);
        var count = tunnel.Count + local.Count;
        if (count == 0 || !p.ExitNode)
        {
            return null;
        }

        return $"app groups ignored: {Apps(count)} in app groups, but an exit-node session never routes this host's own internet traffic by app";
    }

    /// <summary>Exit-node sessions never reach the setup paths, so the app groups cannot apply there — say so once per
    /// connect (plan linux-per-app-split-tunnel). Replaces the interface's default no-op; nothing is installed here.
    /// The plan #137 provider payload is not this platform's business — Linux redirects after the TUN is up and reads the
    /// live session state, so only the (still effective-mode) announce half lands here. Plan android-dns-observation
    /// #160: the widened signature carries the session's observation sink — Linux observes through the engine's own
    /// redirected resolver, so it is ignored here (keeping the old signature would silently fall back to the
    /// interface's no-op default and lose this platform's note).</summary>
    public void AnnounceConnect(ConnectParams p, IReadOnlyList<IdNet.Core.Dns.DnsForwarder.Provider>? dohProviders = null,
        Action<string, IReadOnlyList<IPAddress>, int>? onObservedAnswer = null)
    {
        if (AllowlistIgnoredMessage(p, SafeAppRoutes()) is { } note)
        {
            AppLog.Info(note);
        }
    }

    private AppRoutes SafeAppRoutes()
    {
        try { return CurrentAppRoutes(); }
        catch (Exception ex) { AppLog.Warn($"app groups unreadable ({ex.Message}) — treated as empty (every app follows the session's routing)"); return AppRoutes.Empty; }
    }

    /// <summary>Decide this session's mode from a fresh routes read. True = app mode: the flag is set BEFORE anything is installed,
    /// so the teardown the engine runs after a failed setup removes the app-mode state too.</summary>
    private bool BeginAppSession(TunnelRouting r)
    {
        EndAppSession(); // never two sessions' state at once (the engine always tears down first; this only guards a missed teardown)
        var routes = SafeAppRoutes();
        var unsupported = routes.IsEmpty ? null : AppSplitUnsupported; // the cgroup probe only when it can matter
        if (AppModeApps(routes, unsupported) is not { } appRoutes)
        {
            if (unsupported is not null)
            {
                AppLog.Warn($"app groups ignored: {unsupported} — every app is routed this session");
            }

            return false;
        }

        if (r.OverlayIp is null)
        {
            throw new InvalidOperationException("per-app tunnel selection needs the overlay IP (the SNAT source) — routing not installed");
        }

        lock (_appGate)
        {
            _appMode = true;
            _advertisedSubnets = r.AdvertisedSubnets;
            _appFlow = new AppFlowSource(new AppGatewaySlots(), LanCidr.ToUInt32(r.OverlayIp)); // empty slots: no opinion until the watcher's first tick assigns them
        }

        AppLog.Info(AppModeOnMessage(appRoutes));
        return true;
    }

    /// <summary>App mode on top of the base just installed: the marking chains and SNAT slots, the LAN bypass + tunnel-app rule, the
    /// "this device" rule and its advertised-LAN rules — all before any scope is marked, so no marked connection ever meets a missing
    /// rule — then the scope watcher.</summary>
    private void StartAppMode(TunnelRouting r)
    {
        Routing.SetupAppMode(r.Interface, r.OverlayIp!); // BeginAppSession refused a null overlay IP
        Routing.InstallAppTunnelDefault(r.LocalSubnets);
        Routing.InstallAppLocalRule(); // whatever the routes say right now: a group may turn to "this device" mid-session
        SyncAppLocalSubnets();
        StartAppScopeWatcher();
    }

    /// <summary>Start the scope watcher on the live provider and this session's slots (app-group edits apply at its next safety
    /// rescan, at most 5 s later). Its first scan + apply runs synchronously, so already running app-group apps are tagged before the
    /// setup returns.</summary>
    private void StartAppScopeWatcher()
    {
        var watcher = AppScopeWatcherFactory(SafeAppRoutes, _appFlow!.Slots); // BeginAppSession set it
        lock (_appGate) { _appWatcher = watcher; }
        watcher.Start();
    }

    /// <summary>Plan traffic-rules-app-groups: the directory's advertised LANs moved — follow them with the "this device" apps'
    /// advertised-LAN rules (either base). No-op outside app mode; never throws.</summary>
    public void AdvertisedSubnetsChanged() => SyncAppLocalSubnets();

    /// <summary>Converge the "this device" apps' advertised-LAN rules (<see cref="NetConfig.AppLocalSubnetCommand"/>) on the session's
    /// live advertised LANs: one rule per CIDR while app mode is on, in BOTH bases — without it their LAN traffic would match the
    /// local rule and leave physically. Serialized with the session's start and end under the app gate; a failed add stays out of the
    /// applied set and is retried on the next change; an unreadable list changes nothing.</summary>
    private void SyncAppLocalSubnets()
    {
        lock (_appGate)
        {
            if (!_appMode)
            {
                return;
            }

            IReadOnlyList<string> live;
            try { live = _advertisedSubnets?.Invoke() ?? []; }
            catch (Exception ex) { AppLog.Warn($"app groups: advertised LANs unreadable ({ex.Message}) — \"this device\" rules unchanged"); return; }

            var want = new HashSet<string>(live.Select(c => c.Trim()).Where(c => c.Length > 0), StringComparer.Ordinal);
            foreach (var cidr in _appLocalSubnets.Except(want).Order(StringComparer.Ordinal).ToList())
            {
                Routing.RemoveAppLocalSubnet(cidr); // best effort by contract
                _appLocalSubnets.Remove(cidr);
            }

            foreach (var cidr in want.Except(_appLocalSubnets).Order(StringComparer.Ordinal).ToList())
            {
                try
                {
                    Routing.AddAppLocalSubnet(cidr);
                    _appLocalSubnets.Add(cidr);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"app groups: could not keep the advertised LAN {cidr} reachable for \"this device\" apps: {ex.Message} — retried on the next directory change");
                }
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>Plan traffic-rules-app-groups: Linux reads the app group's node back from the SNAT source port — a TCP / UDP flow
    /// from this app session's overlay IP (the SNAT source) to a destination outside the overlay space whose source port lies in
    /// slot k ≥ 1 (<see cref="Rt.AppPortRange"/>) belongs to the node slot k stands for. Range 0 (non-app traffic, groups without a
    /// node), mesh destinations, other sources, other protocols and a session without app mode have no opinion. Lock-free: one
    /// volatile read, then the slots' snapshot.</remarks>
    public string? GatewayFor(FlowKey flow) =>
        _appFlow is { } app && flow.Protocol is (6 or 17) && flow.SrcIp == app.Source && !InOverlaySpace(flow.DstIp)
            ? app.Slots.GatewayForPort(flow.SrcPort)
            : null;

    /// <summary>The overlay-space check over a <see cref="FlowKey"/> address (allocation-free).</summary>
    private static bool InOverlaySpace(uint ip)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, ip);
        return IpV4.IsOverlaySpace(bytes);
    }

    /// <summary>App-mode half of the teardown: stop the watcher (flushes its per-scope rules), then remove the app-mode chains, the
    /// tunnel-app rule and every "this device" rule. The flow hook stops answering first. No-op outside app mode, so a session without
    /// app groups keeps exactly today's teardown. Never throws.</summary>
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
            _appFlow = null;
            _advertisedSubnets = null;
            _appLocalSubnets.Clear(); // the teardown below drains them by their fwmark selector
        }

        if (!wasAppMode)
        {
            return;
        }

        try { watcher?.Dispose(); } catch (Exception ex) { AppLog.Warn($"app scope watcher: stop failed: {ex.Message}"); } // Stop never throws by contract — belt and braces on a teardown path
        try { Routing.TeardownAppMode(); } catch (Exception ex) { AppLog.Warn($"app-mode teardown failed: {ex.Message} (cleanup-routing removes the leftovers)"); }
    }

    public void CleanupRouting() { NetConfig.CleanupRouting(); LocalExitRouter.CleanupLeftovers(this); DohProviderRoutes.CleanupLeftovers(this); DirectEndpointRoutes.CleanupLeftovers(this); LeakGuard.Remove(); } // per-destination routes a killed run left behind (plan local-exit-node) + dns-forwarding provider routes (plan client-dns-modes) + leak-guard chains a killed guarded run left behind (plan leak-guard-desktop)

    // ---- leak guard (plan leak-guard-desktop): the IDNETGUARD filter chain (v4+v6). Install throws with the failing
    // iptables command; Remove is the drain (also called by CleanupRouting); GuardInstalled is the cheap jump probe.
    public void Install(GuardPolicy policy) => LeakGuard.Install(policy);
    public void Refresh(GuardPolicy policy) => LeakGuard.Install(policy); // the fill is a flush-and-refill rewrite — same converge
    public void Remove() => LeakGuard.Remove();
    public bool GuardInstalled => LeakGuard.IsInstalled();

    /// <inheritdoc />
    public bool RoutingLeftoversPresent() =>
        // `cleanup-routing` verification (plan silent-state-traps task 04): re-read the read-only kernel state the best-effort
        // teardown just tried to drain — the ip-rule slots 96–100 and idnet's named chains. A failing/absent probe (no
        // ip6tables, no permission to read the ruleset) reads as clean: this only ever upgrades a claimed success into an
        // honest failure, never the other way.
        NetConfig.RoutingLeftoversPresent(TryCapture("ip", "rule show"),
            [TryCapture("iptables", "-t nat -S"), TryCapture("iptables", "-t mangle -S"), TryCapture("ip6tables", "-S")]);

    private static string? TryCapture(string fileName, string arguments)
    {
        try { return Capture(fileName, arguments); } catch { return null; } // probe-only: unreadable ≠ leftover
    }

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
    /// rules are identified by priority alone.</remarks>
    public DiagProbeResult RoutingProbe(TunnelRouting? active)
    {
        _ = active; // the rule identities do not depend on session parameters
        try
        {
            var (ok, detail) = LinuxProbe.Assess(LinuxProbe.ParseRules(Capture("ip", "rule show")));
            return new(ok, detail);
        }
        catch (Exception ex)
        {
            return new(false, $"routing probe failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    /// <remarks>#177: <c>ip route show default</c> prints nothing when the machine has no default route; a failed
    /// capture means <c>ip</c> could not run — unknown, never a pretend-dead uplink (the honest three-valued answer).</remarks>
    public bool? HasDefaultRoute()
    {
        var output = TryCapture("ip", "route show default");
        return output is null ? null : LinuxProbe.HasDefaultRoute(output);
    }

    /// <inheritdoc />
    /// <remarks>Linux judges the chain dump + OUTPUT jump against the expected policy via the pure
    /// <see cref="LinuxProbe.AssessGuard"/> (plan leak-guard-desktop); an absent chain is a normal answer, not an error —
    /// <c>iptables -S</c> fails on it and <see cref="TryCapture"/> reads that as null.</remarks>
    public LeakGuardObserved? LeakGuardProbe(GuardPolicy? expected)
    {
        var chain = TryCapture("iptables", $"-S {LeakGuard.Chain}");
        var output = TryCapture("iptables", "-S OUTPUT") ?? "";
        var (installed, allowListMatches, detail) = LinuxProbe.AssessGuard(chain, output, expected);
        return new LeakGuardObserved(installed, allowListMatches, detail);
    }

    /// <inheritdoc />
    /// <remarks>Plan #171: the nat-table chain + jump and the guard's loopback ACCEPT twin are read with the same
    /// read-only <see cref="TryCapture"/> plumbing and judged by the pure <see cref="LinuxProbe.AssessDnsRedirect"/> —
    /// absent chain and unarmed guard are normal answers, not errors.</remarks>
    public DnsRedirectObserved? DnsRedirectProbe(string resolverAddress, int resolverPort)
    {
        var chain = TryCapture("iptables", "-t nat -S " + DnsRedirect.Chain);
        var output = TryCapture("iptables", "-t nat -S OUTPUT") ?? "";
        var guard = TryCapture("iptables", $"-S {LeakGuard.Chain}");
        var (chainPresent, pointsAtResolver, toPort, guardAllows, detail) = LinuxProbe.AssessDnsRedirect(chain, output, guard, resolverPort);
        return new DnsRedirectObserved(chainPresent, pointsAtResolver, toPort, guardAllows, detail);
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
