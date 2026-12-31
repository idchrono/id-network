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

    // ---- spec #639: the dual-stack fields are additive — omitted when absent, parsed when missing -------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Registered_Carries_The_V6_Fields_When_The_Server_Assigned_Them()
    {
        var json = Encoding.UTF8.GetString(ControlFraming.Serialize(new Registered
        {
            AssignedIp = "100.64.0.2",
            AssignedIpv6 = "fd6a:f42c:9107::2",
            Peers = [new PeerEntry { NodeIdHex = NodeId, PubKeyHex = PubKey, OverlayIp = "100.64.0.3", OverlayIpv6 = "fd6a:f42c:9107::3" }],
            DataToken = new string('0', 64),
            Subnet = "100.64.0.0/16",
            SubnetIpv6 = "fd6a:f42c:9107::/48",
        }));
        Assert.Contains("\"AssignedIpv6\":\"fd6a:f42c:9107::2\"", json);
        Assert.Contains("\"SubnetIpv6\":\"fd6a:f42c:9107::/48\"", json);
        Assert.Contains("\"OverlayIpv6\":\"fd6a:f42c:9107::3\"", json); // the directory entry carries the member's /128 beside its v4 address
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_V4_Only_Directory_Entry_Keeps_The_Pre639_Byte_Shape()
    {
        // AC 8: the v4 path stays byte-identical — a PeerEntry without the v6 half serializes WITHOUT the key
        // (WhenWritingNull), exactly the shape pre-#639 peers and goldens pin.
        var json = Encoding.UTF8.GetString(ControlFraming.Serialize(new PeerJoined
        {
            Peer = new PeerEntry { NodeIdHex = NodeId, PubKeyHex = PubKey, OverlayIp = "100.64.0.5", Hostname = "phone", Gateway = true },
        }));
        Assert.DoesNotContain("OverlayIpv6", json);
        Assert.DoesNotContain("overlayIpv6", json);
        Assert.Equal("""{"t":"peer-joined","Peer":{"NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","PubKeyHex":"7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522","OverlayIp":"100.64.0.5","Hostname":"phone","Gateway":true}}""", json);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Old_Server_Registered_Without_The_V6_Fields_Deserializes_V4_Only()
    {
        // AC 8: a v4-only client joining a dual-stack server is the mirror — here the old-SERVER side: a Registered
        // frame without AssignedIpv6/SubnetIpv6 parses, the v6 fields read null, and the node stays v4-only.
        const string legacy = """
            {"t":"registered","AssignedIp":"100.64.0.2","Peers":[{"NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","PubKeyHex":"7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522","OverlayIp":"100.64.0.3","Hostname":"gw","Gateway":true}],"DataToken":"0000000000000000000000000000000000000000000000000000000000000000","Subnet":"100.64.0.0/16"}
            """;
        var reg = ControlFraming.Deserialize(Encoding.UTF8.GetBytes(legacy)) as Registered;
        Assert.NotNull(reg);
        Assert.Equal("100.64.0.2", reg!.AssignedIp);
        Assert.Null(reg.AssignedIpv6);  // additive: absent reads as null — the client keeps working v4-only
        Assert.Null(reg.SubnetIpv6);
        Assert.Null(reg.Peers[0].OverlayIpv6);
    }
}
