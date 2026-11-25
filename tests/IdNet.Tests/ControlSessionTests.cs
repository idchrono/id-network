using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

using Crypto = IdNet.Core.Crypto.Crypto;

/// <summary>Plan #17 task 02: the Noise IK control session — handshake over a stream, silent-failure inputs for the
/// responder, the indistinguishability of m1 / m2 on the wire, and the sealed strict-sequence transport.</summary>
public class ControlSessionTests
{
    private static readonly byte[] RegisterJson = Encoding.UTF8.GetBytes(
        """{"t":"register","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","Hostname":"phone","Network":"default"}""");

    private static readonly byte[] RegisteredJson = Encoding.UTF8.GetBytes(
        """{"t":"registered","AssignedIp":"100.64.0.2","Peers":[],"DataToken":"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"}""");

    private sealed record Keys(byte[] ClientPriv, byte[] ClientPub, byte[] ServerPriv, byte[] ServerPub)
    {
        public static Keys Fresh()
        {
            var clientPriv = Crypto.GeneratePrivateKey();
            var serverPriv = Crypto.GeneratePrivateKey();
            return new Keys(clientPriv, Crypto.PublicKeyFromPrivate(clientPriv), serverPriv, Crypto.PublicKeyFromPrivate(serverPriv));
        }
    }

    [Fact]
    public async Task Handshake_Then_Framed_Messages_Flow_Both_Ways()
    {
        var k = Keys.Fresh();
        var (clientStream, serverStream) = InMemoryDuplex.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            var incoming = await ControlSession.AcceptAsync(serverStream, k.ServerPriv, cts.Token);
            Assert.Equal(k.ClientPub, incoming.RemoteStaticPub);
            Assert.Equal(RegisterJson, incoming.Payload);
            Assert.True(Tai64N.TryDecode(incoming.Timestamp, out var stamp));
            Assert.InRange(stamp, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
            return await incoming.CompleteAsync(RegisteredJson, cts.Token);
        });

        var (client, reply) = await ControlSession.ConnectAsync(clientStream, k.ClientPriv, k.ServerPub, RegisterJson, cts.Token);
        using var server = await serverTask;
        using var clientSession = client;

        Assert.Equal(RegisteredJson, reply);
        Assert.True(client.IsInitiator);
        Assert.False(server.IsInitiator);
        Assert.Equal(k.ServerPub, client.RemoteStaticPub);
        Assert.Equal(k.ClientPub, server.RemoteStaticPub);
        Assert.Equal(client.HandshakeHash, server.HandshakeHash);
        Assert.Equal(client.Keys.TcpC2S, server.Keys.TcpC2S);
        Assert.Equal(client.LocalKeys.Udp.Send, server.LocalKeys.Udp.Recv);
        Assert.Equal(client.LocalKeys.Link.Recv, server.LocalKeys.Link.Send);

        for (var i = 0; i < 5; i++)
        {
            await ControlFraming.WriteAsync(client, new ControlPing(), cts.Token);
            Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(server, cts.Token));
            await ControlFraming.WriteAsync(server, new ControlPong(), cts.Token);
            Assert.IsType<ControlPong>(await ControlFraming.ReadAsync(client, cts.Token));
        }

        // Several frames in a row in one direction, then the other.
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        await ControlFraming.WriteAsync(client, new DataLinkHello { NodeIdHex = "2397429a87d7d9ba0bbcf46f399ec017", Token = token }, cts.Token);
        await ControlFraming.WriteAsync(client, new ControlPing(), cts.Token);
        await ControlFraming.WriteAsync(server, new DataLinkAccepted(), cts.Token);
        Assert.Equal(token, Assert.IsType<DataLinkHello>(await ControlFraming.ReadAsync(server, cts.Token)).Token);
        Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(server, cts.Token));
        Assert.IsType<DataLinkAccepted>(await ControlFraming.ReadAsync(client, cts.Token));

        clientStream.Dispose(); // EOF reaches the server as a clean end of stream
        Assert.Null(await ControlFraming.ReadAsync(server, cts.Token));
    }

    [Fact]
    public async Task Handshake_Works_Over_Loopback_Tcp()
    {
        var k = Keys.Fresh();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serverTask = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync(cts.Token);
                var incoming = await ControlSession.AcceptAsync(accepted.GetStream(), k.ServerPriv, cts.Token);
                using var session = await incoming.CompleteAsync(RegisteredJson, cts.Token);
                var msg = await ControlFraming.ReadAsync(session, cts.Token);
                await ControlFraming.WriteAsync(session, new ControlPong(), cts.Token);
                return msg;
            });

            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            var (client, reply) = await ControlSession.ConnectAsync(tcp.GetStream(), k.ClientPriv, k.ServerPub, RegisterJson, cts.Token);
            using (client)
            {
                Assert.Equal(RegisteredJson, reply);
                await ControlFraming.WriteAsync(client, new ControlPing(), cts.Token);
                Assert.IsType<ControlPong>(await ControlFraming.ReadAsync(client, cts.Token));
            }

            Assert.IsType<ControlPing>(await serverTask);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Wrong_Server_Key_Fails_On_M1_And_The_Responder_Writes_Nothing()
    {
        var k = Keys.Fresh();
        var otherServerPub = Crypto.PublicKeyFromPrivate(Crypto.GeneratePrivateKey()); // stale config / wrong server
        var (clientStream, serverStream) = InMemoryDuplex.Create();
        var serverTap = new TapStream(serverStream);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var clientTask = ControlSession.ConnectAsync(clientStream, k.ClientPriv, otherServerPub, RegisterJson, cts.Token);
        await Assert.ThrowsAsync<CryptographicFailure>(() => ControlSession.AcceptAsync(serverTap, k.ServerPriv, cts.Token));
        Assert.Empty(serverTap.Written.ToArray());

        serverTap.Dispose(); // the caller closes silently; the client sees EOF instead of an m2
        await Assert.ThrowsAsync<EndOfStreamException>(() => clientTask);
    }

    public static TheoryData<string> GarbageCases => new()
    {
        "random-body",      // plausible length, random bytes
        "huge-length",      // length prefix beyond the Noise maximum
        "short-length",     // shorter than any m1
        "negative-length",  // sign bit set
    };

    [Theory]
    [MemberData(nameof(GarbageCases))]
    public async Task Garbage_M1_Fails_And_The_Responder_Writes_Nothing(string kind)
    {
        var k = Keys.Fresh();
        var bytes = kind switch
        {
            "random-body" => Framed(RandomNumberGenerator.GetBytes(180)),
            "huge-length" => [0x00, 0x10, 0x00, 0x00, .. RandomNumberGenerator.GetBytes(64)],
            "short-length" => Framed(RandomNumberGenerator.GetBytes(40)),
            "negative-length" => [0xFF, 0x00, 0x00, 0x10, .. RandomNumberGenerator.GetBytes(64)],
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var tap = new TapStream(new MemoryStream(bytes));

        await Assert.ThrowsAsync<CryptographicFailure>(() => ControlSession.AcceptAsync(tap, k.ServerPriv, CancellationToken.None));
        Assert.Empty(tap.Written.ToArray());
    }

    [Fact]
    public async Task Garbage_Random_M1_Bodies_Never_Authenticate()
    {
        var k = Keys.Fresh();
        for (var i = 0; i < 50; i++)
        {
            var body = RandomNumberGenerator.GetBytes(NoiseIK.Message1Length(13) + RandomNumberGenerator.GetInt32(200));
            await Assert.ThrowsAsync<CryptographicFailure>(
                () => ControlSession.AcceptAsync(new MemoryStream(Framed(body)), k.ServerPriv, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Plain_Json_Register_Frame_Fails()
    {
        var k = Keys.Fresh();
        var nodeId = Identity.Display(Identity.Fingerprint(k.ClientPub));
        // The pre-#17 probe: a plain [len]{"t":"register",…} frame, long enough to reach the AEAD (not just the length check).
        ControlMessage register = new Register
        {
            NodeIdHex = nodeId,
            PubKeyHex = k.ClientPub.ToHex(),
            Hostname = "prober-with-a-reasonably-long-hostname",
            Network = "default",
        };
        var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, register, CancellationToken.None);
        Assert.True(ms.Length - 4 >= NoiseIK.Message1Length(13), "the probe frame must be long enough to be decrypted");
        var tap = new TapStream(new MemoryStream(ms.ToArray()));

        await Assert.ThrowsAsync<CryptographicFailure>(() => ControlSession.AcceptAsync(tap, k.ServerPriv, CancellationToken.None));
        Assert.Empty(tap.Written.ToArray());

        // A short plain frame ({"t":"ping"}) fails on its length alone.
        var ping = new MemoryStream();
        await ControlFraming.WriteAsync(ping, new ControlPing(), CancellationToken.None);
        ping.Position = 0;
        await Assert.ThrowsAsync<CryptographicFailure>(() => ControlSession.AcceptAsync(ping, k.ServerPriv, CancellationToken.None));
    }

    [Fact]
    public async Task Abort_Closes_Without_Writing_And_The_Client_Sees_Eof()
    {
        var k = Keys.Fresh();
        var (clientStream, serverStream) = InMemoryDuplex.Create();
        var serverTap = new TapStream(serverStream);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var clientTask = ControlSession.ConnectAsync(clientStream, k.ClientPriv, k.ServerPub, RegisterJson, cts.Token);
        var incoming = await ControlSession.AcceptAsync(serverTap, k.ServerPriv, cts.Token);
        Assert.Equal(k.ClientPub, incoming.RemoteStaticPub); // authenticated, but admission says no
        incoming.Abort();

        Assert.Empty(serverTap.Written.ToArray());
        await Assert.ThrowsAsync<EndOfStreamException>(() => clientTask);
        await Assert.ThrowsAsync<InvalidOperationException>(() => incoming.CompleteAsync(RegisteredJson, cts.Token));
    }

    [Fact]
    public async Task Tampered_M2_Fails_On_The_Initiator()
    {
        var k = Keys.Fresh();
        var (clientStream, serverStream) = InMemoryDuplex.Create();
        var corrupting = new TapStream(serverStream) { FlipWrittenByteAt = 4 + 40 }; // inside enc(payload) of m2
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var clientTask = ControlSession.ConnectAsync(clientStream, k.ClientPriv, k.ServerPub, RegisterJson, cts.Token);
        var incoming = await ControlSession.AcceptAsync(corrupting, k.ServerPriv, cts.Token);
        using var server = await incoming.CompleteAsync(RegisteredJson, cts.Token);

        await Assert.ThrowsAsync<CryptographicFailure>(() => clientTask);
    }

    [Fact]
    public async Task Handshake_Is_Bounded_By_The_Callers_Token()
    {
        var k = Keys.Fresh();
        var (_, serverStream) = InMemoryDuplex.Create(); // the client never sends m1
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ControlSession.AcceptAsync(serverStream, k.ServerPriv, cts.Token));
    }

    [Fact]
    public async Task Thousands_Of_Handshakes_Look_Uniform_On_The_Wire_And_Vary_In_Length()
    {
        // ≥ 1000 handshakes, in memory: bytes 4..35 of m1 and m2 (the Elligator2 representatives right after the length
        // prefix) must look like coin flips bit by bit, and the frame lengths must vary with the random padding.
        const int Handshakes = 2000;
        const int Bits = 32 * 8;
        var k = Keys.Fresh();
        var m1Ones = new int[Bits];
        var m2Ones = new int[Bits];
        var m1Lengths = new ConcurrentDictionary<int, byte>();
        var m2Lengths = new ConcurrentDictionary<int, byte>();
        var started = DateTime.UtcNow;

        await Parallel.ForEachAsync(Enumerable.Range(0, Handshakes), new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            async (_, ct) =>
            {
                var (clientStream, serverStream) = InMemoryDuplex.Create();
                var clientTap = new TapStream(clientStream);
                var serverTap = new TapStream(serverStream);
                var clientTask = ControlSession.ConnectAsync(clientTap, k.ClientPriv, k.ServerPub, RegisterJson, ct);
                var incoming = await ControlSession.AcceptAsync(serverTap, k.ServerPriv, ct);
                using var server = await incoming.CompleteAsync(RegisteredJson, ct);
                using var client = (await clientTask).Session;

                var m1 = clientTap.Written.ToArray();
                var m2 = serverTap.Written.ToArray();
                Assert.Equal(m1.Length - 4, BinaryPrimitives.ReadInt32BigEndian(m1));
                Assert.Equal(m2.Length - 4, BinaryPrimitives.ReadInt32BigEndian(m2));
                CountBits(m1.AsSpan(4, 32), m1Ones);
                CountBits(m2.AsSpan(4, 32), m2Ones);
                m1Lengths.TryAdd(m1.Length, 0);
                m2Lengths.TryAdd(m2.Length, 0);
            });

        var elapsed = DateTime.UtcNow - started;
        for (var bit = 0; bit < Bits; bit++)
        {
            Assert.InRange(m1Ones[bit] / (double)Handshakes, 0.44, 0.56);
            Assert.InRange(m2Ones[bit] / (double)Handshakes, 0.44, 0.56);
        }

        Assert.True(m1Lengths.Count > 10, $"m1 lengths should vary with padding, saw {m1Lengths.Count} distinct");
        Assert.True(m2Lengths.Count > 10, $"m2 lengths should vary with padding, saw {m2Lengths.Count} distinct");
        Assert.All(m1Lengths.Keys, len => Assert.InRange(len, 4 + NoiseIK.Message1Length(13 + RegisterJson.Length),
            4 + NoiseIK.Message1Length(13 + RegisterJson.Length + ControlSession.HandshakeMaxPad)));
        Assert.All(m2Lengths.Keys, len => Assert.InRange(len, 4 + NoiseIK.Message2Length(1 + RegisteredJson.Length),
            4 + NoiseIK.Message2Length(1 + RegisteredJson.Length + ControlSession.HandshakeMaxPad)));
        Assert.True(elapsed < TimeSpan.FromSeconds(30), $"{Handshakes} handshakes took {elapsed}");
    }

    private static void CountBits(ReadOnlySpan<byte> bytes, int[] ones)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            for (var b = 0; b < 8; b++)
            {
                if ((bytes[i] >> b & 1) == 1)
                {
                    Interlocked.Increment(ref ones[i * 8 + b]);
                }
            }
        }
    }

    // ---- transport ------------------------------------------------------------------------

    private static (ControlSession Client, ControlSession Server, MemoryStream Wire) TransportPair()
    {
        var keys = SessionKeys.Derive(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        var wire = new MemoryStream();
        var client = new ControlSession(wire, keys, isInitiator: true, new byte[32], new byte[32]);
        var server = new ControlSession(wire, keys, isInitiator: false, new byte[32], new byte[32]);
        return (client, server, wire);
    }

    private static List<byte[]> SplitFrames(byte[] wire)
    {
        var frames = new List<byte[]>();
        for (var off = 0; off < wire.Length;)
        {
            var len = BinaryPrimitives.ReadInt32BigEndian(wire.AsSpan(off));
            frames.Add(wire.AsSpan(off, 4 + len).ToArray());
            off += 4 + len;
        }

        return frames;
    }

    [Fact]
    public async Task Tampered_Transport_Frame_Makes_The_Read_Throw()
    {
        var (client, server, wire) = TransportPair();
        await ControlFraming.WriteAsync(client, new ControlPing(), CancellationToken.None);
        var bytes = wire.ToArray();
        for (var i = 4; i < bytes.Length; i++)
        {
            var copy = (byte[])bytes.Clone();
            copy[i] ^= 0x01;
            var reader = new ControlSession(new MemoryStream(copy), server.Keys, isInitiator: false, new byte[32], new byte[32]);
            await Assert.ThrowsAsync<InvalidDataException>(() => ControlFraming.ReadAsync(reader, CancellationToken.None));
        }

        var intact = new ControlSession(new MemoryStream(bytes), server.Keys, isInitiator: false, new byte[32], new byte[32]);
        Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(intact, CancellationToken.None));
    }

    [Fact]
    public async Task Transport_Rejects_Repeat_Gap_Reorder_And_Wrong_Direction()
    {
        var (client, server, wire) = TransportPair();
        for (var i = 0; i < 3; i++)
        {
            await ControlFraming.WriteAsync(client, new ControlPing(), CancellationToken.None);
        }

        var f = SplitFrames(wire.ToArray());
        Assert.Equal(3, f.Count);

        async Task<Exception?> ReadAll(params byte[][] frames)
        {
            var reader = new ControlSession(new MemoryStream(frames.SelectMany(x => x).ToArray()), server.Keys, isInitiator: false, new byte[32], new byte[32]);
            return await Record.ExceptionAsync(async () =>
            {
                for (var i = 0; i < frames.Length; i++)
                {
                    Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(reader, CancellationToken.None));
                }
            });
        }

        Assert.Null(await ReadAll(f[0], f[1], f[2]));
        Assert.IsType<InvalidDataException>(await ReadAll(f[0], f[0]));       // repeat
        Assert.IsType<InvalidDataException>(await ReadAll(f[0], f[2]));       // gap
        Assert.IsType<InvalidDataException>(await ReadAll(f[1], f[0]));       // reorder (first must be seq 0)

        // A frame the client sealed (tcp-c2s) does not open on the client's own receive side (tcp-s2c).
        var self = new ControlSession(new MemoryStream(f[0]), client.Keys, isInitiator: true, new byte[32], new byte[32]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ControlFraming.ReadAsync(self, CancellationToken.None));
    }

    [Fact]
    public async Task Transport_Frames_Are_Padded_And_Rejects_Bad_Lengths()
    {
        var (client, _, wire) = TransportPair();
        var lengths = new HashSet<int>();
        for (var i = 0; i < 64; i++)
        {
            wire.SetLength(0);
            await ControlFraming.WriteAsync(client, new ControlPing(), CancellationToken.None);
            lengths.Add((int)wire.Length);
            Assert.InRange((int)wire.Length, 4 + SessionCipher.Overhead + 16, 4 + SessionCipher.Overhead + 16 + SessionCipher.ControlMaxPad);
        }

        Assert.True(lengths.Count > 5, $"padding should vary frame lengths, saw {lengths.Count}");

        foreach (var len in new[] { 0, SessionCipher.Overhead - 1, int.MaxValue, -1 })
        {
            var frame = new byte[4 + 64];
            BinaryPrimitives.WriteInt32BigEndian(frame, len);
            var (_, server, _) = TransportPair();
            var reader = new ControlSession(new MemoryStream(frame), server.Keys, isInitiator: false, new byte[32], new byte[32]);
            await Assert.ThrowsAsync<InvalidDataException>(() => ControlFraming.ReadAsync(reader, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Concurrent_Writers_Keep_Wire_Order_Equal_To_Sequence_Order()
    {
        var (client, server, wire) = TransportPair();
        await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => ControlFraming.WriteAsync(client, new ControlPing(), CancellationToken.None))));

        var reader = new ControlSession(new MemoryStream(wire.ToArray()), server.Keys, isInitiator: false, new byte[32], new byte[32]);
        for (var i = 0; i < 200; i++)
        {
            Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(reader, CancellationToken.None));
        }

        Assert.Null(await ControlFraming.ReadAsync(reader, CancellationToken.None));
    }

    [Fact]
    public async Task Switching_Tcp_Keys_Continues_The_Stream_Under_The_New_Keys()
    {
        var k = Keys.Fresh();
        var (clientStream, serverStream) = InMemoryDuplex.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () => await (await ControlSession.AcceptAsync(serverStream, k.ServerPriv, cts.Token)).CompleteAsync(RegisteredJson, cts.Token));
        var (client, _) = await ControlSession.ConnectAsync(clientStream, k.ClientPriv, k.ServerPub, RegisterJson, cts.Token);
        using var clientSession = client;
        using var server = await serverTask;

        await ControlFraming.WriteAsync(client, new ControlPing(), cts.Token);
        Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(server, cts.Token));

        var c2s = RandomNumberGenerator.GetBytes(32);
        var s2c = RandomNumberGenerator.GetBytes(32);
        await client.SwitchSendKeyAsync(c2s, cts.Token);
        client.SwitchReceiveKey(s2c);
        await server.SwitchSendKeyAsync(s2c, cts.Token);
        server.SwitchReceiveKey(c2s);

        for (var i = 0; i < 3; i++)
        {
            await ControlFraming.WriteAsync(client, new ControlPing(), cts.Token);
            Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(server, cts.Token));
            await ControlFraming.WriteAsync(server, new ControlPong(), cts.Token);
            Assert.IsType<ControlPong>(await ControlFraming.ReadAsync(client, cts.Token));
        }

        // The server moves its receive key on while the client keeps sealing under the previous one: refused.
        server.SwitchReceiveKey(RandomNumberGenerator.GetBytes(32));
        await ControlFraming.WriteAsync(client, new ControlPing(), cts.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => ControlFraming.ReadAsync(server, cts.Token));
    }

    private static byte[] Framed(byte[] body)
    {
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    // ---- update-signing key in the registration (spec #210) -----------------------------------------

    [Fact]
    public async Task Registration_Carries_The_Update_Sign_Key_And_Omits_It_Without_A_Holder()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        const string Hex = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

        await using (var fx = MeshServerFixture.Create(updateSignPublicKey: () => Hex))
        {
            var (cfg, kp) = fx.Mint("signed-reg");
            var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "signed-reg", cts.Token);
            Assert.NotNull(reg);
            Assert.Equal(Hex, reg!.UpdateSignPublicHex); // the client learns the key that signs the manifest it will verify
            conn.Dispose();
        }

        // No key wired (downloads off, or an older server): the field is absent on the wire and null on parse — the pre-#213 shape.
        await using (var plain = MeshServerFixture.Create())
        {
            var (cfg, kp) = plain.Mint("plain-reg");
            var (conn, reg, _) = await ControlClient.RawRegisterAsync(plain.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "plain-reg", cts.Token);
            Assert.NotNull(reg);
            Assert.Null(reg!.UpdateSignPublicHex);
            conn.Dispose();
        }
    }

    [Fact]
    public async Task MeshNode_Learns_The_Update_Key_And_A_ReRegistration_Refreshes_It()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var key = new string('a', 64);
        await using var fx = MeshServerFixture.Create(updateSignPublicKey: () => key); // the closure re-reads per registration, like the store
        var (tunNode, tunPeer) = LoopbackTun.CreatePair();
        using var _peer = tunPeer; // hold the tunnel's other end open for the test's lifetime
        await using var node = fx.Node(tunNode);

        await node.StartAsync(cts.Token);
        Assert.NotNull(node.OverlayIp); // registered
        Assert.Equal(key, node.UpdateSignPublicHex); // learned from this registration's Registered

        // Rotation on the server: the next registration carries the new key — MeshNode is the client-side rotation carrier.
        key = new string('b', 64);
        Assert.True(fx.Server.EvictMember(node.NodeIdHex)); // drop the control link; the supervisor re-registers

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (node.UpdateSignPublicHex != key && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, cts.Token);
        }

        Assert.Equal(key, node.UpdateSignPublicHex); // refreshed — never un-set, always the last key the wire carried
    }
}

/// <summary>An in-memory full-duplex byte stream pair (two pipes): what one side writes the other reads; disposing a
/// side ends the other side's reads with EOF.</summary>
internal sealed class InMemoryDuplex : Stream
{
    private readonly Stream _read;
    private readonly Stream _write;
    private readonly PipeWriter _writer;

    private InMemoryDuplex(Pipe readFrom, Pipe writeTo)
    {
        _read = readFrom.Reader.AsStream();
        _writer = writeTo.Writer;
        _write = writeTo.Writer.AsStream();
    }

    public static (InMemoryDuplex A, InMemoryDuplex B) Create()
    {
        var options = new PipeOptions(pauseWriterThreshold: 0); // no back-pressure: tests write several frames before reading
        var aToB = new Pipe(options);
        var bToA = new Pipe(options);
        return (new InMemoryDuplex(bToA, aToB), new InMemoryDuplex(aToB, bToA));
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _read.ReadAsync(buffer, cancellationToken);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _write.WriteAsync(buffer, cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);
    public override void Write(byte[] buffer, int offset, int count) => _write.Write(buffer, offset, count);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _writer.Complete();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Pass-through stream that records every written byte and can corrupt one written byte (by absolute offset).</summary>
internal sealed class TapStream(Stream inner) : Stream
{
    private long _writtenSoFar;

    public MemoryStream Written { get; } = new();

    public long FlipWrittenByteAt { get; init; } = -1;

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var copy = buffer.ToArray();
        if (FlipWrittenByteAt >= _writtenSoFar && FlipWrittenByteAt < _writtenSoFar + copy.Length)
        {
            copy[FlipWrittenByteAt - _writtenSoFar] ^= 0x01;
        }

        _writtenSoFar += copy.Length;
        lock (Written)
        {
            Written.Write(copy);
        }

        return inner.WriteAsync(copy, cancellationToken);
    }

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
