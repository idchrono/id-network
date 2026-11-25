using IdNet.Client.Linux;
using IdNet.Client.Mac;
using IdNet.Client.Platform;
using IdNet.Client.Windows;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure parse/filter seams of system-DNS detection (plan system-dns #167): the three OS helpers share the
/// rule that every reported address is a valid plain forwarder entry (loopback/any/IPv6 never survive) and carry a
/// source label. The process-spawning entry points (resolvectl/scutil) are exercised here only through their captured
/// outputs — real hosts are the manual checks.</summary>
public class SystemDnsDetectionTests
{
    // ---- Linux: /etc/resolv.conf -------------------------------------------------------------------------------

    [Fact]
    public void Linux_Resolv_Conf_Yields_Nameservers_In_Order()
    {
        var servers = LinuxSystemDns.ParseResolvConf("nameserver 192.168.1.1\nsearch lan\n# nameserver 9.9.9.9\nnameserver 8.8.8.8\n");
        Assert.Equal(new[] { "192.168.1.1", "8.8.8.8" }, servers.Select(s => s.Address)); // the commented line is noise
        Assert.All(servers, s => Assert.Equal("resolv.conf", s.Source));
    }

    [Fact]
    public void Linux_Stub_Only_Resolv_Conf_Parses_Empty() // 127.0.0.53%lo is systemd-resolved's stub — not a dialable server
    {
        Assert.Empty(LinuxSystemDns.ParseResolvConf("nameserver 127.0.0.53%lo\noptions edns0\n"));
    }

    [Fact]
    public void Linux_Drops_IPv6_And_Duplicates_Keeps_Order()
    {
        var servers = LinuxSystemDns.ParseResolvConf("nameserver ::1\nnameserver 10.0.0.2\nnameserver 1.1.1.1\nnameserver 1.1.1.1\nnameserver fe80::1%wlan0\n");
        Assert.Equal(new[] { "10.0.0.2", "1.1.1.1" }, servers.Select(s => s.Address));
    }

    [Fact]
    public void Linux_Empty_Resolv_Conf_Is_Empty() => Assert.Empty(LinuxSystemDns.ParseResolvConf(""));

    // ---- Linux: `resolvectl dns` -------------------------------------------------------------------------------

    [Fact]
    public void Linux_Modern_Resolvectl_Shape_Names_Links()
    {
        var servers = LinuxSystemDns.ParseResolvectl("Global:\n         ~.\nLink 2 (wlan0): 192.168.1.1 8.8.8.8\nLink 5 (p2p-dev-wlan0):\n");
        Assert.Equal(new[] { ("192.168.1.1", "wlan0"), ("8.8.8.8", "wlan0") }, servers.Select(s => (s.Address, s.Source)));
    }

    [Fact]
    public void Linux_Classic_Resolvectl_Shape_Names_Links()
    {
        var servers = LinuxSystemDns.ParseResolvectl("2: wlan0: 192.168.1.1\n5: p2p-dev-wlan0:\n");
        Assert.Equal(("192.168.1.1", "wlan0"), (servers.Single().Address, servers.Single().Source));
    }

    [Fact]
    public void Linux_Resolvectl_Loopback_Goes_And_Duplicates_Collapse()
    {
        var servers = LinuxSystemDns.ParseResolvectl("1: lo: 127.0.0.53\n2: wlan0: 1.1.1.1 1.1.1.1 2001:4860:4860::8888\n");
        Assert.Equal(("1.1.1.1", "wlan0"), (servers.Single().Address, servers.Single().Source));
    }

    [Fact]
    public void Linux_Resolvctl_Without_Any_Addresses_Is_Empty() =>
        Assert.Empty(LinuxSystemDns.ParseResolvectl("Global:\n         ~.\nLink 2 (wlan0):\n"));

    // ---- macOS: `scutil --dns` ----------------------------------------------------------------------------------

    [Fact]
    public void Mac_Scutil_Resolvers_Keep_Their_Interface_And_Loopback_Goes()
    {
        var servers = MacSystemDns.ParseScutil("""
            DNS configuration:
            resolver #1
                nameserver[0] : 192.168.1.1
                if_index : 4 (en0)
                timeout : 30
            resolver #2
                nameserver[0] : 127.0.0.1
                if_index : 1 (lo0)
            resolver #3
                nameserver[0] : 8.8.8.8
                nameserver[1] : 2001:4860:4860::8888
                if_index : 4 (en0)
            """);
        Assert.Equal(new[] { ("192.168.1.1", "en0"), ("8.8.8.8", "en0") }, servers.Select(s => (s.Address, s.Source)));
    }

    [Fact]
    public void Mac_Scutil_Interface_May_Come_After_The_Nameservers()
    {
        var servers = MacSystemDns.ParseScutil("resolver #1\n  nameserver[0] : 10.9.9.1\n  if_index : 9 (utun5)\n");
        Assert.Equal(("10.9.9.1", "utun5"), (servers.Single().Address, servers.Single().Source));
    }

    [Fact]
    public void Mac_Scutil_Without_Interface_Falls_Back_To_A_Plain_Source()
    {
        var servers = MacSystemDns.ParseScutil("resolver #1\n  nameserver[0] : 10.0.0.53\n");
        Assert.Equal(("10.0.0.53", "macOS"), (servers.Single().Address, servers.Single().Source));
    }

    [Fact]
    public void Mac_Empty_Scutil_Output_Is_Empty() => Assert.Empty(MacSystemDns.ParseScutil(""));

    // ---- Windows: interface filter ------------------------------------------------------------------------------

    [Fact]
    public void Windows_Filter_Keeps_Up_Interfaces_Plain_Servers_In_Order()
    {
        var servers = WindowsSystemDns.Filter(
        [
            ("Wi-Fi", true, ["192.168.1.1", "127.0.0.53", "8.8.8.8", "192.168.1.1", "2001:4860:4860::8888"]), // loopback = the live-session marker alias; IPv6 is not a forwarder
            ("Ethernet (disconnected)", false, ["10.0.0.1"]),
            ("vEthernet (WSL)", true, ["172.31.16.1"]),
        ]);
        Assert.Equal(new[] { ("192.168.1.1", "Wi-Fi"), ("8.8.8.8", "Wi-Fi"), ("172.31.16.1", "vEthernet (WSL)") },
            servers.Select(s => (s.Address, s.Source)));
    }

    [Fact]
    public void Windows_Filter_Without_Usable_Servers_Is_Empty() =>
        Assert.Empty(WindowsSystemDns.Filter([("Loopback Pseudo-Interface 1", true, ["127.0.0.1", "::1"]), ("TAP", true, ["0.0.0.0"])]));

    [Fact]
    public void No_Platform_Knows_Nothing() => Assert.Empty(((IClientPlatform)NoClientPlatform.Instance).DetectSystemDns()); // the seam's default answer (DIM — reached through the interface)
}
