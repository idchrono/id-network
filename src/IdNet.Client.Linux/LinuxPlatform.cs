using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using IdNet.Client.App;
using IdNet.Core;
using IdNet.Core.Install;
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
/// (<see cref="IAppSplitTunnel"/>, plan linux-per-app-split-tunnel) on hosts with the unified cgroup v2 hierarchy: enabled
/// <c>app</c> rows of the ONE table (plan one-routing-table #283) that route any app add app mode to either base (plan full-tunnel-app-domain-rules): a
/// tunnel app's cgroup-marked traffic enters the tunnel by the app rule at prio 97, ahead of the direct domain carve-outs (98),
/// SNATed into its gateway row's node port slot — which the engine reads back per flow (<see cref="IAppFlowGateways"/>); a "this device"
/// app's leaves physically by the local rule at 98; the base (TUN catch-all at 100,
/// or the LOCAL base) decides for everything else — no routed app keeps every step as before. The provider answers non-empty in
/// every full-tunnel session. And the read-only doctor probes (<see cref="IClientDiagnostics"/>, plan diagnostics-doctor-page).</summary>
public sealed class LinuxPlatform : IClientPlatform, IAppSplitTunnel, IAppFlowGateways, IClientDiagnostics, ILeakGuard
{
    // LAN bypass CIDRs of the current session (plan local-exit-node): a live mode switch must install/remove them with the global rule.
    private IReadOnlyList<string>? _localSubnets;

    // Spec #639: the current session's IPv6 overlay /48 — the live mode switch re-installs the v6 catch-all rule with the v4 one.
    private string? _subnetIpv6;

    public string Name => "Linux";

    /// <summary>Spec #319: this process was started by systemd (or inside a container init that PID 1 started — the
    /// #148 container case, wanted) exactly when its parent is PID 1: the service start-time routing drain keys on this
    /// once #277 scrubbed the <c>--config</c> argument. A <c>sudo</c> start from a terminal has the shell as its parent,
    /// so it never drains a live service's state.</summary>
    public bool IsServiceProcess => GetParentPid() == 1;

    private static int GetParentPid()
    {
        try { return GetParentPidNative(); } catch { return 0; } // a probe that cannot run reads as "not the service" — the drain then stays --config-gated, never a false service start
    }

    [DllImport("libc", EntryPoint = "getppid")] private static extern int GetParentPidNative(); // getppid(2): 1 when systemd adopted/reparented us at service start

    /// <summary>Opens the TUN as-is: <see cref="LinuxTun"/>'s failures already name their translated errno (root/CAP_NET_ADMIN
    /// for EPERM/EACCES, <c>sudo modprobe tun</c> for a missing module), so a blanket root suffix here only misleads.</summary>
    public ITun CreateTun() => new LinuxTun("idnet%d", diag: m => AppLog.Debug(m));

    public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) => NetConfig.ConfigureInterface(iface, ip, subnet, ipv6: ipv6, subnetIpv6: subnetIpv6); // spec #639: the /128 address + /48 route ride the same step (null against an old server)

    /// <summary>The TUN base (catch-all at prio 100), plus app mode on top when the allowlist is non-empty. Plan
    /// service-start-cleanup-drain #148: a killed run can leave the prio-100 slot holding more than the idempotent teardown's
    /// single delete converges (the catch-all plus per-domain into-tunnel /32s), so the catch-all re-add can die with
    /// <c>File exists</c> — drain idnet's own rule forms once (foreign prio-100 rules survive) and retry; a second failure
    /// surfaces to the engine's loud line.</summary>
    public void SetupFullTunnel(TunnelRouting r)
    {
        _localSubnets = r.LocalSubnets;
        _subnetIpv6 = r.SubnetIpv6; // spec #639: the live mode switch re-installs the v6 catch-all with the v4 one
        var appMode = BeginAppSession(r); // decided (and refused without an overlay IP) before anything is installed
        try
        {
            Routing.SetupFullTunnel(r.Interface, r.LocalSubnets, r.SubnetIpv6);
        }
        catch (Exception ex) when (ex.Message.Contains("File exists", StringComparison.Ordinal))
        {
            AppLog.Warn($"full-tunnel base install hit a leftover routing rule ({ex.Message}) — draining idnet's own routing leftovers and retrying once");
            Routing.CleanupRouting(); // best effort, never throws; drains only the command forms idnet owns
            Routing.SetupFullTunnel(r.Interface, r.LocalSubnets, r.SubnetIpv6); // converges; a second File exists propagates to the engine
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

    public void SetupExitNodeNat()
    {
        // Spec #639: the exit role's v6 half refuses cleanly when the host has no v6 uplink — the named reason is
        // the operator-visible fact (mesh v6 egress drops; the mesh and v4 egress stay up), so it rides a Warn line.
        if (ExitNode.SetupNat() is { } reason)
        {
            AppLog.Warn($"exit-node: {reason}");
        }
    }

    /// <summary>The runner behind the exit-NAT teardown — tests record the iptables commands instead of spawning
    /// (house seam style, cf. <see cref="ServiceRunner"/>); null = production runner.</summary>
    internal IProcessRunner? NatRunner { get; set; }

    /// <summary>Undo <see cref="SetupExitNodeNat"/> (#247): deletes the IDNET/IDFWD jumps + chains when present —
    /// idempotent and best-effort (session teardown and uninstall both call it blind).</summary>
    public void TeardownExitNodeNat() => ExitNode.TeardownNat(NatRunner);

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
        _subnetIpv6 = r.SubnetIpv6; // spec #639: the v6 base rows follow the session, like the LAN bypass
        var appMode = BeginAppSession(r);
        Routing.SetupLocalExitBase(r.Interface, r.SubnetIpv6);
        if (appMode)
        {
            StartAppMode(r);
        }
    }

    // LAN bypass rules come with the catch-all — captured at setup time (see IClientPlatform docs). Never the app rule. In an app
    // session the LAN bypass stays on a TUN → LOCAL flip: the selected apps' LAN traffic would otherwise match the app rule.
    public void InstallGlobalTunnelDefault() => Routing.InstallGlobalTunnelDefault(_localSubnets, _subnetIpv6); // spec #639: the v6 catch-all flips with the v4 one
    public void RemoveGlobalTunnelDefault() => Routing.RemoveGlobalTunnelDefault(_appMode ? null : _localSubnets);
    public void AddDirectRoute(IPAddress ip) => NetConfig.AddDirectRoute(ip);
    public void AddTunnelRoute(IPAddress ip) => Routing.AddTunnelRoute(ip);
    public void RemoveDirectRoute(IPAddress ip) => NetConfig.RemoveDirectRoute(ip);
    public void RemoveTunnelRoute(IPAddress ip) => NetConfig.RemoveTunnelRoute(ip);
    public void AddTunnelPrefixRoute(string cidr) => NetConfig.AddTunnelPrefixRoute(cidr);       // issue #622: the ip-row half of the LOCAL base — a whole CIDR into the tunnel
    public void RemoveTunnelPrefixRoute(string cidr) => NetConfig.RemoveTunnelPrefixRoute(cidr);
    public void AddCarveAllow(IPAddress ip) => NetConfig.AddCarveAllow(ip);   // spec #373: the guard's IDNETCARVE allow rides with the direct route — the chain the guard chain jumps to before its DROP
    public void RemoveCarveAllow(IPAddress ip) => NetConfig.RemoveCarveAllow(ip);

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
    /// <remarks>Spec #370: the port-slot mechanism IS the cgroup-v2 kernel split — wherever app groups can name their own exit
    /// node, the host answers with its node-slot count (<see cref="Rt.AppSlots"/> − 1 = 15); a cgroup v1/hybrid host answers null
    /// with the <see cref="AppSplitUnsupported"/> reason next door. A capability, not a session state: it answers while idle too,
    /// so the SPA's draft-time capacity advisory never needs a live session.</remarks>
    public int? AppExitNodeSlots => AppExitNodesUnsupported is null ? Rt.AppSlots - 1 : null;

    /// <inheritdoc />
    /// <remarks>Spec #370: the live session's slot table — null outside app mode (no session), empty while every node holds a
    /// slot. Lock-free like <see cref="GatewayFor"/>: one volatile read of the platform field, then the slots' immutable snapshot.</remarks>
    public IReadOnlyList<string>? AppFlowSlotOverflow => _appFlow?.Slots.OverflowNodes;

    /// <summary>The reason kept by the #285 refusal's wording pin — the cgroup-v2 answer of <see cref="AppBlockUnsupported"/>.</summary>
    internal const string KernelSplitBlockReason = "the kernel split carries no per-flow identity, so an app “block” row cannot be enforced here";

    /// <summary>Plan refuse-app-block-on-linux #285: on a cgroup-v2 host the kernel split marks flows for its SNAT slots but names NO
    /// flow and has no drop slot, so an <c>app → block</c> row could never be enforced — the save gate refuses it with this reason.
    /// A cgroup v1/hybrid host keeps the no-app-list gate: the row answers with the <see cref="AppSplitUnsupported"/> reason itself,
    /// exactly the gate that refused it before #285.</summary>
    public string? AppBlockUnsupported => AppSplitUnsupported ?? KernelSplitBlockReason;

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

    /// <summary>What <see cref="GatewayFor"/> needs of an app session: its port slots and the SNAT source they ride on — the session's
    /// overlay IP as the <see cref="FlowKey"/> big-endian <see cref="uint"/>.</summary>
    private sealed record AppFlowSource(AppGatewaySlots Slots, uint Source);

    // Test seams (house style, cf. ExecutablePathProvider): production runs NetConfig and watches the real cgroup2 tree; tests record the steps and aim the watcher at a temp dir.
    internal ILinuxRoutingOps Routing { get; set; } = NetConfigRoutingOps.Instance;
    internal Func<Func<AppRoutes>, AppGatewaySlots, bool, LinuxAppScopeWatcher> AppScopeWatcherFactory { get; set; } = (routes, slots, ipv6) => new LinuxAppScopeWatcher(routes, slots, ipv6: ipv6);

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
            _appFlow = new AppFlowSource(new AppGatewaySlots(), Ipv4Cidr.ToUInt32(r.OverlayIp)); // empty slots: no opinion until the watcher's first tick assigns them
        }

        AppLog.Info(AppModeOnMessage(appRoutes));
        return true;
    }

    /// <summary>App mode on top of the base just installed: the marking chains and SNAT slots, the LAN bypass + tunnel-app rule and
    /// the "this device" rule — all before any scope is marked, so no marked connection ever meets a missing
    /// rule — then the scope watcher. The IPv6 half (the <see cref="NetConfig.AppV6Chain"/> setup and the watcher's
    /// <c>ip6tables-restore</c>) is decided once per session by the leak guard's own ip6tables probe (#451): a host
    /// without a usable ip6tables runs app mode without it, with one warning — the posture the guard takes on such a
    /// host, instead of the old failure that tore the full tunnel down.</summary>
    private void StartAppMode(TunnelRouting r)
    {
        var ipv6 = Routing.Ip6TablesAvailable();
        if (!ipv6)
        {
            AppLog.Warn("app groups: ip6tables is unavailable — the tunnel apps' IPv6 is not rejected this session (on a host with IPv6 connectivity it leaves outside the tunnel)");
        }

        Routing.SetupAppMode(r.Interface, r.OverlayIp!, ipv6); // BeginAppSession refused a null overlay IP
        Routing.InstallAppTunnelDefault(r.LocalSubnets);
        Routing.InstallAppLocalRule(); // whatever the routes say right now: a group may turn to "this device" mid-session
        StartAppScopeWatcher(ipv6);
    }

    /// <summary>Start the scope watcher on the live provider and this session's slots (app-group edits apply at its next safety
    /// rescan, at most 5 s later). Its first scan + apply runs synchronously, so already running app-group apps are tagged before the
    /// setup returns. <paramref name="ipv6"/> is the session's ip6tables answer (#451): false → the watcher rewrites the
    /// IPv4 chain only.</summary>
    private void StartAppScopeWatcher(bool ipv6)
    {
        var watcher = AppScopeWatcherFactory(SafeAppRoutes, _appFlow!.Slots, ipv6); // BeginAppSession set it
        lock (_appGate) { _appWatcher = watcher; }
        watcher.Start();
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
        }

        if (!wasAppMode)
        {
            return;
        }

        try { watcher?.Dispose(); } catch (Exception ex) { AppLog.Warn($"app scope watcher: stop failed: {ex.Message}"); } // Stop never throws by contract — belt and braces on a teardown path
        try { Routing.TeardownAppMode(); } catch (Exception ex) { AppLog.Warn($"app-mode teardown failed: {ex.Message} (cleanup-routing removes the leftovers)"); }
    }

    public void CleanupRouting() { NetConfig.CleanupRouting(); LocalExitRouter.CleanupLeftovers(this); DohProviderRoutes.CleanupLeftovers(this); DirectEndpointRoutes.CleanupLeftovers(this); } // per-destination routes a killed run left behind (plan local-exit-node) + dns-forwarding provider routes (plan client-dns-modes). Spec #319: the IDNETGUARD chains are NOT drained here — every automatic drain (ExecStopPost, service start) runs through this call, and a standing block belongs to the connect desire; the manual cleanup-routing lifts the guard via CleanupLeakGuardDebris (the ILeakGuard.Remove below). Spec #373: the IDNETCARVE carve-out chains ARE drained here (NetConfig.CleanupRoutingCommands, both families) — the per-destination allows are session-scoped like the routes, under both --keep-leak-guard and a manual cleanup.

    // ---- leak guard (plan leak-guard-desktop): the IDNETGUARD filter chain (v4+v6). Install throws with the failing
    // iptables command; Remove is the manual guard drain (CleanupRouting never touches it, #319); GuardInstalled is the cheap jump probe.
    public void Install(GuardPolicy policy) => LeakGuard.Install(policy);
    public void Refresh(GuardPolicy policy) => LeakGuard.Install(policy); // the atomic rotation (#246): candidate chain refilled off-jump, jump swapped in place — never a fail-open window
    public bool Remove() { LeakGuard.Remove(); return true; } // spec #349: mechanics untouched — the doctor's chain+jump+deny probe stays the truth (the spec's exclusion); the drain itself remains best effort
    public bool GuardInstalled => LeakGuard.IsInstalled();

    /// <inheritdoc />
    public bool RoutingLeftoversPresent() => RoutingLeftoversPresent(includeLeakGuard: true);

    /// <inheritdoc />
    public bool RoutingLeftoversPresent(bool includeLeakGuard = true) =>
        // `cleanup-routing` verification (plan silent-state-traps task 04): re-read the read-only kernel state the best-effort
        // teardown just tried to drain — the ip-rule slots 96–100 and idnet's named chains. A failing/absent probe (no
        // ip6tables, no permission to read the ruleset) reads as clean: this only ever upgrades a claimed success into an
        // honest failure, never the other way. #319: a --keep-leak-guard run leaves the guard chains on purpose —
        // includeLeakGuard = false drops them (and the rotation slots' substring twins) from the marker set.
        NetConfig.RoutingLeftoversPresent(TryCapture("ip", "rule show"),
            [TryCapture("iptables", "-t nat -S"), TryCapture("iptables", "-t mangle -S"), TryCapture("ip6tables", "-S")], includeLeakGuard);

    /// <summary>Spec #337: the reset drains kernel routing/firewall state, so it needs root — the same privilege every
    /// install here needs. Running as the service or with sudo is the remedy; otherwise the web action must say so
    /// instead of offering a teardown the kernel will refuse.</summary>
    public string? NetworkResetUnavailableReason =>
        (IsRootProbe?.Invoke() ?? Environment.IsPrivilegedProcess)
            ? null
            : "network settings reset needs root — run the client as its service or with sudo";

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
    /// <remarks>Plan leak-guard-desktop; #246: the OUTPUT jump lives on either rotation name, so the probe first reads
    /// <c>-S OUTPUT</c>, resolves the chain the jump actually targets (<see cref="LeakGuard.LiveChain"/>; unresolved =
    /// the primary name, whose absence is today's honest "not loaded" answer) and dumps THAT chain through the same
    /// read-only <see cref="TryCapture"/> plumbing. An absent chain is a normal answer, not an error. Spec #373: the
    /// carve-out chains are read too and counted as DYNAMIC entries on the detail — they are the router's, never
    /// compared against the policy, so a live carve-out never reads as a stale allow-list.</remarks>
    public LeakGuardObserved? LeakGuardProbe(GuardPolicy? expected)
    {
        var output = TryCapture("iptables", "-S OUTPUT");
        var live = LeakGuard.LiveChain(output) ?? LeakGuard.Chain;
        var chain = TryCapture("iptables", $"-S {live}");
        var (installed, allowListMatches, detail) = LinuxProbe.AssessGuard(chain, output ?? "", expected, live);
        var carveEntries = LinuxProbe.CountCarveEntries(TryCapture("iptables", $"-S {LeakGuard.CarveChain}"))
            + LinuxProbe.CountCarveEntries(TryCapture("ip6tables", $"-S {LeakGuard.CarveChainV6}"));
        if (carveEntries > 0)
        {
            detail += $"; {carveEntries} carve-out entries (dynamic, #373)";
        }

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
        // #246: the guard's live chain is whichever rotation name the filter OUTPUT jump targets — the #147 twin must
        // be read off THAT chain, or a guard that rotated to the slot would answer the nat check from the retired one.
        var guardOutput = TryCapture("iptables", "-S OUTPUT");
        var guard = TryCapture("iptables", $"-S {LeakGuard.LiveChain(guardOutput) ?? LeakGuard.Chain}");
        var (chainPresent, pointsAtResolver, toPort, guardAllows, detail) = LinuxProbe.AssessDnsRedirect(chain, output, guard, resolverPort);
        return new DnsRedirectObserved(chainPresent, pointsAtResolver, toPort, guardAllows, detail);
    }

    /// <summary>Where <see cref="ExitNatProbe"/> reads the kernel's forwarding switch (test seam, house style cf.
    /// <see cref="CgroupControllersPath"/>): production keeps the procfs path.</summary>
    internal string IpForwardPath { get; set; } = "/proc/sys/net/ipv4/ip_forward";

    /// <inheritdoc />
    /// <remarks>Plan #181: the three facts <see cref="ExitNode.SetupNat"/> owns are READ, never touched — <c>ip_forward</c>
    /// straight from procfs, the chains via the same read-only <see cref="Capture"/> plumbing whose failure message quotes
    /// the failed command + stderr, so an absent chain's reason rides the doctor's Warn verbatim. Parsing is pure
    /// (<see cref="LinuxProbe.AssessExitNat"/>), unit-tested off-host.</remarks>
    public ExitNatObserved? ExitNatProbe()
    {
        string? forward = null;
        try { forward = File.ReadAllText(IpForwardPath); } catch { forward = null; } // unreadable = unknown, Assess phrases it
        var (natOut, natReason) = TryProbe("iptables", $"-t nat -S {LinuxProbe.ExitNatChain}");
        var (fwdOut, fwdReason) = TryProbe("iptables", $"-S {LinuxProbe.ExitFwdChain}");
        var (forwardOn, natPresent, fwdPresent, detail) = LinuxProbe.AssessExitNat(forward, natOut, natReason, fwdOut, fwdReason);
        return new ExitNatObserved(forwardOn, natPresent, fwdPresent, detail);
    }

    /// <summary>Read-only command capture keeping the FAILURE side too: (stdout, null) on success, (null, reason) where
    /// <see cref="Capture"/> threw — its message already quotes the failed command and stderr.</summary>
    private static (string? Out, string? Reason) TryProbe(string fileName, string arguments)
    {
        try { return (Capture(fileName, arguments), null); }
        catch (Exception ex) { return (null, ex.Message); }
    }

    /// <summary>Shared bounded runner for the static spawn helpers (#245) — the instance's <see cref="Runner"/> seam
    /// covers the service-manager calls; these doctor/self-update helpers have no seam and go straight to production.</summary>
    private static readonly ProcessRunner CommandRunner = new();

    /// <summary>#245: the read-only doctor probes and the `systemctl is-active` probe run seconds-scale — the same
    /// bound as the iptables/ip commands task 02 bounded in Core — so a wedged xtables-lock holder cannot park a
    /// doctor refresh or a self-update restart.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Run a read-only command and hand back its stdout; throws with stderr on a nonzero exit (cf. RunTool below —
    /// same failure shape, but capturing output instead of discarding it). A #245 timeout arrives as
    /// <see cref="ProcessTimeoutException"/> naming the hung command and its bound — <see cref="TryCapture"/>/<see cref="TryProbe"/>
    /// read it as a failed probe, exactly like a nonzero exit.</summary>
    private static string Capture(string fileName, string arguments)
    {
        var result = CommandRunner.Run(fileName, ProcessRunner.SplitArguments(arguments), ProbeTimeout);
        if (result.ExitCode != 0)
        {
            throw new Exception($"`{fileName} {arguments}` failed: {result.StandardError.Trim()}");
        }

        return result.StandardOutput;
    }

    // ---- self-update install + restart (plan client-auto-update) --------------------------------------------------

    /// <summary>The systemd unit that manages this binary: `<basename>.service` — the product installer registers the desktop role exactly so by default; a custom `--unit NAME` simply fails the is-active check and takes the re-exec branch instead.</summary>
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
            return Task.FromResult<string?>("cannot determine this process's executable path — install the update manually from the latest release at https://github.com/idchrono/id-network/releases/latest");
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
            // #245 bounded: a hung systemctl must read as "not active" (→ re-exec branch), never as a stalled self-update install
            return CommandRunner.Run("systemctl", ["is-active", "--quiet", unit], ProbeTimeout).ExitCode == 0;
        }
        catch { return false; } // no systemctl at all (container, non-systemd distro) → re-exec branch
    }

    private string? RunRestartPlan(SelfRestart plan) // production path — tests replace RestartRunner so nothing here ever runs in CI
    {
        if (!plan.ViaService)
        {
            try
            {
                using var spawned = Process.Start(SelfInstall.ReexecStartInfo(plan))!; // not waited on: it must outlive us, and disposing the handle does not terminate the child — the start info carries the hand-over (our PID in IDNET_REEXEC_PARENT_PID), so the child waits for our exit before it binds the channel (issue #417)
            }
            catch (Exception ex) { return $"installed, but could not start the new binary ({plan.Executable}): {ex.Message} — start it manually"; }

            SelfInstall.RaiseSigterm(); // our own SIGTERM handler does the graceful teardown + exit (ClientHost); the spawned child is a separate process and keeps running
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

    // ---- service install / uninstall (spec #215) --------------------------------------------------------------

    /// <summary>The canonical installed name — the product installs every Linux client under exactly this name, so the
    /// self-update's derived unit name (<see cref="ServiceUnitFor"/>) keeps matching.</summary>
    internal const string InstalledBinaryName = "idnet-client-linux";

    /// <summary>Where the unit file goes (a temp dir in tests).</summary>
    internal string UnitDirectory => UnitDirectoryOverride ?? "/etc/systemd/system";

    /// <summary>The modules-load drop-in that loads <c>tun</c> at boot (a temp path in tests).</summary>
    internal string ModulesLoadPath => ModulesLoadPathOverride ?? "/etc/modules-load.d/idnet.conf";

    /// <summary>The client's OWN <c>/etc/idnet-client</c> directory — where an operator pins the web token in <c>web.env</c>
    /// (purged by <c>uninstall-service --purge-data</c>). #321 item 13: never the shared <c>/etc/idnet</c> — that is the
    /// server's admin-token directory, so a host running both would hand the client the server's token and a client purge
    /// would wipe the server's pinned token.</summary>
    internal string ClientEtcDirectory => ClientEtcDirectoryOverride ?? DefaultClientEtcDirectory;

    internal const string DefaultClientEtcDirectory = "/etc/idnet-client";

    /// <summary>The unit's optional <c>EnvironmentFile</c> (rendered with <c>-</c>: absent = nothing read, and the client
    /// falls back to its generated <c>&lt;config dir&gt;/web-token</c>). Spelled with <c>/</c> in production even on a test host.</summary>
    internal string ClientWebEnvFile => ClientEtcDirectoryOverride is { } dir ? Path.Combine(dir, "web.env") : DefaultClientEtcDirectory + "/web.env";

    /// <summary>The sysctl drop-in that makes the exit-gateway role survive a reboot (<c>--exit-node</c>), exactly what
    /// the retired shell installer wrote (a temp path in tests).</summary>
    internal string SysctlDropInPath => SysctlDropInPathOverride ?? "/etc/sysctl.d/90-idnet.conf";

    internal string? UnitDirectoryOverride { get; set; }
    internal string? ModulesLoadPathOverride { get; set; }
    internal string? SysctlDropInPathOverride { get; set; }
    internal string? ClientEtcDirectoryOverride { get; set; }

    /// <summary>The client's per-machine state directory (<see cref="ConfigPaths.Directory"/>) — a seam because tests must
    /// never delete a developer's real <c>~/.config/idnet</c>.</summary>
    internal Func<string>? StateDirectoryProvider { get; set; }

    /// <summary>Whether this process runs as root (production: <see cref="Environment.IsPrivilegedProcess"/>).</summary>
    internal Func<bool>? IsRootProbe { get; set; }

    /// <summary>This binary's build stamp — <see cref="AppVersion.Current"/> in production; a pinned value in tests (the
    /// test host's entry assembly carries no release stamp, so the version comparison matrix needs a seam).</summary>
    internal Func<string>? CurrentVersionProvider { get; set; }

    /// <summary>The runner behind every service-manager/helper call — tests record instead of executing.</summary>
    internal IProcessRunner? ServiceRunner { get; set; }

    /// <summary>The uninstall's best-effort host-state drain (#319): production <see cref="DrainUninstallRouting"/>
    /// (routing/DNS half, then the leak-guard lift — never throws); tests record the call instead of touching the
    /// machine's routing and firewall state (cf. the Windows installer's <c>RoutingDrain</c> seam).</summary>
    internal Action? RoutingDrain { get; set; }

    /// <summary>The production <see cref="RoutingDrain"/> body: <see cref="CleanupRouting"/> drains the routing/DNS
    /// state first, then the guard goes — uninstall ends the connect desire, so the standing block leaves with the
    /// service, exactly like the manual <c>cleanup-routing</c> remedy (#319).</summary>
    private void DrainUninstallRouting()
    {
        CleanupRouting();
        Remove(); // ILeakGuard.Remove → LeakGuard.Remove(): best effort by contract, never throws
    }

    private IProcessRunner Runner => ServiceRunner ??= new ProcessRunner();

    private string StateDirectory => (StateDirectoryProvider ?? (() => ConfigPaths.Directory))();

    private string CurrentVersion => (CurrentVersionProvider ?? (() => AppVersion.Current))();

    private static string NormalizeUnit(string? unitOverride, string installedPath)
    {
        if (string.IsNullOrWhiteSpace(unitOverride))
        {
            return ServiceUnitFor(installedPath); // <basename>.service — what self-update restarts
        }

        return unitOverride.EndsWith(".service", StringComparison.Ordinal) ? unitOverride : unitOverride + ".service";
    }

    /// <inheritdoc />
    public async Task<ServiceInstallResult> InstallServiceAsync(ServiceInstallOptions o, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var prefix = string.IsNullOrWhiteSpace(o.Prefix) ? "/usr/local/bin" : o.Prefix!;
        var target = Path.Combine(prefix, InstalledBinaryName);
        var unitFile = NormalizeUnit(o.UnitOverride, target);
        var unitPath = Path.Combine(UnitDirectory, unitFile);
        var unitName = Path.GetFileNameWithoutExtension(unitFile);
        var serviceArgs = ServiceInstallArgs.Build(o);
        var descriptor = new ServiceDescriptor
        {
            Name = unitName,
            Description = "idnet desktop client (local web UI + mesh tunnel)",
            ExecPath = target,
            ExecArgs = serviceArgs,
            User = "root",
            Group = "root",
            EnvironmentFile = ClientWebEnvFile, // #321 item 13: the client's own file, never the server's /etc/idnet/web.env
            KillSignal = "SIGINT",
            TimeoutStopSec = 30, // #379: over the client's own TeardownGrace (20 s, ClientHost) — the incident's restart was SIGKILLed at 10 s before the bounded-exit path could run, losing the last log lines (DetachStore never ran); 30 = grace + margin for FinalFlush/Dispose/DetachStore
            ExecStopPost = SystemdUnit.QuoteArgument(target) + " cleanup-routing --keep-leak-guard", // #319: quoted like ExecStart, and the stop hook keeps the leak guard — a restart must not fail-open
        };
        var unitText = SystemdUnit.Render(descriptor);
        var source = ExecutablePathProvider?.Invoke() ?? SelfInstall.CurrentExecutablePath();
        if (source is null || !File.Exists(source))
        {
            return ServiceInstallResult.Fail("cannot determine this process's executable path — download the client again from the latest release at https://github.com/idchrono/id-network/releases/latest");
        }

        if (o.DryRun)
        {
            var plan = new List<string>
            {
                $"+ install -m 0755 '{source}' '{target}'",
                $"+ write {unitPath}:",
            };
            plan.AddRange(unitText.TrimEnd('\n').Split('\n').Select(l => "    " + l));
            plan.Add($"+ write {ModulesLoadPath} -> tun");
            if (o.ExitNode)
            {
                plan.Add($"+ write {SysctlDropInPath} -> net.ipv4.ip_forward=1 && sysctl -w net.ipv4.ip_forward=1");
            }

            plan.Add($"+ systemctl daemon-reload && systemctl enable --now {unitFile}");
            // #304: re-running install-service against a unit that is already installed but down — the plan names the
            // ensure-start step it would take. Read-only probe: an absent unit reads as "nothing to ensure".
            if (File.Exists(unitPath) && !IsActive(unitFile))
            {
                plan.Add($"+ ensure {unitFile} is running: systemctl start {unitFile}");
            }

            return ServiceInstallResult.Success([.. plan]);
        }

        if (!(IsRootProbe?.Invoke() ?? Environment.IsPrivilegedProcess))
        {
            return ServiceInstallResult.Fail("must run as root (use sudo), or --dry-run to preview.");
        }

        var lines = new List<string>();
        try
        {
            if (File.Exists(unitPath))
            {
                // Existing service: UPDATE IN PLACE. The unit is never rewritten — a hand-pinned --web/--exit-node/--config
                // must survive (spec #215), and the version guard keeps a stale downloaded binary from downgrading a host.
                var installed = ReadInstalledVersion(target);
                var comparison = installed is null ? 1 : AppVersion.Compare(CurrentVersion, installed);
                if (installed is not null && comparison < 0 && !o.Force)
                {
                    return ServiceInstallResult.Fail($"refusing to downgrade: the installed client is v{installed}, this binary is v{CurrentVersion} — pass --force to reinstall");
                }

                if (installed is not null && comparison == 0 && !o.Force)
                {
                    // #304: "already up to date" only means the binary matches — a downed unit must be started and verified,
                    // never reported as if the install were a no-op success while the service sits stopped. The decision is
                    // ONE probe (the house pattern, cf. the dry run's IsActive); only the start that follows is verified bounded.
                    if (IsActive(unitFile))
                    {
                        return ServiceInstallResult.Success(
                            $"already up to date (v{installed}) — service is running",
                            $"unit: sudo systemctl status {unitFile}");
                    }

                    var ensureStart = RunServiceTool("systemctl", ["start", unitFile], timeout: ProcessRunner.ServiceLifecycleTimeout);
                    if (ensureStart is not null)
                    {
                        return ServiceInstallResult.Fail($"{ensureStart} — the service is not running, start it manually: systemctl start {unitFile}");
                    }

                    if (!await WaitActive(unitFile))
                    {
                        return ServiceInstallResult.Fail($"the service did not become active — start it manually: systemctl start {unitFile}");
                    }

                    return ServiceInstallResult.Success(
                        $"already up to date (v{installed}) — service was not running; started it",
                        $"unit: sudo systemctl status {unitFile}");
                }

                lines.Add($"stopping {unitFile}");
                var stopError = RunServiceTool("systemctl", ["stop", unitFile], bestEffort: true, timeout: ProcessRunner.ServiceLifecycleTimeout);
                if (stopError is not null)
                {
                    lines.Add($"note: {stopError} — continuing"); // a stopped service is the normal case, not an error
                }

                var replaceError = SelfInstall.ReplaceExecutable(source, target);
                if (replaceError is not null)
                {
                    var restartAfterFailure = RunServiceTool("systemctl", ["start", unitFile], bestEffort: true, timeout: ProcessRunner.ServiceLifecycleTimeout);
                    var suffix = restartAfterFailure is null
                        ? "the previous binary was kept and the service was restarted."
                        : $"the service could not be restarted — run 'systemctl start {unitFile}'.";
                    return ServiceInstallResult.Fail($"{replaceError} — {suffix}");
                }

                var startError = RunServiceTool("systemctl", ["start", unitFile], timeout: ProcessRunner.ServiceLifecycleTimeout);
                if (startError is not null)
                {
                    return ServiceInstallResult.Fail(startError);
                }

                // #304: the "restarted" line is only true once the unit is actually up — a start that systemd accepts but
                // the process then crashes out of must fail, carrying the manual start command.
                if (!await WaitActive(unitFile))
                {
                    return ServiceInstallResult.Fail($"the service did not become active after the update — start it manually: systemctl start {unitFile}");
                }

                var exitError = EnsureExitNodePersistence(o.ExitNode);
                if (exitError is not null)
                {
                    lines.Add($"note: {exitError}"); // the update itself succeeded; forwarding may not survive a reboot
                }

                lines.Add($"updated to v{CurrentVersion} and restarted {unitFile}.");
                return ServiceInstallResult.Success([.. lines]);
            }

            // First install.
            ServiceFiles.CopyExecutable(source, target);
            ServiceFiles.EnsureDirectory(UnitDirectory);
            ServiceFiles.WriteSecretFile(unitPath, unitText); // #277: born 0600 — the unit can carry the one-time --config join token until the first import scrubs it
            EnsureTunModuleLoads();
            var exitPersistError = EnsureExitNodePersistence(o.ExitNode);
            if (exitPersistError is not null)
            {
                return ServiceInstallResult.Fail(exitPersistError);
            }

            var reloadError = RunServiceTool("systemctl", ["daemon-reload"]);
            if (reloadError is not null)
            {
                return ServiceInstallResult.Fail(reloadError);
            }

            var enableError = RunServiceTool("systemctl", ["enable", "--now", unitFile]);
            if (enableError is not null)
            {
                return ServiceInstallResult.Fail(enableError);
            }

            // #304: "installed … and started" is only honest once the unit is up — verify before the success line.
            if (!await WaitActive(unitFile))
            {
                return ServiceInstallResult.Fail($"the service did not become active after install — start it manually: systemctl start {unitFile}");
            }

            lines.Add($"installed {target} and started {unitFile} as root.");
            lines.AddRange(NextSteps(unitFile, o.WebPort));
            return ServiceInstallResult.Success([.. lines]);
        }
        catch (Exception ex)
        {
            return ServiceInstallResult.Fail($"install failed: {ex.Message}");
        }
    }

    /// <summary>The pause between active polls — a completed task in tests (the production default is 200 ms), mirroring
    /// the server installer's <c>WaitPause</c>.</summary>
    internal Func<Task>? WaitPause { get; set; }

    private static Task StaticWaitPause() => Task.Delay(200);

    /// <summary>How many times the install path re-probes before giving up — the server installer's bound.</summary>
    private const int ActiveProbeAttempts = 10;

    /// <summary>Waits (bounded) until systemd reports the unit active — the install-path twin of the server's
    /// <c>WaitActive</c> (#304). Returns whether the unit got active within the bound. A REAL probe through the
    /// service runner: <c>is-active --quiet</c> exits 0 only when the unit is up, so a nonzero exit or a failed spawn
    /// reads "not active" — never the silent pass a best-effort <see cref="RunServiceTool"/> (null on failure) would give.
    /// The first poll is immediate, so an already-running unit costs one probe.</summary>
    private async Task<bool> WaitActive(string unitFile)
    {
        for (var attempt = 0; attempt < ActiveProbeAttempts; attempt++)
        {
            if (IsActive(unitFile))
            {
                return true;
            }

            await (WaitPause ?? StaticWaitPause)();
        }

        return false;
    }

    /// <summary>One <c>systemctl is-active --quiet {unit}</c> check through the service runner (tests record it): true
    /// only on exit 0. No systemctl at all (container, non-systemd host) reads "not active", so the install only ever
    /// upgrades toward an honest failure, never a false success line.</summary>
    private bool IsActive(string unitFile)
    {
        try
        {
            return Runner.Run("systemctl", ["is-active", "--quiet", unitFile], ProbeTimeout).ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public Task<ServiceInstallResult> UninstallServiceAsync(ServiceUninstallOptions o, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var prefix = string.IsNullOrWhiteSpace(o.Prefix) ? "/usr/local/bin" : o.Prefix!;
        var target = Path.Combine(prefix, InstalledBinaryName);
        var unitFile = NormalizeUnit(o.UnitOverride, target);
        var unitPath = Path.Combine(UnitDirectory, unitFile);

        if (o.DryRun)
        {
            var plan = new List<string>
            {
                $"+ systemctl disable --now {unitFile}",
                "+ cleanup-routing + leak-guard chain removal (drain the routing/DNS host state this service owns, then lift the standing block — #319)",
                $"+ rm -f {unitPath}",
                $"+ systemctl daemon-reload",
                $"+ rm -f {SysctlDropInPath} + sysctl -w net.ipv4.ip_forward=0 (exit-role drop-in, when present)",
                "+ iptables: delete the IDNET/IDFWD jump rules, flush + delete both chains (exit-node NAT teardown)",
                $"+ rm -f {target}",
                o.PurgeData ? $"+ rm -rf {ClientEtcDirectory} {StateDirectory}" : $"+ keep {StateDirectory} (pass --purge-data to delete it)",
            };
            return Task.FromResult(ServiceInstallResult.Success([.. plan]));
        }

        if (!(IsRootProbe?.Invoke() ?? Environment.IsPrivilegedProcess))
        {
            return Task.FromResult(ServiceInstallResult.Fail("must run as root (use sudo), or --dry-run to preview."));
        }

        var lines = new List<string>();
        try
        {
            RunServiceTool("systemctl", ["disable", "--now", unitFile], bestEffort: true);
            // #319: the service is down — drain the routing/DNS state it owns and lift the guard's block with the
            // service before anything is deleted. Best effort by contract (the seam's production body never throws):
            // uninstall must not leave the host blocked or routed through a gone binary.
            (RoutingDrain ?? DrainUninstallRouting)();
            lines.Add("drained the routing/DNS state and removed the leak guard (cleanup-routing + guard chains).");
            if (File.Exists(unitPath))
            {
                File.Delete(unitPath);
            }

            RunServiceTool("systemctl", ["daemon-reload"], bestEffort: true);
            TryDelete(ModulesLoadPath);
            if (File.Exists(SysctlDropInPath))
            {
                // #247: the exit role's persistence must not outlive the product — an ip_forward=1 that survives every
                // uninstall is a host policy nobody can trace. The drop-in's presence is the ownership proof: we revert
                // the sysctl we set even when another app turned forwarding on too (accepted in the spec's Risks; the
                // host falls back to the distro default on the next boot).
                TryDelete(SysctlDropInPath);
                RunServiceTool("sysctl", ["-w", "net.ipv4.ip_forward=0"], bestEffort: true);
                lines.Add($"removed {SysctlDropInPath} and reverted net.ipv4.ip_forward.");
            }

            TeardownExitNodeNat(); // #247: best effort, never throws — deletes the IDNET/IDFWD jump rules + chains when present (a plain-role host holds nothing; idempotent)
            lines.Add("removed the exit-node NAT state (IDNET/IDFWD chains) when present.");
            if (File.Exists(target))
            {
                File.Delete(target);
            }

            lines.Add($"removed {unitFile} and {target}.");
            if (o.PurgeData)
            {
                TryDeleteDirectory(ClientEtcDirectory); // only the client's own files — the server's /etc/idnet stays (#321 item 13)
                TryDeleteDirectory(StateDirectory);
                lines.Add($"purged {ClientEtcDirectory} and {StateDirectory}.");
            }
            else
            {
                lines.Add($"kept {StateDirectory} — pass --purge-data to delete it.");
            }

            return Task.FromResult(ServiceInstallResult.Success([.. lines]));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ServiceInstallResult.Fail($"uninstall failed: {ex.Message}"));
        }
    }

    /// <summary>Reads the installed binary's version through <c>--version</c> (the same line the CLI prints); null when the
    /// binary is absent or refuses — treat that as "unknown, install it".</summary>
    private string? ReadInstalledVersion(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var result = Runner.Run(path, ["--version"]);
            if (result.ExitCode != 0)
            {
                return null;
            }

            var token = result.StandardOutput.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            return token is { Length: > 1 } && token[0] == 'v' ? token[1..] : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Persists IPv4 forwarding for the exit-gateway role (<c>--exit-node</c>) the way the retired installer
    /// did: the sysctl drop-in survives reboots even before the service starts; the runtime value is applied best effort.
    /// A no-op for the normal client role.</summary>
    private string? EnsureExitNodePersistence(bool exitNode)
    {
        if (!exitNode)
        {
            return null;
        }

        try
        {
            var dir = Path.GetDirectoryName(SysctlDropInPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(SysctlDropInPath, "net.ipv4.ip_forward=1\n");
        }
        catch (Exception ex)
        {
            return $"could not persist ip forwarding in {SysctlDropInPath}: {ex.Message}";
        }

        RunServiceTool("sysctl", ["-w", "net.ipv4.ip_forward=1"], bestEffort: true);
        return null;
    }

    private void EnsureTunModuleLoads()
    {
        var dir = Path.GetDirectoryName(ModulesLoadPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(ModulesLoadPath, "tun\n");
    }

    private IReadOnlyList<string> NextSteps(string unitFile, int? webPort) =>
    [
        $"status : sudo systemctl status {unitFile}",
        $"logs   : sudo journalctl -u {unitFile} -f",
        $"stop   : sudo systemctl stop {unitFile}",
        "remove : sudo idnet-client-linux uninstall-service",
        webPort is { } port
            ? $"web ui : open http://127.0.0.1:{port}/ — the token is in {Path.Combine(StateDirectory, "web-token")} (upload it as ?token=)"
            : "web ui : disabled (--web off)",
        $"token  : to pin your own, put IDNET_WEB_TOKEN=... in {ClientWebEnvFile} (0600) and restart {unitFile}",
    ];

    /// <inheritdoc />
    public void ScrubBootstrapArgs()
    {
        try
        {
            var executable = ExecutablePathProvider?.Invoke() ?? SelfInstall.CurrentExecutablePath();
            if (executable is null)
            {
                return;
            }

            var self = Path.GetFullPath(executable);
            var unitDir = UnitDirectory;
            if (!Directory.Exists(unitDir))
            {
                return;
            }

            var rewrote = false;
            foreach (var unitPath in Directory.EnumerateFiles(unitDir, "*.service"))
            {
                string unitText;
                try
                {
                    unitText = File.ReadAllText(unitPath);
                }
                catch
                {
                    continue; // unreadable (or just deleted) — not a unit of this binary as far as we can see
                }

                if (!UnitRunsExecutable(unitText, self) || StripConfigArg(unitText) is not { } scrubbed)
                {
                    continue; // not this binary's unit — a custom --unit name counts too (#277) — or no --config: no churn
                }

                ServiceFiles.WriteSecretFile(unitPath, scrubbed);
                rewrote = true;
            }

            if (rewrote)
            {
                RunServiceTool("systemctl", ["daemon-reload"], bestEffort: true); // the rewrite changes a file systemd caches — re-read it now (#277)
            }
        }
        catch
        {
            // best-effort defence in depth (#277): the token is one-time with a 10-min TTL and the unit is already
            // 0600 root — a failed scrub is never a service-start failure.
        }
    }

    /// <inheritdoc />
    /// <remarks>#319: the running service migrates its OWN unit — every <c>*.service</c> under <see cref="UnitDirectory"/>
    /// that <c>ExecStart</c>s this binary (discovered by what it RUNS, like the #277 scrub) and still carries the legacy
    /// un-migrated <c>ExecStopPost=&lt;self&gt; cleanup-routing</c> line gets only that line rewritten, via the pure
    /// <see cref="SystemdUnit.MigrateExecStopPost"/> — everything else byte-identical, mode 0600 kept
    /// (<see cref="ServiceFiles.WriteSecretFile"/>), then ONE best-effort <c>daemon-reload</c> so systemd re-reads the
    /// file it caches (the #277 precedent). A second start rewrites nothing; units of other binaries are never touched.</remarks>
    public void ConvergeServiceArtifacts()
    {
        try
        {
            var executable = ExecutablePathProvider?.Invoke() ?? SelfInstall.CurrentExecutablePath();
            if (executable is null)
            {
                return;
            }

            var self = Path.GetFullPath(executable);
            var unitDir = UnitDirectory;
            if (!Directory.Exists(unitDir))
            {
                return; // no unit dir at all — nothing installed here to converge
            }

            var rewrote = false;
            foreach (var unitPath in Directory.EnumerateFiles(unitDir, "*.service"))
            {
                string unitText;
                try
                {
                    unitText = File.ReadAllText(unitPath);
                }
                catch
                {
                    continue; // unreadable (or just deleted) — not a unit of this binary as far as we can see
                }

                if (!UnitRunsExecutable(unitText, self) || SystemdUnit.MigrateExecStopPost(unitText, self) is not { } migrated)
                {
                    continue; // foreign binary, already migrated, or a hand-edited stop hook — #319 leaves those alone
                }

                ServiceFiles.WriteSecretFile(unitPath, migrated); // the rewrite stays 0600 — the unit may still carry a join token (#277)
                rewrote = true;
            }

            if (rewrote)
            {
                RunServiceTool("systemctl", ["daemon-reload"], bestEffort: true); // the rewrite changes a file systemd caches — re-read it now (#277)
            }
        }
        catch
        {
            // best-effort convergence (#319): a failed migration must never fail the service start — the unit keeps
            // working with its old ExecStopPost line until a later start (or an install) converges it.
        }
    }

    /// <summary>Drops <c>--config</c> and its value from the unit's <c>ExecStart=</c> line(s), keeping every surviving
    /// token byte-identical (the renderer emits single-space-joined tokens it quoted per
    /// <see cref="IdNet.Core.Install.SystemdUnit"/>, so a bare <c>--config</c> only ever appears as a bare token).
    /// Null when no <c>ExecStart=</c> carried it.</summary>
    internal static string? StripConfigArg(string unitText)
    {
        var lines = unitText.Split('\n');
        var changed = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("ExecStart=", StringComparison.Ordinal) && StripConfigFromExecValue(lines[i]) is { } line)
            {
                lines[i] = line;
                changed = true;
            }
        }

        return changed ? string.Join('\n', lines) : null;
    }

    private static string? StripConfigFromExecValue(string line)
    {
        var tokens = SystemdUnit.SplitExecTokens(line["ExecStart=".Length..]);
        var index = tokens.IndexOf("--config");
        if (index < 0)
        {
            return null;
        }

        tokens.RemoveAt(index); // flag and value leave the unit together (#277)
        if (index < tokens.Count)
        {
            tokens.RemoveAt(index);
        }

        return "ExecStart=" + string.Join(' ', tokens);
    }

    /// <summary>True when an <c>ExecStart=</c> of the unit runs <paramref name="executable"/>: the first token is
    /// un-quoted (the renderer quotes per <see cref="SystemdUnit"/>) and full-path-compared ordinal — the scrub
    /// discovers units by what they RUN, so a custom <c>--unit NAME</c> is found as well as the canonical name (#277).</summary>
    private static bool UnitRunsExecutable(string unitText, string executable)
    {
        foreach (var line in unitText.Split('\n'))
        {
            if (!line.StartsWith("ExecStart=", StringComparison.Ordinal))
            {
                continue;
            }

            var tokens = SystemdUnit.SplitExecTokens(line["ExecStart=".Length..]);
            if (tokens.Count > 0 && string.Equals(Path.GetFullPath(SystemdUnit.UnquoteExecToken(tokens[0])), executable, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Runs one helper and returns null on success or an actionable one-line error (best effort = failures are
    /// reported as notes and never abort the install). <paramref name="timeout"/> bounds the wait explicitly — service
    /// lifecycle stop/start pass <see cref="ProcessRunner.ServiceLifecycleTimeout"/>, everything else keeps the default.</summary>
    private string? RunServiceTool(string fileName, IReadOnlyList<string> args, bool bestEffort = false, TimeSpan? timeout = null)
    {
        try
        {
            var result = timeout is { } bound ? Runner.Run(fileName, args, bound) : Runner.Run(fileName, args);
            if (result.ExitCode == 0)
            {
                return null;
            }

            var detail = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput.Trim() : result.StandardError.Trim();
            return $"{fileName} {string.Join(' ', args)} failed: {detail}";
        }
        catch (Exception ex)
        {
            return bestEffort ? $"{fileName} unavailable ({ex.Message})" : $"{fileName} failed: {ex.Message}";
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // best effort — the uninstall's own install-path deletion is the failure that matters
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // best effort: state may be owned by another user; the printed line still tells the operator what remains
        }
    }

    private static void RunTool(string fileName, string arguments) // throws with stderr when it fails (cf. NetConfig.RunIpc — one helper so both fail the same way); #245: the default bound — a hung systemctl surfaces as ProcessTimeoutException naming command + bound
    {
        var result = CommandRunner.Run(fileName, ProcessRunner.SplitArguments(arguments));
        if (result.ExitCode != 0)
        {
            throw new Exception($"`{fileName} {arguments}` failed: {result.StandardError.Trim()}");
        }
    }
}
