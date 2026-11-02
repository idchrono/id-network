using System.Security.Cryptography;
using System.Text;
using IdNet.Core.Updates;

namespace IdNet.Tests;

/// <summary>The shared update-manifest model + client-side offer selection in IdNet.Core.Updates (plan #28 off-mesh updates, task 01): the relocated wire shape still parses/serializes byte-compatibly from the client side, and UpdateOffers turns a fetched manifest.json into an offer for one platform — the newer/equal/older × RID present/missing × marker/fallback matrix, URL building and garbage degradation. Pure strings over the real Core API, no HTTP, no disk.</summary>
public class UpdateManifestOfferTests
{
    private const string Current = "2026.01.01.000000"; // pinned current stamp: the newer/equal/older matrix is deterministic no matter how this build was stamped
    private const string Newer = "2099.12.31.235959";   // strictly newer than any real stamp (and than a dev build's "dev")
    private const string Older = "2025.12.31.235959";
    private const string BaseUrl = "https://dl.example.com/downloads"; // trailing slash intentionally absent — the selector adds it

    private static string HashFor(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static DownloadArtifact Artifact(string platform, string file) => new() { Platform = platform, File = file, Sha256 = HashFor(file), Size = 7 };

    private static DownloadVersionEntry Entry(string version, params DownloadArtifact[] artifacts) => new() { Version = version, Artifacts = artifacts.ToList() };

    private static DownloadsManifest Manifest(string? latest, params DownloadVersionEntry[] versions) => new() { Latest = latest, Versions = versions.ToList() };

    /// <summary>One release published for one RID, marked latest — the shape every selection test varies.</summary>
    private static DownloadsManifest Release(string version, params string[] platforms) =>
        Manifest(version, Entry(version, platforms.Select(p => Artifact(p, $"idnet-client-{p}")).ToArray()));

    // ---- wire-shape round trip through the relocated model (client side) ----------------------------------------

    [Fact]
    public void Manifest_Round_Trips_Through_CamelCase_Wire_Shape()
    {
        var manifest = Manifest(Newer, Entry(Newer, Artifact("linux-x64", "idnet-client-linux-x64"), Artifact("android", "idnet-android.apk")));

        // camelCase keys pinned exactly — byte-compatibility with what deploy-server.sh / ReleasePublisher write is the whole point of sharing this type.
        var expected = "{\"latest\":\"" + Newer + "\",\"versions\":[{\"version\":\"" + Newer + "\",\"artifacts\":[" +
            $"{{\"platform\":\"linux-x64\",\"file\":\"idnet-client-linux-x64\",\"sha256\":\"{HashFor("idnet-client-linux-x64")}\",\"size\":7}}," +
            $"{{\"platform\":\"android\",\"file\":\"idnet-android.apk\",\"sha256\":\"{HashFor("idnet-android.apk")}\",\"size\":7}}]}}]}}";
        Assert.Equal(expected, manifest.ToJson());

        var back = DownloadsManifest.Parse(manifest.ToJson());
        Assert.Equal(manifest.Latest, back.Latest);
        Assert.Single(back.Versions);
        Assert.Equal(Newer, back.Versions[0].Version);
        for (var i = 0; i < manifest.Versions[0].Artifacts.Count; i++)
        {
            var a = manifest.Versions[0].Artifacts[i];
            var b = back.Versions[0].Artifacts[i];
            Assert.Equal((a.Platform, a.File, a.Sha256, a.Size), (b.Platform, b.File, b.Sha256, b.Size)); // sha256/size verbatim through the round trip
        }

        Assert.DoesNotContain("\"latest\"", Manifest(null, Entry(Newer)).ToJson()); // nulls omitted, as served
    }

    // ---- offer selection: newer/equal/older × RID present/missing ----------------------------------------------

    [Theory]
    [InlineData(Newer, "linux-x64", true)]   // strictly newer + this RID published → an offer
    [InlineData(Current, "linux-x64", false)] // equal stamp: never reinstall the same build
    [InlineData(Older, "linux-x64", false)]   // older stamp: never downgrade
    [InlineData(Newer, "win-x64", false)]     // newer but nothing published for THIS platform — silently up-to-date
    public void Latest_Marker_Selects_By_Stamp_And_Rid(string version, string platformKey, bool expectsOffer)
    {
        var offer = UpdateOffers.SelectOffer(Release(version, "linux-x64"), BaseUrl, platformKey, Current);
        if (!expectsOffer)
        {
            Assert.Null(offer);
            return;
        }

        Assert.NotNull(offer);
        Assert.Equal(version, offer.Version);
        Assert.Equal(HashFor($"idnet-client-{platformKey}"), offer.Sha256); // THIS artifact's hash — not another platform's
        Assert.Equal($"{BaseUrl}/{version}/idnet-client-{platformKey}", offer.Url);
    }

    [Fact]
    public void Missing_Marker_Falls_Back_To_Newest_Stamp()
    {
        var manifest = Manifest(null, Entry(Older, Artifact("linux-x64", "old")), Entry(Newer, Artifact("linux-x64", "new"))); // deliberately out of order
        var offer = UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current);

        Assert.NotNull(offer);
        Assert.Equal(Newer, offer.Version); // newest stamp wins (stamps sort chronically by ordinal name order)
        Assert.Equal(HashFor("new"), offer.Sha256);
    }

    [Theory]
    [InlineData("")]           // empty marker → fallback to newest stamp
    [InlineData("1999.01.01-000000")] // marker naming NO existing entry → same fallback (the catalog rule minus its disk cross-check)
    public void Marker_Naming_No_Entry_Falls_Back(string latestMarker)
    {
        var manifest = Manifest(latestMarker, Entry(Newer, Artifact("linux-x64", "new")), Entry(Older, Artifact("linux-x64", "old")));
        var offer = UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current);

        Assert.NotNull(offer);
        Assert.Equal(Newer, offer.Version);
    }

    [Fact]
    public void Marker_Wins_Over_Newest_Even_When_It_Selects_Nothing()
    {
        // The marker names an EXISTING older entry: that is the release to offer, it is not newer → nothing selected — even though a newer stamp sits in the list with this RID. Resolution happens first; selection never second-guesses the marker into another version.
        var manifest = Manifest(Older, Entry(Older, Artifact("linux-x64", "old")), Entry(Newer, Artifact("linux-x64", "new")));
        Assert.Null(UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current));
    }

    [Fact]
    public void Rid_On_Another_Release_Does_Not_Rescue_The_Offered_One()
    {
        // Offered (marker) release has no linux-x64 artifact; an older one does → still no offer. Same as a desktop machine whose RID isn't published for the latest release.
        var manifest = Manifest(Newer, Entry(Newer, Artifact("win-x64", "w")), Entry(Older, Artifact("linux-x64", "l")));
        Assert.Null(UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current));
    }

    [Fact]
    public void Empty_Hash_Or_Missing_DownloadsUrl_Is_No_Offer()
    {
        var noHash = Manifest(Newer, Entry(Newer, new DownloadArtifact { Platform = "linux-x64", File = "f", Sha256 = "", Size = 1 }));
        Assert.Null(UpdateOffers.SelectOffer(noHash, BaseUrl, "linux-x64", Current)); // present-but-empty hash: nothing to verify against

        var ok = Release(Newer, "linux-x64");
        Assert.Null(UpdateOffers.SelectOffer(ok, null, "linux-x64", Current));   // nowhere to download from
        Assert.Null(UpdateOffers.SelectOffer(ok, "  ", "linux-x64", Current));
        Assert.Null(UpdateOffers.SelectOffer((DownloadsManifest?)null, BaseUrl, "linux-x64", Current)); // nothing published → silently up-to-date
        Assert.Null(UpdateOffers.SelectOffer(Manifest(null), BaseUrl, "linux-x64", Current));           // manifest with zero versions

        var dev = UpdateOffers.SelectOffer(Release(Newer, "android"), BaseUrl, "android", "dev"); // unstamped dev build: always offered a real stamp (AppVersion rule)
        Assert.NotNull(dev);
    }

    // ---- URL building ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("https://dl.example.com/downloads")]     // no trailing slash
    [InlineData("https://dl.example.com/downloads/")]    // trailing slash — must not double the separator
    public void Url_Normalizes_Trailing_Slash_On_Both_Sides_Of_The_Join(string downloadsUrl)
    {
        var offer = UpdateOffers.SelectOffer(Release(Newer, "linux-x64"), downloadsUrl, "linux-x64", Current);

        Assert.NotNull(offer);
        Assert.Equal($"https://dl.example.com/downloads/{Newer}/idnet-client-linux-x64", offer.Url);
    }

    [Fact]
    public void Leading_Slash_In_File_Name_Is_Too()
    {
        var manifest = Manifest(Newer, Entry(Newer, new DownloadArtifact { Platform = "linux-x64", File = "/idnet-client-linux-x64", Sha256 = "aa", Size = 1 }));
        var offer = UpdateOffers.SelectOffer(manifest, BaseUrl + "/", "linux-x64", Current);

        Assert.NotNull(offer);
        Assert.Equal($"https://dl.example.com/downloads/{Newer}/idnet-client-linux-x64", offer.Url); // no "//" segment whatever the file name looks like
    }

    // ---- malformed input: no offer, no throw --------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json at all")]
    [InlineData("{")]
    [InlineData("{\"latest\":")]           // truncated body (a cut-off HTTP response)
    [InlineData("[1,2,3]")]                                 // right shape of JSON, wrong type for the document
    [InlineData("null")]                                    // bare null parses to an empty manifest → nothing published
    [InlineData("{\"versions\":[{\"version\":\"x\",\"artifacts\":[{\"platform\":\"linux-x64\"}]}]}")] // artifact missing required file/sha256 fields
    [InlineData("{\"versions\":null}")]                     // explicit null where a list is expected
    [InlineData("{\"versions\":[null]}")]                   // null element smuggled into the list
    public void Garbage_Manifest_Is_Silently_No_Offer(string? json)
    {
        var offer = UpdateOffers.SelectOffer(json, BaseUrl, "linux-x64", Current); // must not throw across this surface — a proxy error page is just "no offer"
        Assert.Null(offer);
    }
}
