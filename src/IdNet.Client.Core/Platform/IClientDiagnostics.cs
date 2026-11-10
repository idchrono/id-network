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
    /// prio 97 and the advertised-subnet rules are reported, not required — and Mesh nothing of ours at all. macOS checks the server escape
    /// route leaving via the physical gateway (not back through utun); Windows the DNS-override state file being readable and
    /// pointing at a recognized resolver marker — both take mesh-only as "nothing expected" and otherwise ignore the mode.
    /// <paramref name="active"/> is the live session's routing when the caller knows it (its ServerIp anchors the escape-route
    /// check); null lets platforms fall back to their own captured session context or report what they cannot verify.
    /// <paramref name="routeMode"/> is the wire name ("full"|"mesh"); null judges as full.</summary>
    DiagProbeResult RoutingProbe(TunnelRouting? active, string? routeMode = null);

    /// <summary>The installed leak-guard reality (plan leak-guard-desktop): Linux dumps the <c>IDNETGUARD</c> chain and its
    /// OUTPUT jump, macOS reads the marker block out of <c>/etc/pf.conf</c> plus the pf load state, Windows reads the
    /// profile's outbound policy, the guard rule group and its state file. <paramref name="expected"/> is the policy the
    /// app last handed the guard (from the doctor context — the check owns intent, the probe only measures): when present
    /// the probe's pure parser diffs it against the installed exception set (a missing LAN/interface/server entry = stale
    /// allow-list, named in <see cref="LeakGuardObserved.Detail"/>); null compares nothing and only answers whether the
    /// block stands. Null return = no guard family on this platform.</summary>
    LeakGuardObserved? LeakGuardProbe(GuardPolicy? expected);
}
