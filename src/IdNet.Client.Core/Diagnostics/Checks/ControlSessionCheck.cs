namespace IdNet.Client.Diagnostics.Checks;

/// <summary>Control-plane gate (plan diagnostics-doctor-page check #2): the session registered and the control link is alive
/// and recently acknowledged — a TCP socket that merely connects proves nothing if registration was never accepted or the
/// heartbeat went silent. Reads the <see cref="DiagContext.ControlStatusProvider"/> projection so it stays unit-testable with
/// fabricated snapshots. When the full tunnel is installed while the control link dies, the failure hint calls out FM2 (the
/// self-DoS signature: idnet's own routing swallowing its control traffic) because that combination has exactly one root cause
/// class worth checking first. A quiet-but-not-dead link reports Warn, not Fail: between heartbeats and during a brief
/// reconnect the layer still works.</summary>
public sealed class ControlSessionCheck : IDiagCheck
{
    /// <summary>How long an acknowledged, up link may stay silent before the check warns. The node pings every 15 s and treats
    /// 60 s as dead (MeshNode), so anything past ~3 missed intervals without ANY received frame is suspicious well before the
    /// engine gives up on the link.</summary>
    public static readonly TimeSpan DefaultQuietAfter = TimeSpan.FromSeconds(45);

    private readonly TimeSpan _quietAfter;

    public ControlSessionCheck(TimeSpan? quietAfter = null) => _quietAfter = quietAfter ?? DefaultQuietAfter;

    public string Id => "control-session";

    public DiagLayer Layer => DiagLayer.ControlPlane;

    public string Title => "Control session registered and alive";

    public bool Gate => true; // DNS/TUN/peer/egress checks all assume the registration behind this session is real

    public Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        var status = ctx.ControlStatusProvider?.Invoke();
        if (status is null)
        {
            return Task.FromResult(Result(DiagStatus.Skip, "no live client state to inspect", null));
        }

        if (!status.Connected)
        {
            return Task.FromResult(Result(DiagStatus.Fail, $"not connected (state: {status.StatusText})",
                "start a connection first — every higher layer rides on this session"));
        }

        if (!status.ControlLinkUp)
        {
            return Task.FromResult(Result(DiagStatus.Fail, $"control link down ({status.StatusText})",
                status.FullTunnelActive
                    ? "full tunnel installed while the control link died — classic FM2 self-DoS: verify the fwmark rule / escape host-route keeps idnet's own control traffic out of its tunnel"
                    : "the server closed or stopped answering the control channel — check the server journal and reconnect"));
        }

        if (!status.RegistrationAcknowledged)
        {
            return Task.FromResult(Result(DiagStatus.Fail, "link up but registration not acknowledged by the directory",
                "the register handshake never completed — check the server-side client journal for a refusal (revoked key / wrong network)"));
        }

        var quiet = status.LastControlRxUtc is { } seen ? DateTime.UtcNow - seen : (TimeSpan?)null;
        if (quiet is null)
        {
            return Task.FromResult(Result(DiagStatus.Warn, "registration acknowledged, no heartbeat sample yet",
                "no frame timestamp to judge freshness — re-run once the session has been up for a few seconds"));
        }

        if (quiet > _quietAfter)
        {
            return Task.FromResult(Result(DiagStatus.Warn, $"control link quiet for {quiet.Value.TotalSeconds:F0} s",
                status.FullTunnelActive
                    ? "full tunnel up with a fading control link — FM2 self-DoS signature, verify the escape route / fwmark rules before anything else"
                    : $"no control frames in {_quietAfter.TotalSeconds:F0} s despite heartbeats every ~15 s — NAT or an idle-timeout firewall may be cutting the path"));
        }

        var rtt = status.ControlRttMs is { } ms ? $", last RTT {ms:F0} ms" : "";
        return Task.FromResult(Result(DiagStatus.Pass, $"link up, registration fresh ({quiet!.Value.TotalSeconds:F0} s ago{rtt})", null));
    }

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
