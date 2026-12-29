using System.Text;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Issue #180: the wire shape with the obsolete LAN advertisement gone — `Register` and `PeerEntry` serialize
/// without a `LanSubnets` key — and the reader keeps the standing unknown-field convention: a register from an older
/// peer that still carries `LanSubnets` deserializes fine and the key is silently ignored (no shim, no failure).</summary>
public class WireRegisterShapeTests
{
    private const string NodeId = "2397429a87d7d9ba0bbcf46f399ec017";
    private const string PubKey = "7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Register_Serializes_Without_A_LanSubnets_Key()
    {
        var json = Encoding.UTF8.GetString(ControlFraming.Serialize(new Register
        {
            NodeIdHex = NodeId,
            PubKeyHex = PubKey,
            Hostname = "phone",
            Gateway = true,
            Network = "default",
        }));
        Assert.Contains("\"Gateway\":true", json); // the gateway capability stays — only the LAN advertisement is gone
        Assert.DoesNotContain("anSubnets", json);  // catches both the PascalCase and camelCase spellings
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Registered_PeerEntry_Serializes_Without_A_LanSubnets_Key()
    {
        var json = Encoding.UTF8.GetString(ControlFraming.Serialize(new Registered
        {
            AssignedIp = "100.64.0.2",
            DataToken = new string('0', 64),
            Peers = [new PeerEntry { NodeIdHex = NodeId, PubKeyHex = PubKey, OverlayIp = "100.64.0.3", Hostname = "gw", Gateway = true }],
        }));
        Assert.Contains("\"Gateway\":true", json);
        Assert.DoesNotContain("anSubnets", json); // catches both the PascalCase and camelCase spellings
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Older_Register_Carrying_LanSubnets_Deserializes_And_The_Key_Is_Ignored()
    {
        const string legacy = """
            {"t":"register","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","PubKeyHex":"7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522","Hostname":"phone","Gateway":true,"LanSubnets":["192.168.50.0/24"],"Network":"default"}
            """;
        var msg = ControlFraming.Deserialize(Encoding.UTF8.GetBytes(legacy)) as Register;
        Assert.NotNull(msg); // the unknown key never rejects the frame — the unknown-field convention covers the removed field
        Assert.True(msg!.Gateway);
        Assert.Equal("default", msg.Network);
    }

    // Plan tcp-badge #186: a register declares its data transport only when that is tcp — an udp (default) register
    // keeps the pre-#186 byte shape, and a directory entry without the key reads as udp (old members unaffected).
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Register_Transport_Key_Appears_Only_On_Tcp_Registers()
    {
        var udpJson = Encoding.UTF8.GetString(ControlFraming.Serialize(new Register
        {
            NodeIdHex = NodeId,
            PubKeyHex = PubKey,
            Hostname = "phone",
            Network = "default",
        }));
        Assert.DoesNotContain("ransport", udpJson);

        var tcpJson = Encoding.UTF8.GetString(ControlFraming.Serialize(new Register
        {
            NodeIdHex = NodeId,
            PubKeyHex = PubKey,
            Hostname = "phone",
            Network = "default",
            Transport = "tcp",
        }));
        Assert.Contains("\"Transport\":\"tcp\"", tcpJson);
    }
}
