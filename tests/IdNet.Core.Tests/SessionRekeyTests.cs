using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan per-client-keys, "Rekey": every 5 minutes (shortened here) the client runs a fresh IK handshake inside the
/// sealed control channel (<c>rekey-init {m1}</c> / <c>rekey-ok {m2}</c>), both sides switch the tcp keys right after
/// <c>rekey-ok</c> and the udp / link send keys with them, the previous udp / link receive keys stay valid for a grace period,
/// and a client whose rekey goes unanswered reconnects with a full handshake.</summary>
public class SessionRekeyTests
{
    // ---- primitives ------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Rekey_Messages_Have_A_Stable_Shape_And_Parse_As_Known_Types()
    {
        Assert.Equal("""{"t":"rekey-init","M1":"AQID"}""", System.Text.Encoding.UTF8.GetString(ControlFraming.Serialize(new RekeyInit { M1 = "AQID" })));
        Assert.Equal("""{"t":"rekey-ok","M2":"BAU="}""", System.Text.Encoding.UTF8.GetString(ControlFraming.Serialize(new RekeyOk { M2 = "BAU=" })));

        var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, new RekeyInit { M1 = "AQID" }, CancellationToken.None);
        await ControlFraming.WriteAsync(ms, new RekeyOk { M2 = "BAU=" }, CancellationToken.None);
        ms.Position = 0;
        Assert.Equal("AQID", Assert.IsType<RekeyInit>(await ControlFraming.ReadAsync(ms, CancellationToken.None)).M1); // known types, not skipped as ControlUnknown
        Assert.Equal("BAU=", Assert.IsType<RekeyOk>(await ControlFraming.ReadAsync(ms, CancellationToken.None)).M2);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Rekey_Handshake_Derives_The_Same_Fresh_Keys_On_Both_Sides()
    {
        var client = KeyPair.Generate();
        var server = KeyPair.Generate();

        var initiator = ControlSession.BeginRekey(client.Private, server.Public);
        var responder = ControlSession.AcceptRekey(initiator.Message1, server.Private);
        Assert.Equal(client.Public, responder.RemoteStaticPub); // the rekey proves the node key, like the connection's m1
        Assert.True(Tai64N.TryDecode(responder.Timestamp, out _));

        var (m2, serverKeys) = responder.Complete();
        var clientKeys = initiator.Complete(m2);
        Assert.Equal(serverKeys.TcpC2S, clientKeys.TcpC2S);
        Assert.Equal(serverKeys.UdpS2C, clientKeys.UdpS2C);
        Assert.Equal(serverKeys.LinkC2S, clientKeys.LinkC2S);

        // A second rekey yields different keys (fresh ephemerals) and a newer stamp.
        var again = ControlSession.AcceptRekey(ControlSession.BeginRekey(client.Private, server.Public).Message1, server.Private);
        Assert.True(Tai64N.IsAfter(again.Timestamp, responder.Timestamp));
        Assert.NotEqual(serverKeys.TcpC2S, again.Complete().Keys.TcpC2S);

        // An m1 for another server key does not authenticate.
        Assert.Throws<CryptographicFailure>(() => ControlSession.AcceptRekey(ControlSession.BeginRekey(client.Private, KeyPair.Generate().Public).Message1, server.Private));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Control_Transport_Switches_Keys_Without_Losing_A_Frame()
    {
        var keys = SessionKeys.Derive(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        var next = SessionKeys.Derive(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        var (c2s, s2c) = InMemoryDuplex.Create();
        using var client = new ControlSession(c2s, keys, isInitiator: true, new byte[32], new byte[32]);
        using var server = new ControlSession(s2c, keys, isInitiator: false, new byte[32], new byte[32]);

        // Server side: arm the new receive key, then write the rekey-ok and switch its send key in one step.
        var adopted = 0;
        server.ArmReceiveKey(next.TcpC2S, () => adopted++);
        await ControlFraming.WriteAsync(client, new ControlPing(), CancellationToken.None); // still the old key: opens under the current one
        await server.WriteThenSwitchSendKeyAsync(ControlFraming.Frame(new RekeyOk { M2 = "AA==" }), next.TcpS2C, CancellationToken.None);
        await ControlFraming.WriteAsync(server, new ControlPong(), CancellationToken.None); // already under the new key

        Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(server, CancellationToken.None));
        Assert.Equal(0, adopted);

        // Client side: the rekey-ok is the last frame under the old key; switch both directions after reading it.
        Assert.IsType<RekeyOk>(await ControlFraming.ReadAsync(client, CancellationToken.None));
        client.SwitchReceiveKey(next.TcpS2C);
        await client.SwitchSendKeyAsync(next.TcpC2S, CancellationToken.None);
        Assert.IsType<ControlPong>(await ControlFraming.ReadAsync(client, CancellationToken.None));

        await ControlFraming.WriteAsync(client, new ControlPing(), CancellationToken.None);
        await ControlFraming.WriteAsync(client, new SelectGateway(), CancellationToken.None);
        Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(server, CancellationToken.None));
        Assert.Equal(1, adopted); // the first new-key frame adopted the armed key, once
        Assert.IsType<SelectGateway>(await ControlFraming.ReadAsync(server, CancellationToken.None));
        Assert.Equal(1, adopted);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DatagramPlane_Opens_The_Previous_Key_During_The_Grace_Period_Only()
    {
        var old = new SessionKeyPair(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        var fresh = new SessionKeyPair(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        var plane = new DatagramPlane(old);
        var peerOld = SessionCipher.ForDatagrams(old.Recv); // the peer's send cipher = our receive key
        var peerNew = SessionCipher.ForDatagrams(fresh.Recv);

        Assert.True(plane.TryOpen(peerOld.Seal([1]), out _));
        Assert.False(plane.TryOpen(peerNew.Seal([2]), out _)); // not installed yet

        plane.Rekey(fresh, TimeSpan.FromMilliseconds(400));
        Assert.True(plane.TryOpen(peerNew.Seal([3]), out var p3));
        Assert.Equal([3], p3);
        Assert.True(plane.TryOpen(peerOld.Seal([4]), out var p4)); // in flight under the old key: still accepted
        Assert.Equal([4], p4);

        // The send side switched: what we seal now opens under the new key only.
        var sealedNow = plane.Tx.Seal([5]);
        Assert.True(SessionCipher.ForDatagrams(fresh.Send).TryOpen(sealedNow, out _));
        Assert.False(SessionCipher.ForDatagrams(old.Send).TryOpen(sealedNow, out _));

        await Task.Delay(600);  // a documented margin beat
        Assert.False(plane.TryOpen(peerOld.Seal([6]), out _)); // grace over
        Assert.True(plane.TryOpen(peerNew.Seal([7]), out _));
    }

    // ---- server, driven by a raw client ---------------------------------------------------------

    private static IPEndPoint ServerEp(MeshServerFixture fx) => new(IPAddress.Loopback, fx.Server.UdpPort);

    private static async Task<byte[]?> ReceiveOrNullAsync(UdpClient sock, TimeSpan wait, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        try { return (await sock.ReceiveAsync(timeout.Token)).Buffer; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    /// <summary>One raw rekey: send rekey-init, read rekey-ok, switch the tcp keys, then ping under the new key (the confirmation
    /// that makes the server switch its datagram send keys) and read the pong. Returns the client's new keys.</summary>
    private static async Task<SessionSideKeys> RawRekeyAsync(RawControlConn conn, KeyPair kp, byte[] serverPub, CancellationToken ct, byte[]? m1 = null)
    {
        var session = (ControlSession)conn.GetStream();
        var initiator = ControlSession.BeginRekey(kp.Private, serverPub);
        await ControlFraming.WriteAsync(session, new RekeyInit { M1 = Convert.ToBase64String(m1 ?? initiator.Message1) }, ct);
        var ok = await ReadSkippingDirectoryAsync<RekeyOk>(session, ct);
        var keys = initiator.Complete(Convert.FromBase64String(ok.M2)).ForInitiator();
        session.SwitchReceiveKey(keys.Tcp.Recv);
        await session.SwitchSendKeyAsync(keys.Tcp.Send, ct);
        await ControlFraming.WriteAsync(session, new ControlPing(), ct);
        await ReadSkippingDirectoryAsync<ControlPong>(session, ct);
        return keys;
    }

    /// <summary>The next control frame of type <typeparamref name="T"/>, skipping directory broadcasts (other members joining / leaving).</summary>
    private static async Task<T> ReadSkippingDirectoryAsync<T>(Stream session, CancellationToken ct) where T : ControlMessage
    {
        while (true)
        {
            var msg = await ControlFraming.ReadAsync(session, ct);
            if (msg is PeerJoined or PeerLeft)
            {
                continue;
            }

            return Assert.IsType<T>(msg);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Old_Udp_Receive_Keys_Open_During_The_Grace_Period_And_Are_Dropped_After_It()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        fx.Server.RekeyGrace = TimeSpan.FromMilliseconds(600);
        var (conn, reg, rej, kp) = await ControlClient.RegisterAsync(fx, "rekey-grace", cts.Token);
        using var member = conn;
        Assert.Null(rej);
        Assert.NotNull(reg);
        using var sock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

        byte[] OldWhoAmI() => conn.SealDatagram(UdpType.WhoAmI, kp.Id, [], []);
        await sock.SendAsync(OldWhoAmI(), ServerEp(fx), cts.Token);
        Assert.True(conn.TryOpenDatagram((await ReceiveOrNullAsync(sock, TimeSpan.FromSeconds(5), cts.Token))!, out _));

        var keys = await RawRekeyAsync(conn, kp, fx.ServerKey.Public, cts.Token);
        Assert.Equal(1, fx.Server.RekeyCount);
        var newTx = SessionCipher.ForDatagrams(keys.Udp.Send);
        var newRx = SessionCipher.ForDatagrams(keys.Udp.Recv);
        byte[] NewWhoAmI() => newTx.Seal(Wire.Encode(UdpType.WhoAmI, kp.Id, [], []));

        // Within the grace period an old-key datagram still opens and is answered — under the NEW key (the server switched
        // its send key after our confirming ping), which the old receive key no longer opens.
        await sock.SendAsync(OldWhoAmI(), ServerEp(fx), cts.Token);
        var reply = await ReceiveOrNullAsync(sock, TimeSpan.FromSeconds(5), cts.Token);
        Assert.NotNull(reply);
        Assert.True(newRx.TryOpen(reply!, out _), "after the confirmed rekey the server must seal under the new udp-s2c key");
        Assert.False(conn.TryOpenDatagram(reply!, out _));

        await sock.SendAsync(NewWhoAmI(), ServerEp(fx), cts.Token);
        Assert.True(newRx.TryOpen((await ReceiveOrNullAsync(sock, TimeSpan.FromSeconds(5), cts.Token))!, out _));

        // After the grace period the old key opens nothing: dropped silently and counted.
        await Task.Delay(900, cts.Token);
        var dropped = fx.Server.UdpDroppedCount;
        await sock.SendAsync(OldWhoAmI(), ServerEp(fx), cts.Token);
        Assert.Null(await ReceiveOrNullAsync(sock, TimeSpan.FromMilliseconds(500), cts.Token));
        Assert.Equal(dropped + 1, fx.Server.UdpDroppedCount);

        await sock.SendAsync(NewWhoAmI(), ServerEp(fx), cts.Token);
        Assert.True(newRx.TryOpen((await ReceiveOrNullAsync(sock, TimeSpan.FromSeconds(5), cts.Token))!, out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Replayed_Or_Foreign_Rekey_Closes_The_Connection() // meaningfulness: asserts via ReadUntilClosedAsync + ControlClient.WaitUntilAsync (the refusal closes the connection; each wait throws on timeout)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        // Replay: the m1 of an accepted rekey sent again is not newer than the last accepted stamp.
        var (conn, _, _, kp) = await ControlClient.RegisterAsync(fx, "rekey-replay", cts.Token);
        using (conn)
        {
            var initiator = ControlSession.BeginRekey(kp.Private, fx.ServerKey.Public);
            var session = (ControlSession)conn.GetStream();
            await ControlFraming.WriteAsync(session, new RekeyInit { M1 = Convert.ToBase64String(initiator.Message1) }, cts.Token);
            var ok = await ReadSkippingDirectoryAsync<RekeyOk>(session, cts.Token);
            var keys = initiator.Complete(Convert.FromBase64String(ok.M2)).ForInitiator();
            session.SwitchReceiveKey(keys.Tcp.Recv);
            await session.SwitchSendKeyAsync(keys.Tcp.Send, cts.Token);

            await ControlFraming.WriteAsync(session, new RekeyInit { M1 = Convert.ToBase64String(initiator.Message1) }, cts.Token);
            await ControlClient.ReadUntilClosedAsync(conn.Tcp);
            await ControlClient.WaitUntilAsync(() => fx.Server.SnapshotMembers().All(m => m.NodeIdHex != Identity.Display(kp.Id)), cts.Token);
        }

        // Foreign identity: a rekey m1 proving another (even a registered) node key is refused.
        var (connA, _, _, _) = await ControlClient.RegisterAsync(fx, "rekey-a", cts.Token);
        var (connB, _, _, kpB) = await ControlClient.RegisterAsync(fx, "rekey-b", cts.Token);
        using (connA)
        using (connB)
        {
            var foreign = ControlSession.BeginRekey(kpB.Private, fx.ServerKey.Public).Message1;
            await ControlFraming.WriteAsync(connA.GetStream(), new RekeyInit { M1 = Convert.ToBase64String(foreign) }, cts.Token);
            await ControlClient.ReadUntilClosedAsync(connA.Tcp);

            // B's own session is untouched and still rekeys.
            await RawRekeyAsync(connB, kpB, fx.ServerKey.Public, cts.Token);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Rekey_With_A_Far_Future_Stamp_Is_Refused_And_The_Floor_Is_Unpoisoned()
    {
        // #212: the rekey path enforces the same +5-min bound. The refusal walks the existing rekey-refused path —
        // no RekeyOk, the connection closes, no key material was installed (the old keys were never switched, the
        // client only switches after reading RekeyOk) — and the stamp never reaches the shared floor.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        var (conn, _, _, kp) = await ControlClient.RegisterAsync(fx, "rekey-future", cts.Token);
        using (conn)
        {
            var futureM1 = ControlSession.BeginRekey(kp.Private, fx.ServerKey.Public,
                new ControlSession.HandshakeSeams(Timestamp: Tai64N.Encode(DateTime.UtcNow.AddMinutes(6)))).Message1;
            await ControlFraming.WriteAsync(conn.GetStream(), new RekeyInit { M1 = Convert.ToBase64String(futureM1) }, cts.Token);
            await ControlClient.ReadUntilClosedAsync(conn.Tcp); // refused → the connection closes exactly like the replayed / foreign rekey
        }

        // Floor unpoisoned: the refused future stamp was never stored, so the same node re-registers and an honest
        // rekey succeeds on the spot (its floor is still the original registration stamp).
        var (again, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, fx.ServerKey.Public, "default", "rekey-future", cts.Token);
        Assert.NotNull(reg);
        using (again)
        {
            await RawRekeyAsync(again, kp, fx.ServerKey.Public, cts.Token);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Rekey_Inside_The_Past_Window_Recovers_On_The_Same_Floor()
    {
        // #269: a client whose clock stepped backwards below the floor (VM snapshot revert, NTP step) recovers on its
        // own — a rekey m1 stamped inside the 5-min past window of the registration floor is admitted (RekeyOk
        // arrives, the keys switch, the session keeps working) — but the floor never rewinds: right after the in-window
        // admission the byte-identical replay of the FLOOR stamp stays refused (had the floor moved back to the
        // in-window stamp, that replay would now look strictly newer), and once the clock resyncs an honest rekey
        // follows immediately.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        var (cfg, kp) = fx.Mint("rekey-step-back"); // the record is minted first, so the server admits this identity (what RegisterAsync does)

        // The honest registration at stamp T, recorded on the wire — the floor is T.
        var tcp = new TcpClient();
        await tcp.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
        var tap = new TapStream(tcp.GetStream());
        var (session, reply) = await ControlSession.ConnectAsync(tap, kp.Private, fx.ServerKey.Public,
            ControlFraming.Serialize(new Register { NodeIdHex = Identity.Display(kp.Id), PubKeyHex = kp.Public.ToHex(), Hostname = "rekey-step-back", Network = cfg.Network }), cts.Token);
        Assert.IsType<Registered>(ControlFraming.Deserialize(reply));
        var floorM1 = tap.Written.ToArray();
        var conn = new RawControlConn(tcp, session);
        using (conn)
        {
            var stepBack = ControlSession.BeginRekey(kp.Private, fx.ServerKey.Public,
                new ControlSession.HandshakeSeams(Timestamp: Tai64N.Encode(DateTime.UtcNow.AddMinutes(-4))));
            await ControlFraming.WriteAsync(session, new RekeyInit { M1 = Convert.ToBase64String(stepBack.Message1) }, cts.Token);
            var ok = await ReadSkippingDirectoryAsync<RekeyOk>(session, cts.Token);
            var keys = stepBack.Complete(Convert.FromBase64String(ok.M2)).ForInitiator();
            session.SwitchReceiveKey(keys.Tcp.Recv);
            await session.SwitchSendKeyAsync(keys.Tcp.Send, cts.Token);
            await ControlFraming.WriteAsync(session, new ControlPing(), cts.Token);
            Assert.IsType<ControlPong>(await ReadSkippingDirectoryAsync<ControlPong>(session, cts.Token)); // the session lives on the new keys

            // The floor held at T: the byte-identical replay of the floor m1 is still refused, silently — had the
            // in-window stamp rewound the floor, that replay would now look strictly newer.
            using (var replay = await ControlClient.SendRawAsync(fx.Server, floorM1, cts.Token))
            {
                Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(replay));
            }

            // The clock is back: an honest rekey is admitted on the spot.
            await RawRekeyAsync(conn, kp, fx.ServerKey.Public, cts.Token);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Rekey_Reusing_An_Accepted_In_Window_Stamp_Is_Refused() // meaningfulness: asserts via ReadUntilClosedAsync + ControlClient.WaitUntilAsync (the refusal closes the connection; each wait throws on timeout)
    {
        // #313: the past window admits a fresh stamp below the floor once; a rekey m1 carrying that same, already-accepted
        // stamp again is a replay — no RekeyOk, the connection closes — even though it still lies inside the window.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        var (conn, _, _, kp) = await ControlClient.RegisterAsync(fx, "rekey-reuse", cts.Token);
        using (conn)
        {
            // A fresh stamp 2 min below the registration floor: admitted, the session moves to the new keys.
            var inWindow = new ControlSession.HandshakeSeams(Timestamp: Tai64N.Encode(DateTime.UtcNow.AddMinutes(-2)));
            var session = (ControlSession)conn.GetStream();
            var stepBack = ControlSession.BeginRekey(kp.Private, fx.ServerKey.Public, inWindow);
            await ControlFraming.WriteAsync(session, new RekeyInit { M1 = Convert.ToBase64String(stepBack.Message1) }, cts.Token);
            var ok = await ReadSkippingDirectoryAsync<RekeyOk>(session, cts.Token);
            var keys = stepBack.Complete(Convert.FromBase64String(ok.M2)).ForInitiator();
            session.SwitchReceiveKey(keys.Tcp.Recv);
            await session.SwitchSendKeyAsync(keys.Tcp.Send, cts.Token);
            await ControlFraming.WriteAsync(session, new ControlPing(), cts.Token);
            await ReadSkippingDirectoryAsync<ControlPong>(session, cts.Token);

            // The same stamp again (a fresh ephemeral — not even a byte-identical m1): refused, the connection closes.
            var reused = ControlSession.BeginRekey(kp.Private, fx.ServerKey.Public, inWindow).Message1;
            await ControlFraming.WriteAsync(session, new RekeyInit { M1 = Convert.ToBase64String(reused) }, cts.Token);
            await ControlClient.ReadUntilClosedAsync(conn.Tcp);
            await ControlClient.WaitUntilAsync(() => fx.Server.SnapshotMembers().All(m => m.NodeIdHex != Identity.Display(kp.Id)), cts.Token);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Rekey_Older_Than_The_Past_Window_Still_Closes_The_Connection()
    {
        // #269: the window is bounded — an m1 older than floor − 5 min keeps the old replay class: no RekeyOk, the
        // connection closes (the no-answers-to-probes property), and the node re-registers right after. (That the
        // refused stamp never reaches the floor is structural — the refuse path returns before any floor write.)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        var (conn, _, _, kp) = await ControlClient.RegisterAsync(fx, "rekey-too-old", cts.Token);
        using (conn)
        {
            var tooOld = ControlSession.BeginRekey(kp.Private, fx.ServerKey.Public,
                new ControlSession.HandshakeSeams(Timestamp: Tai64N.Encode(DateTime.UtcNow.AddMinutes(-10)))).Message1;
            await ControlFraming.WriteAsync(conn.GetStream(), new RekeyInit { M1 = Convert.ToBase64String(tooOld) }, cts.Token);
            await ControlClient.ReadUntilClosedAsync(conn.Tcp); // refused → the connection closes, nothing on the wire
        }

        var (again, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, fx.ServerKey.Public, "default", "rekey-too-old", cts.Token);
        Assert.NotNull(reg);
        again.Dispose();
    }

    // ---- MeshNode end to end ----------------------------------------------------------------

    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    /// <summary>Spec #617: rides the shared <see cref="Wait"/> helper — the magic-ms deadline becomes a
    /// <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat; the `what` still names the wait on failure.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs, string what)
    {
        try
        {
            await Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"condition not met in time: {what}");
        }
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(DataTransport.Udp)]
    [InlineData(DataTransport.Tcp)]
    public async Task Traffic_And_Control_Pings_Continue_Without_Loss_Across_Several_Rekeys(DataTransport transport)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        var diags = new List<string>();
        MeshNode.Options Fast(MeshNode.Options o) => o with
        {
            Diag = m => { lock (diags) { diags.Add($"{DateTime.Now:HH:mm:ss.fff} {m}"); } },
            RekeyInterval = TimeSpan.FromMilliseconds(300),
            PingInterval = TimeSpan.FromMilliseconds(150),
            Transport = transport,
        };
        await using var a = fx.Node(tunA, with: Fast);
        await using var b = fx.Node(tunB, with: Fast);
        var lost = 0;
        a.LinkLost += _ => Interlocked.Increment(ref lost);
        b.LinkLost += _ => Interlocked.Increment(ref lost);

        var gotB = new HashSet<string>();
        var gotA = new HashSet<string>();
        _ = obsB.RunAsync((pkt, len, _) => { lock (gotB) { gotB.Add(System.Text.Encoding.UTF8.GetString(pkt[20..len])); } return ValueTask.CompletedTask; }, cts.Token);
        _ = obsA.RunAsync((pkt, len, _) => { lock (gotA) { gotA.Add(System.Text.Encoding.UTF8.GetString(pkt[20..len])); } return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        if (transport == DataTransport.Udp)
        {
            await WaitUntilAsync(() => fx.RelayReady(a, b), 8_000, "relay ready");
        }
        else
        {
            await WaitUntilAsync(() => a.DataLinkUp && b.DataLinkUp && a.GetPeers().Any(p => p.OverlayIp is not null) && b.GetPeers().Any(p => p.OverlayIp is not null), 8_000, "data-links up");
        }

        // Warm up the end-to-end peer sessions both ways.
        try
        {
            obsA.Write(FakeIpv4(b.OverlayIp!, "warm-ab", src: a.OverlayIp));
            await WaitUntilAsync(() => { lock (gotB) { return gotB.Contains("warm-ab"); } }, 8_000, "warm-up A->B");
            obsB.Write(FakeIpv4(a.OverlayIp!, "warm-ba", src: b.OverlayIp));
            await WaitUntilAsync(() => { lock (gotA) { return gotA.Contains("warm-ba"); } }, 8_000, "warm-up B->A");
        }
        catch (TimeoutException) { lock (diags) { throw new TimeoutException("warm-up; diags:\n" + string.Join("\n", diags.TakeLast(80))); } }

        // A steady stream both ways while both nodes rekey every 300 ms: every packet must arrive.
        var rekeysA = a.RekeyCount;
        var rekeysB = b.RekeyCount;
        const int count = 100;
        for (var i = 0; i < count; i++)
        {
            obsA.Write(FakeIpv4(b.OverlayIp!, $"ab-{i}", src: a.OverlayIp));
            obsB.Write(FakeIpv4(a.OverlayIp!, $"ba-{i}", src: b.OverlayIp));
            await Task.Delay(15, cts.Token);
            if (i == count - 1 && (a.RekeyCount - rekeysA < 3 || b.RekeyCount - rekeysB < 3))
            {
                i = count - 2; // keep the stream going until each node has rekeyed at least 3 times under traffic
                await Task.Delay(50, cts.Token);
            }
        }

        await WaitUntilAsync(() => { lock (gotB) { lock (gotA) { return gotB.Count(x => x.StartsWith("ab-")) >= count && gotA.Count(x => x.StartsWith("ba-")) >= count; } } }, 8_000,
            $"all {count} packets each way (A->B {gotB.Count(x => x.StartsWith("ab-"))}, B->A {gotA.Count(x => x.StartsWith("ba-"))})");
        for (var i = 0; i < count; i++)
        {
            Assert.Contains($"ab-{i}", gotB);
            Assert.Contains($"ba-{i}", gotA);
        }

        Assert.True(a.RekeyCount - rekeysA >= 3, $"A rekeyed {a.RekeyCount - rekeysA} times under traffic");
        Assert.True(b.RekeyCount - rekeysB >= 3, $"B rekeyed {b.RekeyCount - rekeysB} times under traffic");
        Assert.True(fx.Server.RekeyCount >= 6);
        Assert.Equal(0, Volatile.Read(ref lost)); // the control link (pings included) never dropped
        Assert.NotNull(a.ControlRtt); // heartbeat pongs kept arriving across the key switches
        Assert.NotNull(b.ControlRtt);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Missing_Rekey_Ok_Makes_The_Client_Reconnect_With_A_Full_Handshake()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90)); // #628: must outlast the dial budget + reconnect chain + rekey wait below
        var serverLines = new List<string>();
        // #213: the reconnect assertion below counts per-connection lifecycle lines from ONE source (127.0.0.1), which the
        // per-source log throttle now bounds by default — this test is about the reconnect handshake, so it zeroes the log
        // window only (line-for-line pre-#213); the admission gates themselves are unconditional (spec #236).
        await using var fx = MeshServerFixture.Create(serverLog: (_, line) => { lock (serverLines) { serverLines.Add(line); } }, floodGuard: new IdNet.Core.Coordination.FloodGuardOptions { LogThrottleWindow = TimeSpan.Zero });
        fx.Server.IgnoreRekeys = true;
        var (tun, _) = LoopbackTun.CreatePair();
        // #628: ControlDialTimeout 30 s — the in-process server's accept/handshake pipeline stalls past the product's 10 s
        // default under a full-suite storm (observed: the START dial itself timed out, "never accepted"); the knob exists
        // for exactly this and the claim (rekey-timeout tear → full-handshake reconnect) is unchanged — a server that
        // never accepts still fails the dial, storm-scale budget or not.
        await using var node = fx.Node(tun, with: o => o with { RekeyInterval = TimeSpan.FromMilliseconds(300), RekeyTimeout = TimeSpan.FromMilliseconds(700), ControlDialTimeout = TimeSpan.FromSeconds(30) });
        var lost = new List<ControlLinkLost>();
        var restored = 0;
        node.LinkLost += e => { lock (lost) { lost.Add(e); } };
        node.LinkRestored += _ => Interlocked.Increment(ref restored);

        await node.StartAsync(cts.Token);
        // Issue #628: 25 s (27 s ceiling) — the unanswered-rekey chain (rekey timer → 700 ms RekeyTimeout → link tear →
        // full-handshake reconnect → restore) rides the runner's thread pool end to end, and a full-suite run's
        // contention can stretch it past the old 15 s (17 s) ceiling once; the budget only bounds how long a real
        // defect takes to surface.
        await WaitUntilAsync(() => Volatile.Read(ref restored) >= 1, 25_000, "reconnect after the unanswered rekey");
        lock (lost)
        {
            Assert.Equal("rekey-timeout", lost[0].Reason);
        }

        lock (serverLines)
        {
            Assert.True(serverLines.Count(l => l.Contains("connection from")) >= 2, string.Join("\n", serverLines)); // a second TCP connection = a full handshake, no resumption
        }

        Assert.Equal(0, node.RekeyCount);
        Assert.Equal(0, fx.Server.RekeyCount);

        // Once the server answers again, the reconnected session rekeys normally.
        fx.Server.IgnoreRekeys = false;
        await WaitUntilAsync(() => node.RekeyCount >= 1, 15_000, "a rekey on a reconnected session"); // #628: 10 s → 15 s, same loaded-runner stretch as the wait above
    }
}
