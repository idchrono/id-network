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
}
