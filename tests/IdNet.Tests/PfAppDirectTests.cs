using System.Net;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure data of the macOS app-direct reflection block (plan macos-app-groups, phase 2): the exact nat / route-to lines,
/// their placement (translation before filtering — pf refuses a file out of order), strip/build convergence and coexistence with the
/// exit-node NAT and DNS-redirect blocks — asserted like <see cref="PfNatTests"/> / <see cref="PfDnsRedirectTests"/>. Execution needs
/// root + a Mac and is not exercised here.</summary>
public class PfAppDirectTests
{
    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.0.7");
    private static readonly IPAddress Gw = IPAddress.Parse("192.168.1.1");

    /// <summary>macOS' stock /etc/pf.conf (the com.apple anchors): translation anchors first, then the filter anchor.</summary>
    private const string StockPfConf =
        "scrub-anchor \"com.apple/*\"\n" +
        "nat-anchor \"com.apple/*\"\n" +
        "rdr-anchor \"com.apple/*\"\n" +
        "dummynet-anchor \"com.apple/*\"\n" +
        "anchor \"com.apple/*\"\n" +
        "load anchor \"com.apple\" from \"/etc/pf.anchors/com.apple\"\n";

    [Fact]
    public void Nat_Line_Rewrites_Only_The_Sessions_Overlay_Source_To_The_Wans_Own_Address() =>
        Assert.Equal("nat on en0 inet from 100.64.0.7/32 to any -> (en0)", PfAppDirect.NatLine("en0", Overlay));

    [Fact]
    public void Pass_Line_Routes_Reflected_Packets_Out_The_Wan_Except_Mesh_Destinations() =>
        Assert.Equal("pass in quick on utun7 route-to (en0 192.168.1.1) inet from 100.64.0.7/32 to ! 100.64.0.0/10 keep state",
            PfAppDirect.PassLine("utun7", "en0", Gw, Overlay));

    [Fact]
    public void Both_Halves_Are_Marker_Delimited()
    {
        Assert.Equal(PfAppDirect.MarkerBegin + "\nnat on en0 inet from 100.64.0.7/32 to any -> (en0)\n" + PfAppDirect.MarkerEnd + "\n",
            PfAppDirect.TranslationBlock("en0", Overlay));
        Assert.Equal(PfAppDirect.MarkerBegin + "\n" + PfAppDirect.PassLine("utun7", "en0", Gw, Overlay) + "\n" + PfAppDirect.MarkerEnd + "\n",
            PfAppDirect.FilterBlock("utun7", "en0", Gw, Overlay));
    }

    [Fact]
    public void Install_Into_The_Stock_File_Puts_Nat_Before_The_Filter_Anchor_And_Pass_At_The_End()
    {
        var content = PfAppDirect.BuildFileContent(StockPfConf, "utun7", Overlay, "en0", Gw);

        Assert.Equal(
            "scrub-anchor \"com.apple/*\"\n" +
            "nat-anchor \"com.apple/*\"\n" +
            "rdr-anchor \"com.apple/*\"\n" +
            "dummynet-anchor \"com.apple/*\"\n" +
            PfAppDirect.TranslationBlock("en0", Overlay) +           // translation section: before the first filter statement
            "anchor \"com.apple/*\"\n" +
            "load anchor \"com.apple\" from \"/etc/pf.anchors/com.apple\"\n" +
            PfAppDirect.FilterBlock("utun7", "en0", Gw, Overlay),   // filtering section: after Apple's anchor
            content);
    }

    [Fact]
    public void Install_Into_An_Empty_File_Is_Nat_Then_Pass()
    {
        Assert.Equal(PfAppDirect.TranslationBlock("en0", Overlay) + PfAppDirect.FilterBlock("utun7", "en0", Gw, Overlay),
            PfAppDirect.BuildFileContent("", "utun7", Overlay, "en0", Gw));
    }

    [Fact]
    public void Reinstall_Converges_On_One_Fresh_Copy_Of_Each_Half()
    {
        var once = PfAppDirect.BuildFileContent(StockPfConf, "utun7", Overlay, "en0", Gw);
        var newOverlay = IPAddress.Parse("100.64.0.9");

        var twice = PfAppDirect.BuildFileContent(once, "utun8", newOverlay, "en1", Gw); // overlay reassigned, new utun, uplink changed

        Assert.Equal(PfAppDirect.BuildFileContent(StockPfConf, "utun8", newOverlay, "en1", Gw), twice);
        Assert.DoesNotContain("100.64.0.7", twice);
        Assert.Equal(2, twice.Split('\n').Count(l => l == PfAppDirect.MarkerBegin)); // exactly the two halves
        Assert.Equal(twice, PfAppDirect.BuildFileContent(twice, "utun8", newOverlay, "en1", Gw)); // idempotent
    }

    [Fact]
    public void Strip_Removes_Both_Halves_And_Restores_The_Original()
    {
        var installed = PfAppDirect.BuildFileContent(StockPfConf, "utun7", Overlay, "en0", Gw);
        Assert.Equal(StockPfConf, PfAppDirect.StripBlock(installed));
    }

    [Fact]
    public void Strip_Is_A_No_Op_Without_Markers() => Assert.Equal(StockPfConf, PfAppDirect.StripBlock(StockPfConf));

    [Fact]
    public void Strip_Leaves_The_Nat_And_Dns_Redirect_Blocks_Byte_For_Byte()
    {
        var others = PfDnsRedirect.BuildFileContent(StockPfConf, 15353) + PfNat.Block("en0"); // DNS rdr in the translation section, exit-node NAT at EOF
        var installed = PfAppDirect.BuildFileContent(others, "utun7", Overlay, "en0", Gw);

        Assert.Contains(PfDnsRedirect.Block(15353), installed);
        Assert.Contains(PfNat.Block("en0"), installed);
        Assert.Equal(others, PfAppDirect.StripBlock(installed));

        // And the reverse: their strips leave both app-direct halves alone.
        var withoutDns = PfDnsRedirect.StripBlock(installed);
        Assert.Contains(PfAppDirect.TranslationBlock("en0", Overlay), withoutDns);
        Assert.Contains(PfAppDirect.FilterBlock("utun7", "en0", Gw, Overlay), withoutDns);
        var withoutNat = PfNat.StripBlock(installed);
        Assert.Contains(PfAppDirect.TranslationBlock("en0", Overlay), withoutNat);
        Assert.Contains(PfAppDirect.FilterBlock("utun7", "en0", Gw, Overlay), withoutNat);
    }

    [Fact]
    public void A_Later_Dns_Redirect_Install_Keeps_Translation_Before_Filtering()
    {
        // No filter statement of the user's own: our pass half is the first one, and the DNS rdr must land before it.
        var installed = PfAppDirect.BuildFileContent("set skip on lo0\n", "utun7", Overlay, "en0", Gw);
        var both = PfDnsRedirect.BuildFileContent(installed, 15353);

        Assert.Equal(
            "set skip on lo0\n" + PfAppDirect.TranslationBlock("en0", Overlay) + PfDnsRedirect.Block(15353) + PfAppDirect.FilterBlock("utun7", "en0", Gw, Overlay),
            both);
    }

    [Fact]
    public void A_Dns_Redirect_Install_Never_Splits_The_Exit_Node_Block()
    {
        // PfNat's block carries a pass line between its markers; with no filter statement before it the rdr goes before the whole block.
        var withNat = PfNat.BuildFileContent("set skip on lo0\n", "en0");
        Assert.Equal("set skip on lo0\n" + PfDnsRedirect.Block(15353) + PfNat.Block("en0"), PfDnsRedirect.BuildFileContent(withNat, 15353));
    }

    [Fact]
    public void Install_And_Remove_Are_Safe_Off_MacOS()
    {
        if (OperatingSystem.IsMacOS())
        {
            return; // the real thing would edit /etc/pf.conf — never on a dev Mac
        }

        Assert.Throws<PlatformNotSupportedException>(() => PfAppDirect.Install("utun7", Overlay, "en0", Gw));
        PfAppDirect.Remove(); // best effort: a quiet no-op
    }
}
