namespace IdNet.Client.Diagnostics;

/// <summary>One directory peer as the DataPlane layer sees it (plan diagnostics-doctor-page check #6): liveness from the
/// state projection — online flag and last-seen stamp. Every data-plane frame rides the server, so there is no per-peer UDP
/// path to report; rows stay wire-simple and unit-testable with fabricated values. The wiring projects <c>Engine.Peers</c>
/// per call.</summary>
public sealed record DiagPeerPath(
    string NodeIdHex,
    string Name,
    bool Online,
    DateTime? LastSeenUtc);

/// <summary>The gateway selection <c>gateway-egress</c> reads (the projection of <c>/api/gateways</c>: active node id + its
/// display name from the available list). Mesh-only sessions never select a gateway and their traffic never leaves the mesh,
/// so the flag lets the check say exactly that rather than "nothing answered". Null fields mean unknown/none — the check
/// Skips instead of guessing an egress path.</summary>
public sealed record DiagGatewaySelection(string? ActiveNodeId, string? ActiveName, bool MeshOnly);
