using IdNet.Core.Protocol;

namespace IdNet.Client.Tunnel;

/// <summary>Active refusals for the routing table's block rows (channel opened by plan internet-filter #161): when the pick blocks an internet-bound
/// packet, silence would leave the client's app hanging until its own timeout — this synthesizes the answer the local
/// stack would have gotten from the destination itself. A TCP packet is refused with a <b>RST</b> on its own four-tuple
/// (connection refused, the browser's "connection reset"), everything else — UDP, ICMP, any other protocol — with an
/// <b>ICMP destination-unreachable code 1 (admin-prohibited)</b> quoting the offending header, the shape firewalls and
/// routers have answered with forever. Injected back into the session TUN exactly like <c>MacLocalRelay</c>'s replies,
/// so <b>dst = the host's own overlay address</b> — the one shape the kernel delivers into the local stack.</summary>
/// <remarks>Total by construction: the sink runs on the mesh packet pump after the counters, and a throw here would take
/// the pump down. A span that parses as nothing refuseable (fragments — answering each would multiply one refusal into
/// many without a reader who understands them; TCP RSTs and ICMP errors — RFC 792: never answer an error with an error,
/// a refusal-refusal is a loop) is skipped in silence; the caller has already counted the packet.</remarks>
public static class EgressRefusal
{
    /// <summary>Build and deliver the refusal for one blocked packet, or nothing when the packet has no refuseable shape
    /// (see the remarks). <paramref name="write"/> is the session TUN write (<c>ITun.Write</c>); every packet handed to
    /// it has dst = the original source, i.e. the session's own overlay address.</summary>
    public static void ReplyTo(ReadOnlySpan<byte> request, Action<byte[]> write)
    {
        try
        {
            if (TryBuild(request, out var reply))
            {
                write(reply);
            }
        }
        catch
        {
            // The refusal is a courtesy to the blocked app, never a reason to take the pump down — the drop already counted.
        }
    }

    /// <summary>True with the synthesized refusal packet (freshly allocated) for a refuseable request: TCP (protocol 6,
    /// full header present, not an RST) → 40-byte IPv4/TCP RST+ACK with seq = the request's ack number and ack = 0 for an
    /// established segment or the SYN's own sequence + 1 when the request carries SYN — a <c>SYN_SENT</c> socket accepts
    /// the RST only once its SYN is acknowledged (RFC 793), so that ACK field is what makes the reset land — the tuple
    /// and ports swapped; anything else refusing to ICMP needs at least the quoted header + 8 payload bytes.</summary>
    public static bool TryBuild(ReadOnlySpan<byte> request, out byte[] reply)
    {
        reply = [];
        if (request.Length < UdpOverIpv4.IpHeaderLen || (request[0] >> 4) != 4)
        {
            return false; // not IPv4 with a full base header — nothing honest to synthesize from it
        }

        var ihl = (request[0] & 0x0F) * 4;
        if (ihl < UdpOverIpv4.IpHeaderLen || request.Length < ihl)
        {
            return false;
        }

        if ((request[6] & 0x20) != 0 || (request[6] & 0x1F) != 0 || request[7] != 0)
        {
            return false; // a fragment (more-fragments or a non-zero offset): the first fragment carried the refusal already
        }

        var proto = request[9];
        if (proto == 6 && request.Length < ihl + 20)
        {
            return false; // a TCP packet cut off mid-header: the four-tuple is not fully known — answering it could refuse the wrong flow
        }

        if (proto == 1)
        {
            // RFC 792: never answer an ICMP error with another error — types 3,4,5,11,12 fall silent (echo request 8 and
            // everything else take the admin-prohibited path below).
            if (request.Length < ihl + 2 || request[ihl] is 3 or 4 or 5 or 11 or 12)
            {
                return false;
            }
        }

        var src = request.Slice(16, 4); // the refused destination: the refusal comes from there
        var dst = request.Slice(12, 4); // the session's own address: the kernel reads it as addressed to us

        if (proto == 6 && request.Length >= ihl + 20)
        {
            var flags = request[ihl + 13];
            if ((flags & 0x04) != 0)
            {
                return false; // an RST being refused — answering it is a refusal-refusal loop
            }

            reply = new byte[40]; // 20-byte IP header + 20-byte TCP header
            WriteIpHeader(reply, proto: 6, src, dst, payloadLength: 20);
            var t = 20;
            reply[t] = request[ihl + 2]; reply[t + 1] = request[ihl + 3]; // ports swapped: from the refused service…
            reply[t + 2] = request[ihl]; reply[t + 3] = request[ihl + 1]; // …back to the app's ephemeral port
            // seq = the request's ack number (the sequence a sender of that ack expects next). A SYN carries no ack, so
            // no ack of the SYN's ever reaches the RST's seq field; what makes the reset land on a SYN_SENT socket is
            // the ACK field below:
            // RFC 793 only lets such a socket accept a RST once the SYN is acknowledged — its own ack is 0 and useless.
            request.Slice(ihl + 8, 4).CopyTo(reply.AsSpan(t + 4)); // seq ← request's ack
            if ((flags & 0x02) != 0)
            {
                // The ack below acknowledges whatever sequence the arriving SYN carries — a strict retransmission resends
                // the same one (so the ack repeats), only a new connect attempt brings a fresh sequence.
                var s = request.Slice(ihl + 4, 4); // the arriving SYN's sequence number
                var synSeq = ((uint)s[0] << 24) | ((uint)s[1] << 16) | ((uint)s[2] << 8) | s[3];
                var ackNext = synSeq == uint.MaxValue ? 0u : synSeq + 1; // acknowledge the SYN's one sequence space, wrapping at 0xFFFFFFFF
                reply[t + 8] = (byte)(ackNext >> 24);
                reply[t + 9] = (byte)(ackNext >> 16);
                reply[t + 10] = (byte)(ackNext >> 8);
                reply[t + 11] = (byte)ackNext;
            }
            // else: an established segment keeps ack = 0 — the shape its socket already accepts as a reset
            reply[t + 12] = 0x50; // data offset 5, no options
            reply[t + 13] = 0x14; // RST + ACK
            reply[t + 14] = 0; reply[t + 15] = 0; // window 0: nothing may follow this reset
            // checksum at t+16..17 — below, over the TCP header + pseudo-header
            var sum = OnesComplement(reply.AsSpan(t), 6, src, dst);
            WriteU16(reply.AsSpan(t + 16), sum);
            return true;
        }

        // Everything else refuses to an ICMP destination-unreachable (type 3 code 1, admin-prohibited) quoting the
        // original IP header + its first 8 payload bytes — exactly enough for the receiving stack to name the flow.
        var quote = Math.Min(ihl + 8, request.Length); // a short packet quotes what actually exists (≥ ihl, checked above)
        var icmpLen = 8 + quote;
        reply = new byte[20 + icmpLen];
        WriteIpHeader(reply, proto: 1, src, dst, payloadLength: icmpLen);
        reply[20] = 3;   // destination unreachable
        reply[21] = 1;   // code 1: administratively prohibited — filtered, not unroutable
        // reply[22..24] checksum — below, reply[24..28] unused zero
        request.Slice(0, quote).CopyTo(reply.AsSpan(28));
        var ck = OnesComplement(reply.AsSpan(20), proto: 0, src: default, dst: default);
        WriteU16(reply.AsSpan(22), ck);
        return true;
    }

    /// <summary>A minimal IPv4 header: version 4, no options (IHL 5), DF, TTL 64, id 1 (the <c>UdpOverIpv4.Build</c> shape)
    /// and a correct header checksum.</summary>
    private static void WriteIpHeader(byte[] pkt, byte proto, ReadOnlySpan<byte> src, ReadOnlySpan<byte> dst, int payloadLength)
    {
        var total = 20 + payloadLength;
        pkt[0] = 0x45;
        pkt[1] = 0x00;
        pkt[2] = (byte)(total >> 8); pkt[3] = (byte)(total & 0xFF);
        pkt[4] = 0x00; pkt[5] = 0x01; // identification — same constant as UdpOverIpv4.Build
        pkt[6] = 0x40; pkt[7] = 0x00; // flags = DF, fragment offset = 0
        pkt[8] = 64;   // TTL
        pkt[9] = proto;
        src.CopyTo(pkt.AsSpan(12, 4));
        dst.CopyTo(pkt.AsSpan(16, 4));
        WriteU16(pkt.AsSpan(10), OnesComplement(pkt.AsSpan(0, 20), proto: 0, src: default, dst: default));
    }

    /// <summary>The one's-complement Internet checksum (RFC 1071). With a non-zero <paramref name="proto"/> the transport
    /// pseudo-header (src, dst, protocol, length) is included — the TCP form; pass 0 with empty addresses for the plain
    /// header/ICMP form. The checksum field inside <paramref name="bytes"/> must be zeroed first.</summary>
    private static ushort OnesComplement(ReadOnlySpan<byte> bytes, byte proto, ReadOnlySpan<byte> src, ReadOnlySpan<byte> dst)
    {
        uint sum = 0;
        if (proto != 0)
        {
            for (var i = 0; i < 4; i += 2)
            {
                sum += (uint)((src[i] << 8) | src[i + 1]);
                sum += (uint)((dst[i] << 8) | dst[i + 1]);
            }

            sum += proto;
            sum += (uint)bytes.Length;
        }

        for (var i = 0; i + 1 < bytes.Length; i += 2)
        {
            sum += (uint)((bytes[i] << 8) | bytes[i + 1]);
        }

        if ((bytes.Length & 1) != 0)
        {
            sum += (uint)(bytes[bytes.Length - 1] << 8); // the odd trailing byte counts as the high half of a word
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)~sum;
    }

    private static void WriteU16(Span<byte> at, ushort v)
    {
        at[0] = (byte)(v >> 8);
        at[1] = (byte)v;
    }
}
