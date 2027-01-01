using System.Collections.Concurrent;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Plan #177 task 06: the escape-repair hook on the control supervisor — it runs immediately before EVERY control
/// re-dial (a desktop full tunnel must re-carve its server escape after a network handover or the dial rides its own tunnel
/// forever: FM2), never before the first dial (no routes exist yet there), and a repair that throws narrates only — the
/// attempt dials anyway.</summary>
public class MeshNodeReconnectTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Repair_Hook_Fires_Once_Per_Redial_And_Never_Before_The_First_Dial()
    {
        await using var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair();
        var calls = 0;
        await using var node = fx.Node(tun, with: o => o with { OnBeforeControlReconnect = _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; } });
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkRestored += _ => restored.TrySetResult(true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await node.StartAsync(cts.Token); // the FIRST dial goes through ConnectAndRegisterAsync on the caller path —
        Assert.Equal(0, Volatile.Read(ref calls)); // the repair exists only for re-dials (#177 placement)

        node.ForceReconnect(); // scripted network change: supervisor re-dials, hook first
        await restored.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
        Assert.Equal(1, Volatile.Read(ref calls)); // exactly one repair for that one re-dial

        node.ForceReconnect();
        await ControlClient.WaitUntilAsync(() => Volatile.Read(ref calls) >= 2, cts.Token, 10_000);
        Assert.Equal(2, Volatile.Read(ref calls)); // per attempt — never hoisted out of the loop
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Throwing_Repair_Never_Aborts_The_Reconnect()
    {
        await using var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair();
        var calls = 0;
        await using var node = fx.Node(tun, with: o => o with
        {
            OnBeforeControlReconnect = _ =>
            {
                Interlocked.Increment(ref calls);
                throw new InvalidOperationException("repair exploded (scripted)");
            },
        });
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkRestored += _ => restored.TrySetResult(true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await node.StartAsync(cts.Token);
        node.ForceReconnect();

        await restored.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token); // the link came back THROUGH the throwing hook
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    /// <summary>Regression for #244: the link-loss paths raised <see cref="MeshNode.LinkLost"/> outside the protective try,
    /// so a throwing host handler killed the supervisor task — no more pings, no reconnect, the UI sticks at "Connected"
    /// while the server reaps the node (FM3 class). Now every host callback on those paths is a <c>SafeInvoke</c>: the throw
    /// costs one narrated line, the supervisor survives, reconnects, and heartbeats resume on the fresh link.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Throwing_LinkLost_Handler_Keeps_The_Supervisor_Alive()
    {
        var ping = TimeSpan.FromSeconds(1);
        await using var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with { PingInterval = ping });
        var lost = 0;
        node.LinkLost += _ => { Interlocked.Increment(ref lost); throw new InvalidOperationException("LinkLost handler exploded (scripted)"); };
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkRestored += _ => restored.TrySetResult(true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await node.StartAsync(cts.Token);

        node.ForceReconnect(); // the link-loss path: NoteLinkLost raises the throwing host handler right here

        await restored.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token); // pre-#244 the throw escaped the supervisor task and this never completed
        Assert.True(Volatile.Read(ref lost) >= 1); // the handler really ran — the test must not pass vacuously

        // Pings resume: the fresh link keeps producing heartbeat RTT samples (the client-web-ui-server-ping observation).
        var restoredAt = DateTime.UtcNow;
        await ControlClient.WaitUntilAsync(() => node.ControlRtt?.AtUtc > restoredAt, cts.Token, 15_000);
    }

    /// <summary>Regression for #244 at the restore site: the reconnect-success path raises <see cref="MeshNode.LinkRestored"/>
    /// with the new session already live, so pre-#244 a throwing handler escaped to the reconnect loop's catch — narrated as a
    /// bogus "reconnect attempt failed" and leaving the loss timestamp set for the next dial to restore again. Now the throw is
    /// swallowed in place by the same <c>SafeInvoke</c> contract: one narrated line, the timestamp cleared (each later
    /// link-loss→restore cycle restores exactly once), and the supervisor keeps pinging on the fresh link.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Throwing_LinkRestored_Handler_Is_Swallowed_At_The_Restore_Site()
    {
        var ping = TimeSpan.FromSeconds(1);
        await using var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair();
        var diag = new ConcurrentQueue<string>();
        await using var node = fx.Node(tun, with: o => o with { PingInterval = ping, Diag = m => diag.Enqueue(m) });
        var restored = 0;
        node.LinkRestored += _ => { Interlocked.Increment(ref restored); throw new InvalidOperationException("LinkRestored handler exploded (scripted)"); };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150)); // #628: the five waits below each carry a 27 s ceiling — the cts must outlast their sum on a loaded run
        await node.StartAsync(cts.Token);

        node.ForceReconnect(); // the reconnect-success site: LinkRestored raises the throwing host handler right here
        // Issue #628: the five waits ride 25 s (27 s ceilings) — each is a reconnect/redial/ping chain riding the
        // runner's thread pool, and a full-suite run's contention stretched the last one (RTT after the second
        // restore) past the old 15 s (17 s) ceiling once; the budgets only bound how long a real defect takes to surface.
        await ControlClient.WaitUntilAsync(() => Volatile.Read(ref restored) >= 1, cts.Token, 25_000); // pre-#244 the throw flew into the reconnect catch and the loop mis-narrated a failed attempt

        await ControlClient.WaitUntilAsync(() => diag.Any(m => m.Contains("LinkRestored handler threw")), cts.Token, 25_000); // swallowed in place — the throw costs one narrated line…
        Assert.DoesNotContain(diag, m => m.Contains("failed — LinkRestored handler exploded")); // …and never the bogus "reconnect attempt failed" narration of the escaping throw

        var linkUpAt = DateTime.UtcNow; // the victory lap did not strand the loop: pings flow on the fresh link
        await ControlClient.WaitUntilAsync(() => node.ControlRtt?.AtUtc > linkUpAt, cts.Token, 25_000);

        node.ForceReconnect(); // _linkLostAtUtc was cleared in place — a second loss→restore cycle still restores exactly once…
        await ControlClient.WaitUntilAsync(() => Volatile.Read(ref restored) >= 2, cts.Token, 25_000);
        var secondSample = DateTime.UtcNow; // …and the supervisor is still pinging after it
        await ControlClient.WaitUntilAsync(() => node.ControlRtt?.AtUtc > secondSample, cts.Token, 25_000);
        Assert.Equal(2, Volatile.Read(ref restored)); // no stale loss timestamp left behind to double-raise a restore
    }

    /// <summary>Spec #318: a network change during an outage used to cost the rest of the backoff (up to 30 s) — the
    /// redial loop sat in an unwakeable delay and <see cref="MeshNode.ForceReconnect"/> only disposed a socket that a failed
    /// redial had already nulled. Now the call wakes the backoff: with the supervisor parked in a 4 s wait after two refused
    /// redials, a forced reconnect against a healthy server restores the link at once.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ForceReconnect_Interrupts_The_Backoff() // meaningfulness: asserts via outcome wait — restored.Task.WaitAsync throws if ForceReconnect does not interrupt the backoff
    {
        await using var fx = MeshServerFixture.Create();
        using var gate = AcceptGate.Install(fx);
        var (tun, _) = LoopbackTun.CreatePair();
        var diag = new ConcurrentQueue<string>();
        await using var node = fx.Node(tun, with: o => o with { Diag = m => diag.Enqueue(m) });
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkRestored += _ => restored.TrySetResult(true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90)); // #628: the park wait below carries a 55 s ceiling — the cts must outlast it plus the 1.5 s wake
        await node.StartAsync(cts.Token);

        await ParkInBackoffAsync(node, gate, diag, cts.Token); // two refused redials: the next wait is 4 s

        gate.Mode = AcceptGate.Pass; // the "new network": the server answers again
        node.ForceReconnect();
        await restored.Task.WaitAsync(TimeSpan.FromSeconds(1.5), cts.Token); // pre-#318 this waited out the 4 s backoff
    }

    /// <summary>Spec #318: a redial hung on a server that accepted but never answers m1 used to block the supervisor for
    /// the whole 10 s register timeout — <see cref="MeshNode.ForceReconnect"/> could not reach the in-flight socket. Now the
    /// call aborts the attempt: it is narrated as a failed attempt, the next one starts at once and restores.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ForceReconnect_Aborts_A_Hung_Dial()
    {
        await using var fx = MeshServerFixture.Create();
        using var gate = AcceptGate.Install(fx);
        var (tun, _) = LoopbackTun.CreatePair();
        var diag = new ConcurrentQueue<string>();
        await using var node = fx.Node(tun, with: o => o with { Diag = m => diag.Enqueue(m) });
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkRestored += _ => restored.TrySetResult(true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await node.StartAsync(cts.Token);

        gate.Mode = AcceptGate.Hang;
        node.ForceReconnect(); // drop the healthy link: redial #1 lands on the hanging accept
        await ControlClient.WaitUntilAsync(() => gate.Held >= 1 && diag.Any(m => m.Contains("reconnect attempt #1 to")), cts.Token, 10_000);

        gate.Mode = AcceptGate.Pass;
        node.ForceReconnect(); // the hung dial is aborted — the next attempt starts now, not after the 10 s register timeout
        await ControlClient.WaitUntilAsync(() => diag.Any(m => m.Contains("reconnect attempt #2 to")), cts.Token, 1_000);
        Assert.Contains(diag, m => m.Contains("reconnect attempt #1 failed")); // the aborted attempt counts as a failure — it never ended the loop
        await restored.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token); // …and the supervisor kept running to restore
    }

    /// <summary>Spec #318: Android calls <see cref="MeshNode.WakeReconnect"/> on every OnAvailable — including the one at
    /// callback registration and for non-default networks — so on an up link it must be a no-op, never a dropped link.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task WakeReconnect_Leaves_A_Healthy_Link_Alone()
    {
        await using var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with { PingInterval = TimeSpan.FromMilliseconds(500) });
        var lost = 0;
        node.LinkLost += _ => Interlocked.Increment(ref lost);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // #628: must outlast the 27 s heartbeat ceiling below
        await node.StartAsync(cts.Token);
        Assert.True(node.ControlUp);

        node.WakeReconnect();
        node.WakeReconnect();
        var woke = DateTime.UtcNow;
        // #628: 25 s budget (27 s ceiling) — the 500 ms heartbeat loop rides the runner's thread pool, and a
        // storm-stalled loop can hold a pong past the old 7 s ceiling (observed); the claim (heartbeats still
        // round-trip on the SAME link, lost == 0) is unchanged.
        await ControlClient.WaitUntilAsync(() => node.ControlRtt?.AtUtc > woke, cts.Token, 25_000); // heartbeats still round-trip on the same link

        Assert.Equal(0, Volatile.Read(ref lost));
        Assert.True(node.ControlUp);
    }

    /// <summary>Spec #318: a new network during an outage (Android OnAvailable) skips the rest of the backoff — with the
    /// supervisor parked in a 4 s wait, the wake restores the link at once.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task WakeReconnect_Skips_The_Backoff_When_Down()
    {
        await using var fx = MeshServerFixture.Create();
        using var gate = AcceptGate.Install(fx);
        var (tun, _) = LoopbackTun.CreatePair();
        var diag = new ConcurrentQueue<string>();
        await using var node = fx.Node(tun, with: o => o with { Diag = m => diag.Enqueue(m) });
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkRestored += _ => restored.TrySetResult(true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90)); // #628: the park wait below carries a 55 s ceiling — the cts must outlast it plus the wake
        await node.StartAsync(cts.Token);

        await ParkInBackoffAsync(node, gate, diag, cts.Token);
        Assert.False(node.ControlUp);

        gate.Mode = AcceptGate.Pass;
        node.WakeReconnect();
        await restored.Task.WaitAsync(TimeSpan.FromSeconds(1.5), cts.Token);
    }

    /// <summary>Drops the healthy link onto a refusing server and returns once two redials failed — the supervisor then
    /// sits in its 4 s backoff (1 → 2 → 4 s), with no control socket left for a disposal to interrupt.</summary>
    private static async Task ParkInBackoffAsync(MeshNode node, AcceptGate gate, ConcurrentQueue<string> diag, CancellationToken ct)
    {
        gate.Mode = AcceptGate.Refuse;
        node.ForceReconnect();
        // Issue #628: 53 s (55 s ceiling) — the redial ladder's TWO failed dial attempts each ride the runner's thread
        // pool, and a full-suite storm can stall BOTH dial continuations (observed stall class 16–26 s each), so the
        // dial+backoff chain needs more than a single-continuation ceiling: the old 25 s (27 s) was crossed again
        // (recurrence of #11). The budget only bounds how long a real defect takes to surface.
        await ControlClient.WaitUntilAsync(() => diag.Any(m => m.Contains("reconnect attempt #2 failed")), ct, 53_000);
        Assert.True(gate.Refused >= 2);
    }

    /// <summary>#339: the redial loop's pacing curve — every failed attempt doubles the wait up to the 300 s ceiling. The old 30 s cap
    /// meant a long outage was re-dialled (with the client's full route-repair step) every half-minute forever; the ladder now settles at
    /// one attempt every five minutes, and the wake paths (network change / WakeReconnect / ForceReconnect) still restart it at 1 s.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Redial_Backoff_Doubles_To_The_300s_Ceiling()
    {
        Assert.Equal(300d, ControlPlaneLink.LinkReconnectMaxBackoff.TotalSeconds); // #339: raised from 30 s

        var backoff = TimeSpan.FromSeconds(1); // exactly how RunAsync starts the series
        var armed = new List<double>();        // the wait for the NEXT attempt after each failure
        for (int i = 0; i < 10; i++)
        {
            backoff = ControlPlaneLink.NextLinkReconnectBackoff(backoff);
            armed.Add(backoff.TotalSeconds);
        }

        Assert.Equal([2d, 4d, 8d, 16d, 32d, 64d, 128d, 256d, 300d, 300d], armed.ToArray()); // doubles, then sticks at the ceiling — never back down to 30 s
        Assert.Equal(2d, ControlPlaneLink.NextLinkReconnectBackoff(TimeSpan.FromSeconds(1)).TotalSeconds); // a wake resets to 1 s (RunAsync), and that series' second wait is 2 s again
    }

    /// <summary>#339: the same ladder in real time — with the server refusing every redial, consecutive attempts must sit at the
    /// doubling backoff (2 s, then 4 s), not at a storm's fixed one-second step.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Redial_Attempts_Pace_With_Doubling_Backoff_While_The_Server_Keeps_Refusing()
    {
        await using var fx = MeshServerFixture.Create();
        using var gate = AcceptGate.Install(fx);
        var (tun, _) = LoopbackTun.CreatePair();
        var diag = new ConcurrentQueue<(DateTime At, string Line)>();
        await using var node = fx.Node(tun, with: o => o with { Diag = m => diag.Enqueue((DateTime.UtcNow, m)) });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90)); // #677: the series wait below rides a 62 s ceiling — the cts must outlast it on a loaded run
        await node.StartAsync(cts.Token);

        gate.Mode = AcceptGate.Refuse; // the outage: every redial is refused fast, so each attempt's timing is pure backoff
        node.ForceReconnect();         // scripted network change — the series restarts at its first second

        // Issue #677: the series wait rides the policy's redial span — the ladder's rungs (2 s + 4 s), each
        // carrying the storm's measured thread-pool stall class + the load floor — so the wait outlasts every gap
        // it lets through; #628's 45 s was not policy-shaped, and a full-suite run stretched the wait after
        // attempt #1 to 8757 ms past the old 8 s (4× the step) ceiling once. The budget only bounds how long a
        // real defect takes to surface.
        await Wait.UntilAsync(() => diag.Count(m => m.Line.Contains("reconnect attempt #") && m.Line.Contains("failed")) >= 3, TimingBudget.RedialSeries(3), cts.Token);
        var failedAt = diag.Where(m => m.Line.Contains("reconnect attempt #") && m.Line.Contains("failed")).Select(m => m.At).ToArray();

        var gap1 = failedAt[1] - failedAt[0]; // attempt #1 armed a 2 s wait, #2 armed 4 s
        var gap2 = failedAt[2] - failedAt[1];
        // Issue #677: the ceiling rides the policy's redial-gap budget (the 2 s rung + the measured stall class +
        // the floor, 30 s) — the gap is wall-clock between two thread-pool-driven events, and the observed storm
        // stretched the 2 s step to 8757 ms; the FLOOR (1.7 s) is untouched, so "not the storm's fixed one-second
        // step" still stands, and a fixed longer rung (the pre-#339 30 s-every-attempt shape) reads past the
        // ceiling's whole rung — the raised bound is a near-deadline sanity check, the series wait + the hang net
        // the backstop.
        Assert.True(gap1 >= TimeSpan.FromSeconds(1.7) && gap1 <= TimingBudget.RedialGap(2).Ceiling, $"the wait after attempt #1 was {gap1.TotalMilliseconds:F0} ms, outside the 2 s step");
        Assert.True(gap2 >= TimeSpan.FromSeconds(3.2), $"the wait after attempt #2 was {gap2.TotalMilliseconds:F0} ms — the ladder did not double past its second step");
    }

    /// <summary>Wraps the server's accept seam (<see cref="IdNet.Core.Coordination.CoordinationServer.AcceptCall"/>):
    /// <see cref="Pass"/> hands connections to the server, <see cref="Refuse"/> accepts and closes at once (the redial
    /// fails fast), <see cref="Hang"/> accepts and holds the socket without a byte (the redial waits for an m2 that never
    /// comes). Installed before the node starts — the accept already in flight is the real one, so the first registration
    /// passes and every later connection goes through the gate.</summary>
    private sealed class AcceptGate : IDisposable
    {
        public const int Pass = 0, Refuse = 1, Hang = 2;
        private readonly ConcurrentBag<System.Net.Sockets.TcpClient> _held = [];
        private int _mode;
        private int _refused;

        public int Mode { get => Volatile.Read(ref _mode); set => Volatile.Write(ref _mode, value); }
        public int Refused => Volatile.Read(ref _refused);
        public int Held => _held.Count;

        public static AcceptGate Install(MeshServerFixture fx)
        {
            var gate = new AcceptGate();
            var real = fx.Server.AcceptCall;
            fx.Server.AcceptCall = async token =>
            {
                while (true)
                {
                    var client = await real(token);
                    switch (gate.Mode)
                    {
                        case Refuse:
                            Interlocked.Increment(ref gate._refused);
                            client.Dispose();
                            break;
                        case Hang:
                            gate._held.Add(client);
                            break;
                        default:
                            return client;
                    }
                }
            };
            return gate;
        }

        public void Dispose()
        {
            foreach (var c in _held)
            {
                c.Dispose();
            }
        }
    }
}
