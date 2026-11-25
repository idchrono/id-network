namespace IdNet.Client.Diagnostics;

/// <summary>One directory peer as the DataPlane layer sees it (plan diagnostics-doctor-page check #6): liveness from the
/// state projection — online flag, last-seen stamp and the lan-direct relation (plan lan-direct #178): SameSubnet when the
/// peer has a LAN endpoint on a live local subnet of this host, DirectActive once authenticated frames actually flow that
/// way; without both, frames ride the server (relay). Rows stay wire-simple and unit-testable with fabricated values.
/// The wiring projects <c>Engine.Peers</c> per call.</summary>
public sealed record DiagPeerPath(
    string NodeIdHex,
    string Name,
    bool Online,
    DateTime? LastSeenUtc,
    bool SameSubnet = false,
    bool DirectActive = false);

/// <summary>The gateway selection <c>gateway-egress</c> reads (the projection of <c>/api/gateways</c>: active node id + its
/// display name from the available list). Null fields mean unknown/none — the check
/// Skips instead of guessing an egress path.</summary>
public sealed record DiagGatewaySelection(string? ActiveNodeId, string? ActiveName);
