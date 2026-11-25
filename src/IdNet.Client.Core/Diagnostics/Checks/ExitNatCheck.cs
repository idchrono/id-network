using IdNet.Client.Platform;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>TunRouting-layer verdict for the exit role (plan exit-node-role honesty #181, AC 5): a host launched with
/// <c>--exit-node</c> promises the mesh it will NAT — this check reads whether the machine really does: <c>net.ipv4.ip_forward=1</c>
/// and the <c>IDNET</c> (nat) / <c>IDFWD</c> (filter) chains <c>ExitNode.SetupNat()</c> installs. The role OFF is a positive
/// Skip (forwarding is not this machine's job — the answer is not "broken"), the role ON with every part present is a Pass
/// quoting the probe's facts, and any missing part is a Warn naming the failing command's reason verbatim (a chain deleted by
/// a firewall flush, a sysctl reverted at runtime). Never Fail, never a gate: a degraded NAT degrades member egress, it does
/// not invalidate anything this host's own layers report — the mesh session itself rides on regardless.</summary>
public sealed class ExitNatCheck : IDiagCheck
{
    public string Id => "exit-nat";

    public DiagLayer Layer => DiagLayer.TunRouting;

    public string Title => "Exit-node NAT: ip_forward + IDNET/IDFWD chains stand";

    public bool Gate => false; // a degraded exit NAT never invalidates the layers above — it only shrinks who can ride this host

    public Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        _ = ct; // no awaits — pure provider reads

        var intent = ctx.ExitNatProvider?.Invoke();
        if (intent is null)
        {
            return Task.FromResult(Result(DiagStatus.Skip, "exit-role intent unknown — no role seam wired into this run", null));
        }

        if (!intent.ExitRoleActive)
        {
            return Task.FromResult(Result(DiagStatus.Skip, "this process is not the exit node (no --exit-node) — NAT is not this machine's job", null));
        }

        var probe = (ctx.Platform as IClientDiagnostics)?.ExitNatProbe();
        if (probe is null)
        {
            return Task.FromResult(Result(DiagStatus.Skip, "exit role stands, but this platform has no exit-NAT probe — reality not observable", null));
        }

        if (probe.IpForwardOn && probe.NatChainPresent && probe.FilterChainPresent)
        {
            return Task.FromResult(Result(DiagStatus.Pass, probe.Detail, null));
        }

        return Task.FromResult(Result(DiagStatus.Warn, $"exit-NAT is degraded — {probe.Detail}",
            "reconnect (the exit role reinstalls ip_forward + IDNET/IDFWD at connect) or apply them by hand; until then mesh members ride this host but reach the internet only with its own routing"));
    }

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
