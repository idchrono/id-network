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

    [Fact]
    public void Identity_And_Membership_Mac()
    {
        var pub = Crypto.PublicKeyFromPrivate(PrivA);
        Assert.Equal(PubAHex, Convert.ToHexString(pub).ToLowerInvariant());

        var nodeIdHex = Identity.Display(Identity.Fingerprint(pub));
        Assert.Equal("2397429a87d7d9ba0bbcf46f399ec017", nodeIdHex);

        var psk = Encoding.UTF8.GetBytes("test-mesh-psk-0123456789abcdef");
        // The network-bound form is the ONLY MAC the server accepts: HMAC(psk, "<networkId>|<nodeIdHex>|<pubKeyHex>").
        Assert.Equal("3eb36f2d3874ad5691ef8a313a8fc44f0ec5767f7016f41ea22d0b7f10cd3f0d",
            Convert.ToHexString(Membership.ComputeMacForNetwork(psk, "default", nodeIdHex, PubAHex)).ToLowerInvariant());
    }

    [Fact]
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

    [Fact]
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

    [Fact]
    public void CipherState_First_Frame_Is_Deterministic()
    {
        var cs = new CipherState(Enumerable.Repeat((byte)0x42, 32).ToArray());
        Assert.Equal("000000000000000030028a4e69bbfcd0992cfae27ebf35980c5bebea4e", // counter(0) || ct||tag
            Convert.ToHexString(cs.Seal(Encoding.UTF8.GetBytes("idnet"))).ToLowerInvariant());
    }

    [Fact]
    public void Control_Json_Framing_Is_Stable()
    {
        ControlMessage reg = new Register
        {
            NodeIdHex = "2397429a87d7d9ba0bbcf46f399ec017",
            PubKeyHex = PubAHex,
            Hostname = "phone",
            Gateway = true,
            Network = "default",
            AuthMac = "3eb36f2d3874ad5691ef8a313a8fc44f0ec5767f7016f41ea22d0b7f10cd3f0d",
        };
        // Register carries no DNS capability bit (plan dns-two-mode-unification removed it): old peers' registers with
        // a "Dns" field still parse — unknown fields are ignored by the deserializer.
        Assert.Equal("""{"t":"register","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","PubKeyHex":"7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522","Hostname":"phone","Gateway":true,"Network":"default","AuthMac":"3eb36f2d3874ad5691ef8a313a8fc44f0ec5767f7016f41ea22d0b7f10cd3f0d"}""",
            Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(reg, ControlFraming.Json)));

        Assert.Equal("""{"t":"ping"}""", // serialized as the base type — discriminator first, nulls omitted
            Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes((ControlMessage)new ControlPing(), ControlFraming.Json)));
    }

    private const string TokenHex = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    [Fact]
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

    [Fact]
    public void Registered_Without_DataToken_Still_Parses()
    {
        var old = JsonSerializer.Deserialize<ControlMessage>("""{"t":"registered","AssignedIp":"100.64.0.2","Peers":[]}""", ControlFraming.Json);
        var reg = Assert.IsType<Registered>(old);
        Assert.Null(reg.DataToken);
        Assert.DoesNotContain("DataToken", Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes((ControlMessage)reg, ControlFraming.Json)));
    }

    [Fact]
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

    [Fact]
    public async Task Removed_DnsPolicy_Frame_Is_Skipped_As_Unknown_And_The_Link_Continues()
    {
        // Plan dns-two-mode-unification removed the "dns-policy" type: a mixed mesh (an OLD server still pushing it,
        // or any newer/older peer sending an unknown discriminator) must not kill the control link — the reader
        // surfaces the frame as ControlUnknown and keeps reading the NEXT frame fine.
        var policy = Encoding.UTF8.GetBytes("""{"t":"dns-policy","dns":{"ip":"100.64.0.9","port":53}}""");
        var ping = Encoding.UTF8.GetBytes("""{"t":"ping"}""");
        var ms = new MemoryStream();
        WriteFrame(ms, policy);
        WriteFrame(ms, ping);
        ms.Position = 0;

        var unknown = Assert.IsType<ControlUnknown>(await ControlFraming.ReadAsync(ms, CancellationToken.None));
        Assert.Equal("dns-policy", unknown.Type);
        Assert.IsType<ControlPing>(await ControlFraming.ReadAsync(ms, CancellationToken.None)); // the link survived the skipped frame
        Assert.Null(await ControlFraming.ReadAsync(ms, CancellationToken.None)); // clean EOF after it
    }

    [Fact]
    public async Task Fresh_Unknown_Control_Type_Is_Also_Skipped_Never_Fatal()
    {
        // The general protocol-evolution guarantee behind the test above, with a discriminator no build knows.
        var json = Encoding.UTF8.GetBytes("""{"t":"some-future-message","x":1}""");
        var ms = new MemoryStream();
        WriteFrame(ms, json);
        ms.Position = 0;
        Assert.Equal("some-future-message", Assert.IsType<ControlUnknown>(await ControlFraming.ReadAsync(ms, CancellationToken.None)).Type);
    }

    private static void WriteFrame(MemoryStream ms, byte[] json)
    {
        var frame = new byte[4 + json.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, json.Length);
        json.CopyTo(frame.AsSpan(4));
        ms.Write(frame);
    }

    [Fact]
    public async Task DataLink_Framing_Bytes_Are_Stable()
    {
        var ms = new MemoryStream();
        await DataLinkFraming.WriteAsync(ms, new byte[] { 0x49, 0x44, 0x4e, 0x31, 0x06 }, CancellationToken.None);
        Assert.Equal("000549444e3106", Convert.ToHexString(ms.ToArray()).ToLowerInvariant()); // [len u16 BE][datagram]
    }

    [Fact]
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

    [Theory]
    [InlineData("0000")]         // len 0
    [InlineData("00")]           // truncated header
    [InlineData("000501020304")] // truncated payload (4 of 5 bytes)
    public async Task DataLink_Framing_Rejects_Malformed(string hex)
    {
        var ms = new MemoryStream(Convert.FromHexString(hex));
        await Assert.ThrowsAsync<InvalidDataException>(() => DataLinkFraming.ReadAsync(ms, CancellationToken.None));
    }

    [Fact]
    public async Task DataLink_Framing_Refuses_To_Write_Invalid_Lengths()
    {
        var ms = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => DataLinkFraming.WriteAsync(ms, Array.Empty<byte>(), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => DataLinkFraming.WriteAsync(ms, new byte[DataLinkFraming.MaxDatagram + 1], CancellationToken.None));
        Assert.Equal(0, ms.Length);
    }
}
