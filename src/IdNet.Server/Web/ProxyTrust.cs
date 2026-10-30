using System.Net;
using System.Net.Sockets;

namespace IdNet.Server.Web;

/// <summary>The parsed <c>--web-trust-proxy</c> / <code>IDNET_WEB_TRUST_PROXY</code> trust list (plan
/// admin-public-exposure-hardening task 04): peer addresses (<see cref="KnownProxies"/>) and networks
/// (<see cref="KnownNetworks"/>) whose <c>X-Forwarded-For</c> / <c>X-Forwarded-Proto</c> headers this server believes.
/// Plain IPs land in KnownProxies, CIDR entries in KnownNetworks — exactly what
/// <c>Microsoft.AspNetCore.Builder.ForwardedHeadersAppExtensions.UseForwardedHeaders</c> consumes (its ASP.NET-deprecated
/// <c>KnownNetworks</c> twin is deliberately untouched). When a request's TCP peer matches neither, the middleware drops
/// those headers entirely, so spoofing can neither mint fresh login-lockout buckets nor hide the true source; when it
/// matches, <c>HttpContext.Connection.RemoteIpAddress</c> is rewritten to the forwarded client IP before ANY route runs
/// (the middleware sits at the very top of WebServer.MapRoutes), which is what makes AuthEndpoints.RemoteAddress() key
/// on the real client behind e.g. Nginx Proxy Manager. IPv4-mapped IPv6 forms collapse to their IPv4 shape like
/// AuthEndpoints.RemoteAddress does, so one proxy can't be two entries.</summary>
public sealed record ProxyTrust(IReadOnlyList<IPAddress> KnownProxies, IReadOnlyList<IPNetwork> KnownNetworks)
{
    /// <summary>Parses raw IP-or-CIDR entries ("10.0.0.5", "127.0.0.0/8", "fd00::/8"). Throws FormatException naming the
    /// offending entry for anything that is not an address or an address/prefix pair with a prefix valid for its family —
    /// a typo'd trust list must fail startup loud, never silently trust less (or more) than the operator meant.</summary>
    public static ProxyTrust Parse(IEnumerable<string> entries)
    {
        var proxies = new List<IPAddress>();
        var networks = new List<IPNetwork>();
        foreach (var raw in entries)
        {
            var entry = raw.Trim();
            if (entry.Length == 0)
            {
                continue; // tolerant here only because the collector already drops empties; keeps direct callers safe
            }

            IPAddress ip;
            var slash = entry.IndexOf('/');
            try
            {
                ip = Normalize(IPAddress.Parse(slash < 0 ? entry : entry[..slash]));
            }
            catch (FormatException)
            {
                throw new FormatException($"--web-trust-proxy: '{entry}' is neither an IP address nor an IP/CIDR network");
            }

            if (slash < 0)
            {
                proxies.Add(ip);
                continue;
            }

            if (!int.TryParse(entry[(slash + 1)..], out var prefix) || prefix < 0 || prefix > (ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128))
            {
                throw new FormatException($"--web-trust-proxy: '{entry}' has an invalid /prefix (IPv4 ≤ 32, IPv6 ≤ 128)");
            }

            networks.Add(new IPNetwork(ip, prefix));
        }

        return new ProxyTrust(proxies, networks);
    }

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
}
