using System.Net;
using System.Net.Sockets;

namespace IdNet.Core.Net;

/// <summary>The one plain-http destination policy (plan #221): which hosts a cleartext (http) URL may legitimately
/// target under the transport policy "encrypted everywhere, plain HTTP only inside a local network". Private here
/// means the RFC-keepable spaces a LAN resolver lives in: loopback <c>127.0.0.0/8</c> / <c>::1</c>, RFC1918
/// (<c>10.0.0.0/8</c>, <c>172.16.0.0/12</c>, <c>192.168.0.0/16</c>), link-local <c>169.254.0.0/16</c> and CGNAT
/// <c>100.64.0.0/10</c> — the last one carrying the <c>100.64.0.0/16</c> mesh overlay, whose traffic rides the
/// encrypted tunnel anyway. Plus the literal name <c>localhost</c>. Hostnames are never resolved (a name can move to
/// public space at any time — nothing outside this table and <c>localhost</c> counts). Shared by every door that
/// admits an http URL — the DNS forwarder grammar (plan #221) and the join/config URL guard (plan #220) — so no door
/// grows its own range table. This is NOT <see cref="IdNet.Core.Protocol.LanEndpoints"/>: that one decides which
/// self-declared LAN claims a peer may register (RFC1918 only, loopback/overlay out) — a different question.</summary>
public static class IpPrivacy
{
    /// <summary>True for an address inside the table above: the IPv4 ranges named in the class doc; over IPv6 only
    /// <c>::1</c> (no other IPv6 form — link-local or otherwise — joins the cleartext set). IPv4-mapped IPv6 forms
    /// are judged as IPv6, i.e. rejected: a caller hands what it actually parsed.</summary>
    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return IPAddress.IsLoopback(ip); // ::1 only — every other IPv6 spelling is not a private cleartext destination
        }

        var b = ip.GetAddressBytes();
        return b[0] switch
        {
            10 => true, // RFC1918
            100 => b[1] is >= 64 and <= 127, // CGNAT 100.64.0.0/10 — includes the 100.64.0.0/16 mesh overlay
            127 => true, // loopback
            169 => b[1] == 254, // link-local
            172 => b[1] is >= 16 and <= 31, // RFC1918
            192 => b[1] == 168, // RFC1918
            _ => false
        };
    }

    /// <summary>The policy as a URL host answers it: true when <paramref name="host"/> is the literal name
    /// <c>localhost</c> (any case) or an IP literal whose address <see cref="IsPrivate"/> accepts. Any other host —
    /// a public IP literal or any hostname, however it might resolve — is false: no DNS is involved in the decision.</summary>
    public static bool IsPrivateHost(string? host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false; // an http URL with no host is not a destination at all
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true; // the loopback by name — the spelling a LAN DoH guide hands you
        }

        return IPAddress.TryParse(host, out var ip) && IsPrivate(ip);
    }
}
