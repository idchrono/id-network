using System.Net;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #639 AC 6 (macOS): a connect installs the v6 overlay route — the utun is dual-stack, so the /128
/// address and the /48 mesh route ride the same ifconfig/route family, and the full tunnel's /1 split grows its
/// <c>::/1</c> + <c>8000::/1</c> v6 twins. Everything here is pure construction (the routing inputs / the pf block),
/// the same discipline as <see cref="MacPlatformTests"/> — no utun and no route(8) is ever touched. The exit role's
/// v6 twin (AC 7) pins the pf NAT block a v6 WAN loads; the named refusal itself is the Linux half's contract.</summary>
public class MacIpv6Tests
{
    private const string V48 = "fd6a:f42c:9107::/48";
    private const string OverlayV6 = "fd6a:f42c:9107::7";

    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.3.4");
    private static readonly IPAddress Overlay6 = IPAddress.Parse(OverlayV6);
    private static readonly IPAddress ServerIp = IPAddress.Parse("203.0.113.10");
    private static readonly IPAddress PhysGw = IPAddress.Parse("192.168.1.1");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ConfigureInterface_Grows_The_Inet6_Address_And_The_FortyEight_Route()
    {
        var cmds = MacNetConfig.ConfigureCommands("utun7", Overlay, "100.64.0.0/16", Overlay6, V48);
        Assert.Equal(5, cmds.Count); // the v4 shape stands, then the v6 halves
        Assert.Equal(("ifconfig", "utun7 inet 100.64.3.4 255.255.0.0"), cmds[0]);
        Assert.Equal(("ifconfig", "utun7 inet6 fd6a:f42c:9107::7 prefixlen 128"), cmds[3]); // the /128 — utun is dual-stack
        Assert.Equal(("route", $"-inet6 add -net {V48} {OverlayV6}"), cmds[4]);              // the /48 mesh route via the utun's own v6 address (macOS 26: a gateway is an address, never an interface name)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ConfigureInterface_Without_V6_Keeps_The_V4_Shape_Byte_Identical()
    {
        // AC 8: against an old (v4-only) server the interface commands are exactly the pre-#639 three.
        var cmds = MacNetConfig.ConfigureCommands("utun7", Overlay, "100.64.0.0/16");
        Assert.Equal(3, cmds.Count);
        Assert.Equal(("ifconfig", "utun7 up"), cmds[2]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Full_Tunnel_Grows_The_V6_One_Split_Via_The_Utuns_Own_V6_Address()
    {
        var cmds = MacNetConfig.FullTunnelCommands("utun7", ServerIp, PhysGw, Overlay, overlayIpv6: Overlay6);
        Assert.Equal(5, cmds.Count); // escape + v4 /1 pair + the v6 /1 pair
        Assert.Equal(("route", "add -host 203.0.113.10 192.168.1.1"), cmds[0]);
        Assert.Equal(("route", "add -net 0.0.0.0/1 100.64.3.4"), cmds[1]);
        Assert.Equal(("route", "add -net 128.0.0.0/1 100.64.3.4"), cmds[2]);
        Assert.Equal(("route", $"-inet6 add -net ::/1 {OverlayV6}"), cmds[3]);     // the v6 /1 split — no LAN bypass or v6 escape: LAN subnets stay v4, the server is dialed over v4
        Assert.Equal(("route", $"-inet6 add -net 8000::/1 {OverlayV6}"), cmds[4]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Full_Tunnel_Without_V6_Keeps_The_V4_Split_Byte_Identical()
    {
        var cmds = MacNetConfig.FullTunnelCommands("utun7", ServerIp, PhysGw, Overlay);
        Assert.Equal(3, cmds.Count);
        Assert.Equal(("route", "add -net 128.0.0.0/1 100.64.3.4"), cmds[2]);
    }

    // ---- spec #639 AC 7 (macOS twin): the pf exit-NAT block a v6 WAN loads ------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Pf_Nat_Block_Grows_The_Inet6_Nat_And_Pair_On_A_V6_Wan()
    {
        var block = PfNat.Block("en0", wanHasV6: true);
        Assert.Contains($"nat on {{en0}} inet6 from {ExitNode.OverlaySpaceV6} to any -> (en0)", block); // the mesh's UULA sources rewrite to the WAN's own v6 address
        Assert.Contains($"pass quick inet6 from {ExitNode.OverlaySpaceV6} to any keep state", block);
        Assert.Contains($"nat on {{en0}} inet from {ExitNode.OverlaySpace} to any -> (en0)", block); // the v4 line stands beside it
        Assert.Contains("fc00::/7", block); // the literal UULA block every network's random /48 lives inside — pinned, not just interpolated
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Pf_Nat_Plan_Verifies_The_V6_Source_Range_When_The_Wan_Has_One()
    {
        var (anchor, rules, signatures) = PfNat.Plan("en0", wanHasV6: true);
        Assert.Equal(PfAnchor.NatName, anchor);
        Assert.Equal(PfNat.Block("en0", true), rules);
        Assert.Contains($"-> (en0)", signatures);
        Assert.Contains($"from {ExitNode.OverlaySpace}", signatures);
        Assert.Contains($"from {ExitNode.OverlaySpaceV6}", signatures); // the kernel read-back must carry the v6 NAT too

        var v4Only = PfNat.Plan("en0"); // a host without a v6 WAN loads the v4 block — byte-identical to before #639
        Assert.DoesNotContain("inet6", v4Only.Rules);
        Assert.Equal(2, v4Only.Signatures.Count);
    }
}
