using System.Net;

namespace IdNet.Core.Protocol;

/// <summary>Parsing + matching for a plain IPv4 CIDR ("a.b.c.d/prefix"): one strict grammar, the canonical network form,
/// containment, and the uint address math built on it. Shared by every consumer — local-subnet validation, the internet
/// filter's CIDR entries, lan-direct address math — so "what counts as an IPv4 CIDR" cannot drift between them.</summary>
public static class Ipv4Cidr
{
    /// <summary>A parsed IPv4 CIDR: its network address (host bits masked off) plus prefix length, with the original string kept for display/relay.</summary>
    public readonly record struct Parsed(string Cidr, uint Network, int PrefixLen);

    /// <summary>Strict syntactic parse of an IPv4 CIDR in the form "a.b.c.d/prefix": the address is exactly four decimal
    /// octets 0–255 WITHOUT leading zeros — inet_aton spellings (the octal "050", hex "0x32", short forms like "10", a
    /// packed 32-bit decimal) are rejected, never retargeted to another range (#428). Host bits are masked off into the
    /// network address so matching and display use the canonical range. Returns false for anything that is not a
    /// well-formed IPv4 CIDR — IPv6, a missing prefix, out-of-range octets or prefix.</summary>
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

        var prefixText = s[(slash + 1)..];
        if (prefixText.Length == 0 || !prefixText.All(c => c is >= '0' and <= '9') // #270: ASCII digits only — int.TryParse alone also takes a sign, padded whitespace and culture digits
            || !int.TryParse(prefixText, out int prefixLen) || prefixLen is < 0 or > 32)
        {
            return false;
        }

        if (s[..slash].Contains('/'))
        {
            return false;            // more than one slash -> garbage
        }

        if (!TryParseDottedQuad(s[..slash], out uint address))
        {
            return false;
        }

        // Store the CANONICAL form (host bits masked off): "192.168.50.7/24" and "192.168.50.0/24" are one subnet, so dedupe,
        // display and kernel commands all see a single spelling of it.
        uint network = address & Netmask(prefixLen);
        parsed = new Parsed($"{FromUInt32(network)}/{prefixLen}", network, prefixLen);
        return true;
    }

    /// <summary>True when an IPv4 destination falls inside this CIDR (longest-prefix matching is the caller's job).</summary>
    public static bool Contains(in Parsed cidr, uint ip) => (ip & Netmask(cidr.PrefixLen)) == cidr.Network;

    /// <summary>The network mask for a prefix length: the top <paramref name="prefixLen"/> bits set (/24 → 0xFFFFFF00, /8 → 0xFF000000, /0 → 0 — every address).</summary>
    private static uint Netmask(int prefixLen) =>
        prefixLen == 0 ? 0u : // #270: C# shifts are mod-32, so the general form would compute ~0u << 32 == ~0u and turn /0 into a one-address network
        prefixLen >= 32 ? 0xFFFFFFFFu :
        ~0u << (32 - prefixLen); // left shift by the number of LOW bits to clear — a right shift would set them instead and invert the mask's meaning

    /// <summary>Strict dotted-quad grammar (#428): exactly four '.'-separated parts, each 1–3 ASCII digits without a
    /// leading zero (unless the part is exactly "0") and 0–255 — returned big-endian. <c>IPAddress.TryParse</c> follows
    /// the old inet_aton rules and would silently retarget the rule to a range nobody typed: a leading zero reads the
    /// octet as octal ("192.168.050.0" → 192.168.40.0), a short form fills the missing octets ("10" → 0.0.0.10), "0x"
    /// reads hex and a packed 32-bit decimal reads as one address ("4294967295" → 255.255.255.255). Every strict parser
    /// — glibc inet_pton, Python ipaddress (CVE-2021-29921), Go net (CVE-2021-29923) — rejects these same forms.</summary>
    private static bool TryParseDottedQuad(ReadOnlySpan<char> s, out uint value)
    {
        value = 0;
        uint result = 0;
        var start = 0;
        for (var part = 0; part < 4; part++)
        {
            var dot = s[start..].IndexOf('.');
            var len = dot < 0 ? s.Length - start : dot;
            if (!TryParseOctet(s[start..(start + len)], out uint octet))
            {
                return false;
            }

            result = (result << 8) | octet;
            if (dot < 0)
            {
                if (part != 3)
                {
                    return false; // ran out before the fourth part — the short form inet_aton fills ("10" → 0.0.0.10)
                }

                value = result;
                return true;
            }

            start += dot + 1;
        }

        return false; // four parts consumed and the string continued — a fifth part ("1.2.3.4.5")
    }

    /// <summary>One octet of <see cref="TryParseDottedQuad"/>: 1–3 ASCII digits, no leading zero unless the part is
    /// exactly "0" ("050" is octal 40 to inet_aton — and 50 is yet another address again), value 0–255.</summary>
    private static bool TryParseOctet(ReadOnlySpan<char> part, out uint value)
    {
        value = 0;
        if (part.IsEmpty || part.Length > 3 || (part.Length > 1 && part[0] == '0'))
        {
            return false;
        }

        uint result = 0;
        foreach (var c in part)
        {
            if (c is < '0' or > '9')
            {
                return false; // ASCII digits only — a culture digit is not the grammar (#270, the prefix's own rule)
            }

            result = result * 10 + (uint)(c - '0');
        }

        if (result > 255)
        {
            return false;
        }

        value = result;
        return true;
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
