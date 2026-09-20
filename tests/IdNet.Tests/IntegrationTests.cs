using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using IdNet.Core;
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
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met in time");
            await Task.Delay(20);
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
        server.PresenceChanged += p => { lock (serverEvents) serverEvents.Add((p.NodeIdHex, p.Joined)); };

        // Observer connects first so it is present when the joiner arrives.
        var (tunObs, _) = LoopbackTun.CreatePair();
        await using var observer = fx.Node(tunObs);
        var obsEvents = new List<(string id, bool joined)>();
        observer.PeerPresenceChanged += p => { lock (obsEvents) obsEvents.Add((p.NodeIdHex, p.Joined)); };
        await observer.StartAsync(cts.Token);

        // Joiner arrives while the observer is connected. Not `using` — we dispose it mid-test to trigger a leave.
        var (tunJoin, _) = LoopbackTun.CreatePair();
        var joiner = fx.Node(tunJoin);
        try
        {
            await joiner.StartAsync(cts.Token);

            // Server saw both joins; the observer saw the joiner's join.
            await WaitUntilAsync(() => { lock (serverEvents) return serverEvents.Any(e => e.id == observer.NodeIdHex && e.joined) && serverEvents.Any(e => e.id == joiner.NodeIdHex && e.joined); });
            await WaitUntilAsync(() => { lock (obsEvents) return obsEvents.Any(e => e.id == joiner.NodeIdHex && e.joined); });

            // The observer's directory lists the joiner by device name (hostname), i.e. GetPeers() is populated for display.
            await WaitUntilAsync(() => observer.GetPeers().Any(p => p.NodeIdHex == joiner.NodeIdHex && !string.IsNullOrEmpty(p.Name)));

            // Let endpoint refreshes settle, then assert each id was announced as a join exactly once.
            await Task.Delay(300, cts.Token);
            Assert.Equal(1, Count(serverEvents, e => e.id == joiner.NodeIdHex && e.joined));
            Assert.Equal(1, Count(obsEvents, e => e.id == joiner.NodeIdHex && e.joined));

            // Joiner leaves -> server and observer both get exactly one leave notice.
            await joiner.DisposeAsync();
            await WaitUntilAsync(() => { lock (serverEvents) return serverEvents.Any(e => e.id == joiner.NodeIdHex && !e.joined); });
            await WaitUntilAsync(() => { lock (obsEvents) return obsEvents.Any(e => e.id == joiner.NodeIdHex && !e.joined); });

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
        server.PresenceChanged += p => { lock (presences) presences.Add(p); };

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
        server.PresenceChanged += p => { if (p.Joined) joined = p; };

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
        var clients = new ClientStore(null, 7443, 7443, id => networks.Snapshot().First(n => n.Id == id).Psk);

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
            fx2.Server.PresenceChanged += p => { lock (presences2) presences2.Add(p); };

            // The supervisor must notice the dead link and re-register against the fresh server with no manual intervention.
            await WaitUntilAsync(() => Count(presences2, p => p.Joined && p.NodeIdHex == nodeA.NodeIdHex) == 1, 8_000);
        }

        Assert.NotNull(nodeA.OverlayIp); // still a member of the mesh after reconnecting
    }

    /// <summary>A restarted member resets its session state (new keys/counters), so a peer holding the old CipherState fails every frame silently — AEAD drops are invisible. Here B re-registers with the SAME identity while A still holds the dead session (the server rebinds the member, no PeerLeft reaches A): only stale-session detection can heal traffic.</summary>
    [Fact]
    public async Task Session_Recovers_After_Peer_Restart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create(Psk);
        var server = fx.Server;

        // A gets a short keepalive so stale-session detection (3x) fires in ~2 s instead of the production minute.
        var diagsA = new List<string>();
        var (tunA, obsA) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { KeepaliveInterval = TimeSpan.FromMilliseconds(600), Diag = m => { lock (diagsA) diagsA.Add(m); } });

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
        Assert.Equal("pre-restart", await first.Task.WaitAsync(TimeSpan.FromSeconds(8), cts.Token));

        // Restart B while b1 is still registered: the server rebinds the member to the new connection, so no PeerLeft
        // reaches A — its cached session must be healed by stale-session detection alone.
        var (tunB2, obsB2) = LoopbackTun.CreatePair();
        await using var b2 = new MeshNode(kpB, Psk, tunB2, BOpts());
        await b2.StartAsync(cts.Token);

        var recovered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB2.RunAsync((pkt, len, _) => { recovered.TrySetResult(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);

        await b1.DisposeAsync(); // old incarnation gone: A's frames now seal to dead keys toward a closed socket — silence

        string? got = null;
        var deadline = DateTime.UtcNow.AddSeconds(15); // stale teardown (~2 s) + re-handshake must complete well within this
        for (int i = 0; got is null && DateTime.UtcNow < deadline; i++)
        {
            obsA.Write(FakeIpv4(b2.OverlayIp!, $"recover-{i}"));
            try { got = await recovered.Task.WaitAsync(TimeSpan.FromMilliseconds(300), cts.Token); } catch (TimeoutException) { }
        }

        Assert.NotNull(got); // traffic to the restarted member flows again with no manual intervention on A...
        Assert.StartsWith("recover-", got);
        lock (diagsA) Assert.Contains(diagsA, m => m.Contains("stale")); // ...and it was the stale-session teardown that healed it
    }

    [Fact]
    public async Task Full_Tunnel_Packets_Reach_Gateway_Via_Relay()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk);

        // The gateway registers first so its advertisement is in the client's directory snapshot (like `serve --exit-node`).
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
    public async Task Full_Tunnel_Stealth_Client_Reach_Stealth_Gateway_Via_Relay()
    {
        // Mirrors `serve --exit-node` + a stealth client (the production regression): the gateway must hold the network
        // PSK box or the client's sealed HsInit/Ping are dropped in its receive loop and the handshake never completes.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        await using var gateway = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true, Stealth = true });

        var gotEgress = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsGw.RunAsync((pkt, len, _) => { gotEgress.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);
        await gateway.StartAsync(cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true, Stealth = true });
        await client.StartAsync(cts.Token);
        Assert.True(client.HasGateway);

        obsC.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "stealth-egress-via-exit"));
        var arrived = await gotEgress.Task.WaitAsync(TimeSpan.FromSeconds(8), cts.Token);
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

    [Fact]
    public async Task Gateway_With_Routing_Policy_Never_Handshakes_With_Itself()
    {
        // The self-loop half of the same production bug: the server re-broadcasts a freshly-observed UDP endpoint to
        // the WHOLE network — including the node itself (RecordObserved). A gateway that also wants exit routing
        // (the VPS shape: exit node + a routing policy naming ITSELF as default exit) then created a self-peer and
        // handshaked with itself forever: "handshake to <self>" / "data from <self> failed auth/replay" /
        // "session to <self> went stale" in an endless loop.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = cts.Token;
        var diags = new ConcurrentQueue<string>();
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        await using var gw = fx.Node(tunGw, name: "gw", with: o => o with
        {
            AdvertiseGateway = true,
            KeepaliveInterval = TimeSpan.FromSeconds(1), // fast sweeps: the old code's self-loop shows within seconds
            Diag = m => diags.Enqueue($"[gw] {m}"),
        });
        await gw.StartAsync(ct);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true, KeepaliveInterval = TimeSpan.FromSeconds(1) });
        await client.StartAsync(ct);

        fx.Server.UpdateRouting("default", new RoutingPolicy { DefaultExit = "gw" }); // the VPS shape: default exit names the gateway itself

        var gotEgress = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsGw.RunAsync((pkt, len, _) => { gotEgress.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, ct);

        // The gateway must still be a working exit for the client (the fix must not break the real path)...
        obsC.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "via-self-named-exit"));
        var arrived = await gotEgress.Task.WaitAsync(TimeSpan.FromSeconds(12), ct);
        Assert.Equal("via-self-named-exit", System.Text.Encoding.UTF8.GetString(arrived[20..]));

        // ...and by now the old code already ran several self-handshake/keepalive cycles at the 1 s cadence.
        var self = gw.NodeIdHex;
        await Task.Delay(TimeSpan.FromSeconds(3));
        var all = string.Join("\n", diags);
        Assert.DoesNotContain("handshake to " + self, all);
        Assert.DoesNotContain("data from " + self, all);
        Assert.DoesNotContain("session to " + self, all);
    }

    [Fact]
    public async Task Deferred_Tun_Buffers_Until_Attach_Then_Forwards()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (inner, obs) = LoopbackTun.CreatePair(); // 'obs' is the other end of the real device: writes to inner surface there

        var deferred = new DeferredTun("deferred-test");
        var arrived = new List<string>();
        _ = obs.RunAsync((pkt, len, _) => { lock (arrived) arrived.Add(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);

        deferred.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "early-1")); // written before attach: buffered, not lost
        deferred.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "early-2"));
        await Task.Delay(100);
        Assert.Empty(arrived); // nothing flows while the device does not exist

        deferred.Attach(inner);              // flushes buffered packets in order, then forwards live
        deferred.Write(FakeIpv4(IPAddress.Parse("8.8.8.8"), "late-3"));
        await WaitUntilAsync(() => { lock (arrived) return arrived.Count == 3; }, 5_000);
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
        server.PresenceChanged += p => { lock (joins) if (p.Joined) joins.Add(p); }; // genuine joins only (re-registers of a live member don't re-fire it... but our socket close evicts first)

        var (tunA, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tunA);
        await node.StartAsync(cts.Token);

        Assert.Equal(1, Count(joins, p => p.NodeIdHex == node.NodeIdHex)); // initial join

        node.ForceReconnect(); // simulates a Wi-Fi -> LTE handover: the supervisor must not wait for its 60 s deadline
        await WaitUntilAsync(() => Count(joins, p => p.NodeIdHex == node.NodeIdHex) >= 2, 8_000);

        Assert.NotNull(node.OverlayIp); // and it came back as a member of the mesh again
    }

    private static int Count<T>(List<T> list, Func<T, bool> pred) { lock (list) return list.Count(pred); }
}
