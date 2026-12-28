using IdNet.Client.OpenWrt;
using Xunit;

namespace IdNet.Tests;

/// <summary>The OpenWrt WAN-resolver detection parsers (spec #380, Approach §3): pure functions over captured
/// <c>/tmp/resolv.conf.auto</c> text and <c>ubus call network.interface.wan status</c> JSON. The contract is the
/// system-dns #167 one: every returned address is a storable plain forwarder entry (loopback/any/IPv6 out — never
/// dnsmasq's own stub, or the chain loops), deduped in order, and malformed input reads as the honest empty list.</summary>
public class OpenWrtSystemDnsTests
{
    [Fact]
    public void ResolvConfAuto_Reads_Nameservers_And_Filters_Loopback_Any_And_V6()
    {
        const string content =
            "# netifd WAN resolvers\n" +
            "nameserver 1.2.3.4\n" +
            "nameserver 5.6.7.8\n" +
            "nameserver 127.0.0.1\n" +   // dnsmasq's loopback stub — never report it (loop avoidance)
            "nameserver 0.0.0.0\n" +
            "nameserver ::1\n" +
            "nameserver 1.2.3.4\n";      // dedupe

        var servers = OpenWrtSystemDns.ParseResolvConfAuto(content);
        Assert.Equal(["1.2.3.4", "5.6.7.8"], servers.Select(s => s.Address));
        Assert.All(servers, s => Assert.Equal("resolv.conf.auto", s.Source));
    }

    [Fact]
    public void ResolvConfAuto_Strips_The_Zone_Suffix()
    {
        var servers = OpenWrtSystemDns.ParseResolvConfAuto("nameserver 1.2.3.4%eth0\n");
        Assert.Equal(["1.2.3.4"], servers.Select(s => s.Address));
    }

    [Fact]
    public void ResolvConfAuto_All_Loopback_Is_Empty() =>
        Assert.Empty(OpenWrtSystemDns.ParseResolvConfAuto("nameserver 127.0.0.1\nnameserver 127.0.0.53\n"));

    [Fact]
    public void Ubus_Status_Reads_Dns_Server_Arrays_And_Filters_Loopback()
    {
        const string json =
            "{\"device\":\"eth0\",\"up\":true,\"dns-server\":[\"1.2.3.4\",\"127.0.0.1\",\"8.8.8.8\"]," +
            "\"inactive\":{\"dns-server\":[\"9.9.9.9\"]}}";

        var servers = OpenWrtSystemDns.ParseUbusDns(json);
        Assert.Equal(["1.2.3.4", "8.8.8.8", "9.9.9.9"], servers.Select(s => s.Address));
        Assert.All(servers, s => Assert.Equal("wan (ubus)", s.Source));
    }

    [Fact]
    public void Ubus_Status_Dedupes_Across_Arrays()
    {
        const string json = "{\"dns-server\":[\"1.2.3.4\"],\"inactive\":{\"dns-server\":[\"1.2.3.4\",\"5.6.7.8\"]}}";
        Assert.Equal(["1.2.3.4", "5.6.7.8"], OpenWrtSystemDns.ParseUbusDns(json).Select(s => s.Address));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{")]
    [InlineData("{\"dns-server\":\"1.2.3.4\"}")] // a string, not an array — nothing to read
    public void Ubus_Garbage_Is_Empty(string json) => Assert.Empty(OpenWrtSystemDns.ParseUbusDns(json));
}
