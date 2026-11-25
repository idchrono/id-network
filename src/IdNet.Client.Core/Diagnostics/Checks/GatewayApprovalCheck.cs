namespace IdNet.Client.Diagnostics.Checks;

/// <summary>Server-approved gateway role (plan server-admission-hardening #213, migration (a)): a device that connects as an
/// exit node but whose RECORD the operator has not approved registers fine yet runs WITHOUT the gateway role — the directory
/// carries it as a plain member and every receiver drops its foreign-source packets. The echo rides the registration
/// (<see cref="DiagControlStatus.GatewayApproved"/>), so this check is the client-side proof of the claim → effective-role
/// verdict. Never a gate: an unapproved exit still meshes as a normal member. Skip when the session claims nothing or is
/// down; Warn when the claim waits for approval (or a pre-#213 server echoes nothing).</summary>
public sealed class GatewayApprovalCheck : IDiagCheck
{
    public string Id => "gateway-approval";

    public DiagLayer Layer => DiagLayer.ControlPlane;

    public string Title => "Gateway role approved by the server";

    public bool Gate => false; // a missing approval degrades the exit role, it breaks nothing else

    public Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        var status = ctx.ControlStatusProvider?.Invoke();
        if (status is null || !status.Connected)
        {
            return Task.FromResult(Result(DiagStatus.Skip, "no live session to judge", null));
        }

        if (!status.GatewayClaimed)
        {
            return Task.FromResult(Result(DiagStatus.Skip, "this session does not claim the gateway (exit-node) role", null));
        }

        switch (status.GatewayApproved)
        {
            case true:
                return Task.FromResult(Result(DiagStatus.Pass, "gateway role effective — the server approved this device", null));
            case false:
                return Task.FromResult(Result(DiagStatus.Warn, "exit node registered but gateway not approved",
                    "approve the device in the server web UI (devices → gateway role) — until then the directory keeps this node a plain member and receivers drop its foreign-source packets"));
            default:
                return Task.FromResult(Result(DiagStatus.Warn, "gateway claim made, the server echoed no approval verdict",
                    "the server predates the approval echo (or did not answer the claim) — check the server version and the device's gateway approval in the web UI"));
        }
    }

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
