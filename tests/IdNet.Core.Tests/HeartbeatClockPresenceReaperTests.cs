using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Spec #433 (server side of #318): the presence reaper, the lease age and the management plane's Online
/// flag all measure elapsed time on the server's <see cref="TimeProvider"/> seam. Split out of the former
/// HeartbeatClockTests so the reaper scenarios run in their own xUnit collection (spec #617 step 4).</summary>
public class HeartbeatClockPresenceReaperTests
{
    /// <summary>Step the SERVER's wall clock an hour forward — a wall-clock reaper would instantly see every member as
    /// an hour silent and evict the whole fleet — then an hour back (a wall-clock reaper would freeze: elapsed time goes
    /// negative). A real node pinging every 500 ms must stay in <see cref="CoordinationServer.SnapshotMembers"/> and
    /// Online through both steps: each phase is now a settle over one presence-timeout window (several sweeps of the
    /// ~timeout/3 reaper period), so a wall-clock reaper's eviction fails the settle at once instead of after a fixed
    /// delay, and the window is a ratio of the reaper interval the fixture was built with, not a literal.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Presence_Reaper_Ignores_Wall_Clock_Steps()
    {
        var clock = new HeartbeatClockTestSupport.SteppedWallClock();
        // Issue #628: 30 s (was 5 s) — the node pings on its OWN (real) clock, and a loaded run's thread-pool
        // contention can starve a ping past the presence window, which reaps the member for real (monotonic
        // silence) and breaks the settle. 30 s keeps the wall-clock reaper's defect catch (its ~timeout/3 sweep
        // evicts within the first sweep after a step — ~10 s, well inside the settle window) while giving a
        // loaded runner a 30 s stall tolerance; the 15 s first attempt still broke on a near-saturated host.
        var presenceTimeout = TimeSpan.FromSeconds(30);
        await using var fx = MeshServerFixture.Create(presenceTimeout: presenceTimeout, time: clock);
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with { PingInterval = TimeSpan.FromMilliseconds(500) }); // the node pings on ITS OWN (real) clock — the server's wall clock is what moves
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // two settle windows (30 s each + the load floor) plus a loaded start must fit
        await node.StartAsync(cts.Token);
        var nodeIdHex = node.NodeIdHex;
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == nodeIdHex);

        // Held = still a member AND still Online — the Online flag rides the same monotonic measurement, so it can
        // never disagree with the reaper across a step.
        bool Held() => fx.Server.SnapshotMembers().Any(m => m.NodeIdHex == nodeIdHex)
            && fx.Server.GetDevices().Any(d => d.NodeIdHex == nodeIdHex && d.Online);

        clock.Step(TimeSpan.FromHours(1)); // forward: every LastSeenUtc now looks an hour old — the monotonic stamp does not move
        await Wait.SettleAsync(TimingBudget.Reaper(1, presenceTimeout), Held, cts.Token); // several sweeps: comfortably past the first one a wall-clock reaper would act on
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == nodeIdHex);
        Assert.Contains(fx.Server.GetDevices(), d => d.NodeIdHex == nodeIdHex && d.Online);

        clock.Step(TimeSpan.FromHours(-1)); // backward: a wall-clock reaper's elapsed time goes negative and the sweep freezes
        await Wait.SettleAsync(TimingBudget.Reaper(1, presenceTimeout), Held, cts.Token);
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == nodeIdHex);
        Assert.Contains(fx.Server.GetDevices(), d => d.NodeIdHex == nodeIdHex && d.Online);
    }

    /// <summary>Spec #433's other half: the monotonic reaper still evicts. A member that registers and then goes silent
    /// on an OPEN socket (the half-open NAT shape — only the reaper can catch it) is reaped on real elapsed time while
    /// the wall clock never moves: the seam measures elapsed time, it did not switch eviction off.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Presence_Reaper_Still_Evicts_A_Silent_Member()
    {
        var clock = new HeartbeatClockTestSupport.SteppedWallClock(); // never stepped: the wall stays put, the monotonic provider keeps running for real
        var presenceTimeout = TimeSpan.FromSeconds(3); // ~1 s sweep period
        await using var fx = MeshServerFixture.Create(presenceTimeout: presenceTimeout, time: clock);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // #628: must outlast the 35 s eviction ceiling below
        var (conn, reg, rej, kp) = await ControlClient.RegisterAsync(fx, "silent", cts.Token);
        using var silent = conn; // the socket stays open and sends nothing more — only the reaper can evict this member
        Assert.NotNull(reg);
        Assert.Null(rej);
        var nodeIdHex = Identity.Display(kp.Id);
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == nodeIdHex);

        // Issue #628: 11 presence-timeout windows (35 s ceiling, was 5/17 s) — the server's reaper sweep rides the
        // runner's thread pool, and the storm's observed stall class (16–26 s) plus the eviction itself (one presence
        // window + a sweep) outlasted the old ceiling; the budget only bounds how long a real defect takes to surface —
        // the claim (the member IS reaped on monotonic elapsed time, wall clock untouched) is unchanged.
        await Wait.UntilAsync(() => !fx.Server.SnapshotMembers().Any(m => m.NodeIdHex == nodeIdHex), TimingBudget.Reaper(11, presenceTimeout), cts.Token); // reaped on monotonic elapsed time, wall clock untouched
        Assert.DoesNotContain(fx.Server.GetDevices(), d => d.NodeIdHex == nodeIdHex && d.Online);
    }
}
