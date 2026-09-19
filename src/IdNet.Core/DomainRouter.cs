using System.Collections.Concurrent;
using System.Net;

namespace IdNet.Core;

/// <summary>Passive domain awareness for full-tunnel exit routing. The client cannot route by domain directly —
/// packets carry IPs — so it watches the DNS that already rides the tunnel: every query and answer passes through
/// the TUN, and an answer's question section names the domain its A records belong to. The learned
/// <c>IP → domain(s)</c> map (TTL-bounded, size-bounded) then lets <see cref="MeshNode"/> pick the exit node a
/// routing policy assigned to the destination's domain.
/// Nothing is synthesized or intercepted: the resolver exchange happens exactly as before, this only OBSERVES it.
/// What it cannot see (DoH/DoT to port 443, responses to unobserved queries) simply has no domain — that traffic
/// goes to the policy's default exit, which is the safe and predictable behavior.</summary>
public sealed class DomainRouter
{
    private sealed record Entry(string Domain, DateTime ExpiresUtc);

    private const int MaxDomainsPerIp = 16;   // one CDN address may serve many names; bound the fan-out
    private const int MaxTotalEntries = 8192; // soft memory cap: a DNS-flooded session expires everything and starts over
    private const int MinTtlSeconds = 30;     // a ttl of 0 must not evict the mapping before the first data packet
    private const int MaxTtlSeconds = 24 * 3600;

    private readonly ConcurrentDictionary<IPAddress, List<Entry>> _byIp = new();
    private readonly Func<DateTime> _now;
    private readonly Action<string>? _diag;

    /// <param name="now">Clock (tests pin it); defaults to UtcNow.</param>
    /// <param name="diag">Optional diagnostics sink (malformed-but-interested DNS, cache resets).</param>
    public DomainRouter(Func<DateTime>? now = null, Action<string>? diag = null)
    {
        _now = now ?? (() => DateTime.UtcNow);
        _diag = diag;
    }

    /// <summary>Feed one IP packet read from the TUN. Only IPv4/UDP/53 is inspected (DNS in both directions);
    /// everything else is ignored. Returns true when the packet was a DNS message we could parse.</summary>
    public bool Observe(ReadOnlySpan<byte> ipPacket)
    {
        if (ipPacket.Length < 20 || (ipPacket[0] >> 4) != 4) return false; // IPv4 only (the mesh is)
        var ihl = (ipPacket[0] & 0x0F) * 4;
        if (ihl < 20 || ipPacket.Length < ihl + 8) return false;           // IHL + UDP header must be present
        if (ipPacket[9] != 17) return false;                               // 17 = UDP; TCP DNS is opaque to us
        // Either direction of a resolver exchange: queries carry 53 as the destination port, answers as the
        // SOURCE port (the destination is the app's ephemeral port) — both must be seen to learn anything.
        var srcPort = (ipPacket[ihl] << 8) | ipPacket[ihl + 1];
        var dstPort = (ipPacket[ihl + 2] << 8) | ipPacket[ihl + 3];
        if (srcPort != 53 && dstPort != 53) return false;
        return ObserveDns(ipPacket[(ihl + 8)..]);
    }

    private bool ObserveDns(ReadOnlySpan<byte> dns)
    {
        // The QR bit decides the direction BEFORE any parsing: TryParseQuery succeeds for answers too (it only
        // reads header + question), so trying it first would swallow every response.
        if (dns.Length < 4) return false;
        var isResponse = (dns[2] & 0x80) != 0;

        if (!isResponse)
        {
            if (DnsWire.TryParseQuery(dns, out _, out var name, out _, out _))
            {
                // A query names the domain but resolves nothing yet — the answer (same transaction, its question
                // section echoes this name) is what populates the map. Kept for diagnostics only.
                _diag?.Invoke($"routing: dns query for '{name}' observed");
                return true;
            }
            _diag?.Invoke("routing: dns message did not parse as a query — ignored");
            return false;
        }

        if (DnsWire.TryParseResponse(dns, out _, out var rcode, out var question, out var answers))
        {
            if (rcode != DnsWire.RcodeNoError || question.Length == 0) return true; // NXDOMAIN/etc: no A records to trust
            var now = _now();
            foreach (var (type, ttl, ip) in answers)
            {
                if (type != DnsWire.TypeA || ip is null) continue; // IPv4 A records only
                Record(question, ip, now.AddSeconds(ClampTtl(ttl)));
            }
            return true;
        }

        _diag?.Invoke("routing: dns response did not parse — ignored");
        return false;
    }

    private void Record(string domain, IPAddress ip, DateTime expiresUtc)
    {
        if (_byIp.Count > MaxTotalEntries)
        {
            _byIp.Clear(); // over the soft cap: drop everything (all stale-ish) rather than grow without bound
            _diag?.Invoke("routing: dns cache exceeded its size cap — reset");
        }
        var now = _now();
        _byIp.AddOrUpdate(ip,
            _ => [new Entry(domain, expiresUtc)],
            (_, cur) =>
            {
                // Copy-on-write per IP: readers (the TUN hot path) hold the immutable list reference.
                var next = cur.Where(e => e.ExpiresUtc > now).ToList();
                next.RemoveAll(e => e.Domain == domain); // re-observe refreshes in place
                if (next.Count >= MaxDomainsPerIp) next.RemoveAt(0);
                next.Add(new Entry(domain, expiresUtc));
                return next;
            });
    }

    /// <summary>The exit name for traffic to <paramref name="ip"/> under <paramref name="policy"/>: the first rule
    /// (in policy order) matching ANY domain learned for the IP, else the policy's default exit (null when the
    /// policy names none — the caller then falls back to the first advertised exit). Unknown IPs resolve to the
    /// default: domain routing never blackholes, it only steers.</summary>
    public string? ExitFor(IPAddress ip, RoutingPolicy policy)
    {
        var now = _now();
        if (_byIp.TryGetValue(ip, out var entries))
            foreach (var e in entries)
            {
                if (e.ExpiresUtc <= now) continue;
                if (policy.RuleMatch(e.Domain) is { } exit) return exit;
            }
        return policy.DefaultExit;
    }

    /// <summary>Drop expired entries (called from the node's keepalive sweep). Returns how many entries survived.</summary>
    public int ExpireSweep()
    {
        var now = _now();
        int alive = 0;
        foreach (var (ip, entries) in _byIp)
        {
            var kept = entries.Where(e => e.ExpiresUtc > now).ToList();
            if (kept.Count == 0) _byIp.TryRemove(ip, out _);
            else { alive += kept.Count; if (kept.Count != entries.Count) _byIp[ip] = kept; }
        }
        return alive;
    }

    private static int ClampTtl(int ttl) => Math.Clamp(ttl, MinTtlSeconds, MaxTtlSeconds);
}
