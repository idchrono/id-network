using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Core.Install;
using IdNet.Core.Net;

namespace IdNet.Client.OpenWrt;

/// <summary>The LAN-gateway halves of the OpenWrt full tunnel (spec #380, Approach §2): the router MASQUERADEs
/// forwarded LAN→TUN traffic to its OWN overlay IP (so replies return to the router and un-NAT back to the LAN client —
/// no wire change, no subnet advertisement, #180's product decision stands), and a FORWARD leak guard (IPv4 AND IPv6)
/// blocks LAN→WAN forwarding while a connect desire stands — the desktop kill-switch promise extended to forwarded
/// traffic. The policy routing itself is reused verbatim from <see cref="NetConfig"/> (table 200, prio 96/99/100 —
/// forwarded LAN traffic already rides it; <c>ip-full</c> provides the real <c>ip</c>); this class adds only the local
/// SNAT + guard, via <c>iptables-nft</c> in NAMED idnet chains that coexist with fw4's own table for SURVIVAL only (fw4
/// flushes only its own <c>inet fw4</c> table on reload, so idnet's chains and NAT survive) — not for the VERDICT: fw4's
/// <c>inet fw4 forward</c> is a separate base chain on the same netfilter hook, and an accept ends only its own base
/// chain, so idnet's tunnel ACCEPT cannot outvote fw4's <c>handle_reject</c> (#406). The TUN is therefore registered with
/// fw4 the way OpenWrt expects — a persistent UCI zone <c>idnet</c> (<c>device 'idnet+'</c>) plus a <c>lan → idnet</c>
/// forwarding, ensured at session setup (<see cref="EnsureFirewallZone"/>) and removed only by <c>uninstall-service</c>;
/// the zone carries no masquerade (IDNETMASQ stays) and opens no LAN→WAN path (the guard's DROP stands).
/// <para/>
/// Every command string lives in THIS one ops class (the find-a-way ownership discipline), pure and testable
/// NetConfig-style (the builders take data and return <see cref="NetCommand"/> lists; no host needed), so a later
/// nft-native swap is local. Flow offloading bypasses netfilter hooks for offloaded flows, so while the guard is armed
/// fw4 flow offloading is disabled through UCI (<c>firewall.@defaults[0].flow_offloading</c> / <c>flow_offloading_hw</c>,
/// snapshot → restore on release; the committed UCI value re-applies on every fw4 reload). The accepted trade-off: no
/// offload acceleration while the tunnel is the intended path — the kill-switch promise outranks throughput.</summary>
public static class OpenWrtGateway
{
    /// <summary>The nat POSTROUTING chain: LAN→TUN MASQUERADE to the router's overlay IP.</summary>
    public const string MasqChain = "IDNETMASQ";

    /// <summary>The v4 filter FORWARD chain: allow LAN→TUN + established/related back, drop LAN→WAN while armed.</summary>
    public const string FwdChain = "IDNETFWD";

    /// <summary>The v6 twin (ip6tables filter FORWARD): the mesh is dual-stack (spec #639), so a live session's tunnel
    /// interface gets the v4 chain's ACCEPT pair; while armed the guard otherwise blocks forwarded v6 to WAN.
    /// LAN-local v6 (link-local, multicast, configured prefixes) is unaffected.</summary>
    public const string FwdChainV6 = "IDNETFWD6";

    /// <summary>The v4 rotation slot (#246-style hardening): the never-published candidate a refresh fills COMPLETE
    /// while the FORWARD jump still lives on <see cref="FwdChain"/>, then the jump swaps over in place — a refresh
    /// never leaves FORWARD without a guard jump (the flush-then-refill fail-open window is gone). A substring twin
    /// of <see cref="FwdChain"/>, so <see cref="LeftoversPresent"/> detects it with the same marker.</summary>
    public const string FwdChainAlt = "IDNETFWD2";

    /// <summary>The v6 rotation slot, twin of <see cref="FwdChainAlt"/> for ip6tables (substring twin of
    /// <see cref="FwdChainV6"/>).</summary>
    public const string FwdChainV6Alt = "IDNETFWD62";

    /// <summary>The persisted flow-offload snapshot (under the client state dir): survives a crashed run so
    /// <c>cleanup-routing</c> / the guard drain can restore the operator's offload setting. Absent = offload not
    /// disabled by us (nothing to restore).</summary>
    internal static string OffloadSnapshotPath => Path.Combine(ConfigPaths.Directory, "openwrt-offload.json");

    // ---- MASQUERADE (SNAT of forwarded LAN traffic to the router's overlay IP) ----------------------------------

    /// <summary>The ordered MASQUERADE install (exposed for tests; no execution): ensure the named nat chain, flush it
    /// (converge over a crashed run), one MASQUERADE per LAN CIDR entering the TUN, then the check-then-insert
    /// POSTROUTING jump. MASQUERADE picks the outgoing interface's address — the TUN's overlay IP — so the exit sees
    /// the router as source and replies un-NAT back to the LAN client.</summary>
    public static IReadOnlyList<NetCommand> MasqCommands(string tunIface, IReadOnlyList<string> lanCidrs) =>
    [
        new("iptables", $"-t nat -N {MasqChain}", Quiet: true),
        new("iptables", $"-t nat -F {MasqChain}"),
        .. lanCidrs.Where(IsV4).Select(c => new NetCommand("iptables", $"-t nat -A {MasqChain} -s {c} -o {tunIface} -j MASQUERADE")),
        Hook("iptables", "-t nat ", "POSTROUTING", $"-j {MasqChain}"),
    ];

    /// <summary>The MASQUERADE teardown (exposed for tests; no execution) — all best effort: unhook, flush, delete.
    /// Absent chains read as success (idempotent).</summary>
    public static IReadOnlyList<NetCommand> MasqRemoveCommands() =>
    [
        new("iptables", $"-t nat -D POSTROUTING -j {MasqChain}", Quiet: true),
        new("iptables", $"-t nat -F {MasqChain}", Quiet: true),
        new("iptables", $"-t nat -X {MasqChain}", Quiet: true),
    ];

    // ---- FORWARD leak guard (IPv4 + IPv6) -----------------------------------------------------------------------

    /// <summary>The ordered v4 FORWARD guard fill of ONE chain (exposed for tests; no execution) — the candidate of a
    /// rotation, never published while it is filled. Order is load-bearing: the tunnel-interface ACCEPT keeps a working
    /// session working while the block stands, established/related back from the TUN keeps replies flowing,
    /// LAN-destination ACCEPTs keep LAN-local forwarding, the carve-out jump (#373) lets per-destination DIRECT allows
    /// pass, and the catch-all DROP last blocks everything else forwarded (LAN→WAN). The chain is flushed first so a
    /// rotation always lands on exactly these rules (a crashed run's half-filled slot converges).</summary>
    public static IReadOnlyList<NetCommand> GuardFillCommands(GuardPolicy policy, string chain)
    {
        var rules = new List<NetCommand>
        {
            new("iptables", $"-t filter -N {chain}", Quiet: true),
            new("iptables", $"-t filter -F {chain}"),
        };
        if (policy.TunnelInterface is { Length: > 0 } tun)
        {
            rules.Add(new("iptables", $"-t filter -A {chain} -o {tun} -j ACCEPT")); // into the tunnel — the intended path
            rules.Add(new("iptables", $"-t filter -A {chain} -i {tun} -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT")); // replies back
        }

        foreach (var cidr in policy.LanCidrs.Where(IsV4))
        {
            rules.Add(new("iptables", $"-t filter -A {chain} -d {cidr} -j ACCEPT")); // LAN-destination stays (LAN-local forwarding)
        }

        rules.Add(new("iptables", $"-t filter -N {LeakGuard.CarveChain}", Quiet: true)); // the router's per-destination DIRECT allows (#373)
        rules.Add(new("iptables", $"-t filter -A {chain} -j {LeakGuard.CarveChain}"));
        rules.Add(new("iptables", $"-t filter -A {chain} -j DROP")); // everything else forwarded: LAN→WAN blocked while armed
        return rules;
    }

    /// <summary>The complete v4 FORWARD guard install/refresh (exposed for tests; no execution) — the #246-style atomic
    /// rotation: the candidate chain (the rotation name the jump does NOT live on) is filled COMPLETE off-jump, then the
    /// FORWARD jump is re-pointed onto it with a single <c>-R FORWARD &lt;rulenum&gt;</c> replacement and the retired
    /// chain is flushed + deleted best effort. The jump is never deleted before its replacement exists — there is no
    /// moment without a guard, so a refresh can never fail open. A failure before the re-point leaves the old chain AND
    /// the jump exactly as they were; the half-filled candidate is inert (the next rotation flushes it, the teardown
    /// drains it). With no live jump in <paramref name="forwardDump"/> this is the first install and keeps the
    /// check-then-insert hook (the jump arrives only once the chain is complete). A jump whose rule position the dump
    /// cannot locate fails loudly instead of falling back to delete-then-insert, which would re-open the fail-open
    /// window.</summary>
    public static IReadOnlyList<NetCommand> GuardCommands(GuardPolicy policy, string? forwardDump)
    {
        var (live, rule) = ForwardJump(forwardDump, FwdChain, FwdChainAlt);
        var candidate = live == FwdChain ? FwdChainAlt : FwdChain;
        var rules = new List<NetCommand>(GuardFillCommands(policy, candidate));
        if (live is null)
        {
            rules.Add(Hook("iptables", "-t filter ", "FORWARD", $"-j {candidate}")); // first install: fill, then hook once
            return rules;
        }

        if (rule is not { } position)
        {
            throw new InvalidOperationException($"the FORWARD jump to {live} is there but its rule position is unreadable — cannot re-point it atomically, the working chain stands untouched");
        }

        rules.Add(new("iptables", $"-t filter -R FORWARD {position} -j {candidate}")); // the atomic swap: the candidate is complete before this line, the old chain stands until after it
        rules.Add(new("iptables", $"-t filter -F {live}", Quiet: true)); // retire the old chain — best effort: nothing jumps to it anymore
        rules.Add(new("iptables", $"-t filter -X {live}", Quiet: true));
        return rules;
    }

    /// <summary>The v6 fill twin (exposed for tests; no execution): the mesh is dual-stack (spec #639), so the tunnel
    /// interface gets the same ACCEPT pair the v4 chain carries — forwarded v6 INTO the tunnel passes, and the replies
    /// back from it ride the created states. Without a tunnel interface (a guard armed before the session) there is no
    /// v6 path to open: the guard blocks forwarded v6 to WAN while armed; link-local, multicast and the configured v6
    /// LAN prefixes stay (LAN-local v6 unaffected), then the carve-out jump and the catch-all DROP.</summary>
    public static IReadOnlyList<NetCommand> GuardFillCommandsV6(GuardPolicy policy, string chain)
    {
        var rules = new List<NetCommand>
        {
            new("ip6tables", $"-N {chain}", Quiet: true),
            new("ip6tables", $"-F {chain}"),
        };
        if (policy.TunnelInterface is { Length: > 0 } tun) // spec #639: the mesh's v6 path — the same pair the v4 chain carries
        {
            rules.Add(new("ip6tables", $"-A {chain} -o {tun} -j ACCEPT")); // into the tunnel — the intended path
            rules.Add(new("ip6tables", $"-A {chain} -i {tun} -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT")); // replies back
        }

        rules.Add(new("ip6tables", $"-A {chain} -d fe80::/10 -j ACCEPT")); // link-local: ND, RA, mDNS/DNS-SD
        rules.Add(new("ip6tables", $"-A {chain} -d ff00::/8 -j ACCEPT")); // multicast
        foreach (var cidr in policy.LanCidrs.Where(IsV6))
        {
            rules.Add(new("ip6tables", $"-A {chain} -d {cidr} -j ACCEPT"));
        }

        rules.Add(new("ip6tables", $"-N {LeakGuard.CarveChainV6}", Quiet: true));
        rules.Add(new("ip6tables", $"-A {chain} -j {LeakGuard.CarveChainV6}"));
        rules.Add(new("ip6tables", $"-A {chain} -j DROP"));
        return rules;
    }

    /// <summary>The v6 rotation twin of <see cref="GuardCommands"/> (exposed for tests; no execution) — the same
    /// fill-then-swap-then-retire order on <see cref="FwdChainV6"/> / <see cref="FwdChainV6Alt"/>.</summary>
    public static IReadOnlyList<NetCommand> GuardCommandsV6(GuardPolicy policy, string? forwardDump)
    {
        var (live, rule) = ForwardJump(forwardDump, FwdChainV6, FwdChainV6Alt);
        var candidate = live == FwdChainV6 ? FwdChainV6Alt : FwdChainV6;
        var rules = new List<NetCommand>(GuardFillCommandsV6(policy, candidate));
        if (live is null)
        {
            rules.Add(Hook("ip6tables", "", "FORWARD", $"-j {candidate}"));
            return rules;
        }

        if (rule is not { } position)
        {
            throw new InvalidOperationException($"the FORWARD jump to {live} is there but its rule position is unreadable — cannot re-point it atomically, the working chain stands untouched");
        }

        rules.Add(new("ip6tables", $"-R FORWARD {position} -j {candidate}"));
        rules.Add(new("ip6tables", $"-F {live}", Quiet: true));
        rules.Add(new("ip6tables", $"-X {live}", Quiet: true));
        return rules;
    }

    /// <summary>Pure: the FORWARD guard jump's chain name and 1-based rule number (its position among the <c>-A</c> rule
    /// lines — how <c>-R FORWARD &lt;rulenum&gt;</c> counts) in an <c>-S FORWARD</c> dump; (null, null) when the dump is
    /// unreadable or holds no guard jump. Suffix-exact matching: <c>-j IDNETFWD2</c> never reads as a jump to the primary
    /// (and a v4 jump never reads as a v6 one) — the LeakGuard.LiveJump idiom (#246), owned here with the command strings.</summary>
    public static (string? Name, int? Rule) ForwardJump(string? forwardDump, string primary, string alt)
    {
        if (forwardDump is null)
        {
            return (null, null);
        }

        var rule = 0;
        foreach (var line in forwardDump.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("-A ", StringComparison.Ordinal))
            {
                continue;
            }

            rule++;
            if (trimmed.EndsWith($"-j {primary}", StringComparison.Ordinal))
            {
                return (primary, rule);
            }

            if (trimmed.EndsWith($"-j {alt}", StringComparison.Ordinal))
            {
                return (alt, rule);
            }
        }

        return (null, null);
    }

    /// <summary>The guard teardown (exposed for tests; no execution) — all best effort: unhook BOTH rotation names of
    /// both families first, then flush + delete both chains of each family (the rotation slot a crashed refresh left
    /// behind drains here too). Absent chains read as success (idempotent). The carve-out chains are session-scoped and
    /// drain with <see cref="NetConfig.CleanupRouting"/> (never here), so a standing guard's jump keeps them undeletable
    /// until the routing drain runs.</summary>
    public static IReadOnlyList<NetCommand> GuardRemoveCommands() =>
    [
        new("iptables", $"-t filter -D FORWARD -j {FwdChain}", Quiet: true),
        new("iptables", $"-t filter -D FORWARD -j {FwdChainAlt}", Quiet: true),
        new("iptables", $"-t filter -F {FwdChain}", Quiet: true),
        new("iptables", $"-t filter -X {FwdChain}", Quiet: true),
        new("iptables", $"-t filter -F {FwdChainAlt}", Quiet: true),
        new("iptables", $"-t filter -X {FwdChainAlt}", Quiet: true),
        new("ip6tables", $"-D FORWARD -j {FwdChainV6}", Quiet: true),
        new("ip6tables", $"-D FORWARD -j {FwdChainV6Alt}", Quiet: true),
        new("ip6tables", $"-F {FwdChainV6}", Quiet: true),
        new("ip6tables", $"-X {FwdChainV6}", Quiet: true),
        new("ip6tables", $"-F {FwdChainV6Alt}", Quiet: true),
        new("ip6tables", $"-X {FwdChainV6Alt}", Quiet: true),
    ];

    // ---- flow offload (UCI snapshot/restore while the guard is armed) -------------------------------------------

    /// <summary>The operator's fw4 flow-offload setting, captured before we disable it (null = the option was unset).
    /// Persisted so a crashed run's disable is restorable by <c>cleanup-routing</c> / the guard drain.</summary>
    public sealed record OffloadSnapshot(string? FlowOffloading, string? FlowOffloadingHw);

    /// <summary>The offload disable (exposed for tests; no execution): both toggles to 0, commit, fw4 reload so the
    /// runtime actually drops offloaded flows (a UCI change alone only takes effect at the next reload).</summary>
    public static IReadOnlyList<NetCommand> OffloadDisableCommands() =>
    [
        new("uci", "set firewall.@defaults[0].flow_offloading=0"),
        new("uci", "set firewall.@defaults[0].flow_offloading_hw=0"),
        new("uci", "commit firewall"),
        new("/etc/init.d/firewall", "reload"),
    ];

    /// <summary>The offload restore (exposed for tests; no execution): each option back to its captured value (unset →
    /// delete), commit, fw4 reload. Restoring re-applies the operator's acceleration once the guard is released.</summary>
    public static IReadOnlyList<NetCommand> OffloadRestoreCommands(OffloadSnapshot snapshot) =>
    [
        RestoreOption("flow_offloading", snapshot.FlowOffloading),
        RestoreOption("flow_offloading_hw", snapshot.FlowOffloadingHw),
        new("uci", "commit firewall"),
        new("/etc/init.d/firewall", "reload"),
    ];

    private static NetCommand RestoreOption(string option, string? value) =>
        value is null
            ? new("uci", $"delete firewall.@defaults[0].{option}", Quiet: true)
            : new("uci", $"set firewall.@defaults[0].{option}={value}");

    // ---- fw4 zone (the TUN registered with OpenWrt's firewall, #406) ----------------------------------------------

    /// <summary>The fw4 zone idnet owns: matches every <c>idnet*</c> TUN (<c>device 'idnet+'</c>).</summary>
    public const string FirewallZone = "idnet";

    /// <summary>The named UCI section of the <c>lan → idnet</c> forwarding idnet creates.</summary>
    public const string FirewallForwardingSection = "idnet_lan";

    /// <summary>The fw4 zone plan (pure, exposed for tests; no execution) from a captured <c>uci show firewall</c>.
    /// No zone named <c>idnet</c> → create it (<c>device 'idnet+'</c>, <c>input REJECT</c> (the verdict mesh-originated
    /// packets to the router got with no zone), <c>output ACCEPT</c> for the router's own tunnel traffic,
    /// <c>forward REJECT</c> against idnet→idnet transit; no <c>masq</c>, no <c>mtu_fix</c>). The LAN zone (the one whose
    /// <c>network</c> lists <c>lan</c>) with no forwarding from it into <c>idnet</c> → add the <c>idnet_lan</c> forwarding.
    /// No LAN zone and no forwarding into <c>idnet</c> at all → throws with the <c>uci</c> recipe to add it by hand.
    /// Anything planned ends with <c>uci commit firewall</c> + an fw4 reload; otherwise the plan is empty, so a reconnect
    /// commits and reloads nothing. An existing zone or forwarding is never rewritten (operator edits survive), and there
    /// is no <c>idnet → lan</c> forwarding (#180).</summary>
    public static IReadOnlyList<NetCommand> FirewallZonePlan(string uciShowFirewall)
    {
        var sections = ParseUciShow(uciShowFirewall);
        var zones = sections.Where(s => s.Type == "zone").ToList();
        var forwardings = sections.Where(s => s.Type == "forwarding").ToList();
        var zoneSection = $"firewall.{FirewallZone}";
        var fwdSection = $"firewall.{FirewallForwardingSection}";

        var plan = new List<NetCommand>();
        if (!zones.Any(z => z.Values("name").Contains(FirewallZone, StringComparer.Ordinal)))
        {
            plan.Add(new("uci", $"set {zoneSection}=zone"));
            plan.Add(new("uci", $"set {zoneSection}.name={FirewallZone}"));
            plan.Add(new("uci", $"delete {zoneSection}.device", Quiet: true));
            plan.Add(new("uci", $"add_list {zoneSection}.device=idnet+"));
            plan.Add(new("uci", $"set {zoneSection}.input=REJECT"));
            plan.Add(new("uci", $"set {zoneSection}.output=ACCEPT"));
            plan.Add(new("uci", $"set {zoneSection}.forward=REJECT"));
        }

        var lan = zones
            .Where(z => z.Values("network").Contains("lan", StringComparer.Ordinal))
            .Select(z => z.Values("name").FirstOrDefault())
            .FirstOrDefault(n => !string.IsNullOrEmpty(n));
        if (lan is not null)
        {
            if (!forwardings.Any(f => f.Values("src").Contains(lan, StringComparer.Ordinal) && f.Values("dest").Contains(FirewallZone, StringComparer.Ordinal)))
            {
                plan.Add(new("uci", $"set {fwdSection}=forwarding"));
                plan.Add(new("uci", $"set {fwdSection}.src={lan}"));
                plan.Add(new("uci", $"set {fwdSection}.dest={FirewallZone}"));
            }
        }
        else if (!forwardings.Any(f => f.Values("dest").Contains(FirewallZone, StringComparer.Ordinal)))
        {
            throw new InvalidOperationException(
                $"no fw4 zone lists the network 'lan', so the LAN cannot be forwarded into the tunnel — add the forwarding by hand, then reconnect: " +
                $"uci set {fwdSection}=forwarding; uci set {fwdSection}.src=<your LAN zone>; uci set {fwdSection}.dest={FirewallZone}; uci commit firewall; /etc/init.d/firewall reload");
        }

        if (plan.Count > 0)
        {
            plan.Add(new("uci", "commit firewall"));
            plan.Add(new("/etc/init.d/firewall", "reload"));
        }

        return plan;
    }

    /// <summary>The fw4 zone removal of <c>uninstall-service</c> (exposed for tests; no execution): both sections deleted
    /// best effort (absent reads as success), commit, fw4 reload. Disconnect, the procd stop hook and
    /// <c>cleanup-routing</c> never run it — the zone is configuration, inert while no <c>idnet*</c> device exists.</summary>
    public static IReadOnlyList<NetCommand> FirewallZoneRemoveCommands() =>
    [
        new("uci", $"delete firewall.{FirewallForwardingSection}", Quiet: true),
        new("uci", $"delete firewall.{FirewallZone}", Quiet: true),
        new("uci", "commit firewall"),
        new("/etc/init.d/firewall", "reload"),
    ];

    private sealed class UciSection
    {
        public string? Type { get; set; }
        public Dictionary<string, List<string>> Options { get; } = new(StringComparer.Ordinal);
        public IReadOnlyList<string> Values(string option) => Options.TryGetValue(option, out var v) ? v : [];
    }

    /// <summary>Reads <c>uci show</c> lines (<c>firewall.&lt;section&gt;=&lt;type&gt;</c>,
    /// <c>firewall.&lt;section&gt;.&lt;option&gt;='a' 'b'</c>; anonymous sections as <c>@zone[N]</c>) into sections in
    /// order. A value's single-quoted tokens are split on whitespace too, so a list and a space-separated string read
    /// alike; an unquoted value reads as its whitespace-separated words.</summary>
    private static List<UciSection> ParseUciShow(string show)
    {
        var sections = new List<UciSection>();
        var byName = new Dictionary<string, UciSection>(StringComparer.Ordinal);
        foreach (var raw in show.Split('\n'))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].Split('.');
            if (key.Length is < 2 or > 3)
            {
                continue;
            }

            var value = line[(eq + 1)..];
            if (!byName.TryGetValue(key[1], out var section))
            {
                section = new UciSection();
                byName[key[1]] = section;
                sections.Add(section);
            }

            if (key.Length == 2)
            {
                section.Type = value.Trim().Trim('\'');
            }
            else
            {
                section.Options[key[2]] = UciTokens(value);
            }
        }

        return sections;
    }

    private static List<string> UciTokens(string value)
    {
        var quoted = Regex.Matches(value, "'([^']*)'").Select(m => m.Groups[1].Value).ToList();
        var source = quoted.Count > 0 ? quoted : [value];
        return [.. source.SelectMany(t => t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))];
    }

    // ---- production execution -----------------------------------------------------------------------------------

    /// <summary>Ensure the fw4 zone <c>idnet</c> and the <c>lan → idnet</c> forwarding (#406) — run first in session
    /// setup, before any routing, so a failure throws with nothing to tear down. Captures <c>uci show firewall</c>
    /// (bounded, #245; a failed capture throws with its stderr) and runs <see cref="FirewallZonePlan"/>: empty once
    /// the zone and a LAN forwarding stand, so a reconnect neither commits nor reloads fw4.</summary>
    public static void EnsureFirewallZone()
    {
        var show = TryRun("uci", "show firewall");
        if (show is not { ExitCode: 0 } ok)
        {
            var detail = show is not { } failed ? "uci could not run"
                : string.IsNullOrWhiteSpace(failed.StandardError) ? failed.StandardOutput.Trim() : failed.StandardError.Trim();
            throw new InvalidOperationException($"`uci show firewall` failed: {detail}");
        }

        var plan = FirewallZonePlan(ok.StandardOutput);
        if (plan.Count == 0)
        {
            return;
        }

        NetConfig.RunAll(plan);
        AppLog.Info("openwrt gateway: registered the tunnel with fw4 (zone 'idnet', device 'idnet+', lan → idnet forwarding)");
    }

    /// <summary>Install the LAN MASQUERADE for a live full tunnel (needs CAP_NET_ADMIN). Throws with the failing
    /// command's stderr — the engine then tears the routing down again. Idempotent over a crashed run.</summary>
    public static void Install(string tunIface, IReadOnlyList<string> lanCidrs) => NetConfig.RunAll(MasqCommands(tunIface, lanCidrs));

    /// <summary>Best-effort MASQUERADE teardown (never throws) — session teardown and crash recovery.</summary>
    public static void RemoveMasq() => NetConfig.RunAll(MasqRemoveCommands());

    /// <summary>Arm (or re-converge) the FORWARD guard from <paramref name="policy"/> and disable fw4 flow offloading
    /// while it stands. Throws with the failing command's stderr when the v4 half fails; the v6 half is skipped when
    /// ip6tables is absent (the host has no v6 stack to guard). When the v6 half fails AFTER the v4 half was published,
    /// a <see cref="PartialGuardInstallException"/> reports the partial install (#542, the same wrap #449 gave
    /// <see cref="LeakGuard.Install"/>): the IPv4 FORWARD block stands, so the caller keeps the arm and the session's
    /// Connected edge retries the v6 half (a clean pass disables the offload the partial install left enabled).
    /// Idempotent: a refresh is the #246-style atomic rotation (the candidate is filled off-jump, the FORWARD jump swaps
    /// over in place, the retired chain drains) — never a fail-open window — and leaves an already-disabled offload
    /// alone.</summary>
    public static void InstallGuard(GuardPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        InstallGuard(policy, CaptureForward, HasIp6Tables, NetConfig.RunAll);
        DisableOffload();
    }

    /// <summary>The seam form of <see cref="InstallGuard(GuardPolicy)"/>: the FORWARD dumps come from
    /// <paramref name="captureForward"/>, the ip6tables availability from <paramref name="hasIp6Tables"/>, and both
    /// rotations go through <paramref name="run"/>, so the v4-then-v6 ordering and the partial-install wrap (#542) are
    /// provable off-host, root-free (house style, cf. LeakGuard.Install's seam form). The offload disable stays on the
    /// public door — it is best-effort and outside the throw contract.</summary>
    internal static void InstallGuard(GuardPolicy policy, Func<string, string, string?> captureForward, Func<bool> hasIp6Tables, Action<IReadOnlyList<NetCommand>> run)
    {
        run(GuardCommands(policy, captureForward("iptables", "-t filter ")));
        if (hasIp6Tables())
        {
            try
            {
                run(GuardCommandsV6(policy, captureForward("ip6tables", "")));
            }
            catch (Exception ex)
            {
                // #542: the v4 FORWARD jump is already published — this is a PARTIAL install, not the plain
                // "nothing stands" failure: the caller keeps the arm, reports the error to the doctor, and the
                // session's Connected edge retries the v6 half. Same wrap LeakGuard.Install uses (#449).
                throw new PartialGuardInstallException($"the IPv4 guard stands; the IPv6 half failed: {ex.Message}", ex);
            }
        }
    }

    /// <summary>Remove the FORWARD guard and restore the operator's flow-offload setting. Best-effort, never throws.
    /// Spec #349: the return is the VERIFIED result — true only when the v4 guard jump AND chain are read back gone;
    /// false when the OS may still hold the block (a removal that could not be verified is never "restored").</summary>
    public static bool RemoveGuard()
    {
        try { NetConfig.RunAll(GuardRemoveCommands()); } catch { /* best effort by contract */ }
        RestoreOffload();
        return GuardGone();
    }

    /// <summary>The cheap installed-ness probe (the lifecycle mirrors it into /api/state): the v4 FORWARD jump is live
    /// on either rotation name. Never mutates; a probe that cannot run reads as not installed.</summary>
    public static bool GuardInstalled => Probe("iptables", $"-C FORWARD -j {FwdChain}") == 0 || Probe("iptables", $"-C FORWARD -j {FwdChainAlt}") == 0;

    /// <summary>Best-effort full gateway teardown (MASQUERADE + guard) — never throws. The guard's offload restore rides
    /// <see cref="RemoveGuard"/>; the MASQUERADE half is session-scoped.</summary>
    public static void Remove()
    {
        RemoveMasq();
        RemoveGuard();
    }

    /// <summary>The cleanup-routing leftovers probe (pure, exposed for tests): true when any idnet gateway chain
    /// survives in a captured <c>iptables -S</c> listing. A null listing (probe could not run) reads as clean —
    /// verification only ever upgrades a claimed success into an honest failure, never the reverse.
    /// <paramref name="includeLeakGuard"/> = false (the <c>--keep-leak-guard</c> run, spec #319) drops the FORWARD
    /// guard chains — they stand on purpose; the MASQUERADE chain is session-scoped and always counts.</summary>
    public static bool LeftoversPresent(string? natListing, string? filterListing, string? filter6Listing, bool includeLeakGuard = true) =>
        (natListing?.Contains(MasqChain, StringComparison.Ordinal) ?? false)
        || (includeLeakGuard && ((filterListing?.Contains(FwdChain, StringComparison.Ordinal) ?? false)
            || (filter6Listing?.Contains(FwdChainV6, StringComparison.Ordinal) ?? false)));

    /// <summary>The offload-snapshot leftovers probe (the dnsmasq-snapshot twin): a persisted snapshot means a run
    /// disabled fw4 flow offloading and never restored it — a crashed run must not read as "clean". The disable
    /// rides the guard, so a <c>--keep-leak-guard</c> run leaves it standing on purpose; the platform gates this
    /// probe on <c>includeLeakGuard</c> exactly like the FORWARD guard chains.</summary>
    public static bool OffloadLeftoversPresent() => File.Exists(OffloadSnapshotPath);

    // ---- LAN truth (#419): the router's LAN-side subnets — the bypass AND the MASQUERADE ----------------------------

    /// <summary>One row of the LAN truth capture: an interface and the unicast CIDRs it holds (v4 netmasked down to
    /// its subnet, v6 with its prefix length). The verdict — up, loopback/tunnel, <c>idnet*</c>, WAN device — belongs
    /// to <see cref="LanTruth"/>, never to the capture.</summary>
    public sealed record LanInterface(string Name, NetworkInterfaceType Type, OperationalStatus Status, IReadOnlyList<string> Cidrs);

    /// <summary>One session's LAN truth capture: the merged CIDR list the MASQUERADE and the LAN bypass share (the
    /// router's LAN interfaces minus the WAN devices, then the configured rows), and whether the WAN default-route
    /// capture succeeded. On failure the list carries NO WAN exclusion (today's MASQUERADE behaviour) and the
    /// session's bypass must fall back to the configured rows — a WAN subnet in the bypass would send traffic for
    /// WAN-side hosts (an upstream modem, a CGNAT range) around the tunnel.</summary>
    public sealed record LanTruthCapture(IReadOnlyList<string> Cidrs, bool WanCaptureOk);

    /// <summary>The WAN devices of the main table's default routes (pure, exposed for tests): the name following
    /// <c>dev</c> on EVERY line of <c>ip -4 route show default</c> / <c>ip -6 route show default</c> — a multipath
    /// answer's <c>nexthop</c> lines included, so a multi-WAN router's secondary WAN is excluded too. A null capture
    /// (the command could not run) contributes nothing. The kernel's own default routes are the verdict — fw4 zone
    /// names are operator-defined and would miss multi-WAN setups.</summary>
    public static IReadOnlySet<string> WanDevices(string? defaultRoutesV4, string? defaultRoutesV6)
    {
        var devices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var output in new[] { defaultRoutesV4, defaultRoutesV6 })
        {
            foreach (var line in (output ?? "").Split('\n'))
            {
                var tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i + 1 < tokens.Length; i++)
                {
                    if (tokens[i] == "dev")
                    {
                        devices.Add(tokens[i + 1]); // the device name always follows `dev`; a trailing `dev` adds nothing
                    }
                }
            }
        }

        return devices;
    }

    /// <summary>The router's LAN truth (pure, exposed for tests): the subnets of the interfaces that are UP, not
    /// loopback or a .NET-recognised tunnel, whose name does not start with <c>idnet</c> (the mesh TUN — .NET reports
    /// a Linux TUN as <see cref="NetworkInterfaceType.Unknown"/>, so the name check is the only thing that catches
    /// it) and that are not a WAN device (<see cref="WanDevices"/>), merged with the configured rows (direct first,
    /// as <see cref="MergeLanCidrs"/> does). This is the ONE LAN truth of the OpenWrt session: the MASQUERADE sources
    /// from it and the LAN bypass (the prio-96 rules) is its IPv4 part — the leak guard's allow-list is built
    /// elsewhere and is NOT this list.</summary>
    public static IReadOnlyList<string> LanTruth(IEnumerable<LanInterface> interfaces, IReadOnlySet<string> wanDevices, IReadOnlyList<string>? configured)
    {
        var direct = new List<string>();
        foreach (var ni in interfaces)
        {
            if (ni.Status != OperationalStatus.Up
                || ni.Type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                || ni.Name.StartsWith("idnet", StringComparison.Ordinal)
                || wanDevices.Contains(ni.Name))
            {
                continue;
            }

            direct.AddRange(ni.Cidrs);
        }

        return MergeLanCidrs(direct, configured);
    }

    /// <summary>The LAN bypass CIDRs of a truth (pure, exposed for tests): the IPv4 entries IN ORDER — table 200 and
    /// the prio-96 slot are IPv4-only (the prio-100 rule never carries v6), so the truth's v6 part stays out of the
    /// bypass.</summary>
    public static IReadOnlyList<string> BypassCidrs(IReadOnlyList<string> lanTruth) => [.. lanTruth.Where(IsV4)];

    /// <summary>The session-facing merged-LAN-truth accessor over <see cref="CaptureLanTruth"/> (the OpenWrt
    /// truth, #419): the router's LAN-side subnets merged with the configured <c>LocalSubnets</c> rows, v4 and v6
    /// alike. Kept per the issue's Approach ("LanCidrs keeps its signature"); the platform consumes
    /// <see cref="CaptureLanTruth"/> directly, and the MASQUERADE receives the truth via
    /// <see cref="Install"/>.</summary>
    public static IReadOnlyList<string> LanCidrs(TunnelRouting routing) => CaptureLanTruth(routing).Cidrs;

    /// <summary>Pure union/dedupe (exposed for tests): directly-connected first, then configured, blanks dropped,
    /// ordinal dedupe keeping first occurrence.</summary>
    public static IReadOnlyList<string> MergeLanCidrs(IReadOnlyList<string> direct, IReadOnlyList<string>? configured)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var cidr in direct.Concat(configured ?? []))
        {
            var trimmed = cidr.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    /// <summary>The session capture behind <see cref="LanCidrs"/>: the interface table as <see cref="LanInterface"/>
    /// rows, both default-route listings through the bounded <see cref="TryRun"/>, then the merged truth. A failed
    /// default-route capture Warns (naming the command) and returns the truth WITHOUT the WAN exclusion — the
    /// MASQUERADE keeps today's directly-connected list and the session's bypass falls back to the configured rows;
    /// a session never runs with a half-captured WAN set.</summary>
    public static LanTruthCapture CaptureLanTruth(TunnelRouting routing) =>
        CaptureLanTruth(routing, args => TryRun("ip", string.Join(' ', args)));

    /// <summary>The same capture with the two default-route listings injected (the test seam — the host-bound <c>ip</c>
    /// run is the only thing it stands in for; the runner receives each invocation's arguments and answers as
    /// <see cref="TryRun"/> would, null when the command could not run).</summary>
    internal static LanTruthCapture CaptureLanTruth(TunnelRouting routing, Func<string[], ProcessResult?> captureDefaultRoute)
    {
        var interfaces = CaptureLanInterfaces();
        var v4 = captureDefaultRoute(["-4", "route", "show", "default"]);
        var v6 = captureDefaultRoute(["-6", "route", "show", "default"]);
        if (v4 is { ExitCode: 0 } ok4 && v6 is { ExitCode: 0 } ok6)
        {
            return new LanTruthCapture(LanTruth(interfaces, WanDevices(ok4.StandardOutput, ok6.StandardOutput), routing.LocalSubnets), true);
        }

        foreach (var (command, result) in new[] { ("ip -4 route show default", v4), ("ip -6 route show default", v6) })
        {
            if (result is { ExitCode: 0 })
            {
                continue;
            }

            var detail = result is not { } failed ? "the command could not run"
                : string.IsNullOrWhiteSpace(failed.StandardError) ? failed.StandardOutput.Trim() : failed.StandardError.Trim();
            AppLog.Warn($"openwrt gateway: `{command}` failed ({detail}) — the LAN truth carries no WAN exclusion this session (the MASQUERADE keeps the directly-connected list, the LAN bypass falls back to the configured rows)");
        }

        return new LanTruthCapture(LanTruth(interfaces, new HashSet<string>(StringComparer.Ordinal), routing.LocalSubnets), false);
    }

    /// <summary>The host's interface table as LAN-truth rows (the CIDR arithmetic of the old directly-connected
    /// probe, moved unchanged): every interface with its unicast v4/v6 subnets — link-local v6 never needs a rule
    /// (the chain passes fe80::/10 anyway). No filtering here: the up/loopback/tunnel/<c>idnet*</c>/WAN verdicts are
    /// the pure <see cref="LanTruth"/>'s. An unreadable table reads as whatever was collected before it failed,
    /// logged at Debug.</summary>
    private static List<LanInterface> CaptureLanInterfaces()
    {
        var interfaces = new List<LanInterface>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                var cidrs = new List<string>();
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    var a = ua.Address;
                    if (a.AddressFamily == AddressFamily.InterNetwork && ua.IPv4Mask is { } mask)
                    {
                        var bytes = a.GetAddressBytes();
                        var maskBytes = mask.GetAddressBytes();
                        var net = new byte[4];
                        var prefix = 0;
                        for (var i = 0; i < 4; i++)
                        {
                            net[i] = (byte)(bytes[i] & maskBytes[i]);
                            prefix += BitOperations.PopCount(maskBytes[i]);
                        }

                        if (prefix is > 0 and <= 32)
                        {
                            cidrs.Add($"{new IPAddress(net)}/{prefix}");
                        }
                    }
                    else if (a.AddressFamily == AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal && ua.PrefixLength > 0)
                    {
                        cidrs.Add($"{a}/{ua.PrefixLength}");
                    }
                }

                interfaces.Add(new LanInterface(ni.Name, ni.NetworkInterfaceType, ni.OperationalStatus, cidrs));
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"openwrt gateway: interface table unreadable: {ex.Message} — LAN truth falls back to the configured LocalSubnets");
        }

        return interfaces;
    }

    // ---- offload snapshot persistence -----------------------------------------------------------------------------

    /// <summary>The offload snapshot save (#452): through <see cref="ServiceFiles.WriteSecretFile"/> — a temp file
    /// in the same directory, flushed and renamed over the target, so a crash mid-write can never leave a partial
    /// snapshot and "the file exists" again means "a complete snapshot was saved before the change".</summary>
    internal static void SaveOffloadSnapshot(OffloadSnapshot snapshot) =>
        ServiceFiles.WriteSecretFile(OffloadSnapshotPath, JsonSerializer.Serialize(snapshot));

    /// <summary>Parses the persisted offload snapshot file (#452): the record, or <c>null</c> for empty, truncated
    /// or non-JSON text — a partial write (ENOSPC mid-write, a power cut) must never read as a snapshot, so the
    /// recovery rules decide instead.</summary>
    public static OffloadSnapshot? ParseOffloadSnapshot(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<OffloadSnapshot>(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void DisableOffload()
    {
        try
        {
            if (File.Exists(OffloadSnapshotPath))
            {
                if (ParseOffloadSnapshot(File.ReadAllText(OffloadSnapshotPath)) is not null)
                {
                    return; // a parsable snapshot: already disabled by a standing guard (or a crashed run) — converge, never re-snapshot the disabled value
                }

                // An unparsable snapshot (#452 — a partial write or a power cut): recover instead of looping.
                // Recapturing the LIVE values is safe either way — if an earlier disable already ran, they read 0
                // and the later restore keeps offload off (the slower, guarded state), and the Warn names the
                // one-line re-enable.
                AppLog.Warn("openwrt gateway: the saved offload snapshot was unreadable — recaptured from the live fw4 config; if flow offloading was on, re-enable it: uci set firewall.@defaults[0].flow_offloading=1; uci commit firewall; /etc/init.d/firewall reload");
                File.Delete(OffloadSnapshotPath);
            }

            var snapshot = new OffloadSnapshot(CaptureUci("flow_offloading"), CaptureUci("flow_offloading_hw"));
            SaveOffloadSnapshot(snapshot);
            NetConfig.RunAll(OffloadDisableCommands());
            AppLog.Info("openwrt gateway: fw4 flow offloading disabled while the leak guard stands (snapshot saved — restored on release)");
        }
        catch (Exception ex)
        {
            // A failed offload disable must not fake the armed state, but the guard chains themselves stand — say so.
            AppLog.Warn($"openwrt gateway: could not disable fw4 flow offloading ({ex.Message}) — offloaded flows may bypass the guard");
        }
    }

    private static void RestoreOffload()
    {
        try
        {
            if (!File.Exists(OffloadSnapshotPath))
            {
                return; // nothing we disabled
            }

            var snapshot = ParseOffloadSnapshot(File.ReadAllText(OffloadSnapshotPath));
            if (snapshot is null)
            {
                // An unparsable snapshot (#452): the saved value is unrecoverable — leave the toggles as they are,
                // clear the leftover so cleanup-routing / Network reset stop reporting it, and name the re-enable.
                File.Delete(OffloadSnapshotPath);
                AppLog.Warn("openwrt gateway: could not read the saved offload setting — re-enable it if you had it on: uci set firewall.@defaults[0].flow_offloading=1; uci commit firewall; /etc/init.d/firewall reload");
                return;
            }

            NetConfig.RunAll(OffloadRestoreCommands(snapshot));
            File.Delete(OffloadSnapshotPath);
            AppLog.Info("openwrt gateway: fw4 flow offloading restored (the leak guard is released)");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"openwrt gateway: could not restore fw4 flow offloading ({ex.Message}) — restore it manually: uci set firewall.@defaults[0].flow_offloading=1; uci commit firewall; /etc/init.d/firewall reload");
        }
    }

    /// <summary>Reads one firewall UCI option (null when unset/unreadable — the snapshot records "was absent").</summary>
    private static string? CaptureUci(string option)
    {
        var result = TryRun("uci", $"get firewall.@defaults[0].{option}");
        return result is { ExitCode: 0 } r ? r.StandardOutput.Trim() : null;
    }

    // ---- process plumbing (bounded, #245) -------------------------------------------------------------------------

    private static readonly ProcessRunner Runner = new();
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The bounded xtables lock wait of the availability fallback (#245): a bare <c>-w</c> waits forever, so a
    /// stuck holder must not park the caller — the same 5 s floor the Linux leak guard uses.</summary>
    private const int LockWaitSeconds = 5;

    private static bool HasIp6Tables() => Probe("ip6tables", "-S FORWARD") == 0 || Probe("ip6tables", $"-w {LockWaitSeconds} -S FORWARD") == 0;

    /// <summary>The verified-gone probe: the v4 FORWARD jump is absent on BOTH rotation names AND both chains
    /// themselves are gone. A probe that cannot run reads as "may still stand" (false) — never a false restoration.</summary>
    private static bool GuardGone()
    {
        try
        {
            return Probe("iptables", $"-C FORWARD -j {FwdChain}") != 0
                && Probe("iptables", $"-C FORWARD -j {FwdChainAlt}") != 0
                && Probe("iptables", $"-S {FwdChain}") != 0
                && Probe("iptables", $"-S {FwdChainAlt}") != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The FORWARD rule dump the rotation reads the live jump's position from — the bounded <c>-w</c> fallback
    /// (#245), never the bare <c>-w</c> that waits forever for the xtables lock. A failed read arrives as null: the
    /// builder then takes the first-install path, whose check-then-insert hook never duplicates a jump already live.</summary>
    private static string? CaptureForward(string tool, string table)
    {
        var result = TryRun(tool, $"{table}-S FORWARD");
        if (result is { ExitCode: 0 } ok)
        {
            return ok.StandardOutput;
        }

        result = TryRun(tool, $"{table}-w {LockWaitSeconds} -S FORWARD");
        return result is { ExitCode: 0 } r ? r.StandardOutput : null;
    }

    private static int Probe(string fileName, string arguments)
    {
        try { return Runner.Run(fileName, ProcessRunner.SplitArguments(arguments), ProbeTimeout).ExitCode; }
        catch { return -1; }
    }

    private static ProcessResult? TryRun(string fileName, string arguments)
    {
        try { return Runner.Run(fileName, ProcessRunner.SplitArguments(arguments), ProbeTimeout); }
        catch { return null; }
    }

    /// <summary>A check-then-insert jump (the NetConfig idiom): <c>-C</c> probe, <c>-I</c> (position 1) only when absent
    /// — inserted at the head, which orders idnet's jump among the iptables-nft rules of that chain only, and a re-run
    /// after a crash never duplicates the jump. fw4's verdict comes from its own <c>inet fw4</c> base chain on the same
    /// hook, which no position here can outvote — the fw4 zone (<see cref="EnsureFirewallZone"/>) makes it accept
    /// LAN→<c>idnet*</c> (#406).</summary>
    private static NetCommand Hook(string tool, string table, string chain, string rule) =>
        new(tool, $"{table}-I {chain} {rule}", Check: $"{table}-C {chain} {rule}");

    private static bool IsV4(string cidr) =>
        IPAddress.TryParse(cidr, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
        || (cidr.IndexOf('/') > 0 && IPAddress.TryParse(cidr[..cidr.IndexOf('/')], out var net) && net.AddressFamily == AddressFamily.InterNetwork);

    private static bool IsV6(string cidr) =>
        (IPAddress.TryParse(cidr, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
        || (cidr.IndexOf('/') > 0 && IPAddress.TryParse(cidr[..cidr.IndexOf('/')], out var net) && net.AddressFamily == AddressFamily.InterNetworkV6);
}
