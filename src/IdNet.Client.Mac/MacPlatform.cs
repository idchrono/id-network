using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Updates;
using IdNet.Client.Tunnel;
using IdNet.Core;
using IdNet.Core.Dns;
using IdNet.Core.Install;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using IdNet.Core.Tun;

namespace IdNet.Client.Mac;

/// <summary>The macOS OS layer of <see cref="ClientHost"/>. Darwin has no <c>/dev/net/tun</c>, no <c>fwmark</c>
/// and no iptables, so each piece has its own shape:
/// <list type="bullet">
/// <item>TUN — a <see cref="MacTun"/> unit on the built-in <c>utun</c> kernel control socket (what
///   wireguard-go/OpenVPN use: no kext, no NetworkExtension entitlement, no consent dialog).</item>
/// <item>Routing — <c>ifconfig</c>/<c>route</c> via <see cref="MacNetConfig"/>; full tunnel is the classic
///   <c>0.0.0.0/1 + 128.0.0.0/1</c> split (all of IPv4 without touching the real default route) plus a host
///   route for the server out the physical gateway, which is Darwin's answer to the Linux fwmark escape — hence
///   the server and overlay addresses this platform insists on.</item>
/// <item>Exit node — the runtime pf anchor com.apple/000.idnet-nat (<see cref="PfNat"/>): NATs the overlay space out the WAN interface and passes its flows, plus ip forwarding on. The pf twin of Linux' iptables MASQUERADE; needs root (the client already is).</item>
/// <item>DNS redirection (per-domain exit routing) — NOT pf (spec #322): the active network service's DNS server list is
///   pointed at this machine's loopback resolver, which then holds <c>:53</c> (<see cref="MacDnsOverride"/>,
///   <see cref="MacResolverBind"/>). The retired pf redirect (<see cref="PfDnsRedirect"/>) is cleanup only: <see cref="CleanupRouting"/> flushes its
///   com.apple/000.idnet-dns anchor and strips a pre-#254 marker block — a child anchor under <c>com.apple/*</c> was never evaluated, and even an attached
///   <c>rdr</c> missed mDNSResponder, which queries its own upstreams rather than loopback. Needs root (the client already is).</item>
/// <item>App identity (traffic-rule app groups, plan macos-app-groups) — no cgroups, no fwmark and pf cannot match a process, so the
///   app is named per flow on the packet that already reached the utun: the kernel's PCB list gives the socket's owner pid
///   (<see cref="MacSocketOwner"/>), <c>proc_pidpath</c> its executable, the outermost <c>.app</c> its bundle id (else the real
///   executable path — CLI tools are added by path), and the shared <see cref="AppFlowGatewayResolver"/> pins the flow to its app
///   group's exit node. The picker lists the <c>.app</c> bundles (<see cref="MacAppInventory"/>). "This device" for app groups is the
///   termination relay of issue #19 (<see cref="IAppLocalEgress"/>: a direct verdict goes to <see cref="MacLocalRelay.Handle"/>,
///   which TERMINATES it in userspace — TCP flows end in a <see cref="LocalTcpFlow"/>, UDP and ICMP echo are carried per packet — and
///   puts the upstream leg on the wire through one raw BPF device on the WAN, where the app-mode <c>/1</c> split cannot reach it;
///   answers return through the same tap and are injected into the utun with dst = the overlay address, the only shape the kernel
///   delivers. No pf rules are installed for it (the old write-back + redirection died on macOS 26 — #19 spike) and
///   <see cref="AppLocalPendingReason"/> stays ON until host verification passes.</item>
/// </list>
/// Everything here needs root (creating a utun, editing routes) — run under <c>sudo</c> or as the launchd
/// LaunchDaemon.</summary>
public sealed class MacPlatform : IClientPlatform, IAppSplitTunnel, IAppFlowIdentities, IAppLocalEgress, IClientDiagnostics, ILeakGuard
{
    // Per-destination local-exit routing (plan local-exit-node): the session context live mode switches need, captured while it is still resolvable.
    private IPAddress? _physicalGw;  // resolved BEFORE any /1 split exists — afterwards every lookup answers with the utun itself
    private IPAddress? _serverIp;    // whose escape route goes with the global tunnel default (live mode switches)
    private IPAddress? _overlayIp;   // the gateway for into-tunnel host routes in local-default mode
    private IPAddress? _overlayIpv6; // spec #639: the utun's own /128 overlay IPv6 — the v6 /1 split's gateway on a live mode switch
    private IReadOnlyList<string>? _localSubnets; // LAN bypass CIDRs — a live switch to full tunnel must install them with the /1s
    private volatile bool _escapeInstalled; // #177: is a /1 split with the server escape route LIVE right now (both full-tunnel forms)? RefreshControlEscape repairs exactly that line — and only that line
    private MacNetworkMonitor? _networkMonitor; // #177: one OS network-change watch per process

    public string Name => "macOS";

    /// <summary>Spec #319: launchd runs the LaunchDaemon as a direct child of PID 1 (launchd IS PID 1) — the service
    /// start-time routing drain keys on this once #277 scrubbed the <c>--config</c> argument from the plist. A
    /// <c>sudo</c> start from a terminal has the shell as its parent, so it never drains a live daemon's state.</summary>
    public bool IsServiceProcess => GetParentPid() == 1;

    private static int GetParentPid()
    {
        try { return GetParentPidNative(); } catch { return 0; } // a probe that cannot run reads as "not the service" — the drain then stays --config-gated, never a false service start
    }

    [DllImport("libc", EntryPoint = "getppid")] private static extern int GetParentPidNative(); // getppid(2): 1 when launchd started us as the daemon

    public ITun CreateTun()
    {
        try
        {
            var tun = new MacTun();
            Tun = tun; // plan macos-app-groups: Reflect writes into the session's own utun
            return tun;
        }
        catch (Exception ex) { throw new Exception($"{ex.Message} (run as root — creating a utun needs it)", ex); }
    }

    public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) => NetConfig.ConfigureInterface(iface, ip, subnet, ipv6: ipv6, subnetIpv6: subnetIpv6); // spec #639: the /128 address + /48 route ride the same step (null against an old server)

    public void SetupFullTunnel(TunnelRouting r)
    {
        // Without both addresses the /1 defaults would swallow idnet's own control/data traffic (no fwmark to
        // exempt it) — refuse rather than install a tunnel that cuts off the server it depends on.
        if (r.ServerIp is null)
        {
            throw new Exception("full tunnel on macOS needs the resolved server IP (for the loop-avoidance escape route)");
        }

        if (r.OverlayIp is null)
        {
            throw new Exception("full tunnel on macOS needs the overlay IP (macOS 26 route(8) no longer accepts interface names as gateways)");
        }

        _serverIp = r.ServerIp; _overlayIp = r.OverlayIp; _overlayIpv6 = r.OverlayIpv6; _localSubnets = r.LocalSubnets; // spec #639: the v6 gateway rides the session context like the v4 one
        _physicalGw = MacNetConfig.ResolveGateway(r.ServerIp); // captured for per-destination direct routes — BEFORE the /1s exist (SetupFullTunnel re-resolves internally afterwards, which is still pre-/1 thanks to its teardown-first)
        if (_physicalGw is null)
        {
            throw new Exception($"could not resolve the physical gateway for {r.ServerIp}"); // fail early with a clear message; SetupFullTunnel would refuse anyway
        }

        MacNetConfig.SetupFullTunnel(r.Interface, r.ServerIp, r.OverlayIp, r.LocalSubnets, r.OverlayIpv6);
        _escapeInstalled = true; // from here the escape route is the control link's lifeline — every re-dial may need it re-carved (#177)
    }

    public void TeardownFullTunnel(TunnelRouting r)
    {
        _escapeInstalled = false; // the escape goes with the /1s — nothing left to refresh (and no stray host route may be re-added on a late event)
        MacNetConfig.TeardownFullTunnel(r.ServerIp, r.LocalSubnets);
    }

    /// <inheritdoc />
    /// <remarks>#177: only meaningful between the escape's install and teardown; reads the fresh physical gateway off the
    /// plain default route (never <c>ResolveGateway(serverIp)</c> — the live /1s poison that answer, the reason
    /// <see cref="_physicalGw"/> exists). Best effort by contract: everything inside is.</remarks>
    public void RefreshControlEscape()
    {
        if (_escapeInstalled && _serverIp is { } server)
        {
            MacNetConfig.RefreshControlEscape(server);
        }
    }

    /// <inheritdoc />
    /// <remarks>Starts the <c>SCNetworkReachability</c> watch once (see <see cref="MacNetworkMonitor"/>); the HOST debounces.
    /// Never throws — a monitor that cannot start leaves the dead-link deadline as the fallback, exactly the pre-#177 behavior.
    /// Spec #322: each event first re-applies the system-DNS override to the service that now carries the default route
    /// (restoring the previous one), when an override is live — a handover is exactly the moment the old service's DNS
    /// setting stops mattering and the new one must point at the resolver.</remarks>
    public void WatchNetworkChanges(Action onChange)
    {
        _networkMonitor ??= (NetworkMonitorFactory ?? (callback => MacNetworkMonitor.TryStart(callback)))(() =>
        {
            ReapplyDnsOverride();
            onChange();
        });
    }

    public string? ExitNodeUnsupported => null;

    /// <summary>The pf form of the exit-node role (see <see cref="PfNat"/>): NATs the overlay space out the WAN interface, passes its flows and turns ip forwarding on. Throws with the failing command's stderr — the engine logs it and keeps the session up.</summary>
    public void SetupExitNodeNat()
    {
        // Spec #639: the exit role's v6 half refuses cleanly when the WAN has no v6 address — the named reason is
        // the operator-visible fact (mesh v6 egress drops; the mesh and v4 egress stay up), so it rides a Warn line.
        if (PfNat.Install() is { } reason)
        {
            AppLog.Warn($"exit-node: {reason}");
        }
    }

    /// <summary>Undo <see cref="SetupExitNodeNat"/> (#247): the anchor flush + this client's marker-block strip — <see cref="PfNat.Remove"/> never throws (best effort by the interface contract; a crashed session's leftover is drained again by <see cref="CleanupRouting"/>).</summary>
    public void TeardownExitNodeNat() => PfNat.Remove();

    /// <summary>The macOS form of the per-domain observation redirect (spec #322): the ACTIVE network service's DNS server
    /// list points at this machine's loopback resolver, which therefore must hold <c>:53</c> (a service's list carries no
    /// port) — see <see cref="MacDnsOverride"/>, whose crash-recovery snapshot is the state file
    /// <see cref="DnsOverrideStatePath"/>. Nothing is installed in pf: the old <c>rdr</c> never reached mDNSResponder, so
    /// <paramref name="serverAddress"/> is the loopback address the resolver ACTUALLY holds (the bind ladder's pick) and
    /// <paramref name="localPort"/> must be <see cref="MacDnsOverride.OverridePort"/>.</summary>
    public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => InstallDnsOverride(localPort, serverAddress);

    /// <summary>The mixed-list shape (plan dns-forwarding #135) collapses to the same install here: the plain-forwarder
    /// source-port escape existed only for the pf <c>rdr</c>, and macOS installs no <c>rdr</c> at all now (spec #322) — a
    /// plain forwarder's loopback dial reaches the resolver directly, which is exactly what scanning its responses needs.</summary>
    public void SetupDnsRedirectWithPlainEscape(int localPort, IPAddress? serverAddress = null) => InstallDnsOverride(localPort, serverAddress);

    public void TeardownDnsRedirect()
    {
        lock (_dnsOverrideGate)
        {
            _dnsOverrideLive = false;
            (DnsOverrideRemover ?? MacDnsOverride.Remove)(DnsOverrideStatePath); // restores every recorded service by name, flushes, deletes the state file — never throws
        }
    }

    /// <summary>#322: the redirect is a SYSTEM-resolver override — its proof must go through the OS's own resolver
    /// (<see cref="IdNet.Client.Tunnel.Engine"/>'s system-path probe), not #312's loopback-stub dial.</summary>
    public bool DnsRedirectUsesSystemResolver => true;

    /// <summary>Where the override's crash-recovery snapshot lives (<c>dns-override.json</c> in the client state directory):
    /// the same file <c>cleanup-routing</c> and a network-change re-apply read. A seam keeps tests off the real config dir.</summary>
    internal string DnsOverrideStatePath => DnsOverrideStatePathOverride ?? Path.Combine(StateDirectory, DnsOverrideStateFileName);

    internal string? DnsOverrideStatePathOverride { get; set; }

    /// <summary>The state file's name inside the client state directory (spec #322, Approach §2).</summary>
    internal const string DnsOverrideStateFileName = "dns-override.json";

    /// <summary>Test seam: `scutil --dns` detection (production <see cref="MacSystemDns.Detect"/>) — a test scripts the
    /// override-shaped answer without reading this machine's resolvers.</summary>
    internal Func<IReadOnlyList<SystemDnsServer>>? SystemDnsDetector { get; set; }

    /// <summary>Test seam: the network-change watch (production <see cref="MacNetworkMonitor.TryStart"/>) — a test captures
    /// the callback and fires it instead of starting a real SystemConfiguration run loop.</summary>
    internal Func<Action, MacNetworkMonitor?>? NetworkMonitorFactory { get; set; }

    /// <summary>Test seam: the host-state half of <see cref="CleanupRouting"/> that was there before spec #322 (routing
    /// rules, the pf NAT/app-direct/leak-guard blocks, per-destination and provider host routes) — a test records it so no
    /// route or pfctl command leaves the process on a real Mac.</summary>
    internal Action? HostStateCleanup { get; set; }

    /// <summary>Test seam: the legacy <c>com.apple/000.idnet-dns</c> anchor flush (production <see cref="PfDnsRedirect.Remove"/>),
    /// kept in <see cref="CleanupRouting"/> so an older build's leftover anchor does not outlive the upgrade (spec #322, Approach §4).</summary>
    internal Action? LegacyDnsAnchorFlush { get; set; }

    // Test seams for the override's own three operations (house style, cf. AppDirectRemover): a test records what the
    // platform drives — port, state path, target address — without a real network service; production uses MacDnsOverride.
    internal Action<int, string, IPAddress?>? DnsOverrideInstaller { get; init; }
    internal Action<string>? DnsOverrideRemover { get; init; }
    internal Func<string, IPAddress, bool>? DnsOverrideReapplier { get; init; }

    private readonly object _dnsOverrideGate = new();
    private volatile bool _dnsOverrideLive; // an override this process installed (or is still trying to hold) — the network-change re-apply's gate
    private IPAddress _dnsOverrideTarget = IPAddress.Loopback; // the loopback address the resolver actually holds: what a re-apply points the new service at

    private void InstallDnsOverride(int localPort, IPAddress? serverAddress)
    {
        lock (_dnsOverrideGate)
        {
            _dnsOverrideTarget = serverAddress ?? IPAddress.Loopback;
            (DnsOverrideInstaller ?? MacDnsOverride.Install)(localPort, DnsOverrideStatePath, serverAddress); // snapshots before writing; restores and rethrows on failure
            _dnsOverrideLive = true;
        }
    }

    /// <summary>#322: the override follows the network. The new active service is snapshotted and pointed at the resolver
    /// and the service that lost the default route gets its own servers back (<see cref="MacDnsOverride.Reapply"/>), so the
    /// state file ends up listing exactly the services currently overridden. A no-op unless an override is live; never
    /// throws — a failed re-apply leaves the snapshot in place for <c>cleanup-routing</c>.</summary>
    internal void ReapplyDnsOverride()
    {
        lock (_dnsOverrideGate)
        {
            if (!_dnsOverrideLive)
            {
                return; // nothing of ours points anywhere — the host's change is not ours to act on
            }

            try { (DnsOverrideReapplier ?? MacDnsOverride.Reapply)(DnsOverrideStatePath, _dnsOverrideTarget); }
            catch (Exception ex) { AppLog.Warn($"dns: could not re-apply the system-DNS override after a network change ({ex.Message}) — cleanup-routing will restore the recorded servers"); }
        }
    }

    /// <summary>The machine's current system DNS (plan system-dns #167): `scutil --dns` resolvers, loopback/IPv6 out —
    /// see <see cref="MacSystemDns"/> (cached there, never throws). Spec #322: while this override is live the active
    /// service answers <c>127.0.0.1</c> and nothing else is detectable, so the snapshot's recorded servers stand in for the
    /// live answer — the <c>system</c> provider entry must expand from the REAL servers, never from the override's own
    /// loopback address (a chain that dials itself loops).</summary>
    public IReadOnlyList<SystemDnsServer> DetectSystemDns()
    {
        if (RecordedPreviousDns(DnsOverrideStatePath) is { Count: > 0 } recorded)
        {
            return recorded; // the override is live (or a crash left it): the snapshot is the only truthful answer
        }

        return [.. (SystemDnsDetector ?? MacSystemDns.Detect)().Where(server => !IsDnsOverrideMarker(server.Address))];
    }

    /// <summary>The servers the override snapshot recorded for the services it currently overrides (spec #322 AC3): the
    /// active service's previous list, written before the first change. A service with no static servers was recorded as an
    /// empty list (restored as <c>Empty</c>) and contributes nothing — its DHCP servers were never ours to name. The
    /// documented state shape is read tolerantly: an absent, torn or foreign file is "nothing recorded", never a throw.</summary>
    internal static IReadOnlyList<SystemDnsServer> RecordedPreviousDns(string statePath)
    {
        var servers = new List<SystemDnsServer>();
        try
        {
            if (!File.Exists(statePath))
            {
                return servers;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(statePath));
            if (!document.RootElement.TryGetProperty("services", out var services) || services.ValueKind != JsonValueKind.Array)
            {
                return servers;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var service in services.EnumerateArray())
            {
                if (service.ValueKind != JsonValueKind.Object
                    || !service.TryGetProperty("previous", out var previous)
                    || previous.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var source = service.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } recorded
                    ? recorded
                    : "recorded before the idnet DNS override";
                foreach (var entry in previous.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { } address
                        || IsDnsOverrideMarker(address) || !seen.Add(address)
                        || !DnsForwarderGrammar.TryParseEntry(address, out var kind, out _) || kind != DnsEntryKind.Plain)
                    {
                        continue; // loopback markers, duplicates and anything the grammar would refuse never reach a chain
                    }

                    servers.Add(new SystemDnsServer(address, source));
                }
            }
        }
        catch { /* absent or corrupt snapshot: nothing recorded — the live detection answers */ }

        return servers;
    }

    /// <summary>Whether an address is one of the override's own targets — the bind ladder's 127.0.0.1..127.0.0.9
    /// (<see cref="MacResolverBind"/>): the provider chain must never dial the resolver it expands into.</summary>
    internal static bool IsDnsOverrideMarker(string address) =>
        IPAddress.TryParse(address, out var parsed)
        && parsed.GetAddressBytes() is { Length: 4 } bytes
        && bytes[0] == 127 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] is >= 1 and <= 9;

    /// <summary>Per-destination local-exit routing (plan local-exit-node): host routes, the same shape as the server escape route.</summary>
    public string? LocalExitUnsupported => null;

    /// <summary>The macOS local-default base needs no kernel work — without the /1 split everything already exits directly (the mesh's /48 route from ConfigureInterface carries v6 too, spec #639). It only remembers what a later live switch to full tunnel will need.</summary>
    public void SetupLocalExitBase(TunnelRouting r)
    {
        _serverIp = r.ServerIp; _overlayIp = r.OverlayIp; _overlayIpv6 = r.OverlayIpv6; _localSubnets = r.LocalSubnets; // spec #639: the v6 gateway rides the session context like the v4 one
        // Best-effort capture of the physical gateway for a LATER live switch to full tunnel (direct routes need it). Pure-local operation never uses it, so — unlike SetupFullTunnel, whose absence would black-hole the control link — this must not throw.
        if (r.ServerIp is { } server)
        {
            _physicalGw = MacNetConfig.ResolveGateway(server); // still pre-/1 here: nothing has split the default yet
        }
    }

    public void InstallGlobalTunnelDefault()
    {
        if (_serverIp is null || _overlayIp is null)
        {
            throw new Exception("installing the global tunnel default needs an active session first (the server and overlay IPs are captured at setup)"); // live switch only — see IClientPlatform docs
        }

        MacNetConfig.InstallGlobalTunnelDefault(_serverIp, _overlayIp, _localSubnets, _overlayIpv6); // resolves the physical gateway itself — BEFORE its own /1 install; LAN bypass routes come with it (see method docs); spec #639: the v6 /1 split flips with the v4 one
        _escapeInstalled = true; // the /1 pair + escape are live in this mode too — same re-carving need on a handover (#177)
    }

    public void RemoveGlobalTunnelDefault()
    {
        _escapeInstalled = false; // back to local default: the escape left with the /1s (#177)
        MacNetConfig.RemoveGlobalTunnelDefault(_serverIp, _localSubnets); // best effort by contract; null server = never connected → quiet no-ops
    }

    public void AddDirectRoute(IPAddress ip)
    {
        if (_physicalGw is null)
        {
            throw new Exception("a direct route needs an active full-tunnel session first (the physical gateway is captured at setup)");
        }

        MacNetConfig.AddDirectRoute(ip, _physicalGw);
    }

    public void AddTunnelRoute(IPAddress ip)
    {
        if (_overlayIp is null)
        {
            throw new Exception("a tunnel route needs an active local-default session first (the overlay IP is captured at setup)");
        }

        MacNetConfig.AddTunnelRoute(ip, _overlayIp);
    }

    public void RemoveDirectRoute(IPAddress ip) => MacNetConfig.RemoveDirectRoute(ip); // best effort by contract — destination-matched delete needs no stored state
    public void RemoveTunnelRoute(IPAddress ip) => MacNetConfig.RemoveTunnelRoute(ip);

    /// <summary>Issue #622: the ip-row half of the LOCAL base — a whole CIDR into the tunnel via the utun's overlay
    /// address (the <c>-net</c> form of the /32 tunnel route; the prefix beats the /1 halves by longest-prefix).</summary>
    public void AddTunnelPrefixRoute(string cidr)
    {
        if (_overlayIp is null)
        {
            throw new Exception("a tunnel route needs an active local-default session first (the overlay IP is captured at setup)"); // mirrors AddTunnelRoute's refusal — LocalExitRouter retries on its next change
        }

        MacNetConfig.AddTunnelPrefixRoute(cidr, _overlayIp);
    }

    public void RemoveTunnelPrefixRoute(string cidr) => MacNetConfig.RemoveTunnelPrefixRoute(cidr); // best effort by contract — destination-matched delete needs no stored state

    // ---- per-destination guard allows (spec #373): the pf runtime table the guard block's carve passes reference ----

    /// <summary>Spec #373: the pfctl seam for the carve-out table — production spawns pfctl (<see cref="MacNetConfig.RunIpc"/>
    /// throws on a non-zero exit, <see cref="MacNetConfig.RunIpcQuiet"/> swallows every failure); tests record instead —
    /// CI hosts have no pf. <see cref="Pfctl"/> backs the throwing paths (the router retries), <see cref="PfctlQuiet"/>
    /// the best-effort ones (deletes, the re-sync's flush, the cleanup drain).</summary>
    internal Action<string, string>? Pfctl { get; set; }
    internal Action<string, string>? PfctlQuiet { get; set; }

    /// <summary>Allow one destination through the guard's carve-out table (spec #373). Throws on failure — the router
    /// composes allow-then-route, so a failed allow leaves no half-carved destination and retries on its next change.</summary>
    public void AddCarveAllow(IPAddress ip) => (Pfctl ?? MacNetConfig.RunIpc)("pfctl", PfLeakGuard.CarveTableAddArgs(ip));

    /// <summary>Remove the carve-out allow again (best effort, never throws in production — the quiet runner swallows
    /// every failure) — session teardown and crash recovery go through this too; a stale entry is inert without its route.</summary>
    public void RemoveCarveAllow(IPAddress ip) => (PfctlQuiet ?? MacNetConfig.RunIpcQuiet)("pfctl", PfLeakGuard.CarveTableRemoveArgs(ip));

    /// <inheritdoc />
    /// <remarks>macOS is the platform that needs it: pf's runtime-table membership across the guard anchor's reload is
    /// not guaranteed, so the re-sync is deterministic — flush, then add every applied destination (an empty set empties
    /// the table). The flush is quiet (a table pf already garbage-collected with its last referencing rule fails
    /// silently); the adds throw — the arm/refresh path logs it and the next refresh retries.</remarks>
    public void ResyncCarveAllows(IReadOnlyList<IPAddress> destinations)
    {
        (PfctlQuiet ?? MacNetConfig.RunIpcQuiet)("pfctl", PfLeakGuard.CarveTableFlushArgs);
        var run = Pfctl ?? MacNetConfig.RunIpc;
        foreach (var ip in destinations)
        {
            run("pfctl", PfLeakGuard.CarveTableAddArgs(ip));
        }
    }

    /// <summary>Spec #373: the cleanup-routing drain of the guard's carve-out table — the per-destination allows are
    /// session-scoped kernel state (like the routes they ride with), so they die with the session under BOTH
    /// --keep-leak-guard and a manual cleanup, while the guard anchor itself stands per #319. Quiet by contract
    /// (best effort, never throws) — the same <see cref="PfctlQuiet"/> seam the per-destination removes ride; a table
    /// pf already garbage-collected with its last referencing rule fails silently, which is the same drained state.</summary>
    internal void DrainCarveOuts() => (PfctlQuiet ?? MacNetConfig.RunIpcQuiet)("pfctl", PfLeakGuard.CarveTableFlushArgs);

    // ---- traffic-rule app groups (plan macos-app-groups, phase 1: identity + node pinning) -----------------------

    /// <summary>Why an app group cannot take "this device" on macOS yet: the direct verdict needs the local relay of phase 2
    /// (<see cref="IAppLocalEgress"/> below — implemented, but unverified on a real host), which waits for the spike on a macOS 26 host.
    /// One named constant so enabling it is a one-line change (<see cref="AppLocalUnsupported"/> → null).</summary>
    internal const string AppLocalPendingReason = "this device for app groups on macOS is awaiting verification on macOS 26";

    /// <summary>How long a pid's app id is trusted (30 s — pids are reused far sooner than Android uids; plan macos-app-groups).</summary>
    internal const long OwnerTtlMs = 30_000;

    private const int MaxSymlinkDepth = 32; // MAXSYMLINKS (sys/param.h)

    private MacAppInventory? _inventory;
    private Func<AppRoutes>? _appRoutesProvider;   // set by ClientHost.WireAppSplitTunnel; read fresh on every new flow
    private AppFlowGatewayResolver? _flowGateways; // built on the first flow (nothing touches the PCB list before)

    /// <summary>The socket-owner lookup behind <see cref="GatewayFor"/> — test seam (house style, cf. <see cref="ExecutablePathProvider"/>):
    /// tests inject recorded PCB lists and fake pids; production builds the real sysctl + <c>proc_pidpath</c> reader on first use.</summary>
    internal MacSocketOwner? SocketOwner { get; init; }

    /// <summary>Always available: the PCB list and <c>proc_pidpath</c> need no entitlement, kext or Full Disk Access — root suffices,
    /// which the daemon already is.</summary>
    public string? AppSplitUnsupported => null;

    /// <inheritdoc />
    public IAppInventory Inventory => _inventory ??= new MacAppInventory();

    /// <inheritdoc />
    public Func<AppRoutes>? AppRoutesProvider { set => _appRoutesProvider = value; }

    /// <summary>The app groups' routes right now — empty until wired (every app follows the base).</summary>
    internal AppRoutes CurrentAppRoutes() => _appRoutesProvider?.Invoke() ?? AppRoutes.Empty;

    /// <summary>An app group can name its own exit node: the flow's owner is looked up per flow (<see cref="GatewayFor"/>).</summary>
    public string? AppExitNodesUnsupported => null;

    /// <summary>"This device" for app groups is refused (the UI disables it, <c>PUT /api/routing</c> answers 400, and the engine never
    /// starts app mode) until the local relay is verified on a real host.</summary>
    public string? AppLocalUnsupported => AppLocalPendingReason; // set to null once the spike in plan macos-app-groups (https://github.com/idchrono/id-network/issues/1) step 9 passes

    /// <summary>CLI tools have no bundle id — they are app group members by their (symlink-resolved) absolute executable path.</summary>
    public bool AppPaths => true;

    /// <inheritdoc />
    /// <remarks>A bundle id passes through; an absolute path is stored as its real path (every symlink resolved — what
    /// <c>proc_pidpath</c> + <c>realpath</c> report for the running process, so the stored id matches the flow's) and must name an
    /// existing file.</remarks>
    public (string? Id, string? Error) NormalizeAppId(string id) => NormalizeAppId(id, RealPath, File.Exists);

    /// <summary>Pure half of <see cref="NormalizeAppId(string)"/> (tests inject the resolver and the existence probe): ids not starting
    /// with <c>/</c> (bundle ids) pass through; a path → <paramref name="realPath"/>, which must name a file per
    /// <paramref name="isFile"/> → the canonical path; otherwise the PUT's 400 message.</summary>
    internal static (string? Id, string? Error) NormalizeAppId(string id, Func<string, string> realPath, Func<string, bool> isFile)
    {
        if (!id.StartsWith('/'))
        {
            return (id, null);
        }

        string resolved;
        try
        {
            resolved = realPath(id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, $"app “{id}” cannot be resolved on this Mac ({ex.Message})"); // a symlink loop, an unreadable directory
        }

        return isFile(resolved) ? (resolved, null) : (null, $"app “{id}” does not exist on this Mac");
    }

    /// <summary>The real path of <paramref name="path"/>: absolute, with EVERY symlink on it resolved — component by component
    /// (<see cref="FileSystemInfo.ResolveLinkTarget"/> to the final target, whose own directories are resolved again), so
    /// <c>/usr/local/bin/tool</c> → <c>/opt/…/tool</c> and <c>/tmp/x</c> → <c>/private/tmp/x</c> both come out as the kernel names
    /// them. A missing component ends the walk (the rest is kept verbatim — the existence probe then refuses it). Throws
    /// <see cref="IOException"/> on a symlink loop.</summary>
    internal static string RealPath(string path) => RealPath(path, depth: 0);

    private static string RealPath(string path, int depth)
    {
        if (depth > MaxSymlinkDepth)
        {
            throw new IOException($"too many levels of symbolic links resolving {path}");
        }

        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "/";
        var current = root;
        var parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists && info.LinkTarget is null)
            {
                return Path.Combine([current, .. parts[(i + 1)..]]); // nothing more to resolve — the caller's existence probe decides
            }

            if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                current = RealPath(target.FullName, depth + 1); // the target's own directories may be symlinks too (/tmp → /private/tmp)
            }
        }

        return current;
    }

    /// <inheritdoc />
    /// <remarks>Plan macos-app-groups under plan one-routing-table #283: the flow's owner pid from the kernel's PCB list
    /// (<see cref="MacSocketOwner.OwnerPid"/>) and its app id (<see cref="MacSocketOwner.AppsOf"/>: bundle id or real executable
    /// path), inside the shared <see cref="AppFlowGatewayResolver"/> (per-flow cache, owner TTL <see cref="OwnerTtlMs"/>, no lookup
    /// at all while no table row names an app) — the ANSWER is the app; what it does (whose node, out this device, refused) is the
    /// table's. Never throws into the packet path: the resolver turns a failing sysctl or an unknown PCB layout into null + at most
    /// one warning per minute.</remarks>
    public string? AppFor(FlowKey flow) => FlowGateways.AppFor(flow);

    private AppFlowGatewayResolver NewFlowGatewayResolver()
    {
        var owner = SocketOwner ?? new MacSocketOwner();
        return new AppFlowGatewayResolver(ownerOf: owner.OwnerPid, appsOf: owner.AppsOf, routes: CurrentAppRoutes, ownerTtlMs: OwnerTtlMs);
    }

    /// <summary>The flow resolver, built on demand (cheap: nothing touches the PCB list before the first lookup). Every caller gets the
    /// ONE published instance — so the caches never split across racer copies.</summary>
    internal AppFlowGatewayResolver FlowGateways => LazyInitializer.EnsureInitialized(ref _flowGateways, NewFlowGatewayResolver);

    // ---- "this device" for app groups: the local relay (plan macos-app-groups, phase 2 — gated off by AppLocalUnsupported) ----

    private const long ReflectWarnIntervalMs = 60_000;
    private ITun? _tun;
    private MacLocalRelay? _relay; // created by InstallAppDirect (it owns the session's BPF egress), disposed by RemoveAppDirect; Reflect (TUN pump) reads it once per packet
    private long _lastReflectWarnMs = -ReflectWarnIntervalMs; // the first failure always logs (TickCount64 - (-60 s) ≥ 60 s)
    private volatile bool _appDirectInstalled;

    /// <summary>The session's utun — set by <see cref="CreateTun"/>, the target of the reply packets the relay injects (every one
    /// has dst = the session's overlay address; a non-local destination is never relied upon). Test seam: tests inject a recording
    /// <see cref="ITun"/> (a real utun needs root on a Mac).</summary>
    internal ITun? Tun
    {
        get => Volatile.Read(ref _tun);
        set => Volatile.Write(ref _tun, value);
    }

    /// <summary>Whether <see cref="InstallAppDirect"/> succeeded (the termination relay runs) and <see cref="RemoveAppDirect"/>
    /// has not run since. Issue #19: it no longer feeds the doctor's pf verdict — a pf block marks a stale run, never a live
    /// session — it only says whether this process has egress running (and whether an unreadable /etc/pf.conf is worth reporting).</summary>
    internal bool AppDirectInstalled => _appDirectInstalled;

    /// <summary>The running relay (tests) — null outside app mode.</summary>
    internal MacLocalRelay? Relay => Volatile.Read(ref _relay);

    // Test seams (house style, cf. SocketOwner): production resolves the WAN from the server escape route and starts the relay there
    // (it opens the session's BPF device); tests record the calls and inject a fake-egress relay instead (route(8) needs no root but
    // machine-dependent tables, /dev/bpf wants root and a live interface — off a Mac every one of them is a refusal).
    internal Func<IPAddress, string>? WanResolver { get; init; }
    internal Func<string, Action<byte[]>, MacLocalRelay>? RelayFactory { get; init; } // (wan, reply sink) → a started relay
    internal Action? AppDirectRemover { get; init; }
    internal Func<string>? PfConfReader { get; init; }

    /// <inheritdoc />
    /// <remarks>The WAN is the interface the server escape route uses RIGHT NOW (<c>route -n get -inet &lt;server&gt;</c> — app mode
    /// always runs the full-tunnel base, so that host route exists and names the uplink); a <see cref="MacLocalRelay"/> scoped to it
    /// starts (its injected replies go into the session's <see cref="Tun"/>) and owns the session's raw egress on that interface.
    /// No pf rule is installed: issue #19 measured the write-back redirection dead on macOS 26, the relay terminates in userspace.
    /// Only after the relay runs does the resolver answer <c>local</c> for "this device" apps. Idempotent — the engine calls it
    /// again on an overlay-IP change: the running relay is kept (it follows the packets' source address). A failing call leaves
    /// nothing half-started behind (the relay's own constructor disposes its device when opening it fails).</remarks>
    public void InstallAppDirect(TunnelRouting r)
    {
        if (r.ServerIp is not { } server || r.OverlayIp is null)
        {
            throw new Exception("the app-direct relay needs the resolved server IP and the overlay IP");
        }

        if (Volatile.Read(ref _relay) is null)
        {
            var wan = (WanResolver ?? ResolveWanInterface)(server);
            var started = (RelayFactory ?? ((w, reply) => new MacLocalRelay(w, reply)))(wan, WriteRelayReply);
            Volatile.Write(ref _relay, started); // the engine thread is the only writer (install / remove)
        }

        _appDirectInstalled = true; // plan one-routing-table #283: "local" verdicts arrive through the table now — the engine wires this sink (Reflect) as the session's LocalEgress only once this install succeeded, so no verdict can outrun the relay
    }

    /// <inheritdoc />
    /// <remarks>Resolver off first (no new flow is handed over), then the legacy pf block — stripped for sessions of older
    /// versions, cleanup-only: #19 retired the install path, so a block is never written again and <see cref="CleanupRouting"/>
    /// covers a run killed before this call — then the relay, which closes its
    /// egress device, its tap loop, every flow and session. A <see cref="Reflect"/> racing this on the TUN pump still holds the
    /// old relay, whose <see cref="MacLocalRelay.Handle"/> answers <see cref="RelayAction.Dropped"/> once disposed.</remarks>
    public void RemoveAppDirect()
    {
        _appDirectInstalled = false;
        try { (AppDirectRemover ?? PfAppDirect.Remove)(); } catch { /* best effort by contract — cleanup-routing covers a leftover */ }
        try { Interlocked.Exchange(ref _relay, null)?.Dispose(); } catch { /* best effort by contract */ }
    }

    /// <inheritdoc />
    /// <remarks>The relay terminates the packet (<see cref="MacLocalRelay.Handle"/>: synchronous, copies what it keeps); its replies
    /// enter the utun through <see cref="WriteRelayReply"/> — never the reflected packet itself (issue #19: a non-local destination
    /// written back is never delivered, so nothing is ever written back). Never throws: no relay, no TUN or a failed write drops the
    /// packet, logged at most once per minute.</remarks>
    public void Reflect(ReadOnlySpan<byte> packet)
    {
        var relay = Volatile.Read(ref _relay); // once per packet: RemoveAppDirect may swap it out on the engine thread meanwhile
        if (relay is null)
        {
            WarnReflect("no relay in this session");
            return;
        }

        relay.Handle(packet);
    }

    /// <summary>The relay's reply sink: every packet it carries has dst = the session's overlay address (the only destination the
    /// kernel delivers, #19); it enters the utun like an inbound mesh packet (<see cref="MacTun.Write"/>:
    /// <c>UtunFraming</c>'s AF header + one <c>write(2)</c>).</summary>
    private void WriteRelayReply(byte[] packet) => WriteToTun(packet);

    private void WriteToTun(ReadOnlySpan<byte> packet)
    {
        var tun = Tun;
        if (tun is null)
        {
            WarnReflect("no TUN in this session");
            return;
        }

        try
        {
            tun.Write(packet);
        }
        catch (Exception ex)
        {
            WarnReflect(ex.Message);
        }
    }

    private void WarnReflect(string reason)
    {
        try
        {
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastReflectWarnMs);
            if (now - last < ReflectWarnIntervalMs || Interlocked.CompareExchange(ref _lastReflectWarnMs, now, last) != last)
            {
                return; // one line a minute — a dead utun under load must not flood the log
            }

            AppLog.Warn($"app direct: could not hand a packet to the relay or the utun ({reason}) — \"this device\" app flows are dropped meanwhile");
        }
        catch { /* never into the packet path */ }
    }

    /// <summary>The interface the server escape route leaves through (<c>route -n get -inet &lt;server&gt;</c>); throws when it is
    /// missing or names a utun (the escape route is gone — relaying out of it would loop).</summary>
    private static string ResolveWanInterface(IPAddress server)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("the app-direct relay needs macOS (pf) — run it on a Mac");
        }

        var output = Capture("route", $"-n get -inet {server}");
        return MacProbe.EscapeRouteIsPhysical(output) && MacProbe.ParseField(output, "interface") is { } wan
            ? wan
            : throw new Exception($"the escape route to {server} does not leave through a physical interface — cannot relay direct flows");
    }

    public void CleanupRouting()
    {
        (HostStateCleanup ?? CleanupHostState)();
        // Spec #373: the carve-out table is session-scoped kernel state (like the routes it rides with) — drained here
        // under BOTH --keep-leak-guard and a manual cleanup while the guard anchor itself stands per #319; quiet by contract.
        DrainCarveOuts();
        // Spec #322: the DNS half of the crash drain. A leftover com.apple/000.idnet-dns anchor from an older build's
        // pf redirect is flushed (nothing installs it any more), and a killed session's DNS snapshot is restored by name —
        // the previous servers go back BEFORE the state file is deleted, so a host whose resolver is gone stops pointing at it.
        (LegacyDnsAnchorFlush ?? PfDnsRedirect.Remove)();
        (DnsOverrideRemover ?? MacDnsOverride.Remove)(DnsOverrideStatePath);
    }

    /// <summary>Everything <see cref="CleanupRouting"/> drained before spec #322 minus the leak guard — the routing rules,
    /// the pf NAT / app-direct blocks and the per-destination, provider and direct host routes.
    /// Spec #319: the guard anchor (com.apple/000.idnet) is NOT flushed here — every automatic drain runs through CleanupRouting, and a
    /// standing block belongs to a standing connect desire; the manual cleanup-routing lifts it via <see cref="Remove"/> (the
    /// <see cref="IClientPlatform.CleanupLeakGuardDebris"/> default).</summary>
    private void CleanupHostState() { NetConfig.CleanupRouting(); PfNat.Remove(); PfAppDirect.Remove(); LocalExitRouter.CleanupLeftovers(this); DohProviderRoutes.CleanupLeftovers(this); DirectEndpointRoutes.CleanupLeftovers(this); } // + DoH provider host routes (plan client-dns-modes); the exit-NAT anchor and a stale app-direct marker pair a killed run left behind (plan macos-app-groups) and per-destination host routes (plan local-exit-node)

    // ---- leak guard (plan leak-guard-desktop): the runtime pf anchor com.apple/000.idnet (#254). Install loads it and reads
    // it back (a failed read-back flushes it and throws); Remove is the manual guard drain (CleanupRouting never touches it, #319); GuardInstalled reads the anchor from the kernel.
    public void Install(GuardPolicy policy) => PfLeakGuard.Install(policy);
    public void Refresh(GuardPolicy policy) => PfLeakGuard.Install(policy); // the anchor load replaces the previous rules — the utun name follows the live session
    public bool Remove() => PfLeakGuard.Remove(); // spec #349: the verified result rides the seam — false means the anchor read-back still shows the deny
    public bool GuardInstalled => PfLeakGuard.IsInstalled();

    /// <summary>Spec #337: the reset drains routing, pf and the DNS override — all of which need root on macOS (the same
    /// privilege every install here needs). Running as the launchd service or with sudo is the remedy; otherwise the web
    /// action must say so instead of offering a teardown the system will refuse.</summary>
    public string? NetworkResetUnavailableReason =>
        (IsRootProbe?.Invoke() ?? Environment.IsPrivilegedProcess)
            ? null
            : "network settings reset needs root — run the client as its service or with sudo";

    // ---- read-only diagnostics probes (plan diagnostics-doctor-page task 04) -----------------------------------------
    // Observation only: ifconfig/route invocations here never mutate anything (all installs live in MacNetConfig). Parsing is
    // pure and unit-tested off-host in MacProbe — including route(8)'s indented fields, the FM2 trim lesson.

    /// <inheritdoc />
    public DiagProbeResult TunProbe()
    {
        try
        {
            var overlay = MacProbe.FindOverlayAddress(MacProbe.ParseUtnAddresses(Capture("ifconfig", "-a")));
            return overlay is null
                ? new(false, "no utun interface carries an address in the mesh overlay space")
                : new(true, $"'{overlay.Iface}' up with {overlay.Ip}");
        }
        catch (Exception ex)
        {
            return new(false, $"TUN probe failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    /// <remarks>Darwin has no fwmark: loop avoidance is the server's /32 escape route out the physical gateway, so that
    /// host must resolve via en*, not back through a utun. The server IP comes from <paramref name="active"/> when the caller
    /// knows it, else from this instance's captured session context (null on both → nothing verifiable). Issue #19: the pf block
    /// marks a stale run, never a live session — the relay installs no rule, so a surviving pair in /etc/pf.conf fails the probe
    /// with the cleanup-routing note in either mode, and a config without one says nothing
    /// (<see cref="MacProbe.AppDirectVerdict"/>).</remarks>
    public DiagProbeResult RoutingProbe(TunnelRouting? active)
    {
        var escape = EscapeRouteProbe(active);
        string pfConf;
        try
        {
            pfConf = (PfConfReader ?? ReadPfConf)();
        }
        catch (Exception ex)
        {
            return _appDirectInstalled ? new(false, $"{escape.Detail}; cannot read {PfDnsRedirect.PfConfPath}: {ex.Message}") : escape; // only app mode depends on it
        }

        var (ok, note) = MacProbe.AppDirectVerdict(MacProbe.HasAppDirectBlock(pfConf));
        return note is null ? escape : new(escape.Ok && ok, $"{escape.Detail}; {note}");
    }

    private static string ReadPfConf() => File.Exists(PfDnsRedirect.PfConfPath) ? File.ReadAllText(PfDnsRedirect.PfConfPath) : "";

    private DiagProbeResult EscapeRouteProbe(TunnelRouting? active)
    {
        var serverIp = active?.ServerIp ?? _serverIp;
        if (serverIp is null)
        {
            return new(false, "cannot verify the server escape route — no resolved server IP in hand or in session context");
        }

        try
        {
            var output = Capture("route", $"-n get -inet {serverIp}");
            var iface = MacProbe.ParseField(output, "interface");
            if (iface is null)
            {
                return new(false, $"`route -n get -inet {serverIp}` answered without an interface field");
            }

            return MacProbe.EscapeRouteIsPhysical(output)
                ? new(true, $"escape route to {serverIp} exits via '{iface}' (gateway {MacProbe.ParseField(output, "gateway") ?? "?"})")
                : new(false, $"traffic to {serverIp} leaves via '{iface}' — the loop-avoidance escape route is gone (FM2 self-DoS signature)");
        }
        catch (Exception ex)
        {
            return new(false, $"routing probe failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    /// <remarks>#177: <c>route -n get default</c> failing (non-zero exit) IS "no default route" on macOS, so a capture
    /// failure honestly answers false; what the output means is judged by the pure <see cref="MacProbe.HasDefaultRoute"/>.</remarks>
    public bool? HasDefaultRoute()
    {
        try
        {
            return MacProbe.HasDefaultRoute(Capture("route", "-n get default"));
        }
        catch
        {
            return false; // route(8) fails for exactly one thing here: there is no default route to report
        }
    }

    /// <inheritdoc />
    /// <remarks>Issue #254: the guard lives in the <see cref="PfAnchor.GuardName"/> anchor, so the probe reads the live
    /// kernel state instead of the host's file — <c>pfctl -s info</c> for the pf status, <c>pfctl -sr</c> for the main
    /// ruleset's stock <c>anchor "com.apple/*"</c> attachment (an unattached anchor is inert) and
    /// <c>pfctl -a com.apple/000.idnet -s rules</c> for the anchor's own rules. The pure <see cref="MacProbe.ParseGuard"/>
    /// judges those facts. A host <c>/etc/pf.conf</c> that does not parse is observed best-effort and appended to the detail
    /// as HOST state — never as a guard failure, and it never flips the verdict (the anchor is what enforces). A pfctl
    /// failure is reported, not guessed: the probe says what it could not read.</remarks>
    public LeakGuardObserved? LeakGuardProbe(GuardPolicy? expected)
    {
        bool pfEnabled;
        try
        {
            pfEnabled = Capture("pfctl", "-s info").StartsWith("Status: Enabled", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            return new LeakGuardObserved(false, true, $"pfctl -s info failed: {ex.Message}");
        }

        bool anchorAttached;
        try
        {
            anchorAttached = MacProbe.AttachesAppleWildcard(Capture("pfctl", "-sr"));
        }
        catch (Exception ex)
        {
            return new LeakGuardObserved(false, true, $"pfctl -sr failed: cannot verify the guard anchor's attachment ({ex.Message})");
        }

        string anchorRules;
        try
        {
            anchorRules = Capture("pfctl", PfAnchor.ShowRulesArgs(PfAnchor.GuardName));
        }
        catch (Exception ex)
        {
            return new LeakGuardObserved(false, true, $"pfctl {PfAnchor.ShowRulesArgs(PfAnchor.GuardName)} failed: {ex.Message}");
        }

        var (installed, allowListMatches, detail) = MacProbe.ParseGuard(anchorRules, pfEnabled, expected, anchorAttached);

        // Host state, not our failure (issue #254): a best-effort `pfctl -n -f /etc/pf.conf` names the operator's own
        // parse error so the doctor can quote it with the remediation. `-n` never loads the main ruleset, but a `load
        // anchor` inside the host file can still be processed — the probe is read-only observation and never fixes.
        // Only a syntax error counts; the `Use of -f option` warning, an EBUSY and unrelated failures stay silent here.
        try
        {
            Capture("pfctl", $"-n -f {PfDnsRedirect.PfConfPath}");
        }
        catch (Exception ex)
        {
            if (MacProbe.HostConfParseError(ex.Message) is { } parseError)
            {
                detail += $"; host /etc/pf.conf does not parse ({parseError}) — host state, not the guard; validate with `sudo pfctl -n -f {PfDnsRedirect.PfConfPath}`";
            }
        }

        return new LeakGuardObserved(installed, allowListMatches, detail);
    }

    /// <summary>Shared bounded runner for the static spawn helpers (#245) — the instance's <see cref="Runner"/> seam
    /// covers the service-manager calls; these doctor/self-update helpers have no seam and go straight to production.</summary>
    private static readonly ProcessRunner CommandRunner = new();

    /// <summary>#245: the read-only doctor probes (route/ifconfig/pfctl) and the `launchctl print` probe run seconds-scale
    /// — the same bound task 02 put on the equivalent Core probes — so a wedged pfctl/route cannot park a doctor refresh.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Run a read-only command and hand back its stdout; throws with stderr on a nonzero exit (cf. RunTool below —
    /// same failure shape, but capturing output instead of discarding it). A #245 timeout arrives as
    /// <see cref="ProcessTimeoutException"/> naming the hung command and its bound — the doctor's catch around it reads
    /// it as a failed probe, exactly like a nonzero exit.</summary>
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

    /// <summary>The launchd label of this binary's LaunchDaemon — the product installer registers it under exactly this name; kickstart must address the same label or it would restart a ghost.</summary>
    internal const string LaunchDaemonLabel = "network.idnet.mac";

    /// <summary>The <c>launchctl</c> arguments that kill the running daemon job and start it again from its plist in one step (plan client-auto-update) — so a crashed run converges too. Pure: tests assert the exact command without touching launchd.</summary>
    internal static string KickstartCommand(string label) => $"kickstart -k system/{label}";

    /// <summary>The restart after an in-place self-update (plan client-auto-update): when this binary's LaunchDaemon is loaded, kickstart it — otherwise re-exec the new binary with exactly the args that started this process. Pure: tests assert both branches without touching launchd.</summary>
    internal static SelfRestart PlanSelfRestart(string executable, string[] args, bool daemonActive) =>
        daemonActive ? SelfRestart.Service(executable, LaunchDaemonLabel) : SelfRestart.Reexec(executable, args);

    // Test seams (house style, cf. UpdateService's): production keeps the real executable / probe / runner; tests aim installs at throwaway paths and record restarts so CI never touches a live daemon or replaces a running binary.
    internal Func<string?>? ExecutablePathProvider { get; set; }   // where this process thinks its own exe is (tests: a temp-dir copy)
    internal Func<string, bool>? DaemonActiveProbe { get; set; }   // whether the LaunchDaemon for that path is loaded (production: `launchctl print system/<label>`)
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

        var replaceError = SelfInstall.ReplaceExecutable(stagedFile, target); // write-new + chmod 0755 + rename-over (atomic) at the install path
        if (replaceError is not null) { return Task.FromResult<string?>(replaceError); } // a non-root install gets an actionable error, never a crash

        AppLog.Info($"self-update installed at {target}");
        var plan = PlanSelfRestart(target, SelfInstall.OwnArguments(), (DaemonActiveProbe ?? IsDaemonLoaded)(LaunchDaemonLabel));
        return Task.FromResult((RestartRunner ?? RunRestartPlan)(plan)); // the old instance exits itself as part of this — nothing must follow a successful call
    }

    private bool IsDaemonLoaded(string label) // `launchctl print system/<label>` exits 0 only when launchd manages that daemon (the installer's KeepAlive=true means loaded == running); anything else takes the re-exec branch (self-update) or the ensure-start branch (#304)
    {
        try
        {
            // #245 bounded: a hung launchctl must read as "not loaded" (→ re-exec branch), never as a stalled self-update install.
            // #304: through the Runner seam, so install-service probes and writes ride the same injectable runner.
            return Runner.Run("launchctl", ["print", $"system/{label}"], ProbeTimeout).ExitCode == 0;
        }
        catch { return false; } // no launchctl at all (not on macOS) → re-exec branch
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
            try { RunTool("launchctl", KickstartCommand(plan.ServiceName!)); } // -k kills our job (SIGTERM → the graceful handler) and starts it again from the plist — which now points at the replaced binary; if we die mid-wait, launchd has already committed to the restart
            catch (Exception ex) { return $"installed, but could not restart the daemon ({plan.ServiceName}): {ex.Message}"; }

            AppLog.Info($"self-update: restarting via launchctl ({KickstartCommand(plan.ServiceName!)})");
        }

        return null; // installed + restart triggered — the old instance exits itself as part of this
    }

    // ---- root config home pin (issue #453) -----------------------------------------------------------------------

    /// <summary>Root's config home on macOS — the LaunchDaemon's <see cref="ConfigPaths.Directory"/> base. A root run
    /// started through sudo must not resolve the caller's <c>~/.config/idnet</c> (stock sudoers keeps <c>HOME</c>), so
    /// <see cref="PinRootConfigHome"/> points <c>XDG_CONFIG_HOME</c> here for every root run unless it was set on purpose.</summary>
    internal const string RootConfigHome = "/var/root/.config";

    /// <summary>Pins a root process's config home to <see cref="RootConfigHome"/> by setting <c>XDG_CONFIG_HOME</c> —
    /// the one pin that moves <see cref="ConfigPaths"/>, the instance socket and the pf temp directory together (they
    /// all resolve <c>$XDG_CONFIG_HOME/idnet</c>), whatever <c>HOME</c> says. An explicit <c>XDG_CONFIG_HOME</c> (the
    /// operator asked for another directory) or a non-root process wins untouched: both return null and change nothing.</summary>
    internal static string? PinRootConfigHome(bool isRoot)
    {
        if (!isRoot || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")))
        {
            return null;
        }

        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", RootConfigHome);
        return RootConfigHome;
    }

    /// <summary>Issue #453: after the pin a root run reads <see cref="ConfigPaths.Directory"/> from
    /// <c>/var/root/.config/idnet</c> — but an earlier sudo run (before the fix) left its profile in the caller's
    /// <c>~/.config/idnet</c>. The pure check behind the start-up Warn: a hint naming both directories and the copy
    /// command when the caller's directory holds a <c>profiles.json</c> the pinned one does not; null otherwise
    /// (no leftover, nothing to copy, or the caller's home IS root's home — /var/root — which is not a leftover).
    /// Never migrates: the profile is key material, the operator copies it.</summary>
    internal static string? SudoProfileHint(string configDirectory, string? home, Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(home))
        {
            return null;
        }

        var callerProfile = Path.Combine(home!, ".config", "idnet");
        if (string.Equals(callerProfile.TrimEnd(Path.DirectorySeparatorChar), configDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
        {
            return null; // home is /var/root — the pinned directory itself, nothing was left behind elsewhere
        }

        if (!fileExists(Path.Combine(callerProfile, "profiles.json")) || fileExists(Path.Combine(configDirectory, "profiles.json")))
        {
            return null;
        }

        return $"a profile was left in {callerProfile} by an earlier sudo run — this root run uses {configDirectory}; copy it with: sudo cp {callerProfile}/profiles.json {configDirectory}/profiles.json";
    }

    // ---- service install / uninstall (spec #215) --------------------------------------------------------------

    /// <summary>The canonical installed name — the product installs every macOS client under exactly this name, so the
    /// self-update's kickstart label keeps addressing the same daemon.</summary>
    internal const string InstalledBinaryName = "idnet-client-mac";

    /// <summary>Where the plist goes (a temp dir in tests).</summary>
    internal string PlistDirectory => PlistDirectoryOverride ?? LaunchDaemon.Directory;

    internal string? PlistDirectoryOverride { get; set; }

    /// <summary>The shared <c>/etc/idnet</c> directory the old installer kept optional config in (purged by
    /// <c>uninstall-service --purge-data</c>).</summary>
    internal string EtcIdnetDirectory => EtcIdnetDirectoryOverride ?? "/etc/idnet";

    internal string? EtcIdnetDirectoryOverride { get; set; }

    /// <summary>The shared sysctl config the exit-gateway role appends its forwarding line to (a temp path in tests).</summary>
    internal string SysctlConfPath => SysctlConfPathOverride ?? "/etc/sysctl.conf";

    internal string? SysctlConfPathOverride { get; set; }

    /// <summary>The client's per-machine state directory (<see cref="ConfigPaths.Directory"/>) — a seam for tests.</summary>
    internal Func<string>? StateDirectoryProvider { get; set; }

    /// <summary>Whether this process runs as root (production: <see cref="Environment.IsPrivilegedProcess"/>).</summary>
    internal Func<bool>? IsRootProbe { get; set; }

    /// <summary>This binary's build stamp — <see cref="AppVersion.Current"/> in production; a pinned value in tests.</summary>
    internal Func<string>? CurrentVersionProvider { get; set; }

    /// <summary>The runner behind every launchctl/helper call — tests record instead of executing.</summary>
    internal IProcessRunner? ServiceRunner { get; set; }

    /// <summary>The uninstall's best-effort host-state drain (#319): production <see cref="DrainUninstallRouting"/>
    /// (routing/DNS half, then the pf leak-guard lift — never throws); tests record the call instead of touching the
    /// machine's routing and firewall state (cf. the Linux/Windows installers' <c>RoutingDrain</c> seam).</summary>
    internal Action? RoutingDrain { get; set; }

    /// <summary>The production <see cref="RoutingDrain"/> body: <see cref="CleanupRouting"/> drains the routing/DNS
    /// state first, then the pf guard goes — uninstall ends the connect desire, so the standing block leaves with the
    /// service, exactly like the manual <c>cleanup-routing</c> remedy (#319).</summary>
    private void DrainUninstallRouting()
    {
        CleanupRouting();
        Remove(); // ILeakGuard.Remove → PfLeakGuard.Remove(): best effort by contract, never throws
    }

    private IProcessRunner Runner => ServiceRunner ??= new ProcessRunner();

    /// <summary>Pause between the teardown polls of <see cref="WaitDaemonGone"/> — production 200 ms, tests pause nowhere
    /// (the house seam of Windows' StopPause / the server's WaitPause).</summary>
    internal Action? DaemonGonePause { get; set; }

    /// <summary>The LaunchDaemon's loaded state, install-side: the SAME probe seam self-update uses
    /// (<see cref="DaemonActiveProbe"/> over <see cref="IsDaemonLoaded"/>) — #304: no parallel probe.</summary>
    private bool DaemonLoaded(string label) => (DaemonActiveProbe ?? IsDaemonLoaded)(label);

    private string StateDirectory => (StateDirectoryProvider ?? (() => ConfigPaths.Directory))();

    private string CurrentVersion => (CurrentVersionProvider ?? (() => AppVersion.Current))();

    private string LabelFor(ServiceUninstallOptions o) => LabelFor(o.UnitOverride);

    private string LabelFor(ServiceInstallOptions o) => LabelFor(o.UnitOverride);

    private string LabelFor(string? unitOverride) =>
        string.IsNullOrWhiteSpace(unitOverride) ? LaunchDaemonLabel : unitOverride!;

    private string PlistFor(string label) => Path.Combine(PlistDirectory, label + ".plist");

    /// <inheritdoc />
    public Task<ServiceInstallResult> InstallServiceAsync(ServiceInstallOptions o, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var label = LabelFor(o);
        var prefix = string.IsNullOrWhiteSpace(o.Prefix) ? "/usr/local/bin" : o.Prefix!;
        var target = Path.Combine(prefix, InstalledBinaryName);
        var plistPath = PlistFor(label);
        var serviceArgs = ServiceInstallArgs.Build(o);
        var descriptor = new ServiceDescriptor
        {
            Name = label,
            Description = "idnet desktop client (macOS)",
            ExecPath = target,
            ExecArgs = serviceArgs,
            StandardOutPath = "/var/log/idnet-client-mac.out.log",
            StandardErrorPath = "/var/log/idnet-client-mac.err.log",
            ExitTimeOut = ExitTimeOutSeconds,
        };
        var plistText = LaunchDaemon.RenderPlist(descriptor);
        var source = ExecutablePathProvider?.Invoke() ?? SelfInstall.CurrentExecutablePath();
        if (source is null || !File.Exists(source))
        {
            return Task.FromResult(ServiceInstallResult.Fail("cannot determine this process's executable path — download the client again from the latest release at https://github.com/idchrono/id-network/releases/latest"));
        }

        if (o.DryRun)
        {
            var plan = new List<string>
            {
                $"+ install -m 0755 '{source}' '{target}'",
                $"+ write {plistPath}:",
            };
            plan.AddRange(plistText.TrimEnd('\n').Split('\n').Select(l => "    " + l));
            if (o.ExitNode)
            {
                plan.Add($"+ append {SysctlConfPath} -> net.inet.ip.forwarding=1 && sysctl -w net.inet.ip.forwarding=1");
            }

            plan.Add($"+ launchctl bootout system/{label} (best effort) && launchctl bootstrap system {plistPath}");
            if (File.Exists(plistPath) && !DaemonLoaded(label))
            {
                plan.Add($"+ ensure started: {label} is not loaded — the bootstrap above starts it"); // #304: the plan names the ensure-start step
            }

            return Task.FromResult(ServiceInstallResult.Success([.. plan]));
        }

        if (!(IsRootProbe?.Invoke() ?? Environment.IsPrivilegedProcess))
        {
            return Task.FromResult(ServiceInstallResult.Fail("must run as root (use sudo), or --dry-run to preview."));
        }

        var lines = new List<string>();
        try
        {
            if (File.Exists(plistPath))
            {
                // UPDATE IN PLACE: plist and its arguments stay untouched (spec #215).
                var installed = ReadInstalledVersion(target);
                var comparison = installed is null ? 1 : AppVersion.Compare(CurrentVersion, installed);
                if (installed is not null && comparison < 0 && !o.Force)
                {
                    return Task.FromResult(ServiceInstallResult.Fail($"refusing to downgrade: the installed client is v{installed}, this binary is v{CurrentVersion} — pass --force to reinstall"));
                }

                if (installed is not null && comparison == 0 && !o.Force)
                {
                    // #304: same version is not the same as RUNNING — probe launchd before claiming anything,
                    // and never print a success line that leaves a down daemon down.
                    if (DaemonLoaded(label))
                    {
                        return Task.FromResult(ServiceInstallResult.Success(
                            $"already up to date (v{installed}) — service is running",
                            $"status: sudo launchctl print system/{label}"));
                    }

                    var ensureError = BootstrapVerified(label);
                    if (ensureError is not null)
                    {
                        return Task.FromResult(ServiceInstallResult.Fail(ensureError));
                    }

                    return Task.FromResult(ServiceInstallResult.Success(
                        $"already up to date (v{installed}) — service was not loaded; started it",
                        $"status: sudo launchctl print system/{label}"));
                }

                lines.Add($"stopping {label}");
                var stopError = RunServiceTool("launchctl", ["bootout", $"system/{label}"], bestEffort: true);
                if (stopError is not null)
                {
                    lines.Add($"note: {stopError} — continuing");
                }

                // #304: bootout is asynchronous — bootstrap while the old instance still runs its graceful teardown answers
                // "Bootstrap failed: 5" and leaves the node offline on the new binary. Wait out the plist's own ExitTimeOut.
                var gone = WaitDaemonGone(label);
                if (!gone)
                {
                    // The bound is a poll budget (DaemonGoneWaitAttempts × DaemonGonePollMs, each probe its own ProbeTimeout),
                    // so the note names what actually ran out, never a wall clock it cannot promise.
                    lines.Add($"note: {label} was still registered after {DaemonGoneWaitAttempts} launchctl probes — continuing");
                }

                var replaceError = SelfInstall.ReplaceExecutable(source, target);
                if (replaceError is not null)
                {
                    var restartAfterFailure = Bootstrap(label);
                    var suffix = restartAfterFailure is null
                        ? "the previous binary was kept and the daemon was restarted."
                        : $"the daemon could not be restarted — run 'sudo launchctl bootstrap system {PlistFor(label)}'.";
                    return Task.FromResult(ServiceInstallResult.Fail($"{replaceError} — {suffix}"));
                }

                var bootstrapError = BootstrapVerified(label);
                if (bootstrapError is not null)
                {
                    return Task.FromResult(ServiceInstallResult.Fail(gone
                        ? bootstrapError
                        : $"{label} was still registered after {DaemonGoneWaitAttempts} launchctl probes; {bootstrapError}"));
                }

                var exitError = EnsureExitNodePersistence(o.ExitNode);
                if (exitError is not null)
                {
                    lines.Add($"note: {exitError}"); // the update itself succeeded; forwarding may not survive a reboot
                }

                lines.Add($"updated to v{CurrentVersion} and restarted {label}.");
                return Task.FromResult(ServiceInstallResult.Success([.. lines]));
            }

            ServiceFiles.CopyExecutable(source, target);
            ServiceFiles.EnsureDirectory(PlistDirectory);
            ServiceFiles.WriteSecretFile(plistPath, plistText); // #277: born 0600 root — the plist can carry the one-time --config join token until the first import scrubs it
            var exitPersistError = EnsureExitNodePersistence(o.ExitNode);
            if (exitPersistError is not null)
            {
                return Task.FromResult(ServiceInstallResult.Fail(exitPersistError));
            }

            var startError = Bootstrap(label);
            if (startError is not null)
            {
                return Task.FromResult(ServiceInstallResult.Fail(startError));
            }

            lines.Add($"installed {target} and loaded {label} as root.");
            lines.AddRange([
                $"status : sudo launchctl print system/{label}",
                $"logs   : sudo tail -f /var/log/idnet-client-mac.err.log",
                $"stop   : sudo launchctl bootout system/{label}",
                "remove : sudo idnet-client-mac uninstall-service",
                o.WebPort is { } port
                    // #321 item 12: FormatWebUiBanner never prints a generated token — it is persisted 0600 to <config dir>/web-token
                    ? $"web ui : open http://127.0.0.1:{port}/ — the token is in {Path.Combine(StateDirectory, "web-token")} (upload it as ?token=)"
                    : "web ui : disabled (--web off)",
            ]);
            return Task.FromResult(ServiceInstallResult.Success([.. lines]));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ServiceInstallResult.Fail($"install failed: {ex.Message}"));
        }
    }

    /// <inheritdoc />
    public Task<ServiceInstallResult> UninstallServiceAsync(ServiceUninstallOptions o, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var label = LabelFor(o);
        var prefix = string.IsNullOrWhiteSpace(o.Prefix) ? "/usr/local/bin" : o.Prefix!;
        var target = Path.Combine(prefix, InstalledBinaryName);
        var plistPath = PlistFor(label);

        if (o.DryRun)
        {
            var plan = new List<string>
            {
                $"+ launchctl bootout system/{label} (best effort)",
                "+ cleanup-routing + pf leak-guard removal (drain the routing/DNS host state this service owns, then lift the standing block — #319)",
                $"+ strip the idnet-marked exit-node block from {SysctlConfPath} + sysctl -w net.inet.ip.forwarding=0 (only the marked block — an unmarked forwarding line is kept, #319)",
                $"+ rm -f {plistPath}",
                $"+ rm -f {target}",
                o.PurgeData ? $"+ rm -rf {EtcIdnetDirectory} {StateDirectory}" : $"+ keep {StateDirectory} (pass --purge-data to delete it)",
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
            RunServiceTool("launchctl", ["bootout", $"system/{label}"], bestEffort: true);

            // #319: the drain must not run while the old daemon is still dialing — wait out the plist's own
            // ExitTimeOut first, the same bounded teardown wait the update path learned in #304.
            if (!WaitDaemonGone(label))
            {
                lines.Add($"note: {label} was still registered after {DaemonGoneWaitAttempts} launchctl probes — continuing");
            }

            // #319: uninstall ends the connect desire — drain the routing/DNS state the service owns and lift the
            // standing pf guard before anything is deleted. Best effort by contract (the seam's production body never
            // throws): uninstall must not leave the host blocked or routed through a gone binary.
            (RoutingDrain ?? DrainUninstallRouting)();
            lines.Add("drained the routing/DNS state and removed the leak guard (cleanup-routing + pf guard block).");

            // #319: the exit-gateway's persisted forwarding leaves with the product — but ONLY the block this
            // installer marked; an unmarked line is somebody else's host policy and is kept untouched.
            RevertExitNodeForwarding(lines);

            if (File.Exists(plistPath))
            {
                File.Delete(plistPath);
            }

            if (File.Exists(target))
            {
                File.Delete(target);
            }

            lines.Add($"removed {label} and {target}.");
            if (o.PurgeData)
            {
                TryDeleteDirectory(EtcIdnetDirectory);
                TryDeleteDirectory(StateDirectory);
                lines.Add($"purged {EtcIdnetDirectory} and {StateDirectory}.");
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

    /// <summary>The ownership mark <see cref="EnsureExitNodePersistence"/> writes above the forwarding line — the only
    /// proof <c>uninstall-service</c> has that the setting is idnet's and may be reverted (#319: never undo an admin's
    /// own line). Tests read the constant for the exact bytes.</summary>
    internal const string ExitNodeSysctlMarker = "# idnet exit-node — managed by idnet-client-mac install-service";

    /// <summary>The exit-gateway's persisted forwarding line (<see cref="EnsureExitNodePersistence"/>).</summary>
    internal const string ExitNodeForwardingLine = "net.inet.ip.forwarding=1";

    /// <summary>Persists IPv4 forwarding for the exit-gateway role (<c>--exit-node</c>): appends the marked block —
    /// <see cref="ExitNodeSysctlMarker"/> + <see cref="ExitNodeForwardingLine"/> — to the shared
    /// <c>/etc/sysctl.conf</c> (macOS has no sysctl.d), once and never next to an unmarked forwarding line, then
    /// applies it at runtime, best effort — what the retired installer did (#319: the mark is what makes the
    /// uninstall's revert ownership-gated).</summary>
    private string? EnsureExitNodePersistence(bool exitNode)
    {
        if (!exitNode)
        {
            return null;
        }

        try
        {
            var existing = File.Exists(SysctlConfPath) ? File.ReadAllText(SysctlConfPath) : "";
            if (ShouldAppendExitNodeBlock(existing))
            {
                var dir = Path.GetDirectoryName(SysctlConfPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.AppendAllText(SysctlConfPath, $"{ExitNodeSysctlMarker}\n{ExitNodeForwardingLine}\n");
            }
        }
        catch (Exception ex)
        {
            return $"could not persist ip forwarding in {SysctlConfPath}: {ex.Message}";
        }

        RunServiceTool("sysctl", ["-w", "net.inet.ip.forwarding=1"], bestEffort: true);
        return null;
    }

    /// <summary>Pure append decision (#319): the marked block goes in exactly ONCE (idnet's mark already present → no
    /// second block) and NEVER next to an UNMARKED forwarding line — that line is another owner's setting; a second
    /// one would double the file and make the uninstall's revert ambiguous.</summary>
    private static bool ShouldAppendExitNodeBlock(string text) =>
        !text.Split('\n').Any(l => l.Trim() == ExitNodeSysctlMarker) && !HasUnmarkedForwardingLine(text);

    /// <summary>Whether the file holds a <see cref="ExitNodeForwardingLine"/> that does NOT sit directly below
    /// idnet's mark — an admin's (or an older build's) own line.</summary>
    private static bool HasUnmarkedForwardingLine(string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim() == ExitNodeForwardingLine && (i == 0 || lines[i - 1].Trim() != ExitNodeSysctlMarker))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Pure half of <see cref="RevertExitNodeForwarding"/>: drops idnet's marked pair — the mark line and the
    /// forwarding line directly below it — and keeps everything else byte-for-byte, including any unmarked copy of
    /// the forwarding line. The text is returned with its line structure intact (trailing newline preserved).</summary>
    private static (string Text, bool RemovedMarkedBlock) RemoveMarkedExitNodeBlock(string text)
    {
        var input = text.Split('\n');
        var kept = new List<string>(input.Length);
        var removed = false;
        for (var i = 0; i < input.Length; i++)
        {
            if (input[i].Trim() == ExitNodeSysctlMarker)
            {
                removed = true;
                if (i + 1 < input.Length && input[i + 1].Trim() == ExitNodeForwardingLine)
                {
                    i++; // the marked pair leaves together
                }

                continue;
            }

            kept.Add(input[i]);
        }

        return (string.Join("\n", kept), removed);
    }

    /// <summary>#319: the ownership-gated inverse of <see cref="EnsureExitNodePersistence"/> at uninstall — removes
    /// the marked pair from <see cref="SysctlConfPath"/> and only then calls <c>sysctl -w net.inet.ip.forwarding=0</c>;
    /// an unmarked forwarding line is another owner's host policy, so it is kept with a note and forwarding is NOT
    /// touched. Never throws — a failing rewrite is reported as a note, uninstall still proceeds.</summary>
    private void RevertExitNodeForwarding(List<string> lines)
    {
        try
        {
            if (!File.Exists(SysctlConfPath))
            {
                return;
            }

            var text = File.ReadAllText(SysctlConfPath);
            var (keptText, removedMarked) = RemoveMarkedExitNodeBlock(text);
            if (removedMarked)
            {
                File.WriteAllText(SysctlConfPath, keptText);
                RunServiceTool("sysctl", ["-w", "net.inet.ip.forwarding=0"], bestEffort: true);
                lines.Add($"removed the idnet exit-node block from {SysctlConfPath} and reverted net.inet.ip.forwarding.");
            }
            else if (HasUnmarkedForwardingLine(text))
            {
                lines.Add($"note: {SysctlConfPath} holds net.inet.ip.forwarding=1 without an idnet mark — kept it, forwarding left as its owner set it.");
            }
        }
        catch (Exception ex)
        {
            lines.Add($"note: could not rewrite {SysctlConfPath}: {ex.Message}");
        }
    }

    /// <summary>Bootstraps the daemon, falling back to the legacy <c>launchctl load -w</c> (the old installer's chain).</summary>
    private string? Bootstrap(string label)
    {
        var plistPath = PlistFor(label);
        var bootstrap = RunServiceTool("launchctl", ["bootstrap", "system", plistPath], bestEffort: true);
        if (bootstrap is null)
        {
            return null;
        }

        var load = RunServiceTool("launchctl", ["load", "-w", plistPath]);
        return load is null ? null : $"{bootstrap}; legacy fallback: {load}";
    }

    /// <summary>The launchd teardown grace written into every plist — and the bound <see cref="WaitDaemonGone"/> mirrors (#304).</summary>
    private const int ExitTimeOutSeconds = 10;

    /// <summary>One teardown poll's interval (cf. the server's <c>WaitActive</c>: 10 × 200 ms).</summary>
    private const int DaemonGonePollMs = 200;

    /// <summary>The wait's poll budget, counted from the plist's own <c>ExitTimeOut</c>: that many seconds worth of 200 ms
    /// probes. A poll count, not a wall clock — every probe carries its own <c>ProbeTimeout</c> (#304).</summary>
    private const int DaemonGoneWaitAttempts = ExitTimeOutSeconds * 1000 / DaemonGonePollMs;

    /// <summary>Waits (bounded) for launchd to let go of a booted-out job before it is bootstrapped again (#304) —
    /// a still-registered job answers <c>Bootstrap failed: 5</c>. False means the deadline passed with launchd still
    /// holding it: the caller proceeds anyway and reports that honestly (cf. Windows' <c>WaitServiceStopped</c>).</summary>
    private bool WaitDaemonGone(string label)
    {
        for (var attempt = 0; attempt < DaemonGoneWaitAttempts; attempt++)
        {
            if (!DaemonLoaded(label))
            {
                return true;
            }

            (DaemonGonePause ?? (() => Thread.Sleep(DaemonGonePollMs)))();
        }

        return !DaemonLoaded(label); // one last look: the job may have left during the final pause
    }

    /// <summary><see cref="Bootstrap"/> plus the state probe (#304): only when launchd reports the job loaded afterwards.
    /// The error carries the failed call's detail AND the exact manual command the operator can run.</summary>
    private string? BootstrapVerified(string label)
    {
        var error = Bootstrap(label);
        if (error is not null)
        {
            return $"{error} — run 'sudo launchctl bootstrap system {PlistFor(label)}'";
        }

        return DaemonLoaded(label)
            ? null
            : $"launchd still reports system/{label} not loaded after bootstrap — run 'sudo launchctl bootstrap system {PlistFor(label)}'";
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
            var plistDir = PlistDirectory;
            if (!Directory.Exists(plistDir))
            {
                return;
            }

            foreach (var plistPath in Directory.EnumerateFiles(plistDir, "*.plist"))
            {
                string plistText;
                try
                {
                    plistText = File.ReadAllText(plistPath);
                }
                catch
                {
                    continue; // unreadable (or just deleted) — not a plist of this binary as far as we can see
                }

                if (!PlistRunsExecutable(plistText, self) || StripConfigFromPlist(plistText) is not { } scrubbed)
                {
                    continue; // not this binary's plist — a custom --label counts too (#277) — or no --config: no churn
                }

                ServiceFiles.WriteSecretFile(plistPath, scrubbed); // the running daemon keeps its argv; the scrubbed plist loads next boot (#277)
            }
        }
        catch
        {
            // best-effort defence in depth (#277): the token is one-time with a 10-min TTL and the plist is already
            // 0600 root — a failed scrub is never a daemon-start failure.
        }
    }

    /// <summary>Drops the <c>--config</c> ProgramArguments entry and the value line right after it — the renderer
    /// writes one escaped <c>&lt;string&gt;</c> per argument (<see cref="IdNet.Core.Install.LaunchDaemon"/>), and
    /// <c>--config</c> itself carries no escapable character. Null when it is not there.</summary>
    internal static string? StripConfigFromPlist(string plistText)
    {
        var lines = plistText.Split('\n');
        var index = Array.IndexOf(lines, "        <string>--config</string>");
        if (index < 0 || index + 1 >= lines.Length)
        {
            return null;
        }

        var kept = new List<string>(lines.Length - 2);
        for (var i = 0; i < lines.Length; i++)
        {
            if (i == index || i == index + 1)
            {
                continue; // flag and value leave the plist together (#277)
            }

            kept.Add(lines[i]);
        }

        return string.Join('\n', kept);
    }

    /// <summary>True when the plist's <c>ProgramArguments</c> runs <paramref name="executable"/>: the array's first
    /// <c>&lt;string&gt;</c> entry, XML-un-escaped (the renderer escapes per <see cref="LaunchDaemon"/>), full-path-compared
    /// ordinal — the scrub discovers plists by what they RUN, so a custom <c>--label NAME</c> is found as well as the
    /// canonical one (#277); a plist without that entry never matches.</summary>
    private static bool PlistRunsExecutable(string plistText, string executable)
    {
        var lines = plistText.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim() != "<key>ProgramArguments</key>")
            {
                continue;
            }

            for (var j = i + 1; j < lines.Length; j++)
            {
                var line = lines[j].Trim();
                if (line.StartsWith("<string>", StringComparison.Ordinal) && line.EndsWith("</string>", StringComparison.Ordinal))
                {
                    return string.Equals(Path.GetFullPath(UnescapePlist(line[8..^9])), executable, StringComparison.Ordinal);
                }

                if (line == "</array>")
                {
                    return false;
                }
            }
        }

        return false;
    }

    /// <summary>The inverse of <see cref="LaunchDaemon.Escape"/> — a plist string value back to the raw argument.</summary>
    private static string UnescapePlist(string value) => value
        .Replace("&quot;", "\"", StringComparison.Ordinal)
        .Replace("&apos;", "'", StringComparison.Ordinal)
        .Replace("&lt;", "<", StringComparison.Ordinal)
        .Replace("&gt;", ">", StringComparison.Ordinal)
        .Replace("&amp;", "&", StringComparison.Ordinal);

    private string? RunServiceTool(string fileName, IReadOnlyList<string> args, bool bestEffort = false)
    {
        try
        {
            var result = Runner.Run(fileName, args);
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

    private static void RunTool(string fileName, string arguments) // throws with stderr when it fails (cf. NetConfig.RunIpc — one helper so both fail the same way); #245: the default bound — a hung launchctl surfaces as ProcessTimeoutException naming command + bound
    {
        var result = CommandRunner.Run(fileName, ProcessRunner.SplitArguments(arguments));
        if (result.ExitCode != 0)
        {
            throw new Exception($"`{fileName} {arguments}` failed: {result.StandardError.Trim()}");
        }
    }
}
