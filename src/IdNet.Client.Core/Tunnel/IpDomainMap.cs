using System.Collections.Concurrent;
using System.Net;

namespace IdNet.Client.Tunnel;

/// <summary>The per-session IP→domain observation map (plan exit-node-domain-rules): the mesh only ever sees IPs, so a
/// domain rule can match traffic only through what this machine's resolver observed. Fed by the local forwarding
/// resolver's answers (<see cref="Record"/>), consulted on every TUN packet via the host's GatewayCandidatesFor closure
/// (<see cref="DomainsFor"/>). Entries carry TTL expiry — last-resolved-name staleness is bounded by it, and one IP can
/// legitimately map from several domains (shared/CDN addresses): all live names are returned. Owned per session; dispose
/// on teardown.</summary>
public sealed class IpDomainMap : IDisposable
{
    /// <summary>TTL floor: answers with shorter TTLs would churn the map uselessly — a few seconds of staleness is cheaper.</summary>
    public const int DefaultMinTtlSeconds = 5;

    /// <summary>TTL cap: bounds how long an unrefreshed mapping can steer traffic after its name moved on.</summary>
    public const int DefaultMaxTtlSeconds = 3600;

    private sealed record Entry(string Domain, long ExpiresAtUtcTicks);

    /// <summary>One resolver observation as it arrived (verification aid: "did the site I just opened get seen?"). Newest first.</summary>
    public sealed record Observation(string Domain, string FirstIp, DateTime AtUtc);

    /// <summary>How many recent observations to keep for display — a ring, not history.</summary>
    public const int RecentLimit = 10;

    /// <summary>Raised after the LIVE set of name→IP mappings changed (a record added/refreshed an entry, or a sweep removed
    /// one). Subscribers must marshal and stay fast — it fires from the resolver thread and the sweeper timer. Plan
    /// local-exit-node: this is what drives the dynamic per-destination routes.</summary>
    public event Action? Changed;

    private readonly ConcurrentDictionary<IPAddress, List<Entry>> _map = new();
    private readonly Timer _sweeper;
    private readonly int _minTtl, _maxTtl;
    private readonly object _recentGate = new();
    private readonly List<Observation> _recent = []; // newest first, capped at RecentLimit — display only, never consulted for routing

    /// <param name="minTtlSeconds">Clamp floor for recorded TTLs (tests shrink it).</param>
    /// <param name="maxTtlSeconds">Clamp cap for recorded TTLs.</param>
    public IpDomainMap(int minTtlSeconds = DefaultMinTtlSeconds, int maxTtlSeconds = DefaultMaxTtlSeconds)
    {
        _minTtl = Math.Max(1, minTtlSeconds);
        _maxTtl = Math.Max(_minTtl, maxTtlSeconds);
        // Memory hygiene only — correctness comes from the lazy expiry on every read. 60 s keeps a quiet session bounded.
        _sweeper = new Timer(_ => { try { Sweep(); } catch { /* best effort */ } }, null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    }

    /// <summary>Records that <paramref name="name"/> resolved to these IPs (one resolver answer). The TTL is clamped into
    /// [min,max]; re-recording a domain for an IP refreshes its expiry. Thread-safe — called from the resolver thread.</summary>
    public void Record(string name, IReadOnlyCollection<IPAddress> ips, int ttlSeconds)
    {
        var domain = (name ?? "").TrimEnd('.').ToLowerInvariant();
        if (domain.Length == 0 || ips.Count == 0) return;

        lock (_recentGate) // the observation ring: newest first so the UI shows what just happened
        {
            _recent.Insert(0, new Observation(domain, ips.First().ToString(), DateTime.UtcNow)); // non-empty: guarded above
            if (_recent.Count > RecentLimit) _recent.RemoveAt(_recent.Count - 1);
        }

        var expiry = DateTime.UtcNow.AddSeconds(Math.Clamp(ttlSeconds, _minTtl, _maxTtl)).Ticks;
        foreach (var ip in ips)
        {
            var list = GetList(ip);
            lock (list)
            {
                RemoveExpired(list, DateTime.UtcNow.Ticks); // drop what already died while we are here
                RefreshOrAdd(list, domain, expiry);         // re-recording a name for an IP refreshes its expiry
            }
        }
        Changed?.Invoke(); // the live set changed (or at least one entry's expiry moved) — subscribers re-derive their state; idempotent by design
    }

    private static void RefreshOrAdd(List<Entry> list, string domain, long expiry)
    {
        for (var i = 0; i < list.Count; i++) if (list[i].Domain == domain) { list[i] = new Entry(domain, expiry); return; }
        list.Add(new Entry(domain, expiry));
    }

    /// <summary>All LIVE domain names this IP was last resolved from (empty when unmapped or everything expired). The TUN
    /// hot path calls this per packet: reads take the per-IP lock and filter by expiry lazily.</summary>
    public IReadOnlyList<string> DomainsFor(IPAddress ip)
    {
        if (!_map.TryGetValue(ip, out var list)) return [];
        lock (list)
        {
            var now = DateTime.UtcNow.Ticks;
            RemoveExpired(list, now);
            if (list.Count == 0) return [];
            var names = new string[list.Count];
            for (var i = 0; i < list.Count; i++) names[i] = list[i].Domain;
            return names;
        }
    }

    /// <summary>Every IP that currently has ≥1 live name mapping (plan local-exit-node — the universe the per-destination
    /// route diff runs over). Entries expire lazily, like every other read here; a fully-dead IP is dropped as we go.</summary>
    public IReadOnlyCollection<IPAddress> LiveIps()
    {
        var now = DateTime.UtcNow.Ticks;
        var ips = new List<IPAddress>();
        foreach (var kv in _map)
            lock (kv.Value)
            {
                RemoveExpired(kv.Value, now); // sweep as we go — a dead IP must not steer routes
                if (kv.Value.Count > 0) ips.Add(kv.Key); else TryRemoveIfEmpty(kv.Key);
            }
        return ips;
    }

    /// <summary>The most recent resolver observations, newest first (capped at <see cref="RecentLimit"/>). Display-only:
    /// proves to a user that their machine's DNS answers are actually being observed while rules are active.</summary>
    public IReadOnlyList<Observation> Recent
    {
        get { lock (_recentGate) return _recent.ToList(); }
    }

    /// <summary>The number of LIVE (unexpired) name→IP mappings currently steering traffic — 0 means the observation is
    /// either not running or nothing has resolved yet. Counts lazily-expired entries out, like every other read.</summary>
    public int LiveNameCount
    {
        get
        {
            var now = DateTime.UtcNow.Ticks;
            var n = 0;
            foreach (var kv in _map)
                lock (kv.Value)
                {
                    RemoveExpired(kv.Value, now);
                    n += kv.Value.Count;
                }
            return n;
        }
    }

    /// <summary>Removes every expired entry machine-wide and the IPs left empty — also what the periodic sweeper runs.
    /// Fires <see cref="Changed"/> only when something actually died (a quiet sweep must not churn subscribers).</summary>
    public void Sweep()
    {
        var now = DateTime.UtcNow.Ticks;
        var removedAny = false;
        foreach (var kv in _map)
            lock (kv.Value)
                if (RemoveExpired(kv.Value, now)) { TryRemoveIfEmpty(kv.Key); removedAny = true; }
        if (removedAny) Changed?.Invoke();
    }

    private static bool RemoveExpired(List<Entry> list, long nowTicks)
    {
        var removed = false;
        for (var i = list.Count - 1; i >= 0; i--)
            if (list[i].ExpiresAtUtcTicks <= nowTicks) { list.RemoveAt(i); removed = true; }
        return removed;
    }

    /// <summary>Drops an IP whose list is empty — under its lock, so a concurrent Record cannot lose entries to the removal.</summary>
    private void TryRemoveIfEmpty(IPAddress ip)
    {
        if (!_map.TryGetValue(ip, out var list)) return;
        lock (list) if (list.Count == 0) _map.TryRemove(ip, out _);
    }

    private List<Entry> GetList(IPAddress ip) => _map.GetOrAdd(ip, _ => new List<Entry>());

    public void Dispose() => _sweeper.Dispose();
}
