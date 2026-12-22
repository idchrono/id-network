namespace IdNet.Core.Updates;

/// <summary>The built-in official update feed (spec #378): GitHub Releases of this repository carry the signed
/// <c>manifest.json</c> of every release, and since spec #461 it is the ONLY update source — every client check and the
/// server's own self-update check fetch it. One place holds the two facts every caller needs: the official root and the
/// release-signing public key every manifest verifies against (<see cref="ReleasePublicKeyHex"/>, fed into
/// <see cref="UpdateOffers.VerifyOffer"/> — the #210 signature rule, the one trust anchor left). The private half of the key
/// lives only in the CI secret <c>IDNET_RELEASE_SIGN_KEY</c> (+ an offline backup); only the public half is ever committed.</summary>
public static class UpdateFeeds
{
    /// <summary>The built-in official feed root: GitHub serves the latest ordinary release's <c>manifest.json</c> asset
    /// at <c>releases/latest/download/&lt;file&gt;</c> (302 → CDN; the clients' default handlers follow). Ordinary releases
    /// only — <c>latest</c> skips prereleases.</summary>
    public const string OfficialRoot = "https://github.com/idchrono/id-network/releases/latest/download/";

    /// <summary>Public half of the project's release-signing key (minted once, spec #378): every official-feed manifest
    /// is signed with the matching seed in CI (<c>tools/IdNet.ReleaseManifest</c>), and this is the key that verifies it.</summary>
    public const string OfficialReleasePublicKeyHex = "82203f5cdd2b9a2ac58f7303bac01f38a84b6693458609aec2c6c8dac526a595";

    /// <summary>Test seam (house style): the release key the official feed verifies against. Null in production (the
    /// built-in <see cref="OfficialReleasePublicKeyHex"/>); the tests cannot sign with the real release seed — it is
    /// never committed — so they swap in their own test key pair and sign the official-feed manifests with it.</summary>
    internal static string? ReleasePublicKeyHexOverride { get; set; }

    /// <summary>The key every update manifest verifies against (spec #461: no announcement, no per-server pin any more): the
    /// built-in <see cref="OfficialReleasePublicKeyHex"/>, or the test seam's key when set.</summary>
    public static string ReleasePublicKeyHex => ReleasePublicKeyHexOverride ?? OfficialReleasePublicKeyHex;
}
