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

    [Fact]
    public void Direct_Route_Carves_Out_At_Prio_98_Below_The_Fwmark_Priority()
    {
        Assert.Equal("rule add to 198.51.100.7/32 priority 98 lookup main", NetConfig.DirectRouteCommand(Dest)); // first match beats the catch-all at PrioTunnel
        Assert.Equal("rule del to 198.51.100.7/32 priority 98 lookup main", NetConfig.DirectRouteDeleteCommand(Dest));
        Assert.Equal(98, Rt.PrioDirect);
        Assert.True(Rt.PrioDirect < Rt.PrioMarked && Rt.PrioDirect < Rt.PrioTunnel);
    }

    [Fact]
    public void Direct_Route_Comes_After_The_Lan_Bypass_And_The_App_Rule()
    {
        // plan full-tunnel-app-domain-rules: a selected app beats a domain rule that says "this device"; the LAN stays physical for every app
        Assert.True(Rt.PrioLanBypass < Rt.PrioAppTunnel);
        Assert.True(Rt.PrioAppTunnel < Rt.PrioDirect);
    }

    [Fact]
    public void Tunnel_Route_Points_At_The_Tunnel_Table() =>
        Assert.Equal($"rule add to 198.51.100.7/32 priority {Rt.PrioTunnel} lookup {Rt.Table}", NetConfig.TunnelRouteCommand(Dest));

    [Fact]
    public void Direct_And_Tunnel_Routes_Use_Distinct_Priority_Slots() =>
        Assert.NotEqual(NetConfig.DirectRouteCommand(Dest), NetConfig.TunnelRouteCommand(Dest)); // the same destination can never match both at once — a mode switch is just remove-one/add-other

    // ---- LAN bypass (slot 96) ----------------------------------------------------------------------

    [Fact]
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

    [Fact]
    public void Lan_Bypass_Live_Removal_Touches_Only_Slot_96()
    {
        Assert.Equal(
            [new NetCommand("ip", "rule del to 192.168.1.0/24 priority 96 lookup main", Quiet: true)],
            NetConfig.LanBypassRemoveCommands(["192.168.1.0/24"])); // never 98: a live flip must keep the session's direct carve-outs
    }

    [Fact]
    public void Lan_Bypass_Session_Teardown_Also_Removes_An_Older_Builds_Slot_98_Form()
    {
        Assert.Equal(
        [
            new NetCommand("ip", "rule del to 192.168.1.0/24 priority 96 lookup main", Quiet: true),
            new NetCommand("ip", "rule del to 192.168.1.0/24 priority 98 lookup main", Quiet: true), // crash recovery: older builds shared the direct slot
        ], NetConfig.LanBypassTeardownCommands(["192.168.1.0/24"]));
        Assert.Equal(98, Rt.LegacyPrioLanBypass);
    }
}
