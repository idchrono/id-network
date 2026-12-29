using IdNet.Core.Protocol;
using System.Text;
using Xunit;

namespace IdNet.Tests;

/// <summary>Client self-update announcement (plan client-auto-update): the optional <c>Registered.Update</c> field —
/// framing round-trip, and an absent announcement omitted on the wire and parsed back as null.</summary>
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
        Update = Announcement,
        DataToken = new string('0', 64),
    };

    private static async Task<ControlMessage?> RoundTripAsync(ControlMessage msg)
    {
        using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, msg, CancellationToken.None);
        ms.Position = 0;
        return await ControlFraming.ReadAsync(ms, CancellationToken.None);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Registered_Without_Update_Omits_The_Field_And_Parses_As_Null()
    {
        var msg = new Registered { AssignedIp = "100.65.2.7", Peers = [], ServerVersion = "2026.10.08.090000", Subnet = "100.65.2.0/24", DataToken = new string('0', 64) }; // no Update set

        using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, msg, CancellationToken.None);
        var json = Encoding.UTF8.GetString(ms.ToArray()[4..]);
        Assert.DoesNotContain("Update", json);     // WhenWritingNull: the property is omitted on the wire

        var back = Assert.IsType<Registered>(await RoundTripAsync(msg));
        Assert.Null(back.Update);
    }
}
