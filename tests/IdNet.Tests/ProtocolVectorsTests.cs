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
        // "Dns" (plan gateway-doh-dns) is additive: old peers ignore the unknown field, new ones read a missing one as false.
        Assert.Equal("""{"t":"register","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","PubKeyHex":"7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522","Hostname":"phone","Gateway":true,"Dns":false,"Network":"default","AuthMac":"3eb36f2d3874ad5691ef8a313a8fc44f0ec5767f7016f41ea22d0b7f10cd3f0d"}""",
            Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(reg, ControlFraming.Json)));

        Assert.Equal("""{"t":"ping"}""", // serialized as the base type — discriminator first, nulls omitted
            Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes((ControlMessage)new ControlPing(), ControlFraming.Json)));
    }
}
