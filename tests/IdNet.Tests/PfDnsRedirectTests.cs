using IdNet.Core.Dns;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure data of the macOS pf redirection (rule line, marker block, strip/build convergence) — asserted exactly like
/// DnsRedirectCommandsTests asserts iptables. Execution needs root + a Mac and is not exercised here.</summary>
public class PfDnsRedirectTests
{
    [Fact]
    public void Rule_Captures_Only_Loopback_Destinations_On_Port_53()
    {
        // udp/tcp 53, destination in the loopback space (apps → stub). The local resolver answers from its own
        // high port and forwards foreign names over DoH (plan dns-two-mode-unification) — a DoH-only list re-enters
        // nothing, so this default shape carries no exclusion; the plain-forwarder escape is below (plan #135).
        // Darwin pf grammar: explicit interface + family on standalone rdr ("on lo0 inet") — macOS' pfctl rejects a missing iface.
        Assert.Equal("rdr pass on lo0 inet proto { udp, tcp } to 127.0.0.0/8 port 53 -> 127.0.0.1 port 15353", PfDnsRedirect.RuleLine(15353));
    }

    [Fact] // plan dns-forwarding #135: with plain entries the fixed source-port range escapes the rdr
    public void Rule_With_PlainEscape_Excludes_The_Fixed_Source_Range()
    {
        Assert.Equal(
            "rdr pass on lo0 inet proto { udp, tcp } from any port ! 53500:53515 to 127.0.0.0/8 port 53 -> 127.0.0.1 port 15353",
            PfDnsRedirect.RuleLine(15353, excludePlainSourcePorts: true));
        Assert.Equal(53515, PfDnsRedirect.PlainDnsSourcePortBase + PlainDnsClient.SourceRangeWidth - 1); // the pinned text above moves with the client's width — this pins them together
        var block = PfDnsRedirect.Block(15353, excludePlainSourcePorts: true);
        Assert.Contains("port ! 53500:53515", block);
        var built = PfDnsRedirect.BuildFileContent("set skip on lo0\nscrub in all\npass out all\n", 15353, excludePlainSourcePorts: true);
        Assert.Contains("port ! 53500:53515", built);
        Assert.True(built.IndexOf("port ! 53500:53515", StringComparison.Ordinal) < built.IndexOf("pass out all", StringComparison.Ordinal)); // translation section, before filtering
    }

    [Fact] // regression pin (spec AC): without plain entries the block is byte-identical to the pre-#135 shape
    public void Without_PlainEntries_The_Block_Is_Byte_Identical()
    {
        Assert.Equal(PfDnsRedirect.RuleLine(15353), PfDnsRedirect.RuleLine(15353, excludePlainSourcePorts: false));
        Assert.Equal(PfDnsRedirect.Block(15353), PfDnsRedirect.Block(15353, excludePlainSourcePorts: false));
        var apple = "set skip on lo0\nscrub in all\npass out all\n";
        Assert.Equal(PfDnsRedirect.BuildFileContent(apple, 15353), PfDnsRedirect.BuildFileContent(apple, 15353, excludePlainSourcePorts: false));
    }

    [Fact]
    public void Block_Is_Marker_Delimited_Around_The_Rule()
    {
        var block = PfDnsRedirect.Block(15353);
        Assert.StartsWith(PfDnsRedirect.MarkerBegin + "\n", block);
        Assert.Contains("rdr pass on lo0 inet proto { udp, tcp } to 127.0.0.0/8 port 53 -> 127.0.0.1 port 15353", block);
        Assert.EndsWith(PfDnsRedirect.MarkerEnd + "\n", block);
    }

    [Fact]
    public void Block_Goes_Before_Filter_Rules_Not_At_The_End_Of_An_Apple_Config()
    {
        // pf enforces options → normalization → queueing → translation (rdr) → filtering: appended at EOF the whole file is refused ("Rules must be in order") on macOS' default /etc/pf.conf.
        const string apple = "scrub-anchor \"com.apple/*\"\nnat-anchor \"com.apple/*\"\nrdr-anchor \"com.apple/*\"\ndummynet-anchor \"com.apple/*\"\nanchor \"com.apple/*\"\nload anchor \"com.apple\" from \"/etc/pf.anchors/com.apple\"\n";
        var built = PfDnsRedirect.BuildFileContent(apple, 15353);
        Assert.Contains(PfDnsRedirect.MarkerEnd + "\n" + "anchor \"com.apple/*\"", built); // our block ends exactly where the filter anchors begin
        Assert.EndsWith("load anchor \"com.apple\" from \"/etc/pf.anchors/com.apple\"\n", built); // Apple's tail untouched

        var again = PfDnsRedirect.BuildFileContent(built, 15354); // converge over our own previous install: one block, same slot
        Assert.Equal(1, again.Split(PfDnsRedirect.MarkerBegin).Length - 1);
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
}
