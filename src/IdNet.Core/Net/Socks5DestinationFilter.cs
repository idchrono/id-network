using System.Net;
using System.Net.Sockets;
using IdNet.Core.Protocol;

namespace IdNet.Core.Net;

/// <summary>Egress policy of <see cref="Socks5Server"/>: the proxy reaches the PUBLIC internet only. Denied are every
/// non-routable / internal class — IPv4 loopback, 0.0.0.0/8, RFC1918, the CGNAT/overlay block 100.64.0.0/10 (mesh
/// peers), link-local 169.254/16, multicast 224/4, reserved 240/4 and the broadcast address; IPv6 loopback,
/// unspecified, ULA fc00::/7, link-local fe80::/10, deprecated site-local fec0::/10 and multicast ff00::/8 — plus the
/// node's own addresses (dynamic, so a public-IP change is seen on the next check). IPv6 forms that embed an IPv4
/// address (IPv4-mapped ::ffff:a.b.c.d, IPv4-compatible ::a.b.c.d, NAT64 64:ff9b::/96) are judged as that IPv4 address,
/// so <c>::ffff:127.0.0.1</c> cannot sneak past the loopback rule.</summary>
public sealed class Socks5DestinationFilter
{
    private static readonly byte[] Nat64Prefix = [0x00, 0x64, 0xFF, 0x9B, 0, 0, 0, 0, 0, 0, 0, 0];

    private readonly Func<IReadOnlyCollection<IPAddress>>? _ownAddresses;
    private readonly Func<IPAddress, bool>? _testAllow;

    /// <summary>Public-internet-only filter. <paramref name="ownAddresses"/> is read at every check (callers cache it
    /// themselves); null means no own-address rule.</summary>
    public Socks5DestinationFilter(Func<IReadOnlyCollection<IPAddress>>? ownAddresses = null)
        : this(ownAddresses, null)
    {
    }

    private Socks5DestinationFilter(Func<IReadOnlyCollection<IPAddress>>? ownAddresses, Func<IPAddress, bool>? testAllow)
    {
        _ownAddresses = ownAddresses;
        _testAllow = testAllow;
    }

    /// <summary>TEST ONLY: a filter whose <paramref name="allow"/> predicate overrides the policy (true = allowed even if
    /// internal) — lets loopback tests reach a local echo server. Addresses the predicate rejects get the normal policy.</summary>
    public static Socks5DestinationFilter ForTests(Func<IPAddress, bool> allow, Func<IReadOnlyCollection<IPAddress>>? ownAddresses = null) =>
        new(ownAddresses, allow);

    /// <summary>Whether the proxy may connect to <paramref name="address"/>: a public address that is not one of the
    /// node's own.</summary>
    public bool IsAllowed(IPAddress address)
    {
        var normalized = Normalize(address);
        if (_testAllow?.Invoke(normalized) == true)
        {
            return true;
        }

        if (!IsPublic(normalized))
        {
            return false;
        }

        var own = _ownAddresses?.Invoke();
        if (own is null)
        {
            return true;
        }

        var bytes = normalized.GetAddressBytes();
        foreach (var candidate in own)
        {
            // byte compare, not Equals: an interface address may carry an IPv6 scope id the destination does not
            if (Normalize(candidate).GetAddressBytes().AsSpan().SequenceEqual(bytes))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether <paramref name="address"/> is a public-internet address (no own-address check).</summary>
    public static bool IsPublic(IPAddress address)
    {
        var normalized = Normalize(address);
        var b = normalized.GetAddressBytes();
        if (normalized.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] == 0                              // 0.0.0.0/8 "this network"
                || b[0] == 10                               // RFC1918 10/8
                || b[0] == 127                              // loopback
                || IpV4.IsOverlaySpace(b)                   // CGNAT 100.64.0.0/10 = the mesh overlay
                || (b[0] == 169 && b[1] == 254)             // link-local
                || (b[0] == 172 && (b[1] & 0xF0) == 16)     // RFC1918 172.16/12
                || (b[0] == 192 && b[1] == 168)             // RFC1918 192.168/16
                || b[0] >= 224);                            // multicast 224/4, reserved 240/4, broadcast 255.255.255.255
        }

        if (normalized.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        return !((b[0] & 0xFE) == 0xFC                      // ULA fc00::/7
            || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80)      // link-local fe80::/10
            || (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0)      // deprecated site-local fec0::/10
            || b[0] == 0xFF);                               // multicast ff00::/8 (:: and ::1 were mapped to IPv4 0/8 by Normalize)
    }

    /// <summary>IPv6 forms that carry an IPv4 address become that IPv4 address: IPv4-mapped (::ffff:0:0/96),
    /// IPv4-compatible (::/96 — this also turns :: and ::1 into 0.0.0.0 / 0.0.0.1, both denied as 0/8) and NAT64
    /// 64:ff9b::/96. Everything else is returned unchanged.</summary>
    private static IPAddress Normalize(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        var b = address.GetAddressBytes();
        var prefix = b.AsSpan(0, 12);
        if (!prefix.ContainsAnyExcept((byte)0) || prefix.SequenceEqual(Nat64Prefix))
        {
            return new IPAddress(b.AsSpan(12, 4));
        }

        return address;
    }
}
