using IdNet.Client.Droid;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #378 on Android: the official-feed offer and the broken-signature reject run through the SAME pure
/// halves <c>UpdateFlow.CheckAsync</c> drives — <see cref="ApkUpdate.SelectOfferFromManifest"/> + <see cref="ApkUpdate.VerifyOffer"/>
/// with the platform key "android" and the file <see cref="ApkUpdate.ApkFileName"/> — and the key argument is exactly
/// the one UpdateFlow applies since spec #461: <see cref="UpdateFeeds.ReleasePublicKeyHex"/>, no announcement. (UpdateFlow.cs itself is
/// Android-bound and cannot be linked into the host runner; its Droid compile is verified by the build, and the
/// selection/verification decisions it makes all live here.) The release-signing seed is never committed, so the
/// suite's shared test key pair stands in for it via <see cref="UpdateFeeds.ReleasePublicKeyHexOverride"/>.</summary>
public class ApkUpdateOfficialFeedTests
{
    private const string Current = "2026.01.01.000000"; // pinned current stamp: deterministic no matter how this build was stamped
    private const string Newer = "2099.12.31.235959";   // strictly newer than any real stamp
    private const string RepoBase = "https://github.com/idchrono/id-network";

    /// <summary>The official feed's android artifact in the shape the CI tool signs it: the APK under its canonical
    /// name with an absolute <c>releases/download/&lt;version&gt;/&lt;file&gt;</c> URL.</summary>
    private static DownloadsManifest BuildManifest(string version, string sha, bool withUrl = true) => new()
    {
        Latest = version,
        Versions =
        [
            new DownloadVersionEntry
            {
                Version = version,
                Artifacts =
                [
                    new DownloadArtifact
                    {
                        Platform = ApkUpdate.PlatformKey, // "android"
                        File = ApkUpdate.ApkFileName,     // idnet-client-android.apk
                        Sha256 = sha,
                        Size = 1234,
                        Url = withUrl ? $"{RepoBase}/releases/download/{version}/{ApkUpdate.ApkFileName}" : null,
                    },
                ],
            },
        ],
    };

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Official_Feed_Offer_Selects_The_Apk_With_Its_Carried_Url_And_Verifies_Against_The_Release_Key()
    {
        UpdateFeeds.ReleasePublicKeyHexOverride = TestManifests.PinnedHex; // the release seed never ships — the shared test pair stands in
        const string sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var json = UpdateSigning.Sign(BuildManifest(Newer, sha), TestManifests.Seed).ToJson();

        // The selection UpdateFlow.CheckAsync runs — platform key "android", the official root as manifest base.
        var offer = ApkUpdate.SelectOfferFromManifest(json, UpdateFeeds.OfficialRoot, Current);
        Assert.NotNull(offer);
        Assert.Equal(Newer, offer.Version);
        Assert.Equal(sha, offer.Sha256);
        Assert.Equal($"{RepoBase}/releases/download/{Newer}/idnet-client-android.apk", offer.Url); // the carried absolute URL — not a join of the root

        // The gate UpdateFlow.CheckAsync applies (spec #461): no announcement, the release key (here: the seam's test pair) alone vouches.
        Assert.Null(ApkUpdate.VerifyOffer(json, UpdateFeeds.OfficialRoot, offer, null, UpdateFeeds.ReleasePublicKeyHex));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("unsigned", "carries no update signature")]
    [InlineData("broken", "does not verify")]
    [InlineData("foreign", "does not verify")]
    public void The_Official_Feed_Rejects_A_Broken_Or_Foreign_Signature_On_Android_Naming_The_Cause(string kind, string needle)
    {
        UpdateFeeds.ReleasePublicKeyHexOverride = TestManifests.PinnedHex;
        const string sha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var manifest = BuildManifest(Newer, sha);
        var json = kind switch
        {
            "unsigned" => manifest.ToJson(),
            "broken" => FlipOneSignatureDigit(UpdateSigning.Sign(manifest, TestManifests.Seed).ToJson()),
            _ => UpdateSigning.Sign(manifest, Convert.FromHexString(new string('f', 64))).ToJson(), // signed, but by another key
        };

        var offer = ApkUpdate.SelectOfferFromManifest(json, UpdateFeeds.OfficialRoot, Current);
        Assert.NotNull(offer); // selection is signature-blind — the gate is what rejects (same split as desktop)

        var rejection = ApkUpdate.VerifyOffer(json, UpdateFeeds.OfficialRoot, offer, null, UpdateFeeds.ReleasePublicKeyHex);
        Assert.NotNull(rejection);
        Assert.Contains(needle, rejection, StringComparison.Ordinal);                 // the cause named…
        Assert.Contains(Newer, rejection, StringComparison.Ordinal);                  // …the rejected version quoted…
        Assert.Contains("nothing was downloaded", rejection, StringComparison.Ordinal); // …and the fail-closed contract (AC4)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Manifest_Without_Url_Fields_Keeps_The_Join_Fallback_For_The_Apk()
    {
        // The selection's join {root}/{version}/{file} stays for artifacts without an absolute Url; the release key still decides.
        UpdateFeeds.ReleasePublicKeyHexOverride = TestManifests.PinnedHex; // stand in for the never-shipped release seed, as every sibling here does — the suite links no module initializer for this assembly, so the test must not ride on another test's ordering
        const string sha = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        var json = UpdateSigning.Sign(BuildManifest(Newer, sha, withUrl: false), TestManifests.Seed).ToJson();

        var offer = ApkUpdate.SelectOfferFromManifest(json, UpdateFeeds.OfficialRoot, Current);
        Assert.NotNull(offer);
        Assert.Equal($"{UpdateFeeds.OfficialRoot}{Newer}/idnet-client-android.apk", offer.Url);
        Assert.Null(ApkUpdate.VerifyOffer(json, UpdateFeeds.OfficialRoot, offer, null, UpdateFeeds.ReleasePublicKeyHex));
    }

    private static string FlipOneSignatureDigit(string signedJson)
    {
        const string marker = "\"signature\":\"";
        var i = signedJson.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        return signedJson[..i] + (signedJson[i] == 'a' ? 'b' : 'a') + signedJson[(i + 1)..]; // one hex digit of the signature off
    }
}
