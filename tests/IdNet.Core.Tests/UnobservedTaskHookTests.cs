using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using IdNet.Core.Logging;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #243: <see cref="UnobservedTaskLogging"/> — the global hook that surfaces faulted fire-and-forget tasks as a
/// Warn log line instead of letting them vanish on the finalizer thread. The fault is produced exactly the way production
/// produces it (a throw inside a fire-and-forget Task.Run whose reference is dropped) and surfaced the
/// proven way: GC + finalizer spin (the pattern pinned in ServerConnTraceabilityTests). The hook is uninstalled in `finally` so
/// the global TaskScheduler subscription cannot leak into the rest of the suite.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class UnobservedTaskHookTests
{
    /// <summary>The fault under test — its type name and a per-run unique message make the captured line unmistakable among any
    /// lines parallel classes' faults could produce while the hook is installed.</summary>
    private sealed class HookFault : Exception
    {
        public HookFault(string message) : base(message) { }
    }

    /// <summary>AC: a faulted unobserved task surfaces as exactly one Warn line via the hook (prefix `task:`, exception type +
    /// message), and the hook observed it — the probe, subscribed AFTER Install, must see e.Observed already true.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Faulted_Unobserved_Task_Logs_One_Warn_Line_And_Is_Observed()
    {
        var lines = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var observations = new ConcurrentQueue<(bool Ours, bool Observed)>();
        UnobservedTaskLogging.Uninstall(); // take the sink deterministically — a RunAsync test in this serialized collection may have installed the AppLog sink first (no-op when nothing is installed)
        UnobservedTaskLogging.Install((level, message) => lines.Enqueue((level, message)));
        void Probe(object? sender, UnobservedTaskExceptionEventArgs e) => observations.Enqueue((
            e.Exception.InnerExceptions.Any(ex => ex is HookFault), e.Observed));
        TaskScheduler.UnobservedTaskException += Probe; // subscribed after Install: multicast order proves the hook ran first

        try
        {
            var marker = "hook-fault-" + Guid.NewGuid().ToString("N");
            StartFaultedTaskAndDrop(marker);

            // Issue #628: spin until OUR line, not any line — parallel classes' faulted tasks (observed: two foreign
            // ObjectDisposedException lines under a loaded run) finalize into the process-wide hook while we wait, and
            // an any-line exit released the spin before our own fault surfaced.
            SpinUntilCaptured(() => lines.Any(l => l.Message.Contains(marker)));

            var ours = lines.Where(l => l.Message.Contains(marker)).ToList();
            Assert.Single(ours); // one line per fault, no duplicates
            var (level, message) = ours[0];
            Assert.Equal(LogLevel.Warn, level);
            Assert.StartsWith("task:", message);
            Assert.DoesNotContain('\n', message);
            Assert.Contains(nameof(HookFault), message); // exception type + message are what make the line forensically useful
            Assert.Contains(marker, message);

            Assert.Contains((true, true), observations); // our fault reached the scheduler and the hook had already SetObserved() it
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Probe;
            UnobservedTaskLogging.Uninstall();
        }
    }

    /// <summary>AC: repeated installs subscribe once — the second Install is a no-op (the first sink stays), so one fault still
    /// yields exactly one line, through the first sink only.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Repeated_Install_Subscribes_Once_And_First_Sink_Wins()
    {
        var first = new ConcurrentQueue<string>();
        var second = new ConcurrentQueue<string>();
        UnobservedTaskLogging.Uninstall(); // take the sink deterministically — see the other test's comment
        UnobservedTaskLogging.Install((_, message) => first.Enqueue(message));
        UnobservedTaskLogging.Install((_, message) => second.Enqueue(message)); // idempotent: must not add a second subscription

        try
        {
            var marker = "hook-fault-" + Guid.NewGuid().ToString("N");
            StartFaultedTaskAndDrop(marker);

            SpinUntilCaptured(() => first.Any(m => m.Contains(marker))); // #628: our line, not any line — same foreign-fault early exit as the test above

            Assert.Single(first, message => message.Contains(marker));
            Assert.DoesNotContain(second, message => message.Contains(marker));
        }
        finally
        {
            UnobservedTaskLogging.Uninstall();
        }
    }

    /// <summary>Starts a task that throws and returns without keeping any reference to it — only the finalizer can then surface
    /// the fault, which is the exact production shape of an unobserved fire-and-forget. NoInlining so no stack reference from the
    /// caller's frame can keep the faulted task alive past this method.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartFaultedTaskAndDrop(string marker)
    {
        _ = Task.Run(() => throw new HookFault(marker));
    }

    /// <summary>Bounded GC/finalizer spin (ServerConnTraceabilityTests' proven technique): the faulted task reports through
    /// UnobservedTaskException only once it is garbage and finalized, so collect, drain finalizers, repeat until captured or the
    /// budget runs out — normally the first round.</summary>
    private static void SpinUntilCaptured(Func<bool> captured)
    {
        var budget = TimeSpan.FromSeconds(30); // #628: 15 s → 30 s — under a loaded run the finalizer can take longer to surface the dropped fault once; a passing run still exits on the first round
        var sw = Stopwatch.StartNew();
        while (!captured() && sw.Elapsed < budget)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }
}
