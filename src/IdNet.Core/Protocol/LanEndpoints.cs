using System.Net;

namespace IdNet.Core.Protocol;

/// <summary>Parsing + policy for the LAN endpoints a member declares about itself (plan lan-direct #178): the
/// <c>ip:port</c> pairs of its own UDP data socket on local interfaces, relayed through the directory so a peer on the
/// same subnet can reach it without the server hop. One implementation is shared by BOTH ends — the server sanitizes
/// what a member registers, the node can reuse the parser on what the directory hands back — so "what counts as a
/// believable LAN claim" cannot drift between them. Claims are self-declared (the same trust level as
/// <see cref="Register.LanSubnets"/>), which is safe because a bogus claim can never attract an unauthenticated answer:
/// on the direct line only peer-session-sealed frames are ever accepted, and the handshake stays relay-gated.</summary>
public static class LanEndpoints
{
    /// <summary>Claims beyond this many are dropped: a node has a handful of interfaces, and the cap bounds both the
    /// directory payload and the candidate-probe fan-out a peer would attempt.</summary>
    public const int MaxClaims = 8;

    /// <summary>A parsed claim: the IPv4 address, its UDP port, and the canonical "a.b.c.d:port" spelling that dedupe
    /// and the wire both use.</summary>
    public readonly record struct Parsed(string Endpoint, IPAddress Address, int Port);

    /// <summary>Strict parse of one "a.b.c.d:port" claim: IPv4 only (an IPv4 address never holds a colon, so the string
    /// must contain exactly one), digits-only port in 1..65535. Surrounding whitespace on the entry is trimmed; the
    /// parsed address/port carry the canonical form ("10.0.0.1:07" → "10.0.0.1:7").</summary>
    public static bool TryParse(string? ep, out Parsed parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(ep))
        {
            return false;
        }

        var s = ep.Trim();
        int colon = s.IndexOf(':');
        if (colon <= 0 || colon != s.LastIndexOf(':') || colon == s.Length - 1)
        {
            return false; // no colon, more than one (IPv6 or garbage), or an empty port
        }

        var portPart = s[(colon + 1)..];
        if (portPart.Length > 5)
        {
            return false; // 65535 is the longest port — more digits can only overflow
        }

        int port = 0;
        foreach (var ch in portPart)
        {
            if (!char.IsAsciiDigit(ch))
            {
                return false; // no sign, separator or space inside the port
            }

            port = port * 10 + (ch - '0');
        }

        if (port is < 1 or > 65535)
        {
            return false;
        }

        if (!IPAddress.TryParse(s[..colon], out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false;
        }

        parsed = new Parsed($"{ip}:{port}", ip, port);
        return true;
    }

    /// <summary>The policy gate (the server's sanitizer; malformed entries are dropped, never fatal to registration —
    /// the same non-fatal policy as <see cref="LanCidr"/>): keep only RFC1918 endpoints — a public claim would turn the
    /// directory into a public-address distributor (the relay is what holds those), and CGNAT 100.64.0.0/10 (the mesh
    /// overlay space), loopback, link-local, multicast and "unspecified" are all outside the private ranges and go with
    /// them. Normalizes, dedupes, caps at <see cref="MaxClaims"/> preserving order. Returns null when nothing survives,
    /// which keeps the wire field simply absent.</summary>
    public static List<string>? Sanitize(List<string>? claims)
    {
        if (claims is not { Count: > 0 })
        {
            return null;
        }

        List<string>? kept = null;
        foreach (var claim in claims)
        {
            if (!TryParse(claim, out var p) || !IsPrivate(p.Address))
            {
                continue;
            }

            var list = kept ??= [];
            if (!list.Contains(p.Endpoint))
            {
                list.Add(p.Endpoint);
                if (list.Count >= MaxClaims)
                {
                    break;
                }
            }
        }

        return kept;
    }

    /// <summary>RFC1918 only: 10/8, 172.16/12, 192.168/16. Everything else — public space, the CGNAT overlay block,
    /// loopback, link-local, multicast — is not a believable LAN claim.</summary>
    public static bool IsPrivate(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] switch
        {
            10 => true,
            172 => b[1] is >= 16 and <= 31,
            192 => b[1] == 168,
            _ => false
        };
    }
}
