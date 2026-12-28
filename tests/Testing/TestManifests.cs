using IdNet.Core.Updates;

namespace IdNet.Tests;

/// <summary>Shared manifest builder for the update tests: one release marked latest with the given artifacts, serialized through the
/// shared wire model — exactly what the server publishes at manifest.json. Spec #210 added the verification gate: manifests whose
/// offers must LAND either match a recorded announcement (strict binding) or carry a signature over a pinned key — <see cref="Seed"/>/
/// <see cref="PinnedHex"/> + <see cref="SignedJson"/> are the shared test key pair for the signature layer.
/// The suite-wide release-key stand-in and the feed guard ride in <c>TestReleaseKeyInit.cs</c> instead: those two seams are
/// INTERNAL to IdNet.Core, and keeping them out of this builder lets test projects that hold no IdNet.Core internals
/// grant link it freely (spec #621).</summary>
internal static class TestManifests
{
    public static readonly byte[] Seed = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(); // fixed 32-byte Ed25519 seed — tests only
    public static string PinnedHex => UpdateSigning.PublicHex(Seed);                             // the public half every signed test manifest signs with

    public static DownloadsManifest Build(string version, params (string Platform, string File, string Sha)[] artifacts) => new DownloadsManifest
    {
        Latest = version,
        Versions =
        [
            new DownloadVersionEntry
            {
                Version = version,
                Artifacts = artifacts.Select(a => new DownloadArtifact { Platform = a.Platform, File = a.File, Sha256 = a.Sha, Size = 7 }).ToList(),
            },
        ],
    };

    public static string Json(string version, params (string Platform, string File, string Sha)[] artifacts) => Build(version, artifacts).ToJson();

    /// <summary>The same manifest signed (via <see cref="UpdateSigning.Sign"/>) with <see cref="Seed"/> — passes the signature layer of
    /// <see cref="UpdateOffers.VerifyOffer"/> against the suite's stand-in release key <see cref="PinnedHex"/>.</summary>
    public static string SignedJson(string version, params (string Platform, string File, string Sha)[] artifacts) => UpdateSigning.Sign(Build(version, artifacts), Seed).ToJson();
    public static string SignedJson(DownloadsManifest manifest) => UpdateSigning.Sign(manifest, Seed).ToJson();
}
