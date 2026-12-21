namespace IdNet.Core.Updates;

/// <summary>The built-in official update feed (spec #378): GitHub Releases of this repository carry the signed
/// <c>manifest.json</c> of every release, and the clients that never heard of a server check THAT feed. One place
/// holds the three facts every caller needs — the official root, the release-signing public key, and the pin-resolution
/// rule that feeds <see cref="UpdateOffers.VerifyOffer"/>: the official feed verifies against the built-in release key
/// (the #210 layer-2 pin), every other root keeps the profile's pinned deployment key unchanged. The private half of
/// the key lives only in the CI secret <c>IDNET_RELEASE_SIGN_KEY</c> (+ an offline backup); only the public half is
/// ever committed.</summary>
public static class UpdateFeeds
{
    /// <summary>The built-in official feed root: GitHub serves the latest ordinary release's <c>manifest.json</c> asset
    /// at <c>releases/latest/download/&lt;file&gt;</c> (302 → CDN; the clients' default handlers follow). Ordinary releases
    /// only — <c>latest</c> skips prereleases.</summary>
    public const string OfficialRoot = "https://github.com/idchrono/id-network/releases/latest/download/";

    /// <summary>Public half of the project's release-signing key (minted once, spec #378): every official-feed manifest
    /// is signed with the matching seed in CI (<c>tools/IdNet.ReleaseManifest</c>), and this is the key that verifies it
    /// when no server announcement vouches for the feed.</summary>
    public const string OfficialReleasePublicKeyHex = "82203f5cdd2b9a2ac58f7303bac01f38a84b6693458609aec2c6c8dac526a595";

    /// <summary>The canonical form of <see cref="OfficialRoot"/> — computed once through the SAME canonicalization the
    /// announcement binding uses, so "is this root the official feed?" can never drift from what an announcement compares.</summary>
    private static readonly string? OfficialCanonicalRoot = UpdateOffers.CanonicalRoot(OfficialRoot);

    /// <summary>Test seam (house style): the release key the official feed verifies against. Null in production (the
    /// built-in <see cref="OfficialReleasePublicKeyHex"/>); the tests cannot sign with the real release seed — it is
    /// never committed — so they swap in their own test key pair and sign the official-feed manifests with it.</summary>
    internal static string? ReleasePublicKeyHexOverride { get; set; }

    /// <summary>Whether <paramref name="root"/> IS the official feed: compared after the same canonicalization
    /// (scheme/host case, default port, trailing slash) the announcement binding uses — a root spelled differently is
    /// still the official feed.</summary>
    internal static bool IsOfficial(string? root) =>
        UpdateOffers.CanonicalRoot(root) is { } canonical && canonical == OfficialCanonicalRoot;

    /// <summary>The verifying key for a manifest fetched at <paramref name="root"/>: the official feed → the release key
    /// (this seam's answer when set); everything else → the profile's pinned deployment key (the #210 layer-2 pin,
    /// unchanged). This is the ONE wrap both platforms apply before <see cref="UpdateOffers.VerifyOffer"/> — the #210
    /// gate layers themselves are untouched.</summary>
    public static string? PinFor(string? root, string? pinnedKeyHex) =>
        IsOfficial(root) ? ReleasePublicKeyHexOverride ?? OfficialReleasePublicKeyHex : pinnedKeyHex;
}
