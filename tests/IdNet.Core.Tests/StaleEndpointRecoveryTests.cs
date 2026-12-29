using System.Net;
using IdNet.Core.Mesh;
using IdNet.Core.Tun; // LoopbackTun.CreatePair()
using Xunit;

namespace IdNet.Tests;

/// <summary>End-to-end regression for a peer restarting on a new UDP port on real MeshNodes: the data plane is relay-only,
/// so recovery rests on the server relay following the peer's fresh <c>ObservedUdp</c>. MeshConnectivityTests style: in-proc fixture, LoopbackTun pairs, bounded WaitUntilAsync only (no flaky sleeps).</summary>
public class StaleEndpointRecoveryTests
{

    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    /// <summary>Spec #617: rides the shared <see cref="Wait"/> helper — the magic-ms deadline becomes a
    /// <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat; a cancelled wait still reads as the
    /// <see cref="TimeoutException"/> this helper's callers have always seen.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 20_000)
    {
        try
        {
            await Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs), ct);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("condition not met in time");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Peer_Restart_On_New_Udp_Port_Resumes_Traffic_Via_Relay_Following_New_ObservedUdp()
    {
        // B restarts (full node recreation from the SAME minted config/keypair — new UDP socket ⇒ new ephemeral port) and A
        // recovers with no manual intervention: the server re-learns B's observed endpoint and relays A's frames to it.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, name: "restart-watcher");

        // B's identity is minted once and survives the restart — like a production client keeping its config across reboot.
        var (cfgB, kpB) = fx.Mint(name: "restarting-peer");
        MeshNode.Options BOpts() => new(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort), NetworkId: cfgB.Network, Name: cfgB.Name);

        var (tunB1, obsB1) = LoopbackTun.CreatePair();
        var b1 = new MeshNode(kpB, Convert.FromHexString(cfgB.ServerPubHex), tunB1, BOpts());

        var firstAtB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB1.RunAsync((pkt, len, _) => { firstAtB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b1.StartAsync(cts.Token);

        await WaitUntilAsync(() => fx.RelayReady(a, b1), cts.Token);

        // Traffic flows pre-restart through the server relay — sessions and directory entries on both sides are live.
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
            obsA, [FakeIpv4(b1.OverlayIp!, "pre-restart", src: a.OverlayIp)],
            () => firstAtB.Task.IsCompleted, TimeSpan.FromSeconds(20)));
        var pre = await firstAtB.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.Equal("pre-restart", System.Text.Encoding.UTF8.GetString(pre[20..]));

        // The relay target the server holds for B, learned from b1's WhoAmI probe — the one that goes stale when B restarts on a new port.
        var nodeId = b1.NodeIdHex;
        string? Observed() => fx.Server.SnapshotMembers().FirstOrDefault(m => m.NodeIdHex == nodeId)?.ObservedUdp; // "ip:port" as the server sees it, null until probed
        var oldObserved = Observed();
        Assert.NotNull(oldObserved);

        // Full node restart: dispose B entirely (control socket closes → server removes the member and A's PeerLeft handler
        // drops its whole peer record), then recreate a fresh MeshNode from the same minted config/keypair. New UDP socket ⇒ new ephemeral source port.
        await b1.DisposeAsync();
        await WaitUntilAsync(() => !a.GetPeers().Any(p => p.NodeIdHex == nodeId), cts.Token);

        var (tunB2, obsB2) = LoopbackTun.CreatePair();
        await using var b2 = new MeshNode(kpB, Convert.FromHexString(cfgB.ServerPubHex), tunB2, BOpts()); // same identity: the server admits it and re-assigns its overlay IP

        var recoveredAtB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB2.RunAsync((pkt, len, _) => { recoveredAtB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);
        await b2.StartAsync(cts.Token);

        // The server sees b2 on a genuinely new port: the relay's send target for B moved with the restart.
        await WaitUntilAsync(() => Observed() is not null && Observed() != oldObserved, cts.Token, 25_000);
        var fresh = Observed();
        Assert.NotEqual(oldObserved, fresh); // the recreated node's UDP socket really did get a different ephemeral source port (the restart premise)

        await WaitUntilAsync(() => fx.RelayReady(a, b2), cts.Token, 20_000);

        var relayedBefore = fx.Server.UdpRelayedCount;
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
            obsA, [FakeIpv4(b2.OverlayIp!, "post-restart", src: a.OverlayIp)],
            () => recoveredAtB.Task.IsCompleted, TimeSpan.FromSeconds(20)));
        var got = await recoveredAtB.Task;

        Assert.NotNull(got); // traffic flows again with zero manual intervention on A ...
        Assert.Equal("post-restart", System.Text.Encoding.UTF8.GetString(got![20..]));
        Assert.True(fx.Server.UdpRelayedCount > relayedBefore, "post-restart frames must have crossed the server relay"); // ... through the relay — the only data-plane path ...
        Assert.Equal(fresh, Observed()); // ... whose target for B is the fresh ObservedUdp: the only address b2's socket answers on
    }
}
