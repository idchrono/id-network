using IdNet.Client.Diagnostics.Checks;

namespace IdNet.Client.Diagnostics;

/// <summary>The doctor's check registry (plan diagnostics-doctor-page step 1): one place that assembles the suite v1 in
/// registration order — within a layer this list is the display order the UI renders, so appends go at the end of their
/// layer's block. Nothing
/// else needs to change because the runner discovers layers from each check's own metadata. The context is passed even though
/// today's constructors need none of it: assembly stays the single seam where per-context gating (e.g. skipping mode-specific
/// checks) can land without reshaping callers.</summary>
public static class DiagSuite
{
    /// <summary>Builds the registered check list for one run against <paramref name="ctx"/>.</summary>
    public static IReadOnlyList<IDiagCheck> Create(DiagContext ctx) =>
    [
        new LeakGuardCheck(),      // LeakGuard (#0) — first, never a gate: the OS block decides whether "unreachable" even means anything (plan leak-guard-desktop)
        new InternetFilterCheck(), // LeakGuard (#1) — never a gate: the session's own egress verdicts, right beside the machine guard (plan internet-filter #161)
        new ServerTcpCheck(),      // Server · gate (#2)
        new ControlSessionCheck(), // ControlPlane · gate (#3)
        new MeshDnsCheck(),        // Dns · gate (#4) — zone resolution before provider egress
        new DohReachabilityCheck(), // Dns (#5)
        new SystemDnsPathCheck(),  // Dns (#6) — end-to-end system DNS path verdict (plan #171)
        new TunRoutingCheck(),     // TunRouting · gate (#7) — iface+routing must hold before anything rides them
        new ExitNatCheck(),        // TunRouting (#8) — exit-role NAT reality (#181), never a gate: a degraded exit shrinks who can ride, it hides nothing
        new PeerPathCheck(),       // DataPlane (#9) — peer paths/drops before betting on full-tunnel egress
        new GatewayEgressCheck(),  // GatewayEgress (#10)
        new DataPlaneHealthCheck(), // Health (#11)
        new GatewayApprovalCheck(), // ControlPlane (#12) — migration (a) visibility (#213): an exit-node whose gateway claim the server has not approved yet; appended last so the gate-walk order of the twelve existing checks stays byte-identical, and as a non-gate it runs regardless
    ];
}
