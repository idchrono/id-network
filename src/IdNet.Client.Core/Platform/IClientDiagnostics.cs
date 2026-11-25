using IdNet.Core.Net;

namespace IdNet.Client.Platform;

/// <summary>The verdict of one read-only platform probe (plan diagnostics-doctor-page step 2): a boolean plus the human-readable
/// fact that produced it ("'idnet0' up with 100.64.0.7", "policy routing incomplete — missing fwmark rule at priority 99").
/// Deliberately no hint field: actionable guidance is the doctor check's job (it knows the suite context and can phrase per-OS
/// advice once for every failure), while probes stay dumb reporters of kernel state.</summary>
public sealed record DiagProbeResult(bool Ok, string Detail);

/// <summary>What a desktop platform's leak-guard probe OBSERVED (plan leak-guard-desktop): <see cref="Installed"/> = the OS
/// block is really standing (chain loaded AND attached to the egress path AND its final deny in force — per-OS "the default
/// is block-outbound" on Windows); <see cref="AllowListMatches"/> = the installed exception set still carries the expected
/// policy (LAN CIDRs, tunnel interface when a session owns one, server/DoH addresses — a drift is stale but harmless, it
/// only narrows); <see cref="Detail"/> names the observed facts / the first mismatch. Null from the probe = this platform
/// family has no guard to observe.</summary>
public sealed record LeakGuardObserved(bool Installed, bool AllowListMatches, string Detail);

/// <summary>What a desktop platform's DNS-redirection probe OBSERVED (plan #171): where this machine's system DNS
/// actually goes while a <c>dns-forwarding</c> session claims it goes to the client's resolver.
/// <see cref="ChainPresent"/> = the OS-level redirection exists at all (Linux: the <c>IDNETDNS</c> nat chain with its
/// REDIRECT and the OUTPUT jump; Windows: at least one UP adapter carries a DNS server list);
/// <see cref="PointsAtResolver"/> = it points at THIS session's resolver (Linux: REDIRECT --to-ports equals
/// <c>resolverPort</c>; Windows: every DNS-carrying UP adapter lists exactly <c>resolverAddress</c> — a partial set is
/// the documented mid-session adapter-churn gap and answers false); <see cref="ToPort"/> = the observed redirect port
/// where the mechanism has one (null on Windows, where the adapter list carries no port);
/// <see cref="GuardAllowsRedirected"/> = the installed leak guard does NOT drop the redirected packets (Linux: the
/// loopback-dst ACCEPT line — its absence is the pre-#147 shape that silently killed DNS; Windows: loopback is outside
/// the WFP filter, so always true). <see cref="Detail"/> is the compact one-liner of observed facts. Null from the
/// probe = this platform has no probeable redirection (macOS today, Android always — the consumer must treat it as
/// unknown, never as healthy).</summary>
public sealed record DnsRedirectObserved(bool ChainPresent, bool PointsAtResolver, int? ToPort, bool GuardAllowsRedirected, string Detail);

/// <summary>What a desktop platform's exit-NAT probe OBSERVED (plan exit-node-role honesty #181, the doctor's <c>exit-nat</c>):
/// while the exit ROLE stands, <see cref="IpForwardOn"/> = <c>net.ipv4.ip_forward</c> reads 1,
/// <see cref="NatChainPresent"/> / <see cref="FilterChainPresent"/> = the <c>IDNET</c> (nat) / <c>IDFWD</c> (filter) chains
/// <c>ExitNode.SetupNat()</c> installs exist (an absent chain answers with the failing command's reason inside
/// <see cref="Detail"/>). Detail is the compact one-liner of all three facts. Null from the probe = this platform has no
/// exit-NAT reality to observe (only Linux installs it; Android has no role) — unknown, never silently healthy.</summary>
public sealed record ExitNatObserved(bool IpForwardOn, bool NatChainPresent, bool FilterChainPresent, string Detail);

/// <summary>The optional read-only diagnostics seam implemented ALONGSIDE <see cref="IClientPlatform"/> by the desktop
/// platforms (plan diagnostics-doctor-page step 2). Kept separate from the main seam on purpose: the session-critical interface
/// must not bloat with doctor-only members, and Android (whose VpnService state the engine already owns) simply does not
/// implement it — consumers resolve the probes via <c>platform is IClientDiagnostics d</c> and report "no diagnostics probe"
/// when absent. Every implementation is READ-ONLY: probes shell out to observe kernel state (iface, addresses, rules) and never
/// mutate anything — fixing broken state stays the operator's call (<c>cleanup-routing</c>, reconnect), the doctor only names it.</summary>
public interface IClientDiagnostics
{
    /// <summary>Human-readable OS family the probes speak ("Linux", "macOS", "Windows") — mirrors
    /// <see cref="IClientPlatform.Name"/> so checks pick OS-specific hints (CAP_NET_ADMIN vs adapter wording) without demanding
    /// the full platform seam; a class implementing both interfaces satisfies this implicitly with its existing property.</summary>
    string Name { get; }

    /// <summary>Does this machine currently have our TUN device carrying an overlay address? Pure observation: Linux parses
    /// <c>ip -o addr</c> for an <c>idnet*</c> iface, macOS scans <c>ifconfig</c> for a utun holding an address in the mesh
    /// space, Windows looks for the Wintun adapter by name. Never creates or addresses anything.</summary>
    DiagProbeResult TunProbe();

    /// <summary>Is the policy routing around that device intact — judged against what the session's EFFECTIVE route mode
    /// (plan full-tunnel-app-domain-rules) should have installed: on Linux Full wants the fwmark prio-99→main escape on either
    /// base — the prio-100 catch-all (TUN base) or per-domain rules (LOCAL base, "this device" target), the selected-app rule at
    /// prio 97 is reported, not required. macOS checks the server escape
    /// route leaving via the physical gateway (not back through utun); Windows the DNS-override state file being readable and
    /// pointing at a recognized resolver marker.
    /// <paramref name="active"/> is the live session's routing when the caller knows it (its ServerIp anchors the escape-route
    /// check); null lets platforms fall back to their own captured session context or report what they cannot verify.</summary>
    DiagProbeResult RoutingProbe(TunnelRouting? active);

    /// <summary>The installed leak-guard reality (plan leak-guard-desktop): Linux reads the OUTPUT jump, resolves the live
    /// <c>IDNETGUARD</c>/<c>IDNETGUARD2</c> chain it targets (#246) and dumps that chain, macOS reads the pf load state
    /// (<c>pfctl -s info</c>), the live main ruleset's <c>com.apple/*</c> anchor attachment (<c>pfctl -sr</c>) and the guard
    /// anchor's rules (<c>pfctl -a &lt;anchor&gt; -s rules</c>), Windows reads the profile's outbound policy, the guard rule
    /// group and its state file. A host <c>/etc/pf.conf</c> that does not parse is reported by macOS as HOST state in the
    /// detail — it never fails the verdict (the anchor enforces).
    /// <paramref name="expected"/> is the policy the
    /// app last handed the guard (from the doctor context — the check owns intent, the probe only measures): when present
    /// the probe's pure parser diffs it against the installed exception set (a missing LAN/interface/server entry = stale
    /// allow-list, named in <see cref="LeakGuardObserved.Detail"/>); null compares nothing and only answers whether the
    /// block stands. Null return = no guard family on this platform.</summary>
    LeakGuardObserved? LeakGuardProbe(GuardPolicy? expected);

    /// <summary>The system-DNS redirection reality for a <c>dns-forwarding</c> session (plan #171): Linux reads the
    /// <c>IDNETDNS</c> nat chain, the nat OUTPUT jump and the guard's loopback-dst ACCEPT line; Windows compares every
    /// UP DNS-carrying adapter's server list against the resolver address the session points the adapters at.
    /// <paramref name="resolverAddress"/>/<paramref name="resolverPort"/> are the session's live bind
    /// (loopback:port) — the answer only means something for THAT resolver. A default no-probe answers null: the
    /// platform is unknown to the doctor, never silently healthy.</summary>
    DnsRedirectObserved? DnsRedirectProbe(string resolverAddress, int resolverPort) => null;

    /// <summary>The exit-NAT reality while the process runs the exit role (plan #181): ip_forward plus the
    /// <c>IDNET</c>/<c>IDFWD</c> chains <c>ExitNode.SetupNat()</c> owns. Read-only — the doctor only names drift,
    /// reinstalling stays the role's own connect path. A default no-probe answers null.</summary>
    ExitNatObserved? ExitNatProbe() => null;

    /// <summary>Does this machine have a default route at all — the uplink fact (plan #177): it separates a dead
    /// <c>Network is unreachable</c> (uplink down: no default route, reconnect when the network is back) from FM2's
    /// self-DoS (a default route exists but the client's own tunnel swallowed the control path) — the probes look
    /// identical, the remedies are opposites. True = a default route exists; false = provably none; null (default) =
    /// this platform does not answer, and consumers keep the generic hint.</summary>
    bool? HasDefaultRoute() => null;
}
