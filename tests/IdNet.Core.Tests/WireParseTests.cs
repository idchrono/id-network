using System.Net;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Envelope/endpoint validation of <see cref="Wire"/> (spec #329 items 4-5): a malformed type or family
/// byte is rejected at parse time, so every receive loop's switch/dispatch only ever sees defined values.</summary>
public class WireParseTests
{
    private static readonly byte[] SrcId = Enumerable.Range(0xA0, 16).Select(i => (byte)i).ToArray();
    private static readonly byte[] DstId = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParse_UnknownTypeByte_Rejected()
    {
        // An old peer still sending the retired plaintext Ping (4), or plain garbage (255), in an otherwise
        // valid envelope: the datagram must not surface as a parsed one with a bogus enum value.
        foreach (byte type in new byte[] { 0, 4, 5, 255 })
        {
            var datagram = Wire.Encode(UdpType.Data, SrcId, DstId, new byte[] { 0x2A });
            datagram[4] = type;
            Assert.False(Wire.TryParse(datagram, out var parsed), $"type byte {type} parsed as a valid datagram");
            Assert.Equal(default, parsed); // a rejection leaves no half-parsed envelope behind
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParse_KnownType_RoundTrips()
    {
        // The WhoAmIResp the server sends back after a WhoAmI (UdpSessionPlaneTests decodes its body as an endpoint).
        var body = Wire.EncodeEndpoint(new IPEndPoint(IPAddress.Parse("203.0.113.9"), 7443));
        Assert.True(Wire.TryParse(Wire.Encode(UdpType.WhoAmIResp, SrcId, DstId, body), out var parsed));
        Assert.Equal(UdpType.WhoAmIResp, parsed.Type);
        Assert.Equal(SrcId, parsed.SrcId);
        Assert.Equal(DstId, parsed.DstId);
        Assert.Equal(body, parsed.Body.ToArray());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void DecodeEndpoint_KnownFamilies_Decode()
    {
        var v4 = Wire.DecodeEndpoint(new byte[] { 0, 203, 0, 113, 9, 0x1d, 0x13 });
        Assert.Equal(new IPEndPoint(IPAddress.Parse("203.0.113.9"), 7443), v4);

        // [1][2001:db8::1][7443 BE]
        var v6 = Wire.DecodeEndpoint(new byte[] { 1, 0x20, 0x01, 0x0d, 0xb8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x1d, 0x13 });
        Assert.Equal(new IPEndPoint(IPAddress.Parse("2001:db8::1"), 7443), v6);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void DecodeEndpoint_UnknownFamily_Rejected()
    {
        // The pre-fix family check only tested for 0 and fell through to addrLen 16 — so a family of 2 with a
        // full v6-length payload decoded as an address instead of being rejected.
        foreach (byte family in new byte[] { 2, 255 })
        {
            Assert.Null(Wire.DecodeEndpoint(new byte[] { family, 203, 0, 113, 9, 0x1d, 0x13 })); // v4-sized body
            Assert.Null(Wire.DecodeEndpoint(new byte[] { family, 0x20, 0x01, 0x0d, 0xb8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x1d, 0x13 })); // v6-sized body
        }
    }
}
