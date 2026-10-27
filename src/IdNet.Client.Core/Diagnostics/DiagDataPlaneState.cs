namespace IdNet.Client.Diagnostics;

/// <summary>One directory peer as the DataPlane layer sees it (plan diagnostics-doctor-page check #6): liveness from the
/// state projection joined with the engine's UDP path state — the same fields behind the debug line
/// <c>udp: endpoints for &lt;peer&gt;: [...] direct=&lt;ep|none&gt; viaRelayLastRx=…</c>. Endpoints are stringified like every
/// other diag projection so checks stay wire-simple and unit-testable with fabricated rows; the wiring joins
/// <c>Engine.Peers</c> with <c>Engine.PeerPaths</c> per call.</summary>
public sealed record DiagPeerPath(
    string NodeIdHex,
    string Name,
    bool Online,
    DateTime? LastSeenUtc,
    IReadOnlyList<string> CandidateEndpoints,
    string? DirectEndpoint,
    bool LastRxViaRelay);

/// <summary>The gateway selection <c>gateway-egress</c> reads (the projection of <c>/api/gateways</c>: active node id + its
/// display name from the available list). Mesh-only sessions never select a gateway and their traffic never leaves the mesh,
/// so the flag lets the check say exactly that rather than "nothing answered". Null fields mean unknown/none — the check
/// Skips instead of guessing an egress path.</summary>
public sealed record DiagGatewaySelection(string? ActiveNodeId, string? ActiveName, bool MeshOnly);
