using IdNet.Client.Linux;

namespace IdNet.Tests;

/// <summary>The pure parse seams of Linux system-DNS detection (plan system-dns #167), the Linux half of the divided
/// SystemDnsDetectionTests (spec #621): every reported address is a valid plain forwarder entry (loopback/any/IPv6
/// never survive) and carries a source label. The process-spawning entry point (resolvectl) is exercised here only
/// through its captured outputs — real hosts are the manual checks.</summary>
public class SystemDnsDetectionTests
{
    // ---- Linux: /etc/resolv.conf -------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Resolv_Conf_Yields_Nameservers_In_Order()
    {
        var servers = LinuxSystemDns.ParseResolvConf("nameserver 192.168.1.1\nsearch lan\n# nameserver 9.9.9.9\nnameserver 8.8.8.8\n");
        Assert.Equal(new[] { "192.168.1.1", "8.8.8.8" }, servers.Select(s => s.Address)); // the commented line is noise
        Assert.All(servers, s => Assert.Equal("resolv.conf", s.Source));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Stub_Only_Resolv_Conf_Parses_Empty() // 127.0.0.53%lo is systemd-resolved's stub — not a dialable server
    {
        Assert.Empty(LinuxSystemDns.ParseResolvConf("nameserver 127.0.0.53%lo\noptions edns0\n"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Drops_IPv6_And_Duplicates_Keeps_Order()
    {
        var servers = LinuxSystemDns.ParseResolvConf("nameserver ::1\nnameserver 10.0.0.2\nnameserver 1.1.1.1\nnameserver 1.1.1.1\nnameserver fe80::1%wlan0\n");
        Assert.Equal(new[] { "10.0.0.2", "1.1.1.1" }, servers.Select(s => s.Address));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Empty_Resolv_Conf_Is_Empty() => Assert.Empty(LinuxSystemDns.ParseResolvConf(""));

    // ---- Linux: `resolvectl dns` -------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Modern_Resolvectl_Shape_Names_Links()
    {
        var servers = LinuxSystemDns.ParseResolvectl("Global:\n         ~.\nLink 2 (wlan0): 192.168.1.1 8.8.8.8\nLink 5 (p2p-dev-wlan0):\n");
        Assert.Equal(new[] { ("192.168.1.1", "wlan0"), ("8.8.8.8", "wlan0") }, servers.Select(s => (s.Address, s.Source)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Classic_Resolvectl_Shape_Names_Links()
    {
        var servers = LinuxSystemDns.ParseResolvectl("2: wlan0: 192.168.1.1\n5: p2p-dev-wlan0:\n");
        Assert.Equal(("192.168.1.1", "wlan0"), (servers.Single().Address, servers.Single().Source));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Resolvectl_Loopback_Goes_And_Duplicates_Collapse()
    {
        var servers = LinuxSystemDns.ParseResolvectl("1: lo: 127.0.0.53\n2: wlan0: 1.1.1.1 1.1.1.1 2001:4860:4860::8888\n");
        Assert.Equal(("1.1.1.1", "wlan0"), (servers.Single().Address, servers.Single().Source));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Resolvctl_Without_Any_Addresses_Is_Empty() =>
        Assert.Empty(LinuxSystemDns.ParseResolvectl("Global:\n         ~.\nLink 2 (wlan0):\n"));
}
