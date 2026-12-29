using System.Security.Cryptography;
using IdNet.Client.Droid;
using IdNet.Core.Protocol;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Android offer surface (plan #28 task 06, plans #38/#53): UpdateFlow.CheckAsync fetches the update source's manifest.json and
/// decides through the pure ApkUpdate.SelectOfferFromManifest + ApkUpdate.AnnouncedHashConflict, which live in the linked
/// src/IdNet.Client.Droid/ApkUpdate.cs and so run on the host runner. Every no-offer case answers null WITHOUT throwing; an offer is the
/// strictly-newer android artifact of that source, verified later against the manifest's own hash — unless the connected server's announcement
/// for the same root contradicts it (the device-side half of the pipeline stays on the manual-checks list).</summary>
public class ApkUpdateOffMeshTests
{
    private const string Current = "2026.01.01.000000"; // pinned current stamp: the newer/equal/older matrix is deterministic no matter how this build was stamped
    private const string Newer = "2099.12.31.235959";   // strictly newer than any real stamp (and than a dev build's "dev")
    private const string Older = "2025.12.31.235959";
    private const string Base = "https://dl.example.test/downloads"; // an https update source, trailing slash variants tested below
    private const string ServerRoot = "http://203.0.113.7:8789/downloads/"; // the connected server's own (cleartext) downloads root, as its announcement carries it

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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Newer_Android_Artifact_Becomes_An_Offer_At_The_Deploy_Layout_Url()
    {
        const string sha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var json = Manifest(Newer, (Newer, [new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = "ff" }, Android(Newer, sha)]));

        var offer = ApkUpdate.SelectOfferFromManifest(json, Base + "/", Current); // trailing slash on the stamped root must not double up

        Assert.NotNull(offer);
        Assert.Equal(Newer, offer.Version);
        Assert.Equal(sha, offer.Sha256); // the ANDROID entry's hash — not another platform's
        Assert.Equal($"{Base}/{Newer}/idnet-client-android.apk", offer.Url);              // {downloadsUrl}/{version}/{file}, exactly like desktop

        var noSlash = ApkUpdate.SelectOfferFromManifest(json, Base, Current);      // and without it: same URL, no missing separator
        Assert.Equal($"{Base}/{Newer}/idnet-client-android.apk", noSlash!.Url);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Offer_Carries_The_Manifest_Declared_Artifact_Size()
    {
        // spec #278: UpdateFlow's download cap holds the stream to Size + margin — selection must carry the number.
        var json = Manifest(Newer, (Newer, [Android(Newer) with { Size = 42_000_000 }]));

        var offer = ApkUpdate.SelectOfferFromManifest(json, Base, Current);

        Assert.Equal(42_000_000, offer!.Size);
        Assert.Equal(0, ApkUpdate.SelectOfferFromManifest(Manifest(Newer, (Newer, [Android(Newer)])), Base, Current)!.Size); // a manifest without Size → 0 = uncapped
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Manifest_Names_The_File_As_Published()
    {
        // Unlike an announcement (fixed name from the deploy contract), a manifest lists each release's file explicitly — selection honors it.
        var json = Manifest(null, (Newer, [new DownloadArtifact { Platform = "android", File = "sub/idnet-android-debug.apk", Sha256 = "ab" }]));
        var offer = ApkUpdate.SelectOfferFromManifest(json, Base, Current);
        Assert.Equal($"{Base}/{Newer}/sub/idnet-android-debug.apk", offer!.Url);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Malformed_Documents_Answer_Null_And_Never_Throw()
    {
        foreach (var garbage in new string?[] { null, "", "   ", "{", "<html><body>502 Bad Gateway</body></html>", "\"a string\"", "[]", "{}", "{\"versions\": \"nope\"}" })
        {
            Assert.Null(ApkUpdate.SelectOfferFromManifest(garbage, Base, Current)); // whatever answers at the downloads URL may not be a manifest at all — silent UpToDate, no exception across this surface
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Marker_Takes_No_Part_And_The_Newest_Android_Artifact_Is_Offered()
    {
        const string middle = "2098.01.01.000000";
        var json = Manifest(middle, (middle, [Android(middle, "bb")]), (Newer, [Android(Newer, "cc")]));
        Assert.Equal("cc", ApkUpdate.SelectOfferFromManifest(json, Base, Current)!.Sha256); // plan #132: the marker is inert for offers — this platform's newest artifact wins…

        var unmarked = Manifest(null, (middle, [Android(middle, "bb")]), (Newer, [Android(Newer, "cc")]));
        Assert.Equal("cc", ApkUpdate.SelectOfferFromManifest(unmarked, Base, Current)!.Sha256); // …with or without a marker (shared Core resolution)

        // And the plan #132 case: v2 skipped android, the retained v1 APK no longer hides behind it — the android client is offered v1.
        var skipped = Manifest(Newer,
            (Newer, [new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = "aa" }]),
            (middle, [Android(middle, "bb")]));
        var offer = ApkUpdate.SelectOfferFromManifest(skipped, Base, Current);
        Assert.NotNull(offer);
        Assert.Equal(middle, offer.Version);
        Assert.Equal("bb", offer.Sha256);
        Assert.Equal($"{Base}/{middle}/idnet-client-android.apk", offer.Url); // the download URL follows the OFFERED version's dir
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Retained_Older_Apk_Contradicts_The_Newer_Announcement_Strictly()
    {
        // #210 replaced the #38 "accepted gap": on a root the announcement vouches for, binding is STRICT — an offer read from an
        // older retained entry while the announcement speaks of a newer release is a contradiction (Error), not silence. Android
        // reaches such releases through the signature layer instead (task 07: pinned key, no announcement for the fetched root).
        var real = Sha(ApkBytes);
        const string middle = "2098.01.01.000000";
        var announcement = new UpdateAnnouncement
        {
            Version = Newer, // the announcement names v2…
            BaseUrl = ServerRoot,
            Artifacts = new Dictionary<string, string> { ["linux-x64"] = real }, // …whose publish skipped android
        };
        var json = Manifest(Newer,
            (Newer, [new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = "ab" }]),
            (middle, [Android(middle, real)])); // v1 retains this app's APK

        var selected = ServerRoot.TrimEnd('/');
        var offer = ApkUpdate.SelectOfferFromManifest(json, selected, Current)!;
        Assert.Equal(middle, offer.Version); // the retained v1 APK is still what the manifest offers android…
        Assert.NotNull(ApkUpdate.AnnouncedHashConflict(announcement, selected, offer)); // …but it contradicts the announcement's release → strict rejection
        Assert.Contains($"announced v{Newer}", ApkUpdate.AnnouncedHashConflict(announcement, selected, offer));
        Assert.True(ApkUpdate.Sha256Matches(new MemoryStream(ApkBytes), offer.Sha256)); // (bytes would verify against the OFFER's own hash — the download gate is unchanged)
    }

    // ---- announcement hash cross-check (the connected server's http source vs its own announcement) -------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Connected_Servers_Http_Source_Is_Cross_Checked_Against_The_Announced_Android_Hash()
    {
        var real = Sha(ApkBytes);
        var tampered = Sha([9, 9, 9]);
        var announcement = new UpdateAnnouncement
        {
            Version = Newer,
            BaseUrl = ServerRoot,
            Artifacts = new Dictionary<string, string> { ["linux-x64"] = tampered, ["android"] = real },
        };
        var selected = ServerRoot.TrimEnd('/'); // UpdateFlow.CheckAsync hands the update source over without its trailing slash

        var honest = ApkUpdate.SelectOfferFromManifest(Manifest(Newer, (Newer, [Android(Newer, real)])), selected, Current)!;
        Assert.Equal($"{selected}/{Newer}/idnet-client-android.apk", honest.Url);                 // an http source is a source like any other
        Assert.Null(ApkUpdate.AnnouncedHashConflict(announcement, selected, honest));     // agreeing hash → the offer lands

        var forged = ApkUpdate.SelectOfferFromManifest(Manifest(Newer, (Newer, [Android(Newer, tampered)])), selected, Current)!;
        Assert.Equal(real, ApkUpdate.AnnouncedHashConflict(announcement, selected, forged)); // MITM'd manifest → rejected, naming the ANDROID entry's announced hash

        Assert.Null(ApkUpdate.AnnouncedHashConflict(announcement, Base, forged));          // a source the server did not announce: no cross-check, the manifest's hash rules
        Assert.Null(ApkUpdate.AnnouncedHashConflict(null, selected, forged));              // no session announcement recorded: nothing to compare against
        var older = ApkUpdate.SelectOfferFromManifest(Manifest(Older, (Older, [Android(Older, tampered)])), selected, "2025.01.01.000000")!;
        Assert.NotNull(ApkUpdate.AnnouncedHashConflict(announcement, selected, older)); // #210: the announcement speaks about another release — strict binding rejects, silence was the RCE gap
    }

    // ---- hash verification (a manifest offer's own hash gates the download) ---------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Manifest_Offer_Verifies_The_Download_Against_The_Manifest_Hash()
    {
        var real = Manifest(Newer, (Newer, [new DownloadArtifact { Platform = "android", File = ApkUpdate.ApkFileName, Sha256 = Sha(ApkBytes) }]));
        var withRealHash = ApkUpdate.SelectOfferFromManifest(real, Base, Current)!;
        Assert.True(ApkUpdate.Sha256Matches(new MemoryStream(ApkBytes), withRealHash.Sha256));   // a download of exactly these bytes verifies against the MANIFEST hash…
        byte[] tampered = [.. ApkBytes];
        tampered[^1] ^= 0xFF;
        Assert.False(ApkUpdate.Sha256Matches(new MemoryStream(tampered), withRealHash.Sha256));   // …and swapped bytes die at the mismatch gate that deletes the staged file
    }
}
