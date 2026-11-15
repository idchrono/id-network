using System.IO;
using System.Security.Cryptography;
using IdNet.Core.Install;
using IdNet.Core.Updates;
using IdNet.Server.Web;

namespace IdNet.Server.Install;

/// <summary>The <c>idnet-server publish-release</c> arguments (spec #215).</summary>
public sealed record PublishReleaseOptions
{
    /// <summary>The release directory holding canonical artifact names (<c>build.sh --release</c> output).</summary>
    public required string Directory { get; init; }

    /// <summary>The downloads dir; null = <c>IDNET_DL_DIR</c>, else the sibling of the data dir (the server's own default).</summary>
    public string? DownloadsDir { get; init; }

    /// <summary>Release stamp; null = read from <c>&lt;dir&gt;/.release-stamp</c>.</summary>
    public string? Version { get; init; }

    /// <summary>The data dir used for the default downloads-dir resolution.</summary>
    public string? DataDir { get; init; }

    public bool DryRun { get; init; }
}

/// <summary><c>idnet-server publish-release &lt;dir&gt;</c> (spec #215): the product replacement for
/// the retired deploy script's bash+jq staging and manifest merge. It feeds the directory through the SAME
/// <see cref="ReleasePublisher"/> the admin UI uses (streamed hashing, per-platform retention, merged manifest,
/// nothing-changed gate), then restores ownership of the downloads dir to the unit's <c>User=</c> so the running server
/// can still publish and roll back. Because the downloads dir is watched at top level by <c>DownloadsState</c>, the
/// running server hot-reloads the catalog and announces the release without a restart.</summary>
public sealed class ReleasePublishCommand
{
    /// <summary>The unit whose <c>User=</c> owns the downloads dir.</summary>
    public string UnitName { get; set; } = "idnet-server";

    /// <summary>Runner for <c>systemctl cat</c>/<c>chown</c> — a recording fake in tests.</summary>
    public IProcessRunner? Runner { get; set; }

    /// <summary>Whether to restore ownership (production: root); a seam so tests can prove the chown call.</summary>
    public Func<bool>? IsRootProbe { get; set; }

    private IProcessRunner Process => Runner ??= new ProcessRunner();

    /// <summary><c>publish-release</c> entry point: parse, publish, return the process exit code.</summary>
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var (options, error) = Parse(args);
        if (options is null)
        {
            stderr.WriteLine(error);
            return 2;
        }

        return new ReleasePublishCommand().PublishAsync(options, stdout, stderr).GetAwaiter().GetResult();
    }

    /// <summary>Parses <c>publish-release &lt;dir&gt; [--dl-dir DIR] [--version STAMP] [--data DIR] [--dry-run]</c>.</summary>
    public static (PublishReleaseOptions? Options, string? Error) Parse(string[] args)
    {
        string? dir = null;
        string? downloadsDir = null;
        string? version = null;
        string? dataDir = null;
        var dryRun = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dl-dir": if (!Next(args, ref i, out var dl)) { return (null, "--dl-dir needs a DIRECTORY"); } downloadsDir = dl; break;
                case "--version": if (!Next(args, ref i, out var v)) { return (null, "--version needs a RELEASE STAMP"); } version = v; break;
                case "--data": if (!Next(args, ref i, out var data)) { return (null, "--data needs a DIRECTORY"); } dataDir = data; break;
                case "--dry-run": dryRun = true; break;
                case "-h":
                case "--help": return (null, Help());
                default:
                    if (args[i].StartsWith('-')) { return (null, $"unknown option '{args[i]}'\n{Help()}"); }
                    if (dir is not null) { return (null, "publish-release takes exactly one release directory"); }
                    dir = args[i];
                    break;
            }
        }

        if (dir is null) { return (null, Help()); }
        return (new PublishReleaseOptions { Directory = dir, DownloadsDir = downloadsDir, Version = version, DataDir = dataDir, DryRun = dryRun }, null);
    }

    private static bool Next(string[] args, ref int i, out string? value)
    {
        if (i + 1 >= args.Length || args[i + 1].StartsWith('-')) { value = null; return false; }
        value = args[++i];
        return true;
    }

    private static string Help() => """
        usage: idnet-server publish-release <release-dir> [--dl-dir DIR] [--version STAMP] [--data DIR] [--dry-run]
        publishes the canonical artifacts of a release directory (build.sh --release) into the downloads dir:
        per-platform retention, merged manifest.json, nothing-changed skip. The version comes from
        <release-dir>/.release-stamp when --version is omitted. The downloads dir is --dl-dir, else
        $IDNET_DL_DIR, else the installed unit's IDNET_DL_DIR / --dl-dir (the unit written by
        install-service), so running this from the staging dir publishes where the service serves.
        The manifest is signed with the data dir's update-sign-key.json (minted 0600 on first publish;
        --data/IDNET_DATA_DIR must point at the server's data dir).
        """;

    /// <summary>Publishes the directory. Returns 0 (published or nothing changed), 1 (kernel refusal/storage failure), 2 (usage).</summary>
    public async Task<int> PublishAsync(PublishReleaseOptions o, TextWriter stdout, TextWriter stderr)
    {
        if (!Directory.Exists(o.Directory))
        {
            stderr.WriteLine($"release directory '{o.Directory}' does not exist.");
            return 2;
        }

        var version = o.Version ?? ReadStamp(o.Directory);
        if (string.IsNullOrWhiteSpace(version))
        {
            stderr.WriteLine($"no release stamp: pass --version or write '{Path.Combine(o.Directory, ".release-stamp")}' first.");
            return 2;
        }

        if (!ReleasePublisher.IsReleaseStamp(version))
        {
            stderr.WriteLine($"'{version}' is not a release stamp (YYYY.MM.DD.HHMMSS).");
            return 2;
        }

        var files = ReleasePublisher.ArtifactNames
            .Select(name => Path.Combine(o.Directory, name))
            .Where(File.Exists)
            .ToList();
        if (files.Count == 0)
        {
            stderr.WriteLine($"no publishable artifacts in '{o.Directory}' — expected one of: {string.Join(", ", ReleasePublisher.ArtifactNames)}");
            return 2;
        }

        // Where the artifacts actually go. The flag and the environment win; otherwise read the INSTALLED unit —
        // `IDNET_DL_DIR` first, then ExecStart's `--dl-dir`, then the sibling of `--data`. Without this a run from the
        // staging dir (/opt/idnet, as the one-command wrapper and the deploy guide do) silently published into
        // /opt/idnet/idnet-downloads while the service served /var/lib/idnet-downloads — the server updated, the
        // clients' manifest stayed old (spec #215 follow-up).
        var unitText = ReadUnitText();
        var downloadsDir = o.DownloadsDir
            ?? Environment.GetEnvironmentVariable("IDNET_DL_DIR")
            ?? DownloadsDirFromUnit(unitText)
            ?? SiblingDownloadsDir(o.DataDir ?? Environment.GetEnvironmentVariable("IDNET_DATA_DIR"));

        if (o.DryRun)
        {
            stdout.WriteLine($"+ publish {files.Count} artifact(s) as v{version} into {downloadsDir}:");
            foreach (var file in files)
            {
                stdout.WriteLine($"    {Path.GetFileName(file)} ({new FileInfo(file).Length} bytes)");
            }

            stdout.WriteLine("+ per-platform retention + merged manifest.json (skipped entirely when nothing changed)");
            return 0;
        }

        // The old deploy script's gate, now product-side: a re-run of the SAME release (or a release whose every staged
        // artifact is byte-identical to its platform's retained latest) is "nothing changed" — never a 409/exit 1. The
        // kernel's Stage refuses an already-published version before Publish could answer NothingChanged, so the check
        // has to happen here, against the manifest ∩ disk the publisher itself would use.
        var hashes = files.ToDictionary(f => Path.GetFileName(f), Sha256Of, StringComparer.Ordinal);
        var published = TryReadManifest(downloadsDir);
        if (published is not null && UnchangedOrAlreadyPublished(published, version, hashes, stdout, stderr, out var earlyExit))
        {
            return earlyExit;
        }

        try
        {
            // The deployment signing key rides the SAME data dir the server uses (same resolution as the default downloads dir
            // above): first publish mints it 0600, every publish after signs (spec #210). --data must name the server's data dir —
            // a key the server does not carry produces manifests its clients will refuse.
            var dataDir = o.DataDir ?? Environment.GetEnvironmentVariable("IDNET_DATA_DIR") ?? "./data";
            var keyPath = Path.Combine(dataDir, UpdateSigningKeyStore.FileName);
            var publisher = new ReleasePublisher(downloadsDir, signingKeyPath: keyPath);
            foreach (var file in files)
            {
                using var stream = File.OpenRead(file);
                var staged = publisher.Stage(version, Path.GetFileName(file), stream);
                stdout.WriteLine($"staged {Path.GetFileName(file)} sha256={staged.Sha256[..12]}… ({staged.Size} bytes)");
            }

            var manifest = publisher.Publish(version, expectedManifestJson: null);
            stdout.WriteLine($"published v{version} to {downloadsDir} — latest is {manifest.Latest ?? version}");
            RestoreOwnership(downloadsDir, unitText, stdout);
            // Spec #210: the minted/rotated private key has to end up OWNED BY THE SERVER USER too — a root-owned 0600 key is a
            // server that cannot sign or announce its updates. 0600 is preserved; only ownership travels.
            if (File.Exists(keyPath))
            {
                RestoreOwnership(keyPath, unitText, stdout);
            }

            return 0;
        }
        catch (NothingChangedToPublishException ex)
        {
            stdout.WriteLine($"nothing changed: {ex.Message}");
            return 0;
        }
        catch (Exception ex) when (ex is VersionAlreadyPublishedException or VersionOlderThanPublishedException or PublishRejectedException)
        {
            stderr.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex) when (ex is PublishStorageException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            stderr.WriteLine($"publish failed: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Reads the downloads dir's root manifest; null when absent or corrupt (the publisher starts a fresh one).</summary>
    private static DownloadsManifest? TryReadManifest(string downloadsDir)
    {
        try
        {
            var path = Path.Combine(downloadsDir, "manifest.json");
            return File.Exists(path) ? DownloadsManifest.Parse(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>True when the release is a no-op: the exact version is already published with identical bytes, or every
    /// staged artifact equals its platform's retained latest (the old script's nothing-changed gate). Returns the exit
    /// code to use; a same-version with DIFFERENT bytes is the kernel's already-published refusal.</summary>
    private static bool UnchangedOrAlreadyPublished(DownloadsManifest manifest, string version, Dictionary<string, string> hashes,
        TextWriter stdout, TextWriter stderr, out int exitCode)
    {
        var existing = manifest.Versions.FirstOrDefault(v => v.Version == version);
        if (existing is not null)
        {
            var identical = hashes.All(kv => existing.Artifacts.Any(a => a.File == kv.Key && string.Equals(a.Sha256, kv.Value, StringComparison.OrdinalIgnoreCase)));
            if (identical)
            {
                stdout.WriteLine($"nothing changed: v{version} is already published with identical bytes");
                exitCode = 0;
                return true;
            }

            stderr.WriteLine($"version {version} is already published");
            exitCode = 1;
            return true;
        }

        var everyPlatformUnchanged = hashes.All(kv =>
        {
            var platform = ReleasePublisher.PlatformOf(kv.Key);
            if (platform is null)
            {
                return true; // ignored files never block a publish
            }

            var retained = manifest.Versions
                .Where(v => v.Artifacts.Any(a => a.Platform == platform))
                .OrderByDescending(v => v.Version, StringComparer.Ordinal)
                .SelectMany(v => v.Artifacts)
                .FirstOrDefault(a => a.Platform == platform);
            return retained is not null && string.Equals(retained.Sha256, kv.Value, StringComparison.OrdinalIgnoreCase);
        });
        if (everyPlatformUnchanged)
        {
            stdout.WriteLine($"nothing changed: every staged artifact is byte-identical to its platform's retained latest — skipping publish of v{version}");
            exitCode = 0;
            return true;
        }

        exitCode = 0;
        return false;
    }

    private static string Sha256Of(string path)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private static string? ReadStamp(string directory)
    {
        try
        {
            var path = Path.Combine(directory, ".release-stamp");
            if (!File.Exists(path))
            {
                return null;
            }

            var text = File.ReadAllText(path).Trim();
            var space = text.IndexOf(' ');
            return space < 0 ? text : text[..space];
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The installed unit's text (`systemctl cat <unit>.service`), or null when systemd/the unit is
    /// unavailable — a read-only probe used for the downloads-dir and ownership resolution.</summary>
    internal string? ReadUnitText()
    {
        try
        {
            var cat = Process.Run("systemctl", ["cat", UnitName + ".service"]);
            return cat.ExitCode == 0 ? cat.StandardOutput : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Resolves the downloads dir the installed unit actually serves: <c>Environment=…IDNET_DL_DIR=…</c> first,
    /// then the <c>--dl-dir</c> argument in <c>ExecStart</c>, then the sibling of its <c>--data</c>. Null when the unit
    /// has none of those (a hand-written unit, or no unit at all) — the caller then falls back to the historical
    /// sibling-of-<c>./data</c> default.</summary>
    internal static string? DownloadsDirFromUnit(string? unitText)
    {
        if (string.IsNullOrWhiteSpace(unitText))
        {
            return null;
        }

        var configured = UnitEnvironmentValue(unitText, "IDNET_DL_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var dlDir = UnitArgument(unitText, "--dl-dir");
        if (!string.IsNullOrWhiteSpace(dlDir))
        {
            return dlDir;
        }

        var dataDir = UnitArgument(unitText, "--data");
        return string.IsNullOrWhiteSpace(dataDir) ? null : SiblingDownloadsDir(dataDir);
    }

    /// <summary>The value of <c>IDNET_DL_DIR</c> on any <c>Environment=</c> line (systemd allows several assignments
    /// per line; quoting is unwrapped), or null.</summary>
    internal static string? UnitEnvironmentValue(string unitText, string key)
    {
        foreach (var raw in unitText.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("Environment=", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var assignment in Tokenize(line["Environment=".Length..]))
            {
                if (assignment.StartsWith(key + "=", StringComparison.Ordinal))
                {
                    return assignment[(key.Length + 1)..];
                }
            }
        }

        return null;
    }

    /// <summary>The value after a flag in <c>ExecStart=</c> (<c>--flag value</c> or <c>--flag=value</c>), or null.</summary>
    internal static string? UnitArgument(string unitText, string flag)
    {
        foreach (var raw in unitText.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("ExecStart=", StringComparison.Ordinal))
            {
                continue;
            }

            var tokens = Tokenize(line["ExecStart=".Length..]);
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i] == flag)
                {
                    return i + 1 < tokens.Count ? tokens[i + 1] : null;
                }

                if (tokens[i].StartsWith(flag + "=", StringComparison.Ordinal))
                {
                    return tokens[i][(flag.Length + 1)..];
                }
            }
        }

        return null;
    }

    /// <summary>The unit's <c>User=</c> (null when absent).</summary>
    internal static string? UnitUser(string? unitText)
    {
        if (unitText is null)
        {
            return null;
        }

        foreach (var raw in unitText.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("User=", StringComparison.Ordinal) && line.Length > 5)
            {
                return line[5..].Trim();
            }
        }

        return null;
    }

    /// <summary>The historical default: <c>&lt;parent of the data dir&gt;/idnet-downloads</c> (data defaults to ./data).</summary>
    internal static string SiblingDownloadsDir(string? dataDir) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dataDir ?? "./data")) ?? ".", "idnet-downloads");

    /// <summary>Minimal systemd-style tokenizer: whitespace splits, double quotes group (no escape processing — unit
    /// values the installers write are simple paths).</summary>
    private static IReadOnlyList<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in text)
        {
            if (c == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (!quoted && char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private void RestoreOwnership(string downloadsDir, string? unitText, TextWriter stdout)
    {
        if (!(IsRootProbe?.Invoke() ?? Environment.IsPrivilegedProcess))
        {
            return;
        }

        var user = UnitUser(unitText) ?? "idnet";

        try
        {
            var chown = Process.Run("chown", ["-R", user, downloadsDir]);
            if (chown.ExitCode != 0)
            {
                stdout.WriteLine($"note: could not restore ownership of {downloadsDir} to {user} ({chown.StandardError.Trim()})");
            }
        }
        catch (Exception ex)
        {
            stdout.WriteLine($"note: could not restore ownership of {downloadsDir} to {user} ({ex.Message})");
        }
    }
}
