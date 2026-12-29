using System.Net;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Linux per-destination local-exit route commands (plan local-exit-node): a direct carve-out is an ip-rule in its own
/// priority slot (98, plan full-tunnel-app-domain-rules) pointing at main, and an into-tunnel rule points at the tunnel table — both
/// /32s so they never touch anything but their one destination. Verified off-kernel by asserting the exact <c>ip</c> arguments.</summary>
public class LinuxLocalExitCommandTests
{
    private static readonly IPAddress Dest = IPAddress.Parse("198.51.100.7");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Direct_Route_Carves_Out_At_Prio_98_Below_The_Fwmark_Priority()
    {
        Assert.Equal("rule add to 198.51.100.7/32 priority 98 lookup main", NetConfig.DirectRouteCommand(Dest)); // first match beats the catch-all at PrioTunnel
        Assert.Equal("rule del to 198.51.100.7/32 priority 98 lookup main", NetConfig.DirectRouteDeleteCommand(Dest));
        Assert.Equal(98, Rt.PrioDirect);
        Assert.True(Rt.PrioDirect < Rt.PrioMarked && Rt.PrioDirect < Rt.PrioTunnel);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Direct_Route_Comes_After_The_Lan_Bypass_And_The_App_Rule()
    {
        // plan full-tunnel-app-domain-rules: a selected app beats a domain rule that says "this device"; the LAN stays physical for every app
        Assert.True(Rt.PrioLanBypass < Rt.PrioAppTunnel);
        Assert.True(Rt.PrioAppTunnel < Rt.PrioDirect);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tunnel_Route_Points_At_The_Tunnel_Table() =>
        Assert.Equal($"rule add to 198.51.100.7/32 priority {Rt.PrioTunnel} lookup {Rt.Table}", NetConfig.TunnelRouteCommand(Dest));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Prefix_Tunnel_Route_Shares_The_32_Routes_Slot_Family()
    {
        // issue #622: the ip-row prefix rule — a whole CIDR at the SAME slot as the /32 tunnel rules (both
        // PrioTunnel, same table): both send into table 200 and the walk resolves the node by table order,
        // so a /32 never conflicts with the prefix that contains it.
        Assert.Equal("rule add to 203.0.113.0/24 priority 100 lookup 200", NetConfig.TunnelPrefixRouteCommand("203.0.113.0/24"));
        Assert.Equal("rule del to 203.0.113.0/24 priority 100 lookup 200", NetConfig.TunnelPrefixRouteDeleteCommand("203.0.113.0/24"));
        Assert.Equal(NetConfig.TunnelRouteCommand(Dest).Split(" priority ")[1], NetConfig.TunnelPrefixRouteCommand("203.0.113.0/24").Split(" priority ")[1]); // the same slot family as the /32 tunnel rules
        Assert.True(Rt.PrioDirect < Rt.PrioTunnel); // a /32 DIRECT carve-out (98) still outranks the prefix rule (100)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Direct_And_Tunnel_Routes_Use_Distinct_Priority_Slots() =>
        Assert.NotEqual(NetConfig.DirectRouteCommand(Dest), NetConfig.TunnelRouteCommand(Dest)); // the same destination can never match both at once — a mode switch is just remove-one/add-other

    // ---- LAN bypass (slot 96) ----------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Lan_Bypass_Is_Delete_Then_Add_At_Prio_96_And_Skips_Blank_Entries()
    {
        Assert.Equal(96, Rt.PrioLanBypass);
        Assert.Equal(
        [
            new NetCommand("ip", "rule del to 192.168.1.0/24 priority 96 lookup main", Quiet: true),
            new NetCommand("ip", "rule add to 192.168.1.0/24 priority 96 lookup main"),
            new NetCommand("ip", "rule del to 10.0.0.0/8 priority 96 lookup main", Quiet: true),
            new NetCommand("ip", "rule add to 10.0.0.0/8 priority 96 lookup main"),
        ], NetConfig.LanBypassAddCommands([" 192.168.1.0/24 ", "", "10.0.0.0/8"]));
        Assert.Empty(NetConfig.LanBypassAddCommands(null));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Lan_Bypass_Live_Removal_Touches_Only_Slot_96()
    {
        Assert.Equal(
            [new NetCommand("ip", "rule del to 192.168.1.0/24 priority 96 lookup main", Quiet: true)],
            NetConfig.LanBypassRemoveCommands(["192.168.1.0/24"])); // never 98: a live flip must keep the session's direct carve-outs
    }

    // ---- the guard carve-out allow (spec #373): the per-destination half of a DIRECT carve-out ------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Carve_Allow_Is_Chain_Ensure_Then_Delete_Then_Add_At_32()
    {
        // the allow rides the guard's IDNETCARVE chain (the guard chain jumps to it before its catch-all DROP) —
        // chain ensured first (quiet), then delete-then-add so a re-apply converges like the route itself; the ADD
        // is not quiet: a failure throws for the router to retry on its next change.
        Assert.Equal(
        [
            new NetCommand("iptables", "-t filter -N IDNETCARVE", Quiet: true),
            new NetCommand("iptables", "-t filter -D IDNETCARVE -d 198.51.100.7/32 -j ACCEPT", Quiet: true),
            new NetCommand("iptables", "-t filter -A IDNETCARVE -d 198.51.100.7/32 -j ACCEPT"),
        ], NetConfig.CarveAllowCommands(Dest));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Carve_Allow_V6_Rides_Ip6Tables_At_128()
    {
        var dest = IPAddress.Parse("2001:db8::7");
        Assert.Equal(
        [
            new NetCommand("ip6tables", "-t filter -N IDNETCARVE6", Quiet: true),
            new NetCommand("ip6tables", "-t filter -D IDNETCARVE6 -d 2001:db8::7/128 -j ACCEPT", Quiet: true),
            new NetCommand("ip6tables", "-t filter -A IDNETCARVE6 -d 2001:db8::7/128 -j ACCEPT"),
        ], NetConfig.CarveAllowCommands(dest));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Carve_Allow_Removal_Deletes_The_Exact_Rule_Quietly()
    {
        // best effort by contract — and the delete names exactly the rule the add wrote, so nothing else in the
        // chain (and no other family) is ever touched
        Assert.Equal(
            [new NetCommand("iptables", "-t filter -D IDNETCARVE -d 198.51.100.7/32 -j ACCEPT", Quiet: true)],
            NetConfig.CarveAllowRemoveCommands(Dest));
        Assert.Equal(
            [new NetCommand("ip6tables", "-t filter -D IDNETCARVE6 -d 2001:db8::7/128 -j ACCEPT", Quiet: true)],
            NetConfig.CarveAllowRemoveCommands(IPAddress.Parse("2001:db8::7")));
    }
}
