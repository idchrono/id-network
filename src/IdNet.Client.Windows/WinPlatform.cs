using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Updates;
using IdNet.Client.Tunnel;
using IdNet.Core;
using IdNet.Core.Install;
using IdNet.Core.Logging;
using IdNet.Core.Net;
using IdNet.Core.Tun;

namespace IdNet.Client.Windows;

/// <summary>The Windows OS layer of <see cref="IdNet.Client.App.ClientHost"/>. Win32 has no <c>/dev/net/tun</c>, no
/// <c>fwmark</c> and no iptables, so each piece has its own shape:
/// <list type="bullet">
/// <item>TUN — a Wintun adapter (<see cref="WinTun"/>): the pre-signed driver from the WireGuard project installs
///   itself through wintun.dll on first use (no kernel development); an existing "idnet" adapter is reused, so a
///   crash leaves nothing to clean up beyond its routes.</item>
/// <item>Routing — IP Helper API P/Invoke via <see cref="WinNetConfig"/>; full tunnel is the classic
///   <c>0.0.0.0/1 + 128.0.0.0/1</c> split on the Wintun LUID (all of IPv4 without touching the real default route —
///   it wins by prefix length, so no interface-metric manipulation) plus a /32 host escape for the server out the
///   physical gateway and LAN-bypass routes from <c>routing.json</>. Windows has no SO_MARK/fwmark exemption, which
///   is exactly why the escape route exists — hence this platform insists on the resolved server IP.</item>
/// <item>Local exit node (plan desktop-platform-parity) — per-destination /32 forward entries: direct out the physical
///   LUID (next hop = its gateway), into-tunnel on the Wintun LUID (no next hop). The global default-via-tunnel piece is
///   installable/removable at runtime, so TUN-default ↔ LOCAL-default flips work without reconnect — same shape as Linux'
///   ip-rules and macOS' host routes.</item>
/// <item>DNS redirection (per-domain exit routing) — an ADAPTER DNS override (<see cref="WinDnsOverride"/>): while
///   rules are active, EVERY UP adapter that carries a DNS server list gets that list pointed at this host's local
///   resolver (the Windows DNS Client queries all adapters' lists in parallel), with per-adapter snapshot/restore +
///   crash recovery via a state file. No kernel-mode code: reads are documented iphlpapi + registry; the write runs
///   <c>Set-DnsClientServerAddress</c> through an injectable exec seam.</item>
/// <item>Exit node — refused by name: NATting the overlay range needs a WFP callout driver (kernel-mode + signing),
///   deferred to v2, so the shared web UI can say so instead of silently doing nothing.</item>
/// </list>
/// Everything here needs elevation (creating/opening a Wintun adapter, editing routes): run from an administrator
/// terminal or install as a service (<c>install-service</c>, LocalSystem is elevated).</summary>
public sealed class WinPlatform : IClientPlatform, IClientDiagnostics, ILeakGuard
{
    /// <summary>The adapter this process opened/created — routing installs on its LUID, which only the open handle
    /// can authoritatively provide (wireguard-go's approach; .NET 10's managed NetworkInterface exposes no numeric
    /// ifindex to look one up by name).</summary>
    private WinTun? _tun;

    // Per-destination local-exit routing + live mode switches (plan desktop-platform-parity): the session context a switch needs, captured while it is still resolvable.
    private IPAddress? _serverIp;      // whose escape route goes with the global tunnel default (live mode switches)
    private IPAddress? _overlayIpv6;   // spec #639: the node's /128 overlay IPv6 — the v6 /1 split's rows ride the live mode switch too
    private IReadOnlyList<string>? _localSubnets; // LAN bypass CIDRs — a live switch to full tunnel must install them with the /1s
    private WinNetConfig.Egress? _physEgress;     // physical egress LUID + gateway for direct routes — captured at setup (see each capture site)
    private volatile bool _escapeInstalled; // #177: is the /1 split with the server escape row LIVE right now (both full-tunnel forms)? RefreshControlEscape re-carves exactly that row — and only that row
    private WinNetworkMonitor? _networkMonitor; // #177: one OS route-change watch per process

    /// <summary>#420: the DNS-override restore-pending lines land in the client log — the device check reads them
    /// there, and an adapter left pending (absent at Disconnect) is otherwise invisible. Warn = pending, Info =
    /// restored; the wiring runs once per process, before any override flow can log.</summary>
    static WinPlatform()
    {
        WinDnsOverride.LogSink = (level, message) =>
        {
            if (level == LogLevel.Warn) { AppLog.Warn(message); }
            else { AppLog.Info(message); }
        };
    }

    public string Name => "Windows";

    /// <summary>Spec #319: true when this process was routed through the SCM dispatcher (<c>--service</c> →
    /// <see cref="ServiceRuntime"/>), the one entry point the service control manager uses — the start-time routing
    /// drain keys on this once #277 scrubbed the <c>--config</c> argument from <c>service-args.json</c>. A plain
    /// elevated desktop run is never the service.</summary>
    public bool IsServiceProcess => ServiceRuntime.IsServiceMode;

    /// <summary>The service-process shape the self-update reads — the per-instance <see cref="ServiceModeOverride"/>
    /// when a test set one, else the process-wide <see cref="ServiceRuntime.IsServiceMode"/> mark (set by the
    /// --service dispatch). The mark is process-wide static state: a sibling test can flip it between the
    /// self-update's read and the branch it decides (issue #677's race — the mark read back as not-service and a
    /// service install answered the interactive branch), so a test's decision rides its own instance; production
    /// never sets the override and always reads the mark.</summary>
    private bool ServiceMode => ServiceModeOverride ?? ServiceRuntime.IsServiceMode;

    public ITun CreateTun()
    {
        // Fail with an actionable message BEFORE the P/Invoke layer does: elevation is a hard requirement for both
        // creating and opening Wintun adapters, and AV/EDR driver-blocks surface as the same access-denied.
        if (!IsElevated())
        {
            throw new Exception("creating/opening the 'idnet' Wintun adapter needs elevation — run idnet-client-win from an administrator terminal (or install it as a service: idnet-client-win.exe install-service)");
        }

        var tun = new WinTun(); // reuse-first; creates + installs wintun.sys on first use
        _tun = tun;
        return tun;
    }

    public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) =>
        WinNetConfig.ConfigureInterface(RequireLuid(iface), ip, subnet, ipv6, subnetIpv6); // spec #639: the /128 address + /48 on-link row ride the same step (null against an old server)

    public void SetupFullTunnel(TunnelRouting r)
    {
        // Without the server address there is no loop-avoidance escape route (no SO_MARK/fwmark on Windows) — refuse
        // rather than install a tunnel that cuts off the server it depends on. The engine then keeps the tunnel up without full-tunnel routing.
        if (r.ServerIp is null)
        {
            throw new Exception("full tunnel on Windows needs the resolved server IP (for the loop-avoidance escape route)");
        }

        _serverIp = r.ServerIp; _overlayIpv6 = r.OverlayIpv6; _localSubnets = r.LocalSubnets; // spec #639: the v6 gateway rides the session context like the v4 one
        WinNetConfig.SetupFullTunnel(RequireLuid(r.Interface), r.ServerIp, r.LocalSubnets, r.OverlayIpv6); // teardown-first: clears stale state from a crashed run before resolving the egress

        // Capture the physical egress AFTER install: our /32 escape row now beats the /1 halves in any lookup for the
        // server — so this IS the real egress even if a crashed run left stale routes behind (just cleared). Direct
        // routes need its LUID + gateway; null only if the table changed under us mid-call, and AddDirectRoute then
        // throws with an actionable message that LocalExitRouter retries on its next change.
        _physEgress = WinNetConfig.GetEgress(r.ServerIp);
        _escapeInstalled = true; // from here the escape /32 is the control link's lifeline — every re-dial may need it re-carved (#177)
    }

    public void TeardownFullTunnel(TunnelRouting r)
    {
        _escapeInstalled = false; // the escape row goes with the /1s — nothing left to refresh (and no stale row may be re-added on a late event)
        WinNetConfig.TeardownFullTunnel(r.ServerIp, r.LocalSubnets); // stateless: matches routes by destination, no LUID needed
    }

    /// <inheritdoc />
    /// <remarks>#177: only meaningful between the escape's install and teardown; the fresh egress comes from the REAL
    /// default route (the /1 split never moves it), never from a lookup poisoned by a handover. Converges to no-op when
    /// already current — that is what keeps the route-change notification loop honest. Best effort by contract.</remarks>
    public void RefreshControlEscape()
    {
        if (_escapeInstalled && _serverIp is { } server)
        {
            WinNetConfig.RefreshControlEscape(server);
        }
    }

    /// <inheritdoc />
    /// <remarks>Starts the <c>NotifyRouteChange2</c> watch once (see <see cref="WinNetworkMonitor"/>); the HOST debounces.
    /// Never throws — a monitor that cannot start leaves the dead-link deadline as the fallback, exactly the pre-#177 behavior.
    /// #420: every change also queues a pending DNS-restore retry — a re-plugged adapter that gets a default route raises
    /// its change through this same monitor, and that is the trigger that lands its kept-pending restore.</remarks>
    public void WatchNetworkChanges(Action onChange)
    {
        _networkMonitor ??= WinNetworkMonitor.TryStart(() =>
        {
            onChange();
            QueuePendingDnsRestoreRetry();
        });
    }

    // #420: single-flight via Interlocked — a network-change burst (a re-plugged adapter raising several events) must not
    // stack retries on the state file; one run is queued at a time, and a change arriving DURING a run coalesces into one
    // more pass right after it (clear the flag first, then run).
    private static int _dnsRetryQueued;

    private static void QueuePendingDnsRestoreRetry()
    {
        if (Interlocked.Exchange(ref _dnsRetryQueued, 1) != 0)
        {
            return; // one run already queued — this change coalesces into it
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            Interlocked.Exchange(ref _dnsRetryQueued, 0); // a change during the run still schedules one pass after it
            WinDnsOverride.RetryPendingRestores(DnsStatePath); // never throws by its own contract
        });
    }

    /// <summary>Refused by name (deferred to v2): NATting the overlay range for other members' traffic needs a WFP
    /// callout driver — kernel-mode code plus signing. The refusal reason says so instead of pretending.</summary>
    public string? ExitNodeUnsupported =>
        "the exit-node role is deferred to v2 on Windows (NATting the overlay range needs a WFP callout driver) — run the exit node on a Linux or macOS member for now";

    public void SetupExitNodeNat() => throw new PlatformNotSupportedException(ExitNodeUnsupported);

    /// <summary>The adapter-DNS override form of the redirection (<see cref="WinDnsOverride"/>): while dns-forwarding is active,
    /// every UP adapter that carries a DNS server list points at this host's local resolver. There is no mDNSResponder
    /// indirection on Windows to escape — apps ask our port directly and DoH goes straight out.
    /// <paramref name="serverAddress"/> is the bind-fallback chain's pick
    /// (<see cref="WinResolverBind"/>): the adapters are pointed at exactly the address the resolver holds — plain
    /// loopback, or a 127.0.0.5x marker alias whose netsh add/remove rides the override's state file. Throws on failure —
    /// the engine degrades the session to system DNS.</summary>
    public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => WinDnsOverride.Install(localPort, DnsStatePath, serverAddress);

    public void TeardownDnsRedirect() => WinDnsOverride.Remove(DnsStatePath); // best-effort by contract — never throws (no state file → nothing to do)

    /// <summary>The machine's current system DNS (plan system-dns #167): up interfaces' configured DNS servers — the
    /// live-session override marker aliases are loopback and drop out by the grammar filter (see WindowsSystemDns).</summary>
    public IReadOnlyList<SystemDnsServer> DetectSystemDns() => WindowsSystemDns.Detect();

    /// <summary>Per-destination local-exit routing (plan desktop-platform-parity): per-/32 forward entries on the Wintun
    /// vs physical LUIDs, live-switchable global default-via-tunnel.</summary>
    public string? LocalExitUnsupported => null;

    /// <summary>The LOCAL-default session base: no kernel work — without the /1 split everything already exits directly
    /// (the mesh's /48 on-link row from ConfigureInterface carries v6 too, spec #639).
    /// It converges over a crashed run (clearing stale /1s + escape) and remembers what a later live switch to full tunnel
    /// will need.</summary>
    public void SetupLocalExitBase(TunnelRouting r)
    {
        _serverIp = r.ServerIp; _overlayIpv6 = r.OverlayIpv6; _localSubnets = r.LocalSubnets; // spec #639: the v6 gateway rides the session context like the v4 one
        WinNetConfig.TeardownFullTunnel(r.ServerIp, r.LocalSubnets); // converge over a crashed run — the base must be truly "everything direct" (same teardown-first as Linux' SetupLocalExitBase)

        // Best-effort capture of the physical egress for LATER direct routes. Pre-/1 here: nothing has split the default
        // yet, so the lookup answers with the real path. A pure-local session never uses it — unlike SetupFullTunnel, whose
        // absence would black-hole the control link, this must not throw (mirrors macOS' lenient base).
        if (r.ServerIp is { } server)
        {
            _physEgress = WinNetConfig.GetEgress(server);
        }
    }

    public void InstallGlobalTunnelDefault()
    {
        if (_serverIp is null || _tun is null)
        {
            throw new Exception("installing the global tunnel default needs an active session first (the server IP and adapter are captured at setup)"); // live switch only — see IClientPlatform docs
        }

        _physEgress = WinNetConfig.InstallGlobalTunnelDefault(_tun.Luid, _serverIp, _localSubnets, _overlayIpv6); // resolves the egress itself BEFORE its own /1 install; LAN bypass routes come with it (see method docs); spec #639: the v6 /1 split flips with the v4 one
        _escapeInstalled = true; // the /1 pair + escape rows are live in this mode too — same re-carving need on a handover (#177)
    }

    public void RemoveGlobalTunnelDefault()
    {
        _escapeInstalled = false; // back to local default: the escape rows left with the /1s (#177)
        WinNetConfig.RemoveGlobalTunnelDefault(_serverIp, _localSubnets); // best effort by contract; null server = never connected → quiet no-ops
    }

    public void AddDirectRoute(IPAddress ip)
    {
        if (_physEgress is not { } egress)
        {
            throw new Exception("a direct route needs an active session first (the physical egress is captured at setup)"); // mirrors macOS' refusal — LocalExitRouter retries on its next change
        }

        WinNetConfig.AddHostRoute(egress.IfLuid, ip, egress.NextHop); // /32 beats the /1 halves by prefix length; 0.0.0.0 gateway = directly connected (same as the server escape)
    }

    public void AddTunnelRoute(IPAddress ip)
    {
        if (_tun is null)
        {
            throw new Exception("a tunnel route needs an active session first (the Wintun adapter LUID comes from the open handle)"); // mirrors macOS' refusal — LocalExitRouter retries on its next change
        }

        WinNetConfig.AddHostRoute(_tun.Luid, ip, IPAddress.Any); // no gateway: the driver takes whole packets (same as the /1 halves)
    }

    public void RemoveDirectRoute(IPAddress ip) => WinNetConfig.RemoveHostRoute(ip); // best effort by contract — destination-matched delete needs no stored state; works in crash recovery too
    public void RemoveTunnelRoute(IPAddress ip) => WinNetConfig.RemoveHostRoute(ip);

    /// <summary>Issue #622: the ip-row half of the LOCAL base — a whole CIDR into the tunnel as one prefix forward
    /// entry on the Wintun LUID (the driver takes whole packets; the prefix beats the /1 halves by longest-prefix).</summary>
    public void AddTunnelPrefixRoute(string cidr)
    {
        if (_tun is null)
        {
            throw new Exception("a tunnel route needs an active session first (the Wintun adapter LUID comes from the open handle)"); // mirrors AddTunnelRoute's refusal — LocalExitRouter retries on its next change
        }

        WinNetConfig.AddTunnelPrefixRoute(_tun.Luid, cidr);
    }

    public void RemoveTunnelPrefixRoute(string cidr) => WinNetConfig.RemoveTunnelPrefixRoute(cidr); // best effort by contract — destination+prefix-matched delete, works in crash recovery too

    /// <summary>The state files one per-dir drain sweeps (#319): the adapter-DNS snapshot plus the three
    /// per-destination route mirrors — the exact names the live session writes (LocalExitRouter, DohProviderRoutes,
    /// DirectEndpointRoutes) and what <c>--purge-data</c> fixtures hold in the tests.</summary>
    internal const string DnsStateFileName = "dns-override.json";
    internal const string LocalExitStateFileName = "local-exit-routes.json";
    internal const string GuardStateFileName = "leak-guard.json";

    /// <summary>One state dir's crash-recovery drain (#319): restore the adapter-DNS override recorded there and flush
    /// the local-exit / DoH-provider / mesh-direct host routes from their state files. Every helper is best-effort by
    /// its own contract — a missing file just means nothing was installed under this dir.</summary>
    internal void CleanupRoutingIn(string stateDir)
    {
        WinDnsOverride.Remove(Path.Combine(stateDir, DnsStateFileName));
        LocalExitRouter.CleanupLeftovers(this, Path.Combine(stateDir, LocalExitStateFileName)); // per-destination routes a killed run left behind (plan local-exit-node)
        DohProviderRoutes.CleanupLeftovers(this, Path.Combine(stateDir, DohProviderRoutes.StateFileName)); // + DoH provider host routes (plan client-dns-modes)
        DirectEndpointRoutes.CleanupLeftovers(this, Path.Combine(stateDir, DirectEndpointRoutes.StateFileName));
    }

    /// <summary>Test seam for the carve-out group's cleanup-routing drain (spec #373): production is
    /// <see cref="WinLeakGuard.DrainCarveRules"/> — the cleanup-routing sweep of the global carve-out group; tests record
    /// it instead of touching the firewall store.</summary>
    internal Action? CarveDrain { get; set; }

    /// <summary>Crash recovery for the <c>cleanup-routing</c> command: flush the full-tunnel /1 halves (stateless,
    /// destination-matched — they live in the route table, not in a state dir), drain the guard's carve-out group
    /// (spec #373: the per-destination allows are session-scoped kernel state — they die with the session even when
    /// the state file that listed them was lost; the guard group itself stands, #319), drain the invoking user's state
    /// dir, and under the #319 stop rule (<see cref="ServiceStateDrainAllowed"/> plus a confirmed-stopped probe) the
    /// LocalSystem service's dir too — where a crashed service run left its DNS snapshot and route files (#247).
    /// A running service's dir is never drained: the note names the remedy for once it is down (#247 H1).
    /// Spec #319: it NEVER lifts the leak guard — the start-time drain runs this on every service start, and a standing block
    /// belongs to the connect desire; the manual command's guard half is <see cref="CleanupLeakGuardDebris"/>.</summary>
    public void CleanupRouting()
    {
        WinNetConfig.CleanupRouting();
        (CarveDrain ?? WinLeakGuard.DrainCarveRules)(); // spec #373: the carve-out rules are global firewall-store state, not per-dir — one sweep covers every state dir's leftovers
        CleanupRoutingIn(ConfigPaths.Directory); // the caller's own dir — always this process's business
        if (!ServiceStateDrainAllowed())
        {
            return; // the service process / an unprivileged run / one shared dir: the drain above was the whole job
        }

        if (IsServiceRunning())
        {
            AppLog.Info($"the {ServiceName} service is running — drained only '{ConfigPaths.Directory}'; run '{InstalledName} cleanup-routing' once it is stopped to drain the service's state dir '{LocalSystemStateDirectory}' too");
            return; // never tear down the live guarded service's state
        }

        CleanupRoutingIn(LocalSystemStateDirectory);
    }

    /// <summary>Whether this process may touch the LocalSystem service's state dir at all (#319): it is not the service
    /// itself (its session is live — a service-process drain already covers its own dir, the caller dir being the same
    /// profile), it is elevated (the LocalSystem profile and the adapters both need it), and the two dirs genuinely
    /// differ. The stopped-check stays with each caller because they report it differently:
    /// <see cref="CleanupRouting"/> logs the note, <see cref="UninstallServiceAsync"/> prints a result line, and
    /// <see cref="CleanupLeakGuardDebris"/> stays quiet (the cleanup-routing command said it moments before).</summary>
    private bool ServiceStateDrainAllowed() =>
        !IsServiceProcess
        && (IsAdminProbe?.Invoke() ?? Environment.IsPrivilegedProcess)
        && !string.Equals(LocalSystemStateDirectory, ConfigPaths.Directory, StringComparison.OrdinalIgnoreCase);

    /// <summary>The DNS-override snapshot's home — next to routing.json, one shared file (only one session runs at a time).</summary>
    private static string DnsStatePath => ConfigPaths.File(DnsStateFileName);

    /// <summary>The leak guard's snapshot home (the saved firewall policy the restore re-applies).</summary>
    private static string GuardStatePath => ConfigPaths.File(GuardStateFileName);

    // ---- leak guard (plan leak-guard-desktop): profile default-block + group rules + snapshot restore. Install throws
    // with the failing tool's output; Remove is the guard drain's per-dir half (CleanupLeakGuardDebris routes here;
    // CleanupRouting never touches the guard, #319); GuardInstalled = snapshot standing.
    public void Install(GuardPolicy policy) => WinLeakGuard.Install(GuardStatePath, policy);
    public void Refresh(GuardPolicy policy) => WinLeakGuard.Install(GuardStatePath, policy); // the rule group converges; the snapshot keeps the true original policy
    public bool Remove() { WinLeakGuard.Remove(GuardStatePath); return true; } // spec #349: mechanics untouched — the doctor's snapshot+rule-group probe stays the truth (the spec's exclusion)
    public bool GuardInstalled => WinLeakGuard.IsInstalled(GuardStatePath);

    // ---- per-destination guard allows (spec #373) -----------------------------------------------------------
    // Both forward to WinLeakGuard's public statics (IdNet.Core maps its internals to test-assembly grants only, so
    // the flows live there — the same shape Linux' NetConfig and macOS' MacNetConfig take). NO ResyncCarveAllows override
    // is needed: the guard's convergence deletes ONLY the literal -DisplayGroup 'idnet leak guard' — a literal match
    // never reaches the carve-out group — so its contents outlive every arm/refresh natively (the spec's invariant
    // line: Windows keeps the default no-op, like Linux' IDNETCARVE chains). The drain lives in CleanupRouting above;
    // disarm's RemoveScript deletes both groups in one invocation.

    /// <inheritdoc />
    public void AddCarveAllow(IPAddress ip) => WinLeakGuard.AddCarveAllow(ip);

    /// <inheritdoc />
    public void RemoveCarveAllow(IPAddress ip) => WinLeakGuard.RemoveCarveAllow(ip);

    /// <summary>The manual command's guard half (#319 — overrides the <see cref="IClientPlatform"/> default): lift the
    /// caller's standing block, and under the same stop rule as <see cref="CleanupRouting"/> also restore the profile
    /// policy from the LocalSystem service's snapshot — the crashed guarded session ran as the service, so that dir
    /// holds the restore point #247 needed. A running service's snapshot stays untouched.</summary>
    public void CleanupLeakGuardDebris()
    {
        var removeGuard = GuardDebrisRemover ?? WinLeakGuard.Remove; // the null default is byte-for-byte what Remove() does to the caller's snapshot
        removeGuard(GuardStatePath);
        if (ServiceStateDrainAllowed() && !IsServiceRunning())
        {
            removeGuard(Path.Combine(LocalSystemStateDirectory, GuardStateFileName));
        }
    }

    /// <summary>Spec #337: the reset drains routes, the adapter DNS override and firewall snapshots — all of which need
    /// administrator rights (the same privilege every install here needs). Running as the service or elevated is the
    /// remedy; otherwise the web action must say so instead of offering a teardown Windows will refuse.</summary>
    public string? NetworkResetUnavailableReason =>
        (IsAdminProbe?.Invoke() ?? Environment.IsPrivilegedProcess)
            ? null
            : "network settings reset needs administrator rights — run the client as its service or elevated";

    /// <summary>Test seam for the per-state-dir guard debris removal (#319): the real <see cref="WinLeakGuard.Remove"/>
    /// is OS-gated by its own contract — off-Windows it is a no-op — so the off-Windows suite records WHICH guard
    /// snapshots the confirmed-stop rule let through instead of the WFP calls (the real-adapter / firewall restore stays
    /// on the Windows-host manual list, cf. <see cref="RoutingDrain"/>). Production: null.</summary>
    internal Action<string>? GuardDebrisRemover { get; set; }

    // ---- read-only diagnostics probes (plan diagnostics-doctor-page task 04) -----------------------------------------
    // Observation only: netsh reads the interface table, the state file is opened for reading — nothing here mutates routes
    // or adapters (all installs live in WinNetConfig/WinDnsOverride). Parsing is pure and unit-tested off-host in WinProbe.

    /// <inheritdoc />
    public DiagProbeResult TunProbe()
    {
        try
        {
            var adapter = WinProbe.FindTunnelAdapter(WinProbe.ParseInterfaces(Capture("netsh.exe", "interface ipv4 show interfaces")));
            return adapter is null
                ? new(false, $"no '{WinProbe.AdapterName}' tunnel adapter exists")
                : new(true, $"'{adapter.Name}' present (ifindex {adapter.IfIndex}, state {adapter.State})");
        }
        catch (Exception ex)
        {
            return new(false, $"TUN probe failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    /// <remarks>Windows has no fwmark and its /1 split lives in the IP Helper table; what genuinely breaks on this platform
    /// is DNS-override half-state (plan windows-exit-rules-dns-observation), so the routing verdict reads the override's own
    /// crash-recovery file: absent = nothing installed, present must be parseable AND name a recognized resolver target —
    /// plain 127.0.0.1 or one of the bind-fallback marker aliases 127.0.0.54–58. <paramref name="active"/> plays no part.</remarks>
    public DiagProbeResult RoutingProbe(TunnelRouting? active)
    {
        _ = active; // the override state file is self-describing — session parameters add nothing
        string? json = null;
        try
        {
            if (File.Exists(DnsStatePath))
            {
                json = File.ReadAllText(DnsStatePath);
            }
        }
        catch (Exception ex)
        {
            return new(false, $"DNS override state at '{DnsStatePath}' could not be read: {ex.Message}");
        }

        var verdict = WinProbe.ParseDnsOverrideState(json);
        return new(verdict.Healthy, verdict.Detail);
    }

    /// <inheritdoc />
    /// <remarks>#177: walks the live forward table for the real 0.0.0.0/0 (<see cref="WinNetConfig.DefaultRouteEgress"/>)
    /// — the /1 split never touches it, so a hit is the physical uplink path itself; an unreadable table answers null, not false.</remarks>
    public bool? HasDefaultRoute()
    {
        try
        {
            return WinNetConfig.DefaultRouteEgress() is not null;
        }
        catch
        {
            return null; // cannot read the routing table ≠ no default route
        }
    }

    /// <inheritdoc />
    /// <remarks>Windows reads three facts (plan leak-guard-desktop): the current profile's firewall policy (the outbound
    /// half IS the block), every <c>idnet-guard-*</c> rule with verbose detail (presence + remote-address/interface drift),
    /// and the guard's restore snapshot — then hands all three to the pure <see cref="WinProbe.ParseGuard"/>. Absent rules
    /// are a normal answer (netsh prints "No rules match"), so nothing here throws at the caller.</remarks>
    public LeakGuardObserved? LeakGuardProbe(GuardPolicy? expected)
    {
        string? profile;
        try
        {
            profile = Capture("netsh.exe", "advfirewall show currentprofile");
        }
        catch (Exception ex)
        {
            return new LeakGuardObserved(false, true, $"firewall profile unreadable: {ex.Message}");
        }

        var rules = new Dictionary<string, string?>();
        foreach (var name in WinLeakGuard.RuleNames)
        {
            rules[name] = ShowRule($"idnet-guard-{name}");
        }

        string? state = null;
        try
        {
            state = File.Exists(GuardStatePath) ? File.ReadAllText(GuardStatePath) : null;
        }
        catch
        {
            // an unreadable snapshot reads as a missing one — the parser already treats that as "no restore memory", not "no block"
        }

        var (installed, allowListMatches, detail) = WinProbe.ParseGuard(profile, rules, state, expected);
        return new LeakGuardObserved(installed, allowListMatches, detail);
    }

    /// <inheritdoc />
    /// <remarks>Plan #171: the raw enumeration — same NIC walk as <c>WindowsSystemDns.Detect</c> but deliberately NOT
    /// through its Filter, which drops loopback addresses and the override marker (127.0.0.5x) is loopback. An
    /// enumeration failure (transient API hiccups happen on flaky NICs) answers null = unknown, not broken.</remarks>
    public DnsRedirectObserved? DnsRedirectProbe(string resolverAddress, int resolverPort)
    {
        List<(string Name, IReadOnlyList<string> Dns)> adapters;
        try
        {
            adapters = [];
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                adapters.Add((nic.Name, nic.GetIPProperties().DnsAddresses.Select(a => a.ToString()).ToList()));
            }
        }
        catch
        {
            return null;
        }

        var (chainPresent, pointsAtResolver, toPort, guardAllows, detail) = WinProbe.AssessDnsRedirect(adapters, resolverAddress);
        return new DnsRedirectObserved(chainPresent, pointsAtResolver, toPort, guardAllows, detail);
    }

    /// <summary>One guard rule's verbose dump, null when netsh says it does not exist (or fails — same answer for the probe).</summary>
    private string? ShowRule(string fullName)
    {
        try
        {
            var output = Capture("netsh.exe", $"advfirewall firewall show rule name={fullName} verbose");
            return output.Contains("Rule Name", StringComparison.OrdinalIgnoreCase) ? output : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Shared bounded runner for the static spawn helpers (#245) — the instance's <see cref="Runner"/> seam
    /// covers the service-manager calls; these probe helpers have no seam and go straight to production.</summary>
    private static readonly ProcessRunner CommandRunner = new();

    /// <summary>#245: the read-only netsh probes and the `sc.exe query` self-update probe run seconds-scale — the same
    /// bound task 02 put on the equivalent Core probes — so a hung netsh/SCM read cannot park a doctor refresh.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Run a read-only command and hand back its stdout; throws with stderr on a nonzero exit (cf. RunScCommand
    /// below — same child-process posture, but capturing output instead of discarding it). A #245 timeout arrives as
    /// <see cref="ProcessTimeoutException"/> naming the hung command and its bound — <see cref="ShowRule"/> reads it
    /// as "no rule", exactly like a nonzero exit.</summary>
    private static string Capture(string fileName, string arguments)
    {
        var result = CommandRunner.Run(fileName, ProcessRunner.SplitArguments(arguments), ProbeTimeout);
        if (result.ExitCode != 0)
        {
            throw new Exception($"`{fileName} {arguments}` failed: {result.StandardError.Trim()}");
        }

        return result.StandardOutput;
    }

    /// <summary>The LUID of our own adapter, or an actionable error when this platform instance never created one
    /// (the engine always CreateTun()s first; anything else is a wiring bug worth failing loudly on).</summary>
    private NetLuid RequireLuid(string iface) =>
        _tun is { Name: var n } && n == iface ? _tun.Luid : throw new Exception($"cannot route '{iface}': this process did not create it (restart idnet-client-win)");

    // ---- self-update install + restart (plan client-auto-update) --------------------------------------------------

    /// <summary>The name of the LocalSystem service the product installer registers — a stop/start of THIS is what brings an updated binary back up in service mode.</summary>
    internal const string ServiceName = "idnet-client-win";

    /// <summary>Where the running exe parks itself during a self-update: `<exe>.old` next to it (Windows cannot replace a running image in place). Deleted at the next start by SelfInstall.CleanupLeftovers — so a crash between copy and restart leaves an old binary behind, never a broken install path.</summary>
    internal static string OldPathFor(string executable) => executable + ".old";

    /// <summary>The restart after an in-place self-update (plan client-auto-update): when the <c>idnet-client-win</c> service is running, the service stops ITSELF through the SCM — the self-stop plus the recovery restart, plan windows-service-self-update-restart — otherwise the new binary is relaunched with exactly the args that started this process. Pure: tests assert both branches without touching sc.exe.</summary>
    internal static SelfRestart PlanSelfRestart(string executable, string[] args, bool serviceRunning) =>
        serviceRunning ? SelfRestart.Service(executable, ServiceName) : SelfRestart.Reexec(executable, args);

    /// <summary>Whether an `sc.exe query` answer says the service is RUNNING (its STATE line reads `<code>4 : RUNNING</code>`).</summary>
    internal static bool ServiceRunningFromQuery(string output) => output.Contains("RUNNING", StringComparison.Ordinal); // only the STATE line ever carries that word in sc's fixed output format

    // Test seams (house style, cf. UpdateService's): production keeps the real executable / probe / runner / self-stop / recovery spawn; tests aim installs at throwaway paths and record restarts so CI never touches a live service, replaces a running binary, or spawns a single child process.
    internal Func<string?>? ExecutablePathProvider { get; set; }   // where this process thinks its own exe is (tests: a temp-dir copy)
    internal Func<bool>? ServiceRunningProbe { get; set; }         // whether the idnet-client-win service exists and is running (production: `sc.exe query`)
    internal Func<SelfRestart, string?>? RestartRunner { get; set; } // executes the restart plan and returns an optional error (tests record it instead of restarting anything)
    internal Func<int, string?>? RestartRequester { get; set; }    // the service's self-stop behind the update restart (production: ServiceRuntime.RequestRestart — the graceful self-stop); returns an optional error (tests record the exit code and return null — nothing stops)
    internal Func<string, bool>? RecoveryActionsRunner { get; set; } // one recovery self-ensure sc.exe command, given its argument string (production: the redirect-and-drain sc.exe spawn); tests record the arguments and answer true — the SCM is never touched from tests
    internal Func<int>? WriteAttempts { get; set; }                // the write attempt budget (production: WriteAttemptBudget — three; the failure-path tests drive 1 so they stay fast)
    internal Func<Task>? WriteRetryPause { get; set; }             // the pause between write attempts (production: ~1.5 s Task.Delay; tests: an already-completed task)
    internal bool? ServiceModeOverride { get; set; }               // the service-process shape THIS instance's self-update reads (production: null → the process-wide ServiceRuntime.IsServiceMode mark; tests: the one mark their own instance decides on — issue #677, the static mark is process-wide state a parallel test can flip mid-decision)

    /// <summary>The write attempt budget (plan windows-service-self-update-restart): the rename-aside + copy unit retries up to three attempts before the failure is reported — the incident's transient "cannot write" (an AV sharing violation on a fresh image) outlived one press but not the seconds of a manual retry, and a bounded retry turns exactly that into a successful update.</summary>
    private const int WriteAttemptBudget = 3; // ≤3 attempts per the plan; the final failure still answers the unchanged CannotWriteError text

    /// <summary>The pause between write attempts (plan windows-service-self-update-restart): ~1.5 s — the transient lock outlives milliseconds, not seconds; one named value the deployment experience may retune.</summary>
    private const int WriteRetryPauseMilliseconds = 1500; // ~1.5 s between attempts

    /// <inheritdoc />
    public async Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); // honored before any destructive step — once the exe has been renamed aside there is no half-restart to abort into
        var target = ExecutablePathProvider?.Invoke() ?? SelfInstall.CurrentExecutablePath();
        if (target is null || !File.Exists(target))
        {
            return "cannot determine this process's executable path — install the update manually from the latest release at https://github.com/idchrono/id-network/releases/latest";
        }

        if (!File.Exists(stagedFile)) // checked BEFORE anything is touched: a missing artifact is not a write failure — there is nothing to retry
        {
            return $"the staged update artifact '{stagedFile}' is missing — download it again, or fetch it manually from the latest release at https://github.com/idchrono/id-network/releases/latest";
        }

        WarmProcessAssembly();

        // plan windows-service-self-update-restart: the write (rename-aside + copy) retries a bounded number of times.
        // Between attempts the old binary rolls back home — the install path is never left empty — and only the FINAL
        // failure answers with the unchanged CannotWriteError text. Cancellation stays honored before destructive steps
        // only, exactly as before: a cancelled mid-retry would abandon a rolled-back-consistent state for no gain.
        // #319 follow-up: the protected InstallDirSddl belongs to the INSTALLED SERVICE's directory only. For the
        // interactive (non-service) client `target` sits in the user's own folder (e.g. Downloads) and the protected
        // DACL would strip the owner's inherited write ACE — the copy below would fail and non-service auto-update
        // would break. Gate on the service-process shape (ServiceMode — the same mark the restart plan below
        // already reads): a non-service self-update touches no ACL at all.
        var serviceInstallDir = ServiceMode ? Path.GetDirectoryName(target)! : null; // the dir holding the running image, for the service only
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // #319: the protected install-dir DACL lands BEFORE every exe copy (see WindowsSecretAcl.InstallDirSddl
                // and the install-service call sites) — the SERVICE's install-dir binary write included: re-grant
                // ahead of the rename-aside + copy, and a failed grant refuses exactly like install-service does (a
                // LocalSystem binary in a dir ordinary users can write is an escalation path).
                if (serviceInstallDir is not null && !WindowsSecretAcl.ApplyInstallDirectory(serviceInstallDir))
                {
                    return $"could not restrict the ACL of install directory '{serviceInstallDir}' — refusing to write the updated binary where ordinary users could write; grant 'icacls \"{serviceInstallDir}\" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F *S-1-5-32-545:(OI)(CI)RX' as Administrator and press update again";
                }

                var old = OldPathFor(target);
                File.Move(target, old, overwrite: true); // overwrite: a previous attempt that installed but failed to restart left <exe>.old behind WHILE this process kept running (startup cleanup already ran) — the rename must replace it, not die on "file exists"
                try { File.Copy(stagedFile, target, overwrite: true); } // the new binary under the original name (wintun.dll sits next to it and stays put)
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    RollBack(target, old); // the old binary comes home — never leave the install path empty between attempts
                    throw;
                }

                break; // installed
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) // a rename-aside failure lands here too — nothing was moved yet, nothing to roll back
            {
                // A leftover `<exe>.old` from a PREVIOUS press is cleared when possible; when it cannot be deleted, it
                // is the running image itself (Windows locks a running image against delete) — the previous press put
                // its bytes in place but never restarted. If the staged artifact is exactly what already sits at the
                // install path (File.Copy preserved its timestamp), re-copying is both impossible and pointless: the
                // correct completion is the restart below, so skip the copy entirely (plan windows-service-self-update-
                // restart follow-up — the 2026-10-18 press whose every retry died on the occupied .old).
                if (OldLeftoverLocked(target) && StagedBytesAreAlreadyInstalled(target, stagedFile))
                {
                    try { File.Delete(stagedFile); } catch { /* best effort — the staged bytes are redundant from here on */ }
                    AppLog.Info("self-update: the previous update is already in place (its binary still runs from the parked <exe>.old) — restarting to complete the install");
                    break;
                }

                if (attempt >= (WriteAttempts?.Invoke() ?? WriteAttemptBudget))
                {
                    return SelfInstall.CannotWriteError(target, ex); // the unchanged actionable error — only after the final attempt
                }

                await (WriteRetryPause ?? DefaultWriteRetryPause)(); // the transient lock outlives milliseconds, not seconds — then try again
            }
        }

        AppLog.Info($"self-update installed at {target}");
        AppLog.Debug($"self-update: planning the restart (service mode = {ServiceMode})"); // the live 05:54 press stalled silently somewhere between this line and the self-stop — every step of the gap must announce itself
        // The restart-plan decision: a service process KNOWS it is the service (ServiceRuntime.IsServiceMode, set by
        // the --service dispatch) — its answer wins outright and the restart takes the SCM self-stop branch. The
        // `sc.exe` probe stays for interactive runs only: its child spawn can fail under AV pressure at the worst
        // moment and read as "not running" (the 2026-10-18 press: a running service was sent down the interactive
        // branch, whose console-less ctrlc "exit" turned out to be a silent no-op — the process stayed alive and the
        // restart never happened).
        var plan = PlanSelfRestart(target, SelfInstall.OwnArguments(), ServiceMode || (ServiceRunningProbe ?? IsClientWinServiceRunning)());
        return (RestartRunner ?? RunRestartPlan)(plan); // the old instance exits itself as part of this — nothing must follow a successful call
    }

    /// <summary>Forces <c>System.Diagnostics.Process</c> into the loaded-assemblies set BEFORE the rename-aside.
    /// The single-file bundle resolves some assemblies lazily, keyed to the running image's path — once the exe
    /// is renamed to <c>&lt;exe&gt;.old</c> those loads fail. Measured 2026-10-18 06:35 press: the first-ever
    /// Process use on the self-restart path is inside <see cref="RunRestartPlan"/> (nothing spawns a child before
    /// it), and the rename had already happened, so the load threw FileNotFoundException
    /// ('System.Diagnostics.Process, Version=10.0.0.0 ...') and — with no catch on the chain — the press vanished
    /// silently, process alive, restart never triggered. Loading the assembly while the exe still sits at its
    /// original path makes every later use safe, for the service self-stop branch and the interactive reexec
    /// branch alike.</summary>
    private static void WarmProcessAssembly() => GC.KeepAlive(typeof(System.Diagnostics.Process));

    private static void RollBack(string target, string old)
    {
        try { File.Move(old, target); } catch { /* best effort — but never leave the install path empty */ } // roll back: the old binary comes home
    }

    /// <summary>Best-effort clearing of a leftover `<exe>.old` from a previous press (plan windows-service-self-update-
    /// restart follow-up): deletable → cleared, so the next rename-aside proceeds cleanly; undeletable → the running
    /// process itself still executes that file (Windows locks a running image against delete). Never throws; returns
    /// whether the leftover exists AND could not be deleted (the running-image case).</summary>
    private static bool OldLeftoverLocked(string target)
    {
        var old = OldPathFor(target);
        if (!File.Exists(old)) { return false; }
        try { File.Delete(old); return false; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return true; }
    }

    /// <summary>Whether the staged artifact's bytes are already what sits at the install path: equal length + equal
    /// SHA-256 identifies the "already installed, not restarted" case exactly. The earlier timestamp comparison (2 s
    /// slack) misfired on the 2026-10-18 06:03 repeat press of the SAME version: the first press's File.Copy stamped
    /// the install path minutes before the repeat's fresh download, so equal bytes read as different and the press
    /// died on CannotWriteError instead of restarting. Hashing two 55 MB files is ~0.2 s and runs only on the locked
    /// path. A mismatch falls through to the ordinary retry — the lock may be an AV's rather than the running image's,
    /// and then the copy must still happen. internal so the off-Windows tests pin the decision.</summary>
    internal static bool StagedBytesAreAlreadyInstalled(string target, string stagedFile)
    {
        var installed = new FileInfo(target);
        var staged = new FileInfo(stagedFile);
        if (installed.Length != staged.Length) { return false; } // cheap short-circuit before the double hash

        return Sha256Hex(target) == Sha256Hex(stagedFile);
    }

    private static string Sha256Hex(string path)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    private static Task DefaultWriteRetryPause() => Task.Delay(WriteRetryPauseMilliseconds); // the production pause between write attempts

    private static bool IsClientWinServiceRunning() // `sc.exe query` exits 0 and prints STATE : RUNNING only when the service exists AND is up — anything else (not installed, stopped) takes the relaunch branch; single-instance control means a running service IS this process's parent chain
    {
        try
        {
            // #245 bounded: a hung SCM query must read as "not running" (→ relaunch branch), never as a stalled self-update install
            var result = CommandRunner.Run("sc.exe", ["query", ServiceName], ProbeTimeout);
            return result.ExitCode == 0 && ServiceRunningFromQuery(result.StandardOutput);
        }
        catch { return false; } // no sc.exe at all (not on Windows) → relaunch branch
    }

    // ---- service install / uninstall (spec #215) --------------------------------------------------------------

    /// <summary>The canonical installed file name — the product installs every Windows client under exactly this name,
    /// so the SCM service and the self-update keep addressing the same binary.</summary>
    internal const string InstalledName = "idnet-client-win.exe";

    /// <summary>Where the executable + <c>service-args.json</c> + <c>web-token.txt</c> live (a temp dir in tests).</summary>
    internal string InstallDirectory => InstallDirectoryOverride ?? @"C:\Program Files\idnet";

    internal string? InstallDirectoryOverride { get; set; }

    /// <summary>LocalSystem's client state directory (purged by <c>uninstall-service --purge-data</c>); overridden in tests.</summary>
    internal string LocalSystemStateDirectory => LocalSystemStateDirectoryOverride ?? Path.Combine(
        Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows",
        "System32", "config", "systemprofile", "AppData", "Local", "idnet");

    internal string? LocalSystemStateDirectoryOverride { get; set; }

    /// <summary>Whether this process is elevated (production: <see cref="Environment.IsPrivilegedProcess"/>).</summary>
    internal Func<bool>? IsAdminProbe { get; set; }

    /// <summary>This binary's build stamp — <see cref="AppVersion.Current"/> in production; a pinned value in tests.</summary>
    internal Func<string>? CurrentVersionProvider { get; set; }

    /// <summary>The runner behind every <c>sc.exe</c> call — tests record instead of executing.</summary>
    internal IProcessRunner? ServiceRunner { get; set; }

    /// <summary>The uninstall's best-effort host-state drain (#247 under #319) — production: <see cref="DrainUninstallRouting"/>
    /// (never throws); the argument is the ordered client STATE DIRS to drain: the invoking user's dir always, plus
    /// <see cref="LocalSystemStateDirectory"/> only once the SCM confirmed STOPPED (#247 H1 — never drain a live
    /// service's guarded state). Tests record the dirs instead of touching the machine's firewall / adapter DNS (cf. <see cref="StopPause"/>).</summary>
    internal Action<IReadOnlyList<string>>? RoutingDrain { get; set; }

    /// <summary>How many STOPPED polls a stop waits for (30 × 500 ms ≈ 15 s in production; tests pin it low).</summary>
    internal Func<int>? StopWaitAttempts { get; set; }

    /// <summary>The pause between STOPPED polls — replaced with a no-op in tests.</summary>
    internal Action? StopPause { get; set; }

    /// <summary>How many RUNNING polls a verified start waits for (#304 — the start-side twin of
    /// <see cref="StopWaitAttempts"/>; 30 × 500 ms ≈ 15 s in production, pinned low in tests).</summary>
    internal Func<int>? StartWaitAttempts { get; set; }

    /// <summary>The pause between RUNNING polls — replaced with a no-op in tests.</summary>
    internal Action? StartPause { get; set; }

    /// <summary>Where the single-file host extracted native libraries (production: the AppContext data; tests inject a
    /// temp dir). Used to locate <c>wintun.dll</c> for the copy beside the installed exe.</summary>
    internal Func<IEnumerable<string>>? NativeSearchDirectoriesProvider { get; set; }

    private IProcessRunner Runner => ServiceRunner ??= new ProcessRunner();

    private string CurrentVersion => (CurrentVersionProvider ?? (() => AppVersion.Current))();

    private string ServiceArgsPath(string installDir) => Path.Combine(installDir, "service-args.json");

    private string WebTokenPath(string installDir) => Path.Combine(installDir, "web-token.txt");

    /// <inheritdoc />
    public Task<ServiceInstallResult> InstallServiceAsync(ServiceInstallOptions o, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var installDir = string.IsNullOrWhiteSpace(o.Prefix) ? InstallDirectory : o.Prefix!;
        var target = Path.Combine(installDir, InstalledName);
        var serviceArgs = ServiceInstallArgs.Build(o);
        var source = ExecutablePathProvider?.Invoke() ?? SelfInstall.CurrentExecutablePath();
        if (source is null || !File.Exists(source))
        {
            return Task.FromResult(ServiceInstallResult.Fail("cannot determine this process's executable path — download the client again from the latest release at https://github.com/idchrono/id-network/releases/latest"));
        }

        if (o.DryRun)
        {
            // #304: the plan names the ensure-start step only when the probe says the service is not up — and the
            // probe is a read-only `sc.exe query`, so the dry run still writes nothing and spawns no writer.
            var alreadyRunning = IsServiceRunning();
            var plan = new List<string>
            {
                // #319: the dir carries the protected DACL BEFORE anything is copied into it (see WindowsSecretAcl.InstallDirSddl).
                $"+ restrict '{installDir}' — protected DACL: SYSTEM FullAccess, Administrators FullAccess, Users ReadAndExecute, inherited ACEs stripped",
                $"+ copy '{source}' -> '{target}'",
                $"+ write '{ServiceArgsPath(installDir)}' = {string.Join(' ', serviceArgs)}",
                $"+ write empty '{WebTokenPath(installDir)}'",
                $"+ copy '{WintunLocator.FileName}' beside the installed exe (from the build output or the single-file extraction dir, when present)",
                $"+ {ScLine(CreateArguments(target))}",
                $"+ {ScLine(SplitArguments(RecoveryFailureArguments(ServiceName)))}",
                $"+ {ScLine(SplitArguments(RecoveryFailureFlagArguments(ServiceName)))}",
                // Plan-line marker convention: `+` names an action the dry run would take; `=` is the informational
                // "nothing to do" marker — a `+` here would advertise a start step the plan does not take.
                alreadyRunning
                    ? $"= ensure-start: the probe says {ServiceName} is already running — no start step; the create lines above are the fresh-registration plan"
                    : $"+ sc.exe start {ServiceName} (ensure-start: the probe says it is not running)",
            };
            return Task.FromResult(ServiceInstallResult.Success([.. plan]));
        }

        if (!(IsAdminProbe?.Invoke() ?? Environment.IsPrivilegedProcess))
        {
            return Task.FromResult(ServiceInstallResult.Fail("must run as an administrator, or --dry-run to preview."));
        }

        var lines = new List<string>();
        try
        {
            if (ServiceExists())
            {
                // A service whose argument file vanished cannot start with its real args: rebuild it (and the empty
                // token file the service fills in) instead of silently leaving a broken install.
                if (!File.Exists(ServiceArgsPath(installDir)))
                {
                    // #319: the install dir keeps its protected DACL FIRST — nothing is written into it before the grant lands.
                    if (!WindowsSecretAcl.ApplyInstallDirectory(installDir))
                    {
                        return InstallDirAclFailure(installDir);
                    }

                    ServiceArgs.Save(ServiceArgsPath(installDir), serviceArgs);
                    if (!File.Exists(WebTokenPath(installDir)))
                    {
                        File.WriteAllBytes(WebTokenPath(installDir), []);
                        WindowsSecretAcl.Apply(WebTokenPath(installDir)); // #277: a plain write inherits the dir's Users-readable ACL
                    }

                    CopyWintunBeside(source, installDir);
                    RunSc(SplitArguments(RecoveryFailureArguments(ServiceName)), bestEffort: true);
                    RunSc(SplitArguments(RecoveryFailureFlagArguments(ServiceName)), bestEffort: true);
                    var repairStart = StartService();
                    if (repairStart is not null)
                    {
                        return Task.FromResult(ServiceInstallResult.Fail(repairStart));
                    }

                    return Task.FromResult(ServiceInstallResult.Success(
                        $"repaired the missing service arguments at {ServiceArgsPath(installDir)} and started {ServiceName}.",
                        $"status: sc.exe query {ServiceName}"));
                }

                // UPDATE IN PLACE: service-args.json and the service definition stay untouched (spec #215).
                var installed = ReadInstalledVersion(target);
                var comparison = installed is null ? 1 : AppVersion.Compare(CurrentVersion, installed);
                if (installed is not null && comparison < 0 && !o.Force)
                {
                    return Task.FromResult(ServiceInstallResult.Fail($"refusing to downgrade: the installed client is v{installed}, this binary is v{CurrentVersion} — pass --force to reinstall"));
                }

                if (installed is not null && comparison == 0 && !o.Force)
                {
                    // #304: same version is NOT "nothing to do" until the SCM says the service is up — the operator's
                    // whole reason for re-running the installer is that they suspect the service is down. Running is a
                    // true no-op (no start issued); down goes through the verified start; a service that cannot be
                    // brought up fails with the manual command instead of printing a success line.
                    if (IsServiceRunning())
                    {
                        return Task.FromResult(ServiceInstallResult.Success(
                            $"already up to date (v{installed}) — service is running",
                            $"status: sc.exe query {ServiceName}"));
                    }

                    var ensureStartError = StartService();
                    if (ensureStartError is not null)
                    {
                        return Task.FromResult(ServiceInstallResult.Fail(ensureStartError));
                    }

                    return Task.FromResult(ServiceInstallResult.Success(
                        $"already up to date (v{installed}) — service was not running; started it",
                        $"status: sc.exe query {ServiceName}"));
                }

                // #319: re-grant the protected install-dir DACL BEFORE the image is touched — an inherited
                // user-writable ACL on a LocalSystem binary is an escalation path, and a failed grant fails the install.
                if (!WindowsSecretAcl.ApplyInstallDirectory(installDir))
                {
                    return InstallDirAclFailure(installDir);
                }

                lines.Add($"stopping {ServiceName}");
                var stopError = RunSc(["stop", ServiceName], bestEffort: true);
                if (stopError is not null)
                {
                    lines.Add($"note: {stopError} — continuing");
                }

                // sc.exe stop only REQUESTS the stop; the image stays locked until the SCM reports STOPPED.
                if (!WaitServiceStopped())
                {
                    lines.Add($"note: {ServiceName} did not report STOPPED in time — replacing the binary anyway");
                }

                var replaceError = SelfInstall.ReplaceExecutable(source, target);
                if (replaceError is not null)
                {
                    var restartAfterFailure = RunSc(["start", ServiceName], bestEffort: true);
                    var suffix = restartAfterFailure is null
                        ? "the previous binary was kept and the service was restarted."
                        : $"the service could not be restarted — run 'sc.exe start {ServiceName}'.";
                    return Task.FromResult(ServiceInstallResult.Fail($"{replaceError} — {suffix}"));
                }

                var wintun = CopyWintunBeside(source, installDir);
                var startError = StartService(); // #304: the success line below may only print once the RUNNING probe agrees
                if (startError is not null)
                {
                    return Task.FromResult(ServiceInstallResult.Fail(startError));
                }

                lines.Add(wintun is null
                    ? $"updated to v{CurrentVersion} and restarted {ServiceName} (no wintun.dll to copy — a published one-file build embeds it)."
                    : $"updated to v{CurrentVersion} and restarted {ServiceName} (wintun.dll refreshed).");
                return Task.FromResult(ServiceInstallResult.Success([.. lines]));
            }

            // First install: the exe, the argument file (so no secret ever rides the SCM ImagePath), an empty token file
            // the service fills in, then the service + its recovery actions.
            Directory.CreateDirectory(installDir);
            if (!WindowsSecretAcl.ApplyInstallDirectory(installDir)) // #319: the grant lands before ANYTHING is copied in — see WindowsSecretAcl.InstallDirSddl
            {
                return InstallDirAclFailure(installDir);
            }

            File.Copy(source, target, overwrite: true);
            var wintunPath = CopyWintunBeside(source, installDir);
            ServiceArgs.Save(ServiceArgsPath(installDir), serviceArgs);
            File.WriteAllBytes(WebTokenPath(installDir), []);
            WindowsSecretAcl.Apply(WebTokenPath(installDir)); // #277: SYSTEM + Administrators only — a plain write inherits the dir's Users-readable ACL
            var createError = RunSc(CreateArguments(target));
            if (createError is not null)
            {
                return Task.FromResult(ServiceInstallResult.Fail(createError));
            }

            var failureError = RunSc(SplitArguments(RecoveryFailureArguments(ServiceName)), bestEffort: true);
            if (failureError is not null)
            {
                lines.Add($"note: {failureError} — the service will not auto-restart after a crash");
            }

            var flagError = RunSc(SplitArguments(RecoveryFailureFlagArguments(ServiceName)), bestEffort: true);
            if (flagError is not null)
            {
                lines.Add($"note: {flagError} — the service will not auto-restart after a self-update");
            }

            var startError2 = StartService(); // #304: "installed and started" is only true once the RUNNING probe says so
            if (startError2 is not null)
            {
                return Task.FromResult(ServiceInstallResult.Fail(startError2));
            }

            lines.Add($"installed {target} and started {ServiceName} as LocalSystem.");
            if (wintunPath is not null)
            {
                lines.Add($"wintun   : {wintunPath}");
            }
            lines.AddRange([
                $"status : sc.exe query {ServiceName}",
                $"stop   : sc.exe stop {ServiceName}",
                "remove : idnet-client-win.exe uninstall-service",
                o.WebPort is { } port
                    ? $"web ui : open http://127.0.0.1:{port}/ — the generated token is persisted to {WebTokenPath(installDir)}"
                    : "web ui : disabled (--web off)",
            ]);
            return Task.FromResult(ServiceInstallResult.Success([.. lines]));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ServiceInstallResult.Fail($"install failed: {ex.Message}"));
        }
    }

    /// <summary>The uniform install failure when the install-dir DACL could not be applied (#319): a LocalSystem
    /// service living where ordinary users can write is an escalation path, so the install refuses — with the manual
    /// <c>icacls</c> (the <see cref="WindowsSecretAcl.InstallDirSddl"/> grant spelled out) the operator can run first,
    /// cf. <see cref="WindowsSecretAcl.Apply"/>'s Warn. The test seam proves the call sites; the real grant is a
    /// Windows-host manual check.</summary>
    private static Task<ServiceInstallResult> InstallDirAclFailure(string installDir) =>
        Task.FromResult(ServiceInstallResult.Fail(
            $"could not restrict the ACL of install directory '{installDir}' — refusing to place a LocalSystem service where ordinary users could write; grant 'icacls \"{installDir}\" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F *S-1-5-32-545:(OI)(CI)RX' as Administrator and re-run"));

    /// <inheritdoc />
    public Task<ServiceInstallResult> UninstallServiceAsync(ServiceUninstallOptions o, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var installDir = string.IsNullOrWhiteSpace(o.Prefix) ? InstallDirectory : o.Prefix!;
        var target = Path.Combine(installDir, InstalledName);

        if (o.DryRun)
        {
            var plan = new List<string>
            {
                $"+ sc.exe stop {ServiceName} (best effort)",
                $"+ cleanup-routing (best effort: leak-guard block + routing/DNS state)",
                $"+ sc.exe delete {ServiceName}",
                $"+ delete '{target}' + '{ServiceArgsPath(installDir)}'",
                o.PurgeData ? $"+ delete '{LocalSystemStateDirectory}'" : $"+ keep '{LocalSystemStateDirectory}' (pass --purge-data to delete it)",
            };
            return Task.FromResult(ServiceInstallResult.Success([.. plan]));
        }

        if (!(IsAdminProbe?.Invoke() ?? Environment.IsPrivilegedProcess))
        {
            return Task.FromResult(ServiceInstallResult.Fail("must run as an administrator, or --dry-run to preview."));
        }

        var lines = new List<string>();
        try
        {
            RunSc(["stop", ServiceName], bestEffort: true);
            var stopped = WaitServiceStopped(); // deletion of a running image fails; sc stop itself is only a request

            // #247: a crashed guarded run leaves the BLOCKED firewall profile standing, and uninstall is about to delete
            // the only tool that could clear it — drain the guard + routing/DNS state first, while the service is down
            // and the binary still exists. #319: the drain names the STATE DIRS — the invoking user's own, and the
            // LocalSystem service's (the crashed guarded session ran as the service, so its restore snapshot and state
            // files live under LocalSystemStateDirectory) — but the service's dir ONLY after the SCM confirmed STOPPED
            // (#247 H1: never drain a live guarded service; the timeout leaves that dir alone and one note names the
            // manual remedy). Best-effort by the drain's contract (never throws), so a dead helper cannot abort the uninstall.
            var stateDirs = new List<string> { ConfigPaths.Directory };
            var serviceStateDir = LocalSystemStateDirectory;
            if (!string.Equals(serviceStateDir, ConfigPaths.Directory, StringComparison.OrdinalIgnoreCase))
            {
                if (stopped)
                {
                    stateDirs.Add(serviceStateDir);
                }
                else
                {
                    lines.Add($"note: {ServiceName} did not report STOPPED — its state in '{serviceStateDir}' was left alone; run '{InstalledName} cleanup-routing' once the service is stopped");
                }
            }

            (RoutingDrain ?? DrainUninstallRouting)(stateDirs);
            lines.Add("drained the leak-guard block + routing/DNS state (best effort).");
            RunSc(["delete", ServiceName], bestEffort: true);
            if (File.Exists(target))
            {
                File.Delete(target);
            }

            if (File.Exists(ServiceArgsPath(installDir)))
            {
                File.Delete(ServiceArgsPath(installDir));
            }

            if (File.Exists(WebTokenPath(installDir)))
            {
                File.Delete(WebTokenPath(installDir));
            }

            lines.Add($"removed {ServiceName} and {target}.");
            if (o.PurgeData)
            {
                TryDeleteDirectory(LocalSystemStateDirectory);
                lines.Add($"purged {LocalSystemStateDirectory}.");
            }
            else
            {
                lines.Add($"kept {LocalSystemStateDirectory} — pass --purge-data to delete it.");
            }

            return Task.FromResult(ServiceInstallResult.Success([.. lines]));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ServiceInstallResult.Fail($"uninstall failed: {ex.Message}"));
        }
    }

    /// <summary>The uninstall's production drain (#247 under spec #319): the route-table /1 halves once, then for each
    /// state dir it was handed — that dir's routing/DNS files (<see cref="CleanupRoutingIn"/>) and its guard restore
    /// (uninstall IS the manual remedy: the standing block belongs to a session the uninstall is deleting, and
    /// <see cref="WinLeakGuard.Remove"/> restores the profile policy only from the snapshot in that dir — the
    /// LocalSystem one is where the crashed guarded service wrote it). Best-effort: a missing snapshot is nothing to
    /// restore, and neither helper throws.</summary>
    private void DrainUninstallRouting(IReadOnlyList<string> stateDirs)
    {
        WinNetConfig.CleanupRouting(); // the /1 halves live in the route table, not a state dir — one stateless sweep
        foreach (var dir in stateDirs)
        {
            CleanupRoutingIn(dir);
            WinLeakGuard.Remove(Path.Combine(dir, GuardStateFileName));
        }
    }

    /// <summary>The <c>sc.exe create</c> argument list (name, ImagePath, auto-start, display name) — the product's
    /// replacement for the old installer's <c>New-Service</c> call, pinned by the tests.</summary>
    internal static IReadOnlyList<string> CreateArguments(string installedExecutable) =>
    [
        "create", ServiceName,
        "binPath=", $"\"{installedExecutable}\" --service",
        "start=", "auto",
        "DisplayName=", "idnet mesh client",
    ];

    /// <summary>The whole <c>sc.exe</c> call as one line for dry-run output.</summary>
    internal static string ScLine(IReadOnlyList<string> args) => "sc.exe " + string.Join(' ', args);

    /// <summary>Splits a <c>sc.exe</c> argument string (the recovery helpers return one, no quoted values) into argv.</summary>
    internal static IReadOnlyList<string> SplitArguments(string arguments) =>
        ProcessRunner.SplitArguments(arguments);

    /// <summary>Whether the SCM reports the service RUNNING right now (a missing/stopped service answers false).
    /// <see cref="ServiceRunningProbe"/> overrides it wholesale (the self-update path's seam); the default is the real
    /// <c>sc.exe query</c> through <see cref="Runner"/>, which is the seam the install tests record against.</summary>
    private bool IsServiceRunning() => (ServiceRunningProbe ?? IsServiceRunningFromScm)();

    private bool IsServiceRunningFromScm()
    {
        try
        {
            var query = Runner.Run("sc.exe", ["query", ServiceName]);
            return query.ExitCode == 0 && ServiceRunningFromQuery(query.StandardOutput);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Waits (bounded) for the SCM to report RUNNING after a start request (#304 — the start-side twin of
    /// <see cref="WaitServiceStopped"/>). A success line may only print once this says the service is actually up;
    /// false on timeout is reported as a failure carrying the manual start command, never folded into success (#245).</summary>
    private bool WaitServiceRunning()
    {
        var attempts = StartWaitAttempts?.Invoke() ?? 30;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (IsServiceRunning())
            {
                return true;
            }

            (StartPause ?? (() => Thread.Sleep(500)))();
        }

        return IsServiceRunning();
    }

    /// <summary>The <c>sc.exe start</c> exit code that says the service was already up — for an idempotent
    /// ensure-start that is the same success as 0 (#304: a re-run must not die on "already running").</summary>
    private const int AlreadyRunningExitCode = 1056; // ERROR_SERVICE_ALREADY_RUNNING (winerror.h) — sc.exe surfaces the SCM error code as its exit code

    /// <summary>The verified start every install/update/repair path goes through (#304): <c>sc.exe start</c> — where
    /// 1056 (<see cref="AlreadyRunningExitCode"/>, already running) is success — followed by the bounded RUNNING
    /// probe. Returns the error to report, null when the service is confirmed running; the caller prints nothing
    /// until this says so, and a <c>null</c> answer is the only thing that may precede a success line.</summary>
    private string? StartService()
    {
        try
        {
            var start = Runner.Run("sc.exe", ["start", ServiceName]);
            if (start.ExitCode != 0 && start.ExitCode != AlreadyRunningExitCode)
            {
                var detail = string.IsNullOrWhiteSpace(start.StandardError) ? start.StandardOutput.Trim() : start.StandardError.Trim();
                return $"sc.exe start {ServiceName} failed: {detail} — start it with 'sc.exe start {ServiceName}'";
            }
        }
        catch (Exception ex)
        {
            return $"sc.exe failed: {ex.Message} — start the service with 'sc.exe start {ServiceName}'";
        }

        return WaitServiceRunning()
            ? null
            : $"{ServiceName} did not report RUNNING after 'sc.exe start {ServiceName}' — start it with 'sc.exe start {ServiceName}'";
    }

    /// <summary>Waits (bounded) for the SCM to report STOPPED after a stop request — a running exe image cannot be
    /// replaced or deleted. Returns false on timeout; the caller proceeds and reports the real failure.</summary>
    private bool WaitServiceStopped()
    {
        var attempts = StopWaitAttempts?.Invoke() ?? 30;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (!IsServiceRunning())
            {
                return true;
            }

            (StopPause ?? (() => Thread.Sleep(500)))();
        }

        return !IsServiceRunning();
    }

    /// <inheritdoc />
    public void ScrubBootstrapArgs()
    {
        try
        {
            var path = ServiceArgsPath(InstallDirectory);
            if (!File.Exists(path))
            {
                return; // no artifact here (desktop run, or a machine never installed from)
            }

            var args = ServiceArgs.Load(path);
            var index = Array.IndexOf(args, "--config");
            if (index < 0)
            {
                return; // already scrubbed / never carried a join URL
            }

            var kept = new List<string>(args.Length - 2);
            for (var i = 0; i < args.Length; i++)
            {
                if (i == index || i == index + 1)
                {
                    continue; // flag and value leave the file together (#277)
                }

                kept.Add(args[i]);
            }

            ServiceArgs.Save(path, kept); // Save re-applies the SYSTEM + Administrators ACL (#277)
        }
        catch
        {
            // best-effort defence in depth (#277): the token is one-time with a 10-min TTL and the file is already
            // ACL-restricted — a failed scrub is never a service-start failure.
        }
    }

    private bool ServiceExists()
    {
        try
        {
            return Runner.Run("sc.exe", ["query", ServiceName]).ExitCode == 0; // 0 only when the service is installed
        }
        catch
        {
            return false; // no sc.exe at all: treat as a fresh install
        }
    }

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

    /// <summary>The <c>wintun.dll</c> to place beside the installed exe: the source exe's sibling (local
    /// <c>build.ps1</c> layout) or the single-file build's extracted copy; null when neither exists.</summary>
    private string? LocateWintun(string sourceExecutable)
    {
        var directories = NativeSearchDirectoriesProvider?.Invoke() ?? WintunLocator.DefaultNativeSearchDirectories();
        var sourceDirectory = Path.GetDirectoryName(sourceExecutable) ?? AppContext.BaseDirectory;
        return WintunLocator.Candidates(sourceDirectory, directories).FirstOrDefault(File.Exists);
    }

    /// <summary>Copies the located <c>wintun.dll</c> next to the installed exe (the layout the driver loader and the
    /// published single-file build both accept). Returns the destination, or null when no DLL was found.</summary>
    private string? CopyWintunBeside(string sourceExecutable, string installDir)
    {
        var located = LocateWintun(sourceExecutable);
        if (located is null)
        {
            return null;
        }

        var destination = Path.Combine(installDir, WintunLocator.FileName);
        if (!ServiceFiles.SamePath(located, destination))
        {
            File.Copy(located, destination, overwrite: true);
        }

        return destination;
    }

    private string? RunSc(IReadOnlyList<string> args, bool bestEffort = false)
    {
        try
        {
            var result = Runner.Run("sc.exe", args);
            if (result.ExitCode == 0)
            {
                return null;
            }

            var detail = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput.Trim() : result.StandardError.Trim();
            return $"sc.exe {string.Join(' ', args)} failed: {detail}";
        }
        catch (Exception ex)
        {
            return bestEffort ? $"sc.exe unavailable ({ex.Message})" : $"sc.exe failed: {ex.Message}";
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
            // best effort — the printed line names what remains
        }
    }

    private string? RunRestartPlan(SelfRestart plan) // production path — tests replace RestartRunner/RestartRequester so nothing here ever runs in CI
    {
        AppLog.Debug($"restart plan: viaService={plan.ViaService}, service={plan.ServiceName ?? "<none>"}, exe={plan.Executable}"); // the 06:15 press threw FileNotFoundException inside this method with the throw site hidden — every step must announce itself
        if (!plan.ViaService)
        {
            try
            {
                var psi = SelfInstall.ReexecStartInfo(plan); // the hand-over: our PID in IDNET_REEXEC_PARENT_PID — the child waits for our exit before it binds the named pipe/mutex (issue #417); env inherited — it comes back doing exactly what we were told to do
                psi.CreateNoWindow = true; // no console: the relaunch is not part of our CTRL_C group and pops no window (the web UI stays the management surface)
                using var spawned = Process.Start(psi)!; // not waited on: it must outlive us, and disposing the handle does not terminate the child
            }
            catch (Exception ex) { return $"installed, but could not start the new binary ({plan.Executable}): {ex.Message} — start it manually"; }

            ExitSelfGracefully(); // with a console, our own Ctrl+C handler does the graceful teardown + exit (ClientHost); console-less (where the ctrlc call lies about succeeding) or a failed signal → the immediate self-kill
            return null; // installed + restart triggered — the old instance exits itself as part of this
        }

        // plan windows-service-self-update-restart: the service branch spawns NOTHING — the incident's cmd/timeout/sc
        // child blocked and the ExitSelfGracefully fallback hung the process into an SCM-unresponsive zombie. Instead
        // the process stops ITSELF exactly the way an SCM stop stops it: the recovery actions are self-ensured FIRST
        // (the self-stop's nonzero STOPPED report counts against them), then ServiceRuntime.RequestRestart cancels the
        // service's stop token — the full graceful teardown runs, the STOPPED report carries the distinctive
        // 1066/specific-1 failure shape, and the SCM's recovery actions restart the (already replaced) binary ~5 s later.
        EnsureRecoveryActions(plan.ServiceName!); // ViaService ⇒ the planner named the service (SelfRestart.Service)
        return (RestartRequester ?? RequestSelfRestart)(ServiceRuntime.UpdateRestartExitCode); // null = "installed; the service restarts itself through the SCM" — nothing else happens in-process
    }

    /// <summary>The installer's exact SCM recovery line as sc.exe's argument
    /// string — <see cref="EnsureRecoveryActions"/> runs <c>sc.exe</c> with exactly this, and the tests pin the shape
    /// off-Windows (cf. MacPlatform.KickstartCommand). <c>reset= 86400</c> clears the failure counter after a clean
    /// day; <c>restart/5000</c> ×3 = restart after 5 s, three consecutive chances.</summary>
    internal static string RecoveryFailureArguments(string serviceName) =>
        $"failure {serviceName} reset= 86400 actions= restart/5000/restart/5000/restart/5000";

    /// <summary>The installer's failure-flag line as sc.exe's argument string: <c>failureflag … 1</c> makes the
    /// recovery actions also fire when the service reports STOPPED with a nonzero exit code instead of crashing. The
    /// update restart's (1066, specific 1) self-stop IS such a non-crash failure — with the flag off (the SCM default)
    /// the restart/5000 actions are inert and the replaced binary stays stopped (live 2026-10-18 verification,
    /// knowledge-base/features/client-updates/windows-service-self-update-restart-followup.md).</summary>
    internal static string RecoveryFailureFlagArguments(string serviceName) => $"failureflag {serviceName} 1";

    /// <summary>plan windows-service-self-update-restart: unconditionally re-runs the installer's exact recovery
    /// lines — the actions (<see cref="RecoveryFailureArguments"/>) and the non-crash failure flag
    /// (<see cref="RecoveryFailureFlagArguments"/>) — BEFORE the self-stop: the update restart's nonzero STOPPED report
    /// only triggers the actions when both exist, so they are guaranteed even where the installer's configuration was
    /// lost, undone or predates the flag. Idempotent by construction: each command IS the action, no qfailure output is
    /// parsed or compared. Best-effort per command: a failed spawn or a nonzero exit is logged and the restart proceeds
    /// anyway (an unprivileged interactive run simply cannot change them — and never reaches this branch).</summary>
    private void EnsureRecoveryActions(string serviceName)
    {
        AppLog.Debug($"self-update: ensuring the recovery actions of {serviceName} (spawning sc.exe)"); // the spawns+waits are the only blocking steps between "installed" and the self-stop — their stall would look exactly like the 05:54 press
        RunRecoveryCommand(RecoveryFailureArguments(serviceName));
        RunRecoveryCommand(RecoveryFailureFlagArguments(serviceName));
    }

    private void RunRecoveryCommand(string arguments)
    {
        try
        {
            if ((RecoveryActionsRunner ?? RunScCommand)(arguments)) { AppLog.Debug($"self-update: sc.exe {arguments} exited 0"); return; }
            AppLog.Warn($"self-update: sc.exe {arguments} failed (nonzero exit) — the restart proceeds anyway (the installer configured the same recovery)");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"self-update: sc.exe {arguments} failed ({ex.Message}) — the restart proceeds anyway (the installer configured the same recovery)");
        }
    }

    /// <summary>The redirect-and-drain sc.exe spawn (the class's existing child-process pattern, cf.
    /// <see cref="IsClientWinServiceRunning"/>): the output is drained so a full pipe can never stall us and is NOT
    /// parsed — the command itself is the idempotent action; only the exit code says whether it took. #245: bounded
    /// by the default — a hung sc.exe throws <see cref="ProcessTimeoutException"/>, which <see cref="RunRecoveryCommand"/>
    /// already reports as a failed (non-fatal) recovery step.</summary>
    private static bool RunScCommand(string arguments) =>
        CommandRunner.Run("sc.exe", ProcessRunner.SplitArguments(arguments)).ExitCode == 0;

    /// <summary>The production self-stop: hand the update-restart exit code to
    /// <see cref="ServiceRuntime.RequestRestart"/> — the service's own stop token is cancelled (the full graceful
    /// teardown runs), the final STOPPED report takes the distinctive (1066, specific 1) failure shape, and the SCM's
    /// recovery actions restart the new binary. Returns null: "installed; the service restarts itself through the
    /// SCM" — nothing else happens in-process.</summary>
    private static string? RequestSelfRestart(int exitCode)
    {
        AppLog.Debug($"self-update: requesting the self-stop (code {exitCode})"); // the last line before the teardown — its presence + the missing "shutting down." would pin the cancel machinery itself
        ServiceRuntime.RequestRestart(exitCode);
        return null;
    }

    private const uint CtrlCEvent = 0; // CTRL_C_EVENT (wincon.h)

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlType, uint dwProcessGroupId); // group 0 = our own process group only — the relaunched child has no console and is unaffected
    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow(); // null unless this process owns a console — the reliable presence check, because the ctrlc call's own return value lies (see ExitSelfGracefully)

    // ExitSelfGracefully seams (static, like ServiceRuntime's — the method itself is static): production keeps the real
    // console probe / signal / kill; tests record the decisions without touching consoles or killing anything.
    internal static Func<bool>? ConsolePresent { get; set; } // whether this process HAS a console (production: GetConsoleWindow() != IntPtr.Zero)
    internal static Func<bool>? ConsoleSignal { get; set; }  // the CTRL_C signal attempt (production: GenerateConsoleCtrlEvent); tests record it instead of signalling anything
    internal static Action? SelfKiller { get; set; }         // the immediate self-kill (production: Process.GetCurrentProcess().Kill()); tests record it instead of dying

    /// <summary>The interactive reexec branch's exit (Windows has no SIGTERM): with a console, signal CTRL_C through it
    /// so the CancelKeyPress handler (ClientHost) runs the full graceful teardown + exit. The console PRESENCE gates
    /// the call — GenerateConsoleCtrlEvent answers TRUE even for a console-less process (measured 2026-10-18: a
    /// console-less service context got ret=True with the signal going nowhere), so trusting its return value left a
    /// service "exited" that never exited and turned the update restart into a silent no-op. Without a console (or
    /// when the signal fails): kill this process immediately — TerminateProcess, no finalizer pass — instead of
    /// Environment.Exit, whose finalizer pass is exactly what hung the session-0 service in the incident (plan
    /// windows-service-self-update-restart). The service branch never calls this: it self-stops through
    /// <see cref="ServiceRuntime.RequestRestart"/>.</summary>
    internal static void ExitSelfGracefully()
    {
        if ((ConsolePresent?.Invoke() ?? (GetConsoleWindow() != IntPtr.Zero))
            && (ConsoleSignal?.Invoke() ?? GenerateConsoleCtrlEvent(CtrlCEvent, 0)))
        {
            return; // the console's own Ctrl+C handler owns the exit now (graceful teardown + exit)
        }

        (SelfKiller ?? KillSelf)(); // no console / failed signal → immediate self-kill: no finalizer pass, no hang — nothing can follow
    }

    private static void KillSelf() => Process.GetCurrentProcess().Kill();

    // ---- elevation check ---------------------------------------------------------------------------

    /// <summary>True when the current token carries the elevated flag (or belongs to LocalSystem, whose service
    /// tokens are elevated by definition). A failure to even query the token is treated as "not elevated" — the real
    /// Wintun call would fail with its own message anyway.</summary>
    internal static bool IsElevated()
    {
        if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem) { return true; } // LocalSystem service tokens are elevated by definition — never route them through the query below. The IsWindows guard only satisfies CA1416: this assembly cross-compiles on plain net10.0, so the analyzer cannot infer the OS itself.

        const uint TokenQuery = 0x0008;   // TOKEN_QUERY (winnt.h)
        const int TokenElevationClass = 20; // TokenElevation (winnt.h) — the enum starts at 1: 12 is TokenSessionId, whose nonzero session id masqueraded as "elevated" for every interactive process and refused every session-0 service

        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
        {
            return false;
        }

        try
        {
            var elevation = new TokenElevation();
            return GetTokenInformation(token, TokenElevationClass, ref elevation, (uint)Marshal.SizeOf(elevation), out _) && elevation.TokenIsElevated != 0;
        }
        finally { CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct TokenElevation { public uint TokenIsElevated; } // TOKEN_ELEVATION (winternl.h) — one DWORD, no padding concerns

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, ref TokenElevation tokenInformation, uint bufferLength, out uint returnLength);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
