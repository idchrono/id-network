using IdNet.Client.Tunnel;

namespace IdNet.Client.Diagnostics;

/// <summary>One mesh member as the DNS-layer checks see it (plan diagnostics-doctor-page check #3): just enough of the
/// directory entry (<c>/api/state</c>'s peer view projected down) to pick an online name to resolve and compare the A
/// answer against its overlay IP. Deliberately a narrow projection like <see cref="DiagControlStatus"/> — the wiring owns
/// reading the live state, the check stays unit-testable with fabricated records.</summary>
public sealed record DiagMeshPeer(string DnsName, string? OverlayIp, bool Online);

/// <summary>The mesh-directory projection <c>mesh-dns</c> queries through the local resolver: this node's own FQDN
/// (<c>&lt;name&gt;.&lt;network&gt;.idnet</c>) with its expected overlay IP, plus the peers from the directory so one
/// online peer can be resolved alongside it. Null provider / empty own name → the check Skips rather than guessing.</summary>
public sealed record DiagMeshDirectory(
    string OwnDnsName,
    string? OwnOverlayIp,
    IReadOnlyList<DiagMeshPeer> Peers);

/// <summary>The machine's DNS-egress state for <c>doh-reachability</c> (plan diagnostics-doctor-page check #4), in wire
/// names (<see cref="ClientDnsModes"/>): what routing.json configures vs what the LIVE session actually runs — they differ
/// exactly when a dns-forwarding install failed and the engine degraded the session to system DNS mid-connect, which is the
/// state the check must surface as a Warn instead of silently probing (or skipping) past.</summary>
public sealed record DiagDnsEgress(string ConfiguredMode, string EffectiveMode, IReadOnlyList<string>? DnsProviders)
{
    /// <summary>The degradation signature: dns-forwarding was configured but the running session answers with system DNS —
    /// the DoH redirection/pin failed at connect time (the engine logs that degrade; this flag is its surfaced form).</summary>
    public bool DegradedToSystem =>
        ConfiguredMode == ClientDnsModes.DnsForwarding && EffectiveMode == ClientDnsModes.System;
}
