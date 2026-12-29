using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan internet-filter #161 re-homed onto the ONE table (plan one-routing-table #283): the doctor's block-row voice.
/// The verdict table (skip on no seam / no block rows, pass armed and applying, warn on inert name rows, warn armed-but-idle),
/// the details line the UI prints verbatim (row counts, the refusal counter and its growth across the two-sample seam), and
/// the registration position — second in the walk, right after leak-guard, never a gate, because a block verdict must never
/// hide the network layers.</summary>
public sealed class DiagInternetFilterTests
{
    private static readonly DiagBlockRulesState Armed = new(Applying: true, BlockCount: 2, DomainBlockCount: 1, DomainsInertReason: null, Refused: 5);

    private static Task<DiagCheckResult> Run(DiagBlockRulesState? state, Func<DiagBlockRulesState?>? provider = null) =>
        new InternetFilterCheck(TimeSpan.FromMilliseconds(1)).RunAsync(
            new DiagContext { BlockRulesProvider = provider ?? (() => state), SampleDelay = (_, _) => Task.CompletedTask },
            CancellationToken.None);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task No_Seam_And_No_Block_Rows_Skip()
    {
        var none = await Run(state: null);
        Assert.Equal(DiagStatus.Skip, none.Status);
        Assert.Contains("no routing-table seam", none.Detail);

        var off = await Run(Armed with { BlockCount = 0 });
        Assert.Equal(DiagStatus.Skip, off.Status);
        Assert.Contains("no block rows configured", off.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Armed_And_Applying_Passes_With_Row_Counts_And_Counter_In_Details()
    {
        var r = await Run(Armed);
        Assert.Equal(DiagStatus.Pass, r.Status);
        Assert.Contains("2 block rows, 1 by name", r.Detail);
        Assert.Contains("refused 5 packets so far", r.Detail);
        Assert.DoesNotContain("in the sample window", r.Detail); // a flat counter has no trend to show
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Growing_Refusal_Rides_The_Details_As_A_Trend()
    {
        var calls = 0;
        var r = await Run(Armed, provider: () => Armed with { Refused = ++calls == 1 ? 41 : 43 });
        Assert.Equal(DiagStatus.Pass, r.Status);
        Assert.Contains("refused 43 packets so far (+2 in the sample window — it is actively blocking)", r.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Inert_Name_Rows_Warn_With_The_Engines_Reason_And_The_Row_Reassurance()
    {
        var r = await Run(Armed with { DomainsInertReason = "DNS mode 'system' — this machine's lookups are not forwarded or observed" });
        Assert.Equal(DiagStatus.Warn, r.Status);
        Assert.Contains("matching by name are inert: DNS mode 'system'", r.Detail);
        Assert.Contains("app and IP rows still enforce", r.Hint);
        Assert.Contains("dns-forwarding", r.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Name_Rows_Are_Judged_Only_When_The_Table_Names_Any()
    {
        // CIDR/app-only blocks cannot be inert through observation — a live inert reason changes nothing for them.
        var r = await Run(Armed with { DomainBlockCount = 0, DomainsInertReason = "whatever" });
        Assert.Equal(DiagStatus.Pass, r.Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Armed_But_Idle_Warns_That_Nothing_Is_Refused()
    {
        var r = await Run(Armed with { Applying = false });
        Assert.Equal(DiagStatus.Warn, r.Status);
        Assert.Contains("no full-tunnel session runs — nothing is being refused right now", r.Detail);
        Assert.Contains("exit-node sessions forward for others", r.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Registered_Right_After_LeakGuard_And_Never_A_Gate()
    {
        var suite = DiagSuite.Create(DiagContext.Empty);
        var ids = suite.Select(c => c.Id).ToList();
        Assert.Equal(ids.IndexOf("leak-guard") + 1, ids.IndexOf("internet-filter")); // second in the walk, before the Server gate
        var check = suite.First(c => c.Id == "internet-filter");
        Assert.False(check.Gate);
        Assert.Equal(DiagLayer.LeakGuard, check.Layer);
    }
}
