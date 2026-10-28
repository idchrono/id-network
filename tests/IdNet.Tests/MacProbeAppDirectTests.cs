using System.Net;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The doctor's pure reading of the app-direct reflection block (plan macos-app-groups, phase 2): the /etc/pf.conf detector
/// and the expected-vs-leftover verdict behind <c>MacPlatform.RoutingProbe</c>.</summary>
public class MacProbeAppDirectTests
{
    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.0.7");
    private static readonly IPAddress Gw = IPAddress.Parse("192.168.1.1");

    [Fact]
    public void Detector_Finds_The_Installed_Block()
    {
        var conf = PfAppDirect.BuildFileContent("anchor \"com.apple/*\"\n", "utun7", Overlay, "en0", Gw);
        Assert.True(MacProbe.HasAppDirectBlock(conf));
        Assert.True(MacProbe.HasAppDirectBlock("  " + PfAppDirect.MarkerBegin + "\n")); // indentation tolerated, like the strip
    }

    [Fact]
    public void Detector_Ignores_The_Other_Idnet_Blocks_And_Empty_Files()
    {
        Assert.False(MacProbe.HasAppDirectBlock(""));
        Assert.False(MacProbe.HasAppDirectBlock("anchor \"com.apple/*\"\n" + PfNat.Block("en0") + PfDnsRedirect.Block(15353)));
        Assert.False(MacProbe.HasAppDirectBlock(PfAppDirect.StripBlock(PfAppDirect.BuildFileContent("", "utun7", Overlay, "en0", Gw))));
    }

    [Theory]
    [InlineData(true, true, true, "app-direct pf block installed")]
    [InlineData(false, true, false, "no app-direct block")]
    [InlineData(true, false, false, "leftover app-direct pf block")]
    public void Verdict_Expects_The_Block_Exactly_In_App_Mode(bool hasBlock, bool appMode, bool ok, string note)
    {
        var verdict = MacProbe.AppDirectVerdict(hasBlock, appMode);
        Assert.Equal(ok, verdict.Ok);
        Assert.Contains(note, verdict.Note);
    }

    [Fact]
    public void Verdict_Has_Nothing_To_Say_Without_App_Mode_Or_Block() => Assert.Equal((true, null), MacProbe.AppDirectVerdict(false, false));
}
