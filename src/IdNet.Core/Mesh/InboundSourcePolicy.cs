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

/// <summary>Inbound source-IP anti-spoofing (plan server-socks5-proxy, step 1): a decrypted packet from peer P may
/// only carry a source P is entitled to. AEAD proves WHICH peer sent a frame, not that the inner source address is
/// that peer's — without this check any member could inject packets "from" another member's overlay IP, and every
/// receiver-side service that trusts the overlay source (port forwards, the server's SOCKS5 device gate) would be
/// fooled. Pure and allocation-free, so the data-plane hot path can call it per packet and tests need no node.
/// <list type="bullet">
/// <item>src == P's overlay IP → Allow.</item>
/// <item>any other src in the overlay space (100.64.0.0/10) → DropSpoofedOverlay, for gateways too.</item>
/// <item>src outside the overlay space → Allow only when P is a gateway (internet / LAN replies), else DropForeignSource.</item>
/// <item>P has no overlay IP → DropUnknownPeer; truncated / bad IHL / non-4-non-6 version → DropMalformed.</item>
/// <item>IPv6 → Allow, unchanged (the overlay is IPv4-only; nothing inside it can be impersonated over v6).</item>
/// </list></summary>
public static class InboundSourcePolicy
{
    private const int MinIpv4Header = 20;
    private const int SourceOffset = 12; // the IPv4 source address: bytes 12..15 of the base header

    /// <summary>The verdict for one decrypted, non-empty IP packet from a peer whose directory entry says
    /// <paramref name="peerOverlayIp"/> / <paramref name="peerIsGateway"/>.</summary>
    public static InboundSourceVerdict Evaluate(ReadOnlySpan<byte> packet, IPAddress? peerOverlayIp, bool peerIsGateway)
    {
        if (packet.IsEmpty)
        {
            return InboundSourceVerdict.DropMalformed; // keepalives never reach here — MeshNode handles them first
        }

        var version = packet[0] >> 4;
        if (version == 6)
        {
            return InboundSourceVerdict.Allow;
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

    /// <summary>The IPv4 source of a packet for diagnostics ("?" when there is none to read).</summary>
    public static string DescribeSource(ReadOnlySpan<byte> packet) =>
        packet.Length >= MinIpv4Header && (packet[0] >> 4) == 4 ? new IPAddress(packet.Slice(SourceOffset, 4)).ToString() : "?";
}
