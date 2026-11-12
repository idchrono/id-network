using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan internet-filter #161: the doctor's filter voice. The verdict table (skip on no seam / mode off, pass armed
/// and applying, warn on inert domains, warn armed-but-idle), the details line the UI prints verbatim (mode, list sizes, the
/// refusal counter and its growth across the two-sample seam), and the registration position — second in the walk, right
/// after leak-guard, never a gate, because a filter verdict must never hide the network layers.</summary>
public sealed class DiagInternetFilterTests
{
    private static readonly DiagInternetFilterState Armed = new(Applying: true, InternetFilterMode.Whitelist, DomainCount: 2, CidrCount: 1, DomainsInertReason: null, RefusedFilter: 5);

    private static Task<DiagCheckResult> Run(DiagInternetFilterState? state, Func<DiagInternetFilterState?>? provider = null) =>
        new InternetFilterCheck(TimeSpan.FromMilliseconds(1)).RunAsync(
            new DiagContext { InternetFilterProvider = provider ?? (() => state), SampleDelay = (_, _) => Task.CompletedTask },
            CancellationToken.None);

    [Fact]
    public async Task No_Seam_And_Mode_Off_Skip()
    {
        var none = await Run(state: null);
        Assert.Equal(DiagStatus.Skip, none.Status);
        Assert.Contains("no internet-filter seam", none.Detail);

        var off = await Run(Armed with { Mode = InternetFilterMode.Off });
        Assert.Equal(DiagStatus.Skip, off.Status);
        Assert.Contains("no internet filter configured", off.Detail);
    }

    [Fact]
    public async Task Armed_And_Applying_Passes_With_Mode_Counts_And_Counter_In_Details()
    {
        var r = await Run(Armed);
        Assert.Equal(DiagStatus.Pass, r.Status);
        Assert.Contains("'whitelist', 2 domain rules, 1 CIDR range", r.Detail);
        Assert.Contains("refused 5 packets so far", r.Detail);
        Assert.DoesNotContain("in the sample window", r.Detail); // a flat counter has no trend to show
    }

    [Fact]
    public async Task Growing_Refusal_Rides_The_Details_As_A_Trend()
    {
        var calls = 0;
        var r = await Run(Armed, provider: () => Armed with { RefusedFilter = ++calls == 1 ? 41 : 43 });
        Assert.Equal(DiagStatus.Pass, r.Status);
        Assert.Contains("refused 43 packets so far (+2 in the sample window — it is actively blocking)", r.Detail);
    }

    [Fact]
    public async Task Inert_Domains_Warn_With_The_Engines_Reason_And_The_Cidr_Reassurance()
    {
        var r = await Run(Armed with { DomainsInertReason = "the local DoH resolver is not running" });
        Assert.Equal(DiagStatus.Warn, r.Status);
        Assert.Contains("domain rules are inert: the local DoH resolver is not running", r.Detail);
        Assert.Contains("IP/CIDR rules still enforce", r.Hint);
        Assert.Contains("dns-forwarding", r.Hint);
    }

    [Fact]
    public async Task Armed_But_Idle_Warns_That_Nothing_Is_Filtered()
    {
        var r = await Run(Armed with { Applying = false });
        Assert.Equal(DiagStatus.Warn, r.Status);
        Assert.Contains("no full-tunnel session runs — nothing is being filtered", r.Detail);
        Assert.Contains("exit-node sessions forward for others", r.Hint);
    }

    [Fact]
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
