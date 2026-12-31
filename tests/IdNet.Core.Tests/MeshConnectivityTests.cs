using System.Collections.Concurrent;
using System.Net;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using System.Net.Sockets;
using Xunit;

namespace IdNet.Tests;

public class MeshConnectivityTests
{

    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    /// <summary>Spec #639: a minimal IPv6 header (version 6, no extension headers) from <paramref name="src"/> to
    /// <paramref name="dst"/> carrying the payload — the v6 twin of <see cref="FakeIpv4"/>. The source is the sending
    /// node's own overlay IPv6: receivers drop sources the sending peer may not use (InboundSourcePolicy's v6 branch).</summary>
    private static byte[] FakeIpv6(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[40 + payload.Length];
        pkt[0] = 0x60;
        if (src is not null)
        {
            src.GetAddressBytes().CopyTo(pkt.AsSpan(8, 16));
        }

        dst.GetAddressBytes().CopyTo(pkt.AsSpan(24, 16));
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(40));
        return pkt;
    }

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 20_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Two_Nodes_Can_Communicate_Via_Relay()
    {
        // Relay-only data plane: every client<->client frame crosses the server, so its relayed= counter steps for every
        // single packet in either direction — there is no other path a packet could have taken.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB);

        var receivedByA = new ConcurrentQueue<string>();
        var receivedByB = new ConcurrentQueue<string>();
        _ = obsA.RunAsync((pkt, len, _) => { receivedByA.Enqueue(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.Enqueue(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        await WaitUntilAsync(() => fx.RelayReady(a, b));

        // The first packet also carries the handshake (HsInit + HsReply): at least three relayed frames.
        var beforeFirst = fx.Server.UdpRelayedCount;
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
            obsA, [FakeIpv4(b.OverlayIp!, "relay-test", src: a.OverlayIp)],
            () => receivedByB.Contains("relay-test")));
        await WaitUntilAsync(() => fx.Server.UdpRelayedCount >= beforeFirst + 3);

        for (int i = 0; i < 5; i++)
        {
            var toB = $"a-to-b-{i}";
            var before = fx.Server.UdpRelayedCount;
            Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
                obsA, [FakeIpv4(b.OverlayIp!, toB, src: a.OverlayIp)],
                () => receivedByB.Contains(toB)));
            await WaitUntilAsync(() => fx.Server.UdpRelayedCount > before); // this packet went through the server relay

            var toA = $"b-to-a-{i}";
            before = fx.Server.UdpRelayedCount;
            Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
                obsB, [FakeIpv4(a.OverlayIp!, toA, src: b.OverlayIp)],
                () => receivedByA.Contains(toA)));
            await WaitUntilAsync(() => fx.Server.UdpRelayedCount > before); // ... and so did the reply direction
        }

        Assert.True(fx.Server.UdpRelayedCount - beforeFirst >= 3 + 10, $"relayed delta {fx.Server.UdpRelayedCount - beforeFirst} < 13 frames sent");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Three_Nodes_All_To_All_Connectivity()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        var (tunC, obsC) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA, name: "node-a");
        await using var b = fx.Node(tunB, name: "node-b");
        await using var c = fx.Node(tunC, name: "node-c");

        var receivedByA = new ConcurrentDictionary<string, byte>();
        var receivedByB = new ConcurrentDictionary<string, byte>();
        var receivedByC = new ConcurrentDictionary<string, byte>();

        _ = obsA.RunAsync((pkt, len, _) => { receivedByA.TryAdd(System.Text.Encoding.UTF8.GetString(pkt[20..len]), 0); return ValueTask.CompletedTask; }, cts.Token);
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.TryAdd(System.Text.Encoding.UTF8.GetString(pkt[20..len]), 0); return ValueTask.CompletedTask; }, cts.Token);
        _ = obsC.RunAsync((pkt, len, _) => { receivedByC.TryAdd(System.Text.Encoding.UTF8.GetString(pkt[20..len]), 0); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await c.StartAsync(cts.Token);

        await WaitUntilAsync(() => fx.RelayReady(a, b, c), 20_000);

        var aToB = FakeIpv4(b.OverlayIp!, "a-to-b", src: a.OverlayIp);
        var aToC = FakeIpv4(c.OverlayIp!, "a-to-c", src: a.OverlayIp);
        var bToA = FakeIpv4(a.OverlayIp!, "b-to-a", src: b.OverlayIp);
        var bToC = FakeIpv4(c.OverlayIp!, "b-to-c", src: b.OverlayIp);
        var cToA = FakeIpv4(a.OverlayIp!, "c-to-a", src: c.OverlayIp);
        var cToB = FakeIpv4(b.OverlayIp!, "c-to-b", src: c.OverlayIp);

        var delivered = await Task.WhenAll(
            MeshEgressTestSupport.WriteUntilAsync(obsA, [aToB, aToC],
                () => receivedByB.ContainsKey("a-to-b") && receivedByC.ContainsKey("a-to-c")),
            MeshEgressTestSupport.WriteUntilAsync(obsB, [bToA, bToC],
                () => receivedByA.ContainsKey("b-to-a") && receivedByC.ContainsKey("b-to-c")),
            MeshEgressTestSupport.WriteUntilAsync(obsC, [cToA, cToB],
                () => receivedByA.ContainsKey("c-to-a") && receivedByB.ContainsKey("c-to-b")));
        Assert.True(delivered.All(x => x), "not every directed pair delivered its marker");

        Assert.True(receivedByA.ContainsKey("b-to-a"), "b-to-a missing");
        Assert.True(receivedByA.ContainsKey("c-to-a"), "c-to-a missing");
        Assert.True(receivedByB.ContainsKey("a-to-b"), "a-to-b missing");
        Assert.True(receivedByB.ContainsKey("c-to-b"), "c-to-b missing");
        Assert.True(receivedByC.ContainsKey("a-to-c"), "a-to-c missing");
        Assert.True(receivedByC.ContainsKey("b-to-c"), "b-to-c missing");
    }

    /// <summary>Spec #639 AC 2: a v6 packet from member A to member B's overlay v6 traverses the session/relay and
    /// arrives at B's TUN — delivered and decrypted. The envelope and session layers are family-agnostic (no wire
    /// change): the packet rides the same relay path as the v4 traffic above, demuxed by the destination's version
    /// nibble on both ends.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Two_Nodes_Communicate_Over_V6_Via_Relay()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB);

        // Both nodes registered against the dual-stack server: each holds a /128 overlay IPv6 beside its v4 address.
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => a.OverlayIpv6 is not null && b.OverlayIpv6 is not null && fx.RelayReady(a, b));

        var receivedByB = new ConcurrentQueue<string>();
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.Enqueue(System.Text.Encoding.UTF8.GetString(pkt[40..len])); return ValueTask.CompletedTask; }, cts.Token);

        var before = fx.Server.UdpRelayedCount;
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
            obsA, [FakeIpv6(b.OverlayIpv6!, "v6-relay-test", src: a.OverlayIpv6)],
            () => receivedByB.Contains("v6-relay-test")));

        // The marker arrived DEcrypted at B's TUN — and it crossed the relay like every v4 packet does.
        Assert.True(fx.Server.UdpRelayedCount > before, "the v6 packet never crossed the server relay");

        // …and the reply direction works over v6 too: B answers A's overlay v6.
        var receivedByA = new ConcurrentQueue<string>();
        _ = obsA.RunAsync((pkt, len, _) => { receivedByA.Enqueue(System.Text.Encoding.UTF8.GetString(pkt[40..len])); return ValueTask.CompletedTask; }, cts.Token);
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
            obsB, [FakeIpv6(a.OverlayIpv6!, "v6-reply", src: b.OverlayIpv6)],
            () => receivedByA.Contains("v6-reply")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Node_Joins_Later_And_Communicates()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA, name: "early-node");
        await a.StartAsync(cts.Token);

        await WaitUntilAsync(() => fx.RelayReady(a));

        await using var b = fx.Node(tunB, name: "late-node");

        var receivedByB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await b.StartAsync(cts.Token);

        await WaitUntilAsync(() => fx.RelayReady(a, b));

        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
            obsA, [FakeIpv4(b.OverlayIp!, "welcome-newcomer", src: a.OverlayIp)],
            () => receivedByB.Task.IsCompleted));

        var arrived = await receivedByB.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.Equal("welcome-newcomer", System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Bidirectional_Traffic_Works()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB);

        var receivedByA = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedByB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = obsA.RunAsync((pkt, len, _) => { receivedByA.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        await WaitUntilAsync(() => fx.RelayReady(a, b));

        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
            obsA, [FakeIpv4(b.OverlayIp!, "ping", src: a.OverlayIp)],
            () => receivedByB.Task.IsCompleted));
        var atB = await receivedByB.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.Equal("ping", System.Text.Encoding.UTF8.GetString(atB[20..]));

        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
            obsB, [FakeIpv4(a.OverlayIp!, "pong", src: b.OverlayIp)],
            () => receivedByA.Task.IsCompleted));
        var atA = await receivedByA.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.Equal("pong", System.Text.Encoding.UTF8.GetString(atA[20..]));
    }

    /// <summary>Repro of the reported contradiction (Android "this device" target with ZERO app rules): a packet whose
    /// destination is a mesh member's overlay IP must still reach the peer even when the session's frozen default target is
    /// "local". The engine resolves overlay destinations through the peer index BEFORE any routing walk
    /// (<c>MeshNode.OnTunPacketAsync</c> checks <c>_ipToNode</c> first), so the unmatched-traffic target never touches mesh
    /// traffic. This pins that guarantee as an executable regression next to the AppsOnlyVpn on-device path, which is the only
    /// place a target can exclude an app from the tunnel (and thereby from the mesh) on Android.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mesh_Delivers_Under_The_This_Device_Default_Target()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        // A: full tunnel with the "this device" default frozen at connect and NO app rules (no RouteFor, no PacketAppFor).
        await using var a = fx.Node(tunA, with: o => o with
        {
            FullTunnel = true,
            RouteDefault = () => new RouteDecision(RouteActionKind.Local, null, null),
        });
        await using var b = fx.Node(tunB);

        var gotB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { gotB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, a, b);

        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(
                obsA, [FakeIpv4(b.OverlayIp!, "mesh-under-local-target", src: a.OverlayIp)],
                () => gotB.Task.IsCompleted),
            "mesh delivery broke under the 'this device' default target — the engine must resolve overlay peers before the routing tail");
        var arrived = await gotB.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.Equal("mesh-under-local-target", System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reserved_Udp_Types_4_And_5_Are_Dropped_At_The_Server_And_The_Network_Keeps_Working()
    {
        // Types 4/5 were the retired plaintext peer-to-peer Ping/Pong; an old peer may still emit them. Spec #329:
        // the server's Wire.TryParse rejects type bytes it does not define, so the relay drops such datagrams at the
        // session plane (counted in dropped=) and never re-seals or forwards them; the member's data plane and the
        // server UDP loop must stay intact.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150)); // #628: the drop loop and the delivery wait below each carry a 40 s budget — the cts must outlast their sum plus startup
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB);

        var receivedByB = new ConcurrentQueue<string>();
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.Enqueue(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => fx.RelayReady(a, b));

        // A third, raw member emits them under its own session (the only datagrams the server opens).
        var (c, cReg, _, cKp) = await ControlClient.RegisterAsync(fx, "old-peer", cts.Token);
        using var _c = c;
        Assert.NotNull(cReg);
        var bId = Identity.FromDisplay(b.NodeIdHex);
        using var sock = new UdpClient();
        var serverEp = new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort);
        var before = fx.Server.UdpRelayedCount;
        var droppedBefore = fx.Server.UdpDroppedCount;
        var dropDeadline = DateTime.UtcNow.AddSeconds(40); // #628: 40 s (was 20 s) — the server's UDP drop accounting rides the thread pool; a storm-stalled loop delays the count past the old budget
        while (fx.Server.UdpDroppedCount < droppedBefore + 2)
        {
            if (DateTime.UtcNow >= dropDeadline)
            {
                throw new TimeoutException("the reserved datagrams were not dropped in time");
            }

            await sock.SendAsync(c.SealDatagram((UdpType)4, cKp.Id, bId, [1, 2, 3]), serverEp, cts.Token);
            await sock.SendAsync(c.SealDatagram((UdpType)5, cKp.Id, bId, []), serverEp, cts.Token);
            await Task.Delay(200, cts.Token); // re-send pacing between drop attempts — a documented margin beat (the loop is an active retry, not a passive wait)
        }
        Assert.Equal(before, fx.Server.UdpRelayedCount); // neither was relayed to b

        // Issue #628: 40 s (was the 20 s default) — the post-drop relay of the "network keeps working" packet rides the
        // thread pool, and a storm-stalled relay can hold it past the default (observed: returned false); the timeout
        // only bounds how long a real routing defect takes to surface, the claim (the marker arrives) is unchanged.
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
            obsA, [FakeIpv4(b.OverlayIp!, "after-reserved", src: a.OverlayIp)],
            () => receivedByB.Contains("after-reserved"), TimeSpan.FromSeconds(40)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Relaying_To_A_Closed_Client_Port_Does_Not_Stop_The_Server_Udp_Loop()
    {
        // Every data-plane frame crosses the relay, so a restarted client's OLD port routinely receives relayed frames until
        // its next WhoAmI. Windows answers that send with an ICMP port-unreachable reported as WSAECONNRESET on the server
        // socket's NEXT receive — that must not end the relay loop for the whole network. Raw members drive it: only a
        // member's own session can move its relay target (plan per-client-keys), so the "restarted" member probes itself.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var (a, aReg, _, aKp) = await ControlClient.RegisterAsync(fx, "sender", cts.Token);
        using var _a = a;
        var (b, bReg, _, bKp) = await ControlClient.RegisterAsync(fx, "restarted", cts.Token);
        using var _b = b;
        Assert.NotNull(aReg);
        Assert.NotNull(bReg);

        // Point the relay at a port that then closes — what a client restart on a new port leaves behind.
        var serverEp = new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort);
        var bNode = Identity.Display(bKp.Id);
        string deadEp;
        using (var gone = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            deadEp = gone.Client.LocalEndPoint!.ToString()!;
            await gone.SendAsync(b.SealDatagram(UdpType.WhoAmI, bKp.Id, [], []), serverEp, cts.Token);
            await gone.ReceiveAsync(cts.Token); // the WhoAmIResp — the server has taken the probe's source as b's relay target
        }
        await WaitUntilAsync(() => fx.Server.SnapshotMembers().Any(m => m.NodeIdHex == bNode && m.ObservedUdp == deadEp));

        using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var before = fx.Server.UdpRelayedCount;
        await sender.SendAsync(a.SealDatagram(UdpType.Data, aKp.Id, bKp.Id, [1, 2, 3]), serverEp, cts.Token); // relayed onto the closed port
        await WaitUntilAsync(() => fx.Server.UdpRelayedCount > before);

        // The UDP loop must still answer: a fresh WhoAmI gets its (sealed) WhoAmIResp.
        UdpReceiveResult? answer = null;
        var answerDeadline = DateTime.UtcNow.AddSeconds(20);
        var receive = sender.ReceiveAsync(cts.Token).AsTask();
        while (answer is null && DateTime.UtcNow < answerDeadline)
        {
            await sender.SendAsync(a.SealDatagram(UdpType.WhoAmI, aKp.Id, [], []), serverEp, cts.Token);
            try
            {
                answer = await receive.WaitAsync(TimeSpan.FromMilliseconds(200), cts.Token);
            }
            catch (TimeoutException) { }
        }
        Assert.NotNull(answer);
        Assert.True(a.TryOpenDatagram(answer.Value.Buffer, out var parsed));
        Assert.Equal(UdpType.WhoAmIResp, parsed.Type);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Large_Packet_Transfer()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB);

        var receivedByB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        await WaitUntilAsync(() => fx.RelayReady(a, b));

        var largePayload = new string('X', 1200);
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
            obsA, [FakeIpv4(b.OverlayIp!, largePayload, src: a.OverlayIp)],
            () => receivedByB.Task.IsCompleted));

        var arrived = await receivedByB.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.Equal(largePayload, System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Yielding_Responder_Delivers_The_Packets_It_Queued()
    {
        // #431: simultaneous open — both peers start a handshake at the same moment. The tie-break in OnHandshakeInit
        // makes the LOWER static key the responder: it yields its own initiator side, installs the responder keys and
        // answers HsReply. N (a real MeshNode, lower key) has queued a packet for M when M's HsInit arrives — after
        // the reply N must drain that queue, or the first packet of a flow (a TCP SYN, a DNS query) strands until
        // some later handshake N initiates itself. M is a raw member the test drives: it answers N's relayed HsInit
        // with its own HsInit, completes on the HsReply, and the queued packet must ride the next relayed Data frame.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        // The responder is the node with the LOWER static key: mint two records and hand the lower public key to the
        // MeshNode, the higher one to the raw member.
        var (cfg1, kp1) = fx.Mint("yielding-node");
        var (cfg2, kp2) = fx.Mint("queued-peer");
        var (cfgN, kpN, cfgM, kpM) = kp1.Public.AsSpan().SequenceCompareTo(kp2.Public) <= 0
            ? (cfg1, kp1, cfg2, kp2)
            : (cfg2, kp2, cfg1, kp1);

        var (tunN, obsN) = LoopbackTun.CreatePair();
        await using var n = new MeshNode(kpN, Convert.FromHexString(cfgN.ServerPubHex), tunN, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
            NetworkId: cfgN.Network, Name: cfgN.Name));
        await n.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, n), 15_000);

        var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kpM, Convert.FromHexString(cfgM.ServerPubHex), cfgM.Network, "queued-peer", cts.Token);
        Assert.NotNull(reg);
        var mHex = Identity.Display(kpM.Id);
        await WaitUntilAsync(() => n.GetPeers().Any(p => p.NodeIdHex == mHex && p.OverlayIp is not null), 15_000);

        // M's relay opens from its own socket: every frame the server relays to M lands here, sealed under M's session.
        using var sock = new UdpClient(AddressFamily.InterNetwork);
        sock.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var serverEp = new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort);
        await sock.SendAsync(conn.SealDatagram(UdpType.WhoAmI, kpM.Id, [], []), serverEp, cts.Token);
        _ = await sock.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5), cts.Token); // WhoAmIResp

        // N queues the packet for M (no session yet) and relays its own HsInit — the raw member reads it and ignores it.
        obsN.Write(FakeIpv4(IPAddress.Parse(reg.AssignedIp), "queued-packet", src: n.OverlayIp));
        var first = await sock.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
        Assert.True(conn.TryOpenDatagram(first.Buffer, out var envFirst));
        Assert.Equal(UdpType.HsInit, envFirst.Type);

        // M answers with its own HsInit — the simultaneous open. N (lower key) yields, installs the responder keys
        // and replies HsReply.
        var (pending, m1) = Handshake.Initiate(kpM.Private, kpN.Public);
        await sock.SendAsync(conn.SealDatagram(UdpType.HsInit, kpM.Id, Identity.FromDisplay(n.NodeIdHex), m1), serverEp, cts.Token);

        var reply = await sock.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
        Assert.True(conn.TryOpenDatagram(reply.Buffer, out var envReply));
        Assert.Equal(UdpType.HsReply, envReply.Type);
        var done = pending.Complete(envReply.Body.ToArray()); // the responder keys are real on M's side

        // #431: the yielding responder drains its queue — the queued packet rides a relayed Data frame to M within 5 s.
        var data = await sock.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
        Assert.True(conn.TryOpenDatagram(data.Buffer, out var envData));
        Assert.Equal(UdpType.Data, envData.Type);
        var ip = new CipherState(done.RecvKey!).Open(envData.Body.ToArray());
        Assert.NotNull(ip);
        Assert.Equal("queued-packet", System.Text.Encoding.UTF8.GetString(ip![20..]));
        conn.Dispose();
    }
}
