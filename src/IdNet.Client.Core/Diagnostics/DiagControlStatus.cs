namespace IdNet.Client.Diagnostics;

/// <summary>The control-plane liveness projection <c>control-session</c> reads (plan diagnostics-doctor-page check #2): a tiny
/// immutable snapshot the wiring builds from the live engine each call (<see cref="Connected"/> from <c>Engine.State</c>,
/// <see cref="ControlLinkUp"/>/<see cref="LastControlRxUtc"/> from the node's heartbeat state, registration acknowledgement
/// from the directory self-entry being fresh, <see cref="FullTunnelActive"/> from the session's routing mode). A dedicated
/// record instead of reflecting over the anonymous <c>/api/state</c> object keeps the check hermetically unit-testable — tests
/// fabricate exactly the combination under test — and free of any Web/App dependency for the android target.<br/>
/// <see cref="RouteMode"/> carries the LIVE session's effective route-mode wire name ("full"|"apps"|"domains"|"mesh", plan
/// route-mode-selector) so the tun-routing probe judges against the kernel shape this mode actually installs; null when idle
/// or from a caller predating the projection — consumers then judge as full.</summary>
public sealed record DiagControlStatus(
    bool Connected,
    string StatusText,
    bool ControlLinkUp,
    DateTime? LastControlRxUtc,
    bool RegistrationAcknowledged,
    bool FullTunnelActive,
    double? ControlRttMs,
    string? RouteMode = null);
