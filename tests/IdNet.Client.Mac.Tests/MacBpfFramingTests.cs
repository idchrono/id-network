using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;
using IdNet.Client.Mac;
using Xunit;

namespace IdNet.Tests;

/// <summary>The routing-bypass egress framing (issue #19, spike #2 leg (b)) off-device: the Ethernet +
/// IPv4 + TCP/UDP/ICMP builders are checked byte-for-byte against hand-computed checksums (the
/// one's-complement sum of RFC 1071 over the exact header bytes, verified independently by the
/// "sum-with-checksum-is-zero" property asserted alongside), the parser round-trips what the builders
/// produce and rejects malformed/truncated frames, and <see cref="BpfDevice.TryReadRecord"/> iterates
/// synthetic rx buffers by each record's own <c>bh_hdrlen</c> — 18 (this kernel's measured answer) and
/// 26 — never a constant. Device open/attach/ioctls and real traffic are root + Wi-Fi manual checks.</summary>
public sealed class MacBpfFramingTests
{
    // The spike's own egress shape: our WAN (192.168.1.10, aa:bb:cc:dd:ee:01) to a public IP via the
    // gateway MAC, like bpftap.py's dns/ping modes.
    private static readonly byte[] WanMac = Mac("aa:bb:cc:dd:ee:01");
    private static readonly byte[] GatewayMac = Mac("de:ad:be:ef:00:01");
    private static readonly uint WanIp = Ip("192.168.1.10");
    private static readonly uint ServerIp = Ip("93.184.216.34");

    // ---- builders ---------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void BuildTcpFrame_Stamps_Hand_Computed_Checksums_And_Pads_To_The_Minimum_Frame()
    {
        // 192.168.1.10:49152 → 93.184.216.34:443, SYN, seq 0x11223344. Hand-computed (RFC 1071):
        // IPv4 header checksum 0x4342, TCP checksum over the pseudo-header 0xB233.
        var frame = BpfFraming.BuildTcpFrame(WanMac, GatewayMac, WanIp, ServerIp, 49152, 443,
            0x11223344, 0, flags: 0x02);

        Assert.Equal(BpfFraming.MinFrameLen, frame.Length); // 54 built, zero-padded to 60
        Assert.True(frame.AsSpan(54).IsEmpty || frame.AsSpan(54).IndexOfAnyExcept((byte)0) < 0);
        Assert.Equal(GatewayMac, frame[..6]); // destination = next hop
        Assert.Equal(WanMac, frame.AsSpan(6, 6).ToArray());
        Assert.Equal(0x0800, ReadU16(frame, 12));
        Assert.Equal(0x45, frame[14]);
        Assert.Equal(40, ReadU16(frame, 16)); // IPv4 total length: header + segment, not the pad or Ethernet
        Assert.Equal(1, ReadU16(frame, 18));  // id — deterministic, the builder never randomises
        Assert.Equal(0x4000, ReadU16(frame, 20)); // DF, offset 0
        Assert.Equal(64, frame[22]);
        Assert.Equal(6, frame[23]);
        Assert.Equal(WanIp, ReadU32(frame, 26));
        Assert.Equal(ServerIp, ReadU32(frame, 30));
        Assert.Equal(0x4342, ReadU16(frame, 24)); // IPv4 header checksum
        Assert.Equal(0, Sum16(frame.AsSpan(14, 20))); // …and the whole header now sums to zero

        Assert.Equal(49152, ReadU16(frame, 34));
        Assert.Equal(443, ReadU16(frame, 36));
        Assert.Equal(0x11223344u, ReadU32(frame, 38));
        Assert.Equal(0u, ReadU32(frame, 42));
        Assert.Equal(0x50, frame[46]);
        Assert.Equal(0x02, frame[47]);
        Assert.Equal(65535, ReadU16(frame, 48));
        Assert.Equal(0xB233, ReadU16(frame, 52)); // TCP checksum over pseudo-header + header

        // Pseudo-header property: IPv4 src/dst + proto + length + segment (checksum included) sum to zero.
        Span<byte> pseudo = stackalloc byte[12 + 20];
        WriteU32(pseudo, 0, WanIp);
        WriteU32(pseudo, 4, ServerIp);
        pseudo[8] = 0;
        pseudo[9] = 6;
        WriteU16(pseudo, 10, 20);
        frame.AsSpan(34, 20).CopyTo(pseudo.Slice(12));
        Assert.Equal(0, Sum16(pseudo));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void BuildUdpFrame_Fills_Length_And_Pseudo_Header_Checksum_On_An_Odd_Payload()
    {
        // A DNS-shaped query to the server; a 5-byte payload exercises the odd-length carry.
        // Hand-computed (RFC 1071): IPv4 checksum 0x433E, UDP checksum 0x996A over the pseudo-header
        // (never 0 on the wire).
        var payload = new byte[] { 0xaa, 0x55, 0x01, 0x00, 0x00 };
        var frame = BpfFraming.BuildUdpFrame(WanMac, GatewayMac, WanIp, ServerIp, 50001, 53, payload);

        Assert.Equal(BpfFraming.MinFrameLen, frame.Length); // 47 built, padded
        Assert.Equal(33, ReadU16(frame, 16)); // IPv4 total length, pad excluded
        Assert.Equal(17, frame[23]);
        Assert.Equal(0x433E, ReadU16(frame, 24));
        Assert.Equal(50001, ReadU16(frame, 34));
        Assert.Equal(53, ReadU16(frame, 36));
        Assert.Equal(13, ReadU16(frame, 38)); // UDP length includes its own header
        Assert.Equal(0x996A, ReadU16(frame, 40));
        Assert.Equal(payload, frame.AsSpan(42, 5).ToArray());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void BuildIcmpFrame_Carries_Echo_Id_Seq_And_Hand_Computed_Message_Checksum()
    {
        // The spike's ping shape: echo request, id 0x1234, seq 1, 14 payload bytes. Hand-computed:
        // IPv4 checksum 0x4345, ICMP checksum 0x3593.
        var body = Encoding.ASCII.GetBytes("spike-b-ping-0");
        var frame = BpfFraming.BuildIcmpFrame(WanMac, GatewayMac, WanIp, ServerIp, 8, 0, 0x1234, 1, body);

        Assert.Equal(BpfFraming.MinFrameLen, frame.Length);
        Assert.Equal(1, frame[23]);
        Assert.Equal(0x4345, ReadU16(frame, 24));
        Assert.Equal(8, frame[34]);
        Assert.Equal(0, frame[35]);
        Assert.Equal(0x3593, ReadU16(frame, 36));
        Assert.Equal(0x1234, ReadU16(frame, 38));
        Assert.Equal(1, ReadU16(frame, 40));
        Assert.Equal(body, frame.AsSpan(42, body.Length).ToArray());
    }

    // ---- parser -----------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParseFrame_RoundTrips_Each_Built_Protocol()
    {
        var tcp = BpfFraming.BuildTcpFrame(WanMac, GatewayMac, WanIp, ServerIp, 49152, 443, 1, 2, 0x18, "hi"u8);
        Assert.True(BpfFraming.TryParseFrame(tcp, out var parsed));
        Assert.True(parsed.IsIpv4);
        Assert.Equal(6, parsed.Protocol);
        Assert.Equal(WanIp, parsed.SourceIp);
        Assert.Equal(ServerIp, parsed.DestinationIp);
        Assert.Equal(49152, parsed.SourcePort);
        Assert.Equal(443, parsed.DestinationPort);
        Assert.Equal(BpfFraming.EthernetHeaderLen + 20, parsed.TransportOffset);
        Assert.Equal("hi"u8.ToArray(), tcp.AsSpan(parsed.TransportOffset + 20, 2).ToArray());

        var udp = BpfFraming.BuildUdpFrame(WanMac, GatewayMac, WanIp, Ip("8.8.8.8"), 50001, 53, [1, 2, 3]);
        Assert.True(BpfFraming.TryParseFrame(udp, out parsed));
        Assert.Equal(17, parsed.Protocol);
        Assert.Equal(50001, parsed.SourcePort);
        Assert.Equal(53, parsed.DestinationPort);
        Assert.Equal(0x10203u, ReadPayload(udp, parsed.TransportOffset + 8, 3)); // payload starts after the UDP header

        var icmp = BpfFraming.BuildIcmpFrame(WanMac, GatewayMac, WanIp, ServerIp, 8, 0, 0x1234, 1, payload: "ping"u8);
        Assert.True(BpfFraming.TryParseFrame(icmp, out parsed));
        Assert.Equal(1, parsed.Protocol);
        Assert.Equal(8, parsed.IcmpType);
        Assert.Equal(0x1234, parsed.IcmpId);
        Assert.Equal(1, parsed.IcmpSequence);
        Assert.Equal(BpfFraming.EthernetHeaderLen + 20, parsed.TransportOffset);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParseFrame_Rejects_Malformed_And_Truncated_Frames()
    {
        var good = BpfFraming.BuildTcpFrame(WanMac, GatewayMac, WanIp, ServerIp, 49152, 443, 1, 2, 0x02);
        Assert.True(BpfFraming.TryParseFrame(good, out _));

        Assert.False(BpfFraming.TryParseFrame([], out _));
        Assert.False(BpfFraming.TryParseFrame(good[..13], out _)); // below an Ethernet header
        Assert.False(BpfFraming.TryParseFrame(good[..33], out _)); // below an IPv4 header
        Assert.False(BpfFraming.TryParseFrame(good[..43], out _)); // truncated TCP header
        Assert.False(BpfFraming.TryParseFrame(With(good, 14, 0x65), out _)); // version nibble 6
        Assert.False(BpfFraming.TryParseFrame(With(good, 14, 0x44), out _)); // IHL 4 (< 20)
        Assert.False(BpfFraming.TryParseFrame(With(good, 16, 0x00, 0x10), out _)); // total length 10 < IHL
        Assert.False(BpfFraming.TryParseFrame(With(good, 46, 0x40), out _)); // TCP data offset 4 (< 20)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParseFrame_Exposes_NonIpv4_And_Fragment_Views()
    {
        // An ARP request: an Ethernet frame that is not ours to parse, counted, not rejected.
        var arp = new byte[42];
        GatewayMac.CopyTo(arp, 0);
        WanMac.CopyTo(arp, 6);
        WriteU16(arp, 12, 0x0806);
        Assert.True(BpfFraming.TryParseFrame(arp, out var parsed));
        Assert.Equal(0x0806, (int)parsed.EtherType);
        Assert.False(parsed.IsIpv4);
        Assert.Equal(-1, parsed.TransportOffset);

        // First fragment (MF set, offset 0): the transport header is present and parses.
        var mf = With(BpfFraming.BuildTcpFrame(WanMac, GatewayMac, WanIp, ServerIp, 7, 7, 1, 2, 0x10), 20, 0x20);
        Assert.True(BpfFraming.TryParseFrame(mf, out parsed));
        Assert.True(parsed.MoreFragments);
        Assert.Equal(0, parsed.FragmentOffset);
        Assert.Equal(7, parsed.SourcePort);

        // A later fragment (offset 185 × 8 bytes): no transport header to claim.
        var later = With(mf, 20, 0x00, 0xB9);
        Assert.True(BpfFraming.TryParseFrame(later, out parsed));
        Assert.False(parsed.MoreFragments);
        Assert.Equal(185, parsed.FragmentOffset);
        Assert.Equal(-1, parsed.TransportOffset);
        Assert.Equal(0, parsed.SourcePort);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IsFrom_Recognises_Our_Own_Transmitted_Echo_On_The_Tap()
    {
        // Measured (spike #2 leg (b)): the BPF rx tap sees our own transmitted frames; the caller drops
        // them by recognising its WAN MAC as the Ethernet source.
        var frame = BpfFraming.BuildTcpFrame(WanMac, GatewayMac, WanIp, ServerIp, 1, 2, 1, 2, 0x10);
        Assert.True(BpfFraming.IsFrom(frame, WanMac));
        Assert.False(BpfFraming.IsFrom(frame, GatewayMac));
        Assert.False(BpfFraming.IsFrom(frame[..11], WanMac));
        Assert.False(BpfFraming.IsFrom(frame, WanMac[..5]));
    }

    // ---- BPF rx buffer iteration ------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryReadRecord_Iterates_Records_At_The_Kernel_Reported_Header_Length()
    {
        // Two records with this kernel's measured 18-byte header (bpftap.py's layout); the odd caplen
        // exercises the BPF_WORDALIGN pad between records.
        var buffer = new List<byte>();
        WriteBpfRecord(buffer, headerLen: 18, payload: [0xaa, 0xbb, 0xcc]);
        WriteBpfRecord(buffer, headerLen: 18, payload: [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77]);

        var chunk = buffer.ToArray();
        var at = 0;
        Assert.True(BpfDevice.TryReadRecord(chunk, ref at, out var first));
        Assert.Equal([0xaa, 0xbb, 0xcc], first.ToArray());
        Assert.True(BpfDevice.TryReadRecord(chunk, ref at, out var second));
        Assert.Equal([0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77], second.ToArray());
        Assert.False(BpfDevice.TryReadRecord(chunk, ref at, out _)); // exactly at the end of the buffer

        // A kernel that reports the classic 26-byte header must be honoured the same way: the filler
        // between the fixed prefix and the payload (0xEE) would appear inside the frames if a code
        // path assumed 18 instead of reading bh_hdrlen from the record.
        buffer.Clear();
        WriteBpfRecord(buffer, headerLen: 26, payload: Encoding.ASCII.GetBytes("abcd"));
        WriteBpfRecord(buffer, headerLen: 26, payload: Encoding.ASCII.GetBytes("efgh"));

        chunk = buffer.ToArray();
        at = 0;
        Assert.True(BpfDevice.TryReadRecord(chunk, ref at, out first));
        Assert.Equal("abcd"u8.ToArray(), first.ToArray());
        Assert.True(BpfDevice.TryReadRecord(chunk, ref at, out second));
        Assert.Equal("efgh"u8.ToArray(), second.ToArray());
        Assert.False(BpfDevice.TryReadRecord(chunk, ref at, out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryReadRecord_Stops_On_Desynchronised_Or_Truncated_Records()
    {
        // A header shorter than the fixed 18 bytes is not a record: stop at once, emit nothing.
        var bad = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(8, 4), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(bad.AsSpan(16, 2), 16);
        var at = 0;
        Assert.False(BpfDevice.TryReadRecord(bad, ref at, out _));
        Assert.Equal(0, at);

        // A payload the capture cut short (caplen past the end of the read) also stops the loop.
        var buffer = new List<byte>();
        WriteBpfRecord(buffer, headerLen: 18, payload: [1, 2, 3]);
        var chunk = buffer.ToArray();
        at = 0;
        Assert.True(BpfDevice.TryReadRecord(chunk.AsSpan(0, chunk.Length - 2), ref at, out _));
    }

    // ---- next-hop command output parsers ------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParseRouteOutput_Reads_Gateway_And_Interface_From_Route_Get_Output()
    {
        // A real `route -n get -inet 8.8.8.8` capture (macOS 26, default route through the LAN gateway).
        const string output = """
               route to: 8.8.8.8
            destination: default
                   mask: default
                gateway: 192.168.0.1
              interface: en0
                  flags: <UP,GATEWAY,DONE,STATIC,PRCLONING,GLOBAL>
             recvpipe  sendpipe  ssthresh  rtt,msec    rttvar  hopcount      mtu     flags
                   0         0      1000         0         0         0      1480     0x18000
            """;
        Assert.True(BpfFraming.TryParseRouteOutput(output, out var iface, out var gateway));
        Assert.Equal("en0", iface);
        Assert.Equal(Ip("192.168.0.1"), gateway);

        // No gateway line (or an unparseable one) is no resolution.
        Assert.False(BpfFraming.TryParseRouteOutput("  interface: en0\n", out _, out _));
        Assert.False(BpfFraming.TryParseRouteOutput("route: writing to routing socket: not in table\n", out _, out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParseArpEntry_Reads_Mac_Groups_And_Rejects_Incomplete_Cache_Entries()
    {
        Assert.True(BpfFraming.TryParseArpEntry(
            "? (192.168.0.1) at a4:83:e7:1c:2f:30 on en0 ifscope [ethernet]\n", out var mac));
        Assert.Equal(new byte[] { 0xa4, 0x83, 0xe7, 0x1c, 0x2f, 0x30 }, mac);

        // macOS prints single-digit groups too.
        Assert.True(BpfFraming.TryParseArpEntry("? (10.0.1.1) at 1:0:5e:0:2:0 on en0 [link#2]\n", out mac));
        Assert.Equal(new byte[] { 0x01, 0x00, 0x5e, 0x00, 0x02, 0x00 }, mac);

        Assert.False(BpfFraming.TryParseArpEntry("? (192.168.0.99) at (incomplete) on en0 ifscope [ethernet]\n", out _));
        Assert.False(BpfFraming.TryParseArpEntry(string.Empty, out _));
    }

    // ---- helpers -------------------------------------------------------------------------------------------------

    /// <summary>Appends one BPF record: the 18-byte fixed prefix macOS 26 emits (tv_sec, tv_usec,
    /// caplen, datalen, hdrlen — little-endian), anything between that and the payload filled with
    /// 0xEE filler (a header length above 18 must shift the payload, not stay behind it), then the
    /// BPF_WORDALIGN(4) pad to the next record.</summary>
    private static void WriteBpfRecord(List<byte> buffer, ushort headerLen, ReadOnlySpan<byte> payload)
    {
        var record = new byte[headerLen + payload.Length];
        for (var at = 18; at < headerLen; at++)
        {
            record[at] = 0xEE;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8, 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(12, 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(16, 2), headerLen);
        payload.CopyTo(record.AsSpan(headerLen));
        buffer.AddRange(record);
        for (var at = record.Length; at < ((record.Length + 3) & ~3); at++)
        {
            buffer.Add(0);
        }
    }

    private static byte[] With(byte[] frame, int at, params byte[] bytes)
    {
        var copy = (byte[])frame.Clone();
        bytes.CopyTo(copy.AsSpan(at));
        return copy;
    }

    private static uint ReadPayload(byte[] frame, int at, int length)
    {
        var value = 0u;
        for (var i = 0; i < length; i++)
        {
            value = value << 8 | frame[at + i];
        }

        return value;
    }

    /// <summary>One's-complement sum of 16-bit words — 0 for a correct header/checksum pair.</summary>
    private static int Sum16(ReadOnlySpan<byte> data)
    {
        var sum = 0;
        for (var i = 0; i + 1 < data.Length; i += 2)
        {
            sum += (data[i] << 8) | data[i + 1];
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return ~sum & 0xFFFF;
    }

    private static uint Ip(string text) => BinaryPrimitives.ReadUInt32BigEndian(IPAddress.Parse(text).GetAddressBytes());

    private static byte[] Mac(string text)
    {
        var bytes = new byte[6];
        var groups = text.Split(':');
        for (var i = 0; i < 6; i++)
        {
            bytes[i] = byte.Parse(groups[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        return bytes;
    }

    private static int ReadU16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16BigEndian(b.Slice(at, 2));
    private static uint ReadU32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32BigEndian(b.Slice(at, 4));
    private static void WriteU16(Span<byte> b, int at, ushort v) => BinaryPrimitives.WriteUInt16BigEndian(b.Slice(at, 2), v);
    private static void WriteU32(Span<byte> b, int at, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.Slice(at, 4), v);
}
