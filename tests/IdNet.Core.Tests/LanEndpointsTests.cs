using System.Net;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan lan-direct #178, task 01: the LAN-endpoint claim shared by both ends. Covers the strict parser, the
/// server-side sanitizer policy (RFC1918 only, normalized, deduped, capped, malformed never fatal) and the wire shape
/// of the new optional fields (present only when declared; old JSON without them still parses).</summary>
public class LanEndpointsTests
{
    // ---- parser --------------------------------------------------------------------------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("192.168.1.10:51234", "192.168.1.10:51234")]
    [InlineData(" 10.0.0.5:80 ", "10.0.0.5:80")]                  // surrounding whitespace trimmed
    [InlineData("10.0.0.5:00080", "10.0.0.5:80")]                 // port canonicalized
    [InlineData("172.16.0.1:1", "172.16.0.1:1")]                  // 172.16/12 lower edge
    [InlineData("172.31.255.255:65535", "172.31.255.255:65535")]  // 172.16/12 upper edge
    public void TryParse_Accepts_And_Canonicalizes(string input, string canonical)
    {
        Assert.True(LanEndpoints.TryParse(input, out var parsed));
        Assert.Equal(canonical, parsed.Endpoint);
    }

    // The parser is strictly syntactic — range policy (public/loopback/overlay) is the sanitizer's job, tested below.
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("10.0.0.1:0")]            // port out of range
    [InlineData("10.0.0.1:65536")]        // port out of range
    [InlineData("10.0.0.1:abc")]          // non-numeric port
    [InlineData("10.0.0.1:-1")]           // negative port
    [InlineData("10.0.0.1")]              // no port
    [InlineData("10.0.0.1:")]             // empty port
    [InlineData(":80")]                   // empty address
    [InlineData("::1:5")]                 // IPv6-shaped
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void TryParse_Rejects(string? input) =>
        Assert.False(LanEndpoints.TryParse(input, out _));

    // ---- sanitizer policy --------------------------------------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sanitize_Keeps_Private_Normalizes_Dedupes_Preserving_Order()
    {
        var kept = LanEndpoints.Sanitize(["10.1.1.1:500", "192.168.0.1:7", "10.1.1.1:500", "10.1.1.1:0500", "172.20.5.4:9"]);
        Assert.Equal(new[] { "10.1.1.1:500", "192.168.0.1:7", "172.20.5.4:9" }, kept); // the duplicate (also in canonicalized spelling) collapses
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sanitize_Drops_Unusable_Entries_Without_Throwing()
    {
        // All of these parse (task 01 keeps the parser syntactic) but none may survive the policy gate:
        var kept = LanEndpoints.Sanitize(["8.8.8.8:446", "100.64.0.9:7", "127.0.0.1:9", "169.254.9.9:9", "172.32.0.1:1", "nope", "10.0.0.2:446", ""]);
        Assert.Equal(new[] { "10.0.0.2:446" }, kept);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sanitize_Caps_At_Max_Claims_First_Wins()
    {
        var nine = Enumerable.Range(1, 9).Select(i => $"10.0.0.{i}:446").ToList();
        var kept = LanEndpoints.Sanitize(nine);
        Assert.Equal(8, kept!.Count);
        Assert.Equal("10.0.0.1:446", kept[0]);
        Assert.Equal("10.0.0.8:446", kept[^1]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sanitize_Null_Or_Empty_Is_Null()
    {
        Assert.Null(LanEndpoints.Sanitize(null));
        Assert.Null(LanEndpoints.Sanitize([]));
        Assert.Null(LanEndpoints.Sanitize(["8.8.8.8:1", "garbage"]));
    }

    // ---- wire shape --------------------------------------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Register_LanAddresses_Serializes_Only_When_Declared()
    {
        var bare = new Register { NodeIdHex = "aa", PubKeyHex = "bb", Hostname = "h", Network = "default" };
        var json = System.Text.Json.JsonSerializer.Serialize(bare);
        Assert.DoesNotContain("LanAddresses", json); // direct=off or no LAN: the key is absent, not null

        var declared = System.Text.Json.JsonSerializer.Serialize(new Register
        {
            NodeIdHex = "aa",
            PubKeyHex = "bb",
            Hostname = "h",
            Network = "default",
            LanAddresses = ["10.1.1.1:500"]
        });
        Assert.Contains("\"LanAddresses\":[\"10.1.1.1:500\"]", declared);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void PeerEntry_Reads_LanAddresses_And_Tolerates_Old_Shapes()
    {
        var withKey = """{"NodeIdHex":"aa","PubKeyHex":"bb","OverlayIp":"100.64.0.5","LanAddresses":["192.168.50.7:41000"]}""";
        Assert.Equal(new[] { "192.168.50.7:41000" }, System.Text.Json.JsonSerializer.Deserialize<PeerEntry>(withKey)!.LanAddresses);

        var oldShape = """{"NodeIdHex":"aa","PubKeyHex":"bb","OverlayIp":"100.64.0.5","Endpoints":[]}"""; // a pre-lan-direct server's entry
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<PeerEntry>(oldShape)!.LanAddresses);
    }

    // Plan tcp-badge #186: the transport claim — only "tcp" travels, absent = udp, old shapes read as udp.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Register_Transport_Serializes_Only_When_Tcp()
    {
        var udp = new Register { NodeIdHex = "aa", PubKeyHex = "bb", Hostname = "h", Network = "default" };
        Assert.DoesNotContain("Transport", System.Text.Json.JsonSerializer.Serialize(udp)); // the default transport says nothing: absent = udp

        var tcp = System.Text.Json.JsonSerializer.Serialize(new Register
        {
            NodeIdHex = "aa",
            PubKeyHex = "bb",
            Hostname = "h",
            Network = "default",
            Transport = "tcp"
        });
        Assert.Contains("\"Transport\":\"tcp\"", tcp);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void PeerEntry_Reads_Transport_And_Tolerates_Old_Shapes()
    {
        var withKey = """{"NodeIdHex":"aa","PubKeyHex":"bb","OverlayIp":"100.64.0.5","Transport":"tcp"}""";
        Assert.Equal("tcp", System.Text.Json.JsonSerializer.Deserialize<PeerEntry>(withKey)!.Transport);

        var oldShape = """{"NodeIdHex":"aa","PubKeyHex":"bb","OverlayIp":"100.64.0.5","LanAddresses":["192.168.50.7:41000"]}"""; // a pre-#186 entry: absent reads as udp
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<PeerEntry>(oldShape)!.Transport);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("10.255.255.255", true)]
    [InlineData("172.15.0.1", false)]
    [InlineData("192.168.0.0", true)]
    [InlineData("100.64.0.0", false)]
    [InlineData("1.1.1.1", false)]
    public void IsPrivate_Matches_Rfc1918(string ip, bool expected) =>
        Assert.Equal(expected, LanEndpoints.IsPrivate(IPAddress.Parse(ip)));
}
