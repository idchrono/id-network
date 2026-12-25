using System.Diagnostics;

namespace IdNet.Client.Diagnostics;

/// <summary>The doctor's executor (plan diagnostics-doctor-page step 1): runs the registered <see cref="IDiagCheck"/> suite
/// layer by layer in <see cref="DiagLayer"/> order — each layer only means something once the one below it passed — with checks
/// inside a layer running concurrently under hard budgets so a half-dead connection can never hang the walk: every check gets a
/// per-check timeout (a timed-out probe reports Fail "timed out") and the whole run a global cap (checks still pending when it
/// expires report Skip). The first failed <see cref="IDiagCheck.Gate"/> check marks every remaining higher-layer check Skip with
/// the blocker's id, mirroring how the troubleshooting workflow stops at the first broken layer. Single-flight on purpose: probes
/// ride the very connection they diagnose, so overlapping runs would cross-contaminate results — <see cref="TryStart"/> rejects a
/// concurrent start (the diag API maps that to HTTP 409) and the last completed report stays cached for late readers.</summary>
public sealed class DiagRunner
{
    /// <summary>Default hard deadline for one check — generous enough for a WAN TLS handshake, short enough to keep the UI live.</summary>
    public static readonly TimeSpan DefaultPerCheckTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Default wall-clock budget for a whole run; stragglers past it are skipped, never awaited.</summary>
    public static readonly TimeSpan DefaultGlobalCap = TimeSpan.FromSeconds(20);

    private readonly object _flightGate = new();
    private readonly IReadOnlyList<IDiagCheck> _checks; // registration order — kept as the within-layer display order
    private readonly TimeSpan _perCheckTimeout;
    private readonly TimeSpan _globalCap;
    private Task<DiagRunReport>? _inFlight;

    public DiagRunner(IEnumerable<IDiagCheck> checks, TimeSpan? perCheckTimeout = null, TimeSpan? globalCap = null)
    {
        ArgumentNullException.ThrowIfNull(checks);
        _checks = [.. checks];
        var dupe = _checks.GroupBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (dupe is not null)
        {
            throw new ArgumentException($"duplicate diagnostic check id '{dupe.Key}'", nameof(checks));
        }

        _perCheckTimeout = perCheckTimeout ?? DefaultPerCheckTimeout;
        _globalCap = globalCap ?? DefaultGlobalCap;
    }

    /// <summary>The report of the most recent completed run, or null when none finished yet. Untouched while a new run is in
    /// flight, so the UI can show the previous result until the fresh one lands.</summary>
    public DiagRunReport? LastReport { get; private set; }

    /// <summary>Whether a run is currently executing (the API uses nothing beyond this + <see cref="TryStart"/>'s rejection).</summary>
    public bool IsRunning
    {
        get
        {
            lock (_flightGate)
            {
                return _inFlight is not null;
            }
        }
    }

    /// <summary>Kicks off a full layer-ordered run and returns its task — await it for the complete report (POST /api/diag/run does
    /// exactly that). Returns null instead of starting when another run is still in flight: single-flight, surfaced as HTTP 409 by
    /// the API. The run id is minted here — inside the single-flight lock, so every <paramref name="onProgress"/> callback and the
    /// report itself carry the SAME id (issue #459: the SPA stamps late frames with it and drops the ones of a run whose report it
    /// already rendered). <paramref name="onProgress"/> fires once per check reaching a terminal status (Skip included, so blocked
    /// layers grey out live); calls are serialized under one lock, so subscribers need no locking of their own, and exceptions from
    /// them are swallowed — a vanished SSE listener must never kill the diagnosis it was watching.</summary>
    public Task<DiagRunReport>? TryStart(DiagContext ctx, Action<DiagProgress>? onProgress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var tcs = new TaskCompletionSource<DiagRunReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        string runId;
        lock (_flightGate)
        {
            if (_inFlight is not null)
            {
                return null; // busy — the caller answers 409
            }

            runId = Guid.NewGuid().ToString("N");
            _inFlight = tcs.Task;
        }

        _ = PumpAsync(tcs, ctx, runId, onProgress, ct);
        return tcs.Task;
    }

    /// <summary>Drives one run to its report and publishes it (cache + clear in-flight) exactly once, whatever happens inside.</summary>
    private async Task PumpAsync(TaskCompletionSource<DiagRunReport> tcs, DiagContext ctx, string runId, Action<DiagProgress>? onProgress, CancellationToken ct)
    {
        try
        {
            var report = await RunLayersAsync(ctx, runId, onProgress, ct).ConfigureAwait(false);
            lock (_flightGate)
            {
                _inFlight = null;
                LastReport = report;
            }

            tcs.SetResult(report);
        }
        catch (Exception e)
        {
            // checks never fault the runner (their exceptions become Fail results), so this only catches engine bugs or a
            // cancellation racing past every guard: free the slot and hand the failure to whoever started the run.
            lock (_flightGate)
            {
                _inFlight = null;
            }

            tcs.SetException(e);
        }
    }

    private async Task<DiagRunReport> RunLayersAsync(DiagContext ctx, string runId, Action<DiagProgress>? onProgress, CancellationToken ct)
    {
        var startedUtc = DateTime.UtcNow;
        var runSw = Stopwatch.StartNew();
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(_globalCap);
        var progressGate = new object();
        string? blockedBy = null;
        var layers = new List<DiagLayerReport>();

        foreach (var layer in Enum.GetValues<DiagLayer>()) // enum order == dependency order; empty layers are omitted from the report
        {
            var layerChecks = _checks.Where(c => c.Layer == layer).ToArray();
            if (layerChecks.Length == 0)
            {
                continue;
            }

            var wasBlocked = blockedBy is not null;
            List<DiagCheckResult>? blocked = null;
            var runnable = layerChecks;
            if (wasBlocked)
            {
                // #177: the skip cascade may never hide an Unskippable check — its verdict is often the evidence ABOUT the
                // failed gate (tun-routing's escape probe names FM2 when server-tcp died). The rest skip naming the blocker.
                blocked = [];
                var keep = new List<IDiagCheck>();
                foreach (var c in layerChecks)
                {
                    if (c.Unskippable)
                    {
                        keep.Add(c);
                    }
                    else
                    {
                        var skipped = Result(c, DiagStatus.Skip, $"skipped — blocked by failed gate '{blockedBy}'", null, 0);
                        blocked.Add(skipped);
                        Report(onProgress, progressGate, runId, skipped);
                    }
                }

                runnable = [.. keep];
            }

            var ran = await Task.WhenAll(runnable.Select(async c =>
            {
                var r = await RunOneAsync(c, ctx, ct, budgetCts, runSw).ConfigureAwait(false);
                lock (progressGate)
                {
                    Report(onProgress, progressGate, runId, r);
                    if (r.Status == DiagStatus.Fail && c.Gate && blockedBy is null)
                    {
                        blockedBy = r.Id; // first failed gate wins; same-layer siblings already ran and are kept as-is
                    }
                }

                return r;
            })).ConfigureAwait(false);

            // Re-merge in registration order so layer rows keep their authored sequence, skipped and executed alike.
            var rows = new List<DiagCheckResult>(layerChecks.Length);
            var ranIdx = 0;
            var skipIdx = 0;
            foreach (var c in layerChecks)
            {
                if (wasBlocked && !c.Unskippable)
                {
                    rows.Add(blocked![skipIdx++]);
                }
                else
                {
                    rows.Add(ran[ranIdx++]);
                }
            }

            layers.Add(new DiagLayerReport(layer, rows));
        }

        return new DiagRunReport(runId, startedUtc, runSw.Elapsed.TotalMilliseconds, layers);
    }

    /// <summary>Runs one check under its per-check timeout inside the run's global budget. Every check starts through
    /// <c>Task.Run</c> off the runner's thread (#448), so a check that does its work before handing back its task — the
    /// synchronous probes shell out and return <see cref="Task.FromResult"/> — can no longer block the race, its same-layer
    /// siblings, or the report: the budgets hold for synchronous checks exactly as for asynchronous ones. The linked token
    /// carries both deadlines (the per-check timer is deliberately not clamped to the remainder — when the cap expires first
    /// that cancellation arrives via <paramref name="budgetCts"/> and gets attributed to the cap), and the WhenAny race
    /// abandons even a check that ignores its token: it keeps running orphaned but can never hold up the report.</summary>
    private async Task<DiagCheckResult> RunOneAsync(IDiagCheck check, DiagContext ctx, CancellationToken ct, CancellationTokenSource budgetCts, Stopwatch runSw)
    {
        if (_globalCap - runSw.Elapsed <= TimeSpan.Zero)
        {
            return Result(check, DiagStatus.Skip, "skipped — the global time budget was exhausted before it ran", null, 0);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, budgetCts.Token);
        timeoutCts.CancelAfter(_perCheckTimeout);
        // a completion signalled by *any* trip of timeoutCts (own timer, global cap or external ct) — CTS itself exposes no awaitable
        var deadlineHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadlineSignal = timeoutCts.Token.Register(static s => ((TaskCompletionSource)s!).TrySetResult(), deadlineHit);
        var sw = Stopwatch.StartNew();

        var token = timeoutCts.Token; // captured before the hop — the CTS is disposed when this method returns, while an abandoned check may still run
        // #448: the call moves onto the pool, so the race below is reached BEFORE a synchronous check does its work (the shell-outs
        // of leak-guard/exit-nat used to block the caller here, escaping both budgets). A synchronous throw — the null-task guard
        // included — faults the task, and the catch at the result await reports it with the established "threw …" text.
        var runTask = Task.Run(() => check.RunAsync(ctx, token) ?? throw new InvalidOperationException($"check '{check.Id}' returned no task"));

        if (await Task.WhenAny(runTask, deadlineHit.Task).ConfigureAwait(false) != runTask && !runTask.IsCompleted)
        {
            _ = runTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default); // an orphaned check may still fault later — observe it quietly
            return Abandoned(check, sw, ct, budgetCts); // still running when a deadline hit
        }

        try
        {
            var result = await runTask.ConfigureAwait(false);
            return result with { DurationMs = sw.Elapsed.TotalMilliseconds }; // the runner owns timing, not the checks
        }
        catch (OperationCanceledException)
        {
            return Abandoned(check, sw, ct, budgetCts); // cooperative check that observed its cancellation
        }
        catch (Exception e)
        {
            return Fail(check, sw, $"threw {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Attributes an unfinished check to its cause: external cancel → Skip, global cap expiry → Skip naming the budget,
    /// otherwise the per-check timeout → Fail "timed out" (the plan's hard rule: a probe that never answers is broken).</summary>
    private DiagCheckResult Abandoned(IDiagCheck check, Stopwatch sw, CancellationToken ct, CancellationTokenSource budgetCts) => ct.IsCancellationRequested
        ? Result(check, DiagStatus.Skip, "cancelled before completion", null, sw.Elapsed.TotalMilliseconds)
        : budgetCts.IsCancellationRequested
            ? Result(check, DiagStatus.Skip, $"skipped — the global time budget ({_globalCap.TotalSeconds:0.#} s) ran out while it was still running", null, sw.Elapsed.TotalMilliseconds)
            : new DiagCheckResult(check.Id, check.Layer, check.Title, DiagStatus.Fail, $"timed out after {_perCheckTimeout.TotalSeconds:0.#} s", null, sw.Elapsed.TotalMilliseconds);

    private static void Report(Action<DiagProgress>? onProgress, object progressGate, string runId, DiagCheckResult r)
    {
        if (onProgress is null)
        {
            return;
        }

        try
        {
            onProgress(new DiagProgress(runId, r.Id, r.Status));
        }
        catch
        {
            // progress is best-effort (SSE subscribers come and go mid-run)
        }
    }

    private static DiagCheckResult Result(IDiagCheck c, DiagStatus status, string detail, string? hint, double durationMs)
        => new(c.Id, c.Layer, c.Title, status, detail, hint, durationMs);

    private static DiagCheckResult Fail(IDiagCheck c, Stopwatch sw, string detail)
        => new(c.Id, c.Layer, c.Title, DiagStatus.Fail, detail, null, sw.Elapsed.TotalMilliseconds);
}
