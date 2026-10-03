using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure data of the macOS pf redirection (rule line, marker block, strip/build convergence) — asserted exactly like
/// DnsRedirectCommandsTests asserts iptables. Execution needs root + a Mac and is not exercised here.</summary>
public class PfDnsRedirectTests
{
    [Fact]
    public void Rule_Captures_Only_Loopback_Destinations_From_Non_Forwarder_Senders()
    {
        // udp/tcp 53, destination in the loopback space (apps → stub), sender NOT this client's dedicated forward source.
        Assert.Equal("rdr pass out proto { udp, tcp } from not 127.0.0.2 to 127.0.0.0/8 port 53 -> 127.0.0.1 port 15353", PfDnsRedirect.RuleLine(15353));
    }

    [Fact]
    public void Block_Is_Marker_Delimited_Around_The_Rule()
    {
        var block = PfDnsRedirect.Block(15353);
        Assert.StartsWith(PfDnsRedirect.MarkerBegin + "\n", block);
        Assert.Contains("rdr pass out proto { udp, tcp } from not 127.0.0.2 to 127.0.0.0/8 port 53 -> 127.0.0.1 port 15353", block);
        Assert.EndsWith(PfDnsRedirect.MarkerEnd + "\n", block);
    }

    [Fact]
    public void Strip_Removes_Only_Our_Block_And_Touches_Nothing_Else()
    {
        var with = "set skip on lo0\n" + PfDnsRedirect.Block(15353) + "scrub in all\n";
        Assert.Equal("set skip on lo0\nscrub in all\n", PfDnsRedirect.StripBlock(with));
    }

    [Fact]
    public void Strip_Is_A_No_Op_Without_Markers()
    {
        const string user = "set skip on lo0\nscrub in all\n";
        Assert.Equal(user, PfDnsRedirect.StripBlock(user));
    }

    [Fact]
    public void Install_Content_Preserves_User_Rules_And_Converges_On_Reinstall()
    {
        const string user = "set skip on lo0\nscrub in all\n";
        var once = PfDnsRedirect.BuildFileContent(user, 15353);
        Assert.StartsWith(user, once); // the user's rules survive, byte-for-byte...
        Assert.Contains("port 15353", once);

        // Re-install over our own previous install (crash recovery / port change): one block, fresh content — no duplicates.
        var twice = PfDnsRedirect.BuildFileContent(once, 15354);
        Assert.Equal(user + PfDnsRedirect.Block(15354), twice);
    }

    [Fact]
    public void Install_Content_Into_An_Empty_File_Is_Just_The_Block()
    {
        Assert.Equal(PfDnsRedirect.Block(15353), PfDnsRedirect.BuildFileContent("", 15353));
    }

    [Fact]
    public void Non_Stub_Upstreams_Are_Refused_By_Name_Stubs_Pass()
    {
        // Without SO_MARK a non-stub host cannot tell this client's forwards from apps' direct queries — refuse rather than loop.
        var ex = Assert.Throws<Exception>(() => PfDnsRedirect.Validate(15353, escapeNonLocal: false));
        Assert.Contains("stub", ex.Message);

        // Stub hosts (macOS norm: mDNSResponder at 127.0.0.53) are the supported case — no throw. The OS gate lives in Install and is not exercised here.
        PfDnsRedirect.Validate(15353, escapeNonLocal: true);
    }
}
