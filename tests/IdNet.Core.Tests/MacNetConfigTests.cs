using System.Net;
using System.Net.NetworkInformation;
using Xunit;
using IdNet.Core.Net;

namespace IdNet.Tests;

/// <summary>The macOS routing command construction (ifconfig/route) — verified off-macOS by asserting the exact
/// command strings, since the real ifconfig/route are Darwin-only. The full-tunnel design here is the /1 default
/// split plus a per-server escape route (macOS has no fwmark/SO_MARK for loop-avoidance).</summary>
public class MacNetConfigTests
{
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0, "0.0.0.0")]
    [InlineData(1, "128.0.0.0")]
    [InlineData(8, "255.0.0.0")]
    [InlineData(16, "255.255.0.0")]
    [InlineData(24, "255.255.255.0")]
    [InlineData(32, "255.255.255.255")]
    public void Netmask_Maps_Prefix_To_DottedQuad(int prefix, string expected) =>
        Assert.Equal(expected, MacNetConfig.Netmask(prefix));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ConfigureInterface_Address_Mtu_Up()
    {
        var cmds = MacNetConfig.ConfigureCommands("utun7", IPAddress.Parse("100.64.3.4"), "100.64.0.0/16");
        Assert.Equal(3, cmds.Count);
        Assert.Equal(("ifconfig", "utun7 inet 100.64.3.4 255.255.0.0"), cmds[0]);
        Assert.Equal(("ifconfig", "utun7 mtu 1400"), cmds[1]);
        Assert.Equal(("ifconfig", "utun7 up"), cmds[2]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void FullTunnel_Is_The_1_Split_Plus_A_Server_Escape_Route()
    {
        var overlayIp = IPAddress.Parse("100.64.3.4");
        var cmds = MacNetConfig.FullTunnelCommands("utun7", IPAddress.Parse("203.0.113.10"), IPAddress.Parse("192.168.1.1"), overlayIp);
        Assert.Equal(3, cmds.Count);
        // The escape lands BEFORE the /1 pair (#177): a failed /1 add can never leave the control path in its own tunnel.
        Assert.Equal(("route", "add -host 203.0.113.10 192.168.1.1"), cmds[0]);
        Assert.Equal(("route", "add -net 0.0.0.0/1 100.64.3.4"), cmds[1]);
        Assert.Equal(("route", "add -net 128.0.0.0/1 100.64.3.4"), cmds[2]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void FullTunnel_Without_A_Gateway_Skips_The_Escape_Route()
    {
        var cmds = MacNetConfig.FullTunnelCommands("utun7", IPAddress.Parse("203.0.113.10"), gw: null, IPAddress.Parse("100.64.3.4"));
        Assert.Equal(2, cmds.Count);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void FullTunnel_Skips_Lan_Bypass_For_A_DirectlyConnected_Subnet()
    {
        // macOS 27 regression: a gateway route for the on-link LAN subnet replaced the connected route and made the
        // gateway resolve through itself — the LAN, DNS and the server escape all failed with ENETUNREACH.
        var overlayIp = IPAddress.Parse("100.64.3.4");
        var cmds = MacNetConfig.FullTunnelCommands("utun7", IPAddress.Parse("203.0.113.10"), IPAddress.Parse("192.168.1.1"), overlayIp,
            ["192.168.1.0/24", "10.0.0.0/8"], directlyConnected: ["192.168.1.0/24"]);
        Assert.DoesNotContain(cmds, c => c.Args.Contains("192.168.1.0/24", StringComparison.Ordinal)); // connected route already beats /1
        Assert.Contains(("route", "add -net 10.0.0.0/8 192.168.1.1"), cmds); // a non-direct local CIDR still gets its bypass
        Assert.Equal(("route", "add -host 203.0.113.10 192.168.1.1"), cmds[1]); // bypass first, then the escape, then the /1s
        Assert.Equal(("route", "add -net 0.0.0.0/1 100.64.3.4"), cmds[2]);
        Assert.Equal(("route", "add -net 128.0.0.0/1 100.64.3.4"), cmds[3]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LanBypassTargets_Skip_Only_Cidrs_Covered_By_A_DirectlyConnected_Subnet()
    {
        Assert.Equal(
            ["192.168.0.0/16", "10.0.0.0/8"],
            MacNetConfig.LanBypassTargets(
                ["192.168.1.0/24", "192.168.1.0/25", "192.168.0.0/16", " 10.0.0.0/8 ", ""],
                ["192.168.1.0/24"]));
        Assert.Equal(["192.168.1.0/24"], MacNetConfig.LanBypassTargets(["192.168.1.0/24"], directlyConnected: null));
        Assert.Empty(MacNetConfig.LanBypassTargets(null, ["192.168.1.0/24"]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_Skips_DirectlyConnected_Lan_Cidrs_And_Removes_Indirect_Bypasses()
    {
        var cmds = MacNetConfig.TeardownCommands(IPAddress.Parse("203.0.113.10"), ["192.168.1.0/24", "10.0.0.0/8"], ["192.168.1.0/24"]);
        Assert.DoesNotContain(cmds, c => c.Args.Contains("192.168.1.0/24", StringComparison.Ordinal)); // never delete the live connected route
        Assert.Contains(("route", "delete -net 10.0.0.0/8"), cmds);
        Assert.Contains(("route", "delete -host 203.0.113.10"), cmds);
        Assert.Contains(("route", "delete -net 0.0.0.0/1"), cmds);
        Assert.Contains(("route", "delete -net 128.0.0.0/1"), cmds);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Physical_Lan_Interface_Filter_Excludes_Utun_And_Tunnels()
    {
        Assert.True(MacProbe.IsPhysicalLanInterface("en0", NetworkInterfaceType.Ethernet, OperationalStatus.Up));
        Assert.True(MacProbe.IsPhysicalLanInterface("bridge100", NetworkInterfaceType.Ethernet, OperationalStatus.Up));
        Assert.False(MacProbe.IsPhysicalLanInterface("utun0", NetworkInterfaceType.Unknown, OperationalStatus.Up)); // macOS reports utun as Unknown
        Assert.False(MacProbe.IsPhysicalLanInterface("utun4", NetworkInterfaceType.Ethernet, OperationalStatus.Up));
        Assert.False(MacProbe.IsPhysicalLanInterface("idnet0", NetworkInterfaceType.Tunnel, OperationalStatus.Up));
        Assert.False(MacProbe.IsPhysicalLanInterface("lo0", NetworkInterfaceType.Loopback, OperationalStatus.Up));
        Assert.False(MacProbe.IsPhysicalLanInterface("en1", NetworkInterfaceType.Ethernet, OperationalStatus.Down));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_With_Server_Removes_The_Escape_Route_Too()
    {
        var cmds = MacNetConfig.TeardownCommands(IPAddress.Parse("203.0.113.10"));
        Assert.Equal(5, cmds.Count); // spec #639: the v6 /1 twins delete with the v4 pair — absent reads as success
        Assert.Equal(("route", "delete -host 203.0.113.10"), cmds[0]);
        Assert.Equal(("route", "delete -net 0.0.0.0/1"), cmds[1]);
        Assert.Equal(("route", "delete -net 128.0.0.0/1"), cmds[2]);
        Assert.Equal(("route", "-inet6 delete -net ::/1"), cmds[3]);
        Assert.Equal(("route", "-inet6 delete -net 8000::/1"), cmds[4]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_Without_Server_Only_Flushes_The_1_Defaults_Both_Families()
    {
        var cmds = MacNetConfig.TeardownCommands(null);
        Assert.Equal(4, cmds.Count); // the /1 pair of each family — spec #639's v6 twins are unconditional (a v4-only session never installed them; the quiet delete reads as success)
        Assert.Equal(("route", "delete -net 0.0.0.0/1"), cmds[0]);
        Assert.Equal(("route", "delete -net 128.0.0.0/1"), cmds[1]);
        Assert.Equal(("route", "-inet6 delete -net ::/1"), cmds[2]);
        Assert.Equal(("route", "-inet6 delete -net 8000::/1"), cmds[3]);
    }

    // ---- local exit node: per-destination host routes (plan local-exit-node) ------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Direct_Host_Route_Carves_Out_Via_The_Physical_Gateway() =>
        Assert.Equal("add -host 198.51.100.7 192.168.1.1", MacNetConfig.DirectHostRouteCommand(IPAddress.Parse("198.51.100.7"), IPAddress.Parse("192.168.1.1")));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tunnel_Host_Route_Goes_Through_The_Overlay_Address_Not_An_Interface_Name() =>
        Assert.Equal("add -host 198.51.100.7 100.64.3.4", MacNetConfig.TunnelHostRouteCommand(IPAddress.Parse("198.51.100.7"), IPAddress.Parse("100.64.3.4"))); // macOS 26 route(8): gateways are addresses

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tunnel_Prefix_Route_Sends_A_Whole_Cidr_Through_The_Overlay_Address() =>
        Assert.Equal("add -net 203.0.113.0/24 100.64.3.4", MacNetConfig.TunnelPrefixRouteCommand("203.0.113.0/24", IPAddress.Parse("100.64.3.4"))); // issue #622: the -net form of the /32 tunnel route — the CIDR's prefix length beats the /1 halves by longest-prefix alone

    // ---- exit node: the WAN interface behind the default route (plan desktop-platform-parity) ------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Parse_Interface_Reads_The_Route_Get_Output() =>
        Assert.Equal("en0", MacNetConfig.ParseInterface("""
            destination: default
                 mask: 0x0
              gateway: 192.168.1.1
             interface: en0
            !if_flags: <UP,BROADCAST,RUNNING,SIMPLEX,MULTICAST>
                src: 192.168.1.42
             priority: 0
            """)); // route(8) indents its fields — the parser trims before matching

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Parse_Interface_Returns_Null_When_Absent()
    {
        Assert.Null(MacNetConfig.ParseInterface("")); // no output at all (route failed, offline host)
        Assert.Null(MacNetConfig.ParseInterface("""
            destination: default
                 mask: 0x0
              gateway: 192.168.1.1
            """)); // a truncated dump without the interface line — refuse rather than guess an uplink for NAT onto
    }
}
