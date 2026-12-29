using IdNet.Client.Mac;

namespace IdNet.Tests;

/// <summary>The pure parse seam of macOS system-DNS detection (plan system-dns #167), the macOS half of the divided
/// SystemDnsDetectionTests (spec #621): every reported address is a valid plain forwarder entry (loopback/any/IPv6
/// never survive) and carries a source label. The process-spawning entry point (scutil --dns) is exercised here only
/// through its captured outputs — real hosts are the manual checks.</summary>
public class SystemDnsDetectionTests
{
    // ---- macOS: `scutil --dns` ----------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Mac_Scutil_Interface_May_Come_After_The_Nameservers()
    {
        var servers = MacSystemDns.ParseScutil("resolver #1\n  nameserver[0] : 10.9.9.1\n  if_index : 9 (utun5)\n");
        Assert.Equal(("10.9.9.1", "utun5"), (servers.Single().Address, servers.Single().Source));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Mac_Scutil_Without_Interface_Falls_Back_To_A_Plain_Source()
    {
        var servers = MacSystemDns.ParseScutil("resolver #1\n  nameserver[0] : 10.0.0.53\n");
        Assert.Equal(("10.0.0.53", "macOS"), (servers.Single().Address, servers.Single().Source));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Mac_Empty_Scutil_Output_Is_Empty() => Assert.Empty(MacSystemDns.ParseScutil(""));
}
