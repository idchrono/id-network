using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The doctor's pure reading of /etc/pf.conf behind <c>MacPlatform.RoutingProbe</c> (issue #19): the detector that still
/// finds an app-direct block — the only way to clean one up — and the verdict that such a block is never expected any more, in
/// either mode: the relay terminates in userspace and installs no pf rule, so the verdict branches on the block alone.</summary>
public class MacProbeAppDirectTests
{
    /// <summary>The pass half of a pair left behind by an older version (nothing writes these lines any more).</summary>
    private const string StaleBlock = PfAppDirect.MarkerBegin + "\n" +
        "pass in quick on utun7 route-to (lo0 127.0.0.1) inet proto tcp from 100.64.0.7/32 to ! 100.64.0.0/10 keep state\n" +
        PfAppDirect.MarkerEnd + "\n";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Detector_Finds_A_Stale_Block()
    {
        Assert.True(MacProbe.HasAppDirectBlock("anchor \"com.apple/*\"\n" + StaleBlock));
        Assert.True(MacProbe.HasAppDirectBlock("  " + PfAppDirect.MarkerBegin + "\n")); // indentation tolerated, like the strip
        Assert.True(MacProbe.HasAppDirectBlock("set block-policy drop\n" + PfAppDirect.MarkerBegin + "\nno rdr on lo0\n")); // killed mid-install: half a pair still counts
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Detector_Ignores_The_Other_Idnet_Blocks_And_Empty_Files()
    {
        Assert.False(MacProbe.HasAppDirectBlock(""));
        Assert.False(MacProbe.HasAppDirectBlock("anchor \"com.apple/*\"\n" + PfNat.Block("en0") + PfDnsRedirect.Block(15353)));
        Assert.False(MacProbe.HasAppDirectBlock(PfAppDirect.StripBlock(StaleBlock))); // after cleanup-routing: gone, so the doctor goes quiet
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Stale_Block_Is_Reported_As_Stale()
    {
        var verdict = MacProbe.AppDirectVerdict(true);

        Assert.False(verdict.Ok);
        Assert.Contains("stale app-direct pf block", verdict.Note);
        Assert.Contains("cleanup-routing", verdict.Note);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void No_Block_Is_Ok_And_Silent()
    {
        Assert.Equal((true, null), MacProbe.AppDirectVerdict(false));
    }
}
