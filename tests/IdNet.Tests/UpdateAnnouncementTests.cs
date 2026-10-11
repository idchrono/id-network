using IdNet.Core.Protocol;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace IdNet.Tests;

/// <summary>Client self-update announcement (plan client-auto-update): the optional <c>Registered.Update</c> field —
/// framing round-trip, and mixed-version tolerance in both directions: an old client's reader ignores the unknown
/// field, and a frame from an old server (no field) parses with Update null.</summary>
public class UpdateAnnouncementTests
{
    private static readonly Dictionary<string, string> Artifacts = new()
    {
        ["linux-x64"] = "3a7bd3e2360a3d29eea436fcfb7e44c735d117c42d1c1835420b6b9942dd4f1b",
        ["linux-arm64"] = "9f2c2b7a5d1e8f4a6c0b3d5e7f9a1b2c4d6e8f0a2b4c6d8e0f1a3b5c7d9eaf01",
        ["osx-arm64"] = "0e1d2c3b4a5968778695a4b3c2d1e0f9a8b7c6d5e4f3a2b1c0d9e8f7a6b5c4d3",
        ["win-x64"] = "ab12cd34ef56ab78cd90ef12ab34cd56ef78ab90cd12ef34ab56cd78ef90ab12",
    };

    private static readonly UpdateAnnouncement Announcement = new()
    {
        Version = "2026.10.09.143005",
        BaseUrl = "http://203.0.113.7:8789/downloads/",
        Artifacts = Artifacts,
    };

    private static readonly Registered WithUpdate = new()
    {
        AssignedIp = "100.65.2.7",
        Peers = [new PeerEntry { NodeIdHex = "ab" + new string('c', 30), PubKeyHex = "dd" + new string('e', 62), OverlayIp = "100.64.9.3", Hostname = "exit-node" }],
        ServerVersion = "2026.10.08.090000",
        Subnet = "100.65.2.0/24",
        Dns = new DnsEndpoint("100.65.2.9", 53),
        Update = Announcement,
    };

    private static async Task<ControlMessage?> RoundTripAsync(ControlMessage msg)
    {
        using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, msg, CancellationToken.None);
        ms.Position = 0;
        return await ControlFraming.ReadAsync(ms, CancellationToken.None);
    }

    [Fact]
    public async Task Registered_With_Update_RoundTrips_Verbatim()
    {
        var back = Assert.IsType<Registered>(await RoundTripAsync(WithUpdate));
        Assert.NotNull(back.Update);
        Assert.Equal("2026.10.09.143005", back.Update!.Version);
        Assert.Equal("http://203.0.113.7:8789/downloads/", back.Update.BaseUrl);
        Assert.Equal(Artifacts, back.Update.Artifacts); // every platform + hash survives the wire unchanged

        using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, WithUpdate, CancellationToken.None);
        var json = Encoding.UTF8.GetString(ms.ToArray()[4..]);
        Assert.Contains("\"Update\":{", json); // wire names are PascalCase as declared, like every other field ("AssignedIp"…)
        Assert.Contains("linux-arm64", json);  // the per-platform map is inline (no Register change needed)
    }

    [Fact]
    public async Task Registered_Without_Update_Omits_The_Field_And_Parses_As_Null()
    {
        var msg = new Registered { AssignedIp = "100.65.2.7", Peers = [], ServerVersion = "old" }; // no Update set

        using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, msg, CancellationToken.None);
        var json = Encoding.UTF8.GetString(ms.ToArray()[4..]);
        Assert.DoesNotContain("Update", json);     // WhenWritingNull: an old client's reader never even sees the property

        var back = Assert.IsType<Registered>(await RoundTripAsync(msg));
        Assert.Null(back.Update);
    }

    /// <summary>The PRE-feature shape of Registered (no Update property) — what an old client's JSON reader looks like.
    /// System.Text.Json ignores unknown properties by default; that is exactly the evolution rule being pinned here.</summary>
    private sealed record LegacyRegistered
    {
        public required string AssignedIp { get; init; }
        public required List<PeerEntry> Peers { get; init; }
        public string? ServerVersion { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Subnet { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DnsEndpoint? Dns { get; init; }
    }

    [Fact]
    public async Task Old_Client_Ignores_The_New_Update_Field()
    {
        // New server -> old client: the frame carries "update", but a reader shaped like the pre-feature record
        // deserializes it fine (unknown field skipped) with every known value intact.
        using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, WithUpdate, CancellationToken.None);
        var wireJson = ms.ToArray()[4..];

        var legacy = JsonSerializer.Deserialize<LegacyRegistered>(wireJson, ControlFraming.Json)!;
        Assert.Equal("100.65.2.7", legacy.AssignedIp);
        Assert.Single(legacy.Peers);
        Assert.Equal("100.64.9.3", legacy.Peers[0].OverlayIp);
        Assert.Equal("exit-node", legacy.Peers[0].Hostname);
        Assert.Equal("2026.10.08.090000", legacy.ServerVersion);
        Assert.Equal("100.65.2.0/24", legacy.Subnet);
        Assert.Equal(new DnsEndpoint("100.65.2.9", 53), legacy.Dns);

        // And the same frame still round-trips through this build's framing (the new-client side of the pair).
        var back = Assert.IsType<Registered>(await RoundTripAsync(WithUpdate));
        Assert.Equal("100.65.2.7", back.AssignedIp);
    }

    [Fact]
    public async Task Old_Server_Frame_Without_Update_Parses_As_Null_Update()
    {
        // New client -> old server: a hand-crafted legacy frame (no "update" key) leaves the new client up-to-date.
        const string legacyJson = """{"t":"registered","AssignedIp":"100.65.2.7","Peers":[{"NodeIdHex":"abcccccccccccccccccccccccccccccc","PubKeyHex":"deeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee","OverlayIp":"100.64.9.3"}],"ServerVersion":"old-stamp","Subnet":"100.65.2.0/24"}""";

        var direct = JsonSerializer.Deserialize<Registered>(legacyJson, ControlFraming.Json)!;
        Assert.Null(direct.Update);
        Assert.Equal("100.65.2.7", direct.AssignedIp);
        Assert.Single(direct.Peers);
        Assert.Equal("old-stamp", direct.ServerVersion);
        Assert.Equal("100.65.2.0/24", direct.Subnet);

        // Same bytes through the real framing path (length prefix + polymorphic read).
        var frame = new byte[4 + legacyJson.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, legacyJson.Length);
        Encoding.UTF8.GetBytes(legacyJson).CopyTo(frame.AsSpan(4));
        using var ms = new MemoryStream(frame);
        var back = Assert.IsType<Registered>(await ControlFraming.ReadAsync(ms, CancellationToken.None));
        Assert.Null(back.Update);
    }
}
