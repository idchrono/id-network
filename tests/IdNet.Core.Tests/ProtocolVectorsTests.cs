using System.Net;
using System.Text;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using System.Text.Json;
using Xunit;

namespace IdNet.Tests;

/// <summary>Golden vectors from knowledge-base/core/PROTOCOL.md — any change here means a breaking wire-protocol change and
/// must be reflected in the spec (and every other implementation, e.g. the Android client).</summary>
public class ProtocolVectorsTests
{
    private static readonly byte[] PrivA = Enumerable.Repeat((byte)0x41, 32).ToArray();
    private const string PubAHex = "7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Identity_Fingerprint()
    {
        var pub = Crypto.PublicKeyFromPrivate(PrivA);
        Assert.Equal(PubAHex, Convert.ToHexString(pub).ToLowerInvariant());

        var nodeIdHex = Identity.Display(Identity.Fingerprint(pub));
        Assert.Equal("2397429a87d7d9ba0bbcf46f399ec017", nodeIdHex);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Wire_Envelope_And_Endpoint_Encoding()
    {
        var src = new byte[16]; for (int i = 0; i < 16; i++)
        {
            src[i] = (byte)(0xA0 + i);
        }

        var dst = new byte[16]; for (int i = 0; i < 16; i++)
        {
            dst[i] = (byte)i;
        }

        Assert.Equal("49444e3106a0a1a2a3a4a5a6a7a8a9aaabacadaeaf000102030405060708090a0b0c0d0e0f",
            Convert.ToHexString(Wire.Encode(UdpType.WhoAmI, src, dst, Array.Empty<byte>())).ToLowerInvariant());

        var ep = Wire.EncodeEndpoint(new IPEndPoint(IPAddress.Parse("203.0.113.9"), 7443));
        Assert.Equal("00cb0071091d13", Convert.ToHexString(ep).ToLowerInvariant()); // [v4][addr][port BE]

        var back = Wire.DecodeEndpoint(ep);
        Assert.NotNull(back); Assert.Equal("203.0.113.9:7443", back!.ToString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Noise_Transcript_Hash()
    {
        var eA = new byte[32]; for (int i = 0; i < 32; i++)
        {
            eA[i] = (byte)i;
        }

        var eB = new byte[32]; for (int i = 0; i < 32; i++)
        {
            eB[i] = (byte)(i + 1);
        }

        Assert.Equal("8389838c8fd0e79c8b98e84a1a5967e873885c4c18b58b29aa9a121d28e9a93c",
            Convert.ToHexString(Handshake.Transcript(eA, eB, Crypto.PublicKeyFromPrivate(PrivA))).ToLowerInvariant());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CipherState_First_Frame_Is_Deterministic()
    {
        var cs = new CipherState(Enumerable.Repeat((byte)0x42, 32).ToArray());
        Assert.Equal("000000000000000030028a4e69bbfcd0992cfae27ebf35980c5bebea4e", // counter(0) || ct||tag
            Convert.ToHexString(cs.Seal(Encoding.UTF8.GetBytes("idnet"))).ToLowerInvariant());
    }

    // ---- Session layer (plan #17): Noise IK message shape and the control transport frame ----------------------

    private static readonly byte[] ServerPriv = Enumerable.Repeat((byte)0x53, 32).ToArray();

    /// <summary>A deterministic Elligator2 hidden ephemeral: the first SHA-256(label ‖ i) whose dirty public key has a
    /// representative (tweak 0).</summary>
    private static EphemeralKeyPair FixedHiddenEphemeral(string label)
    {
        for (byte i = 0; ; i++)
        {
            var priv = Crypto.Sha256([.. Encoding.ASCII.GetBytes(label), i]);
            var representative = new byte[32];
            if (Elligator2.TryEncode(Elligator2.DirtyPublicKey(priv), 0, representative))
            {
                return new EphemeralKeyPair(priv, representative);
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Session_IK_Message_Shape()
    {
        var clientE = FixedHiddenEphemeral("idnet-vector-client-e");
        var serverE = FixedHiddenEphemeral("idnet-vector-server-e");
        var stamp = Tai64N.Encode(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal("400000006955b90a00000000", Convert.ToHexString(stamp).ToLowerInvariant());
        var register = Encoding.UTF8.GetBytes("""{"t":"register"}""");
        var registered = Encoding.UTF8.GetBytes("""{"t":"registered"}""");
        var clientSeams = new ControlSession.HandshakeSeams(clientE, stamp, [0xEE, 0xEE, 0xEE]);
        var serverSeams = new ControlSession.HandshakeSeams(serverE, FixedPad: [0xDD, 0xDD]);

        var (clientStream, serverStream) = InMemoryDuplex.Create();
        var clientTap = new TapStream(clientStream);
        var serverTap = new TapStream(serverStream);
        var clientTask = ControlSession.ConnectAsync(clientTap, PrivA, Crypto.PublicKeyFromPrivate(ServerPriv), register, clientSeams, CancellationToken.None);
        var incoming = await ControlSession.AcceptAsync(serverTap, ServerPriv, serverSeams, CancellationToken.None);
        Assert.Equal(PubAHex, Convert.ToHexString(incoming.RemoteStaticPub).ToLowerInvariant());
        Assert.Equal(stamp, incoming.Timestamp);
        Assert.Equal(register, incoming.Payload);
        using var server = await incoming.CompleteAsync(registered, CancellationToken.None);
        var (client, reply) = await clientTask;
        using var _ = client;
        Assert.Equal(registered, reply);

        // m1 = [len 4][e 32][enc(s) 32+16][enc(TAI64N 12 ‖ padLen 1 ‖ JSON ‖ pad) + 16]
        var m1 = clientTap.Written.ToArray();
        Assert.Equal(4 + 32 + 48 + 12 + 1 + register.Length + 3 + 16, m1.Length);
        Assert.Equal(m1.Length - 4, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(m1));
        Assert.Equal(clientE.Wire, m1[4..36]);
        // m2 = [len 4][e 32][enc(padLen 1 ‖ JSON ‖ pad) + 16]
        var m2 = serverTap.Written.ToArray();
        Assert.Equal(4 + 32 + 1 + registered.Length + 2 + 16, m2.Length);
        Assert.Equal(m2.Length - 4, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(m2));
        Assert.Equal(serverE.Wire, m2[4..36]);

        // Fixed keys, ephemerals, stamp and padding make the whole exchange deterministic.
        Assert.Equal("115c33e24463083121565df2a82f8a68cba876fd0fa31f7dfea570ad18ec850e", Convert.ToHexString(Crypto.Sha256(m1)).ToLowerInvariant());
        Assert.Equal("e9704ac22ebfed65f7832f7e34c8b4c3811079efd59638cf97af7e42a1fea807", Convert.ToHexString(Crypto.Sha256(m2)).ToLowerInvariant());
        Assert.Equal("aa2d862dec207fcd575c98c49f0b2908b6fe3b4ed826dbb38796ff1ecf011f4f", Convert.ToHexString(client.HandshakeHash).ToLowerInvariant());
        Assert.Equal("d72fa3da6db8e8cd3c77b0c3e96a0a49dc9815346cd4e51feb87d976aa4e0971", Convert.ToHexString(client.Keys.TcpC2S).ToLowerInvariant());
        Assert.Equal(client.HandshakeHash, server.HandshakeHash);
        Assert.Equal(client.Keys.TcpC2S, server.Keys.TcpC2S);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Session_Transport_Frame_Layout()
    {
        var keys = SessionKeys.Derive(
            Enumerable.Repeat((byte)0x01, 32).ToArray(),
            Enumerable.Repeat((byte)0x02, 32).ToArray(),
            Enumerable.Repeat((byte)0x03, 32).ToArray());
        var ping = new MemoryStream();
        await ControlFraming.WriteAsync(ping, new ControlPing(), CancellationToken.None);
        var inner = ping.ToArray(); // [len 4]{"t":"ping"}

        // Hand-built per the spec: [len 4][nonce 12][ChaCha20-Poly1305_tcp-c2s(seq u64 BE ‖ padLen ‖ frame ‖ pad) ‖ tag 16].
        var nonce = Enumerable.Range(0, 12).Select(i => (byte)i).ToArray();
        byte[] pad = [0xAA, 0xAA, 0xAA];
        byte[] plain = [0, 0, 0, 0, 0, 0, 0, 0, (byte)pad.Length, .. inner, .. pad];
        var ct = new byte[plain.Length];
        var tag = new byte[16];
        using (var aead = new System.Security.Cryptography.ChaCha20Poly1305(keys.TcpC2S))
        {
            aead.Encrypt(nonce, plain, ct, tag);
        }

        var body = nonce.Concat(ct).Concat(tag).ToArray();
        var frame = new byte[4 + body.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        Assert.Equal(4 + 12 + 8 + 1 + inner.Length + pad.Length + 16, frame.Length);
        Assert.Equal("00000038000102030405060708090a0b29ea928dda94b540706319d0001c63543ac868b84acd0c35417e707e865dde3729a6a0a35b3bf19c150e2e62", Convert.ToHexString(frame).ToLowerInvariant());

        // The server side (receives tcp-c2s) opens it and re-emits the inner ControlFraming frame.
        using var server = new ControlSession(new MemoryStream(frame), keys, isInitiator: false, new byte[32], new byte[32]);
        Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(server, CancellationToken.None));

        // And a frame the client side seals has exactly that layout, with seq 0 then 1.
        var wire = new MemoryStream();
        using var client = new ControlSession(wire, keys, isInitiator: true, new byte[32], new byte[32]);
        for (ulong seq = 0; seq < 2; seq++)
        {
            wire.SetLength(0);
            await ControlFraming.WriteAsync(client, new ControlPing(), CancellationToken.None);
            var sealedFrame = wire.ToArray();
            var len = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(sealedFrame);
            Assert.Equal(sealedFrame.Length - 4, len);
            var opened = new byte[len - 12 - 16];
            using (var aead = new System.Security.Cryptography.ChaCha20Poly1305(keys.TcpC2S))
            {
                aead.Decrypt(sealedFrame.AsSpan(4, 12), sealedFrame.AsSpan(16, opened.Length), sealedFrame.AsSpan(16 + opened.Length, 16), opened);
            }

            Assert.Equal(seq, System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(opened));
            var padLen = opened[8];
            Assert.InRange(padLen, 0, 64);
            Assert.Equal(8 + 1 + inner.Length + padLen, opened.Length);
            Assert.Equal(inner, opened[9..(9 + inner.Length)]);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Control_Json_Framing_Is_Stable()
    {
        ControlMessage reg = new Register
        {
            NodeIdHex = "2397429a87d7d9ba0bbcf46f399ec017",
            PubKeyHex = PubAHex,
            Hostname = "phone",
            Gateway = true,
            Network = "default",
        };
        // Register carries no DNS capability bit (plan dns-two-mode-unification removed it) and no MAC (plan per-client-keys: it rides
        // inside the session handshake's m1, which already proves the node key).
        Assert.Equal("""{"t":"register","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","PubKeyHex":"7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522","Hostname":"phone","Gateway":true,"Network":"default"}""",
            Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(reg, ControlFraming.Json)));

        // Plan tcp-badge #186: a tcp register carries one extra optional key (declaration order: before Network) —
        // the udp register above keeps its pre-#186 bytes, that stability is the point of this golden.
        ControlMessage tcpReg = new Register
        {
            NodeIdHex = "2397429a87d7d9ba0bbcf46f399ec017",
            PubKeyHex = PubAHex,
            Hostname = "phone",
            Gateway = true,
            Network = "default",
            Transport = "tcp",
        };
        Assert.Equal("""{"t":"register","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","PubKeyHex":"7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522","Hostname":"phone","Gateway":true,"Transport":"tcp","Network":"default"}""",
            Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(tcpReg, ControlFraming.Json)));

        Assert.Equal("""{"t":"ping"}""", // serialized as the base type — discriminator first, nulls omitted
            Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes((ControlMessage)new ControlPing(), ControlFraming.Json)));
    }

    private const string TokenHex = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void DataLink_Control_Json_Is_Stable()
    {
        ControlMessage hello = new DataLinkHello { NodeIdHex = "2397429a87d7d9ba0bbcf46f399ec017", Token = TokenHex };
        Assert.Equal("""{"t":"data-link","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","Token":"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"}""",
            Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(hello, ControlFraming.Json)));

        Assert.Equal("""{"t":"data-link-ok"}""",
            Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes((ControlMessage)new DataLinkAccepted(), ControlFraming.Json)));

        ControlMessage reg = new Registered { AssignedIp = "100.64.0.2", Peers = new(), DataToken = TokenHex };
        Assert.Equal("""{"t":"registered","AssignedIp":"100.64.0.2","Peers":[],"DataToken":"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"}""",
            Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(reg, ControlFraming.Json)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Registered_Without_DataToken_Is_Rejected()
        => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ControlMessage>("""{"t":"registered","AssignedIp":"100.64.0.2","Peers":[]}""", ControlFraming.Json));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ControlFraming_Reads_DataLink_Messages_As_Typed()
    {
        var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, new DataLinkHello { NodeIdHex = "2397429a87d7d9ba0bbcf46f399ec017", Token = TokenHex }, CancellationToken.None);
        await ControlFraming.WriteAsync(ms, new DataLinkAccepted(), CancellationToken.None);
        ms.Position = 0;

        var hello = Assert.IsType<DataLinkHello>(await ControlFraming.ReadAsync(ms, CancellationToken.None));
        Assert.Equal("2397429a87d7d9ba0bbcf46f399ec017", hello.NodeIdHex);
        Assert.Equal(TokenHex, hello.Token);
        Assert.IsType<DataLinkAccepted>(await ControlFraming.ReadAsync(ms, CancellationToken.None));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fresh_Unknown_Control_Type_Is_Skipped_And_The_Link_Continues()
    {
        // Protocol-evolution guarantee (ControlUnknown): a discriminator no build knows must not kill the control link —
        // the reader surfaces the frame as ControlUnknown and keeps reading the NEXT frame fine.
        var json = Encoding.UTF8.GetBytes("""{"t":"some-future-message","x":1}""");
        var ping = Encoding.UTF8.GetBytes("""{"t":"ping"}""");
        var ms = new MemoryStream();
        WriteFrame(ms, json);
        WriteFrame(ms, ping);
        ms.Position = 0;
        Assert.Equal("some-future-message", Assert.IsType<ControlUnknown>(await ControlFraming.ReadAsync(ms, CancellationToken.None)).Type);
        Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(ms, CancellationToken.None)); // the link survived the skipped frame
        Assert.Null(await ControlFraming.ReadAsync(ms, CancellationToken.None)); // clean EOF after it
    }

    private static void WriteFrame(MemoryStream ms, byte[] json)
    {
        var frame = new byte[4 + json.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, json.Length);
        json.CopyTo(frame.AsSpan(4));
        ms.Write(frame);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DataLink_Framing_Bytes_Are_Stable()
    {
        var ms = new MemoryStream();
        await DataLinkFraming.WriteAsync(ms, new byte[] { 0x49, 0x44, 0x4e, 0x31, 0x06 }, CancellationToken.None);
        Assert.Equal("000549444e3106", Convert.ToHexString(ms.ToArray()).ToLowerInvariant()); // [len u16 BE][datagram]
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DataLink_Framing_Round_Trips()
    {
        var big = Enumerable.Range(0, 1600).Select(i => (byte)i).ToArray();
        var max = new byte[DataLinkFraming.MaxDatagram];
        var ms = new MemoryStream();
        await DataLinkFraming.WriteAsync(ms, new byte[] { 0xAB }, CancellationToken.None);
        await DataLinkFraming.WriteAsync(ms, big, CancellationToken.None);
        await DataLinkFraming.WriteAsync(ms, max, CancellationToken.None);
        ms.Position = 0;

        Assert.Equal(new byte[] { 0xAB }, await DataLinkFraming.ReadAsync(ms, CancellationToken.None));
        Assert.Equal(big, await DataLinkFraming.ReadAsync(ms, CancellationToken.None));
        Assert.Equal(max, await DataLinkFraming.ReadAsync(ms, CancellationToken.None));
        Assert.Null(await DataLinkFraming.ReadAsync(ms, CancellationToken.None)); // clean EOF at a frame boundary
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("0000")]         // len 0
    [InlineData("00")]           // truncated header
    [InlineData("000501020304")] // truncated payload (4 of 5 bytes)
    public async Task DataLink_Framing_Rejects_Malformed(string hex)
    {
        var ms = new MemoryStream(Convert.FromHexString(hex));
        await Assert.ThrowsAsync<InvalidDataException>(() => DataLinkFraming.ReadAsync(ms, CancellationToken.None));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DataLink_Framing_Refuses_To_Write_Invalid_Lengths()
    {
        var ms = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => DataLinkFraming.WriteAsync(ms, Array.Empty<byte>(), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => DataLinkFraming.WriteAsync(ms, new byte[DataLinkFraming.MaxDatagram + 1], CancellationToken.None));
        Assert.Equal(0, ms.Length);
    }
}
