namespace IdNet.Client.Diagnostics;

/// <summary>The control-plane liveness projection <c>control-session</c> reads (plan diagnostics-doctor-page check #2): a tiny
/// immutable snapshot the wiring builds from the live engine each call (<see cref="Connected"/> from <c>Engine.State</c>,
/// <see cref="ControlLinkUp"/>/<see cref="LastControlRxUtc"/> from the node's heartbeat state, registration acknowledgement
/// from the directory self-entry being fresh, <see cref="FullTunnelActive"/> from the session's state). A dedicated
/// record instead of reflecting over the anonymous <c>/api/state</c> object keeps the check hermetically unit-testable — tests
/// fabricate exactly the combination under test — and free of any Web/App dependency for the android target.</summary>
public sealed record DiagControlStatus(
    bool Connected,
    string StatusText,
    bool ControlLinkUp,
    DateTime? LastControlRxUtc,
    bool RegistrationAcknowledged,
    bool FullTunnelActive,
    double? ControlRttMs,
    bool GatewayClaimed = false,   // the live session declared gateway:true at registration (plan server-admission-hardening #213)
    bool? GatewayApproved = null); // the server's echo: true effective, false awaiting approval, null = no claim / pre-#213 server
