using System.Diagnostics;
using System.Net;

namespace IdNet.Core.Coordination;

/// <summary>Admission budget of one <see cref="CoordinationServer"/> (plan server-admission-hardening #213, spec Approach 1):
/// the rates in front of the coordination ports, generous for a home lab by default (a family behind one NAT, a fleet
/// re-provisioning). <see cref="Enabled"/> = false (the <c>--flood-guard off</c> server flag, or a soak/perf test) makes every
/// gate a no-op. Hosts build it and pass it to the <see cref="CoordinationServer"/> ctor; tests shrink rates there too.</summary>
public sealed class FloodGuardOptions
{
    /// <summary>Master switch: false disables every flood gate (accept, handshake, rekey, UDP trials).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>New control TCP connections admitted per second per source address (spec: e.g. 5).</summary>
    public double NewConnectionsPerSecondPerSource { get; set; } = 5;

    /// <summary>Slack each source starts with — absorbs a router-reboot reconnect cluster of a whole house.</summary>
    public double NewConnectionsBurstPerSource { get; set; } = 20;

    /// <summary>New control TCP connections admitted per second across ALL sources (spray posture).</summary>
    public double NewConnectionsPerSecondGlobal { get; set; } = 100;

    /// <summary>Global-bucket slack.</summary>
    public double NewConnectionsBurstGlobal { get; set; } = 200;

    /// <summary>IK handshakes (m1 → full noise responder pass) admitted per second per source (spec: ~3). The accept bucket
    /// already caps connection SETUP; this caps the DH work itself, so an attacker who keeps connections open gains nothing.</summary>
    public double HandshakesPerSecondPerSource { get; set; } = 3;

    /// <summary>Handshake slack per source — every device of a house re-handshakes after a router reboot.</summary>
    public double HandshakesBurstPerSource { get; set; } = 20;

    /// <summary>Rekey attempts admitted per minute per authenticated session (spec: 2 sustained; the legitimate cadence is one per 5 min).</summary>
    public double RekeysPerMinutePerSession { get; set; } = 2;

    /// <summary>Rekey slack per session.</summary>
    public double RekeysBurstPerSession { get; set; } = 4;

    /// <summary>Trial decryptions of datagrams from an <em>unmapped</em> endpoint admitted per second per source (spec Approach 1:
    /// generous per source — an honest NAT rebind costs a handful of trials, an attacker sprays fresh ports but the SOURCE is the bucket).</summary>
    public double UdpTrialsPerSecondPerSource { get; set; } = 50;

    /// <summary>Per-source trial slack.</summary>
    public double UdpTrialsBurstPerSource { get; set; } = 100;

    /// <summary>Trial decryptions admitted per second across ALL sources (spec Approach 1: ~1000/s) — bounds the total
    /// AEAD-open work a distributed spray can force, one unit per TRIAL (a miss against many sessions costs many tokens).</summary>
    public double UdpTrialsPerSecondGlobal { get; set; } = 1000;

    /// <summary>Global trial-bucket slack.</summary>
    public double UdpTrialsBurstGlobal { get; set; } = 2000;

    /// <summary>Per-source spacing of the always-on unauthenticated-connection log lines (spec AC 6: bounded per source per minute).</summary>
    public TimeSpan LogThrottleWindow { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>The live admission state behind <see cref="FloodGuardOptions"/> (plan server-admission-hardening #213): one
/// per server, gates consume from it, refusals count there for tests and the heartbeat. Thread-safe.</summary>
internal sealed class FloodGuard
{
    private readonly FloodGuardOptions _opt;
    private readonly SourceBucketTable _newConnPerSource;
    private readonly TokenBucket _newConnGlobal;
    private readonly SourceBucketTable _handshakesPerSource;
    private readonly SourceBucketTable _rekeysPerSession; // keyed by node id — a rekey needs an authenticated session, so the session is the budget unit
    private readonly SourceBucketTable _udpTrialsPerSource;
    private readonly TokenBucket _udpTrialsGlobal;
    private long _acceptRefused;
    private long _handshakeRefused;
    private long _rekeyRefused;
    private long _udpTrialGuarded;

    public FloodGuard(FloodGuardOptions opt)
    {
        _opt = opt;
        _newConnPerSource = new SourceBucketTable(opt.NewConnectionsPerSecondPerSource, opt.NewConnectionsBurstPerSource);
        _newConnGlobal = new TokenBucket(opt.NewConnectionsPerSecondGlobal, opt.NewConnectionsBurstGlobal);
        _handshakesPerSource = new SourceBucketTable(opt.HandshakesPerSecondPerSource, opt.HandshakesBurstPerSource);
        _rekeysPerSession = new SourceBucketTable(opt.RekeysPerMinutePerSession / 60, opt.RekeysBurstPerSession, idleHorizon: TimeSpan.FromMinutes(30), maxSources: 8192);
        _udpTrialsPerSource = new SourceBucketTable(opt.UdpTrialsPerSecondPerSource, opt.UdpTrialsBurstPerSource);
        _udpTrialsGlobal = new TokenBucket(opt.UdpTrialsPerSecondGlobal, opt.UdpTrialsBurstGlobal);
        LogLines = new SourceLogThrottle(opt.LogThrottleWindow);
    }

    /// <summary>Per-source throttle for the always-on connection lifecycle lines (never consulted while <see cref="Enabled"/> is off).</summary>
    internal SourceLogThrottle LogLines { get; }

    /// <summary>Whether the log lines pass the per-source throttle at all — false (<c>--flood-guard off</c>) restores the unthrottled pre-#213 behaviour.</summary>
    internal bool LogThrottlesEnabled => _opt.Enabled;

    /// <summary>New-connection refusals since start — tests observe the accept gate through this counter.</summary>
    internal long AcceptRefused => Interlocked.Read(ref _acceptRefused);

    /// <summary>Admits a freshly accepted control connection (spec AC 1): one token from the source's bucket, one from the
    /// global. False = over budget — the caller closes the socket silently, before ANY handshake work and without a log line.</summary>
    internal bool TryAdmitNewConnection(IPAddress? remoteAddress)
    {
        if (!_opt.Enabled)
        {
            return true;
        }

        var perSource = remoteAddress is null || _newConnPerSource.TryConsume(remoteAddress);
        if (perSource && _newConnGlobal.TryConsume())
        {
            return true;
        }

        Interlocked.Increment(ref _acceptRefused);
        return false;
    }

    /// <summary>IK handshake refusals since start (m1 over the per-source budget) — tests observe the gate through this.</summary>
    internal long HandshakeRefused => Interlocked.Read(ref _handshakeRefused);

    /// <summary>Rekey refusals since start (over the per-session budget) — sessions stay live across them (spec AC 3).</summary>
    internal long RekeyRefused => Interlocked.Read(ref _rekeyRefused);

    /// <summary>Admits an IK handshake (the m1's noise-responder work, spec AC 2): one token from the source's handshake
    /// bucket, checked BEFORE any crypto runs. False = over budget — close without touching DH.</summary>
    internal bool TryAdmitHandshake(IPAddress? remoteAddress)
    {
        if (!_opt.Enabled)
        {
            return true;
        }

        if (remoteAddress is null || _handshakesPerSource.TryConsume(remoteAddress))
        {
            return true;
        }

        Interlocked.Increment(ref _handshakeRefused);
        return false;
    }

    /// <summary>Admits a rekey attempt on an authenticated session (spec AC 3): a fresh IK responder pass per session is
    /// budgeted at minutes, not seconds. False = over budget — the caller ignores the frame and keeps the session on its
    /// current keys (never closes: a legit member simply hears nothing and retries on its next cadence).</summary>
    internal bool TryAdmitRekey(string sessionKey)
    {
        if (!_opt.Enabled)
        {
            return true;
        }

        if (_rekeysPerSession.TryConsumeKey(sessionKey))
        {
            return true;
        }

        Interlocked.Increment(ref _rekeyRefused);
        return false;
    }

    /// <summary>Datagrams dropped BEFORE the trial-decryption loop (over budget) — the UDP-plane counterpart of the accept counter.</summary>
    internal long UdpTrialGuarded => Interlocked.Read(ref _udpTrialGuarded);

    /// <summary>Admits ONE trial decryption on the UDP miss path (spec AC 4): a datagram whose endpoint maps to no session
    /// costs up to one AEAD open per active session, and a fresh source port every time — so the per-<em>address</em> trial
    /// bucket plus a global one bound the forced crypto work. One token is consumed here regardless of how many sessions the
    /// trial loop then opens; honest traffic never gets here (the hot endpoint mapping is free).
    /// False = over budget — drop the datagram before the loop, never answer.</summary>
    internal bool TryAdmitUdpTrial(IPAddress remoteAddress)
    {
        if (!_opt.Enabled)
        {
            return true;
        }

        if (_udpTrialsPerSource.TryConsume(remoteAddress) && _udpTrialsGlobal.TryConsume())
        {
            return true;
        }

        Interlocked.Increment(ref _udpTrialGuarded);
        return false;
    }
}

/// <summary>Per-source rate limit for repeatable log lines (plan server-admission-hardening #213 AC 6): the
/// <see cref="Logging.DiagThrottle"/> shape — one line per key per window, suppressions counted and reported as a
/// <c>(+N suppressed)</c> suffix on the next emitted line — but keyed per <em>source address</em>, so the key set is
/// attacker-chosen and this table is size-bounded: idle keys evict after ten windows, over the cap the oldest evicts.</summary>
internal sealed class SourceLogThrottle
{
    private const int MaxKeys = 2048;

    private readonly TimeSpan _window;
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    internal SourceLogThrottle(TimeSpan window) => _window = window;

    /// <summary>Whether a line of this key emits now (and how many of its key were suppressed since — fold them into the
    /// line); false counts one suppression.</summary>
    internal bool ShouldEmit(string key, out long suppressed)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (_slots.TryGetValue(key, out var slot) && now - slot.LastEmitUtc < _window)
            {
                slot.Suppressed++;
                suppressed = 0;
                return false;
            }

            if (slot is null)
            {
                EvictLocked(now);
                slot = new Slot();
                _slots[key] = slot;
            }

            suppressed = slot.Suppressed;
            slot.Suppressed = 0;
            slot.LastEmitUtc = now;
        }

        return true;
    }

    private void EvictLocked(DateTime now)
    {
        if (_slots.Count < MaxKeys)
        {
            return;
        }

        foreach (var k in _slots.Where(kv => now - kv.Value.LastEmitUtc > _window * 10).Select(kv => kv.Key).ToList())
        {
            _slots.Remove(k);
        }

        while (_slots.Count >= MaxKeys)
        {
            var oldest = _slots.OrderBy(kv => kv.Value.LastEmitUtc).First();
            _slots.Remove(oldest.Key);
        }
    }

    private sealed class Slot
    {
        public DateTime LastEmitUtc;
        public long Suppressed;
    }
}

/// <summary>Continuous-refill token bucket (plan server-admission-hardening #213, spec Approach 1): <paramref name="perSecond"/>
/// tokens accumulate up to a <paramref name="burst"/>-sized capacity, <see cref="TryConsume"/> takes one. Idle sources start
/// full — the bucket punishes the <em>rate</em>, not the first request — and a generous burst absorbs legitimate clusters
/// (a family behind one NAT, a fleet re-provisioning) that a hard cap would punish (spec Alternatives). The clock is the
/// monotonic <see cref="Stopwatch"/> elapsed time (never wall-clock jumps), injectable for tests; thread-safe.</summary>
internal sealed class TokenBucket
{
    internal static readonly Func<TimeSpan> MonotonicClock = static () => Stopwatch.GetElapsedTime(0);

    private readonly double _perSecond;
    private readonly double _capacity;
    private readonly Func<TimeSpan> _clock;
    private readonly object _gate = new();
    private double _tokens;
    private TimeSpan _lastRefill;

    public TokenBucket(double perSecond, double burst, Func<TimeSpan>? clock = null)
    {
        if (!double.IsFinite(perSecond) || perSecond <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(perSecond), "rate must be a positive, finite tokens/second");
        }

        if (!double.IsFinite(burst) || burst < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(burst), "burst must be a finite capacity of at least one token");
        }

        _perSecond = perSecond;
        _capacity = burst;
        _clock = clock ?? MonotonicClock;
        _tokens = burst;
        _lastRefill = _clock();
    }

    /// <summary>Takes one token if the bucket holds a whole one; false = over budget, take the cheap refusal path.</summary>
    public bool TryConsume()
    {
        lock (_gate)
        {
            RefillLocked();
            if (_tokens < 1)
            {
                return false;
            }

            _tokens -= 1;
            return true;
        }
    }

    private void RefillLocked()
    {
        var now = _clock();
        var elapsed = now - _lastRefill;
        if (elapsed <= TimeSpan.Zero)
        {
            return; // clock never moves backwards (Stopwatch), but a frozen fake clock must not subtract tokens
        }

        _lastRefill = now;
        _tokens = Math.Min(_capacity, _tokens + elapsed.TotalSeconds * _perSecond);
    }
}

/// <summary>Per-source token buckets keyed by address (plan server-admission-hardening #213): one lock guards the table
/// (it IS the shard — coordination-port rates are low), entries are get-or-create, and the table stays bounded against a
/// source-address spray two ways: sources idle past <paramref name="idleHorizon"/> are pruned on every create (the
/// <c>Socks5Server.PruneLocked</c> shape), and at most <paramref name="maxSources"/> live sources exist — over the cap the
/// least-recently-seen one is evicted. An evicted/pruned source simply returns next time with a full bucket, which is
/// exactly what an idle-then-returning honest client deserves anyway.</summary>
internal sealed class SourceBucketTable
{
    private readonly double _perSecond;
    private readonly double _burst;
    private readonly TimeSpan _idleHorizon;
    private readonly int _maxSources;
    private readonly Func<TimeSpan> _clock;
    private readonly Dictionary<string, Entry> _sources = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public SourceBucketTable(double perSecond, double burst, TimeSpan? idleHorizon = null, int maxSources = 4096, Func<TimeSpan>? clock = null)
    {
        if (maxSources <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSources));
        }

        _perSecond = perSecond;
        _burst = burst;
        _idleHorizon = idleHorizon ?? TimeSpan.FromMinutes(5);
        _maxSources = maxSources;
        _clock = clock ?? TokenBucket.MonotonicClock;
    }

    /// <summary>Takes one token from this source's bucket (created full when unseen).</summary>
    public bool TryConsume(IPAddress source) => TryConsumeKey(Normalize(source));

    /// <summary>Takes one token from the bucket of an arbitrary key (the rekey budget keys by session, not address).</summary>
    public bool TryConsumeKey(string key)
    {
        lock (_gate)
        {
            var now = _clock();
            if (!_sources.TryGetValue(key, out var entry))
            {
                PruneLocked(now);
                entry = new Entry(new TokenBucket(_perSecond, _burst, _clock));
                _sources[key] = entry;
                if (_sources.Count > _maxSources)
                {
                    // Spray posture: drop the longest-unseen source (one linear scan, and this path only runs while at/over cap).
                    var oldest = _sources.First();
                    foreach (var kv in _sources)
                    {
                        if (kv.Value.LastTouch < oldest.Value.LastTouch)
                        {
                            oldest = kv;
                        }
                    }

                    _sources.Remove(oldest.Key);
                }
            }

            entry.LastTouch = now;
            return entry.Bucket.TryConsume();
        }
    }

    /// <summary>Sources with no request inside the idle horizon (their buckets have refilled) — test/heartbeat visibility.</summary>
    internal int SourceCount
    {
        get
        {
            lock (_gate)
            {
                return _sources.Count;
            }
        }
    }

    /// <summary>IPv4-mapped-v6 normalizes to v4 so one host never splits across two buckets.</summary>
    private static string Normalize(IPAddress source) => (source.IsIPv4MappedToIPv6 ? source.MapToIPv4() : source).ToString();

    private void PruneLocked(TimeSpan now)
    {
        if (_sources.Count == 0)
        {
            return;
        }

        List<string>? stale = null;
        foreach (var (ip, entry) in _sources)
        {
            if (now - entry.LastTouch > _idleHorizon)
            {
                (stale ??= []).Add(ip);
            }
        }

        if (stale is not null)
        {
            foreach (var ip in stale)
            {
                _sources.Remove(ip);
            }
        }
    }

    private sealed class Entry(TokenBucket bucket)
    {
        public readonly TokenBucket Bucket = bucket;
        public TimeSpan LastTouch;
    }
}
