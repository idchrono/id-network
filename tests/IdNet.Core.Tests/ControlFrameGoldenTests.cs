using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>#279 (wire goldens): a byte-pinned golden for EVERY control-frame message type — all twelve
/// <see cref="JsonDerivedTypeAttribute"/> discriminators of <see cref="ControlMessage"/> — with the nested
/// <see cref="PeerEntry"/> pinned POPULATED (LanAddresses + Transport + ClientVersion included, both via
/// <c>PeerJoined.Peer</c> and a one-entry <c>Registered.Peers</c> list), plus the two null-omission variants
/// (<c>select-gateway</c> clear, <c>update-notify</c> without an announcement). Like <c>ProtocolVectorsTests</c>'
/// stable-JSON goldens, a pinned string IS the byte test: the exact UTF-8 bytes of the serialized frame — property
/// declaration order, discriminator first, null omission — are asserted. The coverage fact enumerates the wire
/// attributes against this fixture set: adding a control type without a golden fails it.</summary>
public class ControlFrameGoldenTests
{
    private const string Node = "2397429a87d7d9ba0bbcf46f399ec017";
    private const string Pub = "7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522";
    private const string Token = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    private static PeerEntry Peer() => new()
    {
        NodeIdHex = Node,
        PubKeyHex = Pub,
        OverlayIp = "100.64.0.5",
        Hostname = "phone",
        Gateway = true,
        LanAddresses = new List<string> { "192.168.1.10:51820", "fd00::1:51820" },
        Transport = "tcp",
        ClientVersion = "2026.11.20.120000",
    };

    private static UpdateAnnouncement Update() => new()
    {
        Version = "2026.11.20.120000",
        BaseUrl = "https://downloads.example.test/downloads/",
        Artifacts = new Dictionary<string, string>
        {
            ["win-x64"] = "1111111111111111111111111111111111111111111111111111111111111111",
            ["linux-x64"] = "2222222222222222222222222222222222222222222222222222222222222222",
        },
    };

    /// <summary>One golden = (name, as-base-type message so the polymorphic discriminator is written first, pinned bytes).</summary>
    private static readonly (string Name, ControlMessage Message, string Pinned)[] Goldens =
    [
        ("register", new Register { NodeIdHex = Node, PubKeyHex = Pub, Hostname = "phone", Gateway = true, LanAddresses = new List<string> { "192.168.1.10:51820", "fd00::1:51820" }, Transport = "tcp", ClientVersion = "2026.11.20.120000", Network = "default" },
            """{"t":"register","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","PubKeyHex":"7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522","Hostname":"phone","Gateway":true,"LanAddresses":["192.168.1.10:51820","fd00::1:51820"],"Transport":"tcp","ClientVersion":"2026.11.20.120000","Network":"default"}"""),
        ("registered", new Registered { AssignedIp = "100.64.0.2", Peers = new List<PeerEntry> { Peer() }, ServerVersion = "2026.11.20.120000", Subnet = "100.64.0.0/16", Update = Update(), DataToken = Token, GatewayApproved = true, UpdateSignPublicHex = "3333333333333333333333333333333333333333333333333333333333333333" },
            """{"t":"registered","AssignedIp":"100.64.0.2","Peers":[{"NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","PubKeyHex":"7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522","OverlayIp":"100.64.0.5","Hostname":"phone","Gateway":true,"LanAddresses":["192.168.1.10:51820","fd00::1:51820"],"Transport":"tcp","ClientVersion":"2026.11.20.120000"}],"ServerVersion":"2026.11.20.120000","Subnet":"100.64.0.0/16","Update":{"Version":"2026.11.20.120000","BaseUrl":"https://downloads.example.test/downloads/","Artifacts":{"win-x64":"1111111111111111111111111111111111111111111111111111111111111111","linux-x64":"2222222222222222222222222222222222222222222222222222222222222222"}},"DataToken":"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff","GatewayApproved":true,"UpdateSignPublicHex":"3333333333333333333333333333333333333333333333333333333333333333"}"""),
        // spec #639: the dual-stack shape — AssignedIpv6/SubnetIpv6 on the Registered and OverlayIpv6 on the directory
        // entry, in their declaration positions. The "registered" golden above stays byte-identical without them (AC 8:
        // the v4 path never moves), so this pin IS the additive-field contract.
        ("registered-dual-stack", new Registered { AssignedIp = "100.64.0.2", AssignedIpv6 = "fd6a:f42c:9107::2", Peers = new List<PeerEntry> { Peer() with { OverlayIpv6 = "fd6a:f42c:9107::5" } }, ServerVersion = "2026.11.20.120000", Subnet = "100.64.0.0/16", SubnetIpv6 = "fd6a:f42c:9107::/48", DataToken = Token },
            """{"t":"registered","AssignedIp":"100.64.0.2","Peers":[{"NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","PubKeyHex":"7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522","OverlayIp":"100.64.0.5","OverlayIpv6":"fd6a:f42c:9107::5","Hostname":"phone","Gateway":true,"LanAddresses":["192.168.1.10:51820","fd00::1:51820"],"Transport":"tcp","ClientVersion":"2026.11.20.120000"}],"ServerVersion":"2026.11.20.120000","Subnet":"100.64.0.0/16","AssignedIpv6":"fd6a:f42c:9107::2","SubnetIpv6":"fd6a:f42c:9107::/48","DataToken":"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"}"""),
        ("peer-joined-populated-peer-entry", new PeerJoined { Peer = Peer() },
            """{"t":"peer-joined","Peer":{"NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","PubKeyHex":"7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522","OverlayIp":"100.64.0.5","Hostname":"phone","Gateway":true,"LanAddresses":["192.168.1.10:51820","fd00::1:51820"],"Transport":"tcp","ClientVersion":"2026.11.20.120000"}}"""),
        ("peer-left", new PeerLeft { NodeIdHex = Node },
            """{"t":"peer-left","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017"}"""),
        ("ping", new ControlPing(),
            """{"t":"ping"}"""),
        ("pong", new ControlPong(),
            """{"t":"pong"}"""),
        ("select-gateway", new SelectGateway { NodeIdHex = Node },
            """{"t":"select-gateway","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017"}"""),
        ("select-gateway-clear", new SelectGateway(),
            """{"t":"select-gateway"}"""), // the null-NodeIDHex clear-command wire shape (omitted, not null)
        ("data-link", new DataLinkHello { NodeIdHex = Node, Token = Token },
            """{"t":"data-link","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","Token":"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"}"""),
        ("data-link-ok", new DataLinkAccepted(),
            """{"t":"data-link-ok"}"""),
        ("update-notify", new UpdateNotify { Announcement = Update() },
            """{"t":"update-notify","Announcement":{"Version":"2026.11.20.120000","BaseUrl":"https://downloads.example.test/downloads/","Artifacts":{"win-x64":"1111111111111111111111111111111111111111111111111111111111111111","linux-x64":"2222222222222222222222222222222222222222222222222222222222222222"}}}"""),
        ("update-notify-clear", new UpdateNotify(),
            """{"t":"update-notify"}"""), // downloads switched off: the null announcement is omitted
        ("rekey-init", new RekeyInit { M1 = "AAECAwQFBgc=" },
            """{"t":"rekey-init","M1":"AAECAwQFBgc="}"""),
        ("rekey-ok", new RekeyOk { M2 = "CwQGBwQLCg==" },
            """{"t":"rekey-ok","M2":"CwQGBwQLCg=="}"""),
    ];

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [MemberData(nameof(GoldenNames))]
    public void Serialized_bytes_match_the_pin(string name)
    {
        var golden = Array.Find(Goldens, g => g.Name == name);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(golden.Message, ControlFraming.Json);
        Assert.Equal(Encoding.UTF8.GetBytes(golden.Pinned), bytes); // bytes, not string equality — the frame IS the bytes
    }

    public static TheoryData<string> GoldenNames()
    {
        var data = new TheoryData<string>();
        foreach (var golden in Goldens)
        {
            data.Add(golden.Name);
        }

        return data;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Every_wire_discriminator_has_a_golden()
    {
        var wire = typeof(ControlMessage)
            .GetCustomAttributes<JsonDerivedTypeAttribute>()
            .ToDictionary(a => a.TypeDiscriminator!, a => a.DerivedType);

        var pinned = Goldens.Select(g => g.Message.GetType()).Distinct().ToHashSet();
        Assert.True(wire.Values.All(pinned.Contains),
            $"control types without a byte-pinned golden: {string.Join(", ", wire.Where(kv => !pinned.Contains(kv.Value)).Select(kv => $"{kv.Key}:{kv.Value.Name}"))}");

        foreach (var golden in Goldens)
        {
            // the discriminator as the first key on the wire: {"t":"<key>",... → split('"') = ['{', 't', ':', '<key>', ...]
            var key = golden.Pinned.Split('"')[3];
            Assert.True(wire.TryGetValue(key, out var wireType), $"{golden.Name}: '{key}' is not a wire discriminator — rename the golden or the attribute");
            Assert.Same(wireType, golden.Message.GetType());
        }
    }
}
