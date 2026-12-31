using System.Net;
using Xunit;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;

namespace IdNet.Tests;

/// <summary>The raw IPv4/UDP codec (IpV4 + UdpOverIpv4) extracted from MeshNode for the DNS tunnel path — pure
/// packet logic, verified without any node or socket.</summary>
public class IpPacketTests
{
    // v4 header (IHL=5): DF set, TTL 64, proto UDP(17); then the 8-byte UDP header; payload last. Addresses are 10.0.0.x.
    private static byte[] UdpPacket(byte srcIpLast, byte dstIpLast, int srcPort, int dstPort, byte udpLen, byte[] payload)
    {
        var pkt = new byte[28 + payload.Length]; // IP header (20) + UDP header (8) + payload
        pkt[0] = 0x45;
        pkt[2] = (byte)((20 + payload.Length) >> 8); pkt[3] = (byte)(20 + payload.Length); // total length
        pkt[6] = 0x40; // DF
        pkt[8] = 64;   // TTL
        pkt[9] = 17;   // UDP
        pkt[12] = 10; pkt[13] = 0; pkt[14] = 0; pkt[15] = srcIpLast;
        pkt[16] = 10; pkt[17] = 0; pkt[18] = 0; pkt[19] = dstIpLast;
        pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
        pkt[22] = (byte)(dstPort >> 8); pkt[23] = (byte)dstPort;
        pkt[24] = (byte)(udpLen >> 8); pkt[25] = (byte)udpLen; // length field under test control
        payload.CopyTo(pkt.AsSpan(28));
        return pkt;
    }

    private static byte[] TcpPacket(int dstPort, int proto = 6) =>
    [0x45, 0, 0, 32, 0, 0, 0, 0, 64, (byte)proto, 0, 0, 192, 0, 2, 1, 198, 51, 100, 1, 0x13, 88, (byte)(dstPort >> 8), (byte)dstPort];

    // ---- IpV4.Destination ---------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Destination_Reads_The_Dst_Address_Of_A_V4_Packet()
        => Assert.Equal(IPAddress.Parse("10.0.0.9"), IpV4.Destination(UdpPacket(1, 9, 53, 40000, 28, new byte[8])));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(6)] // IPv6 version nibble
    public void Destination_Rejects_Non_V4_Packets(int versionNibble)
    {
        var pkt = UdpPacket(1, 2, 53, 40000, 28, new byte[8]);
        pkt[0] = (byte)((versionNibble << 4) | 5); // keep IHL=5 so only the version gate trips
        Assert.Null(IpV4.Destination(pkt));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Destination_Rejects_A_Short_Packet() => Assert.Null(IpV4.Destination(new byte[19]));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Destination_Rejects_An_Ihl_Below_The_Minimum_Header()
    {
        var pkt = UdpPacket(1, 2, 53, 40000, 28, new byte[8]);
        pkt[0] = 0x41; // IHL=1 -> garbage header size
        Assert.Null(IpV4.Destination(pkt));
    }

    // ---- IpV4.DstPort: gone with #361's per-peer access rules — the engine no longer reads a packet's
    // destination port (TryFlow/FlowKey keep their own DstPort for the app-flow identity, tested below) ----

    // ---- IpV4.TryFlow (plan traffic-rules-app-groups) ---------------------------------------

    /// <summary>192.0.2.10:<paramref name="srcPort"/> → 198.51.100.20:<paramref name="dstPort"/> over <paramref name="proto"/>, with
    /// <paramref name="optionWords"/> 4-byte option words in the header (IHL = 5 + words) and an 8-byte transport stub behind them.</summary>
    private static byte[] FlowPacket(int proto, int srcPort, int dstPort, int optionWords = 0)
    {
        var ihl = 20 + optionWords * 4;
        var pkt = new byte[ihl + 8];
        pkt[0] = (byte)(0x40 | (ihl / 4));
        pkt[2] = (byte)(pkt.Length >> 8); pkt[3] = (byte)pkt.Length; // total length
        pkt[6] = 0x40; // DF — not a fragment
        pkt[8] = 64;   // TTL
        pkt[9] = (byte)proto;
        pkt[12] = 192; pkt[13] = 0; pkt[14] = 2; pkt[15] = 10;
        pkt[16] = 198; pkt[17] = 51; pkt[18] = 100; pkt[19] = 20;
        pkt.AsSpan(20, ihl - 20).Fill(0x01); // NOP options: a parser that ignores IHL would read 0x0101 as both ports
        pkt[ihl] = (byte)(srcPort >> 8); pkt[ihl + 1] = (byte)srcPort;
        pkt[ihl + 2] = (byte)(dstPort >> 8); pkt[ihl + 3] = (byte)dstPort;
        return pkt;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryFlow_Reads_A_Tcp_Flow()
    {
        Assert.True(IpV4.TryFlow(FlowPacket(6, 51234, 443), out var flow));
        Assert.Equal(new FlowKey(6, 0xC000020Au, 51234, 0xC6336414u, 443), flow); // addresses big-endian: the first octet is the top byte
        Assert.Equal(Ipv4Cidr.ToUInt32(IPAddress.Parse("192.0.2.10")), flow.SrcIp);     // the same form the subnet matcher uses…
        Assert.Equal(IPAddress.Parse("198.51.100.20"), Ipv4Cidr.FromUInt32(flow.DstIp)); // …and its inverse gives the address back
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0)]  // IHL 5
    [InlineData(1)]  // IHL 6 — one option word
    [InlineData(10)] // IHL 15 — the 60-byte maximum
    public void TryFlow_Reads_A_Udp_Flow_Behind_The_Real_Header_Length(int optionWords)
    {
        Assert.True(IpV4.TryFlow(FlowPacket(17, 40000, 53, optionWords), out var flow));
        Assert.Equal(new FlowKey(17, 0xC000020Au, 40000, 0xC6336414u, 53), flow); // the ports behind the options, not the 0x0101 filler
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryFlow_Reads_The_First_Fragment_Which_Still_Carries_The_Transport_Header()
    {
        var pkt = FlowPacket(17, 40000, 4500);
        pkt[6] = 0x20; // MF set, fragment offset 0
        Assert.True(IpV4.TryFlow(pkt, out var flow));
        Assert.Equal(40000, flow.SrcPort);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(1)]  // ICMP — no transport ports
    [InlineData(2)]  // IGMP
    [InlineData(47)] // GRE
    public void TryFlow_Rejects_Protocols_Without_Ports(int proto)
    {
        Assert.False(IpV4.TryFlow(FlowPacket(proto, 40000, 443), out var flow));
        Assert.Equal(default, flow);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryFlow_Rejects_An_Ipv6_Packet()
    {
        var pkt = FlowPacket(6, 40000, 443);
        pkt[0] = 0x65; // IPv6 version nibble, IHL bits left sane so only the version gate trips
        Assert.False(IpV4.TryFlow(pkt, out _));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0, 19)] // shorter than the base header
    [InlineData(0, 23)] // the dst port is cut off
    [InlineData(1, 26)] // the packet ends inside the options — the ports were never reached
    public void TryFlow_Rejects_A_Truncated_Packet(int optionWords, int length) =>
        Assert.False(IpV4.TryFlow(FlowPacket(6, 40000, 443, optionWords).AsSpan(0, length), out _));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryFlow_Rejects_An_Ihl_Below_The_Minimum_Header()
    {
        var pkt = FlowPacket(6, 40000, 443);
        pkt[0] = 0x41; // IHL=1
        Assert.False(IpV4.TryFlow(pkt, out _));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0x00, 0x01)] // offset 1 (8 bytes), no flags
    [InlineData(0x20, 0xB9)] // MF set, offset 185 — a middle fragment
    [InlineData(0x1F, 0xFF)] // the largest offset — the last bits of the field
    public void TryFlow_Rejects_A_Non_First_Fragment(int flagsAndOffsetHigh, int offsetLow) // its "ports" would be payload bytes
    {
        var pkt = FlowPacket(17, 40000, 53);
        pkt[6] = (byte)flagsAndOffsetHigh; pkt[7] = (byte)offsetLow;
        Assert.False(IpV4.TryFlow(pkt, out _));
    }

    // ---- IpV4.IsUdpDnsQuery (plan gateway-doh-dns) -------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IsUdpDnsQuery_Matches_A_Udp_Dest_Port_53_Packet() => Assert.True(IpV4.IsUdpDnsQuery(UdpPacket(1, 2, 40000, 53, 28, new byte[8])));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IsUdpDnsQuery_Rejects_Tcp_Port_53() => Assert.False(IpV4.IsUdpDnsQuery(TcpPacket(53))); // TCP/53 steering is out of scope for now

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(1)]  // ICMP — no transport port at all
    public void IsUdpDnsQuery_Rejects_Non_Udp_Protocols(int proto) => Assert.False(IpV4.IsUdpDnsQuery(TcpPacket(53, proto)));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IsUdpDnsQuery_Rejects_A_Different_Port() => Assert.False(IpV4.IsUdpDnsQuery(UdpPacket(1, 2, 40000, 54, 28, new byte[8])));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IsUdpDnsQuery_Rejects_A_Fragmented_Packet() // a non-first fragment carries no transport ports — we cannot tell what it is
    {
        var pkt = UdpPacket(1, 2, 40000, 53, 28, new byte[8]);
        pkt[7] = 1; // fragment offset != 0 (flags/offset field at bytes 6-7)
        Assert.False(IpV4.IsUdpDnsQuery(pkt));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IsUdpDnsQuery_Rejects_A_Short_Packet() => Assert.False(IpV4.IsUdpDnsQuery(new byte[20])); // no room for the transport header's ports

    // ---- IpV4.RewriteDestination (plan gateway-doh-dns) ---------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void RewriteDestination_Replaces_The_Dst_And_Keeps_Everything_Else()
    {
        var payload = new byte[] { 1, 2, 3 };
        var pkt = UdpOverIpv4.Build(IPAddress.Parse("10.64.9.9"), IPAddress.Parse("8.8.8.8"), 40000, 53, payload);

        Assert.True(IpV4.RewriteDestination(pkt.AsSpan(), IPAddress.Parse("100.64.7.2")));
        Assert.Equal(IPAddress.Parse("100.64.7.2"), new IPAddress(pkt.AsSpan(16, 4))); // dst moved…
        Assert.Equal(IPAddress.Parse("10.64.9.9"), new IPAddress(pkt.AsSpan(12, 4)));  // …source untouched (replies must match the resolver socket)

        UdpOverIpv4.TryParse(pkt, out _, out var srcPort, out var dstPort, out var parsed);
        Assert.Equal(40000, srcPort);   // ports preserved — no port rewriting: a reply returns to :53's peer on the same socket
        Assert.Equal(53, dstPort);      // …and still addressed at DNS (the gateway answers on 53)
        Assert.Equal(payload, parsed.ToArray()); // payload byte-identical
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void RewriteDestination_Recomputes_A_Valid_Ip_Checksum()
    {
        var pkt = UdpOverIpv4.Build(IPAddress.Parse("10.64.9.9"), IPAddress.Parse("8.8.8.8"), 40000, 53, [9]);

        Assert.True(IpV4.RewriteDestination(pkt.AsSpan(), IPAddress.Parse("203.0.113.7")));
        uint sum = 0; // one's-complement over the whole IP header is all ones when valid (same check as Build_Produces_A_Header_Whose_Checksum_Verifies)
        for (int i = 0; i < UdpOverIpv4.IpHeaderLen; i += 2)
        {
            sum += (uint)((pkt[i] << 8) | pkt[i + 1]);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        Assert.Equal(0xFFFF, (ushort)(sum & 0xFFFF));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void RewriteDestination_Zeros_The_Udp_Checksum_Field() // a valid "no checksum" value for IPv4 — the packet stays well-formed after the rewrite
    {
        var pkt = UdpOverIpv4.Build(IPAddress.Parse("10.64.9.9"), IPAddress.Parse("8.8.8.8"), 40000, 53, [9]);
        pkt[26] = 0xAB; pkt[27] = 0xCD; // pretend it carried one

        Assert.True(IpV4.RewriteDestination(pkt.AsSpan(), IPAddress.Parse("100.64.7.2")));
        Assert.Equal(0x00, pkt[26]);
        Assert.Equal(0x00, pkt[27]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void RewriteDestination_Rejects_And_Touches_Nothing_On_A_Non_V4_Packet()
    {
        var pkt = UdpPacket(1, 2, 40000, 53, 28, new byte[8]);
        pkt[0] = 0x65; // IPv6 version nibble
        var before = (byte[])pkt.Clone();

        Assert.False(IpV4.RewriteDestination(pkt.AsSpan(), IPAddress.Parse("10.0.0.9")));
        Assert.Equal(before, pkt);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(6)] // TCP: its checksum covers the pseudo-header, so a dst rewrite would leave it wrong
    [InlineData(1)] // ICMP — anything that is not UDP
    public void RewriteDestination_Rejects_And_Touches_Nothing_On_A_Non_Udp_Packet(byte protocol)
    {
        var pkt = UdpOverIpv4.Build(IPAddress.Parse("10.64.9.9"), IPAddress.Parse("8.8.8.8"), 40000, 443, new byte[20]); // 20+20 bytes: long enough for a TCP header
        pkt[9] = protocol;
        var before = (byte[])pkt.Clone();

        Assert.False(IpV4.RewriteDestination(pkt.AsSpan(), IPAddress.Parse("100.64.7.2")));
        Assert.Equal(before, pkt);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0x00, 1)]    // fragment offset != 0 (flags/offset field at bytes 6-7)
    [InlineData(0x20, 0)]    // first fragment: offset 0 but More Fragments set — the later pieces keep the old dst
    public void RewriteDestination_Rejects_A_Fragmented_Packet(byte flags, byte offsetLow) // rewriting a fragment would produce an unparseable datagram
    {
        var pkt = UdpPacket(1, 2, 40000, 53, 28, new byte[8]);
        pkt[6] = flags; pkt[7] = offsetLow;
        var before = (byte[])pkt.Clone();

        Assert.False(IpV4.RewriteDestination(pkt.AsSpan(), IPAddress.Parse("10.0.0.9")));
        Assert.Equal(before, pkt);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void RewriteDestination_Rejects_A_Short_Packet() => Assert.False(IpV4.RewriteDestination(new byte[27].AsSpan(), IPAddress.Parse("10.0.0.9"))); // no room for the UDP header

    // ---- IpV4.IsOverlaySpace ---------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("100.64.0.5", true)]     // the default network's range
    [InlineData("100.127.255.255", true)]// top of the /10 block (second octet 127)
    [InlineData("100.63.0.1", false)]    // just below the block
    [InlineData("100.128.0.1", false)]   // just above it
    [InlineData("9.64.0.5", false)]      // first octet must be 100
    public void IsOverlaySpace_Matches_The_Cgnat_Block(string ip, bool expected) => Assert.Equal(expected, IpV4.IsOverlaySpace(IPAddress.Parse(ip)));

    // ---- UdpOverIpv4.Build -------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Build_Writes_A_Valid_V4_Udp_Header()
    {
        var payload = new byte[] { 1, 2, 3, 4 };
        var pkt = UdpOverIpv4.Build(IPAddress.Parse("10.64.0.7"), IPAddress.Parse("93.184.216.34"), 51000, 53, payload);

        Assert.Equal(0x45, pkt[0]);                       // version=4, IHL=5
        Assert.Equal(pkt.Length, (pkt[2] << 8) | pkt[3]); // total length covers header + UDP + payload
        Assert.Equal(0x40, pkt[6]);                       // DF set
        Assert.Equal(64, pkt[8]);                         // TTL
        Assert.Equal(17, pkt[9]);                         // protocol=UDP
        Assert.Equal(IPAddress.Parse("10.64.0.7"), new IPAddress(pkt.AsSpan(12, 4)));
        Assert.Equal(IPAddress.Parse("93.184.216.34"), new IPAddress(pkt.AsSpan(16, 4)));

        var srcPort = (pkt[20] << 8) | pkt[21];
        var dstPort = (pkt[22] << 8) | pkt[23];
        Assert.Equal(51000, srcPort);
        Assert.Equal(53, dstPort);

        var udpLen = (pkt[24] << 8) | pkt[25];
        Assert.Equal(UdpOverIpv4.UdpHeaderLen + payload.Length, udpLen);
        Assert.True(pkt[26] == 0 && pkt[27] == 0); // UDP checksum left zero (optional for IPv4)

        var actual = pkt.Skip(28).ToArray();
        Assert.Equal(payload, actual);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Build_Produces_A_Header_Whose_Checksum_Verifies()
    {
        var pkt = UdpOverIpv4.Build(IPAddress.Parse("10.64.0.7"), IPAddress.Parse("93.184.216.34"), 51000, 53, [9, 9]);

        // One's-complement sum over the whole IP header (checksum field included) is all ones when valid.
        uint sum = 0;
        for (int i = 0; i < UdpOverIpv4.IpHeaderLen; i += 2)
        {
            sum += (uint)((pkt[i] << 8) | pkt[i + 1]);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        Assert.Equal(0xFFFF, (ushort)(sum & 0xFFFF));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Build_Produces_A_Header_That_Fails_Verification_When_Tampered()
    {
        var pkt = UdpOverIpv4.Build(IPAddress.Parse("10.64.0.7"), IPAddress.Parse("93.184.216.34"), 51000, 53, [9, 9]);
        pkt[15] ^= 0xFF; // flip the dst address — a receiver's checksum check must now fail

        uint sum = 0;
        for (int i = 0; i < UdpOverIpv4.IpHeaderLen; i += 2)
        {
            sum += (uint)((pkt[i] << 8) | pkt[i + 1]);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        Assert.NotEqual(0xFFFF, (ushort)(sum & 0xFFFF));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Build_Then_TryParse_Roundtrips_Addresses_Ports_And_Payload()
    {
        var payload = new byte[] { 12, 34, 56 };
        var pkt = UdpOverIpv4.Build(IPAddress.Parse("10.64.9.9"), IPAddress.Parse("8.8.8.8"), 40000, 53, payload);

        Assert.True(UdpOverIpv4.TryParse(pkt, out var srcIp, out var srcPort, out var dstPort, out var parsed));
        Assert.Equal(IPAddress.Parse("10.64.9.9"), srcIp);
        Assert.Equal(40000, srcPort);
        Assert.Equal(53, dstPort);
        Assert.Equal(payload, parsed.ToArray());
    }

    // ---- UdpOverIpv4.TryParse ------------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(6)]  // TCP — not UDP
    public void TryParse_Rejects_Non_Udp_Protocols(int proto) => Assert.False(UdpOverIpv4.TryParse(TcpPacket(53, proto), out _, out _, out _, out _));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParse_Rejects_A_Short_Packet() => Assert.False(UdpOverIpv4.TryParse(new byte[27], out _, out _, out _, out _));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParse_Rejects_An_Ihl_Below_The_Minimum_Header()
    {
        var pkt = UdpPacket(1, 2, 53, 40000, 28, new byte[8]);
        pkt[0] = 0x41; // IHL=1
        Assert.False(UdpOverIpv4.TryParse(pkt, out _, out _, out _, out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParse_A_Udp_Length_Shorter_Than_Its_Header_Yields_An_Empty_Payload_Rather_Than_Throwing()
    {
        // A lying/truncated length field must surface as an empty payload: MeshNode's reply matcher relies on this
        // never throwing (it runs per TUN packet), and it then rejects the frame via MinDnsMessageBytes.
        var pkt = UdpPacket(1, 2, 40000, 53, udpLen: 4, payload: new byte[8]);

        Assert.True(UdpOverIpv4.TryParse(pkt, out _, out _, out _, out var parsed));
        Assert.True(parsed.IsEmpty);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParse_Clamps_A_Lying_Length_Field_To_What_Is_Present()
    {
        // The length field claims 100 bytes but only 8 are actually there — take what is present, never read past.
        var pkt = UdpPacket(1, 2, 40000, 53, udpLen: 100, payload: new byte[8]);

        Assert.True(UdpOverIpv4.TryParse(pkt, out _, out _, out _, out var parsed));
        Assert.Equal(8, parsed.Length);
    }

    // ---- spec #639: IpV6 — the v6 half of the raw-packet inspection ---------------------------------------------

    private static byte[] V6Packet(IPAddress src, IPAddress dst, int length = 48)
    {
        var pkt = new byte[length];
        pkt[0] = 0x60; // version 6
        src.GetAddressBytes().CopyTo(pkt.AsSpan(8, 16));
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(24, 16));
        return pkt;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void V6_Destination_Reads_The_Dst_Address_Of_A_V6_Packet() =>
        Assert.Equal(IPAddress.Parse("fd6a:f42c:9107::9"), IpV6.Destination(V6Packet(IPAddress.Parse("fd6a:f42c:9107::1"), IPAddress.Parse("fd6a:f42c:9107::9"))));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void V6_Source_Reads_The_Src_Address() =>
        Assert.Equal(IPAddress.Parse("fd6a:f42c:9107::1"), IpV6.Source(V6Packet(IPAddress.Parse("fd6a:f42c:9107::1"), IPAddress.Parse("fd6a:f42c:9107::9"))));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(4)]  // an IPv4 packet — the v6 reader refuses it
    [InlineData(5)]
    public void V6_Destination_Rejects_Non_V6_Packets(int versionNibble)
    {
        var pkt = UdpPacket(1, 2, 40000, 53, 28, new byte[8]);
        pkt[0] = (byte)(versionNibble << 4 | 5);
        Assert.Null(IpV6.Destination(pkt));
        Assert.Null(IpV6.Source(pkt));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void V6_Destination_Rejects_A_Short_Packet() =>
        Assert.Null(IpV6.Destination(V6Packet(IPAddress.IPv6Loopback, IPAddress.IPv6Loopback)[..39])); // one byte short of the fixed header

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("fd6a:f42c:9107::1", true)]   // inside the network's /48
    [InlineData("fc00::1", true)]             // the bottom of the UULA block
    [InlineData("fdff:ffff:ffff::1", true)]   // the top of fc00::/7
    [InlineData("2001:db8::1", false)]        // a global unicast — the internet, not overlay space
    [InlineData("fe80::1", false)]            // link-local
    [InlineData("::1", false)]                // loopback
    public void V6_IsOverlaySpace_Matches_The_Uula_Block(string ip, bool expected) =>
        Assert.Equal(expected, IpV6.IsOverlaySpace(IPAddress.Parse(ip)));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void V6_IsOverlaySpace_Rejects_Non_16_Byte_Addresses() =>
        Assert.False(IpV6.IsOverlaySpace(IPAddress.Parse("100.64.0.1").GetAddressBytes())); // a v4 address is never v6 overlay space
}
