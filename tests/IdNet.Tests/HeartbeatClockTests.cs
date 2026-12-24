using System.Collections.Concurrent;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Spec #318 (monotonic heartbeat clock): the control supervisor's ping deadline and dead-link check measure
/// elapsed time on a monotonic clock, so a system wall-clock step neither silences the heartbeat (backward step — the
/// server's presence reaper then evicts the node) nor fakes a <c>no-reply</c> reconnect (forward step). The node's
/// <see cref="MeshNode.Clock"/> seam lets a test step the wall clock (<see cref="TimeProvider.GetUtcNow"/>) while the
/// monotonic one (<see cref="TimeProvider.GetTimestamp"/>) keeps running for real. Spec #433 extends the same discipline
/// to the SERVER: <see cref="CoordinationServer"/>'s presence reaper, lease age and Online flag read elapsed time on a
/// <see cref="TimeProvider"/> seam too, so a server clock step can neither mass-evict a pinging fleet nor freeze the
/// reaper — the tests below step the SERVER's wall clock while a real node keeps pinging.</summary>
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

    /// <summary>Spec #433 (server side of #318): the presence reaper, the lease age and the management plane's Online
    /// flag all measure elapsed time on the server's <see cref="TimeProvider"/> seam. Step the SERVER's wall clock an
    /// hour forward — a wall-clock reaper would instantly see every member as an hour silent and evict the whole fleet
    /// — then an hour back (a wall-clock reaper would freeze: elapsed time goes negative). A real node pinging every
    /// 500 ms must stay in <see cref="CoordinationServer.SnapshotMembers"/> and Online through both steps.</summary>
    [Fact]
    public async Task Presence_Reaper_Ignores_Wall_Clock_Steps()
    {
        var clock = new SteppedWallClock();
        await using var fx = MeshServerFixture.Create(presenceTimeout: TimeSpan.FromSeconds(5), time: clock); // 5 s timeout → ~1.7 s sweep period: a wall-clock reaper evicts within the first sweep after the forward step
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with { PingInterval = TimeSpan.FromMilliseconds(500) }); // the node pings on ITS OWN (real) clock — the server's wall clock is what moves
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await node.StartAsync(cts.Token);
        var nodeIdHex = node.NodeIdHex;
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == nodeIdHex);

        clock.Step(TimeSpan.FromHours(1)); // forward: every LastSeenUtc now looks an hour old — the monotonic stamp does not move
        await Task.Delay(TimeSpan.FromSeconds(6), cts.Token); // several sweeps: comfortably past the first one a wall-clock reaper would act on
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == nodeIdHex);
        Assert.Contains(fx.Server.GetDevices(), d => d.NodeIdHex == nodeIdHex && d.Online); // the Online flag rides the same monotonic measurement — it cannot disagree with the reaper

        clock.Step(TimeSpan.FromHours(-1)); // backward: a wall-clock reaper's elapsed time goes negative and the sweep freezes
        await Task.Delay(TimeSpan.FromSeconds(4), cts.Token);
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == nodeIdHex);
        Assert.Contains(fx.Server.GetDevices(), d => d.NodeIdHex == nodeIdHex && d.Online);
    }

    /// <summary>Spec #433's other half: the monotonic reaper still evicts. A member that registers and then goes silent
    /// on an OPEN socket (the half-open NAT shape — only the reaper can catch it) is reaped on real elapsed time while
    /// the wall clock never moves: the seam measures elapsed time, it did not switch eviction off.</summary>
    [Fact]
    public async Task Presence_Reaper_Still_Evicts_A_Silent_Member()
    {
        var clock = new SteppedWallClock(); // never stepped: the wall stays put, the monotonic provider keeps running for real
        await using var fx = MeshServerFixture.Create(presenceTimeout: TimeSpan.FromSeconds(3), time: clock); // ~1 s sweep period
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (conn, reg, rej, kp) = await ControlClient.RegisterAsync(fx, "silent", cts.Token);
        using var silent = conn; // the socket stays open and sends nothing more — only the reaper can evict this member
        Assert.NotNull(reg);
        Assert.Null(rej);
        var nodeIdHex = Identity.Display(kp.Id);
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == nodeIdHex);

        await ControlClient.WaitUntilAsync(() => !fx.Server.SnapshotMembers().Any(m => m.NodeIdHex == nodeIdHex), cts.Token, 15_000); // reaped on monotonic elapsed time, wall clock untouched
        Assert.DoesNotContain(fx.Server.GetDevices(), d => d.NodeIdHex == nodeIdHex && d.Online);
    }

    /// <summary>Acceptance criterion (#433): <c>CoordinationServer.cs</c> never reads the wall clock directly — every
    /// elapsed-time decision (the presence reaper, the lease age, the Online flag) goes through the
    /// <see cref="TimeProvider"/> seam's <c>GetTimestamp()</c>/<c>GetElapsedTime()</c>, and wall values (the Tai64N
    /// sanity checks, the displayed LastSeenUtc) through its <c>GetUtcNow()</c>, so a later edit cannot quietly
    /// reintroduce a step-sensitive eviction.</summary>
    [Fact]
    public void CoordinationServer_Reads_No_Wall_Clock_Directly()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "IdNet.Core", "Coordination", "CoordinationServer.cs"));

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
