namespace IdNet.Client.App;

/// <summary>#619 item 5: the client's hang watchdog — a DEDICATED monitor thread (never the pool: its whole job is
/// to fire when the pool is stuck) that samples the live resolver's DNS query counter and posts thread-pool latency
/// probes. A SUSTAINED stall — the DNS counter frozen for at least <see cref="DefaultStallDuration"/> while the pool
/// fails its probes — is logged with its reason (ring + SQLite log store, via <see cref="AppLog"/>) and then exits
/// the process, so the service supervisor (procd on OpenWrt, systemd elsewhere) restarts it in ~5 s instead of the
/// process sitting half-open until an operator notices (the field evidence: a starved process ignoring SIGTERM until
/// procd SIGKILLed it). Conservative by construction: a frozen counter alone is normal idle traffic (a healthy pool
/// answers the probe instantly), and the probes must fail on two consecutive samples — a single 5 s hiccup never
/// restarts anything. Wired into <see cref="ClientHost"/> for the whole run; stopped at the top of its shutdown.</summary>
public sealed class HangWatchdog : IDisposable
{
    /// <summary>How long the DNS query counter may stay frozen (while the pool fails its probes) before the stall
    /// is "sustained" and the process is exited — conservative against a transient legitimate stall: a false
    /// positive would restart the tunnel.</summary>
    public static readonly TimeSpan DefaultStallDuration = TimeSpan.FromSeconds(60);

    /// <summary>How often the monitor samples: the counter once and one thread-pool latency probe.</summary>
    internal static readonly TimeSpan DefaultSampleInterval = TimeSpan.FromSeconds(5);

    /// <summary>How long one thread-pool latency probe may take before it counts as failed — a healthy pool runs
    /// the probe in microseconds, so a timeout means severe saturation, not busyness.</summary>
    internal static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Consecutive failing probes required before a sustained freeze acts: one hiccup (a GC pause, a
    /// memory-pressure stall) never restarts the client — two in a row (~10 s of failing probes) does.</summary>
    internal const int FailingProbesToAct = 2;

    /// <summary>Grace between the reason line and <see cref="Environment.Exit(int)"/>: AppLog's store writer is
    /// async (Serilog's buffer absorbs the line), so the line needs a moment to land in the store before the
    /// process goes.</summary>
    internal static readonly TimeSpan StoreFlushGrace = TimeSpan.FromSeconds(2);

    private readonly Func<long> _sampleDnsProgress;
    private readonly TimeSpan _sampleInterval;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _stallDuration;
    private readonly Action<int> _exit;
    private readonly TimeSpan _storeFlushGrace;
    private readonly Func<TimeSpan, bool>? _probeOverride; // test seam: scripts the probe verdict without touching the pool
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Thread? _thread;

    /// <param name="sampleDnsProgress">The DNS-progress signal — the live session's resolver query counter (0 while
    /// no resolver is live). Called from the monitor thread; must be cheap and must not throw in production.</param>
    public HangWatchdog(Func<long> sampleDnsProgress)
        : this(sampleDnsProgress, null, null, null, null, null, null)
    {
    }

    /// <summary>Test seam: every interval, the probe override and the exit action are injectable, so a sustained
    /// stall is exercised in well under the production 60 s and the exit never touches a real process.</summary>
    internal HangWatchdog(
        Func<long> sampleDnsProgress,
        Func<TimeSpan, bool>? probeOverride,
        TimeSpan? sampleInterval = null,
        TimeSpan? probeTimeout = null,
        TimeSpan? stallDuration = null,
        Action<int>? exit = null,
        TimeSpan? storeFlushGrace = null)
    {
        _sampleDnsProgress = sampleDnsProgress;
        _probeOverride = probeOverride;
        _sampleInterval = sampleInterval ?? DefaultSampleInterval;
        _probeTimeout = probeTimeout ?? DefaultProbeTimeout;
        _stallDuration = stallDuration ?? DefaultStallDuration;
        _exit = exit ?? Environment.Exit;
        _storeFlushGrace = storeFlushGrace ?? StoreFlushGrace;
    }

    /// <summary>Starts the monitor thread (idempotent; the thread is a background thread — it never holds the
    /// process open).</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_thread is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            _thread = new Thread(() => Run(_cts.Token)) { IsBackground = true, Name = "idnet-hang-watchdog" };
            _thread.Start();
        }
    }

    /// <summary>Stops the monitor (idempotent): cancels the wait, lets the thread out and disposes. Bounded join —
    /// a monitor mid-probe wait leaves with it at most one probe timeout later.</summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        Thread? thread;
        lock (_gate)
        {
            cts = _cts;
            _cts = null;
            thread = _thread;
            _thread = null;
        }

        if (cts is null)
        {
            return;
        }

        try { cts.Cancel(); } catch (ObjectDisposedException) { /* already gone */ }
        try { thread?.Join(TimeSpan.FromSeconds(10)); } catch (ThreadInterruptedException) { /* the joiner was interrupted — the monitor thread is background and dies with the process */ }
        try { cts.Dispose(); } catch (ObjectDisposedException) { /* the monitor disposed it racing the cancel */ }
    }

    public void Dispose() => Stop();

    private void Run(CancellationToken ct)
    {
        long lastCounter = -1; // the first sample always reads as "moved" — nothing is frozen yet
        DateTime? frozenSinceUtc = null;
        var failingProbes = 0;
        while (!ct.IsCancellationRequested)
        {
            try { ct.WaitHandle.WaitOne(_sampleInterval); }
            catch (ObjectDisposedException) { break; } // Stop() disposed the CTS under the wait — done

            if (ct.IsCancellationRequested)
            {
                break;
            }

            // Thread-pool latency probe: does the pool still run posted work? A starved pool does not — that is
            // the whole signal. The wait blocks THIS dedicated thread; the pool is never in the loop.
            var probeOk = ProbeThreadPool();
            failingProbes = probeOk ? 0 : failingProbes + 1;

            // DNS-progress sample: the live resolver's query counter (0 while no resolver is live).
            long counter;
            try { counter = _sampleDnsProgress(); }
            catch { counter = lastCounter; } // a sampler fault reads as "no progress" — never as a crash

            if (counter != lastCounter)
            {
                lastCounter = counter;
                frozenSinceUtc = null; // DNS traffic is moving — not a stall
            }
            else if (frozenSinceUtc is null)
            {
                frozenSinceUtc = DateTime.UtcNow;
            }

            if (probeOk || frozenSinceUtc is not { } since || failingProbes < FailingProbesToAct)
            {
                continue; // healthy pool, or no freeze yet, or the probes have not failed consistently enough
            }

            var frozen = DateTime.UtcNow - since;
            if (frozen < _stallDuration)
            {
                continue; // the freeze is not sustained yet
            }

            // Sustained stall: the DNS query counter has been frozen for the whole stall duration while the pool
            // failed its probes twice in a row. Log the reason (ring + store through AppLog), give the async store
            // writer its moment, then exit — the service supervisor restarts the process.
            AppLog.Error($"hang watchdog: the process looks hung — the DNS query counter has been frozen for {frozen.TotalSeconds:0} s and thread-pool latency probes are timing out; exiting so the service supervisor restarts the client");
            try { Thread.Sleep(_storeFlushGrace); } catch (ThreadInterruptedException) { /* exiting anyway */ }
            if (ct.IsCancellationRequested)
            {
                return; // Stop() landed during the grace (a shutdown in flight) — the shutdown owns the exit now
            }

            _exit(1);
            return; // Environment.Exit never returns; the test seam does
        }
    }

    private bool ProbeThreadPool()
    {
        if (_probeOverride is { } scripted)
        {
            return scripted(_probeTimeout); // the test seam scripts the verdict without touching the pool
        }

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            ThreadPool.QueueUserWorkItem(static state => ((TaskCompletionSource)state!).TrySetResult(), done);
        }
        catch (Exception)
        {
            return false; // the pool refused the work — as good as starved
        }

        return done.Task.Wait(_probeTimeout);
    }
}
