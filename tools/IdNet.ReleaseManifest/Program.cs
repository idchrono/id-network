using System.Security.Cryptography;
using IdNet.Core.Updates;

namespace IdNet.ReleaseManifest;

/// <summary>The official-feed manifest generator/signer (spec #378): walks a <c>scripts/build.sh --release</c> output
/// directory, hashes every canonical release artifact it finds, and writes the signed <c>manifest.json</c> the GitHub
/// Release carries — the document the built-in official feed serves and clients verify against
/// <see cref="UpdateFeeds.OfficialReleasePublicKeyHex"/>. Spec #386 extends the table to the OpenWrt clients and the
/// Linux x64 server so the static GitHub install bootstraps can resolve every platform from the same signed manifest.
/// The name→platform map lives HERE (the server's <c>ReleasePublisher.ArtifactNames</c> is deliberately not referenced
/// — the server is untouched, and linux-arm64 is out of the release by decision). GitHub serves release assets at
/// <c>releases/download/&lt;tag&gt;/&lt;file&gt;</c>, not at a joinable tree, so every artifact carries its absolute
/// <see cref="DownloadArtifact.Url"/>; the signature is the same Ed25519 envelope spec #210 established
/// (<see cref="UpdateSigning.Sign"/> over the canonical payload).</summary>
public static class ReleaseManifestTool
{
    /// <summary>The canonical release artifact names of a <c>--release</c> build and their platform keys — the tool's
    /// own table, kept in sync with <c>scripts/build.sh --release</c>: the four desktop/Android clients (spec #378), the
    /// OpenWrt arm64 client and the Linux x64 server (spec #386; #394 retired the openwrt-x64 row — OpenWrt is
    /// arm64-only). linux-arm64 and server-linux-arm64 are out of the release by decision; a returning platform is a
    /// row here + a CI pass, nothing else.</summary>
    private static readonly (string File, string Platform)[] CanonicalReleaseArtifacts =
    [
        ("idnet-client-linux-x64", "linux-x64"),
        ("idnet-client-mac", "osx-arm64"),
        ("idnet-client-win.exe", "win-x64"),
        ("idnet-client-android.apk", "android"),
        ("idnet-client-openwrt-arm64", "openwrt-arm64"),
        ("idnet-server-linux-x64", "server-linux-x64"),
    ];

    /// <summary>The repository base the artifact URLs are built from when <c>--repo-base</c> is not given.</summary>
    public const string DefaultRepoBase = "https://github.com/idchrono/id-network";

    /// <summary>The env var CI puts the 32-byte Ed25519 release seed in (GitHub secret <c>IDNET_RELEASE_SIGN_KEY</c>).</summary>
    public const string KeyEnvVar = "IDNET_RELEASE_SIGN_KEY";

    /// <summary>Builds the SIGNED feed manifest for one release: one version entry (the release itself) carrying every
    /// canonical release artifact found in <paramref name="artifactDir"/> — sha256 + size of the bytes ON DISK, and
    /// <c>Url = {repoBase}/releases/download/{version}/{file}</c>. A canonical name missing from the directory is
    /// skipped with a warning (the release simply does not carry that platform); an empty directory is a hard error —
    /// there is nothing to publish. The result is signed with <paramref name="seed"/> (32 bytes) via
    /// <see cref="UpdateSigning.Sign"/>.</summary>
    /// <exception cref="DirectoryNotFoundException"><paramref name="artifactDir"/> does not exist.</exception>
    /// <exception cref="InvalidDataException">the directory carries NONE of the canonical release artifacts.</exception>
    internal static DownloadsManifest BuildReleaseManifest(string artifactDir, string version, string repoBase, byte[] seed)
    {
        if (!Directory.Exists(artifactDir))
        {
            throw new DirectoryNotFoundException($"artifact directory '{artifactDir}' does not exist");
        }

        if (string.IsNullOrWhiteSpace(version))
        {
            throw new ArgumentException("the release version (tag) must not be empty", nameof(version));
        }

        var artifacts = new List<DownloadArtifact>();
        foreach (var (file, platform) in CanonicalReleaseArtifacts)
        {
            var path = Path.Combine(artifactDir, file);
            if (!File.Exists(path))
            {
                Console.Error.WriteLine($"warning: '{file}' ({platform}) not found in '{artifactDir}' — the release carries no {platform} artifact");
                continue;
            }

            var sha256 = SHA256.HashData(File.OpenRead(path));
            artifacts.Add(new DownloadArtifact
            {
                Platform = platform,
                File = file,
                Sha256 = Convert.ToHexString(sha256).ToLowerInvariant(),
                Size = new FileInfo(path).Length,
                Url = $"{repoBase.TrimEnd('/')}/releases/download/{version}/{file}",
            });
        }

        if (artifacts.Count == 0)
        {
            throw new InvalidDataException($"'{artifactDir}' carries none of the canonical release artifacts — nothing to publish");
        }

        var manifest = new DownloadsManifest
        {
            Latest = version,
            Versions = [new DownloadVersionEntry { Version = version, Artifacts = artifacts }],
        };
        return UpdateSigning.Sign(manifest, seed);
    }

    /// <summary>CLI: <c>--dir &lt;artifactDir&gt; --version &lt;tag&gt; [--repo-base &lt;url&gt;] [--out &lt;manifestPath&gt;]
    /// [--key-file &lt;path&gt;]</c>. The signing seed comes from <c>--key-file</c> (a file whose trimmed content is the
    /// 64-hex seed) or, when that is not given, from the <see cref="KeyEnvVar"/> env var (CI's secret). Writes the
    /// signed manifest as compact JSON (the repo's manifest convention — no trailing newline, cf. ReleasePublisher)
    /// atomically (temp + move). Exit code 0 on success, 1 with a stderr message on any failure.</summary>
    public static int Main(string[] args)
    {
        try
        {
            string? dir = null, version = null, repoBase = null, outPath = null, keyFile = null;
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--dir": dir = Value(args, ref i); break;
                    case "--version": version = Value(args, ref i); break;
                    case "--repo-base": repoBase = Value(args, ref i); break;
                    case "--out": outPath = Value(args, ref i); break;
                    case "--key-file": keyFile = Value(args, ref i); break;
                    default:
                        Console.Error.WriteLine($"unknown argument '{args[i]}' — usage: --dir <artifactDir> --version <tag> [--repo-base <url>] [--out <manifestPath>] [--key-file <path>]");
                        return 1;
                }
            }

            if (dir is null || version is null)
            {
                Console.Error.WriteLine("--dir and --version are required");
                return 1;
            }

            var seed = LoadSeed(keyFile);
            var manifest = BuildReleaseManifest(dir, version, repoBase ?? DefaultRepoBase, seed);
            outPath ??= Path.Combine(dir, "manifest.json");
            var tmp = outPath + ".tmp";
            try
            {
                File.WriteAllText(tmp, manifest.ToJson());
                File.Move(tmp, outPath, overwrite: true); // the repo store convention: a reader never sees a partial manifest
            }
            catch
            {
                try { File.Delete(tmp); } catch (Exception) { /* best effort: no half-written temp left behind */ }
                throw;
            }

            Console.WriteLine($"wrote {outPath} — {manifest.Versions[0].Artifacts.Count} artifacts, signed with the release key");
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or DirectoryNotFoundException or InvalidDataException or IOException or UnauthorizedAccessException or FormatException)
        {
            Console.Error.WriteLine($"release manifest failed: {e.Message}");
            return 1;
        }
    }

    /// <summary>The signing seed: <c>--key-file</c> when given (trimmed content = 64-hex seed), else the
    /// <see cref="KeyEnvVar"/> env var. Wrong length or malformed hex is a hard error — signing with the wrong key
    /// would make every client reject the feed.</summary>
    private static byte[] LoadSeed(string? keyFile)
    {
        var hex = keyFile is not null ? File.ReadAllText(keyFile) : Environment.GetEnvironmentVariable(KeyEnvVar);
        if (string.IsNullOrWhiteSpace(hex))
        {
            throw new InvalidDataException($"no release signing key — pass --key-file <path> or set {KeyEnvVar} (the CI secret)");
        }

        hex = hex.Trim();
        if (hex.Length != UpdateSigning.KeyLen * 2)
        {
            throw new InvalidDataException($"the release signing key must be {UpdateSigning.KeyLen * 2} hex characters ({UpdateSigning.KeyLen} bytes)");
        }

        return Convert.FromHexString(hex); // FormatException on malformed hex → caller's exit 1
    }

    private static string? Value(string[] args, ref int i)
    {
        if (i + 1 >= args.Length)
        {
            throw new ArgumentException($"argument '{args[i]}' is missing its value");
        }

        return args[++i];
    }
}
