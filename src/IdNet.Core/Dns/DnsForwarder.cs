using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using IdNet.Core.Logging;

namespace IdNet.Core.Dns;

/// <summary>
/// The shared forward path between the local responders (plan dns-doh-failover-cache): one call in, one answer out,
/// with three capabilities the single-<see cref="DohClient"/> wiring never had — an ordered provider list tried
/// sequentially (provider 1 fails → the same query goes to provider 2), a per-provider cooldown breaker (repeated
/// failures park a provider for a backoff window instead of paying its timeout on every query), and a single-flight
/// join (concurrent identical queries cost one upstream request). The TTL cache with serve-stale lives on top of
/// this same pipeline.
/// Contract mirrors <see cref="DohClient.ResolveAsync"/>: raw DNS query bytes in, raw response bytes out,
/// <c>null</c> = the caller answers SERVFAIL. The question id of every waiter's response is its own.
/// Errors surface as ONE aggregated event per failed query, only after the whole list is exhausted — a mid-list
/// failover is a non-event. Owns and disposes its clients.</summary>
public sealed class DnsForwarder : IDisposable
{
    /// <summary>A configured list entry (plan dns-forwarding #135): for a DoH slot the resolved endpoint URL (+ the
    /// session's pins for its host, null = dial by name); for a PLAIN slot the parsed <see cref="Endpoint"/> and the
    /// entry's text ("192.168.1.1:5300"). <c>Endpoint != null</c> is what makes the slot plain.</summary>
    public sealed record Provider(string Entry, IReadOnlyList<IPAddress>? Pins = null, IPEndPoint? Endpoint = null)
    {
        public bool IsPlain => Endpoint is not null;
    }

    /// <summary>The failure carried by <see cref="AllProvidersFailed"/>: the last provider dialed and its last error.</summary>
    public sealed record ExhaustedFailure(string ProviderUrl, string? Message, DateTime AtUtc);

    public static readonly TimeSpan CooldownFirst = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CooldownCap = TimeSpan.FromMinutes(5);
    public const int FailuresToOpen = 2;

    /// <summary>Spec #619 item 4: the TOTAL deadline one forwarded query may spend across the whole provider list —
    /// the sequential worst case (5 s per attempt × retries × providers, ~30 s with three slow providers) could hold
    /// one of the resolver's 32 in-flight slots that long, and a full slot set drops every query. One query, one
    /// deadline: expiry stops the walk (the stale cache may still answer), the caller answers SERVFAIL and the slot
    /// is released. Configurable per forwarder; the Engine keeps the default.</summary>
    public static readonly TimeSpan DefaultQueryDeadline = TimeSpan.FromSeconds(5);

    // Cache constants (plan dns-doh-failover-cache): LRU bound; stored TTL cap matching IpDomainMap's 3600 s;
    // NXDOMAIN negatives 30 s, never stale-served; positive stale-grace max(30 s, TTL) capped at 30 min.
    public const int LruCapacity = 2048;
    public const int TtlCapSeconds = 3600;
    public const int NegativeTtlSeconds = 30;
    public const int StaleGraceMinSeconds = 30;
    public const int StaleGraceCapSeconds = 1800;
    private const int StaleRenderTtlSeconds = 3; // stale answers go out with a short TTL: re-resolve fast

    private sealed class CacheEntry
    {
        public required string Key;
        public required int Rcode; // NOERROR (positive, has Answers) or NXDOMAIN (negative, none)
        public readonly List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> Answers = [];
        public required DateTime StoredAtUtc;
        public required int TtlSeconds; // max stored record TTL (positive) or the negative TTL — the grace basis
        public bool IsNegative;
        public required string AnsweredBy; // the list entry whose answer filled this entry (provenance for traced forwards)
    }

    private sealed class Slot
    {
        public required Provider Config;
        public required IDnsTransport Client;
        public long Attempts;          // forwards dialed at this provider (skips while cooling down are not counted)
        public int ConsecutiveFailures;
        public TimeSpan Window;        // current cooldown window; zero = breaker closed
        public DateTime? CooldownUntilUtc;
        public bool ProbeInFlight;     // a half-open probe owns the slot until it finishes
    }

    private readonly List<Slot> _slots;
    private readonly ConcurrentDictionary<string, Task<(byte[]? Answer, string? AnsweredBy, bool FromCache)>> _inFlight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly int _lruCapacity;
    private readonly Func<DateTime> _clock;
    private readonly Action<string>? _diag;
    private readonly DiagThrottle _diagThrottle = new();
    private readonly TimeSpan _cooldownFirst;
    private readonly TimeSpan _cooldownCap;
    private readonly TimeSpan _queryDeadline; // spec #619 item 4: the total per-query deadline across the provider list
    private readonly object _gate = new();
    private long _cacheHits;
    private long _staleHits;
    private int _storesSinceSweep;
    private long _exhaustedCount;
    private DateTime? _lastErrorAtUtc;
    private string? _lastErrorMessage;
    private bool _disposed;

    /// <summary>Fires once per fully exhausted query (every provider failed or was cooling), never on a
    /// successful failover. Subscribers map it to the DNS warning line — the "whole query failed" meaning.</summary>
    public event Action<ExhaustedFailure>? AllProvidersFailed;

    /// <param name="transportFactory">(entry, diag) → transport; the Engine's per-platform seam passes straight
    /// through. Defaults to the production shape: <see cref="DohClient"/> for URL slots, <see cref="PlainDnsClient"/>
    /// for endpoint slots — 5 s per attempt, one retry, socket mark on Linux.</param>
    public DnsForwarder(
        IReadOnlyList<Provider> providers,
        Action<string>? diag = null,
        Func<Provider, Action<string>?, IDnsTransport>? transportFactory = null,
        Func<DateTime>? clock = null,
        TimeSpan? cooldownFirst = null,
        TimeSpan? cooldownCap = null,
        int? lruCapacity = null,
        TimeSpan? queryDeadline = null)
    {
        _diag = diag;
        _clock = clock ?? (() => DateTime.UtcNow);
        _cooldownFirst = cooldownFirst ?? CooldownFirst;
        _cooldownCap = cooldownCap ?? CooldownCap;
        _queryDeadline = queryDeadline ?? DefaultQueryDeadline;
        _lruCapacity = lruCapacity ?? LruCapacity;
        transportFactory ??= (p, d) => p.Endpoint is { } ep
            ? new PlainDnsClient(ep, TimeSpan.FromSeconds(5), retries: 1, useSocketMark: OperatingSystem.IsLinux(), d)
            : new DohClient(p.Entry, TimeSpan.FromSeconds(5), retries: 1, useSocketMark: OperatingSystem.IsLinux(), d, pinnedAddresses: p.Pins);
        _slots = providers.Select(p => new Slot { Config = p, Client = transportFactory(p, diag) }).ToList();
    }

    /// <summary>Forwards dialed per provider, in configured order — the per-provider counters of the stats snapshot.</summary>
    public IReadOnlyList<(string Url, long Forwards)> ProviderForwards =>
        _slots.Select(s => (s.Config.Entry, Interlocked.Read(ref s.Attempts))).ToList();

    /// <summary>Answers taken from the cache without any provider (fresh entries only), and answers served past
    /// their TTL when the whole list failed — the stats snapshot counters of the spec.</summary>
    public long CacheHits => Interlocked.Read(ref _cacheHits);

    public long StaleHits => Interlocked.Read(ref _staleHits);

    /// <summary>Aggregated over the whole list: counts fully exhausted queries (not per-provider failures),
    /// shaped like <see cref="DohStats"/> so the stats snapshot keeps its <c>doH</c> block contract.</summary>
    public DohStats Stats
    {
        get
        {
            lock (_gate)
            {
                return new DohStats(_lastErrorAtUtc, _exhaustedCount, _lastErrorMessage);
            }
        }
    }

    /// <summary>Forwards a raw DNS query: single-flight join → providers in order, each skipped while its breaker
    /// is cooling — a just-elapsed window admits exactly one half-open probe — first answer wins. Null when the
    /// whole list is exhausted (or empty): the caller answers SERVFAIL. The bytes of <see cref="ForwardTracedAsync"/>
    /// — one path, provenance dropped.</summary>
    public async Task<byte[]?> ForwardAsync(byte[] query) => (await ForwardTracedAsync(query).ConfigureAwait(false)).Answer;

    /// <summary>The forward pipeline with its provenance (spec #300 route trace): the same cache → single-flight →
    /// ordered failover path <see cref="ForwardAsync"/> runs, also yielding <c>AnsweredBy</c> — the list entry
    /// (<see cref="Provider.Entry"/>) that answered; for a cache hit the entry that filled the cache; null when the
    /// whole list is exhausted — and <c>FromCache</c>, true for fresh hits and for stale serves after a total
    /// failure. A joiner of an in-flight query inherits the leader's provenance.</summary>
    internal Task<(byte[]? Answer, string? AnsweredBy, bool FromCache)> ForwardTracedAsync(byte[] query)
    {
        if (!DnsWire.TryParseQuery(query, out var id, out var name, out var qtype, out _))
        {
            return Task.FromResult<(byte[]?, string?, bool)>((null, null, false));
        }

        // Only A queries are cached: the parsed answer set is A + CNAME (DnsWire has no AAAA rendering), so an
        // AAAA entry would come back as a bogus NODATA — those queries always go live.
        if (qtype == DnsWire.TypeA && TryFreshCache(name, qtype, query, out var cached, out var cachedBy))
        {
            return Task.FromResult<(byte[]?, string?, bool)>((cached, cachedBy, true));
        }

        var key = name.ToLowerInvariant() + "|" + qtype;
        var tcs = new TaskCompletionSource<(byte[]? Answer, string? AnsweredBy, bool FromCache)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = _inFlight.GetOrAdd(key, tcs.Task);
        return joined == tcs.Task ? LeadAsync(key, tcs, query, id, name, qtype) : JoinAsync(joined, id);
    }

    /// <summary>The client behind a configured provider URL (null for an unknown URL). The Engine's re-pin loop
    /// uses it to re-resolve each provider's own host THROUGH that provider — reading stats or dialing around the
    /// failover pipeline through this handle is on the caller's head.</summary>
    public DohClient? ProviderClient(string url) => _slots.FirstOrDefault(s => s.Config.Entry == url)?.Client as DohClient; // plain slots have no DoH client — null

    /// <summary>The transport behind a configured entry, whatever its kind (test seam; same dialing rules as above).</summary>
    internal IDnsTransport? ProviderTransport(string entry) => _slots.FirstOrDefault(s => s.Config.Entry == entry)?.Client;

    /// <summary>Re-pin a provider's host without rebuilding the forwarder (the Engine's re-pin fan-out).</summary>
    public void UpdatePinnedAddresses(string url, IReadOnlyList<IPAddress> pins)
    {
        var slot = _slots.FirstOrDefault(s => s.Config.Entry == url);
        (slot?.Client as DohClient)?.UpdatePinnedAddresses(pins); // a plain slot's "pin" IS its endpoint — no-op
    }

    private async Task<(byte[]? Answer, string? AnsweredBy, bool FromCache)> LeadAsync(
        string key, TaskCompletionSource<(byte[]? Answer, string? AnsweredBy, bool FromCache)> tcs, byte[] query, ushort id, string name, ushort qtype)
    {
        (byte[]? Answer, string? AnsweredBy, bool FromCache) result = (null, null, false);
        try
        {
            result = await RunProvidersAsync(query, id, name, qtype).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _diagThrottle.Log(_diag, "doh-forwarder", $"dns: forwarder failure: {e.Message}");
        }
        tcs.TrySetResult(result);
        _inFlight.TryRemove(key, out _);
        return result;
    }

    private static async Task<(byte[]? Answer, string? AnsweredBy, bool FromCache)> JoinAsync(
        Task<(byte[]? Answer, string? AnsweredBy, bool FromCache)> leader, ushort ownId)
    {
        var led = await leader.ConfigureAwait(false);
        var shared = led.Answer;
        if (shared is null || shared.Length < 2 || BinaryPrimitives.ReadUInt16BigEndian(shared) == ownId)
        {
            return led; // same id (or unusable bytes) — nothing to patch, share the buffer
        }

        var copy = (byte[])shared.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(copy, ownId);
        return (copy, led.AnsweredBy, led.FromCache);
    }

    private async Task<(byte[]? Answer, string? AnsweredBy, bool FromCache)> RunProvidersAsync(byte[] query, ushort id, string name, ushort qtype)
    {
        // Spec #619 item 4: ONE deadline for the whole walk — a dial cut short by it is not a provider failure
        // (the breaker keeps its own per-provider truth and the clients' own timeouts), so expiry simply stops the
        // walk: the stale cache below may still answer, and the caller's in-flight slot is released either way.
        using var deadline = new CancellationTokenSource(_queryDeadline);
        Slot? lastFailed = null;
        var dialed = 0; // successful-failover words for the log: > 1 means earlier providers were tried first
        foreach (var slot in _slots)
        {
            if (!TryAdmit(slot, out var probe))
            {
                continue; // cooling down (or its half-open probe is in flight) — dial nothing
            }

            byte[]? bytes = null;
            dialed++;
            try
            {
                Interlocked.Increment(ref slot.Attempts);
                bytes = await slot.Client.ResolveAsync(query, deadline.Token).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                bytes = null; // forwarder disposed mid-flight: this query is dead, keep it quiet
            }
            catch (Exception)
            {
                bytes = null; // a throwing client is a failed dial; the breaker sees it as such
            }

            if (bytes is null && deadline.IsCancellationRequested)
            {
                break; // the total deadline expired mid-walk — SERVFAIL (or a stale answer) below, slot released
            }

            // The answer must answer OUR query: same transaction id, same question name (spec #278). A mismatch — spoofed,
            // off-path, or just the wrong reply — is a failed dial: never handed to waiters, never cached, and the join-id
            // rewriting below never sees it. One log-once warning names the upstream so operators see exotic resolvers.
            if (bytes is not null && !AnswersOurQuery(bytes, id, name, slot.Config.Entry))
            {
                bytes = null;
            }

            if (bytes is not null)
            {
                CloseBreaker(slot, probe);
                if (dialed > 1)
                {
                    _diagThrottle.Log(_diag, $"doh-failover:{slot.Config.Entry}", $"dns: doh failover — {name} answered by {slot.Config.Entry} after {dialed - 1} earlier provider(s) failed");
                }

                if (qtype == DnsWire.TypeA)
                {
                    CacheStore(name, bytes, slot.Config.Entry);
                }

                return (bytes, slot.Config.Entry, false);
            }

            lastFailed = slot;
            RecordFailure(slot, probe);
        }

        // Whole list exhausted: a recently-expired positive entry answers before we give up and SERVFAIL. A
        // stale serve is NOT an exhausted query — the `AllProvidersFailed` / warning-line event stays silent.
        if (qtype == DnsWire.TypeA && TryStaleCache(name, out var stale, out var staleBy))
        {
            return (DnsWire.BuildAnswerResponse(query, DnsWire.RcodeNoError, stale), staleBy, true);
        }

        RecordExhausted(lastFailed);
        return (null, null, false);
    }

    // ---- TTL cache (key = lowercased name + qtype) --------------------------------------------------------

    /// <summary>A fresh (unexpired) entry short-circuits the pipeline entirely; its records go back with the
    /// original TTL minus the entry's age, floored at 1 s. The caller renders the answer for the querier's exact
    /// question bytes, so case is echoed and no network is touched. <paramref name="answeredBy"/> is the entry that
    /// filled the cache.</summary>
    private bool TryFreshCache(string name, ushort qtype, byte[] query, out byte[]? answer, out string? answeredBy)
    {
        answer = null;
        answeredBy = null;
        var now = _clock();
        lock (_gate)
        {
            if (!_cache.TryGetValue(CacheKey(name, qtype), out var node))
            {
                return false;
            }

            var entry = node.Value;
            var age = (int)(now - entry.StoredAtUtc).TotalSeconds;
            var freshFor = entry.IsNegative ? NegativeTtlSeconds : entry.TtlSeconds;
            if (age >= freshFor)
            {
                return false; // expired — stale may still answer it, but not here
            }

            _lru.Remove(node);
            node = _lru.AddFirst(entry);
            _cache[CacheKey(name, qtype)] = node;
            var adjusted = entry.Answers.Select(a => (a.Type, Math.Max(1, a.Ttl - age), a.A, a.CnameTarget)).ToList();
            Interlocked.Increment(ref _cacheHits);
            answer = DnsWire.BuildAnswerResponse(query, entry.Rcode, adjusted);
            answeredBy = entry.AnsweredBy;
            return true;
        }
    }

    private void CacheStore(string name, byte[] bytes, string answeredBy)
    {
        if (!DnsWire.TryParseResponse(bytes, out _, out var rcode, out _, out var answers) ||
            (rcode != DnsWire.RcodeNoError && rcode != DnsWire.RcodeNxDomain))
        {
            return; // SERVFAIL/REFUSED (and unparseable) are never cached
        }

        var key = CacheKey(name, DnsWire.TypeA);
        var isNegative = rcode == DnsWire.RcodeNxDomain;
        var positiveAnswers = answers.Where(a => a.Type is DnsWire.TypeA or DnsWire.TypeCNAME).ToList();
        if (!isNegative && positiveAnswers.Count == 0)
        {
            return; // NOERROR-NODATA has nothing to serve later
        }

        var now = _clock();
        var ttl = positiveAnswers.Count > 0 ? Math.Min(positiveAnswers.Max(a => a.Ttl), TtlCapSeconds) : 0;
        var entry = new CacheEntry
        {
            Key = key,
            Rcode = isNegative ? DnsWire.RcodeNxDomain : DnsWire.RcodeNoError,
            StoredAtUtc = now,
            TtlSeconds = isNegative ? NegativeTtlSeconds : ttl,
            IsNegative = isNegative,
            AnsweredBy = answeredBy,
        };
        foreach (var a in positiveAnswers)
        {
            entry.Answers.Add((a.Type, isNegative ? NegativeTtlSeconds : Math.Min(a.Ttl, TtlCapSeconds), a.A, a.CnameTarget));
        }

        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var old))
            {
                _lru.Remove(old);
            }

            var node = _lru.AddFirst(entry);
            _cache[key] = node;
            while (_cache.Count > _lruCapacity && _lru.Last is { } lru)
            {
                _lru.RemoveLast();
                _cache.Remove(lru.Value.Key);
            }

            if (++_storesSinceSweep >= 64)
            {
                SweepLocked(now);
            }
        }
    }

    /// <summary>An expired positive entry within its grace window (max(30 s, TTL), capped at 30 min) answers a
    /// total-failure query with the stale records (TTL floored to the short stale TTL); negatives never serve
    /// stale. Called only after the whole list failed, before the SERVFAIL/exhausted path. <paramref name="answeredBy"/>
    /// is the entry that filled the cache.</summary>
    private bool TryStaleCache(string name, out List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> stale, out string? answeredBy)
    {
        stale = [];
        answeredBy = null;
        var now = _clock();
        lock (_gate)
        {
            if (!_cache.TryGetValue(CacheKey(name, DnsWire.TypeA), out var node))
            {
                return false;
            }

            var entry = node.Value;
            if (entry.IsNegative)
            {
                return false; // never stale-serve a negative
            }

            var age = (int)(now - entry.StoredAtUtc).TotalSeconds;
            if (age < entry.TtlSeconds)
            {
                return false; // still fresh — TryFreshCache would have caught it
            }

            var grace = Math.Clamp(entry.TtlSeconds, StaleGraceMinSeconds, StaleGraceCapSeconds);
            if (age > entry.TtlSeconds + grace)
            {
                return false; // past the grace window
            }

            stale = entry.Answers.Select(a => (a.Type, StaleRenderTtlSeconds, a.A, a.CnameTarget)).ToList();
            answeredBy = entry.AnsweredBy;
            Interlocked.Increment(ref _staleHits);
            return true;
        }
    }

    private void SweepLocked(DateTime now)
    {
        _storesSinceSweep = 0;
        var node = _lru.First;
        while (node is not null)
        {
            var next = node.Next;
            var entry = node.Value;
            var age = (int)(now - entry.StoredAtUtc).TotalSeconds;
            var expiry = entry.IsNegative ? NegativeTtlSeconds : entry.TtlSeconds + Math.Clamp(entry.TtlSeconds, StaleGraceMinSeconds, StaleGraceCapSeconds);
            if (age >= expiry)
            {
                _lru.Remove(node);
                _cache.Remove(entry.Key);
            }

            node = next;
        }
    }

    private static string CacheKey(string name, ushort qtype) => name.ToLowerInvariant() + "|" + qtype;

    /// <summary>The answer-integrity gate (spec #278): an upstream answer counts only when it carries our transaction id and
    /// echoes our question name. A false answer is logged once per reason naming the upstream, then treated as a failed
    /// dial — never handed to stub waiters and never cached under our query name.</summary>
    private bool AnswersOurQuery(byte[] response, ushort id, string name, string entry)
    {
        if (DnsWire.TryParseResponse(response, out var responseId, out _, out var questionName, out _) &&
            responseId == id &&
            string.Equals(questionName, name, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        _diagThrottle.Log(_diag, $"dns-answer-dropped:{entry}", $"dns: answer from {entry} dropped — it did not match our query (id/question)");
        return false;
    }


    private bool TryAdmit(Slot slot, out bool probe)
    {
        lock (_gate)
        {
            probe = false;
            if (_disposed)
            {
                return false;
            }

            if (slot.CooldownUntilUtc is { } until)
            {
                if (_clock() < until || slot.ProbeInFlight)
                {
                    return false;
                }

                slot.ProbeInFlight = true; // the window elapsed: exactly one half-open probe gets through
                probe = true;
            }

            return true;
        }
    }

    private void CloseBreaker(Slot slot, bool wasProbe)
    {
        lock (_gate)
        {
            slot.ConsecutiveFailures = 0;
            slot.Window = TimeSpan.Zero;
            slot.CooldownUntilUtc = null;
            slot.ProbeInFlight = false;
            if (wasProbe)
            {
                _diagThrottle.Log(_diag, $"doh-breaker-close:{slot.Config.Entry}", $"dns: doh provider {slot.Config.Entry} recovered");
            }
        }
    }

    private void RecordFailure(Slot slot, bool wasProbe)
    {
        lock (_gate)
        {
            slot.ProbeInFlight = false;
            var now = _clock();
            if (wasProbe)
            {
                slot.Window = min2(slot.Window * 2, _cooldownCap); // the probe failed: double the window, stay open
                slot.CooldownUntilUtc = now + slot.Window;
                _diagThrottle.Log(_diag, $"doh-breaker-open:{slot.Config.Entry}", $"dns: doh provider {slot.Config.Entry} still failing — cooling down for {slot.Window.TotalSeconds:0} s");
                return;
            }

            slot.ConsecutiveFailures++;
            if (slot.CooldownUntilUtc is null && slot.ConsecutiveFailures >= FailuresToOpen)
            {
                slot.Window = _cooldownFirst;
                slot.CooldownUntilUtc = now + slot.Window;
                _diagThrottle.Log(_diag, $"doh-breaker-open:{slot.Config.Entry}", $"dns: doh provider {slot.Config.Entry} failing — cooling down for {slot.Window.TotalSeconds:0} s");
            }
        }

        static TimeSpan min2(TimeSpan a, TimeSpan b) => a < b ? a : b;
    }

    private void RecordExhausted(Slot? lastFailed)
    {
        ExhaustedFailure failure;
        lock (_gate)
        {
            _exhaustedCount++;
            _lastErrorAtUtc = _clock();
            _lastErrorMessage = lastFailed?.Client.Stats.LastErrorMessage ?? _lastErrorMessage;
            var url = lastFailed?.Config.Entry ?? _slots.LastOrDefault()?.Config.Entry ?? "";
            failure = new ExhaustedFailure(url, _lastErrorMessage, _lastErrorAtUtc.Value);
        }

        AllProvidersFailed?.Invoke(failure);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        foreach (var slot in _slots)
        {
            slot.Client.Dispose();
        }
    }
}
