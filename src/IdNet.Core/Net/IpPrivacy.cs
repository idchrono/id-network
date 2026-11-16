using System.Net;
using System.Net.Sockets;

namespace IdNet.Core.Net;

/// <summary>#220: the transport policy is "encrypted everywhere, plain text only inside a local network" — this is
/// the shared classifier deciding whether a plain-<c>http</c> destination counts as local: loopback, the RFC1918
/// LANs, link-local, and the CGNAT block the mesh overlay allocates from (100.64.0.0/10 — overlay join urls like
/// <c>http://100.64.x.y:8787/…</c> ride the encrypted tunnel and must keep working). A hostname is never resolved
/// here: only IP literals and the literal name <c>localhost</c> are private, so classifying never touches DNS and
/// never trusts a name the network could rewrite. Consumed by the join/config transport guard (#220) and reusable
/// by the plain-http DoH entries of the DNS forwarder (sister spec).</summary>
public static class IpPrivacy
{
    /// <summary>True when the address sits in one of the private ranges of the class summary. An IPv4-mapped IPv6
    /// literal (<c>::ffff:10.0.0.1</c>) is judged as the IPv4 address it carries.</summary>
    public static bool IsPrivateAddress(IPAddress address)
    {
        var a = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (a.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return a.Equals(IPAddress.IPv6Loopback); // ::1 is the only private IPv6 literal in the policy
        }

        var b = a.GetAddressBytes();
        return b[0] == 127                                       // loopback 127.0.0.0/8
            || b[0] == 10                                        // RFC1918 10.0.0.0/8
            || (b[0] == 172 && b[1] is >= 16 and <= 31)          // RFC1918 172.16.0.0/12
            || (b[0] == 192 && b[1] == 168)                      // RFC1918 192.168.0.0/16
            || (b[0] == 169 && b[1] == 254)                      // link-local 169.254.0.0/16
            || (b[0] == 100 && (b[1] & 0xC0) == 64);             // CGNAT 100.64.0.0/10 — the mesh overlay space
    }

    /// <summary>True when a url host (the spelling of <see cref="Uri.Host"/>; an IPv6 literal may carry its
    /// brackets) is a private destination: a private-range IP literal or the literal name <c>localhost</c>, any
    /// case. Every other hostname is not private — a plain-http door must not resolve it to decide.</summary>
    public static bool IsPrivateHost(string host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        if (host.Length > 2 && host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1]; // Uri.Host spells IPv6 as [::1]
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var ip) && IsPrivateAddress(ip);
    }
}
