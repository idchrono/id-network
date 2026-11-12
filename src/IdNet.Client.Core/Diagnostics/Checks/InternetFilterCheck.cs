using IdNet.Client.Tunnel;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>Internet filter layer, second in the walk and deliberately NOT a gate (plan internet-filter #161): does the
/// configured filter actually stand where it claims to? The truth is routing.json's block read live; the reality is whether a
/// rule-applying session runs (the filter only judges a connected full-tunnel session's own traffic — exit-node sessions
/// forward and never apply it) and whether the DOMAIN half can match at all (system DNS observes no names — the CIDR side
/// keeps enforcing, which is why inert domains warn and never fail). Armed-but-idle warns too: a block that guards nothing
/// is a decision the user should see, not a green tick. When armed, the details name mode, list sizes, the inert reason and
/// the refusal-counter growth sampled twice like the data-plane checks. Mode off skips honestly — nothing is configured.</summary>
public sealed class InternetFilterCheck : IDiagCheck
{
    private readonly TimeSpan _sampleSpacing;

    public InternetFilterCheck(TimeSpan? sampleSpacing = null) => _sampleSpacing = sampleSpacing ?? TimeSpan.FromSeconds(1);

    public string Id => "internet-filter";

    public DiagLayer Layer => DiagLayer.LeakGuard; // the guard layer's second voice: what the OS guard blocks for the whole machine, this blocks per session

    public string Title => "Internet filter enforces as configured";

    public bool Gate => false; // a filter verdict never invalidates the network layers, and no lower gate may hide it

    public async Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        if (ctx.InternetFilterProvider?.Invoke() is not { } f)
        {
            return Result(DiagStatus.Skip, "no internet-filter seam on this host — nothing to judge", null);
        }

        if (f.Mode == InternetFilterMode.Off)
        {
            return Result(DiagStatus.Skip, "no internet filter configured — traffic reaches the internet freely", null);
        }

        // The refusal trend rides the same two-sample seam as peer-path (plan internet-filter #161): the provider reads the
        // stats store live, so the delta is growth across exactly the sample window.
        var first = f.RefusedFilter;
        Func<TimeSpan, CancellationToken, Task> delay = ctx.SampleDelay ?? ((d, c) => Task.Delay(d, c));
        await delay(_sampleSpacing, ct).ConfigureAwait(false);
        var second = ctx.InternetFilterProvider?.Invoke()?.RefusedFilter ?? first;
        var refused = $"refused {second:N0} packet{(second == 1 ? "" : "s")} so far";
        if (second > first)
        {
            refused += $" (+{second - first:N0} in the sample window — it is actively blocking)";
        }

        var what = $"'{f.Mode.ToWire()}', {f.DomainCount} domain rule{(f.DomainCount == 1 ? "" : "s")}, {f.CidrCount} CIDR range{(f.CidrCount == 1 ? "" : "s")}";
        if (!f.Applying)
        {
            return Result(DiagStatus.Warn,
                $"internet filter armed ({what}) but no full-tunnel session runs — nothing is being filtered right now",
                "press Connect — the filter judges only a connected full-tunnel session's traffic; exit-node sessions forward for others and never apply it. " + refused);
        }

        if (f.DomainsInertReason is { Length: > 0 } why)
        {
            return Result(DiagStatus.Warn,
                $"internet filter applying ({what}) but the domain rules are inert: {why}",
                "IP/CIDR rules still enforce; to arm the domain side switch the client DNS to dns-forwarding (the DNS section) so answers are observed. " + refused);
        }

        return Result(DiagStatus.Pass, $"internet filter applying ({what}) — {refused}", null);
    }

    private static DiagCheckResult Result(DiagStatus status, string detail, string? hint = null) =>
        new("internet-filter", DiagLayer.LeakGuard, "Internet filter enforces as configured", status, detail, hint, 0);
}
