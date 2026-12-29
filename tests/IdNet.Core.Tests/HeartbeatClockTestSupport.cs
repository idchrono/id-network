using System.Collections.Concurrent;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Spec #617: the shared harness of the (split) heartbeat-clock suite — the stepped wall clock and the
/// link-survives-step scenario the backward/forward step classes ride. Split out so each scenario class keeps its
/// own xUnit collection and the suite's wall clock is no longer one serial chain.</summary>
internal static class HeartbeatClockTestSupport
{
    /// <summary>Registers a node with a 500 ms heartbeat against a 10 s presence reaper, steps its wall clock by
    /// <paramref name="step"/> right after a heartbeat round trip (so the deadline in force was armed on the old wall
    /// time), optionally has another member join, and WATCHES two presence-timeout windows with the link up: the link
    /// must never drop and the server must keep the member. The settle fails fast the moment the link drops, and the
    /// wide windows keep a runner-load ping stall inside the reaper's tolerance (spec #385) while a real defect that
    /// stops pings still evicts inside the window (spec #318).</summary>
    internal static async Task AssertLinkSurvivesStep(TimeSpan step, bool memberJoinsAfterStep)
    {
        var ping = TimeSpan.FromMilliseconds(500); // Options.PingInterval test knob — production cadence is 15 s
        // Issue #628: 30 s (was 10 s) — the node pings on its OWN (real) clock, and a loaded run's thread-pool
        // contention can starve a ping past the presence window, which reaps the member for real (monotonic
        // silence), drops the link and breaks the settle. 30 s keeps both defect catches: a wall-clock reaper's
        // ~timeout/3 sweep (~10 s) still evicts within the first sweep after the step, and a defect that stops
        // pings still evicts (30 s of silence) inside the observed window — only a runner stalled >30 s slips
        // through, and that is the environment, not the product.
        var presenceTimeout = TimeSpan.FromSeconds(30); // production reaper: 45 s — 30 s stays a meaningful detector
        await using var fx = MeshServerFixture.Create(presenceTimeout: presenceTimeout);
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with { PingInterval = ping });
        var clock = new SteppedWallClock();
        node.Clock = clock; // the seam is read by the supervisor, so it is set before StartAsync

        var linkLost = new ConcurrentQueue<string>();
        node.LinkLost += e => linkLost.Enqueue($"{e.Reason}: {e.Detail}");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150)); // the settle window alone is 2×30 s + the load floor; a loaded start and the joiner registration must fit inside it
        await node.StartAsync(cts.Token);
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == node.NodeIdHex);

        // Step just after a pong was handled: the next tick is a full interval away and was armed before the step.
        var firstSample = await NextHeartbeatSampleAsync(node, null, cts.Token);
        await NextHeartbeatSampleAsync(node, firstSample, cts.Token);
        clock.Step(step);
        RawControlConn? joiner = null;
        if (memberJoinsAfterStep)
        {
            (joiner, _, _, _) = await ControlClient.RegisterAsync(fx, "joiner", cts.Token); // its PeerJoined reaches the node within the interval
        }

        using (joiner)
        {
            // Two presence-timeout windows observed as an outcome (the link never drops) instead of a fixed
            // watch-then-check delay: a real regression still evicts inside the window, and the drop fails the
            // settle at once rather than after the window.
            await Wait.SettleAsync(TimingBudget.Reaper(2, presenceTimeout), () => linkLost.IsEmpty, cts.Token);
        }

        Assert.True(linkLost.IsEmpty, $"wall-clock step {step} dropped the control link: {string.Join("; ", linkLost)}");
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == node.NodeIdHex);
    }

    /// <summary>Waits until the node records a heartbeat RTT sample newer than <paramref name="previous"/> — i.e. the
    /// supervisor just handled a pong — and returns its stamp.</summary>
    private static async Task<DateTime?> NextHeartbeatSampleAsync(MeshNode node, DateTime? previous, CancellationToken ct)
    {
        await Wait.UntilAsync(() => node.ControlRtt?.AtUtc is { } at && at != previous, TimingBudget.Beat(3000), ct); // two heartbeat rounds at the 500 ms test cadence — the test cts bounds it either way
        return node.ControlRtt!.AtUtc;
    }

    /// <summary>The system clock with a settable wall-clock offset: <see cref="TimeProvider.GetUtcNow"/> jumps by
    /// <see cref="Step"/>, the monotonic <see cref="TimeProvider.GetTimestamp"/> (and timers) pass straight through
    /// to the real clock — what an NTP correction or a manual clock change does to a running process.</summary>
    internal sealed class SteppedWallClock : TimeProvider
    {
        private long _offsetTicks;

        public void Step(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow().AddTicks(Interlocked.Read(ref _offsetTicks));
    }

    /// <summary>The repository root: the first ancestor of the test binary holding <c>IdNet.slnx</c>.</summary>
    internal static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IdNet.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
