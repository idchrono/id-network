using System.Text.Json;
using System.Text.Json.Serialization;
using IdNet.Core.Mesh;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Storage;

/// <summary>Locally-observed loss: local drops by reason + decrypt failures + stale sessions. End-to-end UDP
/// loss has no ACK in the protocol, so it is NOT measured — the UI says so instead of faking a rate.</summary>
public sealed record StatsDrops(long NoPeer, long NoExit, long Unroutable, long QueueOverflow, long RxAuthFailed, long StaleSessions, long AccessBlocked, // per-peer access rules (plan mesh-inter-device-access)
    long SpoofedSource = 0, // inbound source-IP anti-spoofing (plan server-socks5-proxy)
    long RefusedFilter = 0); // internet filter refused it (plan internet-filter #161) — paired with an active TCP RST / ICMP admin-prohibited

/// <summary>The live session's counters (fresh node per session, so totals are since session start).</summary>
public sealed record StatsSessionLive(
    string Profile, string Host, string? Network, bool FullTunnel,
    DateTime StartedUtc, double UptimeSec,
    long TxBytes, long RxBytes, long TxPackets, long RxPackets,
    long UdpTxBytes, long UdpRxBytes, StatsDrops Drops); // FullTunnel keeps its historical "not an exit node" meaning; persisted StatsSessionRecord rows stay untouched

/// <summary>A finished session — what the stats history shows (and what survives restarts on disk).</summary>
public sealed record StatsSessionRecord(
    string Profile, string Host, string? Network,
    DateTime StartedUtc, DateTime EndedUtc, double UptimeSec, string EndReason,
    long TxBytes, long RxBytes, long TxPackets, long RxPackets);

/// <summary>Since first-ever flush (loaded from disk at startup, so it survives restarts): lifetime traffic,
/// control-link drop count, session count, and the cumulative loss breakdown.</summary>
public sealed record StatsCumulative(
    long TxBytes, long RxBytes, long TxPackets, long RxPackets,
    long UdpTxBytes, long UdpRxBytes,
    long ControlDrops, long Sessions, StatsDrops Drops);

/// <summary>One control-link drop with detail: when, why (stable reason code + text), how long the link had been
/// up before, how long it stayed down (filled by the restore), and which reconnect attempt followed.</summary>
public sealed record StatsDrop(DateTime AtUtc, string Reason, string? Detail, double LinkUptimeSec, double? DowntimeSec, int ReconnectAttempt);

/// <summary>The full stats payload (GET /api/stats and the SSE "stats" event): current speed averaged over the
/// last 6 seconds, the live session, the on-disk cumulative, and the recent drops + session history.</summary>
public sealed record StatsSnapshot(
    long TxBps, long RxBps,
    StatsSessionLive? Session,
    StatsCumulative Cumulative,
    IReadOnlyList<StatsDrop> Drops,
    IReadOnlyList<StatsSessionRecord> Sessions,
    Engine.DnsObservationStatus? Dns = null, // live DNS-observation status (plan exit-node-domain-rules) — verification indicators at 1 Hz
    Engine.ControlRttStatus? Ping = null, // the control-link RTT from the heartbeat pongs (plan client-web-ui-server-ping) — null while idle or before the first pong
    Engine.ExitRttStatus? ExitPing = null); // the exit-node RTT from the active ICMP probes (plan #190) — null while idle, on a "local" target, with no gateway, or before the first probe answer

/// <summary>The desktop client's traffic/drop statistics: samples the active session's counters once per second,
/// keeps a 6-second sliding window for the current speed, accumulates the lifetime totals, records control-link
/// drops and finished sessions, and persists everything periodically + on session end (atomic write to
/// <c>~/.config/idnet/stats.json</c> — a crash loses at most one flush interval).
/// The sampler is a plain timer; <see cref="Tick"/>/the clock are injectable so tests drive it deterministically.</summary>
public sealed class StatsStore : IDisposable
{
    private const int WindowSamples = 7; // 7 one-second samples = a 6-second span
    private const int MaxListed = 200;   // drops/sessions kept in memory + on disk; the cumulative is unbounded
    private const int FileVersion = 1;

    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record StatsFile(int Version, StatsCumulative Cumulative, List<StatsSessionRecord> Sessions, List<StatsDrop> Drops);

    private static readonly TrafficStats Zero = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private readonly object _gate = new();
    private readonly string _path;
    private readonly Func<long> _nowMs;
    private readonly int _flushEveryTicks;
    private Timer? _timer;
    private int _ticks;
    private bool _disposed;

    private Func<TrafficStats?>? _counters; // the active session's node (null when idle) — set via SetCounterSource
    private Func<Engine.DnsObservationStatus?>? _dns; // the live DNS-observation status (null when idle) — set via SetDnsSource
    private Func<Engine.ControlRttStatus?>? _ping; // the control-link heartbeat RTT (null when idle) — set via SetPingSource
    private Func<Engine.ExitRttStatus?>? _exitPing; // the exit-node RTT (plan #190; null when idle/nothing measurable) — set via SetExitPingSource

    // The speed window: a ring of (txBytes, rxBytes, clockMs) — one sample per tick.
    private readonly long[] _winTx = new long[WindowSamples];
    private readonly long[] _winRx = new long[WindowSamples];
    private readonly long[] _winMs = new long[WindowSamples];
    private int _winCount, _winOldest;
    private long _lastTx, _lastRx; // last TUN byte totals (idle ticks push a flat sample -> speed 0)

    private TrafficStats? _lastSample;  // last live snapshot — the delta base for the cumulative
    private Engine.SessionInfo? _session;
    private TrafficStats _sessionBase = Zero; // counters at session start (0 for a fresh node)

    private long _cumTxBytes, _cumRxBytes, _cumTxPackets, _cumRxPackets, _cumUdpTxBytes, _cumUdpRxBytes;
    private long _cumNoPeer, _cumNoExit, _cumUnroutable, _cumQueueOverflow, _cumRxAuthFailed, _cumStaleSessions, _cumAccessBlocked, _cumSpoofedSource, _cumRefusedFilter;
    private long _cumControlDrops, _cumSessions;
    private readonly List<StatsSessionRecord> _sessions = new();
    private readonly List<StatsDrop> _drops = new();
    private bool _dirty; // unflushed changes

    /// <summary>Fired after every change worth showing (ticks while a session is live, session/drop events) —
    /// the web server pushes the snapshot over SSE from here.</summary>
    public event Action<StatsSnapshot>? Updated;

    /// <param name="tickInterval">Sampler cadence (default 1 s); <see cref="TimeSpan.Zero"/> = manual mode (tests
    /// drive <see cref="Tick"/> themselves).</param>
    public StatsStore(string? path = null, TimeSpan? tickInterval = null, TimeSpan? flushInterval = null, Func<long>? nowMs = null)
    {
        _path = path ?? DefaultPath;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        var tick = tickInterval ?? TimeSpan.FromSeconds(1);
        _flushEveryTicks = Math.Max(1, (int)Math.Round((flushInterval ?? TimeSpan.FromSeconds(10)).TotalMilliseconds /
            Math.Max(1, tick.TotalMilliseconds)));
        Load();
        if (tick > TimeSpan.Zero)
        {
            _timer = new Timer(_ =>
            {
                try
                {
                    Tick(); if (++_ticks % _flushEveryTicks == 0)
                    {
                        Flush();
                    }
                }
                catch { /* stats must never take the client down with them */ }
            }, null, tick, tick);
        }
    }

    /// <summary>Next to the profile store: <c>stats.json</c> in the client state dir (<see cref="ConfigPaths.Directory"/>;
    /// no secrets in it, but 0600 by convention).</summary>
    public static string DefaultPath => ConfigPaths.File("stats.json");

    /// <summary>The active session's counters — null when idle. Called on the sampler thread.</summary>
    public void SetCounterSource(Func<TrafficStats?> counters)
    {
        lock (_gate)
        {
            _counters = counters;
        }
    }

    /// <summary>The live DNS-observation status (plan exit-node-domain-rules) — null when idle. Called on the sampler thread.</summary>
    public void SetDnsSource(Func<Engine.DnsObservationStatus?> dns)
    {
        lock (_gate)
        {
            _dns = dns;
        }
    }

    /// <summary>The control-link heartbeat RTT (plan client-web-ui-server-ping) — null when idle or before the first pong. Called on the sampler thread.</summary>
    public void SetPingSource(Func<Engine.ControlRttStatus?>? ping)
    {
        lock (_gate)
        {
            _ping = ping;
        }
    }

    /// <summary>The exit-node RTT (plan #190) — null while idle, on a "local" target or before the first probe answer. Called on the sampler thread.</summary>
    public void SetExitPingSource(Func<Engine.ExitRttStatus?>? exitPing)
    {
        lock (_gate)
        {
            _exitPing = exitPing;
        }
    }

    // ---- session lifecycle (from the Engine) -------------------------------------------

    public void BeginSession(Engine.SessionInfo info)
    {
        lock (_gate)
        {
            _session = info;
            _sessionBase = _lastSample ?? Zero; // a fresh node starts at 0; the base keeps the math honest anyway
            _winCount = 0;
            _winOldest = 0;
            _dirty = true;
        }
        Flush();
        Updated?.Invoke(Snapshot());
    }

    /// <summary><paramref name="final"/> is the node's last traffic snapshot (the Engine reads it before disposing
    /// the node), so the session record and the cumulative pick up everything since the last tick.</summary>
    public void EndSession(string reason, TrafficStats final)
    {
        lock (_gate)
        {
            if (_session is { } s)
            {
                AddDeltaLocked(final, _lastSample);
                var now = DateTime.UtcNow;
                _sessions.Add(new StatsSessionRecord(
                    s.Profile, s.Host, s.Network, s.StartedUtc, now, (now - s.StartedUtc).TotalSeconds, reason,
                    final.TunTxBytes - _sessionBase.TunTxBytes,
                    final.TunRxBytes - _sessionBase.TunRxBytes,
                    final.TunTxPackets - _sessionBase.TunTxPackets,
                    final.TunRxPackets - _sessionBase.TunRxPackets));
                TrimLocked(_sessions);
                _cumSessions++;
                _session = null;
                _lastSample = null;
                _winCount = 0;
            }
            _dirty = true;
        }
        Flush();
        Updated?.Invoke(Snapshot());
    }

    // ---- control-link drops (from the Engine's forwarded MeshNode events) ---------------

    public void RecordLinkLost(DateTime at, string reason, string? detail, double linkUptimeSec, int reconnectAttempt)
    {
        lock (_gate)
        {
            _cumControlDrops++;
            _drops.Add(new StatsDrop(at, reason, detail, linkUptimeSec, null, reconnectAttempt));
            TrimLocked(_drops);
            _dirty = true;
        }
        Flush();
        Updated?.Invoke(Snapshot());
    }

    /// <summary>Fills the downtime of the most recent drop that has none yet (the restore follows the loss).</summary>
    public void RecordLinkRestored(DateTime at, double downtimeSec)
    {
        lock (_gate)
        {
            for (var i = _drops.Count - 1; i >= 0; i--)
            {
                if (_drops[i].DowntimeSec is null)
                {
                    _drops[i] = _drops[i] with { DowntimeSec = downtimeSec };
                    break;
                }
            }

            _dirty = true;
        }
        Flush();
        Updated?.Invoke(Snapshot());
    }

    // ---- clearing ---------------------------------------------------------------------------

    /// <summary>Resets the journal — cumulative totals plus drop/session history, in memory AND on disk — so counting starts fresh from now. A live session is untouched: its counters are since-session-start and keep flowing as-is; only deltas after the clear land in the new baseline (accounting is delta-based).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _cumTxBytes = 0; _cumRxBytes = 0; _cumTxPackets = 0; _cumRxPackets = 0;
            _cumUdpTxBytes = 0; _cumUdpRxBytes = 0;
            _cumNoPeer = 0; _cumNoExit = 0; _cumUnroutable = 0; _cumQueueOverflow = 0;
            _cumRxAuthFailed = 0; _cumStaleSessions = 0; _cumAccessBlocked = 0; _cumSpoofedSource = 0; _cumRefusedFilter = 0;
            _cumControlDrops = 0; _cumSessions = 0;
            _sessions.Clear();
            _drops.Clear();
            _dirty = true;
        }
        Flush(); // persist the reset immediately — a crash right after must not resurrect the old journal
        Updated?.Invoke(Snapshot()); // push the zeroed frame now, even when idle (Tick only pushes while a session is live)
    }

    // ---- sampling + snapshot -------------------------------------------------------------

    /// <summary>One sample: add the live counters' delta to the cumulative, push the window, and (while a session
    /// is live) raise <see cref="Updated"/>. Public so tests drive the clock manually.</summary>
    public void Tick()
    {
        bool active;
        lock (_gate)
        {
            var cur = _counters?.Invoke();
            if (cur is not null)
            {
                if (cur != _lastSample) // record value equality: any counter moved
                {
                    AddDeltaLocked(cur, _lastSample);
                    _dirty = true; // counters moved since the last write — the journal must not lag the live numbers
                }
                _lastSample = cur;
            }
            else
            {
                _lastSample = null;
            }

            var now = _nowMs();
            _lastTx = cur?.TunTxBytes ?? _lastTx;
            _lastRx = cur?.TunRxBytes ?? _lastRx;
            var at = (_winOldest + _winCount) % WindowSamples;
            _winTx[at] = _lastTx;
            _winRx[at] = _lastRx;
            _winMs[at] = now;
            if (_winCount < WindowSamples)
            {
                _winCount++;
            }
            else
            {
                _winOldest = (_winOldest + 1) % WindowSamples;
            }

            active = _session is not null;
        }
        if (active)
        {
            Updated?.Invoke(Snapshot());
        }
    }

    public StatsSnapshot Snapshot()
    {
        lock (_gate)
        {
            long txBps = 0, rxBps = 0;
            if (_winCount > 0)
            {
                var spanSec = (_nowMs() - _winMs[_winOldest]) / 1000.0;
                if (spanSec >= 0.5) // not enough of a window yet -> no number rather than a noisy one
                {
                    txBps = Math.Max(0, (long)((_lastTx - _winTx[_winOldest]) / spanSec));
                    rxBps = Math.Max(0, (long)((_lastRx - _winRx[_winOldest]) / spanSec));
                }
            }

            StatsSessionLive? live = null;
            if (_session is { } s && _lastSample is { } cur)
            {
                live = new StatsSessionLive(
                    s.Profile, s.Host, s.Network, s.FullTunnel, s.StartedUtc,
                    (DateTime.UtcNow - s.StartedUtc).TotalSeconds,
                    cur.TunTxBytes - _sessionBase.TunTxBytes,
                    cur.TunRxBytes - _sessionBase.TunRxBytes,
                    cur.TunTxPackets - _sessionBase.TunTxPackets,
                    cur.TunRxPackets - _sessionBase.TunRxPackets,
                    cur.UdpTxBytes - _sessionBase.UdpTxBytes,
                    cur.UdpRxBytes - _sessionBase.UdpRxBytes,
                    DropsLocked(cur));
            }
            var dns = _dns?.Invoke(); // the active session's DNS-observation status (null when idle) — verification indicators at 1 Hz
            var ping = _ping?.Invoke(); // the control-link heartbeat RTT (plan client-web-ui-server-ping; null while idle/before the first pong)
            var exitPing = _exitPing?.Invoke(); // the exit-node RTT (plan #190; null while idle/nothing measurable)
            return new StatsSnapshot(txBps, rxBps, live, CumulativeLocked(), _drops.ToList(), _sessions.ToList(), dns, ping, exitPing);
        }
    }

    // ---- persistence -----------------------------------------------------------------------

    /// <summary>Force a write even when nothing changed — for shutdown, so the journal is never behind the exit.</summary>
    public void FinalFlush() => Flush(force: true);

    public void Flush(bool force = false)
    {
        lock (_gate)
        {
            if (!force && !_dirty)
            {
                return;
            }

            var payload = new StatsFile(FileVersion, CumulativeLocked(), _sessions.ToList(), _drops.ToList());
            _dirty = false;
            var json = JsonSerializer.Serialize(payload, FileJson);
            try
            {
                var dir = Path.GetDirectoryName(_path);
                if (dir is not null)
                {
                    Directory.CreateDirectory(dir);
                }

                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _path, overwrite: true); // rename is atomic on POSIX: a reader never sees a partial file
                if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    try { File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { /* best effort */ }
                }
            }
            // Exception, not IOException: .NET 10's UnauthorizedAccessException (e.g. an unwritable stats.json
            // under a foreign-user home) no longer derives from IOException, and any disk problem must not take
            // the client down — retry next flush, memory is authoritative.
            catch (Exception) { _dirty = true; /* disk problem — retry next flush; memory is authoritative */ }
        }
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
            _timer?.Dispose();
        }
        FinalFlush();
    }

    // ---- internals (caller holds _gate) ------------------------------------------------------

    private void Load()
    {
        StatsFile? file = null;
        try
        {
            if (File.Exists(_path))
            {
                file = JsonSerializer.Deserialize<StatsFile>(File.ReadAllText(_path), FileJson);
            }
        }
        catch (Exception) { /* corrupt/unreadable -> reseed (the ProfileStore convention) */ }
        if (file is null || file.Version != FileVersion)
        {
            return;
        }

        var c = file.Cumulative;
        _cumTxBytes = c.TxBytes; _cumRxBytes = c.RxBytes; _cumTxPackets = c.TxPackets; _cumRxPackets = c.RxPackets;
        _cumUdpTxBytes = c.UdpTxBytes; _cumUdpRxBytes = c.UdpRxBytes;
        _cumControlDrops = c.ControlDrops; _cumSessions = c.Sessions;
        var d = c.Drops;
        _cumNoPeer = d.NoPeer; _cumNoExit = d.NoExit; _cumUnroutable = d.Unroutable;
        _cumQueueOverflow = d.QueueOverflow; _cumRxAuthFailed = d.RxAuthFailed; _cumStaleSessions = d.StaleSessions;
        _cumAccessBlocked = d.AccessBlocked; _cumSpoofedSource = d.SpoofedSource;
        _cumRefusedFilter = d.RefusedFilter; // plan internet-filter #161: a pre-feature journal file reads it as 0
        _sessions.AddRange(file.Sessions);
        TrimLocked(_sessions);
        _drops.AddRange(file.Drops);
        TrimLocked(_drops);
    }

    private void AddDeltaLocked(TrafficStats cur, TrafficStats? last)
    {
        var l = last ?? Zero;
        _cumTxBytes += cur.TunTxBytes - l.TunTxBytes;
        _cumRxBytes += cur.TunRxBytes - l.TunRxBytes;
        _cumTxPackets += cur.TunTxPackets - l.TunTxPackets;
        _cumRxPackets += cur.TunRxPackets - l.TunRxPackets;
        _cumUdpTxBytes += cur.UdpTxBytes - l.UdpTxBytes;
        _cumUdpRxBytes += cur.UdpRxBytes - l.UdpRxBytes;
        _cumNoPeer += cur.DropNoPeer - l.DropNoPeer;
        _cumNoExit += cur.DropNoExit - l.DropNoExit;
        _cumUnroutable += cur.DropUnroutable - l.DropUnroutable;
        _cumQueueOverflow += cur.DropQueueOverflow - l.DropQueueOverflow;
        _cumRxAuthFailed += cur.RxAuthFailed - l.RxAuthFailed;
        _cumStaleSessions += cur.StaleSessions - l.StaleSessions;
        _cumAccessBlocked += cur.DropAccessBlocked - l.DropAccessBlocked;
        _cumSpoofedSource += cur.DropSpoofedSource - l.DropSpoofedSource;
        _cumRefusedFilter += cur.RefusedFilterBlocked - l.RefusedFilterBlocked; // plan internet-filter #161
    }

    private StatsDrops DropsLocked(TrafficStats cur) => new(
        cur.DropNoPeer - _sessionBase.DropNoPeer,
        cur.DropNoExit - _sessionBase.DropNoExit,
        cur.DropUnroutable - _sessionBase.DropUnroutable,
        cur.DropQueueOverflow - _sessionBase.DropQueueOverflow,
        cur.RxAuthFailed - _sessionBase.RxAuthFailed,
        cur.StaleSessions - _sessionBase.StaleSessions,
        cur.DropAccessBlocked - _sessionBase.DropAccessBlocked,
        cur.DropSpoofedSource - _sessionBase.DropSpoofedSource,
        cur.RefusedFilterBlocked - _sessionBase.RefusedFilterBlocked);

    private StatsCumulative CumulativeLocked() => new(
        _cumTxBytes, _cumRxBytes, _cumTxPackets, _cumRxPackets,
        _cumUdpTxBytes, _cumUdpRxBytes,
        _cumControlDrops, _cumSessions,
        new StatsDrops(_cumNoPeer, _cumNoExit, _cumUnroutable, _cumQueueOverflow, _cumRxAuthFailed, _cumStaleSessions, _cumAccessBlocked, _cumSpoofedSource, _cumRefusedFilter));

    private static void TrimLocked<T>(List<T> list)
    {
        while (list.Count > MaxListed)
        {
            list.RemoveAt(0);
        }
    }
}
