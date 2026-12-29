using IdNet.Client.Windows;

namespace IdNet.Tests;

/// <summary>The pure filter seam of Windows system-DNS detection (plan system-dns #167), the Windows half of the
/// divided SystemDnsDetectionTests (spec #621): every reported address is a valid plain forwarder entry
/// (loopback/any/IPv6 never survive) and carries a source label.</summary>
public class SystemDnsDetectionTests
{
    // ---- Windows: interface filter ------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Windows_Filter_Without_Usable_Servers_Is_Empty() =>
        Assert.Empty(WindowsSystemDns.Filter([("Loopback Pseudo-Interface 1", true, ["127.0.0.1", "::1"]), ("TAP", true, ["0.0.0.0"])]));
}
