using System.Net;
using System.Net.Sockets;

namespace IdNet.Core.Net;

/// <summary>The macOS form of the leak guard (the pf twin of Linux' <see cref="LeakGuard"/> chain, plan leak-guard-desktop):
/// a rule block that blocks the host's own outbound traffic while passing the allow-list — loopback, the tunnel interface,
/// the LANs, mDNS/SSDP/multicast/DHCP-shaped traffic, and idnet's own reach-the-server flows (Darwin has neither SO_MARK nor
/// a firewall program-match, so the server/DoH addresses ride a <c>const</c> pf table — the table IS the exemption). INPUT
/// stays open: a machine under the guard is still reachable FROM the LAN, and replies to LAN hosts ride the states the
/// inbound pass creates. The block lives in the dedicated <see cref="PfAnchor.GuardName"/> anchor (issue #254), loaded at
/// runtime and verified present in the kernel ruleset before "armed" is reported, so it survives the death of the tunnel —
/// a crashed session leaves the block, not a physical route — while never rewriting or reloading the host's
/// <c>/etc/pf.conf</c> (macOS 26 refuses a whole-file <c>pfctl -f</c> on a live pf, and the host file may not parse at all).
/// <para/>The block COEXISTS with <see cref="PfNat"/>'s anchor (com.apple/000.idnet-nat) and the retired DNS anchor; the anchor is a child
/// of the stock <c>anchor "com.apple/*"</c> wildcard, named to sort before Apple's own children, so our passes and
/// catch-all block are evaluated first (pf is first-match). The old marker block in <c>/etc/pf.conf</c> is legacy cleanup
/// only — <see cref="Remove"/> strips it once, byte-for-byte safely, and reloads the file only when it actually changed.
/// The block builders are pure data (testable off-macOS); execution needs root.
/// <para/>Spec #373: the block also declares the carve-out runtime table (<see cref="CarveTable"/>) and passes its
/// contents right before the catch-all — the per-destination allows for "this device" carve-outs live THERE (the
/// router keeps them in sync with its applied direct set), never inside the const tables a refresh rewrites. The
/// table's membership across anchor reloads is not guaranteed, so the guard's arm/refresh path re-syncs it from the
/// router's applied set (<c>IClientPlatform.ResyncCarveAllows</c>).</summary>
public static class PfLeakGuard
{
    internal const string MarkerBegin = "# idnet leak guard begin — managed by the idnet client; do not edit between markers";
    internal const string MarkerEnd = "# idnet leak guard end";

    /// <summary>The catch-all deny fragment every guard anchor must contain — the "armed" signature read back from the kernel.</summary>
    internal const string DenySignature = "block drop out quick";

    /// <summary>The server-address exemption table (pf names allow underscores; <c>const</c> — the ruleset rewrites it wholesale).</summary>
    internal const string ServerTable = "idnetguard";

    /// <summary>The pinned DoH-provider exemption table.</summary>
    internal const string DohTable = "idnetguard_doh";

    /// <summary>The carve-out runtime table (spec #373): the per-destination guard allows <c>LocalExitRouter</c>
    /// keeps for every DIRECT carve-out. NOT <c>const</c> — <c>pfctl -t … -T add/delete</c> owns its membership, so a
    /// guard refresh (which rewrites the const tables wholesale) never touches it; the router and the re-sync do.
    /// The block's passes reference it right before the catch-all, and its contents drain with the session (disarm
    /// and <c>cleanup-routing</c> empty it), never with the guard's #319 lifecycle.</summary>
    internal const string CarveTable = "idnetguard_carve";

    /// <summary>The pfctl arguments adding one destination to the carve-out table (exposed for tests; no execution) —
    /// the platform layer spawns them through its pfctl seam. A re-add of an existing address succeeds (pf tables are
    /// sets), so the router's retry-on-failure converges like every other delete-then-add.</summary>
    public static string CarveTableAddArgs(IPAddress ip) => $"-t {CarveTable} -T add {ip}";

    /// <summary>Its delete (exposed for tests; no execution) — by the exact address; a stale entry is inert without
    /// its route (the table only steers traffic THROUGH the guard, the route decides the path).</summary>
    public static string CarveTableRemoveArgs(IPAddress ip) => $"-t {CarveTable} -T delete {ip}";

    /// <summary>The pfctl arguments emptying the carve-out table (exposed for tests; no execution) — disarm
    /// (<see cref="RemoveWith"/>) and the platform's cleanup drain run it; quiet by contract (a table pf already
    /// garbage-collected with its last referencing rule fails silently, which is the same drained state).</summary>
    public static string CarveTableFlushArgs => $"-t {CarveTable} -T flush";

    /// <summary>Install the guard (macOS, needs root): enable pf, then load the block into <see cref="PfAnchor.GuardName"/>
    /// and verify the kernel ruleset contains it. Genuine failures throw — the lifecycle logs them and the connect proceeds
    /// fail-open per #123, with the doctor failing the check. The host's <c>/etc/pf.conf</c> is never written or reloaded.</summary>
    public static void Install(GuardPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("the macOS leak guard needs pf — run it on a Mac");
        }

        PfDnsRedirect.EnsurePfEnabled(); // pf OFF must not let an installed guard read as enforced (shared with PfNat/PfDnsRedirect)
        var (anchor, rules, signatures) = Plan(policy);
        PfAnchor.Apply(anchor, rules, signatures, tempDir: null, run: MacNetConfig.RunIpc, capture: MacNetConfig.CaptureIpc);
    }

    /// <summary>The anchor name, rule block and required kernel signatures of <paramref name="policy"/> — the seam
    /// <see cref="Install"/> runs through, pinned off-host by tests.</summary>
    internal static (string Anchor, string Rules, IReadOnlyList<string> Signatures) Plan(GuardPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return (PfAnchor.GuardName, Block(policy), GuardSignatures(policy));
    }

    /// <summary>The fragments the kernel's anchor dump must contain for the guard to count as armed: the catch-all deny,
    /// the input pass and loopback pass (comments, tables and CIDR allow rules do not survive intact into the ruleset —
    /// the pf ruleset optimizer folds destination CIDR passes into an automatic table), and the tunnel pass when a
    /// session has one.</summary>
    internal static IReadOnlyList<string> GuardSignatures(GuardPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var signatures = new List<string> { DenySignature, "pass in quick all", "pass out quick on lo0" };
        if (policy.TunnelInterface is { Length: > 0 } tun)
        {
            signatures.Add($"on {tun}");
        }

        return signatures;
    }

    /// <summary>Best-effort removal — explicit Disconnect and the crash drain (<c>cleanup-routing</c>). Never throws; flushes
    /// the anchor AND empties the carve-out table (spec #373 — the router's per-destination allows drain with the session),
    /// then strips only this client's legacy guard block out of the pf config, leaving every other rule and the
    /// sibling marker pairs byte-for-byte, and reloads the file only when the strip actually changed it. Spec #349: the
    /// result is VERIFIED — the anchor is read back after the flush and "removed" is claimed only when the catch-all deny
    /// is ABSENT from the kernel ruleset; <c>false</c> (including a swallowed throw) means the OS may still hold the block.</summary>
    public static bool Remove()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return true; // nothing to verify on this OS — the guard is a pf construct and never routes here
        }

        try
        {
            return RemoveWith(PfDnsRedirect.PfConfPath, MacNetConfig.RunIpcQuiet, MacNetConfig.RunIpcQuiet, MacNetConfig.CaptureIpc);
        }
        catch { return false; } // best effort by contract — an unverifiable removal reads as "the block may still stand"
    }

    /// <summary>The seam behind <see cref="Remove"/>: flush the guard anchor so a crashed session's block does not outlive
    /// the cleanup, then remove the pre-#254 marker block from <paramref name="path"/> and reload that file only when the
    /// strip changed it. The reload is the legacy path only; the anchor load is proven by <see cref="Install"/>. Spec #349:
    /// after the flush the anchor is READ BACK through <paramref name="capture"/> and the return says whether the catch-all
    /// deny is ABSENT — "removed" is only ever claimed on that kernel proof, never on the attempt. Spec #373: the carve-out
    /// table is emptied too (its contents are session-scoped router state, never the guard's) — the flush runs through the
    /// same quiet seam, so a table pf already garbage-collected with its last referencing rule reads as the same drained
    /// state. The table goes AFTER the anchor flush: the anchor's passes reference it, and emptying it under a standing
    /// block would briefly pass nothing extra anyway (first-match: an empty table matches no destination).</summary>
    internal static bool RemoveWith(string path, Action<string, string> flush, Action<string, string> reload,
        Func<string, string, string> capture)
    {
        flush("pfctl", PfAnchor.FlushArgs(PfAnchor.GuardName));
        flush("pfctl", CarveTableFlushArgs); // #373: disarm empties the router's carve-out surface with the block
        var existing = File.Exists(path) ? File.ReadAllText(path) : "";
        var stripped = StripBlock(existing);
        if (stripped != existing)
        {
            File.WriteAllText(path, stripped.Length == 0 ? "" : stripped); // only touch the file when we actually own something in it
            reload("pfctl", $"-f {path}"); // the RUNNING ruleset keeps blocking until reloaded — without this the guard would outlive the Disconnect
        }

        var observed = capture("pfctl", PfAnchor.ShowRulesArgs(PfAnchor.GuardName)); // the kernel's truth after the flush
        return !PfAnchor.Verify(observed, [DenySignature]);
    }

    /// <summary>True when the guard's anchor holds the catch-all deny in the RUNNING kernel ruleset (the cheap
    /// installed-ness the lifecycle mirrors into the status; the doctor refines it into a verdict). A read, never a
    /// mutation; off-macOS it stays an honest false.</summary>
    public static bool IsInstalled()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        try
        {
            var observed = MacNetConfig.CaptureIpc("pfctl", PfAnchor.ShowRulesArgs(PfAnchor.GuardName));
            return PfAnchor.Verify(observed, [DenySignature]);
        }
        catch { return false; }
    }

    /// <summary>The guard block loaded into the anchor (its marker lines stay as comments) — exposed for tests. Order is load-bearing:
    /// pf is first-match, so every pass stands before the catch-all block, and <c>quick</c> on each rule stops the
    /// evaluation from diving into foreign anchors that could pass the dropped traffic.</summary>
    internal static string Block(GuardPolicy policy)
    {
        var v4 = policy.LanCidrs.Where(IsV4).Distinct().ToList();
        var v6 = policy.IncludeIpv6 ? policy.LanCidrs.Where(IsV6).Distinct().ToList() : [];
        var servers = policy.ServerAddresses.Where(a => IsV4(a) || (policy.IncludeIpv6 && IsV6(a))).Distinct().ToList();
        var doh = (policy.DoHAddresses ?? []).Where(a => IsV4(a) || (policy.IncludeIpv6 && IsV6(a))).Distinct().ToList();
        var lines = new List<string> { MarkerBegin };
        if (servers.Count > 0)
        {
            lines.Add($"table <{ServerTable}> const {{ {string.Join(", ", servers)} }}");
        }

        if (doh.Count > 0)
        {
            lines.Add($"table <{DohTable}> const {{ {string.Join(", ", doh)} }}");
        }

        lines.Add($"table <{CarveTable}>"); // #373: the carve-out runtime table — EMPTY by construction (no `const`: pfctl -T add/delete owns its membership, and a refresh never rewrites it); declared before the passes that reference it

        lines.Add("pass in quick all keep state"); // INPUT untouched — and the states reply traffic rides
        lines.Add("pass out quick on lo0 keep state");
        if (policy.TunnelInterface is { Length: > 0 } tun)
        {
            lines.Add($"pass out quick on {tun} keep state"); // the session's own path keeps working under the block
        }

        foreach (var cidr in v4)
        {
            lines.Add($"pass out quick inet from any to {cidr} keep state");
        }

        foreach (var cidr in v6)
        {
            lines.Add($"pass out quick inet6 from any to {cidr} keep state");
        }

        lines.Add("pass out quick inet from any to 255.255.255.255/32 keep state");
        lines.Add("pass out quick inet from any to 224.0.0.0/4 keep state");
        if (policy.IncludeIpv6)
        {
            lines.Add("pass out quick inet6 from any to fe80::/10 keep state"); // ND/RA/mDNS/DNS-SD backbones
            lines.Add("pass out quick inet6 from any to ff00::/8 keep state");
        }

        if (servers.Count > 0)
        {
            lines.Add($"pass out quick proto tcp from any to <{ServerTable}> port {policy.ControlTcpPort} keep state");
            lines.Add($"pass out quick proto udp from any to <{ServerTable}> port {policy.ControlUdpPort} keep state");
        }

        if (doh.Count > 0)
        {
            lines.Add($"pass out quick proto tcp from any to <{DohTable}> port 443 keep state");
        }

        foreach (var (addr, port) in (policy.PlainDnsAddresses ?? []).Where(x => IsV4(x.Address) || (policy.IncludeIpv6 && IsV6(x.Address))).Distinct())
        {
            lines.Add($"pass out quick proto {{ udp, tcp }} from any to {addr} port {port} keep state"); // plain DNS forwarder (plan dns-forwarding #135): udp carries the query, tcp the truncated reply
        }

        lines.Add($"pass out quick inet from any to <{CarveTable}> keep state"); // #373: the router's per-destination DIRECT allows — a first-match pass ahead of the catch-all, so a carved destination is never dropped while everything else is
        if (policy.IncludeIpv6)
        {
            lines.Add($"pass out quick inet6 from any to <{CarveTable}> keep state"); // the v6 twin — gated like every other v6 surface of the block
        }

        lines.Add("block drop out quick all"); // the implicit deny is the real enforcement; this line makes it explicit and grep-able
        lines.Add(MarkerEnd);
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>Removes only THIS client's leak-guard block from a pf-config body, leaving everything else — every foreign
    /// rule and the other two idnet marker pairs — byte-for-byte (pure; testable). A missing or partial block is the
    /// expected case and yields the input unchanged.</summary>
    internal static string StripBlock(string content)
    {
        var lines = content.Split('\n');
        var kept = new List<string>(lines.Length);
        var inBlock = false;
        foreach (var line in lines)
        {
            if (!inBlock && line.TrimStart().StartsWith(MarkerBegin, StringComparison.Ordinal)) { inBlock = true; continue; }
            if (inBlock)
            {
                if (line.TrimStart().StartsWith(MarkerEnd, StringComparison.Ordinal))
                {
                    inBlock = false;
                }

                continue; // drop the whole block incl. markers — re-install converges on one fresh copy
            }
            kept.Add(line);
        }
        return string.Join('\n', kept);
    }

    private static bool IsV4(string cidr) => Family(cidr) == AddressFamily.InterNetwork;

    private static bool IsV6(string cidr) => Family(cidr) == AddressFamily.InterNetworkV6;

    private static AddressFamily? Family(string cidr)
    {
        var host = cidr.IndexOf('/') > 0 ? cidr[..cidr.IndexOf('/')] : cidr;
        return IPAddress.TryParse(host, out var ip) ? ip.AddressFamily : null;
    }
}
