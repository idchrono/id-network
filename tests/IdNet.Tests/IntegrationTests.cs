using System.Collections.Concurrent;
using System.Collections.Generic;
using IdNet.Core;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using IdNet.Server;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace IdNet.Tests;

/// <summary>End-to-end: two mesh agents + a coordination server, all in-process over real localhost UDP/TCP,
/// exchanging an encrypted IP packet through loopback TUN devices, always via the server relay (the data plane is relay-only).
/// Every node is a per-client device (web-UI-minted record + node key).</summary>
public class IntegrationTests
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

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20);
        }
    }

    /// <summary>Collects the FakeIpv4 payload markers a gateway's TUN sees — per-gateway egress accounting for the
    /// exit-routing tests (plan exit-node-domain-rules).</summary>
    private sealed class EgressCollector
    {
        private readonly object _gate = new();
        private readonly List<string> _markers = [];

        public void Record(string marker)
        {
            lock (_gate)
            {
                _markers.Add(marker);
            }
        }
        public bool Has(string marker)
        {
            lock (_gate)
            {
                return _markers.Contains(marker);
            }
        }
    }

    [Fact]
    public async Task Delivers_Packet_Via_Relay()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        // Each node gets one end of a loopback TUN pair; the test holds the other end to inject/observe packets.
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB);

        // B listens for whatever arrives on its TUN (i.e. the decrypted packet A sent).
        var gotB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { gotB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        // Wait until the relay can reach both sides (server observed each UDP source via WhoAmI) and each knows the other.
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, a, b);

        // Inject an IP packet into A's TUN destined for B's overlay address — rewritten until it lands: the first packet
        // rides the lazy handshake, and an unanswered handshake is only re-initiated by a LATER packet (MeshEgressTestSupport).
        var payload = "ping-over-mesh";
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsA, [FakeIpv4(b.OverlayIp!, payload, src: a.OverlayIp)], () => gotB.Task.IsCompleted),
            "the packet never reached B's TUN through the relay");
        Assert.Equal(payload, System.Text.Encoding.UTF8.GetString((await gotB.Task)[20..])); // same bytes survived encrypt->relay->decrypt
    }

    /// <summary>Split mode with Options.DnsServers: packets to the configured resolver must reach the gateway, packets
    /// to any other external destination must be dropped — otherwise "private DNS" would silently carry all traffic.</summary>
    [Fact]
    public async Task Split_Mode_Routes_Configured_Dns_To_Gateway()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { DnsServers = [IPAddress.Parse("8.8.8.8")] });
        await using var b = fx.Node(tunB, with: o => o with { AdvertiseGateway = true });

        System.Threading.Channels.Channel<byte[]> arrived = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        _ = obsB.RunAsync((pkt, len, _) => { arrived.Writer.TryWrite(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => a.HasGateway && fx.RelayReady(a, b), 20_000);

        obsA.Write(FakeIpv4(IPAddress.Parse("9.9.9.9"), "not-dns-must-be-dropped", src: a.OverlayIp)); // external but NOT on the dns list
        using var quiet = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => arrived.Reader.WaitToReadAsync(quiet.Token).AsTask()); // the channel must stay silent — the packet was dropped

        Assert.True( // rewritten until it lands — the resolver query is the first packet to ride the lazy handshake (MeshEgressTestSupport)
            await MeshEgressTestSupport.WriteUntilAsync(obsA, [FakeIpv4(IPAddress.Parse("8.8.8.8"), "dns-query-over-tunnel", src: a.OverlayIp)], () => arrived.Reader.TryPeek(out _)),
            "the resolver query never reached the gateway");
        var got = await arrived.Reader.ReadAsync();
        Assert.Equal("dns-query-over-tunnel", System.Text.Encoding.UTF8.GetString(got[20..])); // the resolver query rode the mesh to the exit node
    }

    /// <summary>A join/leave is announced once on the server and to every already-connected peer — and endpoint-only
    /// refreshes (server rebroadcasts PeerJoined as addresses are learned) must NOT be mistaken for extra joins.</summary>
    [Fact]
    public async Task Presence_Notifications_Fire_On_Join_And_Leave()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create();
        var server = fx.Server;

        var serverEvents = new List<(string id, bool joined)>();
        server.PresenceChanged += p => { lock (serverEvents) { serverEvents.Add((p.NodeIdHex, p.Joined)); } };

        // Observer connects first so it is present when the joiner arrives.
        var (tunObs, _) = LoopbackTun.CreatePair();
        await using var observer = fx.Node(tunObs);
        var obsEvents = new List<(string id, bool joined)>();
        observer.PeerPresenceChanged += p => { lock (obsEvents) { obsEvents.Add((p.NodeIdHex, p.Joined)); } };
        await observer.StartAsync(cts.Token);

        // Joiner arrives while the observer is connected. Not `using` — we dispose it mid-test to trigger a leave.
        var (tunJoin, _) = LoopbackTun.CreatePair();
        var joiner = fx.Node(tunJoin);
        try
        {
            await joiner.StartAsync(cts.Token);

            // Server saw both joins; the observer saw the joiner's join.
            await WaitUntilAsync(() => { lock (serverEvents) { return serverEvents.Any(e => e.id == observer.NodeIdHex && e.joined) && serverEvents.Any(e => e.id == joiner.NodeIdHex && e.joined); } });
            await WaitUntilAsync(() => { lock (obsEvents) { return obsEvents.Any(e => e.id == joiner.NodeIdHex && e.joined); } });

            // The observer's directory lists the joiner by device name (hostname), i.e. GetPeers() is populated for display.
            await WaitUntilAsync(() => observer.GetPeers().Any(p => p.NodeIdHex == joiner.NodeIdHex && !string.IsNullOrEmpty(p.Name)));

            // Let any late directory traffic settle, then assert each id was announced as a join exactly once.
            await Task.Delay(300, cts.Token);
            Assert.Equal(1, Count(serverEvents, e => e.id == joiner.NodeIdHex && e.joined));
            Assert.Equal(1, Count(obsEvents, e => e.id == joiner.NodeIdHex && e.joined));

            // Joiner leaves -> server and observer both get exactly one leave notice.
            await joiner.DisposeAsync();
            await WaitUntilAsync(() => { lock (serverEvents) { return serverEvents.Any(e => e.id == joiner.NodeIdHex && !e.joined); } });
            await WaitUntilAsync(() => { lock (obsEvents) { return obsEvents.Any(e => e.id == joiner.NodeIdHex && !e.joined); } });

            Assert.Equal(1, Count(serverEvents, e => e.id == joiner.NodeIdHex && !e.joined));
        }
        finally { await joiner.DisposeAsync(); } // idempotent; guarantees the socket is closed if an assert threw early
    }

    /// <summary>A node that registers with AdvertiseGateway=true (e.g. an external `--exit-node` host) is advertised through the server so other members can see it as an exit (full-tunnel target).</summary>
    [Fact]
    public async Task Gateway_Advertisement_Propagates_Through_Server()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create();

        var (tunGw, _) = LoopbackTun.CreatePair();
        await using var gateway = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });
        await gateway.StartAsync(cts.Token);

        // A normal client learns the peer advertises exit and remembers it as a full-tunnel target.
        var (tunC, _) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC);
        await client.StartAsync(cts.Token);

        await WaitUntilAsync(() => client.GetPeers().Any(p => p.NodeIdHex == gateway.NodeIdHex && p.Gateway), 8_000);
        Assert.True(client.HasGateway); // first advertised exit node remembered for full-tunnel default routing
    }

    [Fact]
    public async Task Control_Ping_Gets_Pong_And_Silent_Member_Is_Evicted()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(presenceTimeout: TimeSpan.FromMilliseconds(400));
        var server = fx.Server;

        var presences = new List<MeshPresence>();
        server.PresenceChanged += p => { lock (presences) { presences.Add(p); } };

        // Raw control client (no MeshNode): a minted per-client record, then behave like the heartbeat expects.
        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(server, kp, fx.ServerKey.Public, cfg.Network, "raw", cts.Token);
        var stream = conn.GetStream();
        try
        {
            Assert.Null(rej);
            Assert.NotNull(reg);
            await WaitUntilAsync(() => Count(presences, p => p.Joined && p.NodeIdHex == kp.Id.ToHex()) == 1);

            // Liveness probe must be answered so the node can tell a live link from a blackholed one.
            await ControlFraming.WriteAsync(stream, new ControlPing(), cts.Token);
            Assert.IsType<ControlPong>(await ControlFraming.ReadAsync(stream, cts.Token));

            // Then go silent: with no pings the reaper must evict us (authoritative presence despite half-open sockets).
            await WaitUntilAsync(() => Count(presences, p => !p.Joined && p.NodeIdHex == kp.Id.ToHex()) == 1, 5_000);
        }
        finally { conn.Dispose(); }
    }

    /// <summary>The heartbeat pongs feed the control-link RTT snapshot (plan client-web-ui-server-ping): with a shrunk
    /// PingInterval the node accumulates samples on the unchanged heartbeat path — the last sample is a believable round
    /// trip (positive, and smaller than the heartbeat interval: a pong always follows its ping within one cadence on a
    /// live link) and <c>avg</c>/<c>jitter</c> appear only once at least 2 samples exist.</summary>
    [Fact]
    public async Task Heartbeat_Rtt_Accumulates_Plausible_Samples()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ping = TimeSpan.FromSeconds(1);
        await using var fx = MeshServerFixture.Create();

        var (tunA, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tunA, with: o => o with { PingInterval = ping });
        await node.StartAsync(cts.Token);
        Assert.NotNull(node.OverlayIp);

        // Two heartbeats at minimum: avg/jitter are null before that, so their presence proves >= 2 samples.
        await WaitUntilAsync(() => node.ControlRtt is { AvgMs: not null, JitterMs: not null }, 10_000);

        var rtt = node.ControlRtt!;
        Assert.True(rtt.LastMs!.Value > 0);
        Assert.True(rtt.LastMs!.Value < ping.TotalMilliseconds);
        Assert.True(rtt.AvgMs!.Value >= 0);
        Assert.True(rtt.JitterMs!.Value >= 0);
        Assert.NotNull(rtt.AtUtc);
        Assert.True(rtt.AtUtc!.Value > DateTime.UtcNow - ping); // the "last sample" is actually last, not a stale leftover
    }

    /// <summary>Reconnect edge (plan client-web-ui-server-ping): the outstanding send-stamp is cleared on link loss, so
    /// after the control link is dropped and re-established no implausible sample (>= the heartbeat interval — a stale
    /// timestamp would span the whole dead gap) may bleed over into the fresh link's samples.</summary>
    [Fact]
    public async Task Heartbeat_Rtt_Clears_Outstanding_Stamp_On_Link_Loss()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ping = TimeSpan.FromSeconds(1);
        await using var fx = MeshServerFixture.Create();

        var (tunA, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tunA, with: o => o with { PingInterval = ping });
        var restoredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkRestored += _ => restoredTcs.TrySetResult(true);

        await node.StartAsync(cts.Token);
        Assert.NotNull(node.OverlayIp);
        await WaitUntilAsync(() => node.ControlRtt is { AvgMs: not null }, 10_000); // samples flowing before we drop the link

        node.ForceReconnect(); // drop the control socket — possibly while a ping is outstanding
        await restoredTcs.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
        var restored = DateTime.UtcNow;

        // Wait for the FIRST sample of the fresh link (AtUtc must move past the restore)...
        await WaitUntilAsync(() => node.ControlRtt?.AtUtc > restored, 10_000);

        // ...then keep watching several subsequent heartbeats: every observable RTT stays 0 < last < one heartbeat.
        var deadline = restored + TimeSpan.FromSeconds(4);
        while (DateTime.UtcNow < deadline)
        {
            if (node.ControlRtt is { LastMs: { } last, AvgMs: { } avg, JitterMs: { } jit })
            {
                Assert.True(last > 0, "RTT sample must be positive");
                Assert.True(last < ping.TotalMilliseconds, $"RTT {last:0.###} ms >= one heartbeat — a stale stamp survived the link loss");
                Assert.True(avg >= 0 && jit >= 0);
            }

            await Task.Delay(50, cts.Token);
        }
    }

    /// <summary>Regression for "a node leaves and never comes back until idnet-server is restarted": when the presence
    /// reaper evicts a silent member it must CLOSE that control connection too. Without the close, the server's read loop
    /// keeps answering pings on a session that no longer exists (the HandleControlAsync <c>self</c> local outlives the
    /// eviction), so a client whose reverse path still works never notices — its liveness clock stays fresh on zombie
    /// Pongs and nothing ever triggers a reconnect; only restarting the server forced the EOF. With the socket closed,
    /// every reap is self-healing: the node observes clean EOF, reconnects and re-registers on its own.</summary>
    [Fact]
    public async Task Reaped_Member_Sees_Eof_And_Reconnects_Without_Server_Restart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // 500 ms presence timeout: the reaper evicts long before the node's first heartbeat (15 s cadence), so a healthy,
        // connected node is guaranteed to be reaped — and must heal itself without any outside intervention.
        await using var fx = MeshServerFixture.Create(presenceTimeout: TimeSpan.FromMilliseconds(500));
        var server = fx.Server;

        var presences = new List<MeshPresence>();
        server.PresenceChanged += p => { lock (presences) { presences.Add(p); } };

        var (tunA, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tunA);
        var lostTcs = new TaskCompletionSource<ControlLinkLost>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkLost += d => { if (d.Reason == "server-closed") { lostTcs.TrySetResult(d); } };
        var restoredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkRestored += _ => restoredTcs.TrySetResult(true);

        await node.StartAsync(cts.Token);
        Assert.NotNull(node.OverlayIp);
        await WaitUntilAsync(() => { lock (presences) { return presences.Any(p => p.Joined && p.NodeIdHex == node.NodeIdHex); } });

        // The reaper evicts the silent member while its socket is still open...
        await WaitUntilAsync(() => { lock (presences) { return presences.Any(p => !p.Joined && p.NodeIdHex == node.NodeIdHex); } }, 10_000);

        // ...and that eviction must reach us as a clean EOF — pre-fix the connection stayed open and this never fired.
        var lost = await lostTcs.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.Equal("server-closed", lost.Reason);

        // The node re-registers on its own: no server restart, no ForceReconnect — the second join proves it.
        await restoredTcs.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        await WaitUntilAsync(() => { lock (presences) { return presences.Count(p => p.Joined && p.NodeIdHex == node.NodeIdHex) >= 2; } }, 10_000);
    }

    /// <summary>Regression for the remove-by-id TOCTOU (#242): the reaper snapshots silent members, then evicts them
    /// by id — when a member re-registers between the snapshot and its eviction, the bare remove-by-id drops the NEW
    /// registration (a re-registration reuses the same Member object and rebinds its control connection, so even a
    /// reference check on the member alone cannot tell the two sessions apart) while the sweep disposes only the OLD
    /// socket: the client sits "connected" but invisible (FM6) until a server restart.
    /// The race is staged deterministically on the reaper's own thread: PresenceChanged dispatches synchronously
    /// inside the sweep, so when the first member (A, registered first → evicted first) leaves while the second (B)
    /// is still present, the handler parks the sweep in that dispatch, lets B re-register over a SECOND raw socket
    /// (the old one stays open — no read-loop finally can remove B first) and releases the sweep only once the
    /// registration has landed. The sweep must then skip B: presence stays joined, B's superseded socket is closed
    /// (by the re-registration itself), a late joiner still resolves B in its directory — while the same sweep still
    /// fully reaps genuinely silent A (removed, EOF on its socket). When a sweep catches only A (B went stale one
    /// tick later) the attempt retries on a fresh fixture; the "sweep skipped" diag line is what makes an accepted
    /// attempt proof the guard fired — a passing run can never be vacuous.</summary>
    [Fact]
    public async Task Presence_Reaper_Keeps_Member_That_Re_Registered_During_Sweep()
    {
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            if (await ReaperKeepsMidSweepReRegistrationOnce())
            {
                return;
            }
        }

        Assert.Fail("the reaper never reported the parked member as kept — it either evicted the just-re-registered member (the #242 symptom) or never captured it in A's sweep");
    }

    private static async Task<bool> ReaperKeepsMidSweepReRegistrationOnce()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var diags = new List<string>();
        await using var fx = MeshServerFixture.Create(
            presenceTimeout: TimeSpan.FromMilliseconds(500), // both raw members go silent long before the 15 s heartbeat cadence, so the sweep is the only liveness judge
            serverDiag: line => { lock (diags) { diags.Add(line); } });
        var server = fx.Server;

        var (cfgA, kpA) = fx.Mint();
        var (cfgB, kpB) = fx.Mint();
        string aId = kpA.Id.ToHex(), bId = kpB.Id.ToHex();

        var presences = new List<MeshPresence>();
        var parked = 0;
        var bReregistered = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        RawControlConn? bSecond = null;
        server.PresenceChanged += p =>
        {
            lock (presences) { presences.Add(p); }

            // This handler runs ON THE REAPER THREAD mid-sweep. Park the sweep at A's eviction while B is still
            // present, re-register B, and release only once the registration has landed — by the time the sweep
            // reaches B, its snapshot entry is provably stale. Every other event merely records: a registration
            // thread must never block here.
            if (p.Joined || p.NodeIdHex != aId || Interlocked.Exchange(ref parked, 1) != 0)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    var (conn, reg, rej) = await ControlClient.RawRegisterAsync(server, kpB, fx.ServerKey.Public, cfgB.Network, "race-b2", CancellationToken.None);
                    if (rej is not null || reg is null)
                    {
                        throw new InvalidOperationException($"B re-registration refused: {rej?.Reason ?? "no Registered reply"}");
                    }

                    bSecond = conn;
                    bReregistered.TrySetResult(null);
                }
                catch (Exception e)
                {
                    bReregistered.TrySetResult(e);
                }
            });

            if (!bReregistered.Task.Wait(TimeSpan.FromSeconds(10))) // parks the reaper thread deliberately — see summary
            {
                bReregistered.TrySetResult(new TimeoutException("B re-registration never landed while the sweep was parked"));
            }
        };

        // A registers first (that puts it first in the sweep), then B; both fall silent.
        var (aConn, aReg, aRej) = await ControlClient.RawRegisterAsync(server, kpA, fx.ServerKey.Public, cfgA.Network, "race-a", cts.Token);
        Assert.Null(aRej);
        Assert.NotNull(aReg);
        var (bConn, bReg, bRej) = await ControlClient.RawRegisterAsync(server, kpB, fx.ServerKey.Public, cfgB.Network, "race-b", cts.Token);
        Assert.Null(bRej);
        Assert.NotNull(bReg);
        await WaitUntilAsync(() => { lock (presences) { return presences.Any(p => p.Joined && p.NodeIdHex == aId) && presences.Any(p => p.Joined && p.NodeIdHex == bId); } });

        // Park → re-register → the sweep's verdict on B: a skip line (guard fired), or a B leave (the #242 symptom,
        // or B simply was not in the captured sweep — a vacuous attempt either way).
        var sawSkip = false;
        var bLeft = false;
        try
        {
            await WaitUntilAsync(() =>
            {
                lock (diags) { sawSkip = diags.Any(l => l.Contains("sweep skipped", StringComparison.Ordinal)); }
                lock (presences) { bLeft = presences.Any(p => !p.Joined && p.NodeIdHex == bId); }
                return sawSkip || bLeft;
            }, 10_000);
        }
        catch (TimeoutException) { /* no verdict on B — the race never engaged */ }

        if (!sawSkip)
        {
            aConn.Dispose();
            bConn.Dispose();
            bSecond?.Dispose();
            return false; // fresh fixture, try again
        }

        Assert.Null(bReregistered.Task.Result); // the parked re-registration must have landed
        Assert.False(bLeft, "the sweep evicted the member that had just re-registered — its fresh entry is gone from the registry (#242)");

        // The fresh registration survives: no departure for B within a window shorter than the presence timeout,
        // so a legitimate reap can never race the assertion.
        await Task.Delay(400, cts.Token);
        lock (presences)
        {
            Assert.False(presences.Any(p => !p.Joined && p.NodeIdHex == bId), "B left the registry after the sweep — the fresh session was evicted by the stale snapshot");
        }

        // B's superseded control socket is closed (by its own re-registration, not the sweep), and the same sweep
        // reaped genuinely-silent A the normal way: removed from presence, EOF on its control socket.
        await ControlClient.ReadUntilClosedAsync(bConn.Tcp, 3_000);
        lock (presences) { Assert.Contains(presences, p => !p.Joined && p.NodeIdHex == aId); }
        await ControlClient.ReadUntilClosedAsync(aConn.Tcp, 3_000);

        // Peers resolve B: a member registering after the sweep receives B in its directory — the FM6 symptom was
        // exactly this entry missing while B still believed it was connected.
        var (cConn, cReg, cRej, _) = await ControlClient.RegisterAsync(fx, "race-c", cts.Token);
        Assert.Null(cRej);
        Assert.NotNull(cReg);
        Assert.Contains(cReg!.Peers, pe => pe.NodeIdHex == bId);

        aConn.Dispose();
        bConn.Dispose();
        bSecond?.Dispose();
        cConn.Dispose();
        return true;
    }

    /// <summary>Regression for a silently dead control loop: ControlSupervisorAsync runs fire-and-forget, so an unhandled
    /// exception while handling a directory frame used to kill it without trace — no more pings (the server then reaps us
    /// as "silent") and nothing ever reconnects. A malformed PeerJoined must cost one clean reconnect instead of the loop.</summary>
    [Fact]
    public async Task Malformed_Directory_Frame_Reconnects_Instead_Of_Killing_Control_Loop()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Minimal fake control server: completes every session handshake (Registered in m2), then pushes one malformed
        // PeerJoined (invalid hex pubkey) over the session and keeps serving — so the node's post-fault reconnect lands on connection #2.
        var fakeServerKey = KeyPair.Generate();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        int connections = 0;
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await listener.AcceptTcpClientAsync(cts.Token); } catch (OperationCanceledException) { return; }
                Interlocked.Increment(ref connections);
                _ = Task.Run(async () => // serve each connection independently: a dead one must not block the next reconnect
                {
                    try
                    {
                        var incoming = await ControlSession.AcceptAsync(c.GetStream(), fakeServerKey.Private, cts.Token); // m1 carries the Register — identity is irrelevant to the fake
                        using var s = await incoming.CompleteAsync(ControlFraming.Serialize(new Registered { AssignedIp = "10.64.9.2", Peers = [], ServerVersion = AppVersion.Current, Subnet = "10.64.9.0/24", DataToken = new string('0', 64) }), cts.Token);
                        await Task.Delay(50, cts.Token); // let the client settle its registration before poisoning it
                        await ControlFraming.WriteAsync(s, new PeerJoined { Peer = new PeerEntry { NodeIdHex = "ab" + new string('c', 30), PubKeyHex = "zz-not-hex", OverlayIp = "10.64.9.9" } }, cts.Token);
                        await Task.Delay(Timeout.Infinite, cts.Token); // hold until the node (correctly) drops it or we cancel
                    }
                    catch { /* client dropped the connection — expected after the bad frame */ }
                    finally { try { c.Dispose(); } catch { } }
                });
            }
        }, CancellationToken.None);

        var kp = KeyPair.Generate();
        using var dummyUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); // data-plane endpoint; this test never sends UDP
        await using var node = new MeshNode(kp, fakeServerKey.Public, LoopbackTun.CreatePair().A, new MeshNode.Options(
            ServerControlTcp: new IPEndPoint(IPAddress.Loopback, port),
            ServerUdp: (IPEndPoint)dummyUdp.Client.LocalEndPoint!,
            NetworkId: "default", Name: "badframe"));

        var lostTcs = new TaskCompletionSource<ControlLinkLost>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkLost += d => { if (d.Reason == "bad-frame") { lostTcs.TrySetResult(d); } };

        try
        {
            await node.StartAsync(cts.Token); // registers against the fake server
            Assert.NotNull(node.OverlayIp);

            // The malformed frame must surface as a link loss with that reason — pre-fix it killed the task silently and this never fired...
            var lost = await lostTcs.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
            Assert.Contains("FormatException", lost.Detail, StringComparison.OrdinalIgnoreCase);

            // ...and a second accepted connection proves the supervisor re-dialed instead of dying.
            await WaitUntilAsync(() => Volatile.Read(ref connections) >= 2, 15_000);
        }
        finally { cts.Cancel(); } // stop the fake's accept loop and its held connections early; the timeout above is the backstop
    }

    [Fact]
    public async Task First_Control_Frame_Is_A_Session_M1_Carrying_The_Register()
    {
        // plan per-client-keys: tap the TCP path through a recording proxy and prove the first outbound frame is the IK
        // handshake's m1 — no plaintext JSON, nothing the network PSK opens, and only the server key reveals the Register
        // inside (TAI64N ‖ padLen ‖ Register JSON ‖ pad) — while registration still succeeds through the proxy.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int proxyPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var firstFrame = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            using var to = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(to.Token); } catch (OperationCanceledException) { return; }
            using (client)
            using (var upstream = new TcpClient())
            {
                await upstream.ConnectAsync(IPAddress.Loopback, fx.Server.TcpPort, to.Token);
                var pumpUp = PumpAndCaptureAsync(client.GetStream(), upstream.GetStream(), firstFrame, to.Token); // node -> server: record the first sealed envelope
                var pumpDown = PumpAndCaptureAsync(upstream.GetStream(), client.GetStream(), null, to.Token);     // server -> node: verbatim
                await Task.WhenAny(pumpUp, pumpDown);
            }
        });

        await using var node = fx.Node(LoopbackTun.CreatePair().A, with: o => o with
        { ServerControlTcp = new IPEndPoint(IPAddress.Loopback, proxyPort) });
        await node.StartAsync(cts.Token); // registration succeeds through the tap
        Assert.NotNull(node.OverlayIp);

        var body = await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token); // m1: Elligator2(e) ‖ enc(s) ‖ enc(payload)
        Assert.NotEqual((byte)'{', body[0]); // no plaintext JSON on the wire
        Assert.True(body.Length >= NoiseIK.Message1Length(13), $"m1 too short ({body.Length} B)"); // 32 + 48 + (TAI64N 12 + padLen 1 + JSON + pad) + 16
        var incoming = ControlSession.Accept(Stream.Null, body, fx.ServerKey.Private); // only the server key authenticates it…
        Assert.Equal(node.NodeIdHex, Identity.Display(Identity.Fingerprint(incoming.RemoteStaticPub))); // …proving the node's static key…
        var register = Assert.IsType<Register>(ControlFraming.Deserialize(incoming.Payload)); // …and carrying the Register
        Assert.Equal(node.NodeIdHex, register.NodeIdHex);
    }

    /// <summary>Copy bytes verbatim from one stream to the other; when <paramref name="firstFrame"/> is given, also
    /// complete it with the first full sealed envelope ([4-byte BE length][box]) seen on this direction.</summary>
    private static async Task PumpAndCaptureAsync(Stream from, Stream to, TaskCompletionSource<byte[]>? firstFrame, CancellationToken ct)
    {
        var buf = new byte[8192];
        List<byte>? seen = firstFrame is null ? null : [];
        while (!ct.IsCancellationRequested)
        {
            int n;
            try { n = await from.ReadAsync(buf, ct); } catch { break; }
            if (n == 0) { break; }
            await to.WriteAsync(buf.AsMemory(0, n), ct);
            if (seen is null || firstFrame!.Task.IsCompleted) { continue; }
            seen.AddRange(new ArraySegment<byte>(buf, 0, n));
            if (seen.Count >= 4)
            {
                int len = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(seen.ToArray());
                if (len > 0 && seen.Count >= 4 + len)
                {
                    firstFrame.TrySetResult(seen.GetRange(4, len).ToArray()); // one sealed [nonce||ciphertext||tag] envelope
                }
            }
        }
    }

    [Fact]
    public async Task Wrong_Server_Key_Is_Dropped_Silently_Instead_Of_Hanging()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create();
        var server = fx.Server;
        RegistrationRefused? refused = null;
        server.RegistrationRefused += r => refused = r;

        // Known client dialing the WRONG server key (an outdated config): m1 does not decrypt, so the server answers nothing and closes.
        var (cfg, kp) = fx.Mint();
        var wrongServer = KeyPair.Generate().Public;
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(server, kp, wrongServer, cfg.Network, "intruder", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej); // closed without a byte
        }

        // Nothing was authenticated, so there is no identity to report — the refusal event is only for authenticated keys.
        await Task.Delay(200, cts.Token);
        Assert.Null(refused);

        // And a MeshNode pointed at it must fail fast instead of hanging in StartAsync.
        await using var node = new MeshNode(kp, wrongServer, LoopbackTun.CreatePair().A,
            new MeshNode.Options(new IPEndPoint(IPAddress.Loopback, server.TcpPort), new IPEndPoint(IPAddress.Loopback, server.UdpPort), NetworkId: cfg.Network, Name: cfg.Name));
        var ex = await Assert.ThrowsAsync<HandshakeRejectedException>(() => node.StartAsync(cts.Token)); // the typed refusal, not a timeout
        Assert.Equal(MeshNode.HandshakeRefusedMessage, ex.Message);
    }

    [Fact]
    public async Task Versions_Are_Exchanged_On_Register()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create();
        var server = fx.Server;
        MeshPresence? joined = null;
        server.PresenceChanged += p => { if (p.Joined) { joined = p; } };

        // Raw client declaring a version: the reply must carry the server's stamp and presence must keep the client's.
        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(server, kp, fx.ServerKey.Public, cfg.Network, "versioned", cts.Token, clientVersion: "2099.1.2.3");
        using (conn)
        {
            Assert.NotNull(reg);
            Assert.Equal(AppVersion.Current, reg!.ServerVersion); // client learns the server build
            await WaitUntilAsync(() => joined is not null);
            Assert.Equal("2099.1.2.3", joined!.Version);       // and the operator sees the client build
        }
    }

    [Fact]
    public async Task Node_Auto_Reconnects_After_Server_Restart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Ephemeral ports — fixed numbers collide with a live idnet instance and with parallel runs. The restarted
        // server must rebind identically (the node dials one address), so it reuses the exact ports learned from server1.
        // One store across both servers: the minted record survives the restart (the production clients.json case).
        var networks = new NetworkStore(null);
        var serverKey = KeyPair.Generate(); // the server static key whose public half the store stamps into configs (production: server-key.json)
        var clients = new ClientStore(null, serverKey.Public);

        var fx1 = MeshServerFixture.Create(networks, clients, serverKey);
        var server1 = fx1.Server;
        int TcpPort = server1.TcpPort, UdpPort = server1.UdpPort;

        var (cfg, kp) = fx1.Mint();
        MeshNode.Options Opts() => new(new IPEndPoint(IPAddress.Loopback, TcpPort), new IPEndPoint(IPAddress.Loopback, UdpPort), NetworkId: cfg.Network, Name: cfg.Name);

        var (tunA, _) = LoopbackTun.CreatePair();
        await using var nodeA = new MeshNode(kp, serverKey.Public, tunA, Opts()); // must stay alive across the server restart
        await nodeA.StartAsync(cts.Token);

        await fx1.DisposeAsync(); // EOF-closes nodeA's control socket -> supervisor reconnect path kicks in

        var presences2 = new List<MeshPresence>();
        await using (var fx2 = MeshServerFixture.Create(networks, clients, serverKey, tcpPort: TcpPort, udpPort: UdpPort))
        {
            fx2.Server.PresenceChanged += p => { lock (presences2) { presences2.Add(p); } };

            // The supervisor must notice the dead link and re-register against the fresh server with no manual intervention.
            await WaitUntilAsync(() => Count(presences2, p => p.Joined && p.NodeIdHex == nodeA.NodeIdHex) == 1, 8_000);
        }

        Assert.NotNull(nodeA.OverlayIp); // still a member of the mesh after reconnecting
    }

    /// <summary>A restarted member resets its session state (new keys/counters), so a peer holding the old CipherState fails every frame silently — AEAD drops are invisible. Here B re-registers with the SAME identity while A still holds the dead session (the server rebinds the member, no PeerLeft reaches A): only stale-session detection can heal traffic.</summary>
    [Fact]
    public async Task Session_Recovers_After_Peer_Restart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90)); // headroom for full-suite starvation; every wait below is condition-bounded and returns as soon as satisfied — assertions unchanged
        await using var fx = MeshServerFixture.Create();
        var server = fx.Server;

        // A gets a short keepalive so stale-session detection (3x) fires in ~2 s instead of the production minute.
        var diagsA = new List<string>();
        var (tunA, obsA) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { KeepaliveInterval = TimeSpan.FromMilliseconds(600), Diag = m => { lock (diagsA) { diagsA.Add(m); } } });

        var (cfgB, kpB) = fx.Mint(); // same identity across the restart — only its session state is recreated
        MeshNode.Options BOpts() => new(new IPEndPoint(IPAddress.Loopback, server.TcpPort), new IPEndPoint(IPAddress.Loopback, server.UdpPort), NetworkId: cfgB.Network, Name: cfgB.Name);
        var (tunB1, obsB1) = LoopbackTun.CreatePair();
        var b1 = new MeshNode(kpB, fx.ServerKey.Public, tunB1, BOpts());

        var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB1.RunAsync((pkt, len, _) => { first.TrySetResult(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b1.StartAsync(cts.Token);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, a, b1);

        // Establish the session: a packet must arrive at B's first incarnation — rewritten until it does, because the first
        // packet rides the lazy handshake and a lost handshake frame is only retried by a later packet (MeshEgressTestSupport).
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsA, [FakeIpv4(b1.OverlayIp!, "pre-restart", src: a.OverlayIp)], () => first.Task.IsCompleted),
            "no packet reached B's first incarnation");
        Assert.Equal("pre-restart", await first.Task); // arrival still asserted exactly

        // Restart B while b1 is still registered: the server rebinds the member to the new connection, so no PeerLeft
        // reaches A — its cached session must be healed by stale-session detection alone.
        var (tunB2, obsB2) = LoopbackTun.CreatePair();
        await using var b2 = new MeshNode(kpB, fx.ServerKey.Public, tunB2, BOpts());
        await b2.StartAsync(cts.Token);

        var recovered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB2.RunAsync((pkt, len, _) => { recovered.TrySetResult(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);

        await b1.DisposeAsync(); // old incarnation gone: A's frames now seal to dead keys toward a closed socket — silence

        string? got = null;
        var deadline = DateTime.UtcNow.AddSeconds(30); // stale teardown (~2 s) + re-handshake, with generous headroom for full-suite CPU starvation (recovery itself is still asserted below)
        for (int i = 0; got is null && DateTime.UtcNow < deadline; i++)
        {
            obsA.Write(FakeIpv4(b2.OverlayIp!, $"recover-{i}", src: a.OverlayIp));
            try { got = await recovered.Task.WaitAsync(TimeSpan.FromMilliseconds(300), cts.Token); } catch (TimeoutException) { }
        }

        Assert.NotNull(got); // traffic to the restarted member flows again with no manual intervention on A...
        Assert.StartsWith("recover-", got);
        lock (diagsA)
        {
            Assert.Contains(diagsA, m => m.Contains("stale")); // ...and it was the stale-session teardown that healed it
        }
    }

    [Fact]
    public async Task Full_Tunnel_Packets_Reach_Gateway_Via_Relay()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        // The gateway registers first so its advertisement is in the client's directory snapshot (as an advertised-gateway mesh member does).
        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        await using var gateway = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });

        var gotEgress = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsGw.RunAsync((pkt, len, _) => { gotEgress.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);
        await gateway.StartAsync(cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true });
        await client.StartAsync(cts.Token);
        // Under full-suite load the advertisement can land after Start returns (the Session_Relay sibling below): wait for it
        // and for the relay to know both endpoints, then rewrite the packet until it lands (MeshEgressTestSupport).
        await WaitUntilAsync(() => client.HasGateway, 20_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gateway);

        // A non-mesh destination must be encrypted toward the advertised gateway and surface on its TUN for NAT egress —
        // the frames go through the server relay like every other data-plane frame.
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [FakeIpv4(IPAddress.Parse("8.8.8.8"), "egress-via-exit", src: client.OverlayIp)], () => gotEgress.Task.IsCompleted),
            "the full-tunnel packet never surfaced on the gateway's TUN");
        Assert.Equal("egress-via-exit", System.Text.Encoding.UTF8.GetString((await gotEgress.Task)[20..]));
    }

    [Fact]
    public async Task Per_Domain_Rules_Steer_Full_Tunnel_Egress_To_Matching_Gateways()
    {
        // Plan exit-node-domain-rules under plan one-routing-table #283, end to end at the mesh level: two advertised
        // gateways + a full-tunnel client whose ONE hook closes over a RoutePolicy and a pre-populated IP→domain map (what
        // the local forwarding resolver feeds in production). Mapped traffic must leave through the row's gateway; unmapped
        // and dead-row-gateway traffic falls through the tail to the default.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        static async Task<(MeshNode Node, ITun Obs, EgressCollector Col)> StartGatewayAsync(MeshServerFixture f, CancellationToken ct)
        {
            var (tunGw, obsGw) = LoopbackTun.CreatePair();
            var col = new EgressCollector();
            _ = obsGw.RunAsync((pkt, len, _) => { col.Record(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, Math.Max(0, len - 20)))); return ValueTask.CompletedTask; }, ct); // the FakeIpv4 payload marker
            var node = f.Node(tunGw, with: o => o with { AdvertiseGateway = true });
            await node.StartAsync(ct);
            return (node, obsGw, col);
        }

        var (gw1, _, col1) = await StartGatewayAsync(fx, cts.Token); // the default exit
        var (gw2, _, col2) = await StartGatewayAsync(fx, cts.Token); // where *.ru should leave

        const string DeadId = "0000000000000000deadbeef00000000"; // a rule gateway that never registers — must fall through
        var domains = new IdNet.Client.Tunnel.IpDomainMap();
        domains.Record("example.ru", [IPAddress.Parse("93.184.216.34")], 60);   // mapped to the RU domain...
        domains.Record("dead.example", [IPAddress.Parse("93.184.216.35")], 60); // ...and one whose rule names a dead gateway

        var policy = new IdNet.Core.Mesh.RoutePolicy(
            [new IdNet.Core.Mesh.RouteRule("r-dead", true, IdNet.Core.Mesh.RouteMatchKind.Domain, "dead\\.example$", IdNet.Core.Mesh.RouteActionKind.Gateway, DeadId),   // first in table order — but its gateway is gone
             new IdNet.Core.Mesh.RouteRule("r-ru", true, IdNet.Core.Mesh.RouteMatchKind.Domain, "example\\.ru$", IdNet.Core.Mesh.RouteActionKind.Gateway, gw2.NodeIdHex)],
            @default: gw1.NodeIdHex);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            RouteFor = policy.Matches, // the Engine's closure shape — the ONE hook
            RouteDefault = policy.DefaultAsDecision,
            DomainsFor = ip => domains.DomainsFor(ip),
        });

        await client.StartAsync(cts.Token);
        // Both gateways must be in the client's directory before any pick can resolve them, and the relay must know every
        // endpoint before a packet can ride it; each packet is then rewritten until its marker lands (MeshEgressTestSupport:
        // a lost handshake or datagram under CI load is a delivery hiccup, not a routing verdict).
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, timeoutMs: 20_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gw1, gw2);

        Assert.True( // rule r-ru -> gw2, NOT the default
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [FakeIpv4(IPAddress.Parse("93.184.216.34"), "mapped-ru", src: client.OverlayIp)], () => col2.Has("mapped-ru")),
            "mapped-ru did not leave through the r-ru gateway");

        Assert.True( // r-dead's gateway is gone -> falls through to the default gw1
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [FakeIpv4(IPAddress.Parse("93.184.216.35"), "dead-rule", src: client.OverlayIp)], () => col1.Has("dead-rule")),
            "dead-rule did not fall through to the default gateway");

        Assert.True( // no rule matches at all -> the default gw1
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [FakeIpv4(IPAddress.Parse("203.0.113.9"), "unmapped", src: client.OverlayIp)], () => col1.Has("unmapped")),
            "unmapped did not leave through the default gateway");

        // And none of it leaked to the wrong gateway:
        Assert.False(col2.Has("dead-rule"));
        Assert.False(col2.Has("unmapped"));
    }

    [Fact]
    public async Task Matched_Rules_Outrank_The_Selected_Gateway_And_Unmatched_Traffic_Follows_It()
    {
        // Plan rules-override-gateway-pick: with a real node selected (gw1), a mapped destination whose rule names gw2 still
        // leaves through gw2; a dead rule gateway and unmapped traffic fall to the selection — never to the policy default gw3.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        static async Task<(MeshNode Node, EgressCollector Col)> StartGatewayAsync(MeshServerFixture f, CancellationToken ct)
        {
            var (tunGw, obsGw) = LoopbackTun.CreatePair();
            var col = new EgressCollector();
            _ = obsGw.RunAsync((pkt, len, _) => { col.Record(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, Math.Max(0, len - 20)))); return ValueTask.CompletedTask; }, ct);
            var node = f.Node(tunGw, with: o => o with { AdvertiseGateway = true });
            await node.StartAsync(ct);
            return (node, col);
        }

        var (gw1, col1) = await StartGatewayAsync(fx, cts.Token); // the Connection-page selection
        var (gw2, col2) = await StartGatewayAsync(fx, cts.Token); // the .ru rule's gateway
        var (gw3, col3) = await StartGatewayAsync(fx, cts.Token); // the persisted default — outranked by the selection

        const string DeadId = "0000000000000000deadbeef00000000";
        var domains = new IdNet.Client.Tunnel.IpDomainMap();
        domains.Record("example.ru", [IPAddress.Parse("93.184.216.34")], 60);
        domains.Record("dead.example", [IPAddress.Parse("93.184.216.35")], 60);
        domains.Record("local.example", [IPAddress.Parse("93.184.216.36")], 60);

        var policy = new IdNet.Core.Mesh.RoutePolicy(
            [new IdNet.Core.Mesh.RouteRule("r-dead", true, IdNet.Core.Mesh.RouteMatchKind.Domain, "dead\\.example$", IdNet.Core.Mesh.RouteActionKind.Gateway, DeadId),
             new IdNet.Core.Mesh.RouteRule("r-ru", true, IdNet.Core.Mesh.RouteMatchKind.Domain, "example\\.ru$", IdNet.Core.Mesh.RouteActionKind.Gateway, gw2.NodeIdHex),
             new IdNet.Core.Mesh.RouteRule("r-local", true, IdNet.Core.Mesh.RouteMatchKind.Domain, "local\\.example$", IdNet.Core.Mesh.RouteActionKind.Local)],
            @default: gw3.NodeIdHex);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gw1.NodeIdHex,
            RouteFor = policy.Matches, // the Engine's closure shape — the ONE hook
            RouteDefault = policy.DefaultAsDecision,
            DomainsFor = ip => domains.DomainsFor(ip),
        });

        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 3, timeoutMs: 20_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gw1, gw2, gw3); // then every packet below is rewritten until its marker lands
        Assert.Equal(gw1.NodeIdHex, client.ActiveGatewayNodeId); // the state read (no destination) still reports the selection

        Task<bool> LeavesThroughAsync(EgressCollector col, IPAddress dst, string marker) =>
            MeshEgressTestSupport.WriteUntilAsync(obsC, [FakeIpv4(dst, marker, src: client.OverlayIp)], () => col.Has(marker));

        Assert.True(await LeavesThroughAsync(col2, IPAddress.Parse("93.184.216.34"), "mapped-ru"), "mapped-ru: the rule's gw2 must beat the selection");
        Assert.True(await LeavesThroughAsync(col1, IPAddress.Parse("93.184.216.35"), "dead-rule"), "dead-rule: a dead rule gateway falls to the selection");
        Assert.True(await LeavesThroughAsync(col1, IPAddress.Parse("93.184.216.36"), "stray-local"), "stray-local: \"local\" never advertises (stray packet) — the selection carries it");
        Assert.True(await LeavesThroughAsync(col1, IPAddress.Parse("203.0.113.9"), "unmapped"), "unmapped: no rule at all — the selection carries it");

        Assert.False(col1.Has("mapped-ru"));
        foreach (var m in new[] { "mapped-ru", "dead-rule", "stray-local", "unmapped" })
        {
            Assert.False(col3.Has(m)); // the default never wins over a live selection
        }
    }

    [Fact]
    public async Task Without_The_Rule_Hook_The_Selected_Gateway_Still_Dominates()
    {
        // No policy hooks on the node at all (the shape of a session without a routing table) = plain selection order: the
        // selection carries traffic a table would otherwise have steered (plan one-routing-table #283).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        static async Task<(MeshNode Node, EgressCollector Col)> StartGatewayAsync(MeshServerFixture f, CancellationToken ct)
        {
            var (tunGw, obsGw) = LoopbackTun.CreatePair();
            var col = new EgressCollector();
            _ = obsGw.RunAsync((pkt, len, _) => { col.Record(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, Math.Max(0, len - 20)))); return ValueTask.CompletedTask; }, ct);
            var node = f.Node(tunGw, with: o => o with { AdvertiseGateway = true });
            await node.StartAsync(ct);
            return (node, col);
        }

        var (gw1, col1) = await StartGatewayAsync(fx, cts.Token);
        var (gw2, col2) = await StartGatewayAsync(fx, cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gw1.NodeIdHex, // no RouteFor hook: nothing steers ahead of the selection
        });

        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, timeoutMs: 20_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gw1, gw2);

        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [FakeIpv4(IPAddress.Parse("93.184.216.34"), "plain-ru", src: client.OverlayIp)], () => col1.Has("plain-ru")),
            "plain-ru did not leave through the selected gateway");
        Assert.False(col2.Has("plain-ru"));
    }

    [Fact]
    public async Task Full_Tunnel_Client_Reaches_Gateway_Via_Session_Relay()
    {
        // Mirrors an exit-role client (`idnet-client-linux --exit-node`) + a full-tunnel member: the client's HsInit/data
        // are sealed under ITS session, the server re-seals them under the gateway's session (plan per-client-keys), and
        // the handshake and egress complete through that relay.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded — assertions unchanged
        await using var fx = MeshServerFixture.Create();

        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        await using var gateway = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });

        var gotEgress = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsGw.RunAsync((pkt, len, _) => { gotEgress.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);
        await gateway.StartAsync(cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true });
        await client.StartAsync(cts.Token);
        // The gateway advertisement rides the directory broadcast — under full-suite load it can land after Start returns; wait for it instead of asserting a mid-flight snapshot.
        await WaitUntilAsync(() => client.HasGateway, 20_000);
        Assert.True(client.HasGateway);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gateway);

        // Sealed handshake + relayed egress: rewritten until it lands — one write could never recover a lost handshake frame,
        // since only a later packet re-initiates it (MeshEgressTestSupport); the payload equality below is unchanged.
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [FakeIpv4(IPAddress.Parse("8.8.8.8"), "egress-via-exit", src: client.OverlayIp)], () => gotEgress.Task.IsCompleted),
            "the full-tunnel packet never surfaced on the gateway's TUN");
        Assert.Equal("egress-via-exit", System.Text.Encoding.UTF8.GetString((await gotEgress.Task)[20..]));
    }

    // ---- the embedded server node as the built-in exit (spec #334; plan server-embedded-exit-node step 2.3) ----------
    // The node ALWAYS advertises the gateway claim, but the effective role is claim && approval (#213): the operator
    // approves the `server` device record in Devices, and until then the node stays a plain member. The two tests below
    // are the two halves of that gate — before the approval there is no exit to reach, and the live approval (no
    // reconnect) turns the very same traffic into egress through the node's TUN.

    /// <summary>The data dir + stores + server fixture the embedded server node runs against — production shape (a real
    /// clients.json inside the dir, so the node's identity + IP lease persist), everything on ephemeral loopback ports.
    /// The caller deletes the dir in its finally. <see cref="MeshServerFixture"/> already carries the production approval
    /// wiring (<c>clients.ClientGatewayApprovalChanged → server.UpdateGatewayApproval</c>, exactly Program.cs), so
    /// <see cref="ClientStore.SetApprovedGateway"/> flips the live directory entry without a reconnect.</summary>
    private static (MeshServerFixture Fx, NetworkStore Networks, ClientStore Clients, string DataDir) StartExitFixture()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), $"idnet-int-exit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        var networks = new NetworkStore(null);
        var serverKey = KeyPair.Generate(); // the server static key whose public half the store stamps into configs (production: server-key.json)
        var clients = new ClientStore(Path.Combine(dataDir, "clients.json"), serverKey.Public);
        var fx = MeshServerFixture.Create(networks, clients, serverKey);
        return (fx, networks, clients, dataDir);
    }

    [Fact]
    public async Task Full_Tunnel_Client_Gets_No_Egress_From_The_Unapproved_Embedded_Node()
    {
        // #334/#213: the embedded node advertises the gateway CLAIM, but its effective role is claim && approval and this
        // device record is not approved yet. The directory entry reaches the client WITHOUT the gateway bit, and non-mesh
        // traffic never arrives at (let alone egresses) the node's TUN. The claim itself is proven by the partner test
        // below, where approving the same node turns this same traffic into egress.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (fx, networks, clients, dataDir) = StartExitFixture();
        try
        {
            await using var _fx = fx;
            var (tunEx, obsEx) = LoopbackTun.CreatePair();
            await using var exit = EmbeddedServerNode.Launch(clients, dataDir, fx.ServerKey.Public, fx.Server.TcpPort, fx.Server.UdpPort,
                tunFactoryOverride: () => tunEx);
            await exit.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
            Assert.True(exit.State.Status == ServerNodeStatus.Up, $"server node did not come up (status {exit.State.Status}, reason '{exit.State.Reason}')");

            var arrivedEgress = 0;
            _ = obsEx.RunAsync((pkt, len, _) => { Interlocked.Increment(ref arrivedEgress); return ValueTask.CompletedTask; }, cts.Token);

            var (tunC, obsC) = LoopbackTun.CreatePair();
            await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true });
            await client.StartAsync(cts.Token);
            await ControlClient.WaitUntilAsync(() => client.GetPeers().Any(p => p.OverlayIp == exit.State.OverlayIp?.ToString()), cts.Token, 8_000); // the node's directory entry reached the client…
            Assert.False(client.HasGateway); // …with no effective gateway role on it — the claim is not approved (#213)

            obsC.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "no-embedded-egress", src: client.OverlayIp)); // non-mesh traffic: nowhere to go
            await Task.Delay(TimeSpan.FromSeconds(2), cts.Token); // grace window — the approved egress lands well under this (partner test)
            Assert.Equal(0, Volatile.Read(ref arrivedEgress)); // nothing reached the node's TUN
        }
        finally
        {
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { /* temp dir is ours; best effort */ }
        }
    }

    [Fact]
    public async Task Full_Tunnel_Client_Egresses_Through_The_Embedded_Node_After_Live_Approval()
    {
        // #334: same node, same traffic as the test above, but the operator approves the `server` record on the LIVE session
        // — SetApprovedGateway → the store's ClientGatewayApprovalChanged → server.UpdateGatewayApproval → directory
        // re-broadcast, exactly the Program.cs wiring. No reconnect: the client's directory view gains the gateway and its
        // non-mesh packet then surfaces on the embedded node's TUN (in production NAT/MASQUERADE would send it out the NIC).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90)); // headroom for full-suite starvation; every wait below is condition-bounded
        var (fx, networks, clients, dataDir) = StartExitFixture();
        try
        {
            await using var _fx = fx;
            var (tunEx, obsEx) = LoopbackTun.CreatePair();
            await using var exit = EmbeddedServerNode.Launch(clients, dataDir, fx.ServerKey.Public, fx.Server.TcpPort, fx.Server.UdpPort,
                tunFactoryOverride: () => tunEx);
            await exit.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
            Assert.True(exit.State.Status == ServerNodeStatus.Up, $"server node did not come up (status {exit.State.Status}, reason '{exit.State.Reason}')");

            var gotEgress = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = obsEx.RunAsync((pkt, len, _) => { gotEgress.TrySetResult(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token); // the FakeIpv4 payload marker

            var (tunC, obsC) = LoopbackTun.CreatePair();
            await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true });
            await client.StartAsync(cts.Token);
            await ControlClient.WaitUntilAsync(() => client.GetPeers().Any(p => p.OverlayIp == exit.State.OverlayIp?.ToString()), cts.Token, 8_000);
            Assert.False(client.HasGateway); // unapproved so far: the claim alone grants nothing

            var clientId = clients.FindByNodeId(exit.NodeIdHex!)!.ClientId;
            clients.SetApprovedGateway(clientId, true); // the operator's live approve — the session is not restarted
            await ControlClient.WaitUntilAsync(() => client.HasGateway, cts.Token, 10_000); // the re-broadcast reached the client's directory

            Assert.True( // sealed handshake + relayed egress, rewritten until it lands (a lost handshake frame is only retried by a later packet — MeshEgressTestSupport)
                await MeshEgressTestSupport.WriteUntilAsync(obsC, [FakeIpv4(IPAddress.Parse("8.8.8.8"), "approved-egress", src: client.OverlayIp)], () => gotEgress.Task.IsCompleted),
                "the approved egress never surfaced on the embedded node's TUN");
            Assert.Equal("approved-egress", await gotEgress.Task); // the payload equality is the assertion
        }
        finally
        {
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { /* temp dir is ours; best effort */ }
        }
    }

    [Fact]
    public async Task Deferred_Tun_Buffers_Until_Attach_Then_Forwards()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (inner, obs) = LoopbackTun.CreatePair(); // 'obs' is the other end of the real device: writes to inner surface there

        var deferred = new DeferredTun("deferred-test");
        var arrived = new List<string>();
        _ = obs.RunAsync((pkt, len, _) => { lock (arrived) { arrived.Add(System.Text.Encoding.UTF8.GetString(pkt[20..len])); } return ValueTask.CompletedTask; }, cts.Token);

        deferred.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "early-1")); // written before attach: buffered, not lost
        deferred.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "early-2"));
        await Task.Delay(100);
        Assert.Empty(arrived); // nothing flows while the device does not exist

        deferred.Attach(inner);              // flushes buffered packets in order, then forwards live
        deferred.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "late-3"));
        await WaitUntilAsync(() => { lock (arrived) { return arrived.Count == 3; } }, 5_000);
        Assert.Equal(new[] { "early-1", "early-2", "late-3" }, arrived.ToArray());

        // Reads delegate through the attached device: a packet from the network side reaches the deferred reader.
        var inbound = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = deferred.RunAsync((pkt, len, _) => { inbound.TrySetResult(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);
        obs.Write(FakeIpv4(IPAddress.Parse("1.1.1.1"), "from-network"));
        Assert.Equal("from-network", await inbound.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token));
    }

    [Fact]
    public async Task ProtectSocket_Hook_Is_Called_For_Data_And_Control_Sockets()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create();
        var server = fx.Server;

        int protectedCount = 0; // Android would call VpnService.protect here (UDP data plane + TCP control)
        var (cfg, kp) = fx.Mint();
        var opts = new MeshNode.Options(new IPEndPoint(IPAddress.Loopback, server.TcpPort), new IPEndPoint(IPAddress.Loopback, server.UdpPort),
            ProtectSocket: _ => { Interlocked.Increment(ref protectedCount); return true; }, NetworkId: cfg.Network, Name: cfg.Name);

        var (tunA, _) = LoopbackTun.CreatePair();
        await using var node = new MeshNode(kp, fx.ServerKey.Public, tunA, opts);


        Assert.True(protectedCount >= 1); // the UDP socket is guarded at construction — before any traffic can flow
        await node.StartAsync(cts.Token);
        Assert.Equal(2, protectedCount);  // ...and the control TCP socket right after it connects out
    }

    [Fact]
    public async Task Force_Reconnect_Triggers_Immediate_Reregistration()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create();
        var server = fx.Server;

        var joins = new List<MeshPresence>();
        server.PresenceChanged += p => { lock (joins) { if (p.Joined) { joins.Add(p); } } }; // genuine joins only (re-registers of a live member don't re-fire it... but our socket close evicts first)

        var (tunA, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tunA);
        await node.StartAsync(cts.Token);

        // The server fires PresenceChanged (the join) only AFTER it sends the register reply, so StartAsync
        // returning does not order the event — wait for it instead of racing it.
        await WaitUntilAsync(() => Count(joins, p => p.NodeIdHex == node.NodeIdHex) >= 1);
        Assert.Equal(1, Count(joins, p => p.NodeIdHex == node.NodeIdHex)); // initial join

        node.ForceReconnect(); // simulates a Wi-Fi -> LTE handover: the supervisor must not wait for its 60 s deadline
        await WaitUntilAsync(() => Count(joins, p => p.NodeIdHex == node.NodeIdHex) >= 2, 8_000);

        Assert.NotNull(node.OverlayIp); // and it came back as a member of the mesh again
    }

    private static int Count<T>(List<T> list, Func<T, bool> pred)
    {
        lock (list)
        {
            return list.Count(pred);
        }
    }
}
