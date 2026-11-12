using System.Net;
using System.Text.RegularExpressions;
using IdNet.Core.Protocol;

namespace IdNet.Client.Tunnel;

/// <summary>The internet-filter methodologies (plan internet-filter #161): <see cref="All"/> refuses every internet-bound
/// destination (LAN, mesh and advertised LANs stay reachable — they never reach the filter), <see cref="Whitelist"/>
/// refuses everything OUTSIDE the list, <see cref="Blacklist"/> refuses only what the list names. <see cref="Off"/> (the
/// absent <c>InternetFilter</c> key) never consults anything. Wire names: <c>all</c> | <c>whitelist</c> | <c>blacklist</c>
/// — <c>off</c> (or no key) is the filter-free file shape.</summary>
public enum InternetFilterMode
{
    Off,
    All,
    Whitelist,
    Blacklist,
}

/// <summary>Wire-name parsing/formatting for <see cref="InternetFilterMode" /> (the <c>ClientDnsModes</c> pattern): trimmed,
/// case-insensitive; <c>off</c> and the empty string parse to <see cref="InternetFilterMode.Off"/>, an unrecognized value
/// to null (the caller decides what garbage means — the store reads it as off, the API rejects it on write).</summary>
public static class InternetFilterModes
{
    public static InternetFilterMode? TryParse(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "off" => InternetFilterMode.Off,
        "all" => InternetFilterMode.All,
        "whitelist" => InternetFilterMode.Whitelist,
        "blacklist" => InternetFilterMode.Blacklist,
        _ => null,
    };

    /// <summary>The stored / API wire name of a mode — <c>off</c> included (the store simply writes no key for it).</summary>
    public static string ToWire(this InternetFilterMode mode) => mode switch
    {
        InternetFilterMode.All => "all",
        InternetFilterMode.Whitelist => "whitelist",
        InternetFilterMode.Blacklist => "blacklist",
        _ => "off",
    };
}

/// <summary>One internet filter's stored state (plan internet-filter #161): the methodology plus the two entry lists —
/// <see cref="Domains"/> are regexes matched against DNS-observed names (shared <c>IpDomainMap</c>, needs dns-forwarding
/// observation) and <see cref="Cidrs"/> IPv4 ranges in <c>a.b.c.d/prefix</c> form (work without any DNS). The lists feed
/// <see cref="InternetFilterMode.Whitelist"/> / <see cref="InternetFilterMode.Blacklist"/> only; <c>all</c> blocks
/// everything and <c>off</c> carries no opinion. A whitelist with two empty lists blocks every internet destination
/// (fail-closed) — the DoH/plain-DNS forwarders ride an engine-side auto-exemption so DNS keeps working.</summary>
public sealed record InternetFilter(InternetFilterMode Mode, IReadOnlyList<string> Domains, IReadOnlyList<string> Cidrs)
{
    public static readonly InternetFilter Off = new(InternetFilterMode.Off, [], []);

    /// <summary>The domain part needs DNS observation (the inert-reason surfaces for exactly this state): a non-empty
    /// domain list under a mode that consults it.</summary>
    public bool WantsObservation => Domains.Count > 0 && Mode is InternetFilterMode.Whitelist or InternetFilterMode.Blacklist;
}

/// <summary>The filter's answer for one internet-bound destination (plan internet-filter #161).</summary>
public enum FilterVerdict
{
    Allow,
    Block,
}

/// <summary>The compiled internet-filter snapshot shared with every live session (plan internet-filter #161) — the same
/// hot-swap shape as <see cref="ExitRoutingPolicy"/>: one immutable snapshot swapped atomically via <c>Volatile.*</c>,
/// a fingerprint so an equivalent re-set fires nothing, and a <see cref="Changed"/> event on real change. The TUN path
/// calls <see cref="VerdictFor"/> per packet; CIDRs match first (they need no DNS), domains ride the shared
/// <c>IpDomainMap</c> view the caller passes in. Entries are validated on WRITE (the store rejects a bad set);
/// <see cref="Set"/> backstops a hand-edited file by SKIPPING an un-compilable entry — a corrupt list must never take
/// the tunnel down, and skipping is fail-closed where it matters (whitelist loses an allow, all/off ignore it).</summary>
public sealed class InternetFilterPolicy
{
    /// <summary>A parsed CIDR in match position: the host bits are already masked off, so a match is one masked compare.</summary>
    private readonly record struct Cidr(uint Network, uint Mask);

    private sealed record Snapshot(InternetFilterMode Mode, Regex[] Domains, Cidr[] Cidrs, bool WantsObservation, string Fingerprint, IReadOnlyList<string> DomainText, IReadOnlyList<string> CidrText);

    private Snapshot _snapshot;

    public InternetFilterPolicy() => _snapshot = Compile(InternetFilterMode.Off, [], []);

    /// <summary>Raised after a swap that actually changed the content (an equivalent re-set is silent). Subscribers must
    /// marshal — it fires from whichever thread saved/edited the settings.</summary>
    public event Action? Changed;

    public InternetFilterMode Mode { get { var s = Volatile.Read(ref _snapshot); return s.Mode; } }

    /// <summary>How many domain regexes are live — ≥1 under a mode that consults them is what asks for DNS observation.</summary>
    public int DomainCount { get { var s = Volatile.Read(ref _snapshot); return s.Domains.Length; } }

    public int CidrCount { get { var s = Volatile.Read(ref _snapshot); return s.Cidrs.Length; } }

    /// <summary>Whether this filter's domain part can ever mean anything (a non-empty list under whitelist/blacklist) —
    /// the engine adds this to its DNS-observation wish and surfaces the inert reason when observation stays off.</summary>
    public bool WantsObservation { get { var s = Volatile.Read(ref _snapshot); return s.WantsObservation; } }

    /// <summary>The full stored state view (mode + raw lists) for state/API/doctor reads — from the live snapshot's source
    /// lists kept alongside the compiled form.</summary>
    public InternetFilter Current { get { var s = Volatile.Read(ref _snapshot); return new InternetFilter(s.Mode, s.DomainText, s.CidrText); } }

    /// <summary>Swaps in a new filter. Atomic for readers; an equivalent re-set (same mode + same entries in order) is a
    /// no-op — <see cref="Changed"/> fires only on real change, so hot reloads never churn live plumbing over an unchanged file.</summary>
    public void Set(InternetFilterMode mode, IEnumerable<string> domains, IEnumerable<string> cidrs)
    {
        var next = Compile(mode, domains, cidrs);
        if (next.Fingerprint == Volatile.Read(ref _snapshot).Fingerprint)
        {
            return; // unchanged — no swap, no event
        }

        Volatile.Write(ref _snapshot, next);
        Changed?.Invoke();
    }

    /// <summary>The verdict for one internet-bound destination: CIDR membership checked first (no DNS dependency), then
    /// the observed-domain regexes. <see cref="InternetFilterMode.All"/> always blocks; whitelist blocks what the list
    /// does not name (an unmapped IP in whitelist mode is a block — fail-closed while its domain mapping is stale);
    /// blacklist blocks only what the list names; off always allows. Never throws.</summary>
    public FilterVerdict VerdictFor(IPAddress destinationIp, IReadOnlyCollection<string>? observedDomains)
    {
        var s = Volatile.Read(ref _snapshot);
        if (s.Mode == InternetFilterMode.Off)
        {
            return FilterVerdict.Allow;
        }

        if (s.Mode == InternetFilterMode.All)
        {
            return FilterVerdict.Block;
        }

        var listed = Listed(s, destinationIp, observedDomains);
        return s.Mode == InternetFilterMode.Whitelist
            ? listed ? FilterVerdict.Allow : FilterVerdict.Block
            : listed ? FilterVerdict.Block : FilterVerdict.Allow;
    }

    private static bool Listed(Snapshot s, IPAddress ip, IReadOnlyCollection<string>? observedDomains)
    {
        // The data plane is IPv4 (IpV4.Destination is the only caller path); a non-IPv4 address matches no v4 CIDR,
        // not even 0.0.0.0/0 — it can still be judged by its observed domains.
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var raw = ToUInt32(ip);
            foreach (var c in s.Cidrs)
            {
                if ((raw & c.Mask) == c.Network)
                {
                    return true;
                }
            }
        }

        if (s.Domains.Length == 0 || observedDomains is not { Count: > 0 })
        {
            return false;
        }

        foreach (var d in observedDomains)
        {
            foreach (var r in s.Domains)
            {
                if (r.IsMatch(d))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Compiles one snapshot: regexes case-insensitive and culture-invariant (DNS names carry neither), CIDRs
    /// through the shared <see cref="LanCidr"/> grammar; entries that fail to compile — possible only via a hand-edited
    /// file, every write path validates — are skipped (see the type doc). The fingerprint is the content identity for
    /// the no-op check: mode + every raw entry in order.</summary>
    private static Snapshot Compile(InternetFilterMode mode, IEnumerable<string> domains, IEnumerable<string> cidrs)
    {
        var domainList = domains.Select(d => (d ?? "").Trim()).Where(d => d.Length > 0).ToList();
        var cidrList = cidrs.Select(c => (c ?? "").Trim()).Where(c => c.Length > 0).ToList();

        var compiled = new List<Regex>(domainList.Count);
        foreach (var d in domainList)
        {
            try { compiled.Add(new Regex(d, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)); }
            catch (ArgumentException) { /* hand-edited garbage — skipped, writes validate */ }
        }

        var parsed = new List<Cidr>(cidrList.Count);
        foreach (var c in cidrList)
        {
            if (LanCidr.TryParse(c, out var p))
            {
                parsed.Add(new Cidr(p.Network, Mask(p.PrefixLen)));
            }
        }

        var fp = mode.ToWire() + "\u0001" + string.Join("\u0002", domainList) + "\u0003" + string.Join("\u0002", cidrList);
        var wants = domainList.Count > 0 && mode is InternetFilterMode.Whitelist or InternetFilterMode.Blacklist;
        return new Snapshot(mode, [.. compiled], [.. parsed], wants, fp, domainList, cidrList);
    }

    private static uint Mask(int prefixLen) => prefixLen == 0 ? 0u : ~0u << (32 - prefixLen);

    private static uint ToUInt32(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }
}
