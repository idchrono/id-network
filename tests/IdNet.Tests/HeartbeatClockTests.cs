using System.Collections.Concurrent;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Spec #318 (monotonic heartbeat clock): the control supervisor's ping deadline and dead-link check measure
/// elapsed time on a monotonic clock, so a system wall-clock step neither silences the heartbeat (backward step — the
/// server's presence reaper then evicts the node) nor fakes a <c>no-reply</c> reconnect (forward step). The node's
/// <see cref="MeshNode.Clock"/> seam lets a test step the wall clock (<see cref="TimeProvider.GetUtcNow"/>) while the
/// monotonic one (<see cref="TimeProvider.GetTimestamp"/>) keeps running for real.</summary>
public class HeartbeatClockTests
{
    /// <summary>A backward step moves "now" an hour before the deadline the supervisor armed. The deadline is re-read
    /// whenever an inbound frame wakes the read loop, so the step bites when a directory frame (here a member joining)
    /// arrives before the next tick: a wall-clock deadline then waits an hour, the 10 s reaper evicts the node and the
    /// link drops as <c>server-closed</c>.</summary>
    [Fact]
    public Task Backward_Wall_Clock_Step_Does_Not_Stop_The_Heartbeat() => AssertLinkSurvivesStep(TimeSpan.FromHours(-1), memberJoinsAfterStep: true);

    /// <summary>A forward step makes the last control reply look an hour old: the dead-link check of the first heartbeat
    /// after the step, read on the wall clock, fakes a <c>no-reply</c> reconnect. No inbound frame may land between the
    /// step and that heartbeat — its activity stamp would be taken on the stepped clock and hide the defect.</summary>
    [Fact]
    public Task Forward_Wall_Clock_Step_Does_Not_Fake_A_Dead_Link() => AssertLinkSurvivesStep(TimeSpan.FromHours(1), memberJoinsAfterStep: false);

    /// <summary>Registers a node with a 500 ms heartbeat against a 10 s presence reaper, steps its wall clock by
    /// <paramref name="step"/> right after a heartbeat round trip (so the deadline in force was armed on the old wall
    /// time), optionally has another member join, and watches 20 s (two reap windows, comfortably past the reaper
    /// timeout): the link must never drop and the server must keep the member. The wide margins keep a runner-load ping
    /// stall inside the reaper's tolerance (spec #385) while a real defect that stops pings still evicts within the
    /// window.</summary>
    private static async Task AssertLinkSurvivesStep(TimeSpan step, bool memberJoinsAfterStep)
    {
        var ping = TimeSpan.FromMilliseconds(500); // Options.PingInterval test knob — production cadence is 15 s
        await using var fx = MeshServerFixture.Create(presenceTimeout: TimeSpan.FromSeconds(10)); // production reaper: 45 s — 10 s stays a fast, meaningful detector
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with { PingInterval = ping });
        var clock = new SteppedWallClock();
        node.Clock = clock; // the seam is read by the supervisor, so it is set before StartAsync

        var linkLost = new ConcurrentQueue<string>();
        node.LinkLost += e => linkLost.Enqueue($"{e.Reason}: {e.Detail}");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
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
            await Task.Delay(TimeSpan.FromSeconds(20), cts.Token); // exceeds the 10 s reaper timeout, so a real regression still evicts inside the window
        }

        Assert.True(linkLost.IsEmpty, $"wall-clock step {step} dropped the control link: {string.Join("; ", linkLost)}");
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == node.NodeIdHex);
    }

    /// <summary>Waits until the node records a heartbeat RTT sample newer than <paramref name="previous"/> — i.e. the
    /// supervisor just handled a pong — and returns its stamp.</summary>
    private static async Task<DateTime?> NextHeartbeatSampleAsync(MeshNode node, DateTime? previous, CancellationToken ct)
    {
        while (node.ControlRtt?.AtUtc is not { } at || at == previous)
        {
            await Task.Delay(5, ct);
        }

        return node.ControlRtt!.AtUtc;
    }

    /// <summary>Acceptance criterion: <c>ControlPlaneLink.cs</c> never reads the wall clock directly — wall time goes
    /// through the <see cref="TimeProvider"/> seam's <c>GetUtcNow()</c> and elapsed time through
    /// <c>GetTimestamp()</c>/<c>GetElapsedTime()</c>, so a later edit cannot quietly reintroduce a step-sensitive deadline.</summary>
    [Fact]
    public void ControlPlaneLink_Reads_No_Wall_Clock_Directly()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "IdNet.Core", "Mesh", "ControlPlaneLink.cs"));

        Assert.DoesNotContain("DateTime.UtcNow", source);
        Assert.Contains("GetTimestamp()", source);
        Assert.Contains("GetElapsedTime(", source);
    }

    /// <summary>The repository root: the first ancestor of the test binary holding <c>IdNet.slnx</c>.</summary>
    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IdNet.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    /// <summary>The system clock with a settable wall-clock offset: <see cref="GetUtcNow"/> jumps by <see cref="Step"/>,
    /// the monotonic <see cref="TimeProvider.GetTimestamp"/> (and timers) pass straight through to the real clock — what
    /// an NTP correction or a manual clock change does to a running process.</summary>
    private sealed class SteppedWallClock : TimeProvider
    {
        private long _offsetTicks;

        public void Step(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow().AddTicks(Interlocked.Read(ref _offsetTicks));
    }
}
