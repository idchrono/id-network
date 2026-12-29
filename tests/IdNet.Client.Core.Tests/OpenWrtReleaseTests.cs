using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using IdNet.Client.Updates;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>The additive OpenWrt release integration (spec #380, Approach §6 — the Signature/Url additive precedent;
/// spec #387 arm64-only): the openwrt platform key rides the SAME manifest/offer pipeline as every other client, the
/// canonical bytes of the existing platforms are unchanged, and a musl-arm64 runtime selects the openwrt artifact
/// while glibc keeps the desktop one — a musl-x64 runtime has no published artifact (null — never guess one).
/// Old clients ignore the unknown key (it is just another platform entry to them).</summary>
public class OpenWrtReleaseTests
{
    private const string Current = "2026.01.01.000000";
    private const string Newer = "2099.12.31.235959";
    private const string Older = "2025.12.31.235959";
    private const string BaseUrl = "https://dl.example.com/downloads";

    private static string HashFor(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static DownloadArtifact Artifact(string platform, string file) => new() { Platform = platform, File = file, Sha256 = HashFor(file), Size = 7 };

    // ---- additive manifest golden: existing-platform bytes unchanged ----------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Manifest_With_OpenWrt_Artifact_Round_Trips_And_Keeps_Existing_Bytes()
    {
        var manifest = new DownloadsManifest
        {
            Latest = Newer,
            Versions =
            [
                new DownloadVersionEntry
                {
                    Version = Newer,
                    Artifacts =
                    [
                        Artifact("linux-x64", "idnet-client-linux-x64"),
                        Artifact("openwrt-arm64", "idnet-client-openwrt-arm64"),
                    ],
                },
            ],
        };

        // The linux entry is byte-identical to what it was before the openwrt key existed; openwrt is purely additive.
        var expected = "{\"latest\":\"" + Newer + "\",\"versions\":[{\"version\":\"" + Newer + "\",\"artifacts\":[" +
            $"{{\"platform\":\"linux-x64\",\"file\":\"idnet-client-linux-x64\",\"sha256\":\"{HashFor("idnet-client-linux-x64")}\",\"size\":7}}," +
            $"{{\"platform\":\"openwrt-arm64\",\"file\":\"idnet-client-openwrt-arm64\",\"sha256\":\"{HashFor("idnet-client-openwrt-arm64")}\",\"size\":7}}]}}]}}";
        Assert.Equal(expected, manifest.ToJson());

        var back = DownloadsManifest.Parse(manifest.ToJson());
        Assert.Equal(2, back.Versions[0].Artifacts.Count);
        Assert.Equal("openwrt-arm64", back.Versions[0].Artifacts[1].Platform);
    }

    // ---- offer selection for the openwrt keys ---------------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(Newer, "openwrt-arm64", true)]
    [InlineData(Newer, "openwrt-x64", false)] // spec #387: no release carries the x64 artifact any more — nothing resolves
    [InlineData(Current, "openwrt-arm64", false)] // equal stamp: never reinstall
    [InlineData(Older, "openwrt-arm64", false)]   // older stamp: never downgrade
    public void SelectOffer_Resolves_The_OpenWrt_Artifact_By_Stamp(string version, string platform, bool expectsOffer)
    {
        var manifest = new DownloadsManifest
        {
            Versions = [new DownloadVersionEntry { Version = version, Artifacts = [Artifact("openwrt-arm64", "idnet-client-openwrt-arm64")] }],
        };

        var offer = UpdateOffers.SelectOffer(manifest, BaseUrl, platform, Current);
        if (!expectsOffer)
        {
            Assert.Null(offer);
            return;
        }

        Assert.NotNull(offer);
        Assert.Equal(version, offer!.Version);
        Assert.Equal(HashFor($"idnet-client-{platform}"), offer.Sha256);
        Assert.Equal($"{BaseUrl}/{version}/idnet-client-{platform}", offer.Url);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void OpenWrt_And_Linux_Offers_Resolve_Independently()
    {
        var manifest = new DownloadsManifest
        {
            Versions = [new DownloadVersionEntry { Version = Newer, Artifacts = [Artifact("linux-x64", "idnet-client-linux-x64"), Artifact("openwrt-arm64", "idnet-client-openwrt-arm64")] }],
        };

        var linux = UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current);
        var openwrt = UpdateOffers.SelectOffer(manifest, BaseUrl, "openwrt-arm64", Current);
        Assert.Equal("idnet-client-linux-x64", Path.GetFileName(linux!.Url));
        Assert.Equal("idnet-client-openwrt-arm64", Path.GetFileName(openwrt!.Url));

        // A platform with no artifact in any release gets nothing (never another platform's).
        Assert.Null(UpdateOffers.SelectOffer(manifest, BaseUrl, "openwrt-x64", Current));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void NewestForPlatform_Ignores_The_Stamp_Gate_For_OpenWrt()
    {
        var manifest = new DownloadsManifest
        {
            Versions = [new DownloadVersionEntry { Version = Newer, Artifacts = [Artifact("openwrt-arm64", "idnet-client-openwrt-arm64")] }],
        };

        Assert.Null(UpdateOffers.SelectOffer(manifest, BaseUrl, "openwrt-arm64", Newer)); // equal: no offer
        var newest = UpdateOffers.NewestForPlatform(manifest, BaseUrl, "openwrt-arm64");
        Assert.Equal(Newer, newest!.Version);
        Assert.Equal($"{BaseUrl}/{Newer}/idnet-client-openwrt-arm64", newest.Url);
    }

    // ---- the deploy layout contract + musl RID selection ----------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void FileNameForRid_Knows_The_OpenWrt_Artifacts()
    {
        Assert.Equal("idnet-client-openwrt-arm64", UpdateService.FileNameForRid("openwrt-arm64"));
        Assert.Throws<ArgumentException>(() => UpdateService.FileNameForRid("openwrt-x64")); // spec #387: the x64 publish is gone — no artifact to name
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(Architecture.Arm64, "linux-musl-arm64", "openwrt-arm64")]
    [InlineData(Architecture.X64, "linux-musl-x64", null)]  // spec #387: no published musl-x64 artifact — the no-artifact state of #301
    [InlineData(Architecture.Arm64, "linux-arm64", "linux-arm64")] // glibc keeps the desktop key (additive, unchanged)
    [InlineData(Architecture.X64, "linux-x64", "linux-x64")]
    [InlineData(Architecture.Arm, "linux-musl-arm", null)]         // no published artifact for small hardware
    public void LinuxRidFor_Maps_Musl_To_OpenWrt_And_Glibc_To_Desktop(Architecture arch, string rid, string? expected)
    {
        Assert.Equal(expected, UpdateService.LinuxRidFor(arch, rid));
    }
}
