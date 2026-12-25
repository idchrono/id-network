using System.Collections.Concurrent;
using System.Net;

namespace IdNet.Client.Tunnel;

/// <summary>The per-session IP→domain observation map (plan exit-node-domain-rules): the mesh only ever sees IPs, so a
/// domain rule can match traffic only through what this machine's resolver observed. Fed by the local forwarding
/// resolver's answers (<see cref="Record"/>), consulted on every TUN packet through the engine-wired session lookup
/// (<see cref="DomainsFor"/> handed to the mesh node as <c>Options.DomainsFor</c>) — the observation the ONE table's
/// <c>domain</c> rows steer by. Entries carry TTL expiry — last-resolved-name staleness is bounded by it, and one IP can
/// legitimately map from several domains (shared/CDN addresses): all live names are returned. Owned per session; dispose
/// on teardown.</summary>
public sealed class IpDomainMap : IDisposable
{
    /// <summary>TTL floor: answers with shorter TTLs would churn the map uselessly — a few seconds of staleness is cheaper.</summary>
    public const int DefaultMinTtlSeconds = 5;

    /// <summary>TTL cap: bounds how long an unrefreshed mapping can steer traffic after its name moved on.</summary>
    public const int DefaultMaxTtlSeconds = 3600;

    private sealed record Entry(string Domain, long ExpiresAtUtcTicks);

    /// <summary>One captured domain's history (plan exit-node-domain-capture): how often it resolved this session and when.
    /// This is HISTORY for the user — deliberately NOT TTL-expired like the routing entries above.</summary>
    public sealed record CapturedDomain(string Domain, int Count, DateTime FirstSeenUtc, DateTime LastSeenUtc);

    /// <summary>The capture registry's entry cap (LRU by last-seen): a chatty resolver must not grow it without bound — 10k
    /// unique names is far past any single app run.</summary>
    public const int DefaultCaptureLimit = 10_000;

    private sealed class CapEntry
    {
        public required int Count;
        public required DateTime FirstSeenUtc;
        public required DateTime LastSeenUtc;
    }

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

    // The capture registry (plan exit-node-domain-capture): every unique name resolved this session with its count and
    // first/last-seen. Separate from the TTL'd routing entries above on purpose — it is history for the user to turn into
    // rules, not a live steering input; nothing here may let it affect DomainsFor()/LiveIps(). One lock: updates come from
    // the resolver thread and reads are rare (UI poll ≤1/s), so simplicity beats fine-grained concurrency.
    private readonly object _captureGate = new();
    private readonly Dictionary<string, CapEntry> _captured = [];
    private readonly int _captureLimit;

    /// <param name="minTtlSeconds">Clamp floor for recorded TTLs (tests shrink it).</param>
    /// <param name="maxTtlSeconds">Clamp cap for recorded TTLs.</param>
    /// <param name="captureLimit">Cap on the capture registry's unique domains, LRU by last-seen (tests shrink it).</param>
    public IpDomainMap(int minTtlSeconds = DefaultMinTtlSeconds, int maxTtlSeconds = DefaultMaxTtlSeconds, int captureLimit = DefaultCaptureLimit)
    {
        _minTtl = Math.Max(1, minTtlSeconds);
        _maxTtl = Math.Max(_minTtl, maxTtlSeconds);
        _captureLimit = Math.Max(1, captureLimit);
        // Memory hygiene only — correctness comes from the lazy expiry on every read. 60 s keeps a quiet session bounded.
        _sweeper = new Timer(_ => { try { Sweep(); } catch { /* best effort */ } }, null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    }

    /// <summary>Test seam (#446): runs between <see cref="Record"/>'s list fetch and its lock, with the fetched list
    /// already mapped — null in production, so the race window never exists outside tests. The regression tests set a
    /// one-shot callback that runs <see cref="Sweep"/>/<see cref="LiveIps"/> inside the window to drive the remover
    /// half of the race deterministically.</summary>
    internal Action<IPAddress>? AfterListFetchedForTest;

    /// <summary>Records that <paramref name="name"/> resolved to these IPs (one resolver answer). The TTL is clamped into
    /// [min,max]; re-recording a domain for an IP refreshes its expiry. Thread-safe — called from the resolver thread.</summary>
    public void Record(string name, IReadOnlyCollection<IPAddress> ips, int ttlSeconds)
    {
        var domain = (name ?? "").TrimEnd('.').ToLowerInvariant();
        if (domain.Length == 0 || ips.Count == 0)
        {
            return;
        }

        lock (_captureGate) // the capture registry: one count per resolver answer, LRU-capped by last-seen
        {
            var seenAt = DateTime.UtcNow;
            if (!_captured.TryGetValue(domain, out var cap))
            {
                while (_captured.Count >= _captureLimit && EvictOldestSeenLocked()) { } // a chatty resolver must not grow it past the cap
                _captured[domain] = new CapEntry { Count = 1, FirstSeenUtc = seenAt, LastSeenUtc = seenAt };
            }
            else { cap.Count++; cap.LastSeenUtc = seenAt; }
        }

        lock (_recentGate) // the observation ring: newest first so the UI shows what just happened
        {
            _recent.Insert(0, new Observation(domain, ips.First().ToString(), DateTime.UtcNow)); // non-empty: guarded above
            if (_recent.Count > RecentLimit)
            {
                _recent.RemoveAt(_recent.Count - 1);
            }
        }

        var expiry = DateTime.UtcNow.AddSeconds(Math.Clamp(ttlSeconds, _minTtl, _maxTtl)).Ticks;
        foreach (var ip in ips)
        {
            while (true)
            {
                var list = GetList(ip);
                AfterListFetchedForTest?.Invoke(ip); // test seam (#446): the remover runs in the fetch→lock window
                lock (list)
                {
                    // #446: write ONLY into the list that is still mapped for this IP. A remover (Sweep/LiveIps) can
                    // drop it between GetOrAdd and the lock — writing into it then would lose the answer into an
                    // unreachable list until the name is resolved again (one TTL of silently missing domain rows).
                    // Fetch the mapped list again instead: a fresh list is non-empty the moment this adds to it under
                    // its lock, and removers only drop empty lists, so the retry succeeds on the next fetch.
                    if (!_map.TryGetValue(ip, out var mapped) || !ReferenceEquals(mapped, list))
                    {
                        continue;
                    }

                    RemoveExpired(list, DateTime.UtcNow.Ticks); // drop what already died while we are here
                    RefreshOrAdd(list, domain, expiry);         // re-recording a name for an IP refreshes its expiry
                    break;
                }
            }
        }
        Changed?.Invoke(); // the live set changed (or at least one entry's expiry moved) — subscribers re-derive their state; idempotent by design
    }

    private static void RefreshOrAdd(List<Entry> list, string domain, long expiry)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Domain == domain) { list[i] = new Entry(domain, expiry); return; }
        }

        list.Add(new Entry(domain, expiry));
    }

    /// <summary>All LIVE domain names this IP was last resolved from (empty when unmapped or everything expired). The TUN
    /// hot path calls this per packet: reads take the per-IP lock and filter by expiry lazily.</summary>
    public IReadOnlyList<string> DomainsFor(IPAddress ip)
    {
        if (!_map.TryGetValue(ip, out var list))
        {
            return [];
        }

        lock (list)
        {
            var now = DateTime.UtcNow.Ticks;
            RemoveExpired(list, now);
            if (list.Count == 0)
            {
                return [];
            }

            var names = new string[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                names[i] = list[i].Domain;
            }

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
        {
            lock (kv.Value)
            {
                RemoveExpired(kv.Value, now); // sweep as we go — a dead IP must not steer routes
                if (kv.Value.Count > 0)
                {
                    ips.Add(kv.Key);
                }
                else
                {
                    TryRemoveIfEmpty(kv.Key, kv.Value);
                }
            }
        }

        return ips;
    }

    /// <summary>The most recent resolver observations, newest first (capped at <see cref="RecentLimit"/>). Display-only:
    /// proves to a user that their machine's DNS answers are actually being observed while rules are active.</summary>
    public IReadOnlyList<Observation> Recent
    {
        get
        {
            lock (_recentGate)
            {
                return _recent.ToList();
            }
        }
    }

    /// <summary>Drops the least-recently-seen captured domain (called with <c>_captureGate</c> held while at the cap). True when it removed one.</summary>
    private bool EvictOldestSeenLocked()
    {
        string? oldest = null;
        var oldestAt = DateTime.MaxValue;
        foreach (var kv in _captured)
        {
            if (kv.Value.LastSeenUtc < oldestAt) { oldestAt = kv.Value.LastSeenUtc; oldest = kv.Key; }
        }

        return oldest is not null && _captured.Remove(oldest);
    }

    /// <summary>How many unique domains this session has captured so far — the badge count for the UI's capture table.</summary>
    public int CaptureCount { get { lock (_captureGate) { return _captured.Count; } } }

    /// <summary>The full capture registry as an ordered snapshot, most-recently-seen first (plan exit-node-domain-capture):
    /// what the web API and CLI turn into rules. A copy — safe to iterate off this object.</summary>
    public IReadOnlyList<CapturedDomain> CapturedDomains()
    {
        lock (_captureGate)
        {
            return _captured.Select(kv => new CapturedDomain(kv.Key, kv.Value.Count, kv.Value.FirstSeenUtc, kv.Value.LastSeenUtc))
                .OrderByDescending(d => d.LastSeenUtc).ThenBy(d => d.Domain)
                .ToList();
        }
    }

    /// <summary>Empties the capture registry only — a fresh round (a new observing session starts one; the UI/CLI Clear does it
    /// mid-session WITHOUT reconnect). The live IP→domain routing entries keep their TTL behavior untouched.</summary>
    public void ClearCapture()
    {
        lock (_captureGate)
        {
            _captured.Clear();
        }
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
            {
                lock (kv.Value)
                {
                    RemoveExpired(kv.Value, now);
                    n += kv.Value.Count;
                }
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
        {
            lock (kv.Value)
            {
                if (RemoveExpired(kv.Value, now)) { TryRemoveIfEmpty(kv.Key, kv.Value); removedAny = true; }
            }
        }

        if (removedAny)
        {
            Changed?.Invoke();
        }
    }

    private static bool RemoveExpired(List<Entry> list, long nowTicks)
    {
        var removed = false;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].ExpiresAtUtcTicks <= nowTicks) { list.RemoveAt(i); removed = true; }
        }

        return removed;
    }

    /// <summary>Drops an IP whose list went empty — but only the EXACT list the caller inspected, and only while that
    /// list is still mapped (value-conditional removal). The caller holds this list's lock when it calls — the emptiness
    /// check below rides that lock — and a concurrent <see cref="Record"/> may have fetched this list before the removal
    /// and re-checks the mapping under the lock afterwards; re-reading the key here instead would remove whatever is
    /// mapped NOW, possibly a newer list this inspection never saw (#446). Invariant (#446): a list is removed only
    /// empty, only under its own lock and only if still mapped; <see cref="Record"/> writes only into a list it has
    /// seen mapped while holding its lock.</summary>
    private void TryRemoveIfEmpty(IPAddress ip, List<Entry> list)
    {
        if (list.Count == 0)
        {
            _map.TryRemove(new KeyValuePair<IPAddress, List<Entry>>(ip, list)); // removes only while that exact list is still mapped
        }
    }

    private List<Entry> GetList(IPAddress ip) => _map.GetOrAdd(ip, _ => new List<Entry>());

    public void Dispose() => _sweeper.Dispose();
}
