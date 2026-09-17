using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

public class ClientConfigTests
{
    [Fact]
    public void Round_Trip_Preserves_All_Fields()
    {
        var cfg = new ClientConfig { Server = "vps.example", TcpPort = 7443, UdpPort = 7444, PskHex = "00ff10ab", Stealth = true, Name = "home" };
        var back = ClientConfig.Parse(cfg.ToJson());
        Assert.Equal("vps.example", back.Server);
        Assert.Equal((7443, 7444), (back.TcpPort, back.UdpPort));
        Assert.Equal("00ff10ab", back.PskHex);
        Assert.True(back.Stealth);
        Assert.Equal("home", back.Name);
    }

    [Fact]
    public void Per_Client_Node_Key_Round_Trips_And_Rebuilds_Identity()
    {
        // The Android import (plan SPLIT T8) does exactly this: ClientConfig.Parse -> NodeKeyHex -> KeyPair.FromPrivate.
        // The rebuilt key must reproduce the same node id + public key, or the server's per-client record won't match.
        var kp = KeyPair.Generate();
        var cfg = new ClientConfig
        {
            Server = "vps.example", PskHex = Convert.ToHexString(new byte[] { 1, 2, 3 }).ToLowerInvariant(),
            Stealth = true, Name = "alice-phone", Network = "work", ClientId = "c-abc123",
            NodeKeyHex = Convert.ToHexString(kp.Private).ToLowerInvariant(),
        };
        var back = ClientConfig.Parse(cfg.ToJson());
        Assert.Equal(Convert.ToHexString(kp.Private).ToLowerInvariant(), back.NodeKeyHex!);
        var rebuilt = KeyPair.FromPrivate(Convert.FromHexString(back.NodeKeyHex!));
        Assert.Equal(Identity.Display(kp.Id), Identity.Display(rebuilt.Id));      // same node id -> record lookup matches
        Assert.Equal(kp.Public.ToHex(), rebuilt.Public.ToHex());                 // same pubkey -> register MAC verifies
    }

    [Fact]
    public void Defaults_Applied_When_Omitted_And_Unknown_Fields_Ignored() // older clients must read newer server output
    {
        var back = ClientConfig.Parse("""{"server":"h","pskHex":"aa","futureField":42}""");
        Assert.Equal((7443, 7443), (back.TcpPort, back.UdpPort));
        Assert.False(back.Stealth);
    }

    [Fact]
    public void Dns_List_Round_Trips()
    {
        var cfg = new ClientConfig { Server = "h", PskHex = "aa", Dns = ["100.64.0.1", "1.1.1.1"] };
        var back = ClientConfig.Parse(cfg.ToJson());
        Assert.Equal(new[] { "100.64.0.1", "1.1.1.1" }, back.Dns);
    }

    [Fact]
    public void Dns_Empty_Is_Omitted_From_Json()
    {
        var cfg = new ClientConfig { Server = "h", PskHex = "aa" };
        Assert.DoesNotContain("dns", cfg.ToJson());
    }

    [Fact]
    public void Dns_Rejects_Non_IPv4()
    {
        Assert.Throws<ArgumentException>(() => ClientConfig.Parse("""{"server":"h","pskHex":"aa","dns":["example.com"]}"""));
    }

    [Theory]
    [InlineData("{}")]                    // no server
    [InlineData("""{"server":"h","pskHex":"zz"}""")] // garbage hex must fail at parse time, not connect time
    public void Invalid_Input_Throws(string json) => Assert.ThrowsAny<Exception>(() => ClientConfig.Parse(json));

    [Fact]
    public void Compact_Output_Is_Single_Line() // pasted into the Android dialog / QR codes — no newlines allowed
        => Assert.DoesNotContain('\n', new ClientConfig { Server = "h", PskHex = "aa" }.ToJson());
}
