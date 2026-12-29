using System.Net;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan #177 task 07: the escape-refresh core and the network-change wiring. The route(8) / SCNetworkReachability
/// calls themselves are macOS-only — what is pinned here is every decision made before and after them: the converge
/// commands read off real <c>route -n get default</c> output (delete-then-add via the CURRENT physical gateway — never the
/// poisoned server-IP lookup), the leave-it-alone answers, the burst-debouncing of OS events, and the host wiring that
/// turns a burst into exactly one control re-dial.</summary>
public class MacEscapeRefreshTests
{
    // Real `route -n get default` shapes, indented exactly as route(8) prints them (the FM2 trim lesson: a leading-space match silently fails).
    private const string DefaultViaEn0 = "route to: default\ndestination: default\n         mask: default\n        gateway: 192.168.1.5\n      interface: en0\n";
    private const string DefaultViaUtun = "route to: default\ndestination: default\n         mask: default\n      interface: utun5\n";
    private const string DefaultNoIpv4Gateway = "route to: default\ndestination: default\n         mask: default\n        gateway: link#8\n      interface: en0\n"; // route(8) prints a scrape like this when the default has no IPv4 gateway to name

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Refresh_Converges_The_Escape_Onto_The_Current_Physical_Gateway_Delete_Then_Add()
    {
        var server = IPAddress.Parse("203.0.113.10");
        var cmds = MacNetConfig.RefreshEscapeCommands(DefaultViaEn0, server);

        Assert.Equal(
            [("route", "delete -host 203.0.113.10"), ("route", "add -host 203.0.113.10 192.168.1.5")],
            cmds); // delete BEFORE add: converge over any stale line, same idiom as AddDirectRoute
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Refresh_Leaves_The_Escape_Alone_When_The_Default_Route_Is_Not_A_Usable_Physical_Line()
    {
        var server = IPAddress.Parse("203.0.113.10");
        Assert.Empty(MacNetConfig.RefreshEscapeCommands(DefaultViaUtun, server)); // a utun answer would install the loop we are repairing
        Assert.Empty(MacNetConfig.RefreshEscapeCommands(DefaultNoIpv4Gateway, server)); // no IPv4 gateway to point at — the old line stays
        Assert.Empty(MacNetConfig.RefreshEscapeCommands("", server)); // no route fields at all
    }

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
