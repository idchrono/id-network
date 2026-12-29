using System.Net;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan internet-filter #161, the refusal half: <see cref="EgressRefusal"/> turns a blocked packet into the
/// answer the destination itself would have given — TCP gets a byte-exact RST (tuple and ports swapped, seq = the
/// request's ack, a SYN acknowledged at its own sequence + 1, RST+ACK, window 0), everything else an ICMP
/// destination-unreachable code 1 quoting the original header + 8 bytes — with every checksum verified by
/// an independent recompute here, and a shape that refuses nothing (fragments, RSTs, ICMP errors, garbage)
/// answered by silence, never by a throw into the pump.</summary>
public sealed class InternetFilterRefusalTests
{
    private static readonly IPAddress App = IPAddress.Parse("100.96.1.5");   // the session's overlay address (the TUN sees itself as the source)
    private static readonly IPAddress Public = IPAddress.Parse("93.184.216.34"); // the refused internet destination

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tcp_Syn_Is_Refused_By_A_Bit_Exact_Rst_On_Its_Own_Four_Tuple()
    {
        var syn = Packet(proto: 6, src: App, srcPort: 44567, dst: Public, dstPort: 443,
            transport: [.. Seq(0x1234_5678), .. Ack(0x0000_0000), .. TcpTail(0x02 /* SYN */)], payload: []);

        Assert.True(EgressRefusal.TryBuild(syn, out var rst));
        Assert.Equal(40, rst.Length);
        AssertIp(rst, proto: 6, src: Public, dst: App, totalLen: 40);
        AssertPort(rst, 20, 443);  // from the refused service …
        AssertPort(rst, 22, 44567); // … back to the app's ephemeral port
        Assert.Equal(0x0000_0000u, U32(rst, 24)); // seq = the request's ack — a SYN carries none, so 0
        Assert.Equal(0x1234_5679u, U32(rst, 28)); // ack = SYN seq + 1 — a SYN_SENT socket accepts the RST only once its SYN is acknowledged (RFC 793)
        Assert.Equal(0x50, rst[32]);              // data offset 5, no options
        Assert.Equal(0x14, rst[33]);              // RST + ACK
        Assert.Equal(0, (rst[34] << 8) | rst[35]); // window 0
        Assert.Equal((ushort)0, ComputeChecksum(rst.AsSpan(20, 20), pseudo: ((byte)6, Public, App))); // summing WITH the checksum field included complements to 0 — a recompute of a correct packet
        Assert.Equal((ushort)0, ComputeChecksum(rst.AsSpan(0, 20)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tcp_Syn_Retransmission_Is_Refused_Acknowledging_Its_Current_Sequence()
    {
        // The refusal acks whatever sequence the arriving SYN carries — here at the wrap edge.
        // A true retransmission resends the same one; only a new connect attempt brings a fresh one.
        var syn = Packet(proto: 6, src: App, srcPort: 44567, dst: Public, dstPort: 443,
            transport: [.. Seq(0xFFFF_FFFF), .. Ack(0x0000_0000), .. TcpTail(0x02 /* SYN */)], payload: []);

        Assert.True(EgressRefusal.TryBuild(syn, out var rst));
        Assert.Equal(40, rst.Length);
        Assert.Equal(0x0000_0000u, U32(rst, 24)); // seq = the request's ack (0 — a SYN carries none)
        Assert.Equal(0x0000_0000u, U32(rst, 28)); // ack = 0xFFFF_FFFF + 1, wrapping at 0xFFFFFFFF
        Assert.Equal(0x14, rst[33]);              // RST + ACK
        Assert.Equal((ushort)0, ComputeChecksum(rst.AsSpan(20, 20), pseudo: ((byte)6, Public, App)));
        Assert.Equal((ushort)0, ComputeChecksum(rst.AsSpan(0, 20)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tcp_Established_Packet_Rsts_With_Seq_From_Its_Ack_Number()
    {
        var data = Packet(proto: 6, src: App, srcPort: 51000, dst: Public, dstPort: 443,
            transport: [.. Seq(0x0A0B0C0D), .. Ack(0x11223344), .. TcpTail(0x10 /* ACK */, 0x0100)], payload: "GET / HTTP/1.1"u8.ToArray());

        Assert.True(EgressRefusal.TryBuild(data, out var rst));
        Assert.Equal(0x1122_3344u, U32(rst, 24)); // seq = the request's ack — exactly what the peer expects next
        Assert.Equal(0x0000_0000u, U32(rst, 28)); // ack = 0 — an established socket accepts the reset without an ack to give
        Assert.Equal(0x14, rst[33]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Udp_Datagram_Is_Refused_By_Icmp_Admin_Prohibited_Quoting_Header_Plus_Eight_Bytes()
    {
        var payload = new byte[64]; // longer than the 8 quoted bytes: the quote must be clamped to header + 8
        new Random(7).NextBytes(payload);
        var udp = Packet(proto: 17, src: App, srcPort: 51001, dst: Public, dstPort: 5353,
            transport: [0x00, 0x48, 0x00, 0x00 /* length 72, checksum 0 */, .. payload], payload: []);

        Assert.True(EgressRefusal.TryBuild(udp, out var icmp));
        Assert.Equal(20 + 8 + 28, icmp.Length); // IP + ICMP header + (20-byte original header + 8 payload bytes)
        AssertIp(icmp, proto: 1, src: Public, dst: App, totalLen: icmp.Length);
        Assert.Equal(3, icmp[20]); // destination unreachable …
        Assert.Equal(1, icmp[21]); // … administratively prohibited — the honest "filtered", not "no route"
        Assert.Equal(0, icmp[24] | icmp[25] | icmp[26] | icmp[27]); // unused
        Assert.Equal(udp.AsSpan(0, 28).ToArray(), icmp.Skip(28).Take(28).ToArray()); // the exact quote: original IP header + 8 bytes
        Assert.Equal((ushort)0, ComputeChecksum(icmp.AsSpan(20, icmp.Length - 20)));
        Assert.Equal((ushort)0, ComputeChecksum(icmp.AsSpan(0, 20)));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData((byte)1)]  // ICMP echo request — ping gets "Admin prohibited"
    [InlineData((byte)47)] // GRE — the rule-3 "every other protocol" leg
    [InlineData((byte)50)] // ESP
    public void Non_Tcp_Transportable_Packets_Get_Admin_Prohibited(byte proto)
    {
        var body = new byte[12];
        body[0] = (byte)(proto == 1 ? 8 : 0); // an ICMP echo request type when protocol 1
        var pkt = Packet(proto, src: App, srcPort: 0, dst: Public, dstPort: 0, transport: body, payload: []);

        Assert.True(EgressRefusal.TryBuild(pkt, out var icmp));
        Assert.Equal(1, icmp[21]);
        Assert.Equal(pkt.AsSpan(0, 20).ToArray(), icmp.Skip(28).Take(20).ToArray()); // quotes its own header
        Assert.Equal((ushort)0, ComputeChecksum(icmp.AsSpan(20)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Garbage_Is_Skipped_In_Silence()
    {
        var junkCases = new List<byte[]>
        {
            Array.Empty<byte>(), // empty
            new byte[19],        // short of a base header
            new byte[] { 0x60 }, // IPv6 — this layer speaks IPv4 only
            new byte[20],        // all-zero header: version 0 is not IPv4
        };
        foreach (var junk in junkCases)
        {
            Assert.False(EgressRefusal.TryBuild(junk, out _));
            var written = 0;
            EgressRefusal.ReplyTo(junk, _ => written++); // and the sink path never throws, never writes
            Assert.Equal(0, written);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Transport_Header_Truncated_Mid_Seq_Is_Skipped()
    {
        var syn = Packet(6, App, 1, Public, 2, transport: new byte[16], payload: []);
        Assert.False(EgressRefusal.TryBuild(syn.AsSpan(0, 39), out _)); // real IPv4 header, TCP header cut mid-seq — refuse honestly
        Assert.False(EgressRefusal.TryBuild(syn.AsSpan(0, 20), out _)); // no transport bytes at all
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Fragments_Resets_And_Icmp_Errors_Are_Never_Answered()
    {
        var moreFrags = Packet(6, App, 1, Public, 2, transport: new byte[16], payload: []);
        moreFrags[6] = 0x20; // more-fragments
        Assert.False(EgressRefusal.TryBuild(moreFrags, out _));

        var tail = Packet(6, App, 1, Public, 2, transport: new byte[16], payload: []);
        tail[7] = 0x01; // non-zero fragment offset — no ports of its own to answer for
        Assert.False(EgressRefusal.TryBuild(tail, out _));

        var rstIn = Packet(6, App, 1, Public, 2, transport: TcpTail(0x04 /* RST */), payload: []);
        Assert.False(EgressRefusal.TryBuild(rstIn, out _)); // a refusal-refusal is a loop

        var unreachable = Packet(1, App, 0, Public, 0, transport: [3, 1, 0, 0, 0, 0, 0, 0], payload: new byte[28]); // an ICMP error
        Assert.False(EgressRefusal.TryBuild(unreachable, out _)); // RFC 792: never answer an error with an error
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ReplyTo_Writes_The_Built_Packet_Once()
    {
        var syn = Packet(6, App, 44567, Public, 443, transport: [.. Seq(1), .. Ack(0), .. TcpTail(0x02)], payload: []);
        var writes = new List<byte[]>();
        EgressRefusal.ReplyTo(syn, writes.Add);
        Assert.Single(writes);
        Assert.Equal(40, writes[0].Length);
    }

    // ---- helpers --------------------------------------------------------------------------------------------------------

    /// <summary>An IPv4 packet with an IHL-5 header (id 1, DF, TTL 64 — the shape the total is written from, not asserted).
    /// For TCP/UDP the two port words are laid down here, <paramref name="transport"/> continuing the transport header
    /// right after them (seq/ack/flags for TCP, length/checksum for UDP), then the payload.</summary>
    private static byte[] Packet(byte proto, IPAddress src, int srcPort, IPAddress dst, int dstPort, byte[] transport, byte[] payload)
    {
        var ports = proto is 6 or 17 ? 4 : 0;
        var pkt = new byte[20 + ports + transport.Length + payload.Length];
        pkt[0] = 0x45;
        pkt[2] = (byte)(pkt.Length >> 8); pkt[3] = (byte)pkt.Length;
        pkt[8] = 64;
        pkt[9] = proto;
        src.GetAddressBytes().CopyTo(pkt, 12);
        dst.GetAddressBytes().CopyTo(pkt, 16);
        if (ports > 0)
        {
            pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
            pkt[22] = (byte)(dstPort >> 8); pkt[23] = (byte)dstPort;
        }

        transport.CopyTo(pkt, 20 + ports);
        payload.CopyTo(pkt, 20 + ports + transport.Length);
        return pkt;
    }

    private static byte[] Seq(uint v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];

    private static byte[] Ack(uint v) => Seq(v);

    /// <summary>The rest of a TCP header after ports/seq/ack: data offset, flags, window, checksum (0 — the builder fills
    /// its own), urgent — 8 bytes that complete the 20.</summary>
    private static byte[] TcpTail(byte flags, int window = 0xFFFF) => [0x50, flags, (byte)(window >> 8), (byte)window, 0, 0, 0, 0];

    private static void AssertIp(byte[] pkt, byte proto, IPAddress src, IPAddress dst, int totalLen)
    {
        Assert.Equal(0x45, pkt[0]);
        Assert.Equal(totalLen, (pkt[2] << 8) | pkt[3]);
        Assert.Equal(64, pkt[8]);
        Assert.Equal(proto, pkt[9]);
        Assert.Equal(src.GetAddressBytes(), pkt.Skip(12).Take(4).ToArray());
        Assert.Equal(dst.GetAddressBytes(), pkt.Skip(16).Take(4).ToArray());
    }

    private static void AssertPort(byte[] pkt, int at, int port) => Assert.Equal(port, (pkt[at] << 8) | pkt[at + 1]);

    private static uint U32(byte[] pkt, int at) => (uint)((pkt[at] << 24) | (pkt[at + 1] << 16) | (pkt[at + 2] << 8) | pkt[at + 3]);

    /// <summary>An independent RFC 1071 recompute — big-endian 16-bit words, fold, complement; with the transport
    /// pseudo-header (protocol + segment length over the two addresses) when <paramref name="pseudo"/> is given.</summary>
    private static ushort ComputeChecksum(ReadOnlySpan<byte> bytes, (byte Proto, IPAddress Src, IPAddress Dst)? pseudo = null)
    {
        uint sum = 0;
        if (pseudo is { } p)
        {
            var s = p.Src.GetAddressBytes();
            var d = p.Dst.GetAddressBytes();
            for (var i = 0; i < 4; i += 2)
            {
                sum += (uint)((s[i] << 8) | s[i + 1]);
                sum += (uint)((d[i] << 8) | d[i + 1]);
            }

            sum += p.Proto;
            sum += (uint)bytes.Length;
        }

        for (var i = 0; i + 1 < bytes.Length; i += 2)
        {
            sum += (uint)((bytes[i] << 8) | bytes[i + 1]);
        }

        if ((bytes.Length & 1) != 0)
        {
            sum += (uint)(bytes[^1] << 8);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)~sum;
    }
}
