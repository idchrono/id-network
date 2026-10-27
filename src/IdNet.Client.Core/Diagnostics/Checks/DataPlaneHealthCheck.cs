using IdNet.Client.Storage;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>Health layer heuristic (plan diagnostics-doctor-page check #8): the FM1 signature — a session up long enough that
/// traffic should flow, whose receive counters freeze while transmit keeps growing, means the node's receive loop died silently
/// behind an outwardly healthy "Connected" state. Detection needs movement, so it compares two stats samples spaced a couple of
/// seconds through <see cref="DiagContext.StatsSnapshotProvider"/> / <see cref="DiagContext.SampleDelay"/> (tests fake both: no
/// real sleep, scripted counter progression). Deliberately never reports Fail on frozen-rx alone: with tx also flat the far more
/// likely story is an idle-but-perfectly-healthy laptop, and the plan calls out exactly that false positive as the reason this
/// stays a Warn.</summary>
public sealed class DataPlaneHealthCheck : IDiagCheck
{
    /// <summary>A younger session has too little history for the frozen-rx pattern to mean anything (buffers still filling,
    /// nothing may have been sent yet) — the check passes without sampling rather than crying wolf.</summary>
    public static readonly TimeSpan DefaultMinUptime = TimeSpan.FromSeconds(60);

    private readonly TimeSpan _minUptime;
    private readonly TimeSpan _sampleSpacing;
    private readonly long _idleTxBytes; // tx growth under which a frozen rx is judged "quiet", not "dead"

    public DataPlaneHealthCheck(TimeSpan? minUptime = null, TimeSpan? sampleSpacing = null, long idleTxBytes = 4096)
    {
        _minUptime = minUptime ?? DefaultMinUptime;
        _sampleSpacing = sampleSpacing ?? TimeSpan.FromSeconds(2);
        _idleTxBytes = idleTxBytes;
    }

    public string Id => "data-plane-health";

    public DiagLayer Layer => DiagLayer.Health;

    public string Title => "Receive path alive (FM1 heuristic)";

    public bool Gate => false; // last layer, and it only ever warns

    public async Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        if (ctx.StatsSnapshotProvider is not { } stats)
        {
            return Result(DiagStatus.Skip, "no live stats source to read counters from", null);
        }

        if (stats() is not StatsSnapshot first || first.Session is not { } s1)
        {
            return Result(DiagStatus.Skip, "no active session — nothing to observe", null);
        }

        if (s1.UptimeSec <= _minUptime.TotalSeconds)
        {
            return Result(DiagStatus.Pass, $"session up {s1.UptimeSec:F0} s — below the {_minUptime.TotalSeconds:F0} s window the FM1 pattern needs", null);
        }

        Func<TimeSpan, CancellationToken, Task> delay = ctx.SampleDelay ?? (static (d, c) => Task.Delay(d, c));
        await delay(_sampleSpacing, ct).ConfigureAwait(false);

        if (stats() is not StatsSnapshot second || second.Session is not { } s2)
        {
            return Result(DiagStatus.Skip, "session ended while sampling", null);
        }

        if (s2.StartedUtc != s1.StartedUtc)
        {
            return Result(DiagStatus.Skip, "session restarted while sampling — counters are not comparable", null);
        }

        var rxDelta = s2.RxBytes - s1.RxBytes;
        var txDelta = s2.TxBytes - s1.TxBytes;
        var span = Math.Max(1, _sampleSpacing.TotalSeconds);
        if (rxDelta > 0)
        {
            return Result(DiagStatus.Pass, $"rx growing with tx over {_sampleSpacing.TotalSeconds:F0} s (+{rxDelta / span:F0} B/s rx, +{txDelta / span:F0} B/s tx)", null);
        }

        if (txDelta > _idleTxBytes)
        {
            return Result(DiagStatus.Warn,
                $"rx frozen at {s1.RxBytes} bytes for {_sampleSpacing.TotalSeconds:F0} s while tx grew +{txDelta} bytes (session up {s1.UptimeSec:F0} s)",
                "FM1 signature: the receive loop may have died silently behind a healthy-looking 'Connected' state — check /api/logs for an exception near the last successful rx");
        }

        return Result(DiagStatus.Pass, $"no traffic either direction over {_sampleSpacing.TotalSeconds:F0} s — idle but healthy", null);
    }

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
