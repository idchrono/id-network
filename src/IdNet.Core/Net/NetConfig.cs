using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using IdNet.Core.Install;
using IdNet.Core.Mesh;

namespace IdNet.Core.Net;

/// <summary>Policy-routing constants shared by full-tunnel setup/teardown. idnet's own SO_MARK'd sockets use the
/// main table; all other traffic uses <see cref="Table"/> (default via TUN). Used by <see cref="SetupFullTunnel"/>
/// and by clients' crash-recovery (<c>cleanup-routing</c>).</summary>
/// <remarks>The <c>ip rule</c> order (plan full-tunnel-app-domain-rules, app groups by plan traffic-rules-app-groups), first match
/// wins: 96 LAN bypass → 97 tunnel apps (every slot) → 98 direct domain carve-outs + the
/// "this device" apps → 99 idnet's own sockets → 100 catch-all (TUN base) or per-domain into-tunnel /32s (LOCAL base).
/// So an app group's gateway beats every domain rule, while the LAN stays physical for every app.</remarks>
public static class Rt
{
    public const int Table = 200;

    /// <summary>LAN bypass (<c>to &lt;LocalSubnet&gt; lookup main</c>): the first idnet slot, so the LAN stays on the physical
    /// interface for every app — app-group apps included (their rules at <see cref="PrioAppTunnel"/> / <see cref="PrioDirect"/> come after).</summary>
    public const int PrioLanBypass = 96;

    /// <summary>The tunnel apps' rule (plan linux-per-app-split-tunnel, re-slotted by plan full-tunnel-app-domain-rules, masked by plan
    /// traffic-rules-app-groups): <c>fwmark 0x4945/0xffff lookup <see cref="Table"/></c> — every tunnel slot (<see cref="AppTunnelMark"/>)
    /// matches it. Independent of the base — installed for the whole app session, next to either the prio-100 catch-all (TUN base) or
    /// the LOCAL base. Before the direct carve-outs at <see cref="PrioDirect"/> so a tunnel app enters the tunnel even for a domain whose
    /// rule says "this device". Every add/delete carries the fwmark selector.</summary>
    public const int PrioAppTunnel = 97;

    /// <summary>Per-destination direct carve-outs (<c>to &lt;ip&gt;/32 lookup main</c>) — TUN-default mode, for domains whose rule
    /// says local: first match beats the catch-all at <see cref="PrioTunnel"/>, but not a tunnel app (<see cref="PrioAppTunnel"/>).
    /// Plan traffic-rules-app-groups: the "this device" apps' rule (<c>fwmark 0x4946/0xffff lookup main</c>) shares the slot.</summary>
    public const int PrioDirect = 98;

    public const int PrioMarked = 99;   // fwmark rule: idnet's own traffic -> main table (loop avoidance)
    public const int PrioTunnel = 100;  // all other traffic -> tunnel table

    /// <summary>Packet/connection mark of the tunnel apps' traffic (plan linux-per-app-split-tunnel) — "IE", next to
    /// idnet's own socket mark <see cref="MeshNode.SocketMark"/> (0x4944, "ID"), which it must never overwrite. Plan
    /// traffic-rules-app-groups: the low half of every tunnel slot's mark (<see cref="AppTunnelMark"/>) and slot 0's mark itself.</summary>
    public const int AppMark = 0x4945;

    /// <summary>Mark of the "this device" app groups' traffic (plan traffic-rules-app-groups) — "IF": it leaves outside the tunnel by
    /// the local rule at <see cref="PrioDirect"/>, except the mesh (the main table's overlay route). Never SNATed into a port slot.</summary>
    public const int AppLocalMark = 0x4946;

    /// <summary>The mark bits every app <c>ip rule</c> compares (<c>fwmark 0x4945/0xffff</c>): the slot number above them is ignored,
    /// so one rule routes all sixteen tunnel slots.</summary>
    public const int AppMarkMask = 0xffff;

    /// <summary>Where a tunnel slot's number sits in its mark: slot k → <c>0x4945 | k &lt;&lt; 16</c>.</summary>
    public const int AppSlotShift = 16;

    /// <summary>Tunnel slots: 0 (no node of its own — also the range of non-app traffic) and 1–15, one per distinct exit node the app
    /// groups use (spec #370: 16 slots — the exact tiling 16 × 4032 = 64512 = 65536 − 1024).</summary>
    public const int AppSlots = 16;

    /// <summary>First port of the SNAT source-port space the slots split: 1024–65535 in <see cref="AppSlots"/> ranges of
    /// <see cref="AppPortSpan"/> ports (<see cref="AppPortRange"/>).</summary>
    public const int AppPortBase = 1024;

    /// <summary>Ports per slot: (65536 − 1024) / 16 = 4032 — the ranges tile 1024–65535 exactly, no clamp.</summary>
    public const int AppPortSpan = 4032;

    /// <summary>The mark of tunnel slot <paramref name="slot"/> (0–15): <c>0x4945 | slot &lt;&lt; 16</c> — slot 0 is <see cref="AppMark"/>,
    /// slot 15 is 0xF4945.</summary>
    public static int AppTunnelMark(int slot) => AppMark | CheckedSlot(slot) << AppSlotShift;

    /// <summary>The SNAT source-port range of tunnel slot <paramref name="slot"/>: 0 → 1024–5055, 1 → 5056–9087 … 15 → 61504–65535.</summary>
    public static (int First, int Last) AppPortRange(int slot)
    {
        var first = AppPortBase + CheckedSlot(slot) * AppPortSpan;
        return (first, first + AppPortSpan - 1);
    }

    /// <summary>The tunnel slot whose range holds <paramref name="port"/> — the inverse of <see cref="AppPortRange"/>; -1 for a port
    /// below 1024 or above 65535 (no slot ever SNATs there).</summary>
    public static int AppPortSlot(int port) => port is < AppPortBase or > 65535 ? -1 : (port - AppPortBase) / AppPortSpan;

    /// <summary>True for a tunnel slot's mark (any <see cref="AppTunnelMark"/>), false for the "this device" mark and anything else.</summary>
    public static bool IsAppTunnelMark(int mark) => (mark & AppMarkMask) == AppMark;

    private static int CheckedSlot(int slot) =>
        slot is >= 0 and < AppSlots ? slot : throw new ArgumentOutOfRangeException(nameof(slot), slot, $"tunnel slots are 0–{AppSlots - 1}");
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
    /// the server's Registered reply (per-network CIDR); the parameter default is 100.64.0.0/16. TUN is layer-3, so one
    /// route for the whole subnet — no ARP. Dispatches to <see cref="MacNetConfig"/> on macOS (ifconfig/route).
    /// <paramref name="mtu"/> defaults to 1400. <paramref name="ipv6"/> / <paramref name="subnetIpv6"/> (spec #639)
    /// carry the node's /128 overlay IPv6 and the network's UULA /48 — null against an old (v4-only) server: the v6
    /// address/route half is then skipped entirely and the v4 shape is byte-identical to before.</summary>
    public static void ConfigureInterface(string iface, IPAddress ip, string subnet = "100.64.0.0/16", int mtu = 1400, IPAddress? ipv6 = null, string? subnetIpv6 = null)
    {
        if (OperatingSystem.IsMacOS()) { MacNetConfig.ConfigureInterface(iface, ip, subnet, ipv6, subnetIpv6); return; }
        RunIpc($"addr add {ip}/{Prefix(subnet)} dev {iface}");
        RunIpc($"link set {iface} up mtu {mtu}");
        RunIpc($"route replace {subnet} dev {iface}");
        if (ipv6 is not null && subnetIpv6 is not null)
        {
            // Spec #639: the /128 address + the /48 mesh route. Best effort — a kernel with the v6 stack disabled
            // (ipv6.disable=1) keeps its working v4 tunnel instead of failing the connect over the v6 half.
            try { RunAll(OverlayV6Commands(iface, ipv6, subnetIpv6)); }
            catch (Exception ex) { Trace.TraceWarning($"IPv6 TUN addressing skipped: {ex.Message} — the v4 mesh is unaffected"); }
        }
    }

    /// <summary>Spec #639: the v6 half of <see cref="ConfigureInterface"/> (pure, exposed for tests; no execution) —
    /// address the TUN with the node's /128 and route the network's /48 through it in the MAIN table: the v6 twin of
    /// the connected route the v4 <c>addr add .../16</c> creates. A /128 address carries no connected route of its
    /// own, so without the /48 row no peer's v6 address is reachable.</summary>
    public static IReadOnlyList<NetCommand> OverlayV6Commands(string iface, IPAddress ipv6, string subnetIpv6) =>
    [
        new("ip", $"-6 addr add {ipv6}/128 dev {iface}"),
        new("ip", $"-6 route replace {subnetIpv6} dev {iface}"),
    ];

    /// <summary>Prefix length of a CIDR ("100.64.0.0/16" → 16); tolerant of a bare address (defaults to 16, the default network's prefix).</summary>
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
    /// <paramref name="localSubnets"/> are CIDRs that must stay on the physical interface (LAN bypass).
    /// <paramref name="subnetIpv6"/> (spec #639) is the network's UULA /48: its v6 twin rows (the overlay route, the
    /// default, the marked-socket escape and the catch-all rule) ride the same install — best effort, so a kernel
    /// with the v6 stack disabled keeps its working v4 tunnel. Null = the v4 shape, byte-identical to before.</summary>
    public static void SetupFullTunnel(string iface, IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null, IPAddress? overlayIp = null, string? subnetIpv6 = null, IPAddress? overlayIpv6 = null)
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

            MacNetConfig.SetupFullTunnel(iface, serverIp, overlayIp, localSubnets, overlayIpv6);
            return;
        }
        TeardownFullTunnel(); // so 'add' is idempotent after a crashed run
        RunIpc($"route replace 100.64.0.0/16 dev {iface} table {Rt.Table}");
        RunIpc($"route replace default dev {iface} table {Rt.Table}");
        InstallLanBypass(localSubnets);
        RunIpc($"rule add fwmark {MeshNode.SocketMark}/0xffffffff priority {Rt.PrioMarked} lookup main");
        RunIpc($"rule add priority {Rt.PrioTunnel} lookup {Rt.Table}");
        if (subnetIpv6 is not null)
        {
            InstallFullTunnelV6(iface, subnetIpv6);
        }
    }

    /// <summary>Spec #639: the v6 half of <see cref="SetupFullTunnel"/> (pure command list + best-effort execution):
    /// the overlay /48 and the default into <see cref="Rt.Table"/>, then the marked-socket escape and the catch-all
    /// rule — the v6 twins of the v4 rows (<c>ip -6 rule</c> is the IPv6 policy table; the v4 rows never see v6
    /// traffic). LAN bypass stays v4 — advertised LAN subnets over v6 are out of scope. Best effort: a failure is
    /// logged and the v4 tunnel stands (the same posture the leak guard takes on a host without ip6tables, #451).</summary>
    public static IReadOnlyList<NetCommand> FullTunnelV6Commands(string iface, string subnetIpv6) =>
    [
        new("ip", $"-6 route replace {subnetIpv6} dev {iface} table {Rt.Table}"),
        new("ip", $"-6 route replace default dev {iface} table {Rt.Table}"),
        new("ip", $"-6 rule add fwmark {MeshNode.SocketMark}/0xffffffff priority {Rt.PrioMarked} lookup main"),
        new("ip", $"-6 rule add priority {Rt.PrioTunnel} lookup {Rt.Table}"),
    ];

    private static void InstallFullTunnelV6(string iface, string subnetIpv6)
    {
        try { RunAll(FullTunnelV6Commands(iface, subnetIpv6)); }
        catch (Exception ex) { Trace.TraceWarning($"IPv6 full-tunnel routing skipped: {ex.Message} — the v4 tunnel is unaffected"); }
    }

    public static void TeardownFullTunnel(IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null)
    {
        if (OperatingSystem.IsMacOS()) { MacNetConfig.TeardownFullTunnel(serverIp, localSubnets); return; }
        RunIpcQuiet($"rule del priority {Rt.PrioMarked}");
        RunIpcQuiet($"rule del priority {Rt.PrioTunnel}");
        RunAll(LanBypassRemoveCommands(localSubnets)); // all best effort
        RunIpcQuiet($"route flush table {Rt.Table}");
        RunAll(TeardownFullTunnelV6Commands()); // spec #639: the v6 twins — all quiet, so a v4-only host reads as clean
    }

    /// <summary>Spec #639: the v6 half of <see cref="TeardownFullTunnel"/> (pure, exposed for tests; no execution) —
    /// the marked-socket escape and the catch-all rule out of their priorities, then table 200's v6 routes flushed.
    /// All best effort: absent rules/chains (never installed, already removed, a v4-only kernel) read as success.</summary>
    public static IReadOnlyList<NetCommand> TeardownFullTunnelV6Commands() =>
    [
        new("ip", $"-6 rule del priority {Rt.PrioMarked}", Quiet: true),
        new("ip", $"-6 rule del priority {Rt.PrioTunnel}", Quiet: true),
        new("ip", $"-6 route flush table {Rt.Table}", Quiet: true),
    ];

    // ---- local exit node: per-destination routing (plan local-exit-node) ------------------------------------

    /// <summary>The LOCAL-default session base: a full tunnel MINUS the global default-via-tunnel rule — everything exits
    /// directly, only per-destination into-tunnel routes (<see cref="AddTunnelRoute"/>) enter the mesh. Idempotent like
    /// <see cref="SetupFullTunnel"/> (clears any state left by a previous run first). LAN bypass rules are deliberately NOT
    /// installed — in local-default mode everything is already direct. <paramref name="subnetIpv6"/> (spec #639) adds the
    /// v6 twin rows (the overlay /48 and a default into table 200 the into-tunnel rules point at, plus the marked-socket
    /// escape — no catch-all rule): best effort, a v6-less kernel keeps the v4 base.</summary>
    public static void SetupLocalExitBase(string iface, string? subnetIpv6 = null)
    {
        TeardownFullTunnel(); // converge over a crashed run — also clears a stale global rule from a previous mode
        RunIpc($"route replace 100.64.0.0/16 dev {iface} table {Rt.Table}");
        RunIpc($"route replace default dev {iface} table {Rt.Table}"); // the into-tunnel /32 rules point here; nothing else does (no catch-all rule)
        RunIpc($"rule add fwmark {MeshNode.SocketMark}/0xffffffff priority {Rt.PrioMarked} lookup main"); // idnet's own traffic stays physical even if a global rule is added live later
        if (subnetIpv6 is not null)
        {
            try { RunAll(LocalExitBaseV6Commands(iface, subnetIpv6)); }
            catch (Exception ex) { Trace.TraceWarning($"IPv6 local-exit base routing skipped: {ex.Message} — the v4 base is unaffected"); }
        }
    }

    /// <summary>Spec #639: the v6 half of <see cref="SetupLocalExitBase"/> (pure, exposed for tests; no execution) —
    /// the overlay /48 and a default into <see cref="Rt.Table"/> (the LOCAL base's into-tunnel rows point here) plus the
    /// marked-socket escape; NO catch-all rule — in local-default mode everything else exits directly.</summary>
    public static IReadOnlyList<NetCommand> LocalExitBaseV6Commands(string iface, string subnetIpv6) =>
    [
        new("ip", $"-6 route replace {subnetIpv6} dev {iface} table {Rt.Table}"),
        new("ip", $"-6 route replace default dev {iface} table {Rt.Table}"),
        new("ip", $"-6 rule add fwmark {MeshNode.SocketMark}/0xffffffff priority {Rt.PrioMarked} lookup main"),
    ];

    /// <summary>Add ONLY the global default-via-tunnel rule — the last piece of <see cref="SetupFullTunnel"/> — so a live session can switch local-default → full tunnel without reconnecting. Idempotent: delete-then-add converges over any prior state. LAN bypass rules come with it (the catch-all would otherwise swallow them) — same priority slot as in <see cref="SetupFullTunnel"/>. <paramref name="subnetIpv6"/> (spec #639) adds the v6 catch-all rule (best effort — the v4 flip stands without it).</summary>
    public static void InstallGlobalTunnelDefault(IReadOnlyList<string>? localSubnets = null, string? subnetIpv6 = null)
    {
        InstallLanBypass(localSubnets); // one bad CIDR must not block the mode switch — same tolerance as SetupFullTunnel
        RunIpcQuiet($"rule del priority {Rt.PrioTunnel}"); // absent in the normal case — this makes 'add' converge regardless of what a crashed run left behind
        RunIpc($"rule add priority {Rt.PrioTunnel} lookup {Rt.Table}");
        if (subnetIpv6 is not null)
        {
            try
            {
                RunIpcQuiet($"-6 rule del priority {Rt.PrioTunnel}");
                RunIpc($"-6 rule add priority {Rt.PrioTunnel} lookup {Rt.Table}");
            }
            catch (Exception ex) { Trace.TraceWarning($"IPv6 catch-all rule skipped: {ex.Message} — the v4 flip stands"); }
        }
    }

    /// <summary>Remove ONLY the global default-via-tunnel rule (best effort, never throws) — the live full-tunnel → local-default switch; session end is covered by <see cref="TeardownFullTunnel"/>. LAN bypass rules go with it: in local-default mode everything is already direct. The v6 catch-all rule goes with it too (spec #639 — quiet: a v4-only kernel has none).</summary>
    public static void RemoveGlobalTunnelDefault(IReadOnlyList<string>? localSubnets = null)
    {
        RunIpcQuiet($"rule del priority {Rt.PrioTunnel}");
        RunIpcQuiet($"-6 rule del priority {Rt.PrioTunnel}"); // spec #639: the v6 twin — absent reads as success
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
    /// <summary>Its delete.</summary>
    internal static string TunnelRouteDeleteCommand(IPAddress ip) => $"rule del to {ip}/32 priority {Rt.PrioTunnel} lookup {Rt.Table}";

    public static void AddTunnelRoute(IPAddress ip) { RunIpcQuiet(TunnelRouteDeleteCommand(ip)); RunIpc(TunnelRouteCommand(ip)); } // delete-then-add: idempotent over stale state
    public static void RemoveTunnelRoute(IPAddress ip) => RunIpcQuiet(TunnelRouteDeleteCommand(ip));

    // ---- per-destination PREFIX tunnel rules (issue #622): the ip-row half of the LOCAL base ------------------------
    // An ip→gateway row sends a whole CIDR into the tunnel under Default = "local" — the same slot family as the /32
    // tunnel rules above (both PrioTunnel, same table): both send into table 200 and the walk resolves the node by
    // table order, so a /32 never conflicts with the prefix that contains it. A /32 DIRECT carve-out (PrioDirect 98)
    // still outranks the prefix rule — an observed IP whose first match says local stays out of the tunnel.

    /// <summary>The <c>ip</c> arguments sending a whole CIDR INTO the tunnel — LOCAL-default mode, for ip rows that
    /// name a real node (issue #622).</summary>
    internal static string TunnelPrefixRouteCommand(string cidr) => $"rule add to {cidr} priority {Rt.PrioTunnel} lookup {Rt.Table}";

    /// <summary>Its delete (by destination, so nothing else in the slot is touched).</summary>
    internal static string TunnelPrefixRouteDeleteCommand(string cidr) => $"rule del to {cidr} priority {Rt.PrioTunnel} lookup {Rt.Table}";

    public static void AddTunnelPrefixRoute(string cidr) { RunIpcQuiet(TunnelPrefixRouteDeleteCommand(cidr)); RunIpc(TunnelPrefixRouteCommand(cidr)); } // delete-then-add: idempotent over stale state
    public static void RemoveTunnelPrefixRoute(string cidr) => RunIpcQuiet(TunnelPrefixRouteDeleteCommand(cidr));

    // ---- per-destination guard allows (spec #373): the leak guard's carve-out chains ----------------------------
    // The guard's catch-all DROP would kill the very traffic AddDirectRoute sends out this device, so every DIRECT
    // carve-out rides an ACCEPT in the guard's carve-out chain (LeakGuard.CarveChain, jumped from the guard chain
    // just before its DROP). The chains' CONTENTS belong to LocalExitRouter — a guard refresh never flushes them —
    // and they drain with the session: the guard's teardown removes the whole surface, CleanupRouting drains both
    // families. v4 → iptables/IDNETCARVE/32, v6 → ip6tables/IDNETCARVE6/128.

    /// <summary>The guard-allow commands for one destination (exposed for tests; no execution): the chain ensured
    /// first (quiet <c>-N</c> — it normally already stands under the guard's umbrella), then delete-then-add so a
    /// re-apply converges like <see cref="AddDirectRoute"/>. The add is NOT quiet: a failure throws for the router
    /// to retry on its next change.</summary>
    internal static IReadOnlyList<NetCommand> CarveAllowCommands(IPAddress ip)
    {
        var v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
        var (tool, chain, prefix) = v6 ? ("ip6tables", LeakGuard.CarveChainV6, 128) : ("iptables", LeakGuard.CarveChain, 32);
        return
        [
            new(tool, $"-t filter -N {chain}", Quiet: true),
            new(tool, $"-t filter -D {chain} -d {ip}/{prefix} -j ACCEPT", Quiet: true),
            new(tool, $"-t filter -A {chain} -d {ip}/{prefix} -j ACCEPT"),
        ];
    }

    /// <summary>Its delete (exposed for tests; no execution) — quiet and by the exact rule, so a re-run never fails
    /// and nothing else in the chain is touched; a stale allow is inert without its route.</summary>
    internal static IReadOnlyList<NetCommand> CarveAllowRemoveCommands(IPAddress ip)
    {
        var v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
        var (tool, chain, prefix) = v6 ? ("ip6tables", LeakGuard.CarveChainV6, 128) : ("iptables", LeakGuard.CarveChain, 32);
        return [new(tool, $"-t filter -D {chain} -d {ip}/{prefix} -j ACCEPT", Quiet: true)];
    }

    /// <summary>Allow one destination through the guard's carve-out chain (spec #373). Throws on failure — the
    /// router composes allow-then-route, so a failed allow leaves no half-carved destination and retries on its
    /// next change.</summary>
    public static void AddCarveAllow(IPAddress ip) => RunAll(CarveAllowCommands(ip));

    /// <summary>Remove the carve-out allow again (best effort, never throws) — session teardown and crash recovery
    /// go through these too.</summary>
    public static void RemoveCarveAllow(IPAddress ip) => RunAll(CarveAllowRemoveCommands(ip));

    // ---- per-app split tunnel: cgroup-scoped marking (plan linux-per-app-split-tunnel) ------------------------------
    // Only used while app groups route an app (plan traffic-rules-app-groups); without any none of this runs and every builder above
    // is unchanged.

    /// <summary>mangle OUTPUT chain: skip marked sockets, skip mid-flow TCP, consult <see cref="AppScopeChain"/>, then MARK every packet of a tagged connection with its connection's value.</summary>
    public const string AppChain = "IDNETAPP";

    /// <summary>mangle per-scope sub-chain (one CONNMARK rule per running app-group scope: its node's tunnel slot mark or the "this device" mark), rewritten as a whole by <see cref="AppScopeRestoreCommands"/>.</summary>
    public const string AppScopeChain = "IDNETAPPS";

    /// <summary>nat POSTROUTING chain (static for the app session): SNAT the tunnel apps' packets to the overlay IP inside their slot's
    /// port range, non-app TCP/UDP entering the TUN into range 0, and masquerade "this device" apps leaving physically with the
    /// overlay source.</summary>
    public const string AppNatChain = "IDNETAPPNAT";

    /// <summary>ip6tables filter OUTPUT chain: reject the tunnel apps' IPv6 (the tunnel is IPv4) so they fall back at once, and MARK
    /// the "this device" apps' scopes 0x4946 so the leak guard lets their IPv6 through (issue #418); rewritten like <see cref="AppScopeChain"/>.</summary>
    public const string AppV6Chain = "IDNETAPP6";

    private static string Hex(int value) => $"0x{value:x}";

    /// <summary>The <c>fwmark</c> selector of every tunnel slot (<c>0x4945/0xffff</c>).</summary>
    private static string AppTunnelSelector => $"{Hex(Rt.AppMark)}/{Hex(Rt.AppMarkMask)}";

    /// <summary>The <c>fwmark</c> selector of the "this device" apps (<c>0x4946/0xffff</c>).</summary>
    private static string AppLocalSelector => $"{Hex(Rt.AppLocalMark)}/{Hex(Rt.AppMarkMask)}";

    /// <summary>The transport protocols iptables accepts a SNAT port range for (the slots ride the source port).</summary>
    private static readonly string[] PortProtocols = ["tcp", "udp"];

    /// <summary>Every value a scope's connection can carry: the sixteen tunnel slots, then "this device".</summary>
    private static IEnumerable<int> AppMarks() => Enumerable.Range(0, Rt.AppSlots).Select(Rt.AppTunnelMark).Append(Rt.AppLocalMark);

    /// <summary>The port range of a slot in SNAT form (<c>1024-5055</c>).</summary>
    private static string SlotPorts(int slot)
    {
        var (first, last) = Rt.AppPortRange(slot);
        return $"{first}-{last}";
    }

    /// <summary>The ordered app-mode setup (exposed for tests; no execution): chains created/flushed, hooks inserted only when
    /// absent, the SNAT slots on <paramref name="iface"/>, loose reverse-path filtering on the TUN (replies to the SNATed source
    /// arrive there while the socket's route lookup said otherwise). <see cref="AppScopeChain"/> and <see cref="AppV6Chain"/> are
    /// left EMPTY — the scope watcher fills them via <see cref="AppScopeRestoreCommands"/>. Their flushes come first: under
    /// iptables-legacy every edit of a table fails while a crashed run's stale cgroup rule (for a vanished scope) is still in it
    /// (spike finding 2b).
    /// <para/>
    /// Plan traffic-rules-app-groups: the mark restore is one exact rule per value (sixteen tunnel slots + "this device") — still never a
    /// bare <c>--restore-mark</c>, which would clobber idnet's 0x4944. <see cref="AppNatChain"/> is static for the session: per slot k
    /// the TCP and UDP SNAT into <see cref="Rt.AppPortRange"/>(k) — the engine reads the app's node back from that source port — then a
    /// tunnel app's other protocols (ICMP…; port ranges need tcp / udp) to the plain overlay IP, then the non-app catch-all: TCP/UDP
    /// with mark 0 entering the TUN for anything outside the overlay space goes into range 0 (it would otherwise keep an ephemeral
    /// port inside some app slot; mesh traffic keeps its ports). Last, "this device" apps: their first route lookup ran unmarked, so
    /// where it said "tunnel" (the TUN base's catch-all, a LOCAL-base into-tunnel /32) the socket took the overlay IP as its source —
    /// leaving the physical interface by the local rule, that source is masqueraded to the interface's own address (loopback to our
    /// own overlay IP aside).
    /// <para/><paramref name="ipv6"/> false (#451 — a host without a usable ip6tables, where the leak
    /// guard's own probe answers false too) leaves out the three <c>ip6tables</c> commands (the <see cref="AppV6Chain"/> flush
    /// + create and its OUTPUT hook); with <paramref name="ipv6"/> true the list is unchanged.</summary>
    public static IReadOnlyList<NetCommand> AppModeSetupCommands(string iface, IPAddress overlayIp, bool ipv6 = true) =>
    [
        new("iptables", $"-t mangle -F {AppScopeChain}", Quiet: true), // absent on a clean host
        new("iptables", $"-t mangle -N {AppScopeChain}", Quiet: true), // present after a crash
        .. (ipv6 ? new[] { new NetCommand("ip6tables", $"-F {AppV6Chain}", Quiet: true), new NetCommand("ip6tables", $"-N {AppV6Chain}", Quiet: true) } : Array.Empty<NetCommand>()),
        new("iptables", $"-t mangle -N {AppChain}", Quiet: true),
        new("iptables", $"-t mangle -F {AppChain}"),
        new("iptables", $"-t mangle -A {AppChain} -m mark ! --mark 0 -j RETURN"), // idnet's own SO_MARK'd sockets (0x4944) are never re-marked
        new("iptables", $"-t mangle -A {AppChain} -p tcp ! --syn -m conntrack --ctstate NEW -j RETURN"), // a flow conntrack only picks up mid-stream (nf_conntrack_tcp_loose) must not be tagged and rerouted (spike finding 2a)
        new("iptables", $"-t mangle -A {AppChain} -j {AppScopeChain}"),
        .. AppMarks().Select(m => new NetCommand("iptables", $"-t mangle -A {AppChain} -m connmark --mark {Hex(m)} -j MARK --set-mark {Hex(m)}")), // every packet of a tagged connection, by exact value
        Hook("iptables", "-t mangle ", "OUTPUT", $"-j {AppChain}"),
        new("iptables", $"-t nat -N {AppNatChain}", Quiet: true),
        new("iptables", $"-t nat -F {AppNatChain}"),
        .. Enumerable.Range(0, Rt.AppSlots).SelectMany(slot => PortProtocols.Select(p =>
            new NetCommand("iptables", $"-t nat -A {AppNatChain} -o {iface} -p {p} -m mark --mark {Hex(Rt.AppTunnelMark(slot))} -j SNAT --to-source {overlayIp}:{SlotPorts(slot)}"))),
        new("iptables", $"-t nat -A {AppNatChain} -o {iface} -m mark --mark {AppTunnelSelector} -j SNAT --to-source {overlayIp}"),
        .. PortProtocols.Select(p =>
            new NetCommand("iptables", $"-t nat -A {AppNatChain} -o {iface} -p {p} -m mark --mark 0 ! -d {ExitNode.OverlaySpace} -j SNAT --to-source {overlayIp}:{SlotPorts(0)}")),
        new("iptables", $"-t nat -A {AppNatChain} ! -o {iface} -s {overlayIp} ! -d {overlayIp} -m mark --mark {Hex(Rt.AppLocalMark)} -j MASQUERADE"),
        Hook("iptables", "-t nat ", "POSTROUTING", $"-j {AppNatChain}"),
        new("sysctl", $"-w net.ipv4.conf.{iface}.rp_filter=2"),
        .. (ipv6 ? new[] { Hook("ip6tables", "", "OUTPUT", $"-j {AppV6Chain}") } : Array.Empty<NetCommand>()),
    ];

    /// <summary>A check-then-insert jump: <c>-C</c> probe, <c>-I</c> (position 1) only when absent. Inserted, not appended
    /// like <see cref="DnsRedirect"/>'s jumps: the exit node's POSTROUTING jump (<c>-j IDNET</c>, #279) returns to
    /// POSTROUTING instead of terminating it, and its rules may translate traffic the app-tunnel wants to claim first —
    /// the position-1 hook guarantees the app-tunnel rules always evaluate before the exit chain.</summary>
    private static NetCommand Hook(string tool, string table, string chain, string rule) =>
        new(tool, $"{table}-I {chain} {rule}", Check: $"{table}-C {chain} {rule}");

    /// <summary>The ordered app-mode teardown (exposed for tests; no execution) — all best effort, so it is idempotent and
    /// tolerant of "doesn't exist" (never installed, already removed). The per-scope chains are flushed FIRST: under
    /// iptables-legacy a stale cgroup rule makes every other edit of its table fail, unhooking included (spike finding 2b).
    /// The app rule goes from its slot (<see cref="AppTunnelDefaultDeleteCommands"/>). Plan traffic-rules-app-groups: every "this
    /// device" rule — the local rule at 98, and the pre-#180 advertised-LAN rules at 97 a killed or pre-upgrade run may have left —
    /// is drained by its fwmark selector until none is left
    /// (no CIDR needs to be known, so crash recovery removes them too).</summary>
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
        .. AppTunnelDefaultDeleteCommands(),
        .. AppLocalDrainCommands(),
    ];

    /// <summary>What <see cref="CleanupRouting"/> runs on Linux before the full-tunnel teardown (exposed for tests; no execution):
    /// the app-mode teardown (app rule at 97, every "this device" rule at 97 / 98), then drain the
    /// LAN bypass slot (96) and the direct slot (98), then the guard's carve-out chains (#373). After a crash no CIDR or IP is known, so
    /// these deletes are selector-less and repeat until the slot is empty; both slots are idnet's own, like 99/100 which
    /// <see cref="TeardownFullTunnel"/> deletes that way. The carve chains (#373) are session-scoped like the routes, so they
    /// drain under BOTH <c>--keep-leak-guard</c> and a manual cleanup — the guard chain itself stands per #319; a flush
    /// empties them and the delete fails quiet (busy) while a standing guard still jumps in, leaving an emptied shell
    /// the guard's own teardown removes once its jumps are gone.</summary>
    internal static IReadOnlyList<NetCommand> CleanupRoutingCommands() =>
    [
        .. AppModeTeardownCommands(),
        new("ip", $"rule del priority {Rt.PrioLanBypass}", Quiet: true, UntilFails: true),
        new("ip", $"rule del priority {Rt.PrioDirect}", Quiet: true, UntilFails: true),
        new("iptables", $"-t filter -F {LeakGuard.CarveChain}", Quiet: true),   // #373: the per-destination allows are
        new("iptables", $"-t filter -X {LeakGuard.CarveChain}", Quiet: true),   // session-scoped — they drain with the
        new("ip6tables", $"-t filter -F {LeakGuard.CarveChainV6}", Quiet: true), // routes, under both flags
        new("ip6tables", $"-t filter -X {LeakGuard.CarveChainV6}", Quiet: true),
    ];

    /// <summary>The <c>iptables-restore --noflush</c> input that rewrites <see cref="AppScopeChain"/> atomically: flush, then one
    /// NEW-connection CONNMARK rule per scope (cgroup path relative to the cgroup2 root → its mark: the node's tunnel slot or
    /// "this device", plan traffic-rules-app-groups), in the dictionary's order (the scope watcher hands a path-sorted one).
    /// Whole-chain rewrites, never per-rule add/delete: a rule for a vanished scope poisons further edits under iptables-legacy, and a
    /// restore naming a just-vanished path fails as a whole (old content kept) so the caller rescans and retries (spike finding 2b).
    /// Empty set = just the flush.</summary>
    public static string AppScopeRestoreInput(IReadOnlyDictionary<string, int> scopeMarks)
    {
        var sb = new StringBuilder("*mangle\n").Append($"-F {AppScopeChain}\n");
        foreach (var (path, mark) in RestoreSafe(scopeMarks))
        {
            sb.Append($"-A {AppScopeChain} -m conntrack --ctstate NEW -m cgroup --path {path} -j CONNMARK --set-mark {Hex(mark)}\n");
        }

        return sb.Append("COMMIT\n").ToString();
    }

    /// <summary>The <c>ip6tables-restore --noflush</c> input that rewrites <see cref="AppV6Chain"/>: per TUNNEL-app scope a TCP reset
    /// (refused at once — the default icmp6 reject only surfaced after a SYN retransmit, spike finding 4) and a plain REJECT for the
    /// rest; per "this device" scope (issue #418) a non-terminating <c>MARK --set-mark 0x4946</c> — <c>--mark 0</c> never re-marks an
    /// already-marked packet (IDNETAPP's rule), and a MARK in filter OUTPUT changes no route (no IPv6 rule reads 0x4946) — so the
    /// leak guard's v6 exemption lets their IPv6 leave directly like their IPv4. Empty set = just the flush.</summary>
    public static string AppScopeRestoreInput6(IReadOnlyDictionary<string, int> scopeMarks)
    {
        var sb = new StringBuilder("*filter\n").Append($"-F {AppV6Chain}\n");
        foreach (var (path, mark) in RestoreSafe(scopeMarks))
        {
            if (Rt.IsAppTunnelMark(mark))
            {
                sb.Append($"-A {AppV6Chain} -p tcp -m cgroup --path {path} -j REJECT --reject-with tcp-reset\n");
                sb.Append($"-A {AppV6Chain} -m cgroup --path {path} -j REJECT\n");
            }
            else if (mark == Rt.AppLocalMark)
            {
                sb.Append($"-A {AppV6Chain} -m mark --mark 0 -m cgroup --path {path} -j MARK --set-mark {Hex(Rt.AppLocalMark)}\n");
            }
        }

        return sb.Append("COMMIT\n").ToString();
    }

    /// <summary>The per-scope rewrites as executable commands (stdin payloads), IPv4 first. <paramref name="ipv6"/> false
    /// (#451 — a host without a usable ip6tables) leaves out the <c>ip6tables-restore</c> twin: exactly one command.</summary>
    public static IReadOnlyList<NetCommand> AppScopeRestoreCommands(IReadOnlyDictionary<string, int> scopeMarks, bool ipv6 = true) =>
        ipv6
            ? [new("iptables-restore", "--noflush", Stdin: AppScopeRestoreInput(scopeMarks)),
               new("ip6tables-restore", "--noflush", Stdin: AppScopeRestoreInput6(scopeMarks))]
            : [new("iptables-restore", "--noflush", Stdin: AppScopeRestoreInput(scopeMarks))];

    /// <summary>Quote each path for the restore parser (inside double quotes it un-escapes <c>\\</c> and <c>\"</c>, so a literal
    /// <c>\x2d</c> in a systemd unit dir survives — the same form <c>iptables-save</c> prints; an unescaped one fails the restore).
    /// Dropped: empty paths (the kernel accepts <c>--path ""</c> as the ROOT cgroup, i.e. every process) and paths with control
    /// characters (cgroup dirs are user-creatable under a delegated subtree; a newline would inject restore lines run as root).</summary>
    private static IEnumerable<(string Path, int Mark)> RestoreSafe(IReadOnlyDictionary<string, int> scopeMarks) =>
        scopeMarks.Where(s => s.Key.Length > 0 && !s.Key.Any(char.IsControl))
                  .Select(s => ("\"" + s.Key.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"", s.Value));

    /// <summary>The <c>ip</c> arguments of the app rule: every tunnel slot's marked traffic → tunnel table (<c>fwmark 0x4945/0xffff</c>,
    /// plan traffic-rules-app-groups), whatever the base (it no longer replaces the global catch-all at <see cref="Rt.PrioTunnel"/> —
    /// plan full-tunnel-app-domain-rules).</summary>
    public static string AppTunnelDefaultCommand() => $"rule add fwmark {AppTunnelSelector} priority {Rt.PrioAppTunnel} lookup {Rt.Table}";

    /// <summary>Its delete (exposed for tests; no execution) — always with the fwmark selector, so nothing else in the slot is ever
    /// touched; best effort.</summary>
    public static IReadOnlyList<NetCommand> AppTunnelDefaultDeleteCommands() =>
    [
        new("ip", $"rule del fwmark {AppTunnelSelector} priority {Rt.PrioAppTunnel} lookup {Rt.Table}", Quiet: true),
    ];

    /// <summary>The <c>ip</c> arguments of the "this device" apps' rule (plan traffic-rules-app-groups): their marked traffic →
    /// the main table at <see cref="Rt.PrioDirect"/>, before the catch-all / the per-domain into-tunnel rules. The mesh stays
    /// reachable: the main table routes the overlay subnet via the TUN.</summary>
    public static string AppLocalRuleCommand() => $"rule add fwmark {AppLocalSelector} priority {Rt.PrioDirect} lookup main";

    /// <summary>Its delete — by the fwmark selector, so the slot's direct carve-outs are never touched.</summary>
    public static string AppLocalRuleDeleteCommand() => $"rule del fwmark {AppLocalSelector} priority {Rt.PrioDirect} lookup main";

    /// <summary>Drain every "this device" rule (exposed for tests; no execution): the local rule at 98 and the pre-#180 advertised-LAN
    /// rules a killed or upgraded run may have left at 97 (<c>to &lt;cidr&gt; fwmark 0x4946/0xffff lookup 200</c> — the feature is gone,
    /// nothing installs them any more; this line only drains them), each delete repeated until it fails — a delete naming no destination
    /// matches any of them, so no CIDR has to be known (crash recovery, a session start converging over a killed run).</summary>
    public static IReadOnlyList<NetCommand> AppLocalDrainCommands() =>
    [
        new("ip", AppLocalRuleDeleteCommand(), Quiet: true, UntilFails: true),
        new("ip", $"rule del fwmark {AppLocalSelector} priority {Rt.PrioAppTunnel} lookup {Rt.Table}", Quiet: true, UntilFails: true),
    ];

    /// <summary>Install the app-mode chains (Linux, needs CAP_NET_ADMIN). <paramref name="ipv6"/> false (#451 — a host
    /// without a usable ip6tables, decided once per session by the leak guard's own probe) skips the IPv6 half whole:
    /// no <see cref="AppV6Chain"/>, no OUTPUT hook into it. Throws with the failing command's stderr.</summary>
    public static void SetupAppMode(string iface, IPAddress overlayIp, bool ipv6)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("per-app split tunnel needs Linux (iptables + cgroup v2)");
        }

        RunAll(AppModeSetupCommands(iface, overlayIp, ipv6));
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
    public static void InstallAppTunnelDefault() { RunAll(AppTunnelDefaultDeleteCommands()); RunIpc(AppTunnelDefaultCommand()); }

    /// <summary>Remove the app rule (best effort, never throws).</summary>
    public static void RemoveAppTunnelDefault() => RunAll(AppTunnelDefaultDeleteCommands());

    /// <summary>Add the "this device" apps' rule (<see cref="Rt.PrioDirect"/>) after draining every "this device" rule a killed run may
    /// have left — the selector-matched delete also drains the pre-#180 advertised-LAN rules at 97 of an upgraded host. Throws when the add fails.</summary>
    public static void InstallAppLocalRule() { RunAll(AppLocalDrainCommands()); RunIpc(AppLocalRuleCommand()); }

    /// <summary>Crash recovery: remove full-tunnel rules/table and the DNS-redirection chain left behind (also
    /// used as systemd ExecStopPost / launchd recovery). No server IP is known here, so on macOS this flushes the
    /// /1 defaults only.</summary>
    public static void CleanupRouting()
    {
        if (OperatingSystem.IsLinux())
        {
            RunAll(CleanupRoutingCommands()); // app-mode chains, app rule (97), "this device" rules (97 / 98), LAN bypass (96) and direct (98) slots a killed run left behind; all best effort
        }

        TeardownFullTunnel();
        DnsRedirect.Remove(); // Linux-only, best effort (no-op elsewhere)
    }

    /// <summary>The verification behind the <c>cleanup-routing</c> command (plan silent-state-traps task 04): true when idnet-owned
    /// kernel markers survived the best-effort teardown — a rule in one of the priority slots this product owns
    /// (<see cref="Rt.PrioLanBypass"/> … <see cref="Rt.PrioTunnel"/>; idnet's own slots per <see cref="Rt"/>) or one of its named
    /// chains (the app-mode chains + <see cref="DnsRedirect.Chain"/> + the leak-guard chains <see cref="LeakGuard.Chain"/> /
    /// <see cref="LeakGuard.ChainV6"/> + the carve-out chains <see cref="LeakGuard.CarveChain"/> / <see cref="LeakGuard.CarveChainV6"/> —
    /// removed by the guard debris half of <c>cleanup-routing</c>, and by it only, spec #319/#373) in an
    /// <c>iptables -S</c> / <c>ip6tables -S</c> listing. A pure
    /// parser over captured command output: the Linux platform layer probes, unit tests feed realistic text without root; a probe
    /// that could not run arrives as null and reads as CLEAN — verification only ever turns a claimed success into an honest
    /// failure, never the reverse. The exit node's IDNET/IDFWD chains are NOT markers: <see cref="CleanupRouting"/> never claims to remove them.
    /// <paramref name="includeLeakGuard"/> = false (the <c>--keep-leak-guard</c> run, spec #319) drops the guard chains — and
    /// their rotation-slot substring twins — AND the carve-out chains from the marker set: the carves stand under the
    /// guard's umbrella (#373), so the run's kept guard carries the jump line into them (and its standing jump keeps
    /// the emptied shell undeletable), and neither may fail the run.</summary>
    public static bool RoutingLeftoversPresent(string? ipRuleShow, IReadOnlyList<string?>? iptablesListings = null, bool includeLeakGuard = true) =>
        IpRuleIdnetSlotsOccupied(ipRuleShow)
        || (iptablesListings?.Any(l => l is not null && (l.Contains(AppChain) || l.Contains(AppScopeChain)
               || l.Contains(AppNatChain) || l.Contains(AppV6Chain) || l.Contains(DnsRedirect.Chain)
               || (includeLeakGuard && (l.Contains(LeakGuard.Chain) || l.Contains(LeakGuard.ChainV6)
                   || l.Contains(LeakGuard.CarveChain) || l.Contains(LeakGuard.CarveChainV6))))) ?? false);

    /// <summary>True when <c>ip rule show</c> output holds any rule in the priority slots idnet owns
    /// (<see cref="Rt.PrioLanBypass"/>–<see cref="Rt.PrioTunnel"/>): the kernel prints one rule per line, priority first
    /// (<c>"96:\tfrom all lookup main"</c>); the standard slots (0, 32766, 32767) belong to the OS.</summary>
    private static bool IpRuleIdnetSlotsOccupied(string? ipRuleShow)
    {
        if (string.IsNullOrEmpty(ipRuleShow))
        {
            return false;
        }

        foreach (var line in ipRuleShow.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !int.TryParse(line.AsSpan(0, colon).Trim(), out var prio))
            {
                continue;
            }

            if (prio is >= Rt.PrioLanBypass and <= Rt.PrioTunnel)
            {
                return true;
            }
        }

        return false;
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

    /// <summary>Resolve a server host to an IPv4 endpoint (literal addresses pass through; the control plane dials the
    /// server over IPv4 — the mesh's v6 half rides the overlay, never the server dial).</summary>
    public static IPEndPoint ResolveEp(string host, int port) =>
        System.Net.Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork) is IPAddress ip
            ? new IPEndPoint(ip, port)
            : throw new Exception($"cannot resolve '{host}' to an IPv4 address");

    private static readonly ProcessRunner Runner = new();

    /// <summary>Run an <c>ip</c> command, throwing with its stderr when it fails. Bounded (#245): a hang arrives as a
    /// <see cref="ProcessTimeoutException"/> naming the command and its timeout after the tree kill.</summary>
    public static void RunIpc(string arguments)
    {
        var result = Runner.Run("ip", ProcessRunner.SplitArguments(arguments), ProcessRunner.DefaultTimeout);
        if (result.ExitCode != 0)
        {
            throw new Exception($"`ip {arguments}` failed: {result.StandardError.Trim()}");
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

    /// <summary>Run one external command, feeding <paramref name="stdin"/> when given; never throws (-1 when it could
    /// not run at all — a #245 timeout counts as that: the helper killed the tree and <c>Err</c> carries its message).</summary>
    private static (int Code, string Err) Exec(string tool, string arguments, string? stdin)
    {
        try
        {
            // The helper feeds stdin as BOM-free UTF-8 — the restore parser reads the first line as a table header.
            var result = Runner.Run(tool, ProcessRunner.SplitArguments(arguments), ProcessRunner.DefaultTimeout, stdin);
            return (result.ExitCode, result.StandardError.Trim());
        }
        catch (Exception ex) { return (-1, ex.Message); } // e.g. the tool is not installed
    }

    /// <summary>Best-effort <c>ip</c> command that never throws (teardown / cleanup paths); bounded wait (#245).</summary>
    public static void RunIpcQuiet(string arguments)
    {
        try
        {
            Runner.Run("ip", ProcessRunner.SplitArguments(arguments), ProcessRunner.DefaultTimeout);
        }
        catch { /* ignore — a #245 timeout is swallowed like every other teardown failure */ }
    }
}
