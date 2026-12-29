using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Logging;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #243: the three server loops — TCP accept, UDP relay, presence reaper — start fire-and-forget and must
/// survive anything except cancellation/dispose (the MeshNode.UdpReceiveLoopAsync pattern). Each test injects one
/// transient fault at the exact spot the loop used to die (a throwing host subscriber / callback, an EMFILE accept) and
/// then demands the loop's real job from a healthy path: the next stale member evicted, the next datagram relayed, the
/// next connection registered. Every fault must also leave a Warn on the always-on <c>log</c> channel — the 2026-10-20
/// lesson: a silently dead loop is undiagnosable.</summary>
public class LoopFaultToleranceTests
{
    private readonly ConcurrentQueue<(LogLevel Level, string Line)> _logs = new();

    private void CaptureLog(LogLevel level, string line) => _logs.Enqueue((level, line));

    private bool WarnLogged(params string[] mustContain)
        => _logs.Any(l => l.Level == LogLevel.Warn && mustContain.All(n => l.Line.Contains(n, StringComparison.Ordinal)));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reaper_Evicts_The_Next_Stale_Member_When_A_PresenceChanged_Subscriber_Throws()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create(
            presenceTimeout: TimeSpan.FromMilliseconds(300), // both raw members fall silent long before the heartbeat cadence — the sweep is the only liveness judge
            serverLog: CaptureLog);
        var server = fx.Server;

        // A host subscriber that throws on the FIRST leave dispatch — the #243 symptom: this used to disable eviction forever.
        var throwLeft = 1;
        var leaves = new ConcurrentQueue<MeshPresence>();
        server.PresenceChanged += p =>
        {
            leaves.Enqueue(p);
            if (!p.Joined && Interlocked.Exchange(ref throwLeft, 0) == 1)
            {
                throw new InvalidOperationException("host subscriber faulted");
            }
        };

        // Two members register (A first — the sweep visits the registry in insertion order) and both fall silent.
        var (a, aReg, _, aKp) = await ControlClient.RegisterAsync(fx, "reaper-a", cts.Token);
        var (b, bReg, _, bKp) = await ControlClient.RegisterAsync(fx, "reaper-b", cts.Token);
        using var _a = a;
        using var _b = b;
        Assert.NotNull(aReg);
        Assert.NotNull(bReg);

        // The throwing subscriber poisons only ITS OWN eviction: both members must leave the registry — the other one in
        // the same sweep (each member's eviction is guarded individually) or on the next tick.
        await ControlClient.WaitUntilAsync(() => server.SnapshotMembers().Count == 0, cts.Token, 15_000);
        var aId = aKp.Id.ToHex();
        var bId = bKp.Id.ToHex();
        Assert.Contains(leaves, p => !p.Joined && p.NodeIdHex == aId); // both presence leaves dispatched — the throw only poisoned its own
        Assert.Contains(leaves, p => !p.Joined && p.NodeIdHex == bId);

        // And the fault is visible on the always-on channel: a Warn naming the node, the exception and that the sweep went on.
        Assert.True(WarnLogged("eviction faulted", nameof(InvalidOperationException))
            && _logs.Any(l => l.Level == LogLevel.Warn && (l.Line.Contains(aId[..8], StringComparison.Ordinal) || l.Line.Contains(bId[..8], StringComparison.Ordinal))),
            "no Warn line naming the eviction fault and the node — silent loop death is the #243 symptom");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Udp_Relay_Keeps_Working_When_The_EndpointObserved_Host_Callback_Throws()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // The fixture never wires endpointObserved (a production-only ctor param), so build the server with the fixture's
        // exact wiring plus the throwing host callback: it faults the FIRST authenticated datagram and recovers.
        var networks = new NetworkStore(null);
        var serverKey = KeyPair.Generate();
        var clients = new ClientStore(null, serverKey.Public);
        var observeOnce = 1;
        await using var server = new CoordinationServer(networks.Snapshot(), serverKey, 0, 0, clients.FindByNodeId,
            endpointObserved: _ =>
            {
                if (Interlocked.Exchange(ref observeOnce, 0) == 1)
                {
                    throw new InvalidOperationException("host observer faulted"); // plan auto-server-address callback going down — the #243 body fault
                }
            },
            log: CaptureLog);
        server.Start();

        var (cfgA, kpA) = Mint(clients, "observer-a");
        var (cfgB, kpB) = Mint(clients, "observer-b");
        var (a, aReg, _) = await ControlClient.RawRegisterAsync(server, kpA, Convert.FromHexString(cfgA.ServerPubHex), cfgA.Network, "observer-a", cts.Token);
        var (b, bReg, _) = await ControlClient.RawRegisterAsync(server, kpB, Convert.FromHexString(cfgB.ServerPubHex), cfgB.Network, "observer-b", cts.Token);
        using var _a = a;
        using var _b = b;
        Assert.NotNull(aReg);
        Assert.NotNull(bReg);

        var serverEp = new IPEndPoint(IPAddress.Loopback, server.UdpPort);
        using var sockA = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sockB = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

        // B's WhoAmI is where the host callback throws: that frame never gets its answer… but the loop must survive it —
        // a retry (the callback recovers after the first call) has to be answered, proving only the frame was dropped.
        for (var attempt = 0; ; attempt++)
        {
            Assert.True(attempt < 10, "the UDP loop stopped answering WhoAmI after the observer faulted — the loop died silently");
            await sockB.SendAsync(b.SealDatagram(UdpType.WhoAmI, kpB.Id, [], []), serverEp, cts.Token);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                var probe = await sockB.ReceiveAsync(wait.Token);
                Assert.True(b.TryOpenDatagram(probe.Buffer, out var who), "the WhoAmIResp opens under B's session");
                Assert.Equal(UdpType.WhoAmIResp, who.Type);
                break; // B's relay target is now observed — the loop processed a datagram AFTER the fault
            }
            catch (OperationCanceledException) { /* the faulted frame was never answered — retry */ }
        }

        Assert.True(WarnLogged("datagram handler faulted", "host observer faulted"), "the observer fault left no Warn on the always-on channel");

        // The AC: after the fault, datagrams between two registered members keep relaying — A → B delivers, re-sealed.
        await sockA.SendAsync(a.SealDatagram(UdpType.Data, kpA.Id, kpB.Id, "after-the-fault"u8), serverEp, cts.Token);
        var relayed = await sockB.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.True(b.TryOpenDatagram(relayed.Buffer, out var env), "the relayed datagram opens under B's session");
        Assert.Equal(kpA.Id, env.SrcId);
        Assert.Equal("after-the-fault", System.Text.Encoding.UTF8.GetString(env.Body.Span));
        // The server bumps the relay counter as the frame leaves for B, so reading it the instant B receives the
        // frame can still see 0 under load — settle on it before demanding the exact count (CI flake: Expected 1, Actual 0).
        await ControlClient.WaitUntilAsync(() => server.UdpRelayedCount >= 1, cts.Token, 10_000);
        Assert.Equal(1, server.UdpRelayedCount); // exactly this one frame was relayed — the faulted one was dropped, not half-processed
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Accept_Loop_Survives_A_Transient_Socket_Fault_And_Keeps_Accepting()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create(serverLog: CaptureLog);

        // Inject a one-shot transient failure at the seam where the accept call happens (ENOBUFS: the kernel refused to
        // hand over the next connection — the EMFILE-class fault of #243) — every later call gets the real listener back.
        var real = fx.Server.AcceptCall;
        var faultOnce = 1;
        fx.Server.AcceptCall = async token =>
        {
            if (Interlocked.Exchange(ref faultOnce, 0) == 1)
            {
                throw new SocketException((int)SocketError.NoBufferSpaceAvailable); // ENOBUFS — the #243 symptom: this ended control-connection intake forever
            }

            return await real(token);
        };

        // Drive an accept iteration through the seam: an accepted-then-idle connection takes whichever accept call is in
        // flight, and the next iteration reaches the injected fault either way.
        using var probe = await ControlClient.SendRawAsync(fx.Server, [], cts.Token);

        await ControlClient.WaitUntilAsync(() => WarnLogged("accept failed", nameof(SocketException)), cts.Token, 10_000);

        // The loop is alive after the 100 ms backoff: a REAL registration over a new connection lands after the fault.
        var (conn, reg, rej, _) = await ControlClient.RegisterAsync(fx, "after-accept-fault", cts.Token);
        using var _conn = conn;
        Assert.Null(rej);
        Assert.NotNull(reg);
    }

    private static (ClientConfig Cfg, KeyPair Kp) Mint(ClientStore clients, string name)
    {
        var cfg = clients.CreateClient(name, serverHost: "127.0.0.1");
        return (cfg, KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)));
    }
}
