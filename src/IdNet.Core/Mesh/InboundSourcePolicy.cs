using System.Net;
using System.Net.Sockets;
using IdNet.Core.Protocol;

namespace IdNet.Core.Mesh;

/// <summary>What <see cref="InboundSourcePolicy.Evaluate"/> decided for one decrypted packet. Every value but
/// <see cref="Allow"/> means "do not write it to the TUN".</summary>
public enum InboundSourceVerdict
{
    Allow,
    DropSpoofedOverlay, // the source claims another mesh member's overlay address
    DropForeignSource,  // a non-overlay source from a peer that is not a gateway (only gateways carry internet/LAN replies)
    DropUnknownPeer,    // the sending peer has no overlay IP in our directory yet, so nothing it sends can be attributed
    DropMalformed,      // too short for an IPv4 header, bad IHL, or an IP version the overlay does not carry
}

/// <summary>Inbound source-IP anti-spoofing: a decrypted packet from peer P may
/// only carry a source P is entitled to. AEAD proves WHICH peer sent a frame, not that the inner source address is
/// that peer's — without this check any member could inject packets "from" another member's overlay IP, and every
/// receiver-side service that trusts the overlay source would be
/// fooled. Pure and allocation-free, so the data-plane hot path can call it per packet and tests need no node.
/// <list type="bullet">
/// <item>src == P's overlay IP → Allow.</item>
/// <item>any other src in the overlay space (100.64.0.0/10) → DropSpoofedOverlay, for gateways too.</item>
/// <item>src outside the overlay space → Allow only when P is a gateway (internet / LAN replies), else DropForeignSource.</item>
/// <item>P has no overlay IP → DropUnknownPeer; truncated / bad IHL / non-4-non-6 version → DropMalformed.</item>
/// <item>IPv6 (spec #639, the v6 branch mirrors the v4 one): src == P's overlay IPv6 → Allow; any other src in the
/// UULA overlay space (fc00::/7 — every network's random /48 lives inside it) → DropSpoofedOverlay, for gateways
/// too; src outside it → Allow only when P is a gateway (internet v6 replies), else DropForeignSource; P has no
/// overlay IPv6 → DropUnknownPeer; shorter than the fixed header → DropMalformed.</item>
/// </list></summary>
public static class InboundSourcePolicy
{
    private const int MinIpv4Header = 20;
    private const int SourceOffset = 12; // the IPv4 source address: bytes 12..15 of the base header
    private const int MinIpv6Header = IpV6.HeaderLen; // 40 — the fixed header both addresses live in
    private const int SourceOffsetV6 = 8; // the IPv6 source address: bytes 8..23 of the fixed header

    /// <summary>The verdict for one decrypted, non-empty IP packet from a peer whose directory entry says
    /// <paramref name="peerOverlayIp"/> / <paramref name="peerIsGateway"/>. <paramref name="peerOverlayIpv6"/> (spec
    /// #639) is the peer's /128 overlay IPv6 — null for a v4-only member; the v6 branch reads nothing else from it.</summary>
    public static InboundSourceVerdict Evaluate(ReadOnlySpan<byte> packet, IPAddress? peerOverlayIp, bool peerIsGateway, IPAddress? peerOverlayIpv6 = null)
    {
        if (packet.IsEmpty)
        {
            return InboundSourceVerdict.DropMalformed; // keepalives never reach here — MeshNode handles them first
        }

        var version = packet[0] >> 4;
        if (version == 6)
        {
            return EvaluateV6(packet, peerOverlayIpv6, peerIsGateway);
        }

        if (version != 4 || packet.Length < MinIpv4Header)
        {
            return InboundSourceVerdict.DropMalformed;
        }

        var ihl = (packet[0] & 0x0F) * 4;
        if (ihl < MinIpv4Header || ihl > packet.Length)
        {
            return InboundSourceVerdict.DropMalformed; // header length below the minimum or past the end of the packet
        }

        Span<byte> peerIp = stackalloc byte[4];
        if (peerOverlayIp is null || peerOverlayIp.AddressFamily != AddressFamily.InterNetwork || !peerOverlayIp.TryWriteBytes(peerIp, out _))
        {
            return InboundSourceVerdict.DropUnknownPeer;
        }

        var src = packet.Slice(SourceOffset, 4);
        if (src.SequenceEqual(peerIp))
        {
            return InboundSourceVerdict.Allow;
        }

        if (IpV4.IsOverlaySpace(src))
        {
            return InboundSourceVerdict.DropSpoofedOverlay;
        }

        return peerIsGateway ? InboundSourceVerdict.Allow : InboundSourceVerdict.DropForeignSource;
    }

    /// <summary>Spec #639: the v6 half of <see cref="Evaluate"/> — the same table the v4 branch runs, over the fixed
    /// header's 16-byte source. Allocation-free: the peer's address is compared as bytes straight out of the packet.</summary>
    private static InboundSourceVerdict EvaluateV6(ReadOnlySpan<byte> packet, IPAddress? peerOverlayIpv6, bool peerIsGateway)
    {
        if (packet.Length < MinIpv6Header)
        {
            return InboundSourceVerdict.DropMalformed; // no room for the fixed header's source field
        }

        Span<byte> peerIp = stackalloc byte[16];
        if (peerOverlayIpv6 is null || peerOverlayIpv6.AddressFamily != AddressFamily.InterNetworkV6 || !peerOverlayIpv6.TryWriteBytes(peerIp, out _))
        {
            return InboundSourceVerdict.DropUnknownPeer; // a v4-only member's directory entry carries no v6 — nothing it sends over v6 can be attributed
        }

        var src = packet.Slice(SourceOffsetV6, 16);
        if (src.SequenceEqual(peerIp))
        {
            return InboundSourceVerdict.Allow;
        }

        if (IpV6.IsOverlaySpace(src))
        {
            return InboundSourceVerdict.DropSpoofedOverlay; // another member's /48 space — spoofed, gateways included
        }

        return peerIsGateway ? InboundSourceVerdict.Allow : InboundSourceVerdict.DropForeignSource; // an internet v6 reply rides the gateway only
    }

    /// <summary>The source IP of a packet for diagnostics ("?" when there is none to read) — both families (spec #639).</summary>
    public static string DescribeSource(ReadOnlySpan<byte> packet)
    {
        if (packet.Length >= MinIpv4Header && (packet[0] >> 4) == 4)
        {
            return new IPAddress(packet.Slice(SourceOffset, 4)).ToString();
        }

        return packet.Length >= MinIpv6Header && (packet[0] >> 4) == 6
            ? new IPAddress(packet.Slice(SourceOffsetV6, 16)).ToString()
            : "?";
    }
}
