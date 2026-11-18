using System.Collections.Concurrent;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Plan #177 task 06: the escape-repair hook on the control supervisor — it runs immediately before EVERY control
/// re-dial (a desktop full tunnel must re-carve its server escape after a network handover or the dial rides its own tunnel
/// forever: FM2), never before the first dial (no routes exist yet there), and a repair that throws narrates only — the
/// attempt dials anyway.</summary>
public class MeshNodeReconnectTests
{
    [Fact]
    public async Task Repair_Hook_Fires_Once_Per_Redial_And_Never_Before_The_First_Dial()
    {
        await using var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair();
        var calls = 0;
        await using var node = fx.Node(tun, with: o => o with { OnBeforeControlReconnect = _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; } });
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkRestored += _ => restored.TrySetResult(true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await node.StartAsync(cts.Token); // the FIRST dial goes through ConnectAndRegisterAsync on the caller path —
        Assert.Equal(0, Volatile.Read(ref calls)); // the repair exists only for re-dials (#177 placement)

        node.ForceReconnect(); // scripted network change: supervisor re-dials, hook first
        await restored.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
        Assert.Equal(1, Volatile.Read(ref calls)); // exactly one repair for that one re-dial

        node.ForceReconnect();
        await ControlClient.WaitUntilAsync(() => Volatile.Read(ref calls) >= 2, cts.Token, 10_000);
        Assert.Equal(2, Volatile.Read(ref calls)); // per attempt — never hoisted out of the loop
    }

    [Fact]
    public async Task Throwing_Repair_Never_Aborts_The_Reconnect()
    {
        await using var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair();
        var calls = 0;
        await using var node = fx.Node(tun, with: o => o with
        {
            OnBeforeControlReconnect = _ =>
            {
                Interlocked.Increment(ref calls);
                throw new InvalidOperationException("repair exploded (scripted)");
            },
        });
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkRestored += _ => restored.TrySetResult(true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await node.StartAsync(cts.Token);
        node.ForceReconnect();

        await restored.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token); // the link came back THROUGH the throwing hook
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    /// <summary>Regression for #244: the link-loss paths raised <see cref="MeshNode.LinkLost"/> outside the protective try,
    /// so a throwing host handler killed the supervisor task — no more pings, no reconnect, the UI sticks at "Connected"
    /// while the server reaps the node (FM3 class). Now every host callback on those paths is a <c>SafeInvoke</c>: the throw
    /// costs one narrated line, the supervisor survives, reconnects, and heartbeats resume on the fresh link.</summary>
    [Fact]
    public async Task Throwing_LinkLost_Handler_Keeps_The_Supervisor_Alive()
    {
        var ping = TimeSpan.FromSeconds(1);
        await using var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with { PingInterval = ping });
        var lost = 0;
        node.LinkLost += _ => { Interlocked.Increment(ref lost); throw new InvalidOperationException("LinkLost handler exploded (scripted)"); };
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkRestored += _ => restored.TrySetResult(true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await node.StartAsync(cts.Token);

        node.ForceReconnect(); // the link-loss path: NoteLinkLost raises the throwing host handler right here

        await restored.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token); // pre-#244 the throw escaped the supervisor task and this never completed
        Assert.True(Volatile.Read(ref lost) >= 1); // the handler really ran — the test must not pass vacuously

        // Pings resume: the fresh link keeps producing heartbeat RTT samples (the client-web-ui-server-ping observation).
        var restoredAt = DateTime.UtcNow;
        await ControlClient.WaitUntilAsync(() => node.ControlRtt?.AtUtc > restoredAt, cts.Token, 15_000);
    }

    /// <summary>Regression for #244 at the restore site: the reconnect-success path raises <see cref="MeshNode.LinkRestored"/>
    /// with the new session already live, so pre-#244 a throwing handler escaped to the reconnect loop's catch — narrated as a
    /// bogus "reconnect attempt failed" and leaving the loss timestamp set for the next dial to restore again. Now the throw is
    /// swallowed in place by the same <c>SafeInvoke</c> contract: one narrated line, the timestamp cleared (each later
    /// link-loss→restore cycle restores exactly once), and the supervisor keeps pinging on the fresh link.</summary>
    [Fact]
    public async Task Throwing_LinkRestored_Handler_Is_Swallowed_At_The_Restore_Site()
    {
        var ping = TimeSpan.FromSeconds(1);
        await using var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair();
        var diag = new ConcurrentQueue<string>();
        await using var node = fx.Node(tun, with: o => o with { PingInterval = ping, Diag = m => diag.Enqueue(m) });
        var restored = 0;
        node.LinkRestored += _ => { Interlocked.Increment(ref restored); throw new InvalidOperationException("LinkRestored handler exploded (scripted)"); };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await node.StartAsync(cts.Token);

        node.ForceReconnect(); // the reconnect-success site: LinkRestored raises the throwing host handler right here
        await ControlClient.WaitUntilAsync(() => Volatile.Read(ref restored) >= 1, cts.Token, 15_000); // pre-#244 the throw flew into the reconnect catch and the loop mis-narrated a failed attempt

        await ControlClient.WaitUntilAsync(() => diag.Any(m => m.Contains("LinkRestored handler threw")), cts.Token, 15_000); // swallowed in place — the throw costs one narrated line…
        Assert.DoesNotContain(diag, m => m.Contains("failed — LinkRestored handler exploded")); // …and never the bogus "reconnect attempt failed" narration of the escaping throw

        var linkUpAt = DateTime.UtcNow; // the victory lap did not strand the loop: pings flow on the fresh link
        await ControlClient.WaitUntilAsync(() => node.ControlRtt?.AtUtc > linkUpAt, cts.Token, 15_000);

        node.ForceReconnect(); // _linkLostAtUtc was cleared in place — a second loss→restore cycle still restores exactly once…
        await ControlClient.WaitUntilAsync(() => Volatile.Read(ref restored) >= 2, cts.Token, 15_000);
        var secondSample = DateTime.UtcNow; // …and the supervisor is still pinging after it
        await ControlClient.WaitUntilAsync(() => node.ControlRtt?.AtUtc > secondSample, cts.Token, 15_000);
        Assert.Equal(2, Volatile.Read(ref restored)); // no stale loss timestamp left behind to double-raise a restore
    }
}
