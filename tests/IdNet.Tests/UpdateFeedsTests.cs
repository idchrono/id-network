using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #378's built-in official feed: the committed facts (the GitHub-releases root + the release-signing
/// public half), the canonicalization-based root recognition shared with the announcement binding, and the pin-resolution
/// rule both platforms wrap VerifyOffer with — the official feed verifies against the release key, every other root keeps
/// the profile's pinned deployment key (#210 layer 2, unchanged). Pure static calls — no disk, no HTTP.</summary>
public class UpdateFeedsTests
{
    [Fact]
    public void The_Official_Root_And_The_Release_Key_Are_The_Committed_Feed_Facts()
    {
        // The root GitHub serves the latest ordinary release's manifest.json asset at (releases/latest skips prereleases).
        Assert.Equal("https://github.com/idchrono/id-network/releases/latest/download/", UpdateFeeds.OfficialRoot);
        // Only the PUBLIC half is ever committed — the seed lives in the CI secret + an offline backup.
        Assert.Matches("^[0-9a-f]{64}$", UpdateFeeds.OfficialReleasePublicKeyHex);
    }

    [Theory]
    [InlineData(UpdateFeeds.OfficialRoot, true)]                                                     // verbatim
    [InlineData("https://github.com/idchrono/id-network/releases/latest/download", true)]           // trailing slash absent — canonicalization adds it
    [InlineData("HTTPS://GitHub.COM/idchrono/id-network/releases/latest/download/", true)]          // scheme/host case is not identity
    [InlineData("https://github.com/idchrono/id-network/releases/latest/download/manifest.json", false)] // the manifest URL itself is a path ON the root, not the root
    [InlineData("https://github.com/other/repo/releases/latest/download/", false)]                  // another repo's releases
    [InlineData("https://dl.example.com/downloads/", false)]                                        // a server's announced root
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void IsOfficial_Recognizes_The_Official_Root_After_Canonicalization(string? root, bool expected)
    {
        Assert.Equal(expected, UpdateFeeds.IsOfficial(root));
    }

    [Fact]
    public void PinFor_Every_Non_Official_Root_Keeps_The_Profile_Pin_Untouched()
    {
        const string pin = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
        Assert.Equal(pin, UpdateFeeds.PinFor(null, pin));                                   // no root: the profile's layer, as before
        Assert.Equal(pin, UpdateFeeds.PinFor("https://dl.example.com/downloads/", pin));    // a server's announced root
        Assert.Equal(pin, UpdateFeeds.PinFor("https://github.com/other/repo/releases/latest/download/", pin)); // another repo's releases are NOT the official feed
        Assert.Null(UpdateFeeds.PinFor("https://dl.example.com/downloads/", null));         // no pin stays no pin — the #210 fail-closed layer is untouched
    }

    [Fact]
    public void PinFor_The_Official_Root_Verifies_Against_The_Release_Key()
    {
        // The release seed is never committed, so the suite swaps the release key for the shared test pair — every
        // official-feed test class stands the SAME value up, so this static seam can never disagree across the suite.
        UpdateFeeds.ReleasePublicKeyHexOverride = TestManifests.PinnedHex;
        Assert.Equal(TestManifests.PinnedHex, UpdateFeeds.PinFor(UpdateFeeds.OfficialRoot, null));               // no profile pin: the release key decides (AC2's fresh-install path)
        Assert.Equal(TestManifests.PinnedHex, UpdateFeeds.PinFor(UpdateFeeds.OfficialRoot, TestManifests.PinnedHex)); // the official feed never falls through to the profile pin
        Assert.Equal(TestManifests.PinnedHex, UpdateFeeds.PinFor("https://github.com/idchrono/id-network/releases/latest/download", "aa")); // canonical variants route through the same rule
        Assert.Null(UpdateFeeds.PinFor(UpdateFeeds.OfficialRoot + "manifest.json", null));                        // the manifest URL is a path ON the root, not the root — callers pass manifestBase, and only the root resolves to the release key
    }
}
