using System.IO;
using IdNet.Core.Install;
using IdNet.Core.Updates;
using IdNet.Server.Install;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary><c>idnet-server publish-release</c> (spec #215): the real <see cref="Web.ReleasePublisher"/> semantics behind a
/// directory — canonical names only, per-platform retention, merged newest-first manifest, the nothing-changed exit 0,
/// stale/duplicate refusals, the .release-stamp fallback and the ownership restore (a recording runner, no systemctl).</summary>
public class ReleasePublishCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-publish-").FullName;

    private const string Stamp = "2026.11.15.160000";
    private const string OlderStamp = "2026.11.14.120000";

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<(string File, string[] Args)> Calls { get; } = [];

        public Func<string, IReadOnlyList<string>, ProcessResult?>? Respond { get; set; }

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
        {
            Calls.Add((fileName, [.. args]));
            return Respond?.Invoke(fileName, args) ?? new ProcessResult(0, "", "");
        }
    }

    private string ReleaseDir(string name = "release")
    {
        var p = Path.Combine(_dir, name);
        Directory.CreateDirectory(p);
        return p;
    }

    private string DownloadsDir() => Path.Combine(_dir, "dl");

    private string DataDir() => Path.Combine(_dir, "data"); // spec #210: the CLI key rides the data dir — tests must point it at the temp root, not ./data

    private static void WriteArtifact(string dir, string name, string content) => File.WriteAllText(Path.Combine(dir, name), content);

    private static ReleasePublishCommand Command(RecordingRunner? runner = null, bool root = false) => new()
    {
        IsRootProbe = () => root,
        Runner = runner ?? new RecordingRunner(),
    };

    private static async Task<(int Code, string Out, string Err)> Publish(ReleasePublishCommand command, PublishReleaseOptions options)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await command.PublishAsync(options, stdout, stderr);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task Publishes_canonical_artifacts_and_merges_the_manifest()
    {
        var release = ReleaseDir();
        WriteArtifact(release, "idnet-client-linux-x64", "linux-bytes");
        WriteArtifact(release, "idnet-client-win.exe", "win-bytes");
        WriteArtifact(release, "notes.txt", "ignored");

        var (code, stdout, stderr) = await Publish(Command(), new PublishReleaseOptions { DataDir = DataDir(), Directory = release, DownloadsDir = DownloadsDir(), Version = Stamp });

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.Contains("published v2026.11.15.160000", stdout, StringComparison.Ordinal);
        Assert.Equal("linux-bytes", File.ReadAllText(Path.Combine(DownloadsDir(), Stamp, "idnet-client-linux-x64")));
        Assert.False(File.Exists(Path.Combine(DownloadsDir(), Stamp, "notes.txt")));

        var manifest = DownloadsManifest.Parse(File.ReadAllText(Path.Combine(DownloadsDir(), "manifest.json")));
        Assert.Equal(Stamp, manifest.Latest);
        var entry = Assert.Single(manifest.Versions);
        Assert.Equal(Stamp, entry.Version);
        Assert.Equal(["linux-x64", "win-x64"], entry.Artifacts.Select(a => a.Platform).OrderBy(p => p, StringComparer.Ordinal));
    }

    [Fact]
    public async Task First_publish_mints_the_signing_key_0600_in_the_data_dir_and_signs_the_manifest()
    {
        var release = ReleaseDir();
        WriteArtifact(release, "idnet-client-linux-x64", "linux-bytes");

        Assert.False(Directory.Exists(DataDir())); // a fresh data dir — no key exists yet

        Assert.Equal(0, (await Publish(Command(), new PublishReleaseOptions { DataDir = DataDir(), Directory = release, DownloadsDir = DownloadsDir(), Version = Stamp })).Code);

        var keyPath = Path.Combine(DataDir(), UpdateSigningKeyStore.FileName);
        var store = UpdateSigningKeyStore.LoadOrMint(keyPath, out var minted); // the CLI minted it during the publish; this only loads the pair back
        Assert.False(minted);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath)); // 0600 — the secret is born tight
        }

        var manifest = DownloadsManifest.Parse(File.ReadAllText(Path.Combine(DownloadsDir(), "manifest.json")));
        Assert.NotNull(manifest.Signature);
        Assert.True(UpdateSigning.TryVerify(manifest, store.PublicHex)); // the CLI-signed manifest verifies against the deployment key
    }

    [Fact]
    public async Task Identical_bytes_print_nothing_changed_and_exit_0()
    {
        var release = ReleaseDir();
        WriteArtifact(release, "idnet-client-linux-x64", "same-bytes");
        var options = new PublishReleaseOptions { DataDir = DataDir(), Directory = release, DownloadsDir = DownloadsDir(), Version = Stamp };

        Assert.Equal(0, (await Publish(Command(), options)).Code);
        var second = await Publish(Command(), options);

        Assert.Equal(0, second.Code);
        Assert.Contains("nothing changed", second.Out, StringComparison.Ordinal);
        var manifest = DownloadsManifest.Parse(File.ReadAllText(Path.Combine(DownloadsDir(), "manifest.json")));
        Assert.Single(manifest.Versions);
    }

    [Fact]
    public async Task Duplicate_and_stale_versions_are_refused()
    {
        var release = ReleaseDir();
        WriteArtifact(release, "idnet-client-linux-x64", "first-bytes");
        var downloads = DownloadsDir();
        Assert.Equal(0, (await Publish(Command(), new PublishReleaseOptions { DataDir = DataDir(), Directory = release, DownloadsDir = downloads, Version = Stamp })).Code);

        WriteArtifact(release, "idnet-client-linux-x64", "changed-bytes");
        var duplicate = await Publish(Command(), new PublishReleaseOptions { DataDir = DataDir(), Directory = release, DownloadsDir = downloads, Version = Stamp });
        Assert.Equal(1, duplicate.Code);
        Assert.Contains("already published", duplicate.Err, StringComparison.Ordinal);

        var staleDir = ReleaseDir("stale");
        WriteArtifact(staleDir, "idnet-client-linux-x64", "stale-bytes");
        var stale = await Publish(Command(), new PublishReleaseOptions { DataDir = DataDir(), Directory = staleDir, DownloadsDir = downloads, Version = OlderStamp });
        Assert.Equal(1, stale.Code);
        Assert.Contains("older than the newest published", stale.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Version_comes_from_the_release_stamp_file_and_a_missing_one_is_a_usage_error()
    {
        var release = ReleaseDir();
        WriteArtifact(release, "idnet-client-linux-x64", "bytes");
        File.WriteAllText(Path.Combine(release, ".release-stamp"), Stamp + " linux-x64\n");

        var code = (await Publish(Command(), new PublishReleaseOptions { DataDir = DataDir(), Directory = release, DownloadsDir = DownloadsDir() })).Code;
        Assert.Equal(0, code);
        Assert.True(File.Exists(Path.Combine(DownloadsDir(), Stamp, "idnet-client-linux-x64")));

        var unstamped = ReleaseDir("unstamped");
        WriteArtifact(unstamped, "idnet-client-linux-x64", "bytes");
        var missing = await Publish(Command(), new PublishReleaseOptions { DataDir = DataDir(), Directory = unstamped, DownloadsDir = DownloadsDir() });
        Assert.Equal(2, missing.Code);
        Assert.Contains("no release stamp", missing.Err, StringComparison.Ordinal);

        var empty = ReleaseDir("empty");
        var noArtifacts = await Publish(Command(), new PublishReleaseOptions { DataDir = DataDir(), Directory = empty, DownloadsDir = DownloadsDir(), Version = Stamp });
        Assert.Equal(2, noArtifacts.Code);
        Assert.Contains("no publishable artifacts", noArtifacts.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dry_run_lists_the_artifacts_without_touching_the_downloads_dir()
    {
        var release = ReleaseDir();
        WriteArtifact(release, "idnet-client-mac", "mac-bytes");

        var (code, stdout, _) = await Publish(Command(), new PublishReleaseOptions { DataDir = DataDir(), Directory = release, DownloadsDir = DownloadsDir(), Version = Stamp, DryRun = true });

        Assert.Equal(0, code);
        Assert.Contains("idnet-client-mac", stdout, StringComparison.Ordinal);
        Assert.False(Directory.Exists(DownloadsDir()));
    }

    [Fact]
    public async Task Publishing_while_a_holder_watches_the_dir_reloads_the_catalog_without_a_restart()
    {
        var release = ReleaseDir();
        WriteArtifact(release, "idnet-client-linux-x64", "bytes");
        var downloads = DownloadsDir();
        Directory.CreateDirectory(downloads);
        using var state = new DownloadsState(downloads);
        Assert.True(state.Current.IsEmpty);

        var code = (await Publish(Command(), new PublishReleaseOptions { DataDir = DataDir(), Directory = release, DownloadsDir = downloads, Version = Stamp })).Code;
        Assert.Equal(0, code);

        // The running server's DownloadsState watches the dir top-level: the publish must become visible (and be
        // announced) with no restart. The watcher debounces ~500 ms.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (state.Current.Versions.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        Assert.Equal(Stamp, state.Current.Latest?.Version);
        Assert.Single(state.Current.Versions);
    }

    [Fact]
    public async Task Ownership_is_restored_to_the_units_user()
    {
        var release = ReleaseDir();
        WriteArtifact(release, "idnet-client-linux-x64", "bytes");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => file == "systemctl" && args.Count > 1 && args[0] == "cat"
                ? new ProcessResult(0, "[Service]\nUser=idnet\n", "")
                : new ProcessResult(0, "", ""),
        };

        var code = (await Publish(Command(runner, root: true), new PublishReleaseOptions { DataDir = DataDir(), Directory = release, DownloadsDir = DownloadsDir(), Version = Stamp })).Code;

        Assert.Equal(0, code);
        var chowns = runner.Calls.Where(c => c.File == "chown").ToList();
        Assert.Equal(2, chowns.Count); // #210: the release bytes AND the private key both belong to the service account — a root-owned 0600 key is a server that cannot sign
        Assert.Equal(["-R", "idnet", DownloadsDir()], chowns[0].Args);
        Assert.Equal(["-R", "idnet", Path.Combine(DataDir(), "update-sign-key.json")], chowns[1].Args);
    }

    [Fact]
    public async Task Downloads_dir_comes_from_the_installed_unit_when_the_flag_is_absent()
    {
        var release = ReleaseDir();
        WriteArtifact(release, "idnet-client-linux-x64", "linux-bytes");
        var served = Path.Combine(_dir, "served-dl");
        var stale = Path.Combine(_dir, "staging-dl");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => file == "systemctl" && args.Count > 1 && args[0] == "cat"
                ? new ProcessResult(0,
                    $"[Service]\nUser=idnet\nEnvironment=IDNET_DATA_DIR=/var/lib/idnet IDNET_DL_DIR={served}\n" +
                    $"ExecStart=/usr/local/bin/idnet-server --data /var/lib/idnet --dl --dl-dir {stale}\n", "")
                : new ProcessResult(0, "", ""),
        };

        var (code, stdout, stderr) = await Publish(Command(runner), new PublishReleaseOptions { Directory = release, Version = Stamp });

        Assert.Equal(0, code);
        Assert.True(File.Exists(Path.Combine(served, "manifest.json")), stdout + stderr);
        Assert.False(Directory.Exists(stale));
        Assert.Contains(served, stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecStart_dl_dir_is_used_when_the_unit_environment_has_none()
    {
        var release = ReleaseDir();
        WriteArtifact(release, "idnet-client-win.exe", "win-bytes");
        var served = Path.Combine(_dir, "exec-dl");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => file == "systemctl" && args.Count > 1 && args[0] == "cat"
                ? new ProcessResult(0, $"[Service]\nExecStart=/usr/local/bin/idnet-server --dl-dir \"{served}\" --data /var/lib/idnet\n", "")
                : new ProcessResult(0, "", ""),
        };

        var (code, _, stderr) = await Publish(Command(runner), new PublishReleaseOptions { Directory = release, Version = Stamp });

        Assert.Equal(0, code);
        Assert.True(File.Exists(Path.Combine(served, "manifest.json")), stderr);
    }

    [Fact]
    public async Task The_explicit_dl_dir_flag_wins_over_the_unit()
    {
        var release = ReleaseDir();
        WriteArtifact(release, "idnet-client-linux-x64", "linux-bytes");
        var served = Path.Combine(_dir, "served-dl");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => file == "systemctl" && args.Count > 1 && args[0] == "cat"
                ? new ProcessResult(0, $"[Service]\nEnvironment=IDNET_DL_DIR={served}\n", "")
                : new ProcessResult(0, "", ""),
        };

        var (code, _, _) = await Publish(Command(runner), new PublishReleaseOptions { Directory = release, DownloadsDir = DownloadsDir(), Version = Stamp });

        Assert.Equal(0, code);
        Assert.True(File.Exists(Path.Combine(DownloadsDir(), "manifest.json")));
        Assert.False(Directory.Exists(served));
    }

    [Fact]
    public void Unit_parsers_read_the_environment_and_the_exec_flags()
    {
        const string unit = "[Service]\nUser=idnet\nEnvironment=IDNET_DATA_DIR=/var/lib/idnet\n" +
                            "Environment=\"IDNET_DL_DIR=/srv/my dl\" IDNET_WEB_TRUST_PROXY=10.0.0.0/8\n" +
                            "ExecStart=/usr/local/bin/idnet-server --data /var/lib/idnet --web-port 8787 --dl-dir \"/srv/dl two\"\n";

        Assert.Equal("/srv/my dl", ReleasePublishCommand.UnitEnvironmentValue(unit, "IDNET_DL_DIR"));
        Assert.Equal("/srv/dl two", ReleasePublishCommand.UnitArgument(unit, "--dl-dir"));
        Assert.Equal("/var/lib/idnet", ReleasePublishCommand.UnitArgument(unit, "--data"));
        Assert.Equal("idnet", ReleasePublishCommand.UnitUser(unit));
        Assert.Null(ReleasePublishCommand.UnitArgument(unit, "--watch"));

        Assert.Equal("/srv/my dl", ReleasePublishCommand.DownloadsDirFromUnit(unit));
        Assert.Equal("/srv/idnet-downloads", ReleasePublishCommand.DownloadsDirFromUnit("[Service]\nExecStart=/x --data /srv/data\n"));
        Assert.Null(ReleasePublishCommand.DownloadsDirFromUnit("[Service]\nExecStart=/x --dl\n"));
        Assert.Null(ReleasePublishCommand.DownloadsDirFromUnit(null));
    }

    [Fact]
    public void Parser_maps_flags_and_requires_a_directory()
    {
        var (options, error) = ReleasePublishCommand.Parse(
            ["publish-release", "/srv/release", "--dl-dir", "/srv/dl", "--version", Stamp, "--data", "/srv/data", "--dry-run"]);

        Assert.Null(error);
        Assert.Equal("/srv/release", options!.Directory);
        Assert.Equal("/srv/dl", options.DownloadsDir);
        Assert.Equal(Stamp, options.Version);
        Assert.Equal("/srv/data", options.DataDir);
        Assert.True(options.DryRun);

        var (_, missing) = ReleasePublishCommand.Parse(["publish-release"]);
        Assert.Contains("usage:", missing!, StringComparison.Ordinal);
    }
}
