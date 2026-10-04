using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure data of the macOS exit-node NAT block (NAT line, pass rule, marker block, strip/build convergence) — asserted exactly like
/// PfDnsRedirectTests asserts its twin. Execution needs root + a Mac and is not exercised here.</summary>
public class PfNatTests
{
    [Fact]
    public void NatLine_Rewrites_Overlay_Sources_To_The_Wans_Own_Address()
    {
        // The pf form of MASQUERADE: sources in the CGNAT overlay block leave as the WAN's own address.
        Assert.Equal("nat on {en0} inet from 100.64.0.0/10 to any -> (en0)", PfNat.NatLine("en0"));
    }

    [Fact]
    public void PassRule_Is_Stateful_And_Outbound_Only()
    {
        // New connections overlay→out; replies ride the created states, so inbound-initiated flows into the mesh are never opened.
        Assert.Equal("pass quick inet from 100.64.0.0/10 to any keep state", PfNat.PassLine());
    }

    [Fact]
    public void Block_Is_Marker_Delimited_Around_The_Rules()
    {
        var block = PfNat.Block("en7");
        Assert.StartsWith(PfNat.MarkerBegin + "\n", block);
        Assert.Contains("nat on {en7} inet from 100.64.0.0/10 to any -> (en7)", block);
        Assert.EndsWith(PfNat.MarkerEnd + "\n", block);
    }

    [Fact]
    public void Strip_Removes_Only_Our_Block_And_Touches_Nothing_Else()
    {
        var with = "set skip on lo0\n" + PfNat.Block("en0") + "scrub in all\n";
        Assert.Equal("set skip on lo0\nscrub in all\n", PfNat.StripBlock(with));
    }

    [Fact]
    public void Strip_Leaves_The_Dns_Redirect_Block_Untouched()
    {
        // The two marker pairs coexist in one file: stripping the exit-node block must leave the DNS-redirect pair byte-for-byte.
        var with = "set skip on lo0\n" + PfDnsRedirect.Block(15353) + PfNat.Block("en0") + "scrub in all\n";
        Assert.Equal("set skip on lo0\n" + PfDnsRedirect.Block(15353) + "scrub in all\n", PfNat.StripBlock(with));

        // And the reverse: the DNS-redirect strip leaves our NAT block alone.
        var other = "set skip on lo0\n" + PfNat.Block("en0") + PfDnsRedirect.Block(15353) + "scrub in all\n";
        Assert.Equal("set skip on lo0\n" + PfNat.Block("en0") + "scrub in all\n", PfDnsRedirect.StripBlock(other));
    }

    [Fact]
    public void Strip_Is_A_No_Op_Without_Markers()
    {
        const string user = "set skip on lo0\nscrub in all\n";
        Assert.Equal(user, PfNat.StripBlock(user));
    }

    [Fact]
    public void Install_Content_Preserves_User_Rules_And_Converges_On_Reinstall()
    {
        const string user = "set skip on lo0\nscrub in all\n";
        var once = PfNat.BuildFileContent(user, "en0");
        Assert.StartsWith(user, once); // the user's rules survive, byte-for-byte...

        // Re-install over our own previous install (crash recovery / uplink change): one block, fresh content — no duplicates.
        var twice = PfNat.BuildFileContent(once, "en7");
        Assert.Equal(user + PfNat.Block("en7"), twice);
    }

    [Fact]
    public void Install_Content_Into_An_Empty_File_Is_Just_The_Block()
    {
        Assert.Equal(PfNat.Block("en0"), PfNat.BuildFileContent("", "en0"));
    }

    [Fact]
    public void Overlay_Space_Matches_The_Linux_Exit_Node_Range()
    {
        // Both platforms must NAT the same CGNAT block or non-default networks (100.65.x.0/24) would silently fail to exit through one but not the other.
        Assert.Equal(ExitNode.OverlaySpace, PfNat.OverlaySpace);
    }
}
