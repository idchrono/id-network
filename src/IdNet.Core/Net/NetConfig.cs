using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using IdNet.Core.Mesh;

namespace IdNet.Core.Net;

/// <summary>Policy-routing constants shared by full-tunnel setup/teardown. idnet's own SO_MARK'd sockets use the
/// main table; all other traffic uses <see cref="Table"/> (default via TUN). Used by <see cref="SetupFullTunnel"/>
/// and by clients' crash-recovery (<c>cleanup-routing</c>).</summary>
/// <remarks>The <c>ip rule</c> order (plan full-tunnel-app-domain-rules), first match wins:
/// 96 LAN bypass → 97 selected apps → 98 direct domain carve-outs → 99 idnet's own sockets → 100 catch-all (TUN base) or
/// per-domain into-tunnel /32s (LOCAL base) → 101 advertised LAN subnets. So a selected app beats a domain rule that says
/// "this device", while the LAN stays physical for every app.</remarks>
public static class Rt
{
    public const int Table = 200;

    /// <summary>LAN bypass (<c>to &lt;LocalSubnet&gt; lookup main</c>): the first idnet slot, so the LAN stays on the physical
    /// interface for every app — selected apps included (their rule at <see cref="PrioAppTunnel"/> comes after).</summary>
    public const int PrioLanBypass = 96;

    /// <summary>The selected apps' rule (plan linux-per-app-split-tunnel, re-slotted by plan full-tunnel-app-domain-rules):
    /// <c>fwmark <see cref="AppMark"/> lookup <see cref="Table"/></c>. Independent of the base — installed for the whole session
    /// when the allowlist is non-empty, next to either the prio-100 catch-all (TUN base) or the LOCAL base. Before the direct
    /// carve-outs at <see cref="PrioDirect"/> so a selected app enters the tunnel even for a domain whose rule says "this device".
    /// Every add/delete carries the fwmark selector.</summary>
    public const int PrioAppTunnel = 97;

    /// <summary>Per-destination direct carve-outs (<c>to &lt;ip&gt;/32 lookup main</c>) — TUN-default mode, for domains whose rule
    /// says local: first match beats the catch-all at <see cref="PrioTunnel"/>, but not a selected app (<see cref="PrioAppTunnel"/>).</summary>
    public const int PrioDirect = 98;

    public const int PrioMarked = 99;   // fwmark rule: idnet's own traffic -> main table (loop avoidance)
    public const int PrioTunnel = 100;  // all other traffic -> tunnel table

    /// <summary>Into-tunnel rules for ADVERTISED LAN subnets in LOCAL-default mode (plan exit-node-lan-access) — alone in this slot
    /// since the app rule moved to <see cref="PrioAppTunnel"/>. Its own slot, deliberately: it must sit AFTER the fwmark rule so idnet's
    /// own sockets keep their loop-avoidance escape, and it must NOT share priority 100 — <see cref="NetConfig.InstallGlobalTunnelDefault"/>/<see cref="NetConfig.RemoveGlobalTunnelDefault"/> delete "the first" rule at that priority without a selector, which would eat a subnet rule (or leave the catch-all behind) on a live mode switch.</summary>
    public const int PrioTunnelSubnet = 101;

    /// <summary>Where older builds put the LAN bypass (shared with the direct carve-outs) — deleted for crash recovery only.</summary>
    public const int LegacyPrioLanBypass = 98;

    /// <summary>Where older builds put the app rule (shared with the advertised-subnet rules) — deleted, always with the fwmark
    /// selector, for crash recovery only.</summary>
    public const int LegacyPrioAppTunnel = 101;

    /// <summary>Packet/connection mark of the selected apps' traffic (plan linux-per-app-split-tunnel) — "IE", next to
    /// idnet's own socket mark <see cref="MeshNode.SocketMark"/> (0x4944, "ID"), which it must never overwrite.</summary>
    public const int AppMark = 0x4945;
}

/// <summary>One external command of a Linux app-mode command list (plan linux-per-app-split-tunnel) — pure data, so the
/// lists are asserted exactly in tests and executed by <see cref="NetConfig.RunAll"/>. <see cref="Quiet"/> = best effort
/// (create-if-missing, teardown); <see cref="Check"/> = the <c>-C</c> probe of a check-then-insert hook (the command is
/// skipped when the probe succeeds, so a re-run after a crash never duplicates a jump); <see cref="Stdin"/> = the payload of
/// an <c>iptables-restore</c>; <see cref="UntilFails"/> = repeat the (quiet) command until it fails — drains every rule a
/// selector-less <c>ip rule del priority N</c> matches, one per run (crash recovery of an idnet-owned slot).</summary>
public sealed record NetCommand(string Tool, string Arguments, bool Quiet = false, string? Check = null, string? Stdin = null, bool UntilFails = false)
{
    public override string ToString() => $"{Tool} {Arguments}";
}

/// <summary>Kernel-networking glue shared by the Linux client and the desktop app: address the TUN, route the
/// overlay subnet through it, and install/tear down full-tunnel policy routing. Requires CAP_NET_ADMIN
/// (root, or the binary carries cap_net_admin). All <c>ip</c> invocations run through one helper so both
/// binaries fail the same way with the same actionable errors.</summary>
public static class NetConfig
{
    /// <summary>Address the TUN and route the joined network's overlay subnet through it. The subnet comes from
    /// the server's Registered reply (per-network CIDR); the legacy default is 100.64.0.0/16. TUN is layer-3, so one
    /// route for the whole subnet — no ARP. Dispatches to <see cref="MacNetConfig"/> on macOS (ifconfig/route).
    /// <paramref name="mtu"/> defaults to 1400.</summary>
    public static void ConfigureInterface(string iface, IPAddress ip, string subnet = "100.64.0.0/16", int mtu = 1400)
    {
        if (OperatingSystem.IsMacOS()) { MacNetConfig.ConfigureInterface(iface, ip, subnet); return; }
        RunIpc($"addr add {ip}/{Prefix(subnet)} dev {iface}");
        RunIpc($"link set {iface} up mtu {mtu}");
        RunIpc($"route replace {subnet} dev {iface}");
    }

    /// <summary>Prefix length of a CIDR ("100.64.0.0/16" → 16); tolerant of a bare address (defaults to 16, the legacy mesh).</summary>
    public static int Prefix(string subnetCidr)
    {
        var slash = subnetCidr.IndexOf('/');
        if (slash >= 0 && slash + 1 < subnetCidr.Length && int.TryParse(subnetCidr[(slash + 1)..], out var p))
        {
            return p;
        }

        return 16;
    }

    /// <summary>Full tunnel: route ALL non-idnet traffic out through an advertised exit gateway via policy routing.
    /// Installs a default route in <see cref="Rt.Table"/> via the TUN plus an fwmark rule so idnet's own
    /// control/data-plane traffic (stamped by <see cref="MeshNode.SocketMark"/>) escapes to the real gateway
    /// instead of looping. Idempotent — clears any rules left by a previous run first. On macOS (no fwmark) the
    /// resolved <paramref name="serverIp"/> is required so the server can be carved back out of the tunnel.
    /// <paramref name="localSubnets"/> are CIDRs that must stay on the physical interface (LAN bypass).</summary>
    public static void SetupFullTunnel(string iface, IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null, IPAddress? overlayIp = null)
    {
        if (OperatingSystem.IsMacOS())
        {
            if (serverIp is null)
            {
                throw new Exception("full tunnel on macOS needs the resolved server IP (for the loop-avoidance escape route)");
            }

            if (overlayIp is null)
            {
                throw new Exception("full tunnel on macOS needs the overlay IP (macOS 26 route(8) no longer accepts interface names as gateways)");
            }

            MacNetConfig.SetupFullTunnel(iface, serverIp, overlayIp, localSubnets);
            return;
        }
        TeardownFullTunnel(); // so 'add' is idempotent after a crashed run
        RunIpc($"route replace 100.64.0.0/16 dev {iface} table {Rt.Table}");
        RunIpc($"route replace default dev {iface} table {Rt.Table}");
        InstallLanBypass(localSubnets);
        RunIpc($"rule add fwmark {MeshNode.SocketMark}/0xffffffff priority {Rt.PrioMarked} lookup main");
        RunIpc($"rule add priority {Rt.PrioTunnel} lookup {Rt.Table}");
    }

    public static void TeardownFullTunnel(IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null)
    {
        if (OperatingSystem.IsMacOS()) { MacNetConfig.TeardownFullTunnel(serverIp, localSubnets); return; }
        RunIpcQuiet($"rule del priority {Rt.PrioMarked}");
        RunIpcQuiet($"rule del priority {Rt.PrioTunnel}");
        RunAll(LanBypassTeardownCommands(localSubnets)); // the current slot AND an older build's (crash recovery) — all best effort
        RunIpcQuiet($"route flush table {Rt.Table}");
    }

    // ---- local exit node: per-destination routing (plan local-exit-node) ------------------------------------

    /// <summary>The LOCAL-default session base: a full tunnel MINUS the global default-via-tunnel rule — everything exits
    /// directly, only per-destination into-tunnel routes (<see cref="AddTunnelRoute"/>) enter the mesh. Idempotent like
    /// <see cref="SetupFullTunnel"/> (clears any state left by a previous run first). LAN bypass rules are deliberately NOT
    /// installed — in local-default mode everything is already direct.</summary>
    public static void SetupLocalExitBase(string iface)
    {
        TeardownFullTunnel(); // converge over a crashed run — also clears a stale global rule from a previous mode
        RunIpc($"route replace 100.64.0.0/16 dev {iface} table {Rt.Table}");
        RunIpc($"route replace default dev {iface} table {Rt.Table}"); // the into-tunnel /32 rules point here; nothing else does (no catch-all rule)
        RunIpc($"rule add fwmark {MeshNode.SocketMark}/0xffffffff priority {Rt.PrioMarked} lookup main"); // idnet's own traffic stays physical even if a global rule is added live later
    }

    /// <summary>Add ONLY the global default-via-tunnel rule — the last piece of <see cref="SetupFullTunnel"/> — so a live session can switch local-default → full tunnel without reconnecting. Idempotent: delete-then-add converges over any prior state. LAN bypass rules come with it (the catch-all would otherwise swallow them) — same priority slot as in <see cref="SetupFullTunnel"/>.</summary>
    public static void InstallGlobalTunnelDefault(IReadOnlyList<string>? localSubnets = null)
    {
        InstallLanBypass(localSubnets); // one bad CIDR must not block the mode switch — same tolerance as SetupFullTunnel
        RunIpcQuiet($"rule del priority {Rt.PrioTunnel}"); // absent in the normal case — this makes 'add' converge regardless of what a crashed run left behind
        RunIpc($"rule add priority {Rt.PrioTunnel} lookup {Rt.Table}");
    }

    /// <summary>Remove ONLY the global default-via-tunnel rule (best effort, never throws) — the live full-tunnel → local-default switch; session end is covered by <see cref="TeardownFullTunnel"/>. LAN bypass rules go with it: in local-default mode everything is already direct.</summary>
    public static void RemoveGlobalTunnelDefault(IReadOnlyList<string>? localSubnets = null)
    {
        RunIpcQuiet($"rule del priority {Rt.PrioTunnel}");
        RunAll(LanBypassRemoveCommands(localSubnets)); // stale ones are harmless either way — this keeps `ip rule` honest
    }

    // ---- LAN bypass (slot Rt.PrioLanBypass) -----------------------------------------------------------------------

    /// <summary>The non-blank, trimmed LAN bypass CIDRs.</summary>
    private static IEnumerable<string> Cidrs(IReadOnlyList<string>? localSubnets) =>
        (localSubnets ?? []).Select(c => c.Trim()).Where(c => c.Length > 0);

    /// <summary>The <c>ip</c> arguments keeping one LAN subnet on the physical interface for every app.</summary>
    internal static string LanBypassCommand(string cidr) => $"rule add to {cidr} priority {Rt.PrioLanBypass} lookup main";

    /// <summary>Its delete (by destination, so nothing else in the slot is touched).</summary>
    internal static string LanBypassDeleteCommand(string cidr) => $"rule del to {cidr} priority {Rt.PrioLanBypass} lookup main";

    /// <summary>Install the LAN bypass rules (exposed for tests; no execution): per CIDR delete-then-add, so a re-install (a live
    /// LOCAL → TUN flip in an app session, a crashed run) converges instead of duplicating.</summary>
    internal static IReadOnlyList<NetCommand> LanBypassAddCommands(IReadOnlyList<string>? localSubnets) =>
        [.. Cidrs(localSubnets).SelectMany(c => new NetCommand[] { new("ip", LanBypassDeleteCommand(c), Quiet: true), new("ip", LanBypassCommand(c)) })];

    /// <summary>Remove the LAN bypass rules (exposed for tests; no execution) — all best effort.</summary>
    internal static IReadOnlyList<NetCommand> LanBypassRemoveCommands(IReadOnlyList<string>? localSubnets) =>
        [.. Cidrs(localSubnets).Select(c => new NetCommand("ip", LanBypassDeleteCommand(c), Quiet: true))];

    /// <summary>The session-end form (exposed for tests; no execution): the current slot plus an older build's LAN bypass at
    /// <see cref="Rt.LegacyPrioLanBypass"/> (crash recovery). Only at session end, never on a live flip — that slot now holds the
    /// session's direct carve-outs.</summary>
    internal static IReadOnlyList<NetCommand> LanBypassTeardownCommands(IReadOnlyList<string>? localSubnets) =>
        [.. Cidrs(localSubnets).SelectMany(c => new NetCommand[]
        {
            new("ip", LanBypassDeleteCommand(c), Quiet: true),
            new("ip", $"rule del to {c} priority {Rt.LegacyPrioLanBypass} lookup main", Quiet: true),
        })];

    /// <summary>Install the LAN bypass; a failing CIDR is logged and skipped — one bad entry must not block the session.</summary>
    public static void InstallLanBypass(IReadOnlyList<string>? localSubnets)
    {
        foreach (var c in LanBypassAddCommands(localSubnets))
        {
            try { RunAll([c]); }
            catch (Exception ex) { Trace.TraceWarning($"local subnet bypass failed: {ex.Message}"); }
        }
    }

    /// <summary>The <c>ip</c> arguments carving one destination OUT of the tunnel (direct exit) — TUN-default mode, for domains whose rule says local. Own slot <see cref="Rt.PrioDirect"/>: first match wins over the catch-all, but a selected app's rule (<see cref="Rt.PrioAppTunnel"/>) comes first.</summary>
    internal static string DirectRouteCommand(IPAddress ip) => $"rule add to {ip}/32 priority {Rt.PrioDirect} lookup main";

    /// <summary>Its delete.</summary>
    internal static string DirectRouteDeleteCommand(IPAddress ip) => $"rule del to {ip}/32 priority {Rt.PrioDirect} lookup main";

    /// <summary>The <c>ip</c> arguments sending one destination INTO the tunnel — LOCAL-default mode, for domains whose rule names a real node.</summary>
    internal static string TunnelRouteCommand(IPAddress ip) => $"rule add to {ip}/32 priority {Rt.PrioTunnel} lookup {Rt.Table}";

    public static void AddDirectRoute(IPAddress ip) { RunIpcQuiet(DirectRouteDeleteCommand(ip)); RunIpc(DirectRouteCommand(ip)); } // delete-then-add: idempotent over stale state
    public static void RemoveDirectRoute(IPAddress ip) => RunIpcQuiet(DirectRouteDeleteCommand(ip));
    /// <summary>Its delete — deliberately WITHOUT a fwmark selector: the kernel compares only the selectors a delete names, so it
    /// also removes the fwmark-scoped app-mode form older builds installed (crash recovery, plan route-mode-selector).</summary>
    internal static string TunnelRouteDeleteCommand(IPAddress ip) => $"rule del to {ip}/32 priority {Rt.PrioTunnel} lookup {Rt.Table}";

    public static void AddTunnelRoute(IPAddress ip) { RunIpcQuiet(TunnelRouteDeleteCommand(ip)); RunIpc(TunnelRouteCommand(ip)); } // delete-then-add: idempotent over stale state
    public static void RemoveTunnelRoute(IPAddress ip) => RunIpcQuiet(TunnelRouteDeleteCommand(ip));

    /// <summary>Send an ADVERTISED LAN subnet into the tunnel — LOCAL-default mode only (plan exit-node-lan-access): traffic for a CIDR some gateway says it can reach goes through the mesh to get there. Own priority slot (<see cref="Rt.PrioTunnelSubnet"/>) so these rules coexist with, and are removed independently of, the catch-all at <see cref="Rt.PrioTunnel"/> (whose non-selective delete would eat them). Delete-then-add: idempotent over stale state. Linux-only — other platforms refuse by name in their platform layer.</summary>
    public static void AddTunnelSubnet(string cidr) { RunIpcQuiet($"rule del to {cidr} priority {Rt.PrioTunnelSubnet} lookup {Rt.Table}"); RunIpc($"rule add to {cidr} priority {Rt.PrioTunnelSubnet} lookup {Rt.Table}"); }

    /// <summary>Remove the into-tunnel rule for an advertised LAN subnet (best effort, never throws) — its gateway left or was demoted.</summary>
    public static void RemoveTunnelSubnet(string cidr) => RunIpcQuiet($"rule del to {cidr} priority {Rt.PrioTunnelSubnet} lookup {Rt.Table}");

    // ---- per-app split tunnel: cgroup-scoped marking (plan linux-per-app-split-tunnel) ------------------------------
    // Only used while an app allowlist is active; with an empty allowlist none of this runs and every builder above is unchanged.

    /// <summary>mangle OUTPUT chain: skip marked sockets, skip mid-flow TCP, consult <see cref="AppScopeChain"/>, then MARK every packet of a tagged connection.</summary>
    public const string AppChain = "IDNETAPP";

    /// <summary>mangle per-scope sub-chain (one CONNMARK rule per selected running app scope), rewritten as a whole by <see cref="AppScopeRestoreCommands"/>.</summary>
    public const string AppScopeChain = "IDNETAPPS";

    /// <summary>nat POSTROUTING chain: SNAT the selected apps' rerouted packets to the overlay IP (the socket kept the physical source).</summary>
    public const string AppNatChain = "IDNETAPPNAT";

    /// <summary>ip6tables filter OUTPUT chain: reject the selected apps' IPv6 (the tunnel is IPv4) so they fall back at once; rewritten like <see cref="AppScopeChain"/>.</summary>
    public const string AppV6Chain = "IDNETAPP6";

    private static string AppMarkHex => $"0x{Rt.AppMark:x}";

    /// <summary>The ordered app-mode setup (exposed for tests; no execution): chains created/flushed, hooks inserted only when
    /// absent, SNAT to <paramref name="overlayIp"/> on <paramref name="iface"/>, loose reverse-path filtering on the TUN (replies
    /// to the SNATed source arrive there while the socket's route lookup said otherwise). <see cref="AppScopeChain"/> and
    /// <see cref="AppV6Chain"/> are left EMPTY — the scope watcher fills them via <see cref="AppScopeRestoreCommands"/>. Their
    /// flushes come first: under iptables-legacy every edit of a table fails while a crashed run's stale cgroup rule (for a
    /// vanished scope) is still in it (spike finding 2b).</summary>
    public static IReadOnlyList<NetCommand> AppModeSetupCommands(string iface, IPAddress overlayIp) =>
    [
        new("iptables", $"-t mangle -F {AppScopeChain}", Quiet: true), // absent on a clean host
        new("iptables", $"-t mangle -N {AppScopeChain}", Quiet: true), // present after a crash
        new("ip6tables", $"-F {AppV6Chain}", Quiet: true),
        new("ip6tables", $"-N {AppV6Chain}", Quiet: true),
        new("iptables", $"-t mangle -N {AppChain}", Quiet: true),
        new("iptables", $"-t mangle -F {AppChain}"),
        new("iptables", $"-t mangle -A {AppChain} -m mark ! --mark 0 -j RETURN"), // idnet's own SO_MARK'd sockets (0x4944) are never re-marked
        new("iptables", $"-t mangle -A {AppChain} -p tcp ! --syn -m conntrack --ctstate NEW -j RETURN"), // a flow conntrack only picks up mid-stream (nf_conntrack_tcp_loose) must not be tagged and rerouted (spike finding 2a)
        new("iptables", $"-t mangle -A {AppChain} -j {AppScopeChain}"),
        new("iptables", $"-t mangle -A {AppChain} -m connmark --mark {AppMarkHex} -j MARK --set-mark {AppMarkHex}"), // every packet of a tagged connection; never a bare --restore-mark (would clobber 0x4944)
        Hook("iptables", "-t mangle ", "OUTPUT", $"-j {AppChain}"),
        new("iptables", $"-t nat -N {AppNatChain}", Quiet: true),
        new("iptables", $"-t nat -F {AppNatChain}"),
        new("iptables", $"-t nat -A {AppNatChain} -o {iface} -m mark --mark {AppMarkHex} -j SNAT --to-source {overlayIp}"),
        Hook("iptables", "-t nat ", "POSTROUTING", $"-j {AppNatChain}"),
        new("sysctl", $"-w net.ipv4.conf.{iface}.rp_filter=2"),
        Hook("ip6tables", "", "OUTPUT", $"-j {AppV6Chain}"),
    ];

    /// <summary>A check-then-insert jump: <c>-C</c> probe, <c>-I</c> (position 1) only when absent. Inserted, not appended
    /// like <see cref="DnsRedirect"/>'s jumps: an exit node's <c>-g IDNET</c> in nat POSTROUTING is an unconditional goto, so
    /// anything appended after it would never be reached.</summary>
    private static NetCommand Hook(string tool, string table, string chain, string rule) =>
        new(tool, $"{table}-I {chain} {rule}", Check: $"{table}-C {chain} {rule}");

    /// <summary>The ordered app-mode teardown (exposed for tests; no execution) — all best effort, so it is idempotent and
    /// tolerant of "doesn't exist" (never installed, already removed). The per-scope chains are flushed FIRST: under
    /// iptables-legacy a stale cgroup rule makes every other edit of its table fail, unhooking included (spike finding 2b).
    /// The app rule goes from its slot AND from an older build's (<see cref="Rt.LegacyPrioAppTunnel"/>, fwmark selector — the
    /// advertised-subnet rules there survive). Fwmark-scoped into-tunnel /32 rules (only older builds installed them — app mode no longer meets local exit, plan
    /// route-mode-selector) are not listed: <see cref="RemoveTunnelRoute"/> (and the local-exit leftover cleanup built on it)
    /// still deletes them, its delete names no fwmark.</summary>
    public static IReadOnlyList<NetCommand> AppModeTeardownCommands() =>
    [
        new("iptables", $"-t mangle -F {AppScopeChain}", Quiet: true),
        new("ip6tables", $"-F {AppV6Chain}", Quiet: true),
        new("iptables", $"-t mangle -D OUTPUT -j {AppChain}", Quiet: true),
        new("iptables", $"-t mangle -F {AppChain}", Quiet: true),
        new("iptables", $"-t mangle -X {AppChain}", Quiet: true),
        new("iptables", $"-t mangle -X {AppScopeChain}", Quiet: true),
        new("iptables", $"-t nat -D POSTROUTING -j {AppNatChain}", Quiet: true),
        new("iptables", $"-t nat -F {AppNatChain}", Quiet: true),
        new("iptables", $"-t nat -X {AppNatChain}", Quiet: true),
        new("ip6tables", $"-D OUTPUT -j {AppV6Chain}", Quiet: true),
        new("ip6tables", $"-X {AppV6Chain}", Quiet: true),
        new("ip", AppTunnelDefaultDeleteCommand(), Quiet: true),
        new("ip", $"rule del fwmark {AppMarkHex} priority {Rt.LegacyPrioAppTunnel} lookup {Rt.Table}", Quiet: true),
    ];

    /// <summary>What <see cref="CleanupRouting"/> runs on Linux before the full-tunnel teardown (exposed for tests; no execution):
    /// the app-mode teardown (app rule at 97 and at the old 101), then drain the LAN bypass slot (96) and the direct slot (98 —
    /// also an older build's LAN bypass). After a crash no CIDR or IP is known, so these deletes are selector-less and repeat
    /// until the slot is empty; both slots are idnet's own, like 99/100 which <see cref="TeardownFullTunnel"/> deletes that way.</summary>
    internal static IReadOnlyList<NetCommand> CleanupRoutingCommands() =>
    [
        .. AppModeTeardownCommands(),
        new("ip", $"rule del priority {Rt.PrioLanBypass}", Quiet: true, UntilFails: true),
        new("ip", $"rule del priority {Rt.PrioDirect}", Quiet: true, UntilFails: true),
    ];

    /// <summary>The <c>iptables-restore --noflush</c> input that rewrites <see cref="AppScopeChain"/> atomically: flush, then one
    /// NEW-connection CONNMARK rule per scope (cgroup path relative to the cgroup2 root). Whole-chain rewrites, never per-rule
    /// add/delete: a rule for a vanished scope poisons further edits under iptables-legacy, and a restore naming a just-vanished
    /// path fails as a whole (old content kept) so the caller rescans and retries (spike finding 2b). Empty set = just the flush.</summary>
    public static string AppScopeRestoreInput(IEnumerable<string> cgroupPaths)
    {
        var sb = new StringBuilder("*mangle\n").Append($"-F {AppScopeChain}\n");
        foreach (var path in RestoreSafe(cgroupPaths))
        {
            sb.Append($"-A {AppScopeChain} -m conntrack --ctstate NEW -m cgroup --path {path} -j CONNMARK --set-mark {AppMarkHex}\n");
        }

        return sb.Append("COMMIT\n").ToString();
    }

    /// <summary>The <c>ip6tables-restore --noflush</c> input that rewrites <see cref="AppV6Chain"/>: per scope a TCP reset (refused
    /// at once — the default icmp6 reject only surfaced after a SYN retransmit, spike finding 4) and a plain REJECT for the rest.</summary>
    public static string AppScopeRestoreInput6(IEnumerable<string> cgroupPaths)
    {
        var sb = new StringBuilder("*filter\n").Append($"-F {AppV6Chain}\n");
        foreach (var path in RestoreSafe(cgroupPaths))
        {
            sb.Append($"-A {AppV6Chain} -p tcp -m cgroup --path {path} -j REJECT --reject-with tcp-reset\n");
            sb.Append($"-A {AppV6Chain} -m cgroup --path {path} -j REJECT\n");
        }

        return sb.Append("COMMIT\n").ToString();
    }

    /// <summary>Both per-scope rewrites as executable commands (stdin payloads), IPv4 first.</summary>
    public static IReadOnlyList<NetCommand> AppScopeRestoreCommands(IReadOnlyCollection<string> cgroupPaths) =>
    [
        new("iptables-restore", "--noflush", Stdin: AppScopeRestoreInput(cgroupPaths)),
        new("ip6tables-restore", "--noflush", Stdin: AppScopeRestoreInput6(cgroupPaths)),
    ];

    /// <summary>Quote each path for the restore parser (inside double quotes it un-escapes <c>\\</c> and <c>\"</c>, so a literal
    /// <c>\x2d</c> in a systemd unit dir survives — the same form <c>iptables-save</c> prints; an unescaped one fails the restore).
    /// Dropped: empty paths (the kernel accepts <c>--path ""</c> as the ROOT cgroup, i.e. every process) and paths with control
    /// characters (cgroup dirs are user-creatable under a delegated subtree; a newline would inject restore lines run as root).</summary>
    private static IEnumerable<string> RestoreSafe(IEnumerable<string> cgroupPaths) =>
        cgroupPaths.Where(p => p.Length > 0 && !p.Any(char.IsControl))
                   .Select(p => "\"" + p.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");

    /// <summary>The <c>ip</c> arguments of the app rule: the selected apps' marked traffic → tunnel table, whatever the base (it no
    /// longer replaces the global catch-all at <see cref="Rt.PrioTunnel"/> — plan full-tunnel-app-domain-rules).</summary>
    public static string AppTunnelDefaultCommand() => $"rule add fwmark {AppMarkHex} priority {Rt.PrioAppTunnel} lookup {Rt.Table}";

    /// <summary>Its delete — always with the fwmark selector, so nothing else in the slot is ever touched.</summary>
    public static string AppTunnelDefaultDeleteCommand() => $"rule del fwmark {AppMarkHex} priority {Rt.PrioAppTunnel} lookup {Rt.Table}";

    /// <summary>Install the app-mode chains (Linux, needs CAP_NET_ADMIN). Throws with the failing command's stderr.</summary>
    public static void SetupAppMode(string iface, IPAddress overlayIp)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("per-app split tunnel needs Linux (iptables + cgroup v2)");
        }

        RunAll(AppModeSetupCommands(iface, overlayIp));
    }

    /// <summary>Rewrite the per-scope chains for the given cgroup paths. Throws when a restore fails (e.g. a scope vanished
    /// meanwhile — the old content is kept; rescan and retry).</summary>
    public static void ApplyAppScopes(IReadOnlyCollection<string> cgroupPaths)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("per-app split tunnel needs Linux (iptables + cgroup v2)");
        }

        RunAll(AppScopeRestoreCommands(cgroupPaths));
    }

    /// <summary>Best-effort app-mode teardown (never throws; no-op off Linux).</summary>
    public static void TeardownAppMode()
    {
        if (OperatingSystem.IsLinux())
        {
            RunAll(AppModeTeardownCommands());
        }
    }

    /// <summary>Add the app rule (<see cref="Rt.PrioAppTunnel"/>); delete-then-add converges over stale state.</summary>
    public static void InstallAppTunnelDefault() { RunIpcQuiet(AppTunnelDefaultDeleteCommand()); RunIpc(AppTunnelDefaultCommand()); }

    /// <summary>Remove the app rule (best effort, never throws).</summary>
    public static void RemoveAppTunnelDefault() => RunIpcQuiet(AppTunnelDefaultDeleteCommand());

    /// <summary>Crash recovery: remove full-tunnel rules/table and the DNS-redirection chain left behind (also
    /// used as systemd ExecStopPost / launchd recovery). No server IP is known here, so on macOS this flushes the
    /// /1 defaults only.</summary>
    public static void CleanupRouting()
    {
        if (OperatingSystem.IsLinux())
        {
            RunAll(CleanupRoutingCommands()); // app-mode chains, app rule (97, old 101), LAN bypass (96) and direct (98) slots a killed run left behind; all best effort
        }

        TeardownFullTunnel();
        DnsRedirect.Remove(); // Linux-only, best effort (no-op elsewhere)
        if (OperatingSystem.IsMacOS())
        {
            MacNetConfig.RemoveResolver(); // the mesh zone goes back to the system resolver
        }
    }

    /// <summary>Wait for an overlay IP to appear — the server hands one out at registration (success), so this polls
    /// a value provider until it is set or the timeout expires. Depends on the VALUE, not on MeshNode: any holder of
    /// an assigned-IP source can use it.</summary>
    public static async Task<IPAddress?> WaitForOverlayIpAsync(Func<IPAddress?> overlayIp, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (overlayIp() is { } ip)
            {
                return ip;
            }

            await Task.Delay(100);
        }
        return null;
    }

    /// <summary>Resolve a server host to an IPv4 endpoint (literal addresses pass through; the mesh is IPv4-only).</summary>
    public static IPEndPoint ResolveEp(string host, int port) =>
        System.Net.Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork) is IPAddress ip
            ? new IPEndPoint(ip, port)
            : throw new Exception($"cannot resolve '{host}' to an IPv4 address");

    /// <summary>Run an <c>ip</c> command, throwing with its stderr when it fails.</summary>
    public static void RunIpc(string arguments)
    {
        var psi = new ProcessStartInfo("ip", arguments) { RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new Exception($"`ip {arguments}` failed: {err.Trim()}");
        }
    }

    /// <summary>Run a <see cref="NetCommand"/> list in order (plan linux-per-app-split-tunnel): a hook whose <see cref="NetCommand.Check"/>
    /// probe succeeds is skipped, a <see cref="NetCommand.Quiet"/> failure is ignored, any other failure throws with its stderr.</summary>
    public static void RunAll(IEnumerable<NetCommand> commands)
    {
        foreach (var c in commands)
        {
            if (c.Check is not null && Exec(c.Tool, c.Check, null).Code == 0)
            {
                continue; // already hooked — jump once, idempotently
            }

            var (code, err) = Exec(c.Tool, c.Arguments, c.Stdin);
            for (var i = 0; c.UntilFails && code == 0 && i < MaxDrain; i++)
            {
                (code, err) = Exec(c.Tool, c.Arguments, c.Stdin); // one rule per successful delete; the failing run (slot empty) ends it
            }

            if (code != 0 && !c.Quiet && !c.UntilFails)
            {
                throw new Exception($"`{c}` failed: {err}");
            }
        }
    }

    /// <summary>Upper bound of an <see cref="NetCommand.UntilFails"/> drain — far above any real slot population; it only stops a
    /// tool that keeps exiting 0 from looping forever.</summary>
    private const int MaxDrain = 4096;

    /// <summary>Run one external command, feeding <paramref name="stdin"/> when given; never throws (-1 when it could not run at all).</summary>
    private static (int Code, string Err) Exec(string tool, string arguments, string? stdin)
    {
        try
        {
            var psi = new ProcessStartInfo(tool, arguments) { RedirectStandardError = true, UseShellExecute = false };
            if (stdin is not null)
            {
                psi.RedirectStandardInput = true;
                psi.StandardInputEncoding = new UTF8Encoding(false); // no BOM — the restore parser reads the first line as a table header
            }

            using var p = Process.Start(psi)!;
            if (stdin is not null)
            {
                p.StandardInput.Write(stdin);
                p.StandardInput.Close();
            }

            string err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, err.Trim());
        }
        catch (Exception ex) { return (-1, ex.Message); } // e.g. the tool is not installed
    }

    /// <summary>Best-effort <c>ip</c> command that never throws (teardown / cleanup paths).</summary>
    public static void RunIpcQuiet(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("ip", arguments) { RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            p.StandardError.ReadToEnd();
            p.WaitForExit();
        }
        catch { /* ignore */ }
    }
}
