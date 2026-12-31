using System.Net;
using IdNet.Client.Droid;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #639 AC 6 (Android): the v6 entries a dual-stack session bakes into <c>VpnService.Builder</c> at
/// <c>Establish()</c> — the plan <see cref="AndroidPlatform"/> consumes, extracted as a pure file so the Droid test
/// project (which never references the net10.0-android app) pins it here. The phone's routes are single-shot: this
/// plan IS the connect's v6 overlay route.</summary>
public class VpnBakeTests
{
    private const string V48 = "fd6a:f42c:9107::/48";
    private const string OverlayV6 = "fd6a:f42c:9107::7";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Dual_Stack_Full_Tunnel_Bakes_The_Address_The_FortyEight_And_The_V6_Catch_All()
    {
        var plan = VpnBake.OverlayV6Plan(IPAddress.Parse(OverlayV6), V48, fullTunnel: true);
        Assert.Equal([(OverlayV6, 128)], plan.Addresses);                        // the node's own /128 — the spec's per-device shape
        Assert.Equal([("fd6a:f42c:9107::", 48), ("::", 0)], plan.Routes);       // the mesh's /48, then the v6 twin of the 0.0.0.0/0 capture
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Exit_Node_Session_Bakes_No_V6_Catch_All()
    {
        // The exit role never captures the host's own traffic — its v6 bake is the address + the mesh route only.
        var plan = VpnBake.OverlayV6Plan(IPAddress.Parse(OverlayV6), V48, fullTunnel: false);
        Assert.Equal([(OverlayV6, 128)], plan.Addresses);
        Assert.Equal([("fd6a:f42c:9107::", 48)], plan.Routes);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Old_Server_Session_Bakes_Nothing_V6()
    {
        // AC 8: against a v4-only server the plan is empty — the phone bakes exactly the v4 shape it bakes today.
        Assert.Empty(VpnBake.OverlayV6Plan(null, null, fullTunnel: true).Addresses);
        Assert.Empty(VpnBake.OverlayV6Plan(null, null, fullTunnel: true).Routes);
        Assert.Empty(VpnBake.OverlayV6Plan(IPAddress.Parse(OverlayV6), null, fullTunnel: true).Routes); // the address and the /48 ride together — half a v6 bake is worse than none
        Assert.Empty(VpnBake.OverlayV6Plan(null, V48, fullTunnel: true).Addresses);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Route_Prefix_Comes_From_The_Cidr()
    {
        // The server mints /48s, but the plan reads the prefix off the CIDR rather than hardcoding it.
        var plan = VpnBake.OverlayV6Plan(IPAddress.Parse(OverlayV6), "fd6a:f42c:9107::/64", fullTunnel: false);
        Assert.Equal([("fd6a:f42c:9107::", 64)], plan.Routes);
    }
}
