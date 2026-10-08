using System.Net;

namespace IdNet.Core.Protocol;

/// <summary>Parsing + policy for advertised LAN subnets (plan exit-node-lan-access): the CIDRs an exit node declares it can
/// reach on its physical interfaces, relayed through the directory so other members route per-subnet to their advertiser.
/// One implementation is shared by BOTH ends — the server sanitizes what a gateway registers and the client validates what
/// the operator saves locally — so "what counts as an acceptable advertisement" cannot drift between them.</summary>
public static class LanCidr
{
    /// <summary>The shortest prefix accepted in an advertisement. Shorter ranges (e.g. 0.0.0.0/1) would let a single exit
    /// node claim most of the internet and hijack traffic away from the preferred gateway — rejected on both ends.</summary>
    public const int MinPrefix = 8;

    /// <summary>A parsed IPv4 CIDR: its network address (host bits masked off) plus prefix length, with the original string kept for display/relay.</summary>
    public readonly record struct Parsed(string Cidr, uint Network, int PrefixLen);

    /// <summary>The mesh overlay space every hosted network allocates from — the CGNAT block 100.64.0.0/10 (see
    /// <c>IpV4.IsOverlaySpace</c>). An advertisement must never claim any of it: that is where peer-to-peer traffic lives,
    /// and routing it to a gateway's LAN would blackhole the mesh itself.</summary>
    private const uint OverlayBase = 0x6440_0000u & (~0u << (32 - 10)); // 100.64.0.0 masked to its /10 network address — the same top-bits mask as Netmask(10)
    private const int OverlayPrefixLen = 10;

    /// <summary>Strict syntactic parse of an IPv4 CIDR in the form "a.b.c.d/prefix". Host bits are masked off into the
    /// network address so matching and display use the canonical range. Returns false for anything that is not a well-formed
    /// IPv4 CIDR — IPv6, a missing prefix, out-of-range octets or prefix.</summary>
    public static bool TryParse(string? cidr, out Parsed parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(cidr))
        {
            return false;
        }

        var s = cidr.Trim();
        var slash = s.IndexOf('/');
        if (slash < 0 || slash + 1 >= s.Length)
        {
            return false; // a bare address is not an unambiguous CIDR here — require the prefix
        }

        if (!int.TryParse(s[(slash + 1)..], out int prefixLen) || prefixLen is < 0 or > 32)
        {
            return false;
        }

        if (s[..slash].Contains('/'))
        {
            return false;            // more than one slash -> garbage
        }

        var addr = s[..slash];
        if (!IPAddress.TryParse(addr, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false;
        }

        // Store the CANONICAL form (host bits masked off): "192.168.50.7/24" and "192.168.50.0/24" are one subnet, so dedupe,
        // display and kernel commands all see a single spelling of it.
        uint network = ToUInt32(ip) & Netmask(prefixLen);
        parsed = new Parsed($"{FromUInt32(network)}/{prefixLen}", network, prefixLen);
        return true;
    }

    /// <summary>The policy gate shared by server and client: rejects prefixes shorter than <see cref="MinPrefix"/> and any
    /// range that overlaps the mesh overlay space. Returns a human-readable error message (for save-time validation) or null
    /// when the CIDR is acceptable.</summary>
    public static string? ValidatePolicy(Parsed p)
    {
        if (p.PrefixLen < MinPrefix)
        {
            return $"prefix /{p.PrefixLen} is too broad — advertised subnets must be at least /{MinPrefix}";
        }

        if (OverlapsOverlay(p.Network, p.PrefixLen))
        {
            return "overlaps the mesh overlay space 100.64.0.0/10 — that range carries peer-to-peer traffic and cannot be advertised as a LAN";
        }

        return null;
    }

    /// <summary>True when an IPv4 destination falls inside this CIDR (longest-prefix matching is the caller's job).</summary>
    public static bool Contains(in Parsed cidr, uint ip) => (ip & Netmask(cidr.PrefixLen)) == cidr.Network;

    /// <summary>The network mask for a prefix length: the top <paramref name="prefixLen"/> bits set (/24 → 0xFFFFFF00, /8 → 0xFF000000).</summary>
    private static uint Netmask(int prefixLen) => prefixLen >= 32 ? 0xFFFFFFFFu : (~0u << (32 - prefixLen)); // left shift by the number of LOW bits to clear — a right shift would set them instead and invert the mask's meaning

    /// <summary>True when the range [network, network + size) intersects the overlay block — catches both ranges sitting inside
    /// it and huge ones that swallow part of it.</summary>
    private static bool OverlapsOverlay(uint network, int prefixLen)
    {
        uint size = 1u << (32 - Math.Clamp(prefixLen, 0, 31)); // /8..: at most 2^24; the clamp keeps a hypothetical /0 from overflowing
        return network < OverlayBase + Size(OverlayPrefixLen) && OverlayBase < network + size;

        static uint Size(int prefixLen) => 1u << (32 - Math.Clamp(prefixLen, 0, 31));
    }

    /// <summary>Big-endian IPv4 → uint (the form the kernel and the matcher both use).</summary>
    public static uint ToUInt32(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    /// <summary>uint → IPv4 (inverse of <see cref="ToUInt32"/>).</summary>
    public static IPAddress FromUInt32(uint v) => new(new byte[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
}
