using IdNet.Client;
using IdNet.Client.App;
using Xunit;

namespace IdNet.Tests;

/// <summary>#619 item 5: the hang watchdog — a dedicated monitor that samples the DNS query counter and posts
/// thread-pool latency probes. A sustained stall (the counter frozen for the stall duration while the pool fails
/// its probes twice in a row) is logged with its reason and exits the process so the supervisor restarts it; a
/// frozen counter alone (healthy pool, idle traffic) or a single probe hiccup never acts. The seams script the
/// probe verdict and the exit, so nothing here waits for a real 60 s or touches a real process.</summary>
public class HangWatchdogTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(40);   // sample interval
    private static readonly TimeSpan ShortProbe = TimeSpan.FromMilliseconds(20); // probe timeout
    private static readonly TimeSpan ShortStall = TimeSpan.FromMilliseconds(120); // "sustained" freeze

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Sustained_Stall_Logs_The_Reason_And_Exits()
    {
        // The counter never moves AND the pool fails its probes: past the stall duration the reason lands in the
        // log (ring + store through AppLog) and the process is exited with code 1 — the supervisor's restart cue.
        int? exitCode = null;
        using var watchdog = new HangWatchdog(() => 0, probeOverride: _ => false,
            sampleInterval: Fast, probeTimeout: ShortProbe, stallDuration: ShortStall,
            exit: code => exitCode = code, storeFlushGrace: TimeSpan.Zero);
        watchdog.Start();
        await WaitUntilAsync(() => exitCode is not null);
        Assert.Equal(1, exitCode);
        Assert.Contains("hang watchdog", AppLog.Snapshot());
        Assert.Contains("DNS query counter has been frozen", AppLog.Snapshot());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Frozen_Counter_With_A_Healthy_Pool_Never_Exits()
    {
        // Idle traffic is normal: the counter is frozen, but a healthy pool answers every probe instantly — no
        // stall, no exit (the false-positive guard the conservative threshold exists for).
        int? exitCode = null;
        using var watchdog = new HangWatchdog(() => 0, probeOverride: _ => true,
            sampleInterval: Fast, probeTimeout: ShortProbe, stallDuration: ShortStall,
            exit: code => exitCode = code, storeFlushGrace: TimeSpan.Zero);
        watchdog.Start();
        await Task.Delay(ShortStall * 4); // four stall durations of frozen counter + healthy probes
        Assert.Null(exitCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Moving_Counter_With_Failing_Probes_Never_Exits()
    {
        // DNS traffic is moving (the resolver is answering) even while a probe hiccups — the process is doing
        // work, not hung: no exit.
        int? exitCode = null;
        var counter = 0;
        using var watchdog = new HangWatchdog(() => Interlocked.Increment(ref counter), probeOverride: _ => false,
            sampleInterval: Fast, probeTimeout: ShortProbe, stallDuration: ShortStall,
            exit: code => exitCode = code, storeFlushGrace: TimeSpan.Zero);
        watchdog.Start();
        await Task.Delay(ShortStall * 4);
        Assert.Null(exitCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Single_Probe_Hiccup_Never_Exits()
    {
        // One failing probe between healthy ones is a hiccup, not a starved pool: the two-consecutive-failure
        // guard holds the exit back even with a frozen counter for far longer than the stall duration.
        int? exitCode = null;
        var calls = 0;
        using var watchdog = new HangWatchdog(() => 0, probeOverride: _ => Interlocked.Increment(ref calls) % 2 == 1,
            sampleInterval: Fast, probeTimeout: ShortProbe, stallDuration: ShortStall,
            exit: code => exitCode = code, storeFlushGrace: TimeSpan.Zero);
        watchdog.Start();
        await Task.Delay(ShortStall * 4); // every other probe fails — never two in a row
        Assert.Null(exitCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Stop_Ends_The_Monitor()
    {
        // Stopping the watchdog (ClientHost does it at the top of Shutdown) ends the monitor thread: no exit
        // fires afterwards, and Start/Stop are idempotent.
        int? exitCode = null;
        var watchdog = new HangWatchdog(() => 0, probeOverride: _ => false,
            sampleInterval: Fast, probeTimeout: ShortProbe, stallDuration: TimeSpan.FromHours(1),
            exit: code => exitCode = code, storeFlushGrace: TimeSpan.Zero);
        watchdog.Start();
        watchdog.Start(); // idempotent
        await Task.Delay(100);
        watchdog.Stop();
        watchdog.Stop(); // idempotent
        watchdog.Dispose();
        await Task.Delay(100); // margin beat — give the stopped monitor a beat to fire a stray exit — nothing may follow the stop
        Assert.Null(exitCode); // the stall duration was an hour away — and the monitor is gone anyway
    }
}
