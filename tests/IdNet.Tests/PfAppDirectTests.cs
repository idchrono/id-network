using System.Net;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure data of the macOS app-direct relay block (plan macos-app-groups, phase 2): the exact rdr / route-to lines,
/// their placement (translation before filtering — pf refuses a file out of order), strip/build convergence, coexistence with the
/// exit-node NAT and DNS-redirect blocks and the <c>set skip on lo0</c> check — asserted like <see cref="PfNatTests"/> /
/// <see cref="PfDnsRedirectTests"/>. Execution needs root + a Mac and is not exercised here.</summary>
public class PfAppDirectTests
{
    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.0.7");
    private const int Port = 51_234; // the relay listener's port on 127.0.0.1

    /// <summary>macOS' stock /etc/pf.conf (the com.apple anchors): translation anchors first, then the filter anchor.</summary>
    private const string StockPfConf =
        "scrub-anchor \"com.apple/*\"\n" +
        "nat-anchor \"com.apple/*\"\n" +
        "rdr-anchor \"com.apple/*\"\n" +
        "dummynet-anchor \"com.apple/*\"\n" +
        "anchor \"com.apple/*\"\n" +
        "load anchor \"com.apple\" from \"/etc/pf.anchors/com.apple\"\n";

    [Fact]
    public void Rdr_Lines_Send_The_Overlay_Sources_Tcp_On_Lo0_To_The_Relay_Except_To_Itself_And_Loopback()
    {
        Assert.Equal("no rdr on lo0 inet proto tcp from 100.64.0.7/32 to { 100.64.0.7/32, 127.0.0.0/8 }", PfAppDirect.NoRdrLine(Overlay));
        Assert.Equal("rdr on lo0 inet proto tcp from 100.64.0.7/32 to any -> 127.0.0.1 port 51234", PfAppDirect.RdrLine(Overlay, Port));
    }

    [Fact]
    public void Pass_Line_Routes_Written_Back_Tcp_Onto_Lo0_Except_Mesh_Destinations() =>
        Assert.Equal("pass in quick on utun7 route-to (lo0 127.0.0.1) inet proto tcp from 100.64.0.7/32 to ! 100.64.0.0/10 keep state",
            PfAppDirect.PassLine("utun7", Overlay));

    [Fact]
    public void Both_Halves_Are_Marker_Delimited_And_There_Is_No_Nat_Line()
    {
        Assert.Equal(PfAppDirect.MarkerBegin + "\n" +
            "no rdr on lo0 inet proto tcp from 100.64.0.7/32 to { 100.64.0.7/32, 127.0.0.0/8 }\n" +
            "rdr on lo0 inet proto tcp from 100.64.0.7/32 to any -> 127.0.0.1 port 51234\n" +
            PfAppDirect.MarkerEnd + "\n",
            PfAppDirect.TranslationBlock(Overlay, Port));
        Assert.Equal(PfAppDirect.MarkerBegin + "\n" + PfAppDirect.PassLine("utun7", Overlay) + "\n" + PfAppDirect.MarkerEnd + "\n",
            PfAppDirect.FilterBlock("utun7", Overlay));
        Assert.DoesNotContain(PfAppDirect.BuildFileContent(StockPfConf, "utun7", Overlay, Port).Split('\n'),
            l => l.TrimStart().StartsWith("nat ", StringComparison.Ordinal)); // the relay needs no source NAT — its upstream socket owns the WAN address
    }

    [Theory]
    [InlineData("set skip on lo0\n")]
    [InlineData("scrub-anchor \"com.apple/*\"\n  set skip on { lo0 en1 }  # loopback is trusted\n")]
    [InlineData("set skip on {lo0,utun3}\n")]
    [InlineData("set skip on lo\n")] // the interface group lo0 belongs to
    public void Has_Skip_Lo0_Spots_A_Config_That_Exempts_Loopback(string conf) => Assert.True(PfAppDirect.HasSkipLo0(conf));

    [Theory]
    [InlineData("")]
    [InlineData(StockPfConf)]
    [InlineData("set skip on en1\nset block-policy drop\n")]
    [InlineData("# set skip on lo0\n")]                 // commented out
    [InlineData("set skip on lo1\n")]                   // another loopback, not lo0
    [InlineData("pass quick on lo0 all # set skip on lo0\n")]
    public void Has_Skip_Lo0_Is_False_Otherwise(string conf) => Assert.False(PfAppDirect.HasSkipLo0(conf));

    [Fact]
    public void Install_Into_The_Stock_File_Puts_Rdr_Before_The_Filter_Anchor_And_Pass_At_The_End()
    {
        var content = PfAppDirect.BuildFileContent(StockPfConf, "utun7", Overlay, Port);

        Assert.Equal(
            "scrub-anchor \"com.apple/*\"\n" +
            "nat-anchor \"com.apple/*\"\n" +
            "rdr-anchor \"com.apple/*\"\n" +
            "dummynet-anchor \"com.apple/*\"\n" +
            PfAppDirect.TranslationBlock(Overlay, Port) + // translation section: before the first filter statement
            "anchor \"com.apple/*\"\n" +
            "load anchor \"com.apple\" from \"/etc/pf.anchors/com.apple\"\n" +
            PfAppDirect.FilterBlock("utun7", Overlay),  // filtering section: after Apple's anchor
            content);
    }

    [Fact]
    public void Install_Into_An_Empty_File_Is_Rdr_Then_Pass()
    {
        Assert.Equal(PfAppDirect.TranslationBlock(Overlay, Port) + PfAppDirect.FilterBlock("utun7", Overlay),
            PfAppDirect.BuildFileContent("", "utun7", Overlay, Port));
    }

    [Fact]
    public void Reinstall_Converges_On_One_Fresh_Copy_Of_Each_Half()
    {
        var once = PfAppDirect.BuildFileContent(StockPfConf, "utun7", Overlay, Port);
        var newOverlay = IPAddress.Parse("100.64.0.9");

        var twice = PfAppDirect.BuildFileContent(once, "utun8", newOverlay, 50_000); // overlay reassigned, new utun, relay restarted on a new port

        Assert.Equal(PfAppDirect.BuildFileContent(StockPfConf, "utun8", newOverlay, 50_000), twice);
        Assert.DoesNotContain("100.64.0.7", twice);
        Assert.Equal(2, twice.Split('\n').Count(l => l == PfAppDirect.MarkerBegin)); // exactly the two halves
        Assert.Equal(twice, PfAppDirect.BuildFileContent(twice, "utun8", newOverlay, 50_000)); // idempotent
    }

    [Fact]
    public void Strip_Removes_Both_Halves_And_Restores_The_Original()
    {
        var installed = PfAppDirect.BuildFileContent(StockPfConf, "utun7", Overlay, Port);
        Assert.Equal(StockPfConf, PfAppDirect.StripBlock(installed));
    }

    [Fact]
    public void Strip_Is_A_No_Op_Without_Markers() => Assert.Equal(StockPfConf, PfAppDirect.StripBlock(StockPfConf));

    [Fact]
    public void Strip_Leaves_The_Nat_And_Dns_Redirect_Blocks_Byte_For_Byte()
    {
        var others = PfDnsRedirect.BuildFileContent(StockPfConf, 15353) + PfNat.Block("en0"); // DNS rdr in the translation section, exit-node NAT at EOF
        var installed = PfAppDirect.BuildFileContent(others, "utun7", Overlay, Port);

        Assert.Contains(PfDnsRedirect.Block(15353), installed);
        Assert.Contains(PfNat.Block("en0"), installed);
        Assert.Equal(others, PfAppDirect.StripBlock(installed));

        // And the reverse: their strips leave both app-direct halves alone.
        var withoutDns = PfDnsRedirect.StripBlock(installed);
        Assert.Contains(PfAppDirect.TranslationBlock(Overlay, Port), withoutDns);
        Assert.Contains(PfAppDirect.FilterBlock("utun7", Overlay), withoutDns);
        var withoutNat = PfNat.StripBlock(installed);
        Assert.Contains(PfAppDirect.TranslationBlock(Overlay, Port), withoutNat);
        Assert.Contains(PfAppDirect.FilterBlock("utun7", Overlay), withoutNat);
    }

    [Fact]
    public void A_Later_Dns_Redirect_Install_Keeps_Translation_Before_Filtering()
    {
        // No filter statement of the user's own: our pass half is the first one, and the DNS rdr must land before it.
        var installed = PfAppDirect.BuildFileContent("set block-policy drop\n", "utun7", Overlay, Port);
        var both = PfDnsRedirect.BuildFileContent(installed, 15353);

        Assert.Equal(
            "set block-policy drop\n" + PfAppDirect.TranslationBlock(Overlay, Port) + PfDnsRedirect.Block(15353) + PfAppDirect.FilterBlock("utun7", Overlay),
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

        Assert.Throws<PlatformNotSupportedException>(() => PfAppDirect.Install("utun7", Overlay, Port));
        PfAppDirect.Remove(); // best effort: a quiet no-op
    }
}
