using System.Net;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #318: data-plane session liveness over a real two-node mesh (the server relay fixture). A peer session
/// must survive a steady one-way flow (camera RTP, syslog, statsd) — the sender probes once it has heard nothing for ¾ of a
/// keepalive interval, whatever it sends — and two idle peers must keep exchanging keepalives on their own cadence.</summary>
public class MeshLivenessTests
{
    private static readonly TimeSpan Keepalive = TimeSpan.FromMilliseconds(300); // stale window = 3x = 900 ms

    /// <summary>A minimal IPv4 header (enough for MeshNode to read the destination) carrying a payload.</summary>
    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5 (no options)
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20);
        }
    }

    /// <summary>The age of <paramref name="node"/>'s last authenticated frame from <paramref name="peer"/> (GetPeers'
    /// LastSeenUtc is the peer's LastEncryptedRxUtc).</summary>
    private static TimeSpan RxAge(MeshNode node, MeshNode peer) =>
        DateTime.UtcNow - (node.GetPeers().Single(p => p.NodeIdHex == peer.NodeIdHex).LastSeenUtc ?? DateTime.MinValue);

    /// <summary>A streams to B at 20 packets/s for 5 s and B never writes: before the fix neither side probed (A's tx and
    /// B's rx each kept the session "active"), so A heard nothing for 3x the interval and tore the session down.</summary>
    [Fact]
    public async Task One_Way_Flow_Keeps_Its_Session()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { KeepaliveInterval = Keepalive });
        await using var b = fx.Node(tunB, with: o => o with { KeepaliveInterval = Keepalive });

        var got = new HashSet<string>();
        var gate = new object();
        _ = obsB.RunAsync((pkt, len, _) => { lock (gate) { got.Add(System.Text.Encoding.UTF8.GetString(pkt[20..len])); } return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => fx.RelayReady(a, b), 8_000);

        const int Packets = 100; // 20 packets/s for 5 s
        for (int i = 0; i < Packets; i++)
        {
            obsA.Write(FakeIpv4(b.OverlayIp!, $"flow-{i}", src: a.OverlayIp));
            await Task.Delay(50, cts.Token);
        }

        await WaitUntilAsync(() => { lock (gate) { return got.Count == Packets; } }, 8_000);
        Assert.Equal(0, a.GetTrafficStats().StaleSessions); // the sender's probes drew answers: the session never looked stale
    }

    /// <summary>Two idle peers with an established session: each side's sweep probes on rx silence and the other answers,
    /// so neither session goes stale and each side keeps hearing the other within 2x the interval.</summary>
    [Fact]
    public async Task Idle_Sessions_Keep_Exchanging_Keepalives()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { KeepaliveInterval = Keepalive });
        await using var b = fx.Node(tunB, with: o => o with { KeepaliveInterval = Keepalive });

        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((_, _, _) => { arrived.TrySetResult(); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => fx.RelayReady(a, b), 8_000);

        // One packet establishes the session; afterwards the link sits idle and only the sweeps run.
        obsA.Write(FakeIpv4(b.OverlayIp!, "establish", src: a.OverlayIp));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(8), cts.Token);
        await Task.Delay(Keepalive * 2, cts.Token); // let both sweeps start probing

        var maxA = TimeSpan.Zero;
        var maxB = TimeSpan.Zero;
        var until = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < until)
        {
            var ageA = RxAge(a, b);
            var ageB = RxAge(b, a);
            maxA = ageA > maxA ? ageA : maxA;
            maxB = ageB > maxB ? ageB : maxB;
            await Task.Delay(25, cts.Token);
        }

        Assert.Equal(0, a.GetTrafficStats().StaleSessions);
        Assert.Equal(0, b.GetTrafficStats().StaleSessions);
        Assert.True(maxA <= Keepalive * 2, $"A heard nothing from B for {maxA.TotalMilliseconds:F0} ms (limit {(Keepalive * 2).TotalMilliseconds:F0} ms)");
        Assert.True(maxB <= Keepalive * 2, $"B heard nothing from A for {maxB.TotalMilliseconds:F0} ms (limit {(Keepalive * 2).TotalMilliseconds:F0} ms)");
    }
}
