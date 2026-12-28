using System.Diagnostics;

namespace IdNet.Tests;

/// <summary>Spec #617: the one wait helper every timing test rides — outcome-based waits bounded by a
/// <see cref="TimingBudget"/> policy ceiling, replacing the ~28 private WaitUntilAsync copies with their
/// divergent magic budgets. Polls at a 20 ms beat (<see cref="PollMs"/> — the helper's own cadence, the one
/// interval <see cref="TimingBudget.Beat"/> budgets are ratios of; never a test's budget).</summary>
internal static class Wait
{
    /// <summary>The helper's sampling beat in milliseconds.</summary>
    internal const int PollMs = 20;

    /// <summary>Waits until <paramref name="condition"/> turns true, bounded by <paramref name="budget"/>;
    /// throws <see cref="TimeoutException"/> when the ceiling passes with the condition still false. The
    /// condition is the outcome ("the relay is ready", "the member is gone") — the budget only bounds how long
    /// a real defect may take to surface.</summary>
    public static async Task UntilAsync(Func<bool> condition, TimingBudget budget, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            ct.ThrowIfCancellationRequested();
            if (sw.Elapsed > budget.Ceiling)
            {
                throw new TimeoutException($"condition not met within {budget.Ceiling.TotalMilliseconds:F0} ms");
            }

            await Task.Delay(PollMs, ct);
        }
    }

    /// <summary>Settles an outcome over a window: <paramref name="settled"/> must hold for the whole
    /// <paramref name="budget"/> window — the moment it turns false the outcome broke and the wait fails fast —
    /// and the wait succeeds when the window elapses with the outcome still holding. This is the shape of "the
    /// session never goes stale", "the link never drops", "nothing retried after the stop": an observation of
    /// the outcome across product-paced windows, not a sampled wall-clock bound.</summary>
    public static async Task SettleAsync(TimingBudget budget, Func<bool> settled, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < budget.Ceiling)
        {
            ct.ThrowIfCancellationRequested();
            if (!settled())
            {
                throw new TimeoutException($"the settled outcome broke within {budget.Ceiling.TotalMilliseconds:F0} ms");
            }

            await Task.Delay(PollMs, ct);
        }

        if (!settled())
        {
            throw new TimeoutException("the settled outcome broke at the window's end");
        }
    }

    /// <summary>The typed shape of <see cref="UntilAsync(Func,bool,TimingBudget,CancellationToken)"/> for waits
    /// whose outcome IS a produced object (the server's member row, the failure event…): polls
    /// <paramref name="producer"/> until it yields a value <paramref name="done"/> accepts, bounded by
    /// <paramref name="budget"/>, and returns that value.</summary>
    public static async Task<T> UntilAsync<T>(Func<T?> producer, Func<T, bool> done, TimingBudget budget, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var value = producer();
            if (value is not null && done(value))
            {
                return value;
            }

            if (sw.Elapsed > budget.Ceiling)
            {
                throw new TimeoutException($"produced outcome not accepted within {budget.Ceiling.TotalMilliseconds:F0} ms");
            }

            await Task.Delay(PollMs, ct);
        }
    }
}
