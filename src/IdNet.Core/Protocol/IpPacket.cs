using System.Net;

namespace IdNet.Core.Protocol;

/// <summary>Pure raw-packet inspection for IPv4 — no node state, so the mesh data plane and the DNS tunnel
/// forwarding share one implementation. The mesh is IPv4-only in this MVP (the version gate below enforces it).</summary>
public static class IpV4
{
    /// <summary>The destination IPv4 of a raw IP packet. The dst address sits at fixed offset 16 of the base header
    /// (options follow it), but IHL must still be sane — below 5 is a malformed packet we must not route.</summary>
    public static IPAddress? Destination(ReadOnlySpan<byte> pkt)
    {
        if (pkt.Length < 20 || (pkt[0] >> 4) != 4) return null; // IPv4 only in this MVP
        if ((pkt[0] & 0x0F) < 5) return null;                    // IHL below the minimum header size -> garbage, drop
        return new IPAddress(pkt.Slice(16, 4));
    }

    /// <summary>The destination transport port of an IPv4 TCP/UDP packet (for per-peer access rules). Null for
    /// everything else — ICMP and raw IP carry no ports, so only wildcard-port rules can ever match them.</summary>
    public static int? DstPort(ReadOnlySpan<byte> pkt)
    {
        if (pkt.Length < 20 || (pkt[0] >> 4) != 4) return null; // IPv4 only, same gate as Destination
        var ihl = ((int)(pkt[0] & 0x0F)) * 4;
        if (ihl < 20 || pkt.Length < ihl + 4) return null;      // no room for the transport header's port fields
        if (pkt[9] is not (6 or 17)) return null;              // TCP / UDP only
        return (pkt[ihl + 2] << 8) | pkt[ihl + 3];             // dstPort sits at bytes 2-3 of the transport header
    }

    /// <summary>True when the address is inside the overlay space every hosted network allocates from — the CGNAT
    /// block 100.64.0.0/10 (<see cref="ExitNode.OverlaySpace"/>): a packet addressed there that matches no known peer
    /// is mesh traffic (stale IP or a member that left), not foreign internet traffic.</summary>
    public static bool IsOverlaySpace(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && b[0] == 100 && (b[1] & 0xC0) == 64; // second octet in [64..127] -> the /10 block
    }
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
        for (int i = 0; i < IpHeaderLen; i += 2) sum += (uint)((pkt[i] << 8) | pkt[i + 1]);
        while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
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
        if (pkt.Length < IpHeaderLen + UdpHeaderLen) return false; // no room for both headers
        if ((pkt[0] >> 4) != 4) return false;                      // IPv4 only, same gate as IpV4.Destination
        var ihl = (pkt[0] & 0x0F) * 4;
        if (ihl < IpHeaderLen || pkt.Length < ihl + UdpHeaderLen) return false;
        if (pkt[9] != 17) return false;                            // UDP only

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
