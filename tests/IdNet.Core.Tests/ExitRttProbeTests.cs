using System.Net;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Active exit-node RTT probing (plan #190): the node echoes one ICMP request per interval to the effective
/// exit peer through the ordinary data path, the remote host's kernel answers, and the answer is folded into the
/// <see cref="MeshNode.ExitRtt"/> ring and swallowed — never leaked to the host's stack. Nothing measurable (no gateway,
/// exit role, no full tunnel) probes nothing; switching the effective exit retargets (and restarts) the ring.</summary>
public sealed class ExitRttProbeTests
{
    private static readonly TimeSpan Probe = TimeSpan.FromMilliseconds(200); // test knob — production cadence is 5 s

    /// <summary>Full round trip on the relay-only mesh: the request reaches the gateway's "kernel" as an echo from the
    /// client's own overlay IP, the kernel answer becomes a plausible sample ring naming that gateway, and the client's
    /// stack never sees the reply.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Exit_Rtt_Accumulates_Samples_And_The_Reply_Never_Reaches_The_Host()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var (tunGw, gwKernel) = LoopbackTun.CreatePair();
        await using var gw = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });
        await gw.StartAsync(cts.Token);

        // The fake exit host: answers exactly the probes (recording their source), forwards nothing else.
        var probeRequests = 0;
        IPAddress? probedSrc = null;
        _ = gwKernel.RunAsync((pkt, len, _) =>
        {
            var p = pkt.AsSpan(0, len);
            if (IcmpProbe.IsPeerEchoRequest(p))
            {
                probeRequests++;
                probedSrc = new IPAddress(p.Slice(12, 4));
                gwKernel.Write(IcmpProbe.BuildPeerKernelReply(gw.OverlayIp!, probedSrc));
            }

            return ValueTask.CompletedTask;
        }, cts.Token);

        var (tunC, cKernel) = LoopbackTun.CreatePair();
        var replyLeakedToHost = false;
        _ = cKernel.RunAsync((pkt, len, _) =>
        {
            if (IcmpProbe.IsPeerEchoReply(pkt.AsSpan(0, len)))
            {
                replyLeakedToHost = true; // the host's stack must never see our probe answer
            }

            return ValueTask.CompletedTask;
        }, cts.Token);

        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true, ExitPingInterval = Probe });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), 10_000);
        Assert.Equal(gw.NodeIdHex, client.ActiveGatewayNodeId);

        // Issue #628: 25 s (27 s ceiling, was 15/17 s) — the probe→kernel-answer→ring-fold chain rides the runner's
        // thread pool end to end at the 200 ms cadence, and a storm-stalled chain held the second sample past the old
        // ceiling (observed); the budget only bounds how long a real defect takes to surface — no samples, no avg.
        await WaitUntilAsync(() => client.ExitRtt is { AvgMs: not null, JitterMs: not null }, 25_000); // avg/jitter exist only past 2 samples

        var rtt = client.ExitRtt!;
        Assert.Equal(gw.NodeIdHex, rtt.NodeIdHex);
        Assert.True(rtt.LastMs > 0);
        Assert.True(rtt.LastMs < Probe.TotalMilliseconds); // a pong follows its ping within one cadence on a live link
        Assert.NotNull(rtt.AtUtc);
        Assert.True(rtt.AtUtc > DateTime.UtcNow - TimeSpan.FromSeconds(5));

        Assert.True(probeRequests >= 2);
        Assert.Equal(client.OverlayIp, probedSrc); // probes carry our OWN source — so the remote kernel answers back to us
        Assert.False(replyLeakedToHost);
    }

    /// <summary>#347: the effective gateway is frozen per session — each session's ring claims its own node, and the
    /// reconnect that carries a changed target starts a FRESH ring: avg/jitter restarting proves the old samples died
    /// with the old session, and the old node never reappears in the new snapshot.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Exit_Rtt_Retargets_When_The_Effective_Gateway_Changes() // meaningfulness: asserts via WaitUntilAsync/Wait.SettleAsync outcome waits (each throws when its ceiling passes with the condition unmet)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var fx = MeshServerFixture.Create();

        var gw1 = await StartAnsweringGatewayAsync(fx, cts.Token);
        var gw2 = await StartAnsweringGatewayAsync(fx, cts.Token);

        // The first session freezes on gw1: its ring fills and the snapshot claims gw1…
        var (tunC, _) = LoopbackTun.CreatePair();
        await using (var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            ExitPingInterval = Probe,
            PreferredGatewayNodeId = gw1.NodeIdHex,
        }))
        {
            await client.StartAsync(cts.Token);
            await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, 10_000);
            await WaitUntilAsync(() => client.ExitRtt is { AvgMs: not null, NodeIdHex: not null } r && r.NodeIdHex == gw1.NodeIdHex, 15_000);
        } // …the session ends — #347 moves the target across the reconnect, not inside a session

        // The next session freezes on gw2: wait for ≥2 samples of the NEW node (avg only exists inside one fresh ring)…
        var (tunC2, _) = LoopbackTun.CreatePair();
        await using var client2 = fx.Node(tunC2, with: o => o with
        {
            FullTunnel = true,
            ExitPingInterval = Probe,
            PreferredGatewayNodeId = gw2.NodeIdHex,
        });
        await client2.StartAsync(cts.Token);
        await WaitUntilAsync(() => client2.GetPeers().Count(p => p.Gateway) == 2, 10_000);
        await WaitUntilAsync(() => client2.ExitRtt is { AvgMs: not null } r2 && r2.NodeIdHex == gw2.NodeIdHex, 15_000);

        // …then watch: while the new exit answers, the old node never reappears in the snapshot — a settle over the
        // 2 s window fails at once if the old node does reappear.
        await Wait.SettleAsync(TimingBudget.Beat(100), () => gw1.NodeIdHex != client2.ExitRtt?.NodeIdHex, cts.Token);
    }

    /// <summary>No advertised gateway → no probes, and the snapshot is null: nothing may be measured or claimed.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Exit_Rtt_Is_Null_Without_A_Gateway()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var (tunC, _) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true, ExitPingInterval = Probe });
        await client.StartAsync(cts.Token);

        await Task.Delay(Probe * 5);
        Assert.Null(client.ExitRtt);
    }

    /// <summary>The silent roles: an exit-role node (advertising, even with a full tunnel set) and a non-tunnel client
    /// both sit on the mesh next to an answering gateway and never send it a probe — and report no RTT.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Role_And_Non_Tunnel_Nodes_Do_Not_Probe()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var probeRequests = 0;
        await using var gw = await StartAnsweringGatewayAsync(fx, cts.Token, count: () => Interlocked.Increment(ref probeRequests));

        var (tunRole, _) = LoopbackTun.CreatePair();
        await using var role = fx.Node(tunRole, with: o => o with { AdvertiseGateway = true, FullTunnel = true, ExitPingInterval = Probe });
        await role.StartAsync(cts.Token);

        var (tunC, _) = LoopbackTun.CreatePair();
        await using var plain = fx.Node(tunC, with: o => o with { ExitPingInterval = Probe }); // FullTunnel stays false
        await plain.StartAsync(cts.Token);

        await WaitUntilAsync(() => role.GetPeers().Any(p => p.Gateway) && plain.GetPeers().Any(p => p.Gateway), 10_000);
        await Task.Delay(Probe * 5);

        Assert.Equal(0, probeRequests);
        Assert.Null(role.ExitRtt);
        Assert.Null(plain.ExitRtt);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------

    /// <summary>A gateway node whose "host kernel" answers exit probes, so a probing peer would receive real samples.
    /// <paramref name="count"/> (optional) tallies every probe request that arrives.</summary>
    private static async Task<MeshNode> StartAnsweringGatewayAsync(MeshServerFixture fx, CancellationToken ct, Action? count = null)
    {
        var (tunGw, gwKernel) = LoopbackTun.CreatePair();
        var gw = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });
        await gw.StartAsync(ct);
        _ = gwKernel.RunAsync((pkt, len, _) =>
        {
            var p = pkt.AsSpan(0, len);
            if (IcmpProbe.IsPeerEchoRequest(p))
            {
                count?.Invoke();
                gwKernel.Write(IcmpProbe.BuildPeerKernelReply(gw.OverlayIp!, new IPAddress(p.Slice(12, 4))));
            }

            return ValueTask.CompletedTask;
        }, ct);
        return gw;
    }

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));
}
