using System.Net;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan #221 (shared with #220): the ONE private-destination table a plain-http URL may target. Every range
/// edge, the IPv6 rules (only ::1 as IPv6; an IPv4-mapped literal is judged as the IPv4 it carries), the bracketed
/// URL spelling and the literal name localhost — no resolution, no guessing.</summary>
public class IpPrivacyTests
{
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.254")]   // whole 127.0.0.0/8 is loopback
    [InlineData("10.0.0.53")]         // 10/8
    [InlineData("10.255.255.255")]
    [InlineData("172.16.0.1")]        // 172.16/12 edges
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.10")]      // 192.168/16
    [InlineData("169.254.1.1")]       // link-local
    [InlineData("100.64.0.1")]        // CGNAT lower edge — the mesh overlay lives here
    [InlineData("100.127.255.255")]   // CGNAT upper edge (100.64.0.0/10)
    [InlineData("::ffff:10.0.0.1")]       // IPv4-mapped forms are judged as the IPv4 they carry (#220 rule)
    public void IsPrivateAddress_accepts_every_allowed_range(string ip) =>
        Assert.True(IpPrivacy.IsPrivateAddress(IPAddress.Parse(ip)));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("8.8.8.8")]           // public DNS
    [InlineData("203.0.113.53")]      // the spec's documentation-space public address
    [InlineData("0.0.0.0")]           // unspecified is not a destination
    [InlineData("100.63.255.255")]    // just below the CGNAT block
    [InlineData("100.128.0.1")]       // just above it
    [InlineData("172.15.0.1")]        // just below 172.16/12
    [InlineData("172.32.0.1")]        // just above it
    [InlineData("169.253.9.9")]       // just below link-local
    [InlineData("224.0.0.1")]         // multicast
    [InlineData("255.255.255.255")]   // broadcast
    public void IsPrivateAddress_rejects_everything_else_v4(string ip) =>
        Assert.False(IpPrivacy.IsPrivateAddress(IPAddress.Parse(ip)));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("::1")]               // the one IPv6 address admitted
    public void IsPrivateAddress_accepts_ipv6_loopback(string ip) =>
        Assert.True(IpPrivacy.IsPrivateAddress(IPAddress.Parse(ip)));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("2001:4860:4860::8888")] // public IPv6 DNS
    [InlineData("fe80::1")]               // IPv6 link-local is NOT on the allowed table
    [InlineData("fc00::5")]               // ULA stays out too
    [InlineData("::ffff:8.8.8.8")]        // a mapped PUBLIC address stays public through the mapping
    public void IsPrivateAddress_rejects_other_ipv6(string ip) =>
        Assert.False(IpPrivacy.IsPrivateAddress(IPAddress.Parse(ip)));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]              // URL hosts arrive lowercased; the name matches any case anyway
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.10")]
    [InlineData("100.64.0.1")]
    [InlineData("[::1]")]                     // Uri.Host spells IPv6 bracketed — the brackets are the URL's, not the address
    [InlineData("[::ffff:10.0.0.1]")]         // …and a bracketed IPv4-mapped literal is judged as the IPv4 it carries
    public void IsPrivateHost_accepts_localhost_and_private_literals(string host) =>
        Assert.True(IpPrivacy.IsPrivateHost(host));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("dns.example.com")]        // hostnames are never resolved — not trusted over cleartext
    [InlineData("203.0.113.53")]
    [InlineData("8.8.8.8")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("")]
    public void IsPrivateHost_rejects_everything_else(string host) =>
        Assert.False(IpPrivacy.IsPrivateHost(host));
}
