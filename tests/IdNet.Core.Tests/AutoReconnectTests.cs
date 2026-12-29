

using IdNet.Core.Mesh;
using IdNet.Core.Tun;
namespace IdNet.Tests;

/// <summary>Plan auto-reconnect (Core level): MeshNode exposes its TUN pump task so hosts can observe a NON-cancellation exit — the tunnel-died signal that drives re-establishment on both clients. A mid-session LoopbackTun dispose simulates the system tearing the device away (Android tunnel fd teardown / desktop interface reset).</summary>
public class AutoReconnectTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task TunPump_completes_when_the_tun_dies_mid_session_without_cancellation()
    {
        await using var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair(); // the node's device — disposing it mid-session is the death simulation
        await using var node = fx.Node(tun);

        Assert.Null(node.TunPump); // not started yet — StartAsync assigns it once registration completes
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await node.StartAsync(cts.Token); // registered against the in-process server, pump running
        Assert.NotNull(node.TunPump);

        tun.Dispose(); // the device goes away mid-session — no cancellation involved
        await ControlClient.WaitUntilAsync(() => node.TunPump!.IsCompleted, cts.Token, 5_000);

        Assert.False(cts.IsCancellationRequested); // death is NOT a shutdown: this non-cancellation exit is exactly what hosts arm re-establishment on
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DeferredTun_pump_survives_swap_but_exits_when_the_inner_device_dies()
    {
        await using var fx = MeshServerFixture.Create();
        var deferred = new DeferredTun("idnet"); // Android's chicken-and-egg stand-in: the real fd only exists after Establish()
        await using var node = fx.Node(deferred);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await node.StartAsync(cts.Token); // registered; the pump is parked waiting for the inner device to attach
        Assert.NotNull(node.TunPump);

        var (inner, _) = LoopbackTun.CreatePair();
        deferred.Attach(inner); // VpnService.Establish() equivalent: the real fd appears
        await Task.Delay(200);  // a documented margin beat
        Assert.False(node.TunPump.IsCompleted); // pump alive on the attached device

        var (inner2, _) = LoopbackTun.CreatePair();
        deferred.Swap(inner2); // DNS-rebuild hot-swap: must NOT kill the pump (generation bump → restart on the new inner)
        await Task.Delay(200);  // a documented margin beat
        Assert.False(node.TunPump.IsCompleted); // still alive after a swap — no false tunnel-death signal

        inner2.Dispose(); // now the device itself dies with no swap in flight → permanent exit = the death signal
        await ControlClient.WaitUntilAsync(() => node.TunPump!.IsCompleted, cts.Token, 5_000);
        Assert.False(cts.IsCancellationRequested);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reconnect_backoff_is_doubling_capped_at_30s_for_exactly_10_attempts()
    {
        Assert.Equal(10, MeshNode.MaxReconnectAttempts); // the bounded budget both clients share (plan auto-reconnect)
        var expected = new[] { 1d, 2, 4, 8, 16, 30, 30, 30, 30, 30 };
        for (int attempt = 1; attempt <= MeshNode.MaxReconnectAttempts; attempt++)
        {
            Assert.Equal(expected[attempt - 1], Math.Round(MeshNode.ReconnectBackoff(attempt).TotalSeconds));
        }
    }
}
