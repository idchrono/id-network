using IdNet.Core.Dns;

namespace IdNet.Tests;

/// <summary>Spec #725's test hardening: <see cref="DnsServer"/> disposal bounded by a watchdog, so a hung dispose
/// fails its owning test visibly instead of wedging the run — the hang this spec fixes lived exactly here: the test
/// task never completed, xUnit's timeout fired but the framework still awaited the stuck task, and the whole
/// <c>IdNet.Core.Tests</c> run froze. Linked into IdNet.Core.Tests — the project whose DnsServer/DoH tests dispose
/// live resolvers (tests/Testing carries no assembly of its own — spec #621's linked-source pattern). Pinned by
/// <c>DnsDisposeWatchdogTests</c>: a stub whose dispose hangs must fail the test within the budget, with a message
/// naming <c>DnsServer</c> and the budget.</summary>
internal static class DnsDisposeWatchdog
{
    /// <summary>The budget every DnsServer test disposes within: generous against a healthy dispose (wake-up
    /// datagram + the product's bounded join), far under the suite's hang ceiling
    /// (<see cref="TestTimeouts.DefaultMs"/>) — a dispose that exceeds it is a hang, not slowness.</summary>
    internal static TimeSpan Budget => TimeSpan.FromSeconds(10);

    /// <summary>Disposes <paramref name="dns"/> within <paramref name="budget"/> — the shape every DnsServer/DoH
    /// test disposes through (spec #725). On budget exhaustion the owning test fails with a message naming
    /// <c>DnsServer</c> and the budget; it never wedges the run.</summary>
    internal static Task DisposeWithWatchdogAsync(this DnsServer dns, TimeSpan budget) =>
        RunAsync(dns, budget);

    /// <summary>Awaits <paramref name="disposable"/>'s dispose against <see cref="Task.Delay(TimeSpan)"/>. On budget
    /// exhaustion throws <see cref="TimeoutException"/> naming <c>DnsServer</c> and the budget; a dispose that
    /// completes within the budget but faults still surfaces its fault. The abandoned (hung) dispose task keeps
    /// running — the test has already failed visibly, which is the point: the run moves on.</summary>
    internal static async Task RunAsync(IAsyncDisposable disposable, TimeSpan budget)
    {
        var dispose = disposable.DisposeAsync().AsTask();
        if (await Task.WhenAny(dispose, Task.Delay(budget)).ConfigureAwait(false) != dispose)
        {
            throw new TimeoutException($"DnsServer dispose did not complete within {budget.TotalMilliseconds:F0} ms — the owning test would otherwise wedge the run");
        }

        await dispose.ConfigureAwait(false); // within budget: a real dispose fault still surfaces
    }
}
