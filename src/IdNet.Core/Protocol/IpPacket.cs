using System.Buffers.Binary;
using System.Net;
using IdNet.Core.Mesh;

namespace IdNet.Core.Protocol;

/// <summary>Pure raw-packet inspection for IPv4 — no node state, so the mesh data plane and the DNS tunnel
/// forwarding share one implementation. The version gate below enforces IPv4; the mesh's v6 half reads through
/// <see cref="IpV6"/> (spec #639, dual-stack overlay) — the two share no parsing.</summary>
public static class IpV4
{
    /// <summary>The destination IPv4 of a raw IP packet. The dst address sits at fixed offset 16 of the base header
    /// (options follow it), but IHL must still be sane — below 5 is a malformed packet we must not route.</summary>
    public static IPAddress? Destination(ReadOnlySpan<byte> pkt)
    {
        if (pkt.Length < 20 || (pkt[0] >> 4) != 4)
        {
            return null; // IPv4 only in this MVP
        }

        if ((pkt[0] & 0x0F) < 5)
        {
            return null;                    // IHL below the minimum header size -> garbage, drop
        }

        return new IPAddress(pkt.Slice(16, 4));
    }

    /// <summary>The flow an IPv4 TCP/UDP packet belongs to (plan traffic-rules-app-groups): protocol, both addresses as
    /// big-endian <see cref="uint"/>s (see <see cref="FlowKey"/>) and both ports, read behind the header's real length (IHL —
    /// options are skipped). Allocation-free: it runs per packet while an app-gateway hook is wired. False for everything
    /// else — other protocols (ICMP carries no ports), IPv6, an IHL below the minimum, a packet too short for the port fields,
    /// and a non-first fragment (its transport header rode in the first fragment; what sits at the port offset is payload).</summary>
    public static bool TryFlow(ReadOnlySpan<byte> pkt, out FlowKey flow)
    {
        flow = default;
        if (pkt.Length < 20 || (pkt[0] >> 4) != 4)
        {
            return false; // IPv4 only, same gate as Destination
        }

        var ihl = ((int)(pkt[0] & 0x0F)) * 4;
        if (ihl < 20 || pkt.Length < ihl + 4)
        {
            return false;      // garbage IHL, or no room for the transport header's port fields
        }

        if (((pkt[6] & 0x1F) << 8 | pkt[7]) != 0)
        {
            return false;  // fragment offset non-zero -> ports not present in this fragment
        }

        var protocol = pkt[9];
        if (protocol is not (6 or 17))
        {
            return false;              // TCP / UDP only
        }

        flow = new FlowKey(protocol,
            BinaryPrimitives.ReadUInt32BigEndian(pkt.Slice(12, 4)), (pkt[ihl] << 8) | pkt[ihl + 1],      // srcPort: bytes 0-1 of the transport header
            BinaryPrimitives.ReadUInt32BigEndian(pkt.Slice(16, 4)), (pkt[ihl + 2] << 8) | pkt[ihl + 3]); // dstPort: bytes 2-3
        return true;
    }

    /// <summary>The reassembly key of an IPv4 FRAGMENT (plan traffic-rules-app-groups): source, destination, protocol and IP
    /// identification (<see cref="FragmentKey"/>), plus whether this is the datagram's first fragment (offset 0 — the one that carries
    /// the transport header). False for an unfragmented packet (MF clear, offset 0), IPv6 and a malformed header. Allocation-free.</summary>
    internal static bool TryFragment(ReadOnlySpan<byte> pkt, out FragmentKey key, out bool first)
    {
        key = default;
        first = false;
        if (pkt.Length < 20 || (pkt[0] >> 4) != 4 || (pkt[0] & 0x0F) < 5)
        {
            return false; // IPv4 with a sane IHL only, same gate as Destination
        }

        var moreFragments = (pkt[6] & 0x20) != 0;
        var offset = ((pkt[6] & 0x1F) << 8) | pkt[7];
        if (!moreFragments && offset == 0)
        {
            return false; // a whole datagram
        }

        key = new FragmentKey(BinaryPrimitives.ReadUInt32BigEndian(pkt.Slice(12, 4)), BinaryPrimitives.ReadUInt32BigEndian(pkt.Slice(16, 4)),
            pkt[9], BinaryPrimitives.ReadUInt16BigEndian(pkt.Slice(4, 2)));
        first = offset == 0;
        return true;
    }

    /// <summary>True when this is an unfragmented IPv4/UDP datagram with destination port 53 — the shape of every DNS
    /// query a full-tunnel client's resolver emits (plan gateway-doh-dns). Fragmented packets are excluded: their IP
    /// header no longer carries the transport ports, so we cannot tell what they carry.</summary>
    public static bool IsUdpDnsQuery(ReadOnlySpan<byte> pkt)
    {
        if (pkt.Length < 20 || (pkt[0] >> 4) != 4)
        {
            return false; // IPv4 only, same gate as Destination
        }

        var ihl = ((int)(pkt[0] & 0x0F)) * 4;
        if (ihl < 20 || pkt.Length < ihl + 4)
        {
            return false;      // no room for the transport header's port fields
        }

        if (((pkt[6] & 0x1F) << 8 | pkt[7]) != 0)
        {
            return false;  // fragment offset non-zero -> ports not present in this fragment
        }

        if (pkt[9] is not 17)
        {
            return false;                      // UDP only — TCP/53 steering is out of scope for now
        }

        return ((pkt[ihl + 2] << 8) | pkt[ihl + 3]) == 53;       // dstPort sits at bytes 2-3 of the transport header
    }

    /// <summary>Replaces the destination IPv4 address in place and repairs both checksums: the IP header checksum is
    /// recomputed, and the UDP checksum field is zeroed (a valid "no checksum" value for IPv4 — RFC 768), so a packet
    /// that carried one stays well-formed after the rewrite. False when the packet cannot be rewritten (not an unfragmented
    /// IPv4/UDP datagram) and it is left untouched.</summary>
    public static bool RewriteDestination(Span<byte> pkt, IPAddress dst)
    {
        if (pkt.Length < 20 || (pkt[0] >> 4) != 4)
        {
            return false; // IPv4 only, same gate as Destination
        }

        var ihl = ((int)(pkt[0] & 0x0F)) * 4;
        if (ihl < 20 || pkt.Length < ihl + UdpOverIpv4.UdpHeaderLen)
        {
            return false;
        }

        if ((pkt[6] & 0x20) != 0 || ((pkt[6] & 0x1F) << 8 | pkt[7]) != 0)
        {
            return false;  // never rewrite any fragment (MF set or offset non-zero) — the datagram's pieces would disagree on dst
        }

        if (pkt[9] != 17)
        {
            return false;  // UDP only: TCP and the rest carry checksums over the pseudo-header this rewrite would leave wrong
        }

        if (dst.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false; // IPv4 only, same gate as Destination
        }

        dst.GetAddressBytes().CopyTo(pkt.Slice(16, 4));
        pkt[10] = 0x00; pkt[11] = 0x00;                          // zero the checksum field before summing — nothing else may change
        uint sum = 0;                                            // one's-complement sum over the whole IP header, same as UdpOverIpv4.Build
        for (int i = 0; i < ihl; i += 2)
        {
            sum += (uint)((pkt[i] << 8) | pkt[i + 1]);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        var cksum = (ushort)~sum;
        pkt[10] = (byte)(cksum >> 8); pkt[11] = (byte)(cksum & 0xFF);

        pkt[ihl + 6] = 0x00; pkt[ihl + 7] = 0x00;                // UDP checksum optional for IPv4 — zero is always valid
        return true;
    }

    /// <summary>True when the address is inside the overlay space every hosted network allocates from — the CGNAT
    /// block 100.64.0.0/10 (<see cref="ExitNode.OverlaySpace"/>): a packet addressed there that matches no known peer
    /// is mesh traffic (stale IP or a member that left), not foreign internet traffic.</summary>
    public static bool IsOverlaySpace(IPAddress ip) => IsOverlaySpace(ip.GetAddressBytes());

    /// <summary>The same /10 check over raw address bytes (a 4-byte IPv4 address straight out of a packet header), so the
    /// per-packet hot paths need not allocate an <see cref="IPAddress"/>. Anything that is not 4 bytes is not overlay space.</summary>
    public static bool IsOverlaySpace(ReadOnlySpan<byte> b) =>
        b.Length == 4 && b[0] == 100 && (b[1] & 0xC0) == 64; // second octet in [64..127] -> the /10 block
}

/// <summary>Pure raw-packet inspection for IPv6 — the v6 half of <see cref="IpV4"/> (spec #639, dual-stack overlay).
/// The mesh's v6 space is the network's random UULA /48; nothing here parses extension headers or payloads — the data
/// plane only ever needs the fixed header's addresses, so every check is a bounds check plus a slice.</summary>
public static class IpV6
{
    /// <summary>The fixed header's length — extension headers follow it and are never walked (the fixed header carries both addresses).</summary>
    public const int HeaderLen = 40;

    private const int SourceOffset = 8;  // the IPv6 source address: bytes 8..23 of the fixed header
    private const int DestinationOffset = 24; // the destination: bytes 24..39

    /// <summary>The destination IPv6 of a raw IP packet, or null when the packet is not a whole IPv6 datagram
    /// (wrong version nibble, shorter than the fixed header). Allocation-free apart from the returned address.</summary>
    public static IPAddress? Destination(ReadOnlySpan<byte> pkt) =>
        IsVersion(pkt) && pkt.Length >= HeaderLen ? new IPAddress(pkt.Slice(DestinationOffset, 16)) : null;

    /// <summary>The source IPv6 of a raw IP packet — the same gate as <see cref="Destination"/>.</summary>
    public static IPAddress? Source(ReadOnlySpan<byte> pkt) =>
        IsVersion(pkt) && pkt.Length >= HeaderLen ? new IPAddress(pkt.Slice(SourceOffset, 16)) : null;

    /// <summary>True when the address is inside the IPv6 overlay space — the unique-local block <c>fc00::/7</c>, the
    /// twin of <see cref="IpV4.IsOverlaySpace(IPAddress)"/>'s CGNAT check: every hosted network's random /48 is minted
    /// inside it, so a v6 source there is mesh space (a member's, or a spoof), never the internet.</summary>
    public static bool IsOverlaySpace(IPAddress ip) => IsOverlaySpace(ip.GetAddressBytes());

    /// <summary>The same <c>fc00::/7</c> check over raw address bytes (a 16-byte IPv6 address straight out of a packet
    /// header), so the per-packet hot paths need not allocate an <see cref="IPAddress"/>. Anything that is not 16 bytes
    /// is not overlay space.</summary>
    public static bool IsOverlaySpace(ReadOnlySpan<byte> b) => b.Length == 16 && (b[0] & 0xFE) == 0xFC; // top two bits 11 → fc00::/7

    private static bool IsVersion(ReadOnlySpan<byte> pkt) => pkt.Length > 0 && (pkt[0] >> 4) == 6;
}

/// <summary>Minimal IPv4/UDP datagram codec for DNS tunnel forwarding: build a query packet to inject into the TUN,
/// and parse replies back out of it. No options, DF set, TTL 64 — just enough for one UDP payload per packet.</summary>
public static class UdpOverIpv4
{
    public const int IpHeaderLen = 20;
    public const int UdpHeaderLen = 8;

    /// <summary>The minimum size of a DNS message (header only) — shorter "payloads" are not answers to our queries.</summary>
    public const int MinDnsMessageBytes = 12;

    /// <summary>Builds a minimal IPv4/UDP packet carrying the given payload. No options, DF set, TTL 64.</summary>
    public static byte[] Build(IPAddress src, IPAddress dst, int srcPort, int dstPort, byte[] payload)
    {
        var totalLen = IpHeaderLen + UdpHeaderLen + payload.Length;
        var pkt = new byte[totalLen];

        pkt[0] = 0x45; // version=4, IHL=5
        pkt[1] = 0x00; // DSCP/ECN
        pkt[2] = (byte)(totalLen >> 8); pkt[3] = (byte)(totalLen & 0xFF); // total length
        pkt[4] = 0x00; pkt[5] = 0x01; // identification
        pkt[6] = 0x40; pkt[7] = 0x00; // flags=DF, fragment offset=0
        pkt[8] = 64;   // TTL
        pkt[9] = 17;   // protocol=UDP
        // header checksum at [10..11] — computed below
        src.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));

        // IP header checksum
        uint sum = 0;
        for (int i = 0; i < IpHeaderLen; i += 2)
        {
            sum += (uint)((pkt[i] << 8) | pkt[i + 1]);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        var cksum = (ushort)~sum;
        pkt[10] = (byte)(cksum >> 8); pkt[11] = (byte)(cksum & 0xFF);

        // UDP header
        pkt[IpHeaderLen] = (byte)(srcPort >> 8); pkt[IpHeaderLen + 1] = (byte)(srcPort & 0xFF);
        pkt[IpHeaderLen + 2] = (byte)(dstPort >> 8); pkt[IpHeaderLen + 3] = (byte)(dstPort & 0xFF);
        var udpLen = UdpHeaderLen + payload.Length;
        pkt[IpHeaderLen + 4] = (byte)(udpLen >> 8); pkt[IpHeaderLen + 5] = (byte)(udpLen & 0xFF);
        pkt[IpHeaderLen + 6] = 0x00; pkt[IpHeaderLen + 7] = 0x00; // UDP checksum = 0 (optional for IPv4)

        payload.CopyTo(pkt.AsSpan(IpHeaderLen + UdpHeaderLen));
        return pkt;
    }

    /// <summary>Parses an IPv4/UDP datagram: source address and both ports, plus the UDP payload clamped to what is
    /// actually present (a short or lying length field yields a shorter — possibly empty — payload rather than an
    /// error). False for anything that is not an IPv4 packet carrying UDP. Callers apply their own policy on top
    /// (e.g. <see cref="MinDnsMessageBytes"/> and the reply's destination port).</summary>
    public static bool TryParse(ReadOnlySpan<byte> pkt, out IPAddress srcIp, out int srcPort, out int dstPort, out ReadOnlySpan<byte> udpPayload)
    {
        srcIp = default!; srcPort = 0; dstPort = 0; udpPayload = default;
        if (pkt.Length < IpHeaderLen + UdpHeaderLen)
        {
            return false; // no room for both headers
        }

        if ((pkt[0] >> 4) != 4)
        {
            return false;                      // IPv4 only, same gate as IpV4.Destination
        }

        var ihl = (pkt[0] & 0x0F) * 4;
        if (ihl < IpHeaderLen || pkt.Length < ihl + UdpHeaderLen)
        {
            return false;
        }

        if (pkt[9] != 17)
        {
            return false;                            // UDP only
        }

        srcIp = new IPAddress(pkt.Slice(12, 4));
        var udpOff = ihl;
        srcPort = (pkt[udpOff] << 8) | pkt[udpOff + 1];
        dstPort = (pkt[udpOff + 2] << 8) | pkt[udpOff + 3];
        var udpLen = (pkt[udpOff + 4] << 8) | pkt[udpOff + 5];

        var payloadOff = udpOff + UdpHeaderLen;
        // Clamp: a length field shorter than the header itself is malformed — surface it as an empty payload, never throw.
        var len = Math.Max(0, Math.Min(udpLen - UdpHeaderLen, pkt.Length - payloadOff));
        udpPayload = pkt.Slice(payloadOff, len);
        return true;
    }
}

/// <summary>ICMP echo self-test codec for the TUN liveness probe (<see cref="Tun.TunSelfTest"/>): build an echo request
/// addressed to our own overlay IP and inject it into the tunnel, then recognize its kernel-generated reply so we can
/// swallow it before mesh routing. The local stack answers a probe destined for us and routes that reply out via our
/// 100.64/16 tunnel route — only a live TUN reader ever sees it.</summary>
public static class IcmpProbe
{
    /// <summary>The id/seq pair marking our probes: no real peer traffic carries both, so an exact match is unambiguous.</summary>
    public const ushort MagicId = 0xC0DE;
    public const ushort MagicSeq = 0xA1CE;

    /// <summary>The second magic pair marking <b>exit-peer RTT probes</b> (plan #190): a distinct pair so a self-test probe
    /// and an exit probe can never be confused — each matcher only ever answers to its own pair.</summary>
    public const ushort PeerMagicId = 0xEC10;
    public const ushort PeerMagicSeq = 0x9E37;

    /// <summary>A non-local source address for the probe — any overlay-space address that is not ours will do: only its
    /// routing (out via our tunnel route) matters, not who "sent" it.</summary>
    public static readonly IPAddress ProbeSource = new(new byte[] { 100, 64, 255, 254 });

    private const int IcmpHeaderLen = 8; // type, code, checksum, id, seq — no payload needed for a liveness ping
    /// <summary>Exact size of every packet this codec builds: the base IPv4 header plus the ICMP echo header.</summary>
    public static readonly int PacketSize = UdpOverIpv4.IpHeaderLen + IcmpHeaderLen;

    /// <summary>An IPv4/ICMP echo request (type 8) addressed to <paramref name="localIp"/> carrying the magic id/seq.
    /// Injected into our own tunnel, it is answered by the local stack and the reply comes back out of the same interface.</summary>
    public static byte[] BuildEchoRequest(IPAddress localIp) => Build(type: 8, src: ProbeSource, dst: localIp, MagicId, MagicSeq);

    /// <summary>The kernel's answer to our probe (type 0), for tests that emulate the local stack on a loopback pair.</summary>
    internal static byte[] BuildKernelReply(IPAddress localIp) => Build(type: 0, src: localIp, dst: ProbeSource, MagicId, MagicSeq);

    /// <summary>An exit-peer RTT probe (plan #190): an ICMP echo (type 8) from <b>our own overlay IP</b> to <paramref name="peerIp"/>,
    /// carrying the peer magic. Unlike the self-test it is not injected into our own TUN but sent straight to the peer over the
    /// data plane, so the remote host's kernel answers it and the reply rides back as ordinary peer traffic.</summary>
    public static byte[] BuildPeerEchoRequest(IPAddress src, IPAddress dst) => Build(type: 8, src: src, dst: dst, PeerMagicId, PeerMagicSeq);

    /// <summary>The remote kernel's answer to <see cref="BuildPeerEchoRequest"/> (type 0, peer magic, addresses swapped) —
    /// for tests emulating the exit host's stack on a loopback pair.</summary>
    public static byte[] BuildPeerKernelReply(IPAddress localIp, IPAddress probeSrc) => Build(type: 0, src: localIp, dst: probeSrc, PeerMagicId, PeerMagicSeq);

    private static byte[] Build(int type, IPAddress src, IPAddress dst, ushort id, ushort seq)
    {
        var pkt = new byte[PacketSize];
        pkt[0] = 0x45; // version=4, IHL=5 — same header shape as UdpOverIpv4.Build
        pkt[2] = (byte)(PacketSize >> 8); pkt[3] = (byte)(PacketSize & 0xFF); // total length
        pkt[6] = 0x40; // flags=DF, fragment offset=0
        pkt[8] = 64;   // TTL
        pkt[9] = 1;    // protocol=ICMP

        src.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));

        var icmp = pkt.AsSpan(UdpOverIpv4.IpHeaderLen);
        icmp[0] = (byte)type; // 8=request, 0=reply
        icmp[1] = 0x00;       // code
        WriteU16(icmp.Slice(4), id);
        WriteU16(icmp.Slice(6), seq);

        var cksum = Checksum(icmp); // one's-complement sum over the ICMP portion, checksum field zeroed
        pkt[UdpOverIpv4.IpHeaderLen + 2] = (byte)(cksum >> 8);
        pkt[UdpOverIpv4.IpHeaderLen + 3] = (byte)(cksum & 0xFF);

        uint sum = 0; // IP header checksum — same one's-complement sum as UdpOverIpv4.Build
        for (int i = 0; i < UdpOverIpv4.IpHeaderLen; i += 2)
        {
            sum += (uint)((pkt[i] << 8) | pkt[i + 1]);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        var ipCk = (ushort)~sum;
        pkt[10] = (byte)(ipCk >> 8); pkt[11] = (byte)(ipCk & 0xFF);

        return pkt;
    }

    /// <summary>True when this packet is the kernel's echo reply to one of our probes (ICMP type 0 with the magic id/seq) —
    /// such packets must be swallowed, never forwarded into the mesh.</summary>
    public static bool IsEchoReply(ReadOnlySpan<byte> pkt) => TryIcmp(pkt, out var t, out _, out var id, out var seq) && t == 0 && id == MagicId && seq == MagicSeq;

    /// <summary>True when this packet is one of our injected echo requests (for tests emulating the local stack).</summary>
    public static bool IsEchoRequest(ReadOnlySpan<byte> pkt) => TryIcmp(pkt, out var t, out _, out var id, out var seq) && t == 8 && id == MagicId && seq == MagicSeq;

    /// <summary>True when this packet is the kernel's echo reply to an exit-peer probe (type 0 + peer magic) — such packets
    /// are RTT samples, never user traffic: the node swallows them before the TUN write (plan #190).</summary>
    public static bool IsPeerEchoReply(ReadOnlySpan<byte> pkt) => TryIcmp(pkt, out var t, out _, out var id, out var seq) && t == 0 && id == PeerMagicId && seq == PeerMagicSeq;

    /// <summary>True when this packet is the kernel's echo reply to an exit-peer probe <b>from <paramref name="fromAddr"/></b>
    /// (the peer we probed) — the guard the node applies so a foreign peer cannot fake a sample.</summary>
    public static bool IsPeerEchoReplyFrom(ReadOnlySpan<byte> pkt, IPAddress fromAddr) =>
        IsPeerEchoReply(pkt) && new IPAddress(pkt.Slice(12, 4)).Equals(fromAddr);

    /// <summary>True when this packet is one of our exit-peer probes (for tests emulating the exit host's stack).</summary>
    public static bool IsPeerEchoRequest(ReadOnlySpan<byte> pkt) => TryIcmp(pkt, out var t, out _, out var id, out var seq) && t == 8 && id == PeerMagicId && seq == PeerMagicSeq;

    private static bool TryIcmp(ReadOnlySpan<byte> pkt, out byte icmpType, out int code, out ushort id, out ushort seq)
    {
        icmpType = 0; code = -1; id = seq = 0;
        if (pkt.Length < PacketSize)
        {
            return false; // no room for both headers — not a probe of ours either way
        }

        if ((pkt[0] >> 4) != 4 || pkt[9] != 1)
        {
            return false; // IPv4/ICMP only, same version gate as the rest of this file
        }

        icmpType = pkt[UdpOverIpv4.IpHeaderLen];
        code = pkt[UdpOverIpv4.IpHeaderLen + 1];
        id = (ushort)((pkt[UdpOverIpv4.IpHeaderLen + 4] << 8) | pkt[UdpOverIpv4.IpHeaderLen + 5]);
        seq = (ushort)((pkt[UdpOverIpv4.IpHeaderLen + 6] << 8) | pkt[UdpOverIpv4.IpHeaderLen + 7]);
        return true;
    }

    private static ushort Checksum(ReadOnlySpan<byte> b)
    {
        uint sum = 0;
        for (int i = 0; i < b.Length; i += 2)
        {
            sum += (uint)((b[i] << 8) | b[i + 1]);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)~sum;
    }

    private static void WriteU16(Span<byte> b, ushort v) { b[0] = (byte)(v >> 8); b[1] = (byte)v; }
}
