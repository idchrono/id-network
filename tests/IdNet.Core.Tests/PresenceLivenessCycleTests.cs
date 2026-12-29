using System.Collections.Concurrent;
using IdNet.Core.Coordination;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Regression for #306 (presence liveness cycles in the lab): the client supervisor used to gate its
/// <see cref="IdNet.Core.Protocol.ControlPing"/> on "one PingInterval elapsed with NO inbound control frame at all"
/// (<c>Task.WhenAny(pendingRead, Task.Delay(PingInterval))</c> — the ping ran only when the delay won), while the server
/// refreshes a member's LastSeenUtc only on INBOUND frames. One member flapping faster than the ping cadence feeds every
/// other member a PeerJoined/PeerLeft storm whose frames keep winning that race — those clients go silent toward the
/// server, the presence reaper evicts them and closes the control socket, the evicted client re-registers and feeds the
/// next round: a self-sustaining ~60 s evict→re-register cycle for every QUIET member (the lab rig's dose response
/// flipped exactly at the 15 s cadence; the flapping member itself is never reaped — it re-registers inside the window).
/// A received frame is NOT liveness evidence toward the server: the supervisor must ping on every PingInterval tick
/// regardless of inbound traffic, keeping dead-link detection, the heartbeat RTT ring (#244/#294) and reconnect untouched.</summary>
public class PresenceLivenessCycleTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Inbound_Broadcast_Storm_Never_Silences_The_Heartbeat_Or_The_Membership()
    {
        var ping = TimeSpan.FromMilliseconds(500); // Options.PingInterval test knob — production cadence is 15 s
        // presenceTimeout test knob — production keeps 45 s. Eight pings per reap window: at 2 s (four pings) a loaded CI
        // runner's scheduling stall once let one honest ping gap read as silence (a lone "server-closed"), while a victim
        // that stops pinging during the storm — the regression — is still reaped long before the storm ends.
        var reaper = TimeSpan.FromSeconds(4);
        await using var fx = MeshServerFixture.Create(
            presenceTimeout: reaper,
            floodGuard: new FloodGuardOptions
            {
                // The flapping member re-dials far faster than the production admission budget allows; admission has its
                // own tests (#213) — here the storm itself must not be throttled away.
                NewConnectionsPerSecondPerSource = 100,
                NewConnectionsBurstPerSource = 200,
                HandshakesPerSecondPerSource = 100,
                HandshakesBurstPerSource = 200,
            });

        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with { PingInterval = ping }); // the victim: joins once, then only ever RECEIVES
        var linkLost = new ConcurrentQueue<string>();
        node.LinkLost += e => linkLost.Enqueue(e.Reason); // each reap shows up here as a "server-closed" loss, then a rejoin

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await node.StartAsync(cts.Token);

        // The lab trigger, one for one: one minted member re-registers and drops over and over, far faster than the
        // victim's ping cadence — every flap broadcasts PeerJoined then PeerLeft to every other member.
        var (cfg, churnKey) = fx.Mint("churn");
        var serverPub = Convert.FromHexString(cfg.ServerPubHex);
        var broadcasts = 0;
        fx.Server.PresenceChanged += _ => Interlocked.Increment(ref broadcasts);
        var window = reaper * 3; // outlive the reap several times over (lab: a 45 s reaper cycled every ~60 s)
        var storm = Task.Run(async () =>
        {
            var until = DateTime.UtcNow + window;
            while (DateTime.UtcNow < until)
            {
                var (conn, _, _) = await ControlClient.RawRegisterAsync(fx.Server, churnKey, serverPub, cfg.Network, "churn", cts.Token);
                conn.Dispose(); // flapped: joined, then gone — both legs broadcast to the victim
                await Task.Delay(TimeSpan.FromMilliseconds(150), cts.Token);
            }
        });

        await storm; // the storm ran its full window: the victim either lived through it or was reaped during it
        var stormEnd = DateTime.UtcNow;

        Assert.True(Volatile.Read(ref broadcasts) >= 10, $"the storm never streamed: only {broadcasts} presence broadcasts"); // non-vacuous: the frames really flew

        // (1) The heartbeat kept flowing TOWARD the server right through the storm: a control-RTT sample exists only for
        // a ControlPing we wrote and the Pong that answered it — inbound broadcasts never produce one. Pre-fix the last
        // sample predates nearly the whole window: every incoming frame restarted the idle timer, so the gate never fired.
        var rtt = node.ControlRtt;
        Assert.NotNull(rtt);
        Assert.True(rtt!.AtUtc > stormEnd - ping * 8,
            $"last heartbeat sample {rtt.AtUtc:O}, storm ended {stormEnd:O} — the supervisor stopped pinging while frames arrived");

        // (2) Membership survived reap window after reap window: not one link loss, no evict→close→re-register cycle.
        Assert.Empty(linkLost);
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == node.NodeIdHex);
    }
}
