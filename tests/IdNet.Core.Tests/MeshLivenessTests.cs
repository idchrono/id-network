using System.Net;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #318: data-plane session liveness over a real two-node mesh (the server relay fixture). A peer session
/// must survive a steady one-way flow (camera RTP, syslog, statsd) — the sender probes once it has heard nothing for ¾ of a
/// keepalive interval, whatever it sends — and two idle peers must keep exchanging keepalives on their own cadence.
/// Spec #617 rebuilt both tests onto the shared <see cref="Wait"/> helper with <see cref="TimingBudget"/> budgets: the
/// idle test now waits on the session-never-stale OUTCOME across two production keepalive windows instead of
/// hand-rolling a 25 ms sampling loop against a tight 600 ms bound — the shape that flaked under load.</summary>
public class MeshLivenessTests
{
    // The one-way-flow test's session lives on this cadence; the product's stale window is 3x it. 9 s is wide enough that
    // CI contention (host-adaptive cap, thread-pool starvation) cannot slip a keepalive exchange past it — the old
    // 300 ms / 900 ms window flaked under cap contention (a stale recorded mid-window broke the settle). It also has to
    // STAY small: that test's defect (no probe → the sender tears the session after 3x the interval of heard silence)
    // must manifest inside the test's own send-then-wait lifetime, which a wider cadence would outlive.
    private static readonly TimeSpan Keepalive = TimeSpan.FromSeconds(3);

    // Issue #628: the idle test's own cadence — its settle observes the never-stale OUTCOME across two PRODUCTION
    // keepalive windows (45 s with the load floor), so a stale recorded mid-window breaks it: a full-suite run's
    // starvation slipped a keepalive exchange past the shared 3 s knob's 9 s stale window once. 12 s gives the idle
    // session a 36 s stale window — still inside the 45 s settle, so a broken keepalive exchange still tears the
    // session (and breaks the settle) well within the observed window.
    private static readonly TimeSpan IdleKeepalive = TimeSpan.FromSeconds(12);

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

    /// <summary>A streams to B at 20 packets/s for 5 s and B never writes: before the fix neither side probed (A's tx and
    /// B's rx each kept the session "active"), so A heard nothing for 3x the interval and tore the session down.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
        await Wait.UntilAsync(() => fx.RelayReady(a, b), TimingBudget.Handshake(TimingBudget.HandshakeRetryWindow), cts.Token);

        const int Packets = 100; // 20 packets/s for 5 s
        for (int i = 0; i < Packets; i++)
        {
            obsA.Write(FakeIpv4(b.OverlayIp!, $"flow-{i}", src: a.OverlayIp));
            await Task.Delay(50, cts.Token); // the 20 packets/s send cadence the test IS — traffic shaping, not a budget
        }

        await Wait.UntilAsync(() => { lock (gate) { return got.Count == Packets; } }, TimingBudget.Beat(400), cts.Token);
        Assert.Equal(0, a.GetTrafficStats().StaleSessions); // the sender's probes drew answers: the session never looked stale
    }

    /// <summary>Two idle peers with an established session: each side's sweep probes on rx silence and the other answers,
    /// so neither session goes stale. The wait is the outcome — both stale-session counters stay at zero across two
    /// PRODUCTION keepalive windows (the product cadence the budget is a ratio of, not the test's 3 s knob): the
    /// settle fails at once if either side's session ever goes stale, and a session that survives the windows has by
    /// definition kept exchanging keepalives on its own cadence.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Idle_Sessions_Keep_Exchanging_Keepalives() // meaningfulness: asserts via outcome waits — arrived.Task.WaitAsync and Wait.SettleAsync throw when the keepalive exchange does not land
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { KeepaliveInterval = IdleKeepalive });
        await using var b = fx.Node(tunB, with: o => o with { KeepaliveInterval = IdleKeepalive });

        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((_, _, _) => { arrived.TrySetResult(); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await Wait.UntilAsync(() => fx.RelayReady(a, b), TimingBudget.Handshake(TimingBudget.HandshakeRetryWindow), cts.Token);

        // One packet establishes the session; afterwards the link sits idle and only the sweeps run.
        obsA.Write(FakeIpv4(b.OverlayIp!, "establish", src: a.OverlayIp));
        await arrived.Task.WaitAsync(TimingBudget.FirstFrame().Ceiling, cts.Token);

        await Wait.SettleAsync(TimingBudget.KeepaliveWindows(2),
            () => a.GetTrafficStats().StaleSessions == 0 && b.GetTrafficStats().StaleSessions == 0, cts.Token);
    }
}
