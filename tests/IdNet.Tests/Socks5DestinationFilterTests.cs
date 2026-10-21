using System.Net;
using IdNet.Core.Net;

namespace IdNet.Tests;

/// <summary>The SOCKS5 egress policy: public internet only — every internal / non-routable class is denied, IPv6 forms
/// that embed an IPv4 address are judged as that IPv4 address, and the node's own (dynamic) addresses are denied.</summary>
public class Socks5DestinationFilterTests
{
    [Theory]
    // IPv4 public
    [InlineData("1.1.1.1", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("100.63.255.255", true)]   // just below CGNAT
    [InlineData("100.128.0.0", true)]      // just above CGNAT
    [InlineData("172.15.255.255", true)]   // just below 172.16/12
    [InlineData("172.32.0.0", true)]       // just above 172.16/12
    [InlineData("223.255.255.255", true)]  // last unicast before multicast
    // IPv4 denied
    [InlineData("127.0.0.1", false)]
    [InlineData("127.255.255.254", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("0.1.2.3", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("100.127.255.255", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("239.255.255.250", false)]
    [InlineData("240.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    // IPv6 public
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("2001:4860:4860::8888", true)]
    [InlineData("::ffff:1.1.1.1", true)]    // IPv4-mapped public
    // IPv6 denied
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fd12:3456::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("febf::1", false)]
    [InlineData("fec0::1", false)]
    [InlineData("ff02::1", false)]
    // IPv6 forms embedding a denied IPv4 address
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:10.1.2.3", false)]
    [InlineData("::ffff:100.64.0.5", false)]
    [InlineData("::ffff:192.168.0.1", false)]
    [InlineData("::127.0.0.1", false)]       // IPv4-compatible
    [InlineData("::10.0.0.1", false)]
    [InlineData("64:ff9b::7f00:1", false)]   // NAT64 of 127.0.0.1
    [InlineData("64:ff9b::808:808", true)]   // NAT64 of 8.8.8.8
    public void Public_Internet_Only(string address, bool allowed)
    {
        var filter = new Socks5DestinationFilter();
        Assert.Equal(allowed, filter.IsAllowed(IPAddress.Parse(address)));
        Assert.Equal(allowed, Socks5DestinationFilter.IsPublic(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("203.0.113.7", false)]          // own public IPv4
    [InlineData("::ffff:203.0.113.7", false)]   // the same as IPv4-mapped IPv6
    [InlineData("2001:db8:1::5", false)]        // own public IPv6
    [InlineData("203.0.113.8", true)]           // a neighbour is fine
    [InlineData("2001:db8:1::6", true)]
    public void Own_Addresses_Are_Denied(string address, bool allowed)
    {
        IReadOnlyCollection<IPAddress> own = [IPAddress.Parse("203.0.113.7"), IPAddress.Parse("2001:db8:1::5%3")];
        var filter = new Socks5DestinationFilter(() => own);
        Assert.Equal(allowed, filter.IsAllowed(IPAddress.Parse(address)));
    }

    [Fact]
    public void Own_Addresses_Are_Read_Live()
    {
        IReadOnlyCollection<IPAddress> own = [];
        var filter = new Socks5DestinationFilter(() => own);
        var ip = IPAddress.Parse("198.51.100.20");
        Assert.True(filter.IsAllowed(ip));

        own = [ip]; // e.g. the public IP changed
        Assert.False(filter.IsAllowed(ip));
    }

    [Fact]
    public void Test_Override_Allows_Only_What_It_Selects()
    {
        var filter = Socks5DestinationFilter.ForTests(IPAddress.IsLoopback);
        Assert.True(filter.IsAllowed(IPAddress.Loopback));
        Assert.True(filter.IsAllowed(IPAddress.Parse("::ffff:127.0.0.1")));
        Assert.False(filter.IsAllowed(IPAddress.Parse("10.0.0.1")));
        Assert.True(filter.IsAllowed(IPAddress.Parse("1.1.1.1")));
    }
}
