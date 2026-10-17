using System.Collections.Concurrent;
using System.Collections.Generic;
using IdNet.Core;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using IdNet.Server;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace IdNet.Tests;

/// <summary>End-to-end: two mesh agents + a coordination server, all in-process over real localhost UDP/TCP,
/// exchanging an encrypted IP packet through loopback TUN devices. Covers both the direct path and forced relay.
/// Every node is a per-client device (web-UI-minted record + node key) — the removed legacy form is gone.</summary>
public class IntegrationTests
{
    private static readonly byte[] Psk = System.Text.Encoding.UTF8.GetBytes("test-mesh-psk-0123456789abcdef"); // fixed test secret (any length)

    /// <summary>A minimal IPv4 header (enough for MeshNode to read the destination) carrying a payload.</summary>
    private static byte[] FakeIpv4(IPAddress dst, string payload)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5 (no options)
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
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

    private static async Task RunDeliveryScenarioAsync(bool forceRelay)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk);

        // Each node gets one end of a loopback TUN pair; the test holds the other end to inject/observe packets.
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB, with: o => o with { ForceRelay = forceRelay });

        // B listens for whatever arrives on its TUN (i.e. the decrypted packet A sent).
        var gotB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { gotB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        // Wait until each side has learned the other's reachable UDP endpoint (server broadcast it after WhoAmI).
        await WaitUntilAsync(() => a.GetEndpointsFor(b.NodeIdHex).Count > 0 && b.GetEndpointsFor(a.NodeIdHex).Count > 0, 8_000);

        // Inject an IP packet into A's TUN destined for B's overlay address.
        var payload = "ping-over-mesh";
        obsA.Write(FakeIpv4(b.OverlayIp!, payload));

        var arrived = await gotB.Task.WaitAsync(TimeSpan.FromSeconds(8), cts.Token);
        Assert.Equal(payload, System.Text.Encoding.UTF8.GetString(arrived[20..])); // same bytes survived encrypt->relay/direct->decrypt
    }

    /// <summary>Split mode with Options.DnsServers: packets to the configured resolver must reach the gateway, packets
    /// to any other external destination must be dropped — otherwise "private DNS" would silently carry all traffic.</summary>
    [Fact]
    public async Task Split_Mode_Routes_Configured_Dns_To_Gateway()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { DnsServers = [IPAddress.Parse("8.8.8.8")] });
        await using var b = fx.Node(tunB, with: o => o with { AdvertiseGateway = true });

        System.Threading.Channels.Channel<byte[]> arrived = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        _ = obsB.RunAsync((pkt, len, _) => { arrived.Writer.TryWrite(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => a.HasGateway && a.GetEndpointsFor(b.NodeIdHex).Count > 0, 8_000);

        obsA.Write(FakeIpv4(IPAddress.Parse("9.9.9.9"), "not-dns-must-be-dropped")); // external but NOT on the dns list
        using var quiet = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => arrived.Reader.WaitToReadAsync(quiet.Token).AsTask()); // the channel must stay silent — the packet was dropped

        obsA.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "dns-query-over-tunnel"));
        using var readTok = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await arrived.Reader.WaitToReadAsync(readTok.Token);
        var got = await arrived.Reader.ReadAsync();
        Assert.Equal("dns-query-over-tunnel", System.Text.Encoding.UTF8.GetString(got[20..])); // the resolver query rode the mesh to the exit node
    }

    [Fact] public Task Delivers_Packet_Direct() => RunDeliveryScenarioAsync(forceRelay: false);
    [Fact] public Task Delivers_Packet_Via_Relay() => RunDeliveryScenarioAsync(forceRelay: true);

    /// <summary>A join/leave is announced once on the server and to every already-connected peer — and endpoint-only
    /// refreshes (server rebroadcasts PeerJoined as addresses are learned) must NOT be mistaken for extra joins.</summary>
    [Fact]
    public async Task Presence_Notifications_Fire_On_Join_And_Leave()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk);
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

            // Let endpoint refreshes settle, then assert each id was announced as a join exactly once.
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

    /// <summary>A node that registers with AdvertiseGateway=true (e.g. the server's embedded exit node) is advertised through the server so other members can see it as an exit (full-tunnel target).</summary>
    [Fact]
    public async Task Gateway_Advertisement_Propagates_Through_Server()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk);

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
        await using var fx = MeshServerFixture.Create(Psk, presenceTimeout: TimeSpan.FromMilliseconds(400));
        var server = fx.Server;

        var presences = new List<MeshPresence>();
        server.PresenceChanged += p => { lock (presences) { presences.Add(p); } };

        // Raw control client (no MeshNode): a minted per-client record, then behave like the heartbeat expects.
        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(server, Identity.Display(kp.Id), kp.Public.ToHex(), Psk, cfg.Network, "raw", cts.Token);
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
        await using var fx = MeshServerFixture.Create(Psk);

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
        await using var fx = MeshServerFixture.Create(Psk);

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
        await using var fx = MeshServerFixture.Create(Psk, presenceTimeout: TimeSpan.FromMilliseconds(500));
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

    /// <summary>Regression for a silently dead control loop: ControlSupervisorAsync runs fire-and-forget, so an unhandled
    /// exception while handling a directory frame used to kill it without trace — no more pings (the server then reaps us
    /// as "silent") and nothing ever reconnects. A malformed PeerJoined must cost one clean reconnect instead of the loop.</summary>
    [Fact]
    public async Task Malformed_Directory_Frame_Reconnects_Instead_Of_Killing_Control_Loop()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Minimal fake control server: answers every Register with a Registered, then pushes one malformed PeerJoined
        // (invalid hex pubkey) and keeps serving — so the node's post-fault reconnect lands on connection #2.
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
                        var s = c.GetStream();
                        await ControlFraming.ReadAsync(s, cts.Token); // Register — identity is irrelevant to the fake
                        await ControlFraming.WriteAsync(s, new Registered { AssignedIp = "10.64.9.2", Peers = [], ServerVersion = AppVersion.Current }, cts.Token);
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
        await using var node = new MeshNode(kp, Psk, LoopbackTun.CreatePair().A, new MeshNode.Options(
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
    public async Task Stealth_Mode_End_To_End_And_Mixed_Mode()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk); // no flag needed — the server auto-detects per connection/datagram

        // Stealth client registers over an encrypted control channel; a raw probe of the first frame must show no JSON.
        await using var node = fx.Node(LoopbackTun.CreatePair().A, with: o => o with { Stealth = true });
        await node.StartAsync(cts.Token); // would throw if the sniffing server failed to open our sealed register

        var box = new StealthBox(StealthBox.DeriveKey(Psk, "idnet-stealth-udp-v1")); // same derivation the node uses for its own datagrams
        Assert.True(box.TryOpen(box.Seal(Wire.Encode(UdpType.Ping, Identity.FromDisplay(node.NodeIdHex), Identity.FromDisplay(node.NodeIdHex), []), 32), out _));

        // A plain client on the same server still works (mixed mode).
        await using var plain = fx.Node(LoopbackTun.CreatePair().A);
        await plain.StartAsync(cts.Token);

        // Stealth node received plain WhoAmI traffic from the server loop fine (dual-parse) — both modes coexist.
        Assert.NotNull(node.OverlayIp);
    }

    [Fact]
    public async Task Wrong_Psk_Gets_Rejected_Instead_Of_Hanging()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk);
        var server = fx.Server;
        RegistrationRefused? refused = null;
        server.RegistrationRefused += r => refused = r;

        // Known client whose MAC was computed from the WRONG key: must get RegisterRejected and see the socket close.
        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(server, Identity.Display(kp.Id), kp.Public.ToHex(), [0xAA], cfg.Network, "intruder", cts.Token);
        var stream = conn.GetStream();
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Contains("PSK", rej!.Reason);
            Assert.Null(await ControlFraming.ReadAsync(stream, cts.Token)); // server closed the connection after rejecting
        }

        await WaitUntilAsync(() => refused is not null); // operator-side visibility of the failed attempt
        Assert.StartsWith("127.0.0.1:", refused!.RemoteAddress);
        Assert.Equal(Identity.Display(kp.Id), refused.NodeIdHex);
        Assert.Equal("intruder", refused.Hostname);

        // And a MeshNode pointed at it must fail fast with that reason instead of hanging in StartAsync.
        await using var node = new MeshNode(kp, [0xAA], LoopbackTun.CreatePair().A,
            new MeshNode.Options(new IPEndPoint(IPAddress.Loopback, server.TcpPort), new IPEndPoint(IPAddress.Loopback, server.UdpPort), NetworkId: cfg.Network, Name: cfg.Name));
        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => node.StartAsync(cts.Token));
        Assert.Contains("rejected", ex.Message);
    }

    [Fact]
    public async Task Versions_Are_Exchanged_On_Register()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk);
        var server = fx.Server;
        MeshPresence? joined = null;
        server.PresenceChanged += p => { if (p.Joined) { joined = p; } };

        // Raw client declaring a version: the reply must carry the server's stamp and presence must keep the client's.
        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(server, Identity.Display(kp.Id), kp.Public.ToHex(), Psk, cfg.Network, "versioned", cts.Token, clientVersion: "2099.1.2.3");
        using (conn)
        {
            Assert.NotNull(reg);
            Assert.Equal(AppVersion.Current, reg!.ServerVersion); // client learns the server build (old servers: null)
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
        var networks = new NetworkStore(null, Psk);
        var clients = new ClientStore(null, networks.Snapshot().Psk);

        var fx1 = MeshServerFixture.Create(networks, clients);
        var server1 = fx1.Server;
        int TcpPort = server1.TcpPort, UdpPort = server1.UdpPort;

        var (cfg, kp) = fx1.Mint();
        MeshNode.Options Opts() => new(new IPEndPoint(IPAddress.Loopback, TcpPort), new IPEndPoint(IPAddress.Loopback, UdpPort), NetworkId: cfg.Network, Name: cfg.Name);

        var (tunA, _) = LoopbackTun.CreatePair();
        await using var nodeA = new MeshNode(kp, Psk, tunA, Opts()); // must stay alive across the server restart
        await nodeA.StartAsync(cts.Token);

        await fx1.DisposeAsync(); // EOF-closes nodeA's control socket -> supervisor reconnect path kicks in

        var presences2 = new List<MeshPresence>();
        await using (var fx2 = MeshServerFixture.Create(networks, clients, tcpPort: TcpPort, udpPort: UdpPort))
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
        await using var fx = MeshServerFixture.Create(Psk);
        var server = fx.Server;

        // A gets a short keepalive so stale-session detection (3x) fires in ~2 s instead of the production minute.
        var diagsA = new List<string>();
        var (tunA, obsA) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { KeepaliveInterval = TimeSpan.FromMilliseconds(600), Diag = m => { lock (diagsA) { diagsA.Add(m); } } });

        var (cfgB, kpB) = fx.Mint(); // same identity across the restart — only its session state is recreated
        MeshNode.Options BOpts() => new(new IPEndPoint(IPAddress.Loopback, server.TcpPort), new IPEndPoint(IPAddress.Loopback, server.UdpPort), NetworkId: cfgB.Network, Name: cfgB.Name);
        var (tunB1, obsB1) = LoopbackTun.CreatePair();
        var b1 = new MeshNode(kpB, Psk, tunB1, BOpts());

        var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB1.RunAsync((pkt, len, _) => { first.TrySetResult(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b1.StartAsync(cts.Token);

        // Establish the session: one packet must arrive at B's first incarnation.
        obsA.Write(FakeIpv4(b1.OverlayIp!, "pre-restart"));
        Assert.Equal("pre-restart", await first.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token)); // arrival still asserted exactly — ceiling only, for starvation

        // Restart B while b1 is still registered: the server rebinds the member to the new connection, so no PeerLeft
        // reaches A — its cached session must be healed by stale-session detection alone.
        var (tunB2, obsB2) = LoopbackTun.CreatePair();
        await using var b2 = new MeshNode(kpB, Psk, tunB2, BOpts());
        await b2.StartAsync(cts.Token);

        var recovered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB2.RunAsync((pkt, len, _) => { recovered.TrySetResult(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);

        await b1.DisposeAsync(); // old incarnation gone: A's frames now seal to dead keys toward a closed socket — silence

        string? got = null;
        var deadline = DateTime.UtcNow.AddSeconds(30); // stale teardown (~2 s) + re-handshake, with generous headroom for full-suite CPU starvation (recovery itself is still asserted below)
        for (int i = 0; got is null && DateTime.UtcNow < deadline; i++)
        {
            obsA.Write(FakeIpv4(b2.OverlayIp!, $"recover-{i}"));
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
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk);

        // The gateway registers first so its advertisement is in the client's directory snapshot (as an advertised-gateway mesh member does).
        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        await using var gateway = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });

        var gotEgress = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsGw.RunAsync((pkt, len, _) => { gotEgress.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);
        await gateway.StartAsync(cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true });
        await client.StartAsync(cts.Token);
        Assert.True(client.HasGateway);

        // A non-mesh destination must be encrypted toward the advertised gateway and surface on its TUN for NAT egress —
        // even though every endpoint here is loopback (direct sends are skipped in favor of relay).
        obsC.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "egress-via-exit"));

        var arrived = await gotEgress.Task.WaitAsync(TimeSpan.FromSeconds(8), cts.Token);
        Assert.Equal("egress-via-exit", System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    [Fact]
    public async Task Per_Domain_Rules_Steer_Full_Tunnel_Egress_To_Matching_Gateways()
    {
        // Plan exit-node-domain-rules, end to end at the mesh level: two advertised gateways + a full-tunnel client whose
        // GatewayCandidatesFor closure reads an ExitRoutingPolicy over a pre-populated IP→domain map (what the local
        // forwarding resolver feeds in production). Mapped traffic must leave through the rule's gateway; unmapped and
        // dead-rule-gateway traffic falls through to the default.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(Psk);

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

        var policy = new IdNet.Client.Tunnel.ExitRoutingPolicy(gw1.NodeIdHex,
            [new IdNet.Client.Tunnel.ExitNodeRule("r-dead", "dead\\.example$", DeadId),   // first in file order — but its gateway is gone
             new IdNet.Client.Tunnel.ExitNodeRule("r-ru", "example\\.ru$", gw2.NodeIdHex)]);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            GatewayCandidatesFor = ip => policy.Candidates(ip is null ? null : domains.DomainsFor(ip)), // the Engine's closure shape
        });

        await client.StartAsync(cts.Token);
        // Both gateways must be in the client's directory before any pick can resolve them.
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, timeoutMs: 8_000);

        async Task<string?> AwaitMarkerAsync(EgressCollector col, string marker)
        {
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline)
            {
                if (col.Has(marker))
                {
                    return marker;
                }

                await Task.Delay(50);
            }
            return null;
        }

        obsC.Write(FakeIpv4(IPAddress.Parse("93.184.216.34"), "mapped-ru")); // rule r-ru -> gw2, NOT the default
        Assert.Equal("mapped-ru", await AwaitMarkerAsync(col2, "mapped-ru"));

        obsC.Write(FakeIpv4(IPAddress.Parse("93.184.216.35"), "dead-rule")); // r-dead's gateway is gone -> falls through to the default gw1
        Assert.Equal("dead-rule", await AwaitMarkerAsync(col1, "dead-rule"));

        obsC.Write(FakeIpv4(IPAddress.Parse("203.0.113.9"), "unmapped"));    // no rule matches at all -> the default gw1
        Assert.Equal("unmapped", await AwaitMarkerAsync(col1, "unmapped"));

        // And none of it leaked to the wrong gateway:
        Assert.False(col2.Has("dead-rule"));
        Assert.False(col2.Has("unmapped"));
    }

    [Fact]
    public async Task Matched_Rules_Outrank_The_Selected_Gateway_And_Unmatched_Traffic_Follows_It()
    {
        // Plan rules-override-gateway-pick: with a real node selected (gw1), a mapped destination whose rule names gw2 still
        // leaves through gw2; a dead rule gateway and unmapped traffic fall to the selection — never to the policy default gw3.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(Psk);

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

        var policy = new IdNet.Client.Tunnel.ExitRoutingPolicy(gw3.NodeIdHex,
            [new IdNet.Client.Tunnel.ExitNodeRule("r-dead", "dead\\.example$", DeadId),
             new IdNet.Client.Tunnel.ExitNodeRule("r-ru", "example\\.ru$", gw2.NodeIdHex),
             new IdNet.Client.Tunnel.ExitNodeRule("r-local", "local\\.example$", IdNet.Client.Tunnel.Gateway.Local)]);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gw1.NodeIdHex,
            GatewayCandidatesFor = ip => policy.Candidates(ip is null ? null : domains.DomainsFor(ip)),
            RuleGatewaysFor = ip => ip is null ? [] : policy.MatchingRuleGateways(domains.DomainsFor(ip)), // the Engine's closure shape
        });

        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 3, timeoutMs: 8_000);
        Assert.Equal(gw1.NodeIdHex, client.ActiveGatewayNodeId); // the state read (no destination) still reports the selection

        async Task<bool> AwaitMarkerAsync(EgressCollector col, string marker)
        {
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline) { if (col.Has(marker)) { return true; } await Task.Delay(50); }
            return false;
        }

        obsC.Write(FakeIpv4(IPAddress.Parse("93.184.216.34"), "mapped-ru"));   // rule → gw2 beats the selection
        Assert.True(await AwaitMarkerAsync(col2, "mapped-ru"));
        obsC.Write(FakeIpv4(IPAddress.Parse("93.184.216.35"), "dead-rule"));   // dead rule gateway → the selection
        Assert.True(await AwaitMarkerAsync(col1, "dead-rule"));
        obsC.Write(FakeIpv4(IPAddress.Parse("93.184.216.36"), "stray-local")); // "local" never advertises (stray packet) → the selection
        Assert.True(await AwaitMarkerAsync(col1, "stray-local"));
        obsC.Write(FakeIpv4(IPAddress.Parse("203.0.113.9"), "unmapped"));      // no rule at all → the selection
        Assert.True(await AwaitMarkerAsync(col1, "unmapped"));

        Assert.False(col1.Has("mapped-ru"));
        foreach (var m in new[] { "mapped-ru", "dead-rule", "stray-local", "unmapped" })
        {
            Assert.False(col3.Has(m)); // the default never wins over a live selection
        }
    }

    [Fact]
    public async Task Without_The_Rule_Hook_The_Selected_Gateway_Still_Dominates()
    {
        // Null RuleGatewaysFor (Android, old hosts) = legacy order: the selection beats even a matching candidate.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(Psk);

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

        var domains = new IdNet.Client.Tunnel.IpDomainMap();
        domains.Record("example.ru", [IPAddress.Parse("93.184.216.34")], 60);
        var policy = new IdNet.Client.Tunnel.ExitRoutingPolicy(gw1.NodeIdHex, [new IdNet.Client.Tunnel.ExitNodeRule("r-ru", "example\\.ru$", gw2.NodeIdHex)]);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gw1.NodeIdHex,
            GatewayCandidatesFor = ip => policy.Candidates(ip is null ? null : domains.DomainsFor(ip)),
        });

        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, timeoutMs: 8_000);

        obsC.Write(FakeIpv4(IPAddress.Parse("93.184.216.34"), "legacy-ru"));
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline && !col1.Has("legacy-ru"))
        {
            await Task.Delay(50);
        }

        Assert.True(col1.Has("legacy-ru"));
        Assert.False(col2.Has("legacy-ru"));
    }

    [Fact]
    public async Task Full_Tunnel_Stealth_Client_Reach_Stealth_Gateway_Via_Relay()
    {
        // Mirrors an exit-role client (`idnet-client-linux --exit-node`) + a stealth full-tunnel member (the production
        // regression): the gateway must hold the network PSK box or the client's sealed HsInit/Ping are dropped in its
        // receive loop and the handshake never completes.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45)); // headroom for full-suite starvation; every wait below is condition-bounded — assertions unchanged
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        await using var gateway = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true, Stealth = true });

        var gotEgress = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsGw.RunAsync((pkt, len, _) => { gotEgress.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);
        await gateway.StartAsync(cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true, Stealth = true });
        await client.StartAsync(cts.Token);
        // The gateway advertisement rides the directory broadcast — under full-suite load it can land after Start returns; wait for it instead of asserting a mid-flight snapshot.
        await WaitUntilAsync(() => client.HasGateway, 20_000);
        Assert.True(client.HasGateway);

        obsC.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "stealth-egress-via-exit"));
        var arrived = await gotEgress.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token); // sealed handshake + relayed egress — ceiling only; payload equality below unchanged
        Assert.Equal("stealth-egress-via-exit", System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    [Fact]
    public async Task Full_Tunnel_Plain_Client_Reach_Stealth_Gateway_Via_Relay()
    {
        // Mixed modes: a stealth-off client sends plain; the stealth-capable gateway must mirror plain (a stealth-off
        // node only parses boxes, it never seals — the client's wire stays plain end to end).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        await using var gateway = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true, Stealth = true });

        var gotEgress = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsGw.RunAsync((pkt, len, _) => { gotEgress.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);
        await gateway.StartAsync(cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true });
        await client.StartAsync(cts.Token);
        Assert.True(client.HasGateway);

        obsC.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "plain-egress-via-exit"));
        var arrived = await gotEgress.Task.WaitAsync(TimeSpan.FromSeconds(8), cts.Token);
        Assert.Equal("plain-egress-via-exit", System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    [Fact]
    public async Task Full_Tunnel_Stealth_Client_Reach_Plain_Gateway_Via_Relay()
    {
        // The production "global-vps unreachable" regression: a stealth client seals its HsInit; the stealth-off
        // gateway must still OPEN it (every member holds the PSK box — parse always, seal only when stealth is on).
        // Before the fix the gateway held no box, dropped the sealed HsInit, and the exit sat "unreachable" while the
        // client re-initiated the handshake forever.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        await using var gateway = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });

        var gotEgress = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsGw.RunAsync((pkt, len, _) => { gotEgress.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);
        await gateway.StartAsync(cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true, Stealth = true });
        await client.StartAsync(cts.Token);
        Assert.True(client.HasGateway);

        obsC.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "stealth-client-to-plain-exit"));
        var arrived = await gotEgress.Task.WaitAsync(TimeSpan.FromSeconds(8), cts.Token);
        Assert.Equal("stealth-client-to-plain-exit", System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    // ---- the embedded exit node (plan server-embedded-exit-node step 2.3) -------------------------------------

    /// <summary>A scripted DoH provider for the embedded exit's mesh-DNS test seam: NOERROR/A for every query, with the
    /// requests recorded (the forwarding evidence). No real provider is ever contacted — the GatewayDohDnsTests idiom.</summary>
    private sealed class ScriptedDoh : HttpMessageHandler
    {
        private static readonly IPAddress ProviderAnswer = IPAddress.Parse("93.184.216.34");
        public List<byte[]> Queries { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            lock (Queries)
            {
                Queries.Add(body);
            }

            if (DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out _))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, true, 45, ProviderAnswer))
                    { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") } },
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        }
    }

    /// <summary>An unused UDP port on loopback: bind-then-close (the GatewayDohDnsTests idiom — the component binds it moments later).</summary>
    private static int TakeFreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!)!.Port;
    }

    /// <summary>A raw DNS query against the embedded exit's test listener (the GatewayDnsComponentTests idiom): one A query, the parsed response.</summary>
    private static async Task<(int Rcode, List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> Answers)> DnsQueryAsync(int port, string name)
    {
        using var udp = new UdpClient();
        const ushort id = 0xBEEF;
        await udp.SendAsync(DnsWire.BuildQuery(id, name, DnsWire.TypeA), new IPEndPoint(IPAddress.Loopback, port));
        var recv = await udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(DnsWire.TryParseResponse(recv.Buffer, out _, out var rcode, out _, out var answers), $"unparseable DNS response for '{name}'");
        return (rcode, answers);
    }

    /// <summary>The data dir + stores + server fixture the embedded exit node runs against — production shape (a real
    /// clients.json inside the dir, so the exit's identity + IP lease persist), everything on ephemeral loopback ports.
    /// The caller deletes the dir in its finally.</summary>
    private static (MeshServerFixture Fx, NetworkStore Networks, ClientStore Clients, string DataDir) StartExitFixture()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), $"idnet-int-exit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        var networks = new NetworkStore(null, ControlClient.PskDefault);
        var clients = new ClientStore(Path.Combine(dataDir, "clients.json"), networks.Snapshot().Psk);
        var fx = MeshServerFixture.Create(networks, clients);
        return (fx, networks, clients, dataDir);
    }

    [Fact]
    public async Task Full_Tunnel_Client_Egresses_Through_The_Embedded_Exit_Node_Over_The_Relay()
    {
        // Mirrors Full_Tunnel_Stealth_Client_Reach_Stealth_Gateway_Via_Relay with the EMBEDDED exit as the gateway
        // (plan server-embedded-exit-node step 2.3): a full-tunnel client with no exit preference sends non-mesh
        // traffic — client → server public socket → relay → loopback data-link → embedded node → (its TUN, where
        // NAT/MASQUERADE would send it out the host's NIC in production). The launch is unconditional in Program.cs;
        // the seams here only stand in for the host routing CI must never touch.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (fx, networks, clients, dataDir) = StartExitFixture();
        try
        {
            await using var _fx = fx;
            var (tunEx, obsEx) = LoopbackTun.CreatePair();
            await using var exit = EmbeddedExitNode.Launch(clients, dataDir, networks, fx.Server.TcpPort, fx.Server.UdpPort,
                tunFactoryOverride: () => tunEx,
                dnsFactoryOverride: peers => new GatewayDns("https://doh.test/dns-query", peers, TakeFreeUdpPort(), dohFactory: (url, diag) =>
                    new DohClient(url, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, diag)),
                dnsBindOverride: () => IPAddress.Loopback);
            await exit.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
            Assert.True(exit.State.Status == ExitNodeStatus.Up, $"exit node did not come up (status {exit.State.Status}, reason '{exit.State.Reason}')");

            var gotEgress = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = obsEx.RunAsync((pkt, len, _) => { gotEgress.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

            var (tunC, obsC) = LoopbackTun.CreatePair();
            await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true, Stealth = true });
            await client.StartAsync(cts.Token);
            Assert.True(client.HasGateway); // the embedded exit's directory entry (the gateway role) reached the client

            obsC.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "embedded-exit-egress"));
            var arrived = await gotEgress.Task.WaitAsync(TimeSpan.FromSeconds(8), cts.Token);
            Assert.Equal("embedded-exit-egress", System.Text.Encoding.UTF8.GetString(arrived[20..])); // non-mesh egress left through the embedded exit
        }
        finally
        {
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { /* temp dir is ours; best effort */ }
        }
    }

    [Fact]
    public async Task Embedded_Exit_Answers_The_Mesh_Zone_And_Forwards_Foreign_Names_Over_Scripted_Doh()
    {
        // The *.idnet zone is answered from the EMBEDDED node's own directory view — the runner hands its live
        // node.GetPeers() to the GatewayDns test seam, so the client registered below resolves by name through the
        // real directory wiring (no scripted peer list). A foreign name forwards to the scripted DoH provider.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (fx, networks, clients, dataDir) = StartExitFixture();
        try
        {
            await using var _fx = fx;

            // The client registers FIRST: the zone query below proves the exit node's live view picked it up (via its
            // registration snapshot — the exit joins second).
            var (tunC, _) = LoopbackTun.CreatePair();
            await using var client = fx.Node(tunC, name: "alice");
            await client.StartAsync(cts.Token);
            Assert.NotNull(client.OverlayIp);

            var scripted = new ScriptedDoh();
            var dnsPort = TakeFreeUdpPort();
            var (tunEx, _) = LoopbackTun.CreatePair();
            await using var exit = EmbeddedExitNode.Launch(clients, dataDir, networks, fx.Server.TcpPort, fx.Server.UdpPort,
                tunFactoryOverride: () => tunEx,
                dnsFactoryOverride: peers => new GatewayDns("https://doh.test/dns-query", peers, dnsPort, dohFactory: (url, diag) =>
                    new DohClient(url, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, diag, scripted)),
                dnsBindOverride: () => IPAddress.Loopback);
            await exit.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
            Assert.True(exit.State.Status == ExitNodeStatus.Up, $"exit node did not come up (status {exit.State.Status}, reason '{exit.State.Reason}')");

            // The zone: <device>.<network>.idnet answered from the embedded node's live directory view.
            var (zoneRc, zoneAnswers) = await DnsQueryAsync(dnsPort, "alice.default.idnet");
            Assert.Equal(DnsWire.RcodeNoError, zoneRc);
            Assert.Equal(client.OverlayIp, Assert.Single(zoneAnswers).A);

            // A foreign name rides the same listener out to the (scripted) provider — the full forwarding stack.
            var (foreignRc, foreignAnswers) = await DnsQueryAsync(dnsPort, "www.example.com");
            Assert.Equal(DnsWire.RcodeNoError, foreignRc);
            Assert.Equal(IPAddress.Parse("93.184.216.34"), Assert.Single(foreignAnswers).A);
            lock (scripted.Queries)
            {
                Assert.Single(scripted.Queries); // exactly ONE provider round-trip — the zone answer never touched it
            }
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
        await using var fx = MeshServerFixture.Create(Psk);
        var server = fx.Server;

        int protectedCount = 0; // Android would call VpnService.protect here (UDP data plane + TCP control)
        var (cfg, kp) = fx.Mint();
        var opts = new MeshNode.Options(new IPEndPoint(IPAddress.Loopback, server.TcpPort), new IPEndPoint(IPAddress.Loopback, server.UdpPort),
            ProtectSocket: _ => { Interlocked.Increment(ref protectedCount); return true; }, NetworkId: cfg.Network, Name: cfg.Name);

        var (tunA, _) = LoopbackTun.CreatePair();
        await using var node = new MeshNode(kp, Psk, tunA, opts);

        Assert.True(protectedCount >= 1); // the UDP socket is guarded at construction — before any traffic can flow
        await node.StartAsync(cts.Token);
        Assert.Equal(2, protectedCount);  // ...and the control TCP socket right after it connects out
    }

    [Fact]
    public async Task Force_Reconnect_Triggers_Immediate_Reregistration()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk);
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
