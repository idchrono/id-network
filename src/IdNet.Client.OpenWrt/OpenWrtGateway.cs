using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Text.Json;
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
/// SNAT + guard, via <c>iptables-nft</c> in NAMED idnet chains that coexist with fw4's own table (fw4 flushes only its
/// own <c>inet fw4</c> table on reload, so idnet's chains and NAT survive — acceptance case proves it).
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

    /// <summary>The v6 twin (ip6tables filter FORWARD): the mesh stays IPv4-only, so the guard blocks forwarded v6 to
    /// WAN while armed; LAN-local v6 (link-local, multicast, configured prefixes) is unaffected.</summary>
    public const string FwdChainV6 = "IDNETFWD6";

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

    /// <summary>The ordered v4 FORWARD guard fill (exposed for tests; no execution). Order is load-bearing: the
    /// tunnel-interface ACCEPT keeps a working session working while the block stands, established/related back from
    /// the TUN keeps replies flowing, LAN-destination ACCEPTs keep LAN-local forwarding, the carve-out jump (#373)
    /// lets per-destination DIRECT allows pass, and the catch-all DROP last blocks everything else forwarded
    /// (LAN→WAN). The chain is flushed first so a re-install converges over a crashed run.</summary>
    public static IReadOnlyList<NetCommand> GuardCommands(GuardPolicy policy)
    {
        var rules = new List<NetCommand>
        {
            new("iptables", $"-t filter -N {FwdChain}", Quiet: true),
            new("iptables", $"-t filter -F {FwdChain}"),
        };
        if (policy.TunnelInterface is { Length: > 0 } tun)
        {
            rules.Add(new("iptables", $"-t filter -A {FwdChain} -o {tun} -j ACCEPT")); // into the tunnel — the intended path
            rules.Add(new("iptables", $"-t filter -A {FwdChain} -i {tun} -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT")); // replies back
        }

        foreach (var cidr in policy.LanCidrs.Where(IsV4))
        {
            rules.Add(new("iptables", $"-t filter -A {FwdChain} -d {cidr} -j ACCEPT")); // LAN-destination stays (LAN-local forwarding)
        }

        rules.Add(new("iptables", $"-t filter -N {LeakGuard.CarveChain}", Quiet: true)); // the router's per-destination DIRECT allows (#373)
        rules.Add(new("iptables", $"-t filter -A {FwdChain} -j {LeakGuard.CarveChain}"));
        rules.Add(new("iptables", $"-t filter -A {FwdChain} -j DROP")); // everything else forwarded: LAN→WAN blocked while armed
        rules.Add(Hook("iptables", "-t filter ", "FORWARD", $"-j {FwdChain}"));
        return rules;
    }

    /// <summary>The v6 twin (exposed for tests; no execution): the mesh is IPv4-only so there is no TUN ACCEPT — the
    /// guard blocks forwarded v6 to WAN while armed; link-local, multicast and the configured v6 LAN prefixes stay
    /// (LAN-local v6 unaffected), then the carve-out jump and the catch-all DROP.</summary>
    public static IReadOnlyList<NetCommand> GuardCommandsV6(GuardPolicy policy)
    {
        var rules = new List<NetCommand>
        {
            new("ip6tables", $"-N {FwdChainV6}", Quiet: true),
            new("ip6tables", $"-F {FwdChainV6}"),
            new("ip6tables", $"-A {FwdChainV6} -d fe80::/10 -j ACCEPT"), // link-local: ND, RA, mDNS/DNS-SD
            new("ip6tables", $"-A {FwdChainV6} -d ff00::/8 -j ACCEPT"), // multicast
        };
        foreach (var cidr in policy.LanCidrs.Where(IsV6))
        {
            rules.Add(new("ip6tables", $"-A {FwdChainV6} -d {cidr} -j ACCEPT"));
        }

        rules.Add(new("ip6tables", $"-N {LeakGuard.CarveChainV6}", Quiet: true));
        rules.Add(new("ip6tables", $"-A {FwdChainV6} -j {LeakGuard.CarveChainV6}"));
        rules.Add(new("ip6tables", $"-A {FwdChainV6} -j DROP"));
        rules.Add(Hook("ip6tables", "", "FORWARD", $"-j {FwdChainV6}"));
        return rules;
    }

    /// <summary>The guard teardown (exposed for tests; no execution) — all best effort: unhook both families, flush +
    /// delete both chains. The carve-out chains are session-scoped and drain with <see cref="NetConfig.CleanupRouting"/>
    /// (never here), so a standing guard's jump keeps them undeletable until the routing drain runs.</summary>
    public static IReadOnlyList<NetCommand> GuardRemoveCommands() =>
    [
        new("iptables", $"-t filter -D FORWARD -j {FwdChain}", Quiet: true),
        new("iptables", $"-t filter -F {FwdChain}", Quiet: true),
        new("iptables", $"-t filter -X {FwdChain}", Quiet: true),
        new("ip6tables", $"-D FORWARD -j {FwdChainV6}", Quiet: true),
        new("ip6tables", $"-F {FwdChainV6}", Quiet: true),
        new("ip6tables", $"-X {FwdChainV6}", Quiet: true),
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

    // ---- production execution -----------------------------------------------------------------------------------

    /// <summary>Install the LAN MASQUERADE for a live full tunnel (needs CAP_NET_ADMIN). Throws with the failing
    /// command's stderr — the engine then tears the routing down again. Idempotent over a crashed run.</summary>
    public static void Install(string tunIface, IReadOnlyList<string> lanCidrs) => NetConfig.RunAll(MasqCommands(tunIface, lanCidrs));

    /// <summary>Best-effort MASQUERADE teardown (never throws) — session teardown and crash recovery.</summary>
    public static void RemoveMasq() => NetConfig.RunAll(MasqRemoveCommands());

    /// <summary>Arm (or re-converge) the FORWARD guard from <paramref name="policy"/> and disable fw4 flow offloading
    /// while it stands. Throws with the failing command's stderr when the v4 half fails; the v6 half is skipped when
    /// ip6tables is absent (the host has no v6 stack to guard). Idempotent: a refresh re-fills the chains and leaves an
    /// already-disabled offload alone.</summary>
    public static void InstallGuard(GuardPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        NetConfig.RunAll(GuardCommands(policy));
        if (HasIp6Tables())
        {
            NetConfig.RunAll(GuardCommandsV6(policy));
        }

        DisableOffload();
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

    /// <summary>The cheap installed-ness probe (the lifecycle mirrors it into /api/state): the v4 FORWARD jump is live.
    /// Never mutates; a probe that cannot run reads as not installed.</summary>
    public static bool GuardInstalled => Probe("iptables", $"-C FORWARD -j {FwdChain}") == 0;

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

    // ---- LAN CIDR truth -------------------------------------------------------------------------------------------

    /// <summary>The LAN prefixes the MASQUERADE sources from: the host's directly-connected subnets ∪ the configured
    /// <c>LocalSubnets</c> (the same LAN truth the tunnel's LAN-bypass routing and the guard's allow-list use), deduped
    /// in order. An unreadable interface table falls back to the configured list, never to "no LAN".</summary>
    public static IReadOnlyList<string> LanCidrs(TunnelRouting routing) =>
        MergeLanCidrs(DirectlyConnectedCidrs(), routing.LocalSubnets);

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

    /// <summary>The host's directly-connected v4/v6 subnets from its own interface table (the router's br-lan and any
    /// other physical LAN). The tunnel's own addresses are excluded (the guard's interface exemption already covers
    /// them); an unreadable table reads as empty.</summary>
    internal static List<string> DirectlyConnectedCidrs()
    {
        var cidrs = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!MacProbe.IsPhysicalLanInterface(ni.Name, ni.NetworkInterfaceType, ni.OperationalStatus))
                {
                    continue;
                }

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
                        cidrs.Add($"{a}/{ua.PrefixLength}"); // link-local v6 never needs a rule — the chain passes fe80::/10 anyway
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"openwrt gateway: interface table unreadable: {ex.Message} — LAN truth falls back to the configured LocalSubnets");
        }

        return cidrs;
    }

    // ---- offload snapshot persistence -----------------------------------------------------------------------------

    private static void DisableOffload()
    {
        try
        {
            if (File.Exists(OffloadSnapshotPath))
            {
                return; // already disabled by a standing guard (or a crashed run) — converge, never re-snapshot the disabled value
            }

            var snapshot = new OffloadSnapshot(CaptureUci("flow_offloading"), CaptureUci("flow_offloading_hw"));
            ServiceFiles.EnsureDirectory(ConfigPaths.Directory);
            File.WriteAllText(OffloadSnapshotPath, JsonSerializer.Serialize(snapshot));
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

            var snapshot = JsonSerializer.Deserialize<OffloadSnapshot>(File.ReadAllText(OffloadSnapshotPath));
            if (snapshot is not null)
            {
                NetConfig.RunAll(OffloadRestoreCommands(snapshot));
            }

            File.Delete(OffloadSnapshotPath);
            AppLog.Info("openwrt gateway: fw4 flow offloading restored (the leak guard is released)");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"openwrt gateway: could not restore fw4 flow offloading ({ex.Message}) — restore it manually: uci revert firewall; /etc/init.d/firewall reload");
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

    /// <summary>The verified-gone probe: the v4 FORWARD jump is absent AND the chain itself is gone. A probe that
    /// cannot run reads as "may still stand" (false) — never a false restoration.</summary>
    private static bool GuardGone()
    {
        try
        {
            return Probe("iptables", $"-C FORWARD -j {FwdChain}") != 0 && Probe("iptables", $"-S {FwdChain}") != 0;
        }
        catch
        {
            return false;
        }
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
    /// — inserted at the head so the idnet chain evaluates before fw4's own forward rules within the iptables-nft
    /// table, and a re-run after a crash never duplicates the jump.</summary>
    private static NetCommand Hook(string tool, string table, string chain, string rule) =>
        new(tool, $"{table}-I {chain} {rule}", Check: $"{table}-C {chain} {rule}");

    private static bool IsV4(string cidr) =>
        IPAddress.TryParse(cidr, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
        || (cidr.IndexOf('/') > 0 && IPAddress.TryParse(cidr[..cidr.IndexOf('/')], out var net) && net.AddressFamily == AddressFamily.InterNetwork);

    private static bool IsV6(string cidr) =>
        (IPAddress.TryParse(cidr, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
        || (cidr.IndexOf('/') > 0 && IPAddress.TryParse(cidr[..cidr.IndexOf('/')], out var net) && net.AddressFamily == AddressFamily.InterNetworkV6);
}
