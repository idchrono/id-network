using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Logging;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Admission by static key (plan per-client-keys #17): every control connection starts with a Noise IK handshake
/// against the server key, the Register rides in m1 and the Registered in m2. A node is admitted only when the handshake
/// authenticated a key whose web-UI record exists and is not revoked, and only once per TAI64N stamp. Every other case —
/// wrong server key, garbage, plain JSON, unknown key, revoked record, replayed m1, foreign network, a first frame that
/// never comes — closes the connection WITHOUT A BYTE written. Raw control clients (no MeshNode) so the assertions are
/// about the protocol; the server is the production wiring (<see cref="MeshServerFixture"/>: clientLookup + evict-on-revoke).</summary>
public class PerClientKeyTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);

    /// <summary>The fixture plus a capture of the server's always-on log (where the silent refusals say why).</summary>
    private static (MeshServerFixture Fx, ConcurrentQueue<string> Log) Server(TimeSpan? firstFrameTimeout = null)
    {
        var log = new ConcurrentQueue<string>();
        var fx = MeshServerFixture.Create(firstFrameTimeout: firstFrameTimeout, serverLog: (_, m) => log.Enqueue(m));
        return (fx, log);
    }

    /// <summary>The identity a generated config implies (what the client-side agent holds): node key + server key it dials.</summary>
    private static (KeyPair Kp, byte[] ServerPub) IdentOf(ClientConfig cfg) =>
        (KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)), Convert.FromHexString(cfg.ServerPubHex));

    /// <summary>A silent refusal: the handshake saw EOF with nothing received, and the socket is closed.</summary>
    private static async Task AssertDroppedSilentlyAsync(RawControlConn conn, Registered? reg, RegisterRefusal? rej)
    {
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Equal(0, rej!.BytesReceived);                           // not one byte before the close…
            Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(conn.Tcp)); // …and none after: closed
        }
    }

    private static async Task<bool> WaitForLogAsync(ConcurrentQueue<string> log, string fragment)
    {
        try { await ControlClient.WaitUntilAsync(() => log.Any(l => l.Contains(fragment, StringComparison.Ordinal)), CancellationToken.None); return true; }
        catch (TimeoutException) { return false; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Recorded_Client_Is_Admitted_Through_M1_M2_And_Control_Frames_Then_Flow_Sealed()
    {
        using var cts = new CancellationTokenSource(Budget);
        var (fx, _) = Server();
        await using var _fx = fx;
        var cfg = fx.Clients.CreateClient("office-phone", serverHost: "vps");
        var (kp, serverPub) = IdentOf(cfg);

        using var conn = new TcpClient();
        await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
        var tap = new TapStream(conn.GetStream()); // records every byte we put on the wire
        var register = new Register { NodeIdHex = Identity.Display(kp.Id), PubKeyHex = kp.Public.ToHex(), Hostname = "office-phone", Network = cfg.Network };
        var registerJson = ControlFraming.Serialize(register);
        var (session, reply) = await ControlSession.ConnectAsync(tap, kp.Private, serverPub, registerJson, cts.Token);
        using var _session = session;

        // m1 = [len][Elligator2(e) 32 ‖ enc(s) 48 ‖ enc(TAI64N 12 ‖ padLen 1 ‖ Register JSON ‖ pad 0..64) + tag 16]
        var m1Wire = tap.Written.ToArray();
        var m1Len = BinaryPrimitives.ReadInt32BigEndian(m1Wire);
        Assert.Equal(4 + m1Len, m1Wire.Length); // exactly one frame so far
        Assert.InRange(m1Len, NoiseIK.Message1Length(13 + registerJson.Length), NoiseIK.Message1Length(13 + registerJson.Length + 64));
        Assert.Equal(-1, m1Wire.AsSpan().IndexOf("register"u8)); // the Register never hits the wire in clear

        // m2 carried the Registered.
        var reg = Assert.IsType<Registered>(ControlFraming.Deserialize(reply));
        Assert.StartsWith("100.64.0.", reg.AssignedIp); // default-network subnet
        Assert.False(string.IsNullOrEmpty(reg.DataToken));

        // Control frames then flow sealed under the session: a ping is answered, and its wire frame is a session frame, not JSON.
        await ControlFraming.WriteAsync(session, new ControlPing(), cts.Token);
        Assert.IsType<ControlPong>(await ControlFraming.ReadAsync(session, cts.Token));
        var pingWire = tap.Written.ToArray()[m1Wire.Length..];
        Assert.Equal(pingWire.Length - 4, BinaryPrimitives.ReadInt32BigEndian(pingWire)); // [len][nonce 12][AEAD(seq ‖ padLen ‖ frame ‖ pad)]
        Assert.True(pingWire.Length - 4 >= SessionCipher.Overhead + ControlFraming.Frame(new ControlPing()).Length);
        Assert.Equal(-1, pingWire.AsSpan().IndexOf("ping"u8));

        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == Identity.Display(kp.Id));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Wrong_Server_Key_Is_Dropped_Silently()
    {
        using var cts = new CancellationTokenSource(Budget);
        var (fx, log) = Server();
        await using var _fx = fx;
        var cfg = fx.Clients.CreateClient("phone", serverHost: "vps");
        var (kp, _) = IdentOf(cfg);

        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, KeyPair.Generate().Public, cfg.Network, "phone", cts.Token); // an outdated config: another server's key
        await AssertDroppedSilentlyAsync(conn, reg, rej);
        Assert.True(await WaitForLogAsync(log, "handshake failed"), "the server must log why it dropped the connection");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Garbage_Is_Dropped_Silently()
    {
        using var cts = new CancellationTokenSource(Budget);
        var (fx, _) = Server();
        await using var _fx = fx;

        // A well-formed length with random content (long enough to reach the AEAD), and a nonsense length.
        var body = RandomNumberGenerator.GetBytes(300);
        var framed = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(framed, body.Length);
        body.CopyTo(framed, 4);
        var nonsense = RandomNumberGenerator.GetBytes(64);
        nonsense[0] = 0xFF; // a negative length prefix: refused before any body is read
        foreach (var bytes in new[] { framed, nonsense })
        {
            using var conn = await ControlClient.SendRawAsync(fx.Server, bytes, cts.Token);
            Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(conn));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Plain_Json_Register_Is_Dropped_Silently()
    {
        using var cts = new CancellationTokenSource(Budget);
        var (fx, _) = Server();
        await using var _fx = fx;
        var cfg = fx.Clients.CreateClient("prober", serverHost: "vps");
        var (kp, _) = IdentOf(cfg);

        // The pre-session probe: [len]{"t":"register",…} for a REAL record — it used to earn a plaintext answer.
        var frame = ControlFraming.Frame(new Register { NodeIdHex = Identity.Display(kp.Id), PubKeyHex = kp.Public.ToHex(), Hostname = "prober-with-a-long-enough-name", Network = cfg.Network });
        using var conn = await ControlClient.SendRawAsync(fx.Server, frame, cts.Token);
        Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(conn));
        Assert.DoesNotContain(fx.Server.SnapshotMembers(), m => m.NodeIdHex == Identity.Display(kp.Id));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unknown_Key_Is_Dropped_Silently()
    {
        using var cts = new CancellationTokenSource(Budget);
        var (fx, log) = Server();
        await using var _fx = fx;
        RegistrationRefused? refused = null;
        fx.Server.RegistrationRefused += r => refused = r;

        // A valid handshake with the right server key, but a node key with no clients.json record.
        var kp = KeyPair.Generate();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, fx.ServerKey.Public, "default", "unregistered-laptop", cts.Token);
        await AssertDroppedSilentlyAsync(conn, reg, rej);

        Assert.True(await WaitForLogAsync(log, "refused silently — unknown client key"), "the refusal reason belongs in the server log");
        await ControlClient.WaitUntilAsync(() => refused is not null, cts.Token); // operator-side visibility of the authenticated attempt
        Assert.Equal(Identity.Display(kp.Id), refused!.NodeIdHex);
        Assert.Equal("unregistered-laptop", refused.Hostname);
        Assert.StartsWith("127.0.0.1:", refused.RemoteAddress);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Registration_Refused_When_The_Record_Stops_Resolving_Between_Admission_And_Binding()
    {
        // #197: a join-link re-issue can persist while the old identity's handshake is already in flight. The in-gate
        // re-check must refuse that handshake, so a superseded identity never binds a member (it would otherwise hold an
        // overlay IP the rotated identity is about to reuse). The lookup delegate returns the record once — the pre-gate
        // admission — and nothing from then on, which is exactly what the rotation's persist leaves behind.
        using var cts = new CancellationTokenSource(Budget);
        var serverKey = KeyPair.Generate();
        var clients = new ClientStore(null, serverKey.Public);
        var cfg = clients.CreateClient("rotating-phone", serverHost: "vps");
        var (kp, serverPub) = IdentOf(cfg);
        var log = new ConcurrentQueue<string>();
        var lookups = 0;

        await using var server = new CoordinationServer(new NetworkStore(null).Snapshot(), serverKey, tcpPort: 0, udpPort: 0,
            clientLookup: nodeId => clients.FindByNodeId(nodeId) is { } rec && Interlocked.Increment(ref lookups) == 1 ? rec : null,
            persistAssignedIp: clients.SetAssignedIp,
            assignedIps: clients.GetAssignedIps(),
            log: (_, m) => log.Enqueue(m));
        server.Start();

        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(server, kp, serverPub, cfg.Network, "rotating-phone", cts.Token);

        await AssertDroppedSilentlyAsync(conn, reg, rej);
        Assert.Empty(server.SnapshotMembers()); // nothing bound, no address reserved for the dead identity
        Assert.True(await WaitForLogAsync(log, "refused silently — unknown client key"), "the in-gate re-check must log why");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Registration_Survives_A_Failing_Assigned_Ip_Write()
    {
        // #432: a full disk must not half-register a join. The write-back now runs after the member is bound and
        // outside the registry lock, and a failure is a throttled Warn: the node gets its Registered, stays in the
        // registry bound to its connection, and the address is retried at the next join. On the pre-#432 code the
        // IOException escaped the bind block — the connection closed without a Registered and the member lingered
        // as a ghost until the presence reaper evicted it with a PeerLeft.
        using var cts = new CancellationTokenSource(Budget);
        var serverKey = KeyPair.Generate();
        var clients = new ClientStore(null, serverKey.Public);
        var cfg = clients.CreateClient("disk-full", serverHost: "vps");
        var (kp, serverPub) = IdentOf(cfg);
        var nodeId = Identity.Display(kp.Id);
        var log = new ConcurrentQueue<(LogLevel Level, string Message)>();

        await using var server = new CoordinationServer(new NetworkStore(null).Snapshot(), serverKey, tcpPort: 0, udpPort: 0,
            clientLookup: clients.FindByNodeId,
            persistAssignedIp: (_, _) => throw new IOException("No space left on device"),
            assignedIps: clients.GetAssignedIps(),
            log: (lvl, m) => log.Enqueue((lvl, m)));
        server.Start();

        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(server, kp, serverPub, cfg.Network, "disk-full", cts.Token);
        Assert.Null(rej);
        var registered = Assert.IsType<Registered>(reg); // the join is not failed by the write
        Assert.StartsWith("100.64.0.", registered.AssignedIp);
        using (conn)
        {
            // Still bound to its connection: the sealed session answers a ping through the member's registry entry.
            await ControlFraming.WriteAsync(conn.GetStream(), new ControlPing(), cts.Token);
            Assert.IsType<ControlPong>(await ControlFraming.ReadAsync(conn.GetStream(), cts.Token));

            // Still in the registry while the connection is live: the same leased address, bound to this connection.
            var member = Assert.Single(server.SnapshotMembers(), m => m.NodeIdHex == nodeId);
            Assert.Equal(registered.AssignedIp, member.OverlayIp);
        }

        // Exactly one Warn naming the node and the error — the failed write's only trace.
        var warn = Assert.Single(log, e => e.Level == LogLevel.Warn && e.Message.Contains("not persisted", StringComparison.Ordinal));
        Assert.Contains($"node={nodeId[..8]}", warn.Message, StringComparison.Ordinal);
        Assert.Contains("No space left on device", warn.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Slow_Assigned_Ip_Write_Does_Not_Hold_The_Registry_Lock()
    {
        // #432: the write-back is outside the registry lock — a disk that stalls one node's write must not stall
        // SnapshotMembers (nor the relay, which takes the same gate). The member is bound inside the lock before
        // the write starts, so the snapshot already holds it while the write is blocked.
        using var cts = new CancellationTokenSource(Budget);
        var serverKey = KeyPair.Generate();
        var clients = new ClientStore(null, serverKey.Public);
        var cfg = clients.CreateClient("slow-disk", serverHost: "vps");
        var (kp, serverPub) = IdentOf(cfg);
        var nodeId = Identity.Display(kp.Id);
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new ManualResetEventSlim(false);

        await using var server = new CoordinationServer(new NetworkStore(null).Snapshot(), serverKey, tcpPort: 0, udpPort: 0,
            clientLookup: clients.FindByNodeId,
            persistAssignedIp: (id, _) =>
            {
                if (id == nodeId)
                {
                    writeStarted.TrySetResult();
                    releaseWrite.Wait(cts.Token); // block this node's write until the test releases it
                }
            },
            assignedIps: clients.GetAssignedIps());
        server.Start();

        var registration = ControlClient.RawRegisterAsync(server, kp, serverPub, cfg.Network, "slow-disk", cts.Token);
        await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token); // the bind completed; the write is now blocked

        // The registry lock is free while the write is blocked: the snapshot returns within one second…
        var snapshot = await Task.Run(server.SnapshotMembers).WaitAsync(TimeSpan.FromSeconds(1), cts.Token);
        Assert.Contains(snapshot, m => m.NodeIdHex == nodeId); // …and already holds the bound member.

        releaseWrite.Set();
        var (conn, reg, rej) = await registration; // the registration completes once the write lands
        using (conn)
        {
            Assert.Null(rej);
            Assert.IsType<Registered>(reg);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Revoked_Record_Is_Dropped_Silently()
    {
        using var cts = new CancellationTokenSource(Budget);
        var (fx, log) = Server();
        await using var _fx = fx;
        var cfg = fx.Clients.CreateClient("doomed", serverHost: "vps");
        var (kp, serverPub) = IdentOf(cfg);

        Assert.True(fx.Clients.RevokeClient(cfg.ClientId!));
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "doomed", cts.Token);
        await AssertDroppedSilentlyAsync(conn, reg, rej);
        Assert.True(await WaitForLogAsync(log, $"refused silently — client revoked ({cfg.ClientId})"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Replayed_M1_Is_Dropped_Silently_And_The_Live_Session_Is_Unaffected()
    {
        using var cts = new CancellationTokenSource(Budget);
        var (fx, log) = Server();
        await using var _fx = fx;
        var cfg = fx.Clients.CreateClient("laptop", serverHost: "vps");
        var (kp, serverPub) = IdentOf(cfg);
        var register = ControlFraming.Serialize(new Register { NodeIdHex = Identity.Display(kp.Id), PubKeyHex = kp.Public.ToHex(), Hostname = "laptop", Network = cfg.Network });

        // The genuine connection, recorded on the wire.
        using var conn = new TcpClient();
        await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
        var tap = new TapStream(conn.GetStream());
        var (session, _) = await ControlSession.ConnectAsync(tap, kp.Private, serverPub, register, cts.Token);
        using var _session = session;
        var recordedM1 = tap.Written.ToArray();

        // An on-path attacker replays the recorded m1 byte for byte: same TAI64N, not newer than the accepted one.
        using (var replay = await ControlClient.SendRawAsync(fx.Server, recordedM1, cts.Token))
        {
            Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(replay));
        }

        Assert.True(await WaitForLogAsync(log, "refused silently — replayed or stale handshake"));

        // A fresh handshake carrying a stamp older than the 5-min past window (#269) is the same replay class.
        using (var stale = new TcpClient())
        {
            await stale.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
            var counted = new ReadCountingStream(stale.GetStream());
            var seams = new ControlSession.HandshakeSeams(Timestamp: Tai64N.Encode(DateTime.UtcNow.AddMinutes(-10)));
            await Assert.ThrowsAsync<EndOfStreamException>(() => ControlSession.ConnectAsync(counted, kp.Private, serverPub, register, seams, cts.Token));
            Assert.Equal(0, counted.BytesRead);
        }

        // The genuine session never noticed.
        await ControlFraming.WriteAsync(session, new ControlPing(), cts.Token);
        Assert.IsType<ControlPong>(await ControlFraming.ReadAsync(session, cts.Token));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Replayed_M1_Below_The_Floor_Inside_The_Window_Cannot_Evict_The_Live_Session()
    {
        // #313: an m1 recorded at T1 and replayed after the node's next handshake (T1 + 1 min) lies inside the #269 past
        // window — but it was accepted once, so it is a replay: dropped silently, and the live session is not replaced.
        using var cts = new CancellationTokenSource(Budget);
        var (fx, log) = Server();
        await using var _fx = fx;
        var cfg = fx.Clients.CreateClient("roamer", serverHost: "vps");
        var (kp, serverPub) = IdentOf(cfg);
        var register = ControlFraming.Serialize(new Register { NodeIdHex = Identity.Display(kp.Id), PubKeyHex = kp.Public.ToHex(), Hostname = "roamer", Network = cfg.Network });

        // T1: the registration an on-path attacker records.
        using var first = new TcpClient();
        await first.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
        var tap = new TapStream(first.GetStream());
        var (firstSession, _) = await ControlSession.ConnectAsync(tap, kp.Private, serverPub, register, cts.Token);
        using var _first = firstSession;
        var recordedT1M1 = tap.Written.ToArray();

        // T1 + 1 min: the node reconnects — this is the live session now.
        using var live = new TcpClient();
        await live.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
        var (session, reply) = await ControlSession.ConnectAsync(live.GetStream(), kp.Private, serverPub, register,
            new ControlSession.HandshakeSeams(Timestamp: Tai64N.Encode(DateTime.UtcNow.AddMinutes(1))), cts.Token);
        using var _session = session;
        Assert.IsType<Registered>(ControlFraming.Deserialize(reply));

        using (var replay = await ControlClient.SendRawAsync(fx.Server, recordedT1M1, cts.Token))
        {
            Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(replay));
        }

        Assert.True(await WaitForLogAsync(log, "refused silently — replayed or stale handshake"));
        await ControlFraming.WriteAsync(session, new ControlPing(), cts.Token);
        Assert.IsType<ControlPong>(await ControlFraming.ReadAsync(session, cts.Token)); // still bound: the replay evicted nothing
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Future_Stamp_Is_Dropped_Silently_And_The_Next_Honest_M1_Succeeds()
    {
        // #212: a stamp beyond the +5-min window is refused exactly like a replay — and it never reaches the floor:
        // the node is not locked out of its own future handshakes, the next honest m1 is admitted.
        using var cts = new CancellationTokenSource(Budget);
        var (fx, log) = Server();
        await using var _fx = fx;
        var cfg = fx.Clients.CreateClient("fast-clock", serverHost: "vps");
        var (kp, serverPub) = IdentOf(cfg);
        var register = ControlFraming.Serialize(new Register { NodeIdHex = Identity.Display(kp.Id), PubKeyHex = kp.Public.ToHex(), Hostname = "fast-clock", Network = cfg.Network });

        using (var future = new TcpClient())
        {
            await future.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
            var counted = new ReadCountingStream(future.GetStream());
            var seams = new ControlSession.HandshakeSeams(Timestamp: Tai64N.Encode(DateTime.UtcNow.AddMinutes(6)));
            await Assert.ThrowsAsync<EndOfStreamException>(() => ControlSession.ConnectAsync(counted, kp.Private, serverPub, register, seams, cts.Token));
            Assert.Equal(0, counted.BytesRead); // no m2 — refused silently, one refusal class with the replay
        }

        Assert.True(await WaitForLogAsync(log, "refused silently — handshake timestamp too far in the future"), "the future stamp must name its own reason");

        // The floor was never poisoned: an honest m1 from the same node follows immediately.
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "fast-clock", cts.Token);
        Assert.NotNull(reg);
        conn.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Stamp_Within_The_Window_Is_Accepted_Equal_And_Older_Stay_Refused()
    {
        // #212: the bound admits a slightly fast clock (+4 min); at the floor the existing replay class stands —
        // an equal stamp or one older than the 5-min past window is refused silently (#269: only a stamp strictly
        // inside (floor − 5 min, floor) recovers — see Backward_Clock_Step_Inside_The_Window_Recovers_And_The_Floor_Holds).
        using var cts = new CancellationTokenSource(Budget);
        var (fx, log) = Server();
        await using var _fx = fx;
        var cfg = fx.Clients.CreateClient("slightly-fast", serverHost: "vps");
        var (kp, serverPub) = IdentOf(cfg);
        var register = ControlFraming.Serialize(new Register { NodeIdHex = Identity.Display(kp.Id), PubKeyHex = kp.Public.ToHex(), Hostname = "slightly-fast", Network = cfg.Network });

        var fastStamp = Tai64N.Encode(DateTime.UtcNow.AddMinutes(4));
        Registered? admitted = null;
        using (var conn = new TcpClient())
        {
            await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
            var (session, reply) = await ControlSession.ConnectAsync(conn.GetStream(), kp.Private, serverPub, register,
                new ControlSession.HandshakeSeams(Timestamp: fastStamp), cts.Token);
            admitted = ControlFraming.Deserialize(reply) as Registered; // accepted: inside the window
            session.Dispose();
        }

        Assert.NotNull(admitted);
        foreach (var stamp in new[] { fastStamp, Tai64N.Encode(DateTime.UtcNow.AddMinutes(-10)) }) // equal to the floor, then older than its past window
        {
            using var conn = new TcpClient();
            await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
            var counted = new ReadCountingStream(conn.GetStream());
            var seams = new ControlSession.HandshakeSeams(Timestamp: stamp);
            await Assert.ThrowsAsync<EndOfStreamException>(() => ControlSession.ConnectAsync(counted, kp.Private, serverPub, register, seams, cts.Token));
            Assert.Equal(0, counted.BytesRead);
        }

        Assert.True(await WaitForLogAsync(log, "refused silently — replayed or stale handshake"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Backward_Clock_Step_Inside_The_Window_Recovers_And_The_Floor_Holds()
    {
        // #269: a client whose clock stepped backwards below the floor (VM snapshot revert, NTP step) recovers on its
        // own — an m1 stamped inside the 5-min past window is admitted, no server restart — but the floor never
        // rewinds: the byte-identical replay of the FLOOR stamp stays refused (had the floor moved back to the
        // in-window stamp, that replay would now look strictly newer), and a stamp older than the window is refused.
        using var cts = new CancellationTokenSource(Budget);
        var (fx, log) = Server();
        await using var _fx = fx;
        var cfg = fx.Clients.CreateClient("snapshot", serverHost: "vps");
        var (kp, serverPub) = IdentOf(cfg);
        var register = ControlFraming.Serialize(new Register { NodeIdHex = Identity.Display(kp.Id), PubKeyHex = kp.Public.ToHex(), Hostname = "snapshot", Network = cfg.Network });

        // The honest registration at stamp T, recorded on the wire — the floor is T.
        using var conn = new TcpClient();
        await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
        var tap = new TapStream(conn.GetStream());
        var (session, _) = await ControlSession.ConnectAsync(tap, kp.Private, serverPub, register, cts.Token);
        using var _session = session;
        var floorM1 = tap.Written.ToArray();

        // The clock is 4 minutes behind: a fresh m1 is admitted — the node is not locked out of its own handshakes.
        using (var stepBack = new TcpClient())
        {
            await stepBack.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
            var (stepSession, stepReply) = await ControlSession.ConnectAsync(stepBack.GetStream(), kp.Private, serverPub, register,
                new ControlSession.HandshakeSeams(Timestamp: Tai64N.Encode(DateTime.UtcNow.AddMinutes(-4))), cts.Token);
            Assert.IsType<Registered>(ControlFraming.Deserialize(stepReply)); // admitted with an m2 — no silent close
            stepSession.Dispose();
        }

        // The floor held at T: the byte-identical replay of the floor m1 is still refused, silently.
        using (var replay = await ControlClient.SendRawAsync(fx.Server, floorM1, cts.Token))
        {
            Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(replay));
        }

        Assert.True(await WaitForLogAsync(log, "refused silently — replayed or stale handshake"), "the floor-stamp replay must name its own reason");

        // Older than the window: refused silently, exactly like before the window existed.
        using (var tooOld = new TcpClient())
        {
            await tooOld.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
            var counted = new ReadCountingStream(tooOld.GetStream());
            var seams = new ControlSession.HandshakeSeams(Timestamp: Tai64N.Encode(DateTime.UtcNow.AddMinutes(-10)));
            await Assert.ThrowsAsync<EndOfStreamException>(() => ControlSession.ConnectAsync(counted, kp.Private, serverPub, register, seams, cts.Token));
            Assert.Equal(0, counted.BytesRead);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Silent_First_Frame_Times_Out_Without_A_Byte()
    {
        var (fx, log) = Server(firstFrameTimeout: TimeSpan.FromSeconds(1));
        await using var _fx = fx;

        using var conn = await ControlClient.SendRawAsync(fx.Server, [], CancellationToken.None); // connect, then nothing
        // Issue #628: 35 s (was 10 s) — the server's first-frame timer callback and the handler's close ride the
        // runner's thread pool, and a storm-stalled handler can hold the silent close past the old window (observed);
        // the budget only bounds how long a real defect takes to surface — a server that never closes still fails the
        // read, and the log line below is enqueued synchronously before the close, so it is already in the queue here.
        Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(conn, timeoutMs: 35_000));
        Assert.True(await WaitForLogAsync(log, "no first frame within 1s"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Foreign_Network_Or_Foreign_Identity_In_The_Register_Is_Dropped_Silently()
    {
        using var cts = new CancellationTokenSource(Budget);
        var (fx, log) = Server();
        await using var _fx = fx;
        var cfg = fx.Clients.CreateClient("work-laptop", serverHost: "vps");
        var (kp, serverPub) = IdentOf(cfg);

        // The server hosts exactly one network: a Register naming another one is refused even for a real record.
        var (c1, r1, j1) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, "work", "work-laptop", cts.Token);
        await AssertDroppedSilentlyAsync(c1, r1, j1);
        Assert.True(await WaitForLogAsync(log, "network 'work' is not hosted"));

        // The handshake proves the key — a Register claiming ANOTHER record's node id under it is refused.
        var other = fx.Clients.CreateClient("victim", serverHost: "vps");
        var otherId = Identity.Display(IdentOf(other).Kp.Id);
        var (c2, r2, j2) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "work-laptop", cts.Token, nodeIdHex: otherId);
        await AssertDroppedSilentlyAsync(c2, r2, j2);
        Assert.True(await WaitForLogAsync(log, "register names another identity than the handshake key"));
        Assert.Empty(fx.Server.SnapshotMembers());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Revoke_Evicts_The_Live_Session_Drops_Its_Next_Handshake_And_Leaves_Others_Connected()
    {
        using var cts = new CancellationTokenSource(Budget);
        var (fx, _) = Server();
        await using var _fx = fx;
        var cfgA = fx.Clients.CreateClient("revoked-one", serverHost: "vps");
        var cfgB = fx.Clients.CreateClient("bystander", serverHost: "vps");
        var (kpA, pubA) = IdentOf(cfgA);
        var (kpB, pubB) = IdentOf(cfgB);

        var (connA, regA, _) = await ControlClient.RawRegisterAsync(fx.Server, kpA, pubA, cfgA.Network, "revoked-one", cts.Token);
        using var _a = connA;
        var (connB, regB, _) = await ControlClient.RawRegisterAsync(fx.Server, kpB, pubB, cfgB.Network, "bystander", cts.Token);
        using var _b = connB;
        Assert.NotNull(regA);
        Assert.NotNull(regB);

        Assert.True(fx.Clients.RevokeClient(cfgA.ClientId!)); // production wiring: ClientRevoked → EvictMember

        // A's live session is closed under it…
        ControlMessage? last;
        do
        {
            try { last = await ControlFraming.ReadAsync(connA.GetStream(), cts.Token); }
            catch (IOException) { last = null; }
        }
        while (last is not null);
        Assert.DoesNotContain(fx.Server.SnapshotMembers(), m => m.NodeIdHex == Identity.Display(kpA.Id));

        // …and its next handshake is dropped without a byte.
        var (again, regAgain, rejAgain) = await ControlClient.RawRegisterAsync(fx.Server, kpA, pubA, cfgA.Network, "revoked-one", cts.Token);
        await AssertDroppedSilentlyAsync(again, regAgain, rejAgain);

        // B never noticed beyond the directory update: its session still answers.
        var streamB = connB.GetStream();
        await ControlFraming.WriteAsync(streamB, new ControlPing(), cts.Token);
        ControlMessage? reply;
        do
        {
            reply = await ControlFraming.ReadAsync(streamB, cts.Token);
        }
        while (reply is PeerJoined or PeerLeft); // directory traffic about A
        Assert.IsType<ControlPong>(reply);
        Assert.Contains(fx.Server.SnapshotMembers(), m => m.NodeIdHex == Identity.Display(kpB.Id));
    }
}
