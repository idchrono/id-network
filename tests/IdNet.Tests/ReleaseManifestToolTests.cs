using System.Security.Cryptography;
using IdNet.Core.Updates;
using IdNet.ReleaseManifest;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #378's build-side signer: what <c>tools/IdNet.ReleaseManifest</c> writes into the GitHub Release —
/// one version entry carrying every canonical CLIENT artifact found in the build dir (sha256 + size of the bytes on
/// disk, absolute <c>releases/download/&lt;tag&gt;/&lt;file&gt;</c> URLs), signed with the release seed. The golden pins
/// the canonical bytes byte-exact so the published document can never drift; the signature half proves the document
/// verifies against the seed's public half — the key <see cref="UpdateFeeds.OfficialReleasePublicKeyHex"/> carries.</summary>
public class ReleaseManifestToolTests
{
    private const string Version = "2027.01.15.1200"; // the spec's example tag — no 'v' prefix, the stamp clients compare ordinally
    private const string RepoBase = "https://github.com/idchrono/id-network";

    /// <summary>Fixed four-byte-class fixtures: the canonical client set with trivially known bytes.</summary>
    private static readonly (string Name, byte[] Bytes)[] CanonicalFixtures =
    [
        ("idnet-client-linux-x64", [1, 2, 3]),
        ("idnet-client-mac", [4, 5]),
        ("idnet-client-win.exe", [6]),
        ("idnet-client-android.apk", [7, 8, 9, 10]),
    ];

    private static string ArtifactDirWith(params (string Name, byte[] Bytes)[] files)
    {
        var dir = Directory.CreateTempSubdirectory("idnet-release-manifest-").FullName;
        foreach (var (name, bytes) in files)
        {
            File.WriteAllBytes(Path.Combine(dir, name), bytes);
        }

        return dir;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    [Fact]
    public void The_Built_Manifest_Carries_Every_Canonical_Artifact_With_Its_Url_Hash_And_Size()
    {
        var dir = ArtifactDirWith(CanonicalFixtures);
        try
        {
            var manifest = ReleaseManifestTool.BuildReleaseManifest(dir, Version, RepoBase, TestManifests.Seed);

            Assert.Equal(Version, manifest.Latest); // the release marks itself latest
            var entry = Assert.Single(manifest.Versions);
            Assert.Equal(Version, entry.Version);
            Assert.Equal(4, entry.Artifacts.Count);
            foreach (var (name, bytes) in CanonicalFixtures)
            {
                var a = entry.Artifacts.Single(x => x.File == name);
                Assert.Equal(name switch
                {
                    "idnet-client-linux-x64" => "linux-x64",
                    "idnet-client-mac" => "osx-arm64",
                    "idnet-client-win.exe" => "win-x64",
                    _ => "android",
                }, a.Platform);
                Assert.Equal(Sha(bytes), a.Sha256);                    // the hash of the bytes ON DISK — what clients verify downloads against
                Assert.Equal(bytes.LongLength, a.Size);
                Assert.Equal($"{RepoBase}/releases/download/{Version}/{name}", a.Url); // the absolute release URL GitHub serves
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void The_Signature_Verifies_Against_The_Release_Key_And_Fails_On_A_Flip()
    {
        var dir = ArtifactDirWith(CanonicalFixtures);
        try
        {
            var manifest = ReleaseManifestTool.BuildReleaseManifest(dir, Version, RepoBase, TestManifests.Seed);
            var releaseKey = UpdateSigning.PublicHex(TestManifests.Seed);
            Assert.True(UpdateSigning.TryVerify(manifest, releaseKey)); // the seed's public half vouches — in production this is UpdateFeeds.OfficialReleasePublicKeyHex

            Assert.False(UpdateSigning.TryVerify(manifest, UpdateSigning.PublicHex(Enumerable.Range(100, 32).Select(i => (byte)i).ToArray()))); // a foreign key rejects

            var tampered = manifest with
            {
                Versions = [manifest.Versions[0] with { Artifacts = [manifest.Versions[0].Artifacts[0] with { Sha256 = new string('f', 64) }, .. manifest.Versions[0].Artifacts[1..]] }],
            };
            Assert.False(UpdateSigning.TryVerify(tampered, releaseKey)); // an artifact hash swapped under the signature fails like any byte flip
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void The_Published_Document_Is_Pinned_Golden_Byte_Exact()
    {
        var dir = ArtifactDirWith(CanonicalFixtures);
        try
        {
            var manifest = ReleaseManifestTool.BuildReleaseManifest(dir, Version, RepoBase, TestManifests.Seed);
            Assert.Equal(Golden, manifest.ToJson()); // the exact document CI publishes — keys in record order, url after size, signature last
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>The exact document the tool writes for <see cref="CanonicalFixtures"/> at <see cref="Version"/> —
    /// pinned byte-for-byte: keys in record order, "url" after "size", the signature last.</summary>
    private const string Golden = """
        {"latest":"2027.01.15.1200","versions":[{"version":"2027.01.15.1200","artifacts":[{"platform":"linux-x64","file":"idnet-client-linux-x64","sha256":"039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81","size":3,"url":"https://github.com/idchrono/id-network/releases/download/2027.01.15.1200/idnet-client-linux-x64"},{"platform":"osx-arm64","file":"idnet-client-mac","sha256":"2fa1b377bf67309f65e5e7bc9d924345ca648dec4e601a398a9cb497dcba3765","size":2,"url":"https://github.com/idchrono/id-network/releases/download/2027.01.15.1200/idnet-client-mac"},{"platform":"win-x64","file":"idnet-client-win.exe","sha256":"67586e98fad27da0b9968bc039a1ef34c939b9b8e523a8bef89d478608c5ecf6","size":1,"url":"https://github.com/idchrono/id-network/releases/download/2027.01.15.1200/idnet-client-win.exe"},{"platform":"android","file":"idnet-client-android.apk","sha256":"6ff2c765a84cd1cb50960c12d9c436bac1260375f05fa967e2903197f66c4220","size":4,"url":"https://github.com/idchrono/id-network/releases/download/2027.01.15.1200/idnet-client-android.apk"}]}],"signature":"c38dda93baf27c9e7c0bebee4a6a3899ec6ce908f265d94b5d5645764ab32643a6a8ff2d55d267c6ec09edc892d4a6ea4727e40e8e17d9a4cfb2341a79c0750b"}
        """;

    [Fact]
    public void A_Missing_Artifact_Is_Skipped_And_An_Empty_Dir_Is_A_Hard_Error()
    {
        var dir = ArtifactDirWith(CanonicalFixtures[0], CanonicalFixtures[3]); // linux + android only
        try
        {
            var manifest = ReleaseManifestTool.BuildReleaseManifest(dir, Version, RepoBase, TestManifests.Seed);
            Assert.Equal(["linux-x64", "android"], manifest.Versions[0].Artifacts.Select(a => a.Platform).ToArray()); // the release carries what the dir has — no phantom entries
        }
        finally { Directory.Delete(dir, true); }

        var serverOnly = ArtifactDirWith(("idnet-server-linux-x64", new byte[] { 1 })); // a server binary is NOT a client artifact
        try
        {
            Assert.Throws<InvalidDataException>(() => ReleaseManifestTool.BuildReleaseManifest(serverOnly, Version, RepoBase, TestManifests.Seed));
        }
        finally { Directory.Delete(serverOnly, true); }

        Assert.Throws<DirectoryNotFoundException>(() => ReleaseManifestTool.BuildReleaseManifest(Path.Combine(Path.GetTempPath(), "idnet-no-such-dir-378"), Version, RepoBase, TestManifests.Seed));
    }

    [Fact]
    public void The_CLI_Writes_The_Signed_Manifest_And_Fails_Loudly_On_Bad_Input()
    {
        var dir = ArtifactDirWith(CanonicalFixtures);
        var keyFile = Path.Combine(dir, "release-sign-key.txt");
        File.WriteAllText(keyFile, Convert.ToHexString(TestManifests.Seed).ToLowerInvariant() + "\n"); // the seed the way CI's secret carries it (trimmed on read)
        try
        {
            Assert.Equal(0, ReleaseManifestTool.Main(["--dir", dir, "--version", Version, "--repo-base", RepoBase, "--key-file", keyFile]));
            var onDisk = DownloadsManifest.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
            Assert.True(UpdateSigning.TryVerify(onDisk, UpdateSigning.PublicHex(TestManifests.Seed))); // what landed on disk is what the key vouches for
            Assert.Equal(Version, onDisk.Latest);

            Assert.Equal(1, ReleaseManifestTool.Main(["--version", Version]));                          // --dir missing
            Assert.Equal(1, ReleaseManifestTool.Main(["--dir", dir]));                                  // --version missing
            Assert.Equal(1, ReleaseManifestTool.Main(["--dir", dir, "--version", Version, "--bogus"])); // unknown argument
            Assert.Equal(1, ReleaseManifestTool.Main(["--dir", dir, "--version", Version, "--key-file", Path.Combine(dir, "no-such-key")])); // missing key file
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>Runs the assertion with <see cref="ReleaseManifestTool.KeyEnvVar"/> pinned to <paramref name="value"/>,
    /// restoring whatever stood before — the same set/restore env discipline UpdateSettingsTests uses for IDNET_AUTO_UPDATE.</summary>
    private static void WithReleaseKeyEnv(string? value, Action assert)
    {
        var previous = Environment.GetEnvironmentVariable(ReleaseManifestTool.KeyEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(ReleaseManifestTool.KeyEnvVar, value);
            assert();
        }
        finally
        {
            Environment.SetEnvironmentVariable(ReleaseManifestTool.KeyEnvVar, previous); // null restores "unset"
        }
    }

    [Fact]
    public void The_Env_Var_Carries_The_Seed_End_To_End_And_An_Unset_Seed_Fails_Loudly()
    {
        var dir = ArtifactDirWith(CanonicalFixtures);
        try
        {
            // CI's signing step: NO --key-file — the seed arrives only through IDNET_RELEASE_SIGN_KEY (the GitHub secret,
            // newline and all, trimmed on read). The tool must sign with exactly that seed and land the manifest.
            WithReleaseKeyEnv(Convert.ToHexString(TestManifests.Seed).ToLowerInvariant() + "\n", () =>
            {
                Assert.Equal(0, ReleaseManifestTool.Main(["--dir", dir, "--version", Version, "--repo-base", RepoBase]));
                var onDisk = DownloadsManifest.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
                Assert.True(UpdateSigning.TryVerify(onDisk, UpdateSigning.PublicHex(TestManifests.Seed))); // the env-var seed's public half vouches — no other key source exists on this path
                Assert.Equal(Version, onDisk.Latest);
                Assert.Equal(4, onDisk.Versions[0].Artifacts.Count);
            });

            // No --key-file AND no env var → a hard failure naming the secret: never a silently unsigned (or wrongly keyed) manifest.
            WithReleaseKeyEnv(null, () =>
            {
                Assert.Equal(1, ReleaseManifestTool.Main(["--dir", dir, "--version", Version, "--repo-base", RepoBase]));
            });
        }
        finally { Directory.Delete(dir, true); }
    }
}
