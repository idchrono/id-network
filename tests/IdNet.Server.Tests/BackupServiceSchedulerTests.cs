using IdNet.Server.Backup;
using Xunit;

namespace IdNet.Tests;

/// <summary>BackupService's scheduler (plan container-deploy, spec #278 backoff): the injectable-clock schedule
/// tests — split out of the former BackupServiceTests so the fake-time loops parallelize with the rest of the
/// suite (spec #617 step 4). The waits here ride the shared <see cref="Wait"/> helper with
/// <see cref="TimingBudget"/> budgets (the old per-class magic-seconds copies are gone).</summary>
public class BackupServiceSchedulerTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Scheduler_Runs_Only_When_Enabled_And_Then_At_The_Interval()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var t = new DateTime(2026, 9, 23, 0, 0, 0, DateTimeKind.Utc);
        var clock = () => new DateTimeOffset(t, TimeSpan.Zero);
        // the fake delay "passes" the requested time by advancing the fake clock
        // (clamped far from the DateTime overflow the idle spin would otherwise reach).
        // It must yield to the thread pool: an already-completed task would let RunAsync's
        // while-loop spin synchronously on the caller's thread and never return. And it must
        // cost some real time: a zero-cost interval wait would let the loop race through dozens
        // of 24 h boundaries before the test observes it, and retention would trim the very
        // archives the assertions read.
        var delay = async (TimeSpan span, CancellationToken ct) =>
        {
            t = t.Add(span);
            if (t.Year > 3000)
            {
                t = new DateTime(3000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        };
        var svc = new BackupService(td.Path, clock: clock, delay: delay);
        svc.UpdateConfig(intervalHours: 24, keep: 10);
        svc.UpdateConfig(enabled: false); // start disabled

        using var cts = new CancellationTokenSource();
        var loop = svc.RunAsync(cts.Token);
        try
        {
            // while disabled: the loop only idles — let it spin (fake time races ahead) and check nothing was made
            await Wait.SettleAsync(TimingBudget.Beat(250), () => svc.List().Count == 0); // the 5 s idle window as a ratio of the sampling beat — a wrongful archive fails the settle at once

            Assert.Empty(svc.List());

            var atEnable = t;
            svc.UpdateConfig(enabled: true);
            // enabled + no archives yet = due at the very next loop pass (a fresh install backs up
            // immediately). The loop then races through the 24 h boundaries in fake time, so wait for
            // two archives and stop the loop to freeze the state before reading it.
            await Wait.UntilAsync(() => svc.List().Count >= 2, TimingBudget.Beat(750));
            cts.Cancel();
            try { await loop; } catch (OperationCanceledException) { }

            // the first archive was made right after the enable — inside one interval, not at a later
            // boundary — and the second is exactly the interval later
            var listed = svc.List(); // newest first
            var b1 = listed[^1];
            var b2 = listed[^2];
            Assert.InRange(b1.CreatedAtUtc, atEnable, atEnable.AddHours(1));
            Assert.Equal(TimeSpan.FromHours(24), b2.CreatedAtUtc - b1.CreatedAtUtc);
        }
        finally
        {
            cts.Cancel();
            try { await loop; } catch (OperationCanceledException) { }
        }
    }

    /// <summary>A service whose runs fail while <see cref="FailuresLeft"/> lasts — the backoff seam (spec #278);
    /// once they run out the real <c>CreateCoreAsync</c> runs and fills archives.</summary>
    private sealed class FlakyBackupService(string dataDir, Func<DateTimeOffset> clock, Func<TimeSpan, CancellationToken, Task> delay)
        : BackupService(dataDir, clock: clock, delay: delay)
    {
        public volatile int FailuresLeft = int.MaxValue;
        protected override Task<BackupInfo> CreateCoreAsync(CancellationToken ct)
        {
            if (FailuresLeft > 0)
            {
                FailuresLeft--; // consumed by this attempt — once the budget runs out, the real run fills archives
                return Task.FromException<BackupInfo>(new IOException("simulated disk full"));
            }

            return base.CreateCoreAsync(ct);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Scheduler_BacksOff_Failed_Runs_Instead_Of_Hot_Looping()
    {
        // Before spec #278: with no archive ever made, NextRunLocked returned `now` — every pass was due with
        // wait zero, and a failing CreateAsync looped hot: full data-dir walks, two log lines, one SSE event each.
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var t = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
        var clock = () => new DateTimeOffset(t, TimeSpan.Zero);
        var waits = new List<TimeSpan>();
        var svc = new FlakyBackupService(td.Path, clock, (span, ct) =>
        {
            lock (waits) { waits.Add(span); }
            t = t.Add(span); // the fake clock keeps pace with the waits, exactly like the interval test above
            return Task.Delay(10, ct);
        });
        svc.UpdateConfig(intervalHours: 24, keep: 10); // enabled by default — a fresh install is due at once

        using var cts = new CancellationTokenSource();
        var loop = svc.RunAsync(cts.Token);
        try
        {
            await Wait.UntilAsync(() => { lock (waits) { return waits.Count(w => w > TimeSpan.Zero) >= 13; } }, TimingBudget.Beat(1000));
            lock (waits)
            {
                Assert.Equal(TimeSpan.Zero, waits[0]); // the fresh-install first attempt is untouched
                // The recorded stream alternates: a zero wait on each due pass (the attempt itself), the backoff
                // in between. Two consecutive zeros would be the old hot loop — the sequence pins both shapes.
                for (var i = 1; i < waits.Count; i++)
                {
                    Assert.False(waits[i] == TimeSpan.Zero && waits[i - 1] == TimeSpan.Zero, "two due passes in a row — hot loop");
                }
                var nz = waits.Where(w => w > TimeSpan.Zero).ToList();
                for (var k = 0; k <= 10; k++)
                {
                    Assert.Equal(TimeSpan.FromSeconds(60L << k), nz[k]); // doubles from the 60 s floor …
                }
                Assert.Equal(TimeSpan.FromHours(24), nz[11]); // … and is capped at the interval, never longer
                Assert.Equal(TimeSpan.FromHours(24), nz[12]);
            }
            Assert.Empty(svc.List()); // nothing succeeded: the loop is paced by the backoff, not by a schedule entry
        }
        finally
        {
            cts.Cancel();
            try { await loop; } catch (OperationCanceledException) { }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Scheduler_Resumes_The_Plain_Schedule_After_The_First_Success()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var t = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
        var clock = () => new DateTimeOffset(t, TimeSpan.Zero);
        var waits = new List<TimeSpan>();
        var svc = new FlakyBackupService(td.Path, clock, (span, ct) =>
        {
            lock (waits) { waits.Add(span); }
            t = t.Add(span);
            return Task.Delay(10, ct);
        });
        svc.UpdateConfig(intervalHours: 1, keep: 5);
        svc.FailuresLeft = 3; // attempts 1..3 fail, the 4th runs the real archive

        using var cts = new CancellationTokenSource();
        var loop = svc.RunAsync(cts.Token);
        try
        {
            await Wait.UntilAsync(() => { lock (waits) { return waits.Count >= 7; } }, TimingBudget.Beat(750));
            lock (waits)
            {
                Assert.Equal(TimeSpan.FromSeconds(60), waits[1]); // the backoff is live while the list stays empty …
                Assert.Equal(TimeSpan.FromSeconds(120), waits[3]);
                Assert.Equal(TimeSpan.FromSeconds(240), waits[5]); // the 4th due attempt (waits[6]) runs the real archive
            }

            await Wait.UntilAsync(() => svc.List().Count >= 1, TimingBudget.Beat(750)); // it completed — failures cleared (the fake clock may race past the next interval, so >= not ==)
            await Wait.UntilAsync(() => { lock (waits) { return waits.Count >= 8; } }, TimingBudget.Beat(750));
            lock (waits)
            {
                Assert.Equal(TimeSpan.FromHours(1), waits[7]); // the plain interval schedule resumes at once
            }
        }
        finally
        {
            cts.Cancel();
            try { await loop; } catch (OperationCanceledException) { }
        }
    }
}
