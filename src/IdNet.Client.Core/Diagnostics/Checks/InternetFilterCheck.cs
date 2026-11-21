using IdNet.Client.Tunnel;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>Block rows (plan internet-filter #161, re-homed onto the ONE table by plan one-routing-table #283), deliberately
/// NOT a gate: does the configured refusal actually stand where it claims to? The truth is routing.json's block rows read
/// live; the reality is whether a rule-applying session runs (block rows judge a connected full-tunnel session's own traffic —
/// exit-node sessions forward and never apply them) and whether the NAME-matched blocks can match at all (system DNS observes
/// no names — the app/IP rows keep enforcing, which is why inert domain rows warn and never fail). Armed-but-idle warns too:
/// a block that guards nothing is a decision the user should see, not a green tick. When armed, the details name the row
/// counts, the inert reason and the refusal-counter growth sampled twice like the data-plane checks. No block rows skips
/// honestly — nothing is configured.</summary>
public sealed class InternetFilterCheck : IDiagCheck
{
    private readonly TimeSpan _sampleSpacing;

    public InternetFilterCheck(TimeSpan? sampleSpacing = null) => _sampleSpacing = sampleSpacing ?? TimeSpan.FromSeconds(1);

    public string Id => "internet-filter";

    public DiagLayer Layer => DiagLayer.LeakGuard; // the guard layer's second voice: what the OS guard blocks for the whole machine, block rows refuse per session

    public string Title => "Routing block rows enforce as configured";

    public bool Gate => false; // a block verdict never invalidates the network layers, and no lower gate may hide it

    public async Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        if (ctx.BlockRulesProvider?.Invoke() is not { } f)
        {
            return Result(DiagStatus.Skip, "no routing-table seam on this host — nothing to judge", null);
        }

        if (f.BlockCount == 0)
        {
            return Result(DiagStatus.Skip, "no block rows configured — traffic reaches the internet freely", null);
        }

        // The refusal trend rides the same two-sample seam as peer-path (plan internet-filter #161): the provider reads the
        // stats store live, so the delta is growth across exactly the sample window.
        var first = f.Refused;
        Func<TimeSpan, CancellationToken, Task> delay = ctx.SampleDelay ?? ((d, c) => Task.Delay(d, c));
        await delay(_sampleSpacing, ct).ConfigureAwait(false);
        var second = ctx.BlockRulesProvider?.Invoke()?.Refused ?? first;
        var refused = $"refused {second:N0} packet{(second == 1 ? "" : "s")} so far";
        if (second > first)
        {
            refused += $" (+{second - first:N0} in the sample window — it is actively blocking)";
        }

        var what = $"{f.BlockCount} block row{(f.BlockCount == 1 ? "" : "s")}, {f.DomainBlockCount} by name";
        if (!f.Applying)
        {
            return Result(DiagStatus.Warn,
                $"block rows armed ({what}) but no full-tunnel session runs — nothing is being refused right now",
                "press Connect — block rows judge only a connected full-tunnel session's traffic; exit-node sessions forward for others and never apply them. " + refused);
        }

        if (f.DomainBlockCount > 0 && f.DomainsInertReason is { Length: > 0 } why)
        {
            return Result(DiagStatus.Warn,
                $"block rows applying ({what}) but the rows matching by name are inert: {why}",
                "app and IP rows still enforce; to arm the name side switch the client DNS to dns-forwarding (the DNS section) so answers are observed. " + refused);
        }

        return Result(DiagStatus.Pass, $"block rows applying ({what}) — {refused}", null);
    }

    private static DiagCheckResult Result(DiagStatus status, string detail, string? hint = null) =>
        new("internet-filter", DiagLayer.LeakGuard, "Routing block rows enforce as configured", status, detail, hint, 0);
}
