using IdNet.Client.App;
using IdNet.Client.Platform;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan #177 task 07: the escape-refresh network-change wiring. The route(8) / SCNetworkReachability
/// calls themselves are macOS-only — what is pinned here is the burst-debouncing of OS events and the host wiring that
/// turns a burst into exactly one control re-dial. The converge-command decisions <see cref="IdNet.Core.Net.MacNetConfig"/>
/// makes around them (delete-then-add via the CURRENT physical gateway, the leave-it-alone answers) are Core-code tests
/// and live in IdNet.Core.Tests' <c>MacNetConfigRefreshEscapeTests</c> — spec #624's ownership-by-where-the-code-lives move.</summary>
public class MacEscapeRefreshTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Burst_Of_Network_Events_Fires_One_Notification_After_The_Quiet_Window()
    {
        var gates = new List<(CancellationToken Window, TaskCompletionSource<bool> Gate)>();
        var gateGate = new object();
        var fired = 0;
        using var debounce = new NetworkChangeDebounce(
            TimeSpan.FromSeconds(30), // real windows never elapse in this test — the scripted delays are the clock
            () => Interlocked.Increment(ref fired),
            (_, ct) =>
            {
                TaskCompletionSource<bool> gate;
                lock (gateGate)
                {
                    gates.Add((ct, gate = new(TaskCreationOptions.RunContinuationsAsynchronously)));
                }

                ct.Register(() => gate.TrySetCanceled());
                return gate.Task;
            });

        debounce.Trigger();
        debounce.Trigger();
        debounce.Trigger(); // a handover burst: three events while the window is still open

        await WaitUntilAsync(() => { lock (gateGate) { return gates.Count == 3; } }); // one window per trigger — every earlier one was cancelled by the next
        Assert.Equal(0, Volatile.Read(ref fired)); // nothing fired through superseded windows
        TaskCompletionSource<bool> survivor;
        lock (gateGate)
        {
            survivor = Assert.Single(gates, g => !g.Window.IsCancellationRequested).Gate; // only the LAST window is still open
            survivor.TrySetResult(true); // the burst goes quiet: that window now elapses
        }

        await WaitUntilAsync(() => Volatile.Read(ref fired) == 1);
        await Task.Delay(50);  // a documented margin beat
        Assert.Equal(1, Volatile.Read(ref fired)); // exactly one — the superseded windows stay silent forever
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disposed_Debounce_Swallows_Late_Events()
    {
        var fired = 0;
        var debounce = new NetworkChangeDebounce(TimeSpan.FromMilliseconds(20), () => Interlocked.Increment(ref fired));
        debounce.Dispose();
        debounce.Trigger();
        await Task.Delay(100);  // a documented margin beat
        Assert.Equal(0, Volatile.Read(ref fired)); // teardown: platform callbacks still arriving must stay inert
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Host_Wiring_Turns_An_Os_Event_Burst_Into_One_Control_Redial()
    {
        Action? publish = null;
        var redials = 0;
        using var wired = ClientHost.WireNetworkChanges(() => Interlocked.Increment(ref redials), pub => publish = pub);
        Assert.NotNull(publish); // the platform source was subscribed at wiring time

        publish();
        publish();
        publish(); // scripted reachability burst (a real handover emits several in one second)

        Assert.Equal(0, Volatile.Read(ref redials)); // still inside the quiet window — no re-dial per event
        await WaitUntilAsync(() => Volatile.Read(ref redials) == 1, 5_000); // the single debounced re-dial (the engine hook then re-carves the escape)
        await Task.Delay(200);  // a documented margin beat
        Assert.Equal(1, Volatile.Read(ref redials));
    }

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 1_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));
}
