using System.Net;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Linux per-destination local-exit route commands (plan local-exit-node): a direct carve-out is an ip-rule in the
/// LAN-bypass priority slot pointing at main, and an into-tunnel rule points at the tunnel table — both /32s so they never touch
/// anything but their one destination. Verified off-kernel by asserting the exact <c>ip</c> arguments.</summary>
public class LinuxLocalExitCommandTests
{
    [Fact]
    public void Direct_Route_Carves_Out_Below_The_Fwmark_Priority() =>
        Assert.Equal($"rule add to 198.51.100.7/32 priority {Rt.PrioMarked - 1} lookup main", NetConfig.DirectRouteCommand(IPAddress.Parse("198.51.100.7"))); // first match beats the catch-all at PrioTunnel

    [Fact]
    public void Tunnel_Route_Points_At_The_Tunnel_Table() =>
        Assert.Equal($"rule add to 198.51.100.7/32 priority {Rt.PrioTunnel} lookup {Rt.Table}", NetConfig.TunnelRouteCommand(IPAddress.Parse("198.51.100.7")));

    [Fact]
    public void Direct_And_Tunnel_Routes_Use_Distinct_Priority_Slots() =>
        Assert.NotEqual(NetConfig.DirectRouteCommand(IPAddress.Parse("198.51.100.7")), NetConfig.TunnelRouteCommand(IPAddress.Parse("198.51.100.7"))); // the same destination can never match both at once — a mode switch is just remove-one/add-other
}
