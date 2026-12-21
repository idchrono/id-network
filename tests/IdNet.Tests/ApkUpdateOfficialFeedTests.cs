using IdNet.Client.Droid;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #378 on Android: the official-feed offer and the broken-signature reject run through the SAME pure
/// halves <c>UpdateFlow.CheckAsync</c> drives — <see cref="ApkUpdate.SelectOfferFromManifest"/> + <see cref="ApkUpdate.VerifyOffer"/>
/// with the platform key "android" and the file <see cref="ApkUpdate.ApkFileName"/> — and the pin argument is exactly
/// the wrap UpdateFlow now applies: <see cref="UpdateFeeds.PinFor"/>(root, profile pin). (UpdateFlow.cs itself is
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

    [Fact]
    public void The_Official_Feed_Offer_Selects_The_Apk_With_Its_Carried_Url_And_Verifies_Through_The_Pin_Wrap()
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

        // The gate UpdateFlow.CheckAsync applies: PinFor resolves the official root to the release key (here: the seam's
        // test pair) — no announcement vouches, no profile pin needed; the feed key alone vouches (AC7 + AC2's Android half).
        Assert.Null(ApkUpdate.VerifyOffer(json, UpdateFeeds.OfficialRoot, offer, null, UpdateFeeds.PinFor(UpdateFeeds.OfficialRoot, null)));
    }

    [Theory]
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

        var rejection = ApkUpdate.VerifyOffer(json, UpdateFeeds.OfficialRoot, offer, null, UpdateFeeds.PinFor(UpdateFeeds.OfficialRoot, null));
        Assert.NotNull(rejection);
        Assert.Contains(needle, rejection, StringComparison.Ordinal);                 // the cause named…
        Assert.Contains(Newer, rejection, StringComparison.Ordinal);                  // …the rejected version quoted…
        Assert.Contains("nothing was downloaded", rejection, StringComparison.Ordinal); // …and the fail-closed contract (AC4)
    }

    [Fact]
    public void An_Old_Server_Manifest_Keeps_The_Join_Fallback_For_The_Apk()
    {
        // AC6's Android half: a manifest WITHOUT Url fields (an old server's /downloads root) selects through the join,
        // exactly as before #378 — and a root that is not the official feed keeps verifying against the profile pin.
        const string sha = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        const string serverRoot = "https://vpn.example.com/downloads/";
        var json = UpdateSigning.Sign(BuildManifest(Newer, sha, withUrl: false), TestManifests.Seed).ToJson();

        var offer = ApkUpdate.SelectOfferFromManifest(json, serverRoot, Current);
        Assert.NotNull(offer);
        Assert.Equal($"{serverRoot}{Newer}/idnet-client-android.apk", offer.Url); // the join {root}/{version}/{file} — unchanged

        // The pin wrap for a non-official root: the profile's deployment key decides (the #210 layer 2, untouched).
        Assert.Null(ApkUpdate.VerifyOffer(json, serverRoot, offer, null, UpdateFeeds.PinFor(serverRoot, TestManifests.PinnedHex)));
        Assert.NotNull(ApkUpdate.VerifyOffer(json, serverRoot, offer, null, UpdateFeeds.PinFor(serverRoot, null))); // no pin, no vouch: fail closed
    }

    private static string FlipOneSignatureDigit(string signedJson)
    {
        const string marker = "\"signature\":\"";
        var i = signedJson.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        return signedJson[..i] + (signedJson[i] == 'a' ? 'b' : 'a') + signedJson[(i + 1)..]; // one hex digit of the signature off
    }
}
