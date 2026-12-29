using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #378's built-in official feed: the committed facts (the GitHub-releases root + the release-signing
/// public half) and (spec #461) the one key verification resolves — the release key, on every platform. Pure static calls — no disk, no HTTP.</summary>
public class UpdateFeedsTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Official_Root_And_The_Release_Key_Are_The_Committed_Feed_Facts()
    {
        // The root GitHub serves the latest ordinary release's manifest.json asset at (releases/latest skips prereleases).
        Assert.Equal("https://github.com/idchrono/id-network/releases/latest/download/", UpdateFeeds.OfficialRoot);
        // Only the PUBLIC half is ever committed — the seed lives in the CI secret + an offline backup.
        Assert.Matches("^[0-9a-f]{64}$", UpdateFeeds.OfficialReleasePublicKeyHex);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Verification_Resolves_Only_The_Release_Key()
    {
        // Spec #461: the official feed is the one update source, so there is no per-root pin resolution any more — the
        // release key (the committed public half, or the suite's shared test pair through the override seam) is the
        // only key a manifest ever verifies against. The suite's module initializer stands the test pair up.
        Assert.Equal(TestManifests.PinnedHex, UpdateFeeds.ReleasePublicKeyHexOverride);
        Assert.Equal(TestManifests.PinnedHex, UpdateFeeds.ReleasePublicKeyHex);
        Assert.NotEqual(UpdateFeeds.OfficialReleasePublicKeyHex, UpdateFeeds.ReleasePublicKeyHex); // the release seed never ships — tests never sign with it
    }
}
