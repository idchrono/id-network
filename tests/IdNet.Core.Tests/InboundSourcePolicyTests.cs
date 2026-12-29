using System.Net;
using IdNet.Core.Mesh;
using Xunit;

namespace IdNet.Tests;

/// <summary>The inbound source-IP anti-spoofing table, cell by cell: which inner
/// sources a decrypted packet from peer P may carry, for a regular peer and for a gateway, plus the IPv6 pass-through
/// and the malformed-header cases.</summary>
public class InboundSourcePolicyTests
{
    private static readonly IPAddress PeerIp = IPAddress.Parse("100.64.0.7");

    /// <summary>A minimal IPv4 header (version 4, the given IHL) from <paramref name="src"/> to an overlay destination.</summary>
    private static byte[] V4(string src, int ihl = 5, int length = 28)
    {
        var pkt = new byte[length];
        pkt[0] = (byte)(0x40 | ihl);
        IPAddress.Parse(src).GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        IPAddress.Parse("100.64.0.1").GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        return pkt;
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(false)]
    [InlineData(true)]
    public void The_Peers_Own_Overlay_Ip_Is_Allowed(bool gateway) =>
        Assert.Equal(InboundSourceVerdict.Allow, InboundSourcePolicy.Evaluate(V4("100.64.0.7"), PeerIp, gateway));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("100.64.0.9", false)]   // another member of the same /16
    [InlineData("100.64.0.9", true)]    // gateways may not claim another member either
    [InlineData("100.65.3.4", false)]   // a named network's /24 elsewhere in the /10
    [InlineData("100.127.255.255", true)] // the top of the /10
    [InlineData("100.64.0.0", false)]   // the bottom of the /10
    public void Another_Overlay_Address_Is_Dropped_As_Spoofed_For_Everyone(string src, bool gateway) =>
        Assert.Equal(InboundSourceVerdict.DropSpoofedOverlay, InboundSourcePolicy.Evaluate(V4(src), PeerIp, gateway));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("8.8.8.8")]
    [InlineData("192.168.50.7")]
    [InlineData("100.63.255.255")] // just below the /10 — not overlay space
    [InlineData("100.128.0.0")]    // just above the /10
    [InlineData("0.0.0.0")]
    public void A_Foreign_Source_Is_Dropped_From_A_Regular_Peer(string src) =>
        Assert.Equal(InboundSourceVerdict.DropForeignSource, InboundSourcePolicy.Evaluate(V4(src), PeerIp, peerIsGateway: false));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("8.8.8.8")]       // an internet reply through an exit node
    [InlineData("192.168.50.7")]  // a LAN reply through a LAN-advertising gateway
    [InlineData("100.128.0.0")]
    public void A_Foreign_Source_Is_Allowed_From_A_Gateway(string src) =>
        Assert.Equal(InboundSourceVerdict.Allow, InboundSourcePolicy.Evaluate(V4(src), PeerIp, peerIsGateway: true));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("100.64.0.7", false)]
    [InlineData("8.8.8.8", true)]
    public void A_Peer_Without_An_Overlay_Ip_Is_Unknown(string src, bool gateway) =>
        Assert.Equal(InboundSourceVerdict.DropUnknownPeer, InboundSourcePolicy.Evaluate(V4(src), null, gateway));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Non_IPv4_Peer_Address_Is_Treated_As_Unknown() =>
        Assert.Equal(InboundSourceVerdict.DropUnknownPeer, InboundSourcePolicy.Evaluate(V4("100.64.0.7"), IPAddress.IPv6Loopback, peerIsGateway: false));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(false)]
    [InlineData(true)]
    public void IPv6_Passes_Unchanged(bool gateway)
    {
        var pkt = new byte[40];
        pkt[0] = 0x60;
        Assert.Equal(InboundSourceVerdict.Allow, InboundSourcePolicy.Evaluate(pkt, PeerIp, gateway));
        Assert.Equal(InboundSourceVerdict.Allow, InboundSourcePolicy.Evaluate(pkt, null, gateway)); // v6 never consults the peer's overlay IP
        Assert.Equal(InboundSourceVerdict.Allow, InboundSourcePolicy.Evaluate([0x60], PeerIp, gateway)); // nor its length — exactly as before
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(19)] // one byte short of the base header
    [InlineData(1)]
    public void A_Truncated_IPv4_Packet_Is_Malformed(int length) =>
        Assert.Equal(InboundSourceVerdict.DropMalformed, InboundSourcePolicy.Evaluate(V4("100.64.0.7", length: Math.Max(length, 20))[..length], PeerIp, peerIsGateway: true));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0)]
    [InlineData(4)]  // IHL below the 5-word minimum
    [InlineData(15)] // 60-byte header claimed in a 28-byte packet
    public void A_Bad_IHL_Is_Malformed(int ihl) =>
        Assert.Equal(InboundSourceVerdict.DropMalformed, InboundSourcePolicy.Evaluate(V4("100.64.0.7", ihl), PeerIp, peerIsGateway: true));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Header_With_Options_That_Fits_Is_Evaluated_Normally() =>
        Assert.Equal(InboundSourceVerdict.Allow, InboundSourcePolicy.Evaluate(V4("100.64.0.7", ihl: 6, length: 24), PeerIp, peerIsGateway: false));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0x00)]
    [InlineData(0x55)] // version 5
    [InlineData(0xF5)]
    public void Other_Ip_Versions_Are_Malformed(byte first)
    {
        var pkt = V4("100.64.0.7");
        pkt[0] = first;
        Assert.Equal(InboundSourceVerdict.DropMalformed, InboundSourcePolicy.Evaluate(pkt, PeerIp, peerIsGateway: true));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Empty_Packet_Is_Malformed() =>
        Assert.Equal(InboundSourceVerdict.DropMalformed, InboundSourcePolicy.Evaluate([], PeerIp, peerIsGateway: true));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void DescribeSource_Reads_The_IPv4_Source_Or_Says_Unknown()
    {
        Assert.Equal("100.64.0.9", InboundSourcePolicy.DescribeSource(V4("100.64.0.9")));
        Assert.Equal("?", InboundSourcePolicy.DescribeSource(new byte[10]));
        var v6 = new byte[40];
        v6[0] = 0x60;
        Assert.Equal("?", InboundSourcePolicy.DescribeSource(v6));
    }
}
