using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http; // HttpContext for ProxyTrustState's per-request forwarded-headers rewrite (the IPNetwork type itself stays aliased inside)

namespace IdNet.Server.Web;

/// <summary>The parsed <c>IDNET_WEB_TRUST_PROXY</c> / settings.json trust list (plan
/// admin-public-exposure-hardening task 04; spec #236 moved the per-request truth into
/// <see cref="ProxyTrustState"/>): peer addresses (<see cref="KnownProxies"/>) and networks
/// (<see cref="KnownNetworks"/>) whose <c>X-Forwarded-For</c> / <c>X-Forwarded-Proto</c> headers this server believes.
/// Plain IPs land in KnownProxies, CIDR entries in KnownNetworks. When a request's TCP peer matches neither, the trust
/// check drops those headers entirely, so spoofing can neither mint fresh login-lockout buckets nor hide the true source;
/// when it matches, <c>HttpContext.Connection.RemoteIpAddress</c> is rewritten to the forwarded client IP before ANY route
/// runs (the check sits at the very top of WebServer.MapRoutes), which is what makes AuthEndpoints.RemoteAddress() key
/// on the real client behind e.g. Nginx Proxy Manager. IPv4-mapped IPv6 forms collapse to their IPv4 shape like
/// AuthEndpoints.RemoteAddress does, so one proxy can't be two entries.</summary>
public sealed record ProxyTrust(IReadOnlyList<IPAddress> KnownProxies, IReadOnlyList<IPNetwork> KnownNetworks)
{
    /// <summary>Parses raw IP-or-CIDR entries ("10.0.0.5", "127.0.0.0/8", "fd00::/8"). Throws FormatException naming the
    /// offending entry for anything that is not an address or an address/prefix pair with a prefix valid for its family —
    /// a typo'd trust list must fail loud, never silently trust less (or more) than the operator meant.</summary>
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
                throw new FormatException($"trust-proxy: '{entry}' is neither an IP address nor an IP/CIDR network");
            }

            if (slash < 0)
            {
                proxies.Add(ip);
                continue;
            }

            if (!int.TryParse(entry[(slash + 1)..], out var prefix) || prefix < 0 || prefix > (ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128))
            {
                throw new FormatException($"trust-proxy: '{entry}' has an invalid /prefix (IPv4 ≤ 32, IPv6 ≤ 128)");
            }

            networks.Add(new IPNetwork(ip, prefix));
        }

        return new ProxyTrust(proxies, networks);
    }

    internal static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
}

/// <summary>The LIVE forwarded-headers trust (spec #236 task 02): Kestrel's stock ForwardedHeadersMiddleware snapshots
/// <c>KnownProxies</c> at construction, so a settings change could never reach it — this holder replaces it with a
/// volatile snapshot read on EVERY request, one instance shared by both Kestrel hosts (loopback + mesh listener). An
/// env-pinned list (<c>IDNET_WEB_TRUST_PROXY</c> set at boot — Program.cs decides) freezes the snapshot for the whole
/// process: <c>PUT /api/settings/trust-proxy</c> may still persist, but callers must not <see cref="SetEffective"/> then;
/// GET reports the env source. With the snapshot null the headers still get stripped — spoofable headers never reach
/// consumers, exactly like the old "middleware registered, peer unknown" path.</summary>
public sealed class ProxyTrustState
{
    /// <summary>The forwarded headers the check consumes; both are removed after processing (trusted or not) so nothing
    /// downstream can read what this very request refused to believe — the stock middleware's posture.</summary>
    public const string ForwardedForHeader = "X-Forwarded-For";
    public const string ForwardedProtoHeader = "X-Forwarded-Proto";

    private volatile ProxyTrust? _trust; // read per request by ApplyForwardedHeaders; written only by SetEffective

    /// <param name="boot">The boot-resolved effective list (env override beats the settings.json list), null = nothing
    /// trusted yet. A registered-but-null snapshot still STRIPS forwarded headers — only an absent state (no middleware)
    /// lets them through untouched.</param>
    public ProxyTrustState(ProxyTrust? boot) => _trust = boot;

    /// <summary>The snapshot the next request will see (GET /api/server-style reads for tests/diagnostics).</summary>
    public ProxyTrust? Trust => _trust;

    /// <summary>Swaps the snapshot — the LIVE half of <c>PUT /api/settings/trust-proxy</c>: the very next request on any
    /// host keys on the new list (login lockout + join-link origin included, they read the remapped
    /// RemoteIpAddress/Scheme). Null = trust nothing.</summary>
    public void SetEffective(ProxyTrust? trust) => _trust = trust;

    /// <summary>Per-request forwarded-headers processing, mirroring the semantics Kestrel's middleware had when the trust
    /// list was boot-frozen: a peer outside the list gets its forwarded headers dropped entirely; a trusted peer gets
    /// <c>RemoteIpAddress</c> rewritten right-to-left through XFF until the first UNKNOWN hop (all-known ⇒ the leftmost),
    /// and a valid X-Forwarded-Proto replaces the scheme. Unparsable XFF entries stop the walk (never skipped forward).
    /// Cheap by design: one volatile read + a linear scan of the operator's list per request.</summary>
    public void ApplyForwardedHeaders(HttpContext ctx)
    {
        var request = ctx.Request;
        var forHeader = request.Headers[ForwardedForHeader];
        var protoHeader = request.Headers[ForwardedProtoHeader];

        var trust = _trust;
        var peer = ctx.Connection.RemoteIpAddress;
        if (trust is null || peer is null || !IsKnown(trust, ProxyTrust.Normalize(peer)))
        {
            // Untrusted (or nothing trusted yet): the headers are dropped, the peer address stands.
            if (forHeader.Count > 0)
            {
                request.Headers.Remove(ForwardedForHeader);
            }

            if (protoHeader.Count > 0)
            {
                request.Headers.Remove(ForwardedProtoHeader);
            }

            return;
        }

        if (forHeader.Count > 0)
        {
            // Last header wins like the stock middleware; right-most entry is the closest proxy.
            var parts = (forHeader[^1] ?? string.Empty).Split(',');
            for (var i = parts.Length - 1; i >= 0; i--)
            {
                if (!IPAddress.TryParse(parts[i].Trim(), out var hop))
                {
                    break; // garbage stops the walk — never jump past an entry we cannot parse
                }

                hop = ProxyTrust.Normalize(hop);
                ctx.Connection.RemoteIpAddress = hop;
                if (!IsKnown(trust, hop))
                {
                    break; // first hop outside the trust list: that is the client behind our proxies
                }
            }

            request.Headers.Remove(ForwardedForHeader);
        }

        if (protoHeader.Count > 0)
        {
            var proto = protoHeader[^1]?.Trim();
            if (string.Equals(proto, "https", StringComparison.OrdinalIgnoreCase) || string.Equals(proto, "http", StringComparison.OrdinalIgnoreCase))
            {
                request.Scheme = proto!.ToLowerInvariant();
            }

            request.Headers.Remove(ForwardedProtoHeader);
        }
    }

    private static bool IsKnown(ProxyTrust trust, IPAddress peer) =>
        trust.KnownProxies.Contains(peer) || trust.KnownNetworks.Any(n => n.Contains(peer));
}
