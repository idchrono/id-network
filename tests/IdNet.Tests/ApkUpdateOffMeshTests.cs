using System.Security.Cryptography;
using IdNet.Client.Droid;
using IdNet.Core.Protocol;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Android off-mesh selection surface (plan #28 task 06): ApkUpdate.SelectOfferFromManifest + ManifestBaseUrl are pure and live in
/// the linked src/IdNet.Client.Droid/ApkUpdate.cs, so they run on the host runner exactly like ApkUpdateFlowTests drives the announcement side.
/// The discipline mirrors it too — every no-offer case answers null WITHOUT throwing, and an offer built from a manifest is record-equal to the
/// one an equivalent announcement builds, which is what makes both sources flow through UpdateFlow's single landing → download → verify → prompt
/// pipeline unchanged (the device-side half of that pipeline stays on the manual-checks list, as it was before this task).</summary>
public class ApkUpdateOffMeshTests
{
    private const string Current = "2026.01.01.000000"; // pinned current stamp: the newer/equal/older matrix is deterministic no matter how this build was stamped
    private const string Newer = "2099.12.31.235959";   // strictly newer than any real stamp (and than a dev build's "dev")
    private const string Older = "2025.12.31.235959";
    private const string Base = "https://dl.example.test/downloads"; // the profile-stamped public origin (plan #28 task 02), trailing slash variants tested below

    private static readonly byte[] ApkBytes = [1, 2, 3, 4, 5, 6, 7, 8]; // stand-in APK payload — the hash checks are content-agnostic
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>A manifest document through the shared wire model — exactly what manifest.json carries.</summary>
    private static string Manifest(string? latest, params (string Version, DownloadArtifact[] Artifacts)[] releases) => new DownloadsManifest
    {
        Latest = latest,
        Versions = releases.Select(r => new DownloadVersionEntry { Version = r.Version, Artifacts = r.Artifacts.ToList() }).ToList(),
    }.ToJson();

    private static DownloadArtifact Android(string version, string sha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90") =>
        new() { Platform = "android", File = ApkUpdate.ApkFileName, Sha256 = sha };

    // ---- offer selection (manifest → this app's APK offer) ---------------------------------------------------------

    [Fact]
    public void Newer_Android_Artifact_Becomes_An_Offer_At_The_Deploy_Layout_Url()
    {
        const string sha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var json = Manifest(Newer, (Newer, [new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = "ff" }, Android(Newer, sha)]));

        var offer = ApkUpdate.SelectOfferFromManifest(json, Base + "/", Current); // trailing slash on the stamped root must not double up

        Assert.NotNull(offer);
        Assert.Equal(Newer, offer.Version);
        Assert.Equal(sha, offer.Sha256); // the ANDROID entry's hash — not another platform's
        Assert.Equal($"{Base}/{Newer}/idnet-android.apk", offer.Url);              // {downloadsUrl}/{version}/{file}, exactly like desktop

        var noSlash = ApkUpdate.SelectOfferFromManifest(json, Base, Current);      // and without it: same URL, no missing separator
        Assert.Equal($"{Base}/{Newer}/idnet-android.apk", noSlash!.Url);
    }

    [Fact]
    public void The_Manifest_Names_The_File_As_Published()
    {
        // Unlike an announcement (fixed name from the deploy contract), a manifest lists each release's file explicitly — selection honors it.
        var json = Manifest(null, (Newer, [new DownloadArtifact { Platform = "android", File = "sub/idnet-android-debug.apk", Sha256 = "ab" }]));
        var offer = ApkUpdate.SelectOfferFromManifest(json, Base, Current);
        Assert.Equal($"{Base}/{Newer}/sub/idnet-android-debug.apk", offer!.Url);
    }

    [Fact]
    public void Equal_Older_No_Android_Entry_Or_Blank_Root_Stays_Silently_Up_To_Date()
    {
        Assert.Null(ApkUpdate.SelectOfferFromManifest(Manifest(Newer, (Newer, [Android(Newer)])), null, Current));       // nowhere to download from
        Assert.Null(ApkUpdate.SelectOfferFromManifest(Manifest(Newer, (Newer, [Android(Newer)])), "   ", Current));      // blank root is not a source either
        Assert.Null(ApkUpdate.SelectOfferFromManifest(Manifest(Current, (Current, [Android(Current)])), Base, Current)); // equal stamp: never reinstall the same build
        Assert.Null(ApkUpdate.SelectOfferFromManifest(Manifest(Older, (Older, [Android(Older)])), Base, Current));       // older stamp: never downgrade
        Assert.Null(ApkUpdate.SelectOfferFromManifest(                                                    // newer release exists — none for android
            Manifest(Newer, (Newer, [new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = "aa" }])), Base, Current));
        Assert.Null(ApkUpdate.SelectOfferFromManifest(Manifest(Newer, (Newer, [Android(Newer, "")])), Base, Current));   // present-but-empty hash is not an offer — nothing to verify against

        var dev = ApkUpdate.SelectOfferFromManifest(Manifest(Newer, (Newer, [Android(Newer)])), Base, "dev"); // unstamped dev build: always offered a real stamp (AppVersion rule)
        Assert.NotNull(dev);
    }

    [Fact]
    public void Malformed_Documents_Answer_Null_And_Never_Throw()
    {
        foreach (var garbage in new string?[] { null, "", "   ", "{", "<html><body>502 Bad Gateway</body></html>", "\"a string\"", "[]", "{}", "{\"versions\": \"nope\"}" })
        {
            Assert.Null(ApkUpdate.SelectOfferFromManifest(garbage, Base, Current)); // whatever answers at the downloads URL may not be a manifest at all — silent UpToDate, no exception across this surface
        }
    }

    [Fact]
    public void Latest_Marker_Decides_The_Offered_Release_Newest_Stamp_Falls_Back()
    {
        const string middle = "2098.01.01.000000";
        var json = Manifest(middle, (middle, [Android(middle, "bb")]), (Newer, [Android(Newer, "cc")]));
        Assert.Equal("bb", ApkUpdate.SelectOfferFromManifest(json, Base, Current)!.Sha256); // the marked release wins even when a newer stamp sits in the document…

        var unmarked = Manifest(null, (middle, [Android(middle, "bb")]), (Newer, [Android(Newer, "cc")]));
        Assert.Equal("cc", ApkUpdate.SelectOfferFromManifest(unmarked, Base, Current)!.Sha256); // …and without a marker the newest stamp is offered (shared Core resolution)
    }

    // ---- source resolution (profile-stamped origin → manifest base) -------------------------------------------------

    [Fact]
    public void Stamped_Root_Wins_Else_Https_Well_Known_Path_Under_The_Server_Host()
    {
        Assert.Equal($"{Base}/x", ApkUpdate.ManifestBaseUrl($"{Base}/x/", null));            // explicit root: trimmed, kept verbatim — it never falls through to the guess
        Assert.Equal($"{Base}/x", ApkUpdate.ManifestBaseUrl($"  {Base}/x///  ", "192.0.2.7"));// blanks and extra slashes normalized; an explicit root still beats a host
        Assert.Equal("https://net.example.test/downloads", ApkUpdate.ManifestBaseUrl("", " net.example.test ")); // no stamp → best-effort well-known path, HTTPS-only
        Assert.Equal("https://192.0.2.7:8443/downloads", ApkUpdate.ManifestBaseUrl(null, "192.0.2.7:8443"));     // host:port rides along unchanged
        Assert.Null(ApkUpdate.ManifestBaseUrl(null, null));                                   // nothing configured → nothing to check
        Assert.Null(ApkUpdate.ManifestBaseUrl("   ", ""));                                    // blank is not a source either
    }

    // ---- source equivalence (a manifest offer IS an announcement offer downstream) -----------------------------------

    [Fact]
    public void Manifest_And_Announcement_Build_The_Same_Offer_For_The_Same_Release()
    {
        const string sha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var fromAnnouncement = ApkUpdate.SelectOffer(new UpdateAnnouncement
        {
            Version = Newer,
            BaseUrl = $"{Base}/",
            Artifacts = new Dictionary<string, string> { ["android"] = sha },
        }, Current);

        var fromManifest = ApkUpdate.SelectOfferFromManifest(Manifest(Newer, (Newer, [Android(Newer, sha)])), Base, Current);

        Assert.NotNull(fromAnnouncement);
        Assert.Equal(fromAnnouncement, fromManifest); // record-equal triple — UpdateFlow's single landing → download → verify → prompt pipeline cannot tell the sources apart

        var real = Manifest(Newer, (Newer, [new DownloadArtifact { Platform = "android", File = ApkUpdate.ApkFileName, Sha256 = Sha(ApkBytes) }]));
        var withRealHash = ApkUpdate.SelectOfferFromManifest(real, Base, Current)!;
        Assert.True(ApkUpdate.Sha256Matches(new MemoryStream(ApkBytes), withRealHash.Sha256));   // a download of exactly these bytes verifies against the MANIFEST hash…
        byte[] tampered = [.. ApkBytes];
        tampered[^1] ^= 0xFF;
        Assert.False(ApkUpdate.Sha256Matches(new MemoryStream(tampered), withRealHash.Sha256));   // …and swapped bytes still die at the same mismatch gate that deletes the staged file
    }
}
