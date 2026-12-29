using System.Net;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan lan-direct #178, task 03: <c>direct=off</c> is the escape hatch and must be the OLD client — no
/// self-claim on the wire, no frame ever aimed at a candidate, the relay path carrying everything exactly as before.</summary>
public class LanDirectOffParityTests
{
    private static readonly Func<IReadOnlyList<string>> LoopbackOnLink = () => ["127.0.0.0/8"];

    /// <summary>A minimal IPv4 header (enough for MeshNode to read the destination) carrying a payload.</summary>
    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 15_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Direct_Off_Declares_Nothing_And_Dials_Nothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { Direct = false, LocalSubnetsProvider = LoopbackOnLink });
        await using var b = fx.Node(tunB);
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, a, b));

        // The wire claim: a raw joiner's directory snapshot must not even see a LanAddresses key for A…
        var (conn, reg, rej, _) = await ControlClient.RegisterAsync(fx, "parity-watcher", cts.Token);
        Assert.NotNull(reg);
        Assert.Null(reg!.Peers.First(p => p.NodeIdHex == a.NodeIdHex).LanAddresses); // absent, not empty — the register looks pre-feature
        conn.Dispose();

        // …and with candidates force-fed anyway (a peer running direct ON), A never dials: relay carries every frame.
        a.TestInjectLanCandidates(b.NodeIdHex, [$"127.0.0.1:{b.TestUdpPort}"]);
        var gotB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { gotB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        var relayBefore = a.UdpFramesSent;
        obsA.Write(FakeIpv4(b.OverlayIp!, "parity-1", src: a.OverlayIp));
        obsA.Write(FakeIpv4(b.OverlayIp!, "parity-2", src: a.OverlayIp));
        var arrived = await gotB.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
        await Task.Delay(300); // margin beat — let any stray direct attempt happen — there must be none

        Assert.Equal(0, a.DirectFramesSent); // zero frames toward any candidate — the pinned off-state contract
        Assert.True(a.UdpFramesSent > relayBefore); // relay-only: today's exact path
        Assert.NotNull(a.GetPeers().First(p => p.NodeIdHex == b.NodeIdHex)); // the session itself is alive (traffic arrived over the relay)
        Assert.DoesNotContain("direct tx=", a.FormatStatsHeartbeat(tcp: false)); // off: the heartbeat has no direct part at all
        _ = arrived;
    }
}
