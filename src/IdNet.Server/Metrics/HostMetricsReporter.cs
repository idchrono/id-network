using IdNet.Storage;

namespace IdNet.Server.Metrics;

/// <summary>Background host-vitals sampling loop for the Dashboard (plan sqlite-storage-and-server-dashboard task 08):
/// every tick takes a <see cref="HostMetricsSampler"/> sample and persists it through
/// <see cref="HostSampleStore.Insert"/>, then — at most once per <see cref="PruneInterval"/> — prunes rows past the rolling
/// retention window (a DELETE every 5 s tick would be pure churn for a 7-day window).<para/>
/// Deliberately a small parallel loop next to <see cref="TrafficPersister"/> rather than extra duties inside it: the
/// persister's contract is restore-on-failure byte deltas from the traffic ledger, while host samples are disposable
/// point-in-time readings with nothing to restore — sharing the timer would entangle two unrelated failure models for
/// zero saved lines. The cadence is its own (5 s, for a fine-grained Dashboard chart) and no longer tied to the
/// persister's 60 s heartbeat.<para/>
/// Like TrafficPersister the loop never dies on errors: a failed read/tick surfaces through the warn sink and simply
/// skips that row. There is no final flush on shutdown — unlike billed bytes, dropping one in-flight sample is fine.</summary>
public sealed class HostMetricsReporter
{
    internal static readonly TimeSpan DefaultCadence = TimeSpan.FromSeconds(5); // Dashboard sampling resolution
    internal static readonly TimeSpan PruneInterval = TimeSpan.FromSeconds(60); // retention housekeeping throttle
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);         // dashboard history window

    private readonly HostMetricsSampler _sampler;
    private readonly HostSampleStore _store;
    private readonly TimeSpan _cadence;
    private readonly Action<string>? _warn;
    private readonly Func<DateTime> _clock;
    private DateTime? _lastPruneUtc; // reporter-clock instant of the last prune attempt; null = never → first tick prunes

    private static readonly Func<DateTime> DefaultClock = () => DateTime.UtcNow;

    /// <param name="dataDir">Server data dir whose mount provides the disk fields.</param>
    /// <param name="store">Samples store (&lt;data&gt;/idnet.db, own connection instance).</param>
    /// <param name="cadence">Tick interval (null = 5 s). Seam for tests.</param>
    /// <param name="warn">Sink for persist failures — null = silent. Sampling itself never throws to begin with.</param>
    /// <param name="clock">Row timestamps and the prune throttle (null = UTC wall clock). Seam for boundary tests.</param>
    /// <param name="sampler">Override the sampler entirely (tests inject fixture readers); default reads this host's /proc.</param>
    public HostMetricsReporter(string dataDir, HostSampleStore store, TimeSpan? cadence = null, Action<string>? warn = null, Func<DateTime>? clock = null, HostMetricsSampler? sampler = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        ArgumentNullException.ThrowIfNull(store);
        _sampler = sampler ?? new HostMetricsSampler(dataDir);
        _store = store;
        _cadence = cadence ?? DefaultCadence;
        _warn = warn;
        _clock = clock ?? DefaultClock;
    }

    /// <summary>Starts the tick loop on the thread pool, tied to the host lifetime token. Returns the loop task
    /// immediately; it exits promptly when the token cancels.</summary>
    public Task Start(CancellationToken ct) => Task.Run(() => RunAsync(ct), CancellationToken.None);

    private async Task RunAsync(CancellationToken ct)
    {
        // Seed the CPU baseline before the first sleep so the FIRST persisted row already carries a busy % instead of
        // waiting two whole cadences for its delta partner. The reading itself is discarded.
        _sampler.Sample();
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(_cadence, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            Tick();
        }
    }

    /// <summary>One sample → insert → (throttled) prune cycle. Public seam so tests drive exact ticks without timers.</summary>
    public void Tick()
    {
        var now = _clock();
        var sample = _sampler.Sample(); // never throws by contract; all-null samples still land as an honest heartbeat row
        var row = new HostSampleStore.Sample(now, sample.CpuPct, sample.RamUsedBytes, sample.RamTotalBytes, sample.DiskFreeBytes, sample.DiskTotalBytes, sample.SwapUsedBytes, sample.SwapTotalBytes);
        try
        {
            _store.Insert(row);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"[metrics] host sample write failed: {ex.Message}");
            return; // pruning on a dead database would just throw again — retry the whole housekeeping next tick
        }

        // A wall clock stepped backwards counts as due, so a clock correction can't stall pruning for the jump's length.
        if (_lastPruneUtc is { } last && now >= last && now - last < PruneInterval)
        {
            return;
        }

        _lastPruneUtc = now; // stamped on attempt, so a failing prune warns once per interval instead of every tick
        try
        {
            _store.Prune(Retention);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"[metrics] host sample prune failed: {ex.Message}");
        }
    }
}
