using IdNet.Core.Updates;

namespace IdNet.Tests;

/// <summary>Spec #461: every manifest verifies against the release key only, and the release seed never ships — so the
/// whole suite stands the shared test pair up as the release key once, before any test runs (the same value every
/// official-feed test assigned by hand before; a foreign-key case signs with another seed instead of moving the seam). Every
/// app the suite builds now checks the official feed from its first start, so the same initializer keeps the default fetch
/// off the real feed (a test that wants a feed answers through its fetcher seam or a loopback stand-in).
/// Split out of <see cref="TestManifests"/> by spec #621: both seams (<see cref="UpdateFeeds.ReleasePublicKeyHexOverride"/>,
/// <see cref="UpdateHttp.FetchGuard"/>) are INTERNAL to IdNet.Core, so this file is linked only into the test projects
/// that hold IdNet.Core's InternalsVisibleTo grant — projects that merely build manifests link <see cref="TestManifests"/> alone.</summary>
internal static class TestReleaseKeyInit
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void UseTestReleaseKey()
    {
        UpdateFeeds.ReleasePublicKeyHexOverride = TestManifests.PinnedHex;
        UpdateHttp.FetchGuard = url => url.StartsWith(UpdateFeeds.OfficialRoot, StringComparison.Ordinal)
            ? "the test suite never fetches the real official feed"
            : null;
    }
}
