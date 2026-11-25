using System.Net;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>The generic IPv4 CIDR helper (the parse half of the retired advertised-LAN feature, renamed by #180):
/// strict grammar, canonical form, containment. The advertised-only policy gate (prefix floor, overlay-overlap refusal)
/// died with the feature and is deliberately not ported.</summary>
public sealed class Ipv4CidrTests
{
    [Fact]
    public void Parse_Masks_Host_Bits_To_The_Canonical_Network()
    {
        Assert.True(Ipv4Cidr.TryParse("192.168.50.7/24", out var p)); // a host address is accepted and normalized…
        Assert.Equal("192.168.50.0/24", p.Cidr);                     // …so ".7/24" and ".0/24" are one subnet everywhere (store, filter, kernel)

        var ip = Ipv4Cidr.ToUInt32(IPAddress.Parse("192.168.50.200"));
        Assert.True(Ipv4Cidr.Contains(p, ip));
        Assert.False(Ipv4Cidr.Contains(p, Ipv4Cidr.ToUInt32(IPAddress.Parse("192.168.51.1")))); // the next subnet is outside

        var big = Ipv4Cidr.TryParse("10.0.0.0/8", out var p8);
        Assert.True(big);
        Assert.True(Ipv4Cidr.Contains(p8, Ipv4Cidr.ToUInt32(IPAddress.Parse("10.255.9.9")))); // /8 spans the whole first octet
    }

    [Theory]
    [InlineData("192.168.50")]        // bare IP — no explicit prefix is not an unambiguous CIDR here
    [InlineData("192.168.50./24")]    // malformed address
    [InlineData("300.1.1.1/24")]      // octet out-of-range
    [InlineData("192.168.50.7/33")]   // prefix out-of-range
    [InlineData("2001:db8::/32")]     // IPv6 never was
    [InlineData("192.168.1.0/24/8")]  // more than one slash
    [InlineData("1.2.3.4/+8")]        // #270: a signed prefix is not the grammar — int.TryParse's sign tolerance is closed
    [InlineData("1.2.3.4/ 8")]        // #270: whitespace padding inside the CIDR (the whole-string Trim ran first)
    [InlineData("1.2.3.4/٨")]         // #270: an Arabic-Indic digit is a culture digit, not an ASCII digit
    [InlineData("1.2.3.4/-0")]        // #270: negative zero is still a sign
    public void Parse_Rejects_Values_Outside_The_Acceptable_Form(string raw) => Assert.False(Ipv4Cidr.TryParse(raw, out _));

    [Fact]
    public void Slash_Zero_Is_Canonical_And_Matches_Every_Address()
    {
        // #270: ~0u << 32 is ~0u (C# shifts are mod-32), so Netmask(0) once made /0 the ONE address 1.2.3.4.
        Assert.True(Ipv4Cidr.TryParse("1.2.3.4/0", out var p));
        Assert.Equal("0.0.0.0/0", p.Cidr);
        Assert.Equal(0u, p.Network);
        Assert.Equal(0, p.PrefixLen);
        foreach (var addr in new[] { "0.0.0.0", "1.2.3.4", "10.65.2.1", "255.255.255.255" })
        {
            Assert.True(Ipv4Cidr.Contains(p, Ipv4Cidr.ToUInt32(IPAddress.Parse(addr)))); // the default route covers everything
        }
    }

    [Fact]
    public void UInt_Roundtrips_The_Address_Bytes()
    {
        var ip = IPAddress.Parse("203.0.113.77");
        Assert.Equal(ip, Ipv4Cidr.FromUInt32(Ipv4Cidr.ToUInt32(ip)));
        Assert.Equal(0xCB00714Du, Ipv4Cidr.ToUInt32(ip)); // big-endian: the first octet is the most significant byte
    }
}
