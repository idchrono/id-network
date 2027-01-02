using System.Diagnostics;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #725's test-hardening pin (AC): the dispose watchdog, given a disposal that exceeds its budget,
/// fails the owning test with a message naming <c>DnsServer</c> and the budget — proven here over a stub whose
/// dispose hangs, which must fail within the budget instead of wedging the run.</summary>
public sealed class DnsDisposeWatchdogTests
{
    /// <summary>A disposal that never completes — the shape the #725 hang had (DnsServer.DisposeAsync parked on the
    /// blocked receive loop): the watchdog's only job is to turn it into a visible, bounded failure. Note
    /// <c>default(ValueTask)</c> is a COMPLETED ValueTask — the hang needs a task that stays pending.</summary>
    private sealed class HangingDispose : IAsyncDisposable
    {
        private readonly TaskCompletionSource _never = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync() => new(_never.Task); // nothing ever completes it — the hang itself
    }

    /// <summary>A disposal that faults inside the budget: the watchdog must not swallow it into a success.</summary>
    private sealed class FaultingDispose : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.FromException(new InvalidOperationException("dispose fault"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Dispose_That_Outlives_The_Budget_Fails_Naming_DnsServer_And_The_Budget()
    {
        var budget = TimeSpan.FromMilliseconds(200);
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<TimeoutException>(
            () => DnsDisposeWatchdog.RunAsync(new HangingDispose(), budget));

        // Fails WITHIN the budget (plus a scheduling margin) — bounded by the budget itself, not by the run:
        // the whole point is that the hang becomes a prompt, visible failure.
        Assert.True(sw.Elapsed <= budget + TimeSpan.FromSeconds(1),
            $"the watchdog failure took {sw.Elapsed.TotalMilliseconds:F0} ms — it must surface within the {budget.TotalMilliseconds:F0} ms budget");
        Assert.Contains("DnsServer", ex.Message, StringComparison.Ordinal); // the message names what hung
        Assert.Contains("200", ex.Message, StringComparison.Ordinal);       // …and the budget it was given
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Dispose_That_Faults_Within_The_Budget_Still_Surfaces_Its_Fault()
    {
        // The watchdog bounds the WAIT; a dispose that completes inside the budget with a fault is still a fault —
        // the owning test must see it, never a false success.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DnsDisposeWatchdog.RunAsync(new FaultingDispose(), DnsDisposeWatchdog.Budget));
        Assert.Contains("dispose fault", ex.Message, StringComparison.Ordinal);
    }
}
