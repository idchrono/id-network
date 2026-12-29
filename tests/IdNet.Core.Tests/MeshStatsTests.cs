using System.Collections.Generic;
using System.Net;
using IdNet.Core.Coordination;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using System.Net.Sockets;
using Xunit;

namespace IdNet.Tests;

/// <summary>MeshNode's statistics surface over a real two-node mesh (the IntegrationTests fixture): TUN-boundary
/// traffic counters in both directions, locally-observed loss by reason, and the control-link drop/restore events
/// (driven through the server-side eviction -> EOF -> auto-reconnect path).</summary>
public class MeshStatsTests
{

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

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Tun_Counters_Track_Traffic_In_Both_Directions()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB);

        var got = new List<byte[]>();
        var gate = new object();
        _ = obsB.RunAsync((pkt, len, _) => { lock (gate) { got.Add(pkt[..len]); } return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => fx.RelayReady(a, b), 8_000);

        // three packets, 10/20/30 payload bytes -> 30/40/50 IP bytes each
        obsA.Write(FakeIpv4(b.OverlayIp!, "0123456789", src: a.OverlayIp));
        obsA.Write(FakeIpv4(b.OverlayIp!, "01234567890123456789", src: a.OverlayIp));
        obsA.Write(FakeIpv4(b.OverlayIp!, "012345678901234567890123456789", src: a.OverlayIp));
        await WaitUntilAsync(() => { lock (gate) { return got.Count >= 3; } }, 8_000);

        var ta = a.GetTrafficStats();
        Assert.Equal(3, ta.TunTxPackets);
        Assert.Equal(120, ta.TunTxBytes); // 30 + 40 + 50 — IP bytes at the TUN boundary
        Assert.True(ta.UdpTxBytes > ta.TunTxBytes); // wire bytes carry the envelope + AEAD overhead on top

        var tb = b.GetTrafficStats();
        Assert.Equal(3, tb.TunRxPackets);
        Assert.Equal(120, tb.TunRxBytes);
        Assert.Equal(0, tb.TunTxPackets); // B replies nothing — the counters are directional
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dropped_Packets_Are_Counted_By_Reason()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA); // split mode
        await using var b = fx.Node(tunB, with: o => o with { FullTunnel = true }); // full tunnel, no exit in the mesh
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        // A (split): an overlay IP nobody holds -> noPeer; a foreign IP is not tunneled in split mode -> unroutable.
        obsA.Write(FakeIpv4(IPAddress.Parse("100.64.99.99"), "x", src: a.OverlayIp));
        obsA.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "x", src: a.OverlayIp));
        // B (full tunnel, no exit node advertised): a foreign IP has no exit -> noExit.
        obsB.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "x", src: b.OverlayIp));

        await WaitUntilAsync(
            () => a.GetTrafficStats().DropNoPeer >= 1 && a.GetTrafficStats().DropUnroutable >= 1
                && b.GetTrafficStats().DropNoExit >= 1, 5_000);

        Assert.Equal(1, a.GetTrafficStats().DropNoPeer);
        Assert.Equal(1, a.GetTrafficStats().DropUnroutable);
        Assert.Equal(1, b.GetTrafficStats().DropNoExit);
    }

    /// <summary>Plan log-levels-serilog (task 08): drops are counted, never logged per packet — a burst toward a vanished overlay IP
    /// and toward the internet with no exit node leaves no diag line naming the destination, and the minute `stats:` heartbeat
    /// carries the drop counters instead.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Drop_Burst_Logs_No_Per_Packet_Line_And_Shows_In_The_Stats_Heartbeat()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        var diagA = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var diagB = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { Diag = diagA.Enqueue }); // split mode
        await using var b = fx.Node(tunB, with: o => o with { FullTunnel = true, Diag = diagB.Enqueue }); // full tunnel, no exit in the mesh
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        const int Burst = 50;
        for (var i = 0; i < Burst; i++)
        {
            obsA.Write(FakeIpv4(IPAddress.Parse("100.64.99.99"), "x", src: a.OverlayIp)); // no such peer
            obsB.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "x", src: b.OverlayIp)); // no exit node
        }

        await WaitUntilAsync(() => a.GetTrafficStats().DropNoPeer >= Burst && b.GetTrafficStats().DropNoExit >= Burst, 5_000);

        Assert.Equal(Burst, a.GetTrafficStats().DropNoPeer);
        Assert.Equal(Burst, b.GetTrafficStats().DropNoExit);
        Assert.DoesNotContain(diagA, l => l.Contains("100.64.99.99") || l.StartsWith("tun: drop", StringComparison.Ordinal));
        Assert.DoesNotContain(diagB, l => l.Contains("8.8.8.8") || l.StartsWith("tun: drop", StringComparison.Ordinal));

        var statsA = a.FormatStatsHeartbeat(tcp: false);
        Assert.StartsWith("stats: udp tx=", statsA);
        Assert.Contains($"drops no-peer={Burst} no-exit=0 auth-failed=0 spoofed=0 data-link=0", statsA);
        Assert.Contains($"no-exit={Burst}", b.FormatStatsHeartbeat(tcp: false));
        Assert.Contains(", link tx=", a.FormatStatsHeartbeat(tcp: true)); // the tcp transport adds the data-link part; drops stay in one place
    }

    /// <summary>Regression: an empty-Data keepalive probe must not be answered with another probe. An echo is itself
    /// a probe, so two answering nodes bounced empty frames at line rate forever (megabytes per second on a perfectly
    /// idle mesh). Liveness is maintained by each node's own sweep probing on its own cadence instead.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Idle_Peers_Do_Not_Echo_Keepalive_Probes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90)); // #628: the three outcome waits below carry 22–37 s ceilings — a loaded run must be able to spend them without the ceiling cancelling the collection
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { KeepaliveInterval = TimeSpan.FromMilliseconds(100) });
        await using var b = fx.Node(tunB, with: o => o with { KeepaliveInterval = TimeSpan.FromMilliseconds(100) });

        var got = new List<string>();
        var gate = new object();
        _ = obsB.RunAsync((pkt, len, _) => { lock (gate) { got.Add(System.Text.Encoding.UTF8.GetString(pkt[20..len])); } return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        // Issue #628: the three outcome waits below ride 20–35 s budgets (22–37 s ceilings) — under a full-suite
        // run's thread-pool contention a relay hand-off or a post-idle packet crossing can lag past the old 8 s
        // (10 s ceiling) once; the budgets only bound how long a real defect takes to surface, and the cts still caps.
        await WaitUntilAsync(() => fx.RelayReady(a, b), 20_000);

        // One real packet establishes the A->B session; afterwards the link sits idle and only sweeps run.
        obsA.Write(FakeIpv4(b.OverlayIp!, "idle", src: a.OverlayIp));
        await WaitUntilAsync(() => { lock (gate) { return got.Count >= 1; } }, 20_000);
        await Task.Delay(1_000, cts.Token); // let the sweeps start exchanging probes

        // Over the next half second A may only send its own ~5 sweep probes plus an occasional WhoAmI — a probe-echo
        // loop would push megabytes through the same window.
        var t0 = a.GetTrafficStats().UdpTxBytes;
        await Task.Delay(500, cts.Token);
        var sent = a.GetTrafficStats().UdpTxBytes - t0;
        Assert.True(sent < 100_000, $"A sent {sent} bytes in 500 ms on an idle link — the keepalive echo loop is back");

        // The session must still be live after the probing: a second packet crosses the mesh.
        obsA.Write(FakeIpv4(b.OverlayIp!, "still-alive", src: a.OverlayIp));
        // Issue #628: 20 s → 35 s — this third crossing lagged past the 22 s ceiling once under a full-suite storm
        // (observed: TimeoutException); the budget only bounds how long a real defect takes to surface.
        await WaitUntilAsync(() => { lock (gate) { return got.Contains("still-alive"); } }, 35_000);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Control_Link_Lost_And_Restored_Fire_Around_A_Server_Eviction()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var (tun, _) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tun);
        var lost = new List<ControlLinkLost>();
        var restored = new List<ControlLinkRestored>();
        var gate = new object();
        a.LinkLost += d => { lock (gate) { lost.Add(d); } };
        a.LinkRestored += d => { lock (gate) { restored.Add(d); } };

        await a.StartAsync(cts.Token);
        Assert.NotNull(a.OverlayIp); // registered — the link is up

        // The server closes our control connection (clean EOF); the supervisor must notice and reconnect.
        Assert.True(fx.Server.EvictMember(a.NodeIdHex));
        await WaitUntilAsync(() => { lock (gate) { return lost.Count >= 1 && restored.Count >= 1; } }, 20_000);

        lock (gate)
        {
            Assert.Single(lost);
            Assert.Equal("server-closed", lost[0].Reason);
            Assert.NotEmpty(lost[0].Detail);
            Assert.True(lost[0].LinkUptime > TimeSpan.Zero);
            Assert.Equal(1, lost[0].ReconnectAttempt);
            Assert.Single(restored);
            Assert.True(restored[0].At >= lost[0].At);
            Assert.True(restored[0].Downtime > TimeSpan.Zero);
        }
    }
}
