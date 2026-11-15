using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text;
using IdNet.Core.Install;
using IdNet.Server.Install;
using Xunit;

namespace IdNet.Tests;

/// <summary><c>idnet-server restore</c> (spec #215), the product replacement for the retired deploy script's restore step: a real tar
/// archive and real <c>cp</c> safety copy against temp dirs, a recording runner for systemctl/chown/id, the unit-absence
/// and non-root refusals, the corrupt-archive probe and the dry run. The archive contents are never printed.</summary>
public class RestoreCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-restore-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private sealed class HybridRunner : IProcessRunner
    {
        public List<(string File, string[] Args)> Calls { get; } = [];

        public bool FailChown { get; set; }

        public bool FailIsActive { get; set; }

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
        {
            Calls.Add((fileName, [.. args]));

            // tar/cp are real: the archive and the safety copy must actually exist for the assertions.
            if (fileName is "tar" or "cp")
            {
                return new ProcessRunner().Run(fileName, args);
            }

            if (fileName == "systemctl" && args.Count > 1 && args[0] == "cat")
            {
                return new ProcessResult(0, "[Service]\nUser=idnet\nGroup=idnet\n", "");
            }

            if (fileName == "id" && args.Count > 0 && args[0] == "-gn")
            {
                return new ProcessResult(0, "idnet\n", "");
            }

            if (fileName == "chown" && FailChown)
            {
                return new ProcessResult(1, "", "chown: Operation not permitted");
            }

            if (fileName == "systemctl" && args.Count > 0 && args[0] == "is-active" && FailIsActive)
            {
                return new ProcessResult(1, "inactive", "");
            }

            return new ProcessResult(0, "", "");
        }

        public IReadOnlyList<string[]> Systemctl() =>
            Calls.Where(c => c.File == "systemctl").Select(c => c.Args).ToList();
    }

    private string UnitDirectory()
    {
        var path = Path.Combine(_dir, "units");
        Directory.CreateDirectory(path);
        return path;
    }

    private string DataDir()
    {
        var path = Path.Combine(_dir, "data");
        Directory.CreateDirectory(path);
        return path;
    }

    private string Archive(string name = "backup.tar.gz")
    {
        var content = Path.Combine(_dir, "content");
        Directory.CreateDirectory(content);
        File.WriteAllText(Path.Combine(content, "restored.txt"), "new-server-state");
        File.WriteAllText(Path.Combine(content, "server-key.json"), "restored-key");
        var archive = Path.Combine(_dir, name);
        var result = new ProcessRunner().Run("tar", ["-czf", archive, "-C", content, "."]);
        Assert.Equal(0, result.ExitCode);
        return archive;
    }

    /// <summary>A gzip tar with a `../evil.txt` member — the traversal case the root extraction must refuse.</summary>
    private string UnsafeArchive()
    {
        var path = Path.Combine(_dir, "unsafe.tar.gz");
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var writer = new TarWriter(gzip, TarEntryFormat.Pax);
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../evil.txt")
        {
            DataStream = new MemoryStream(Encoding.UTF8.GetBytes("pwned")),
        });
        return path;
    }

    private RestoreCommand Command(HybridRunner runner) => new()
    {
        UnitDirectory = UnitDirectory(),
        IsRootProbe = () => true,
        Runner = runner,
        Clock = () => new DateTime(2026, 11, 15, 16, 30, 0),
        WaitPause = () => Task.CompletedTask,
    };

    private static (int Code, string Out, string Err) Run(RestoreCommand command, RestoreOptions options)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = command.RestoreAsync(options, stdout, stderr).GetAwaiter().GetResult();
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public void Restores_the_archive_and_keeps_a_safety_copy()
    {
        var data = DataDir();
        File.WriteAllText(Path.Combine(data, "old.txt"), "old-state");
        File.WriteAllText(Path.Combine(UnitDirectory(), "idnet-server.service"), "[Service]\nUser=idnet\n");
        var runner = new HybridRunner();
        var archive = Archive();
        var command = Command(runner);

        var (code, stdout, stderr) = Run(command, new RestoreOptions { Archive = archive, DataDir = data });

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.Equal("new-server-state", File.ReadAllText(Path.Combine(data, "restored.txt")));
        Assert.Contains("kept as:", stdout, StringComparison.Ordinal);

        var safety = Path.Combine(_dir, "data.pre-restore-2026.11.15-163000");
        Assert.True(Directory.Exists(safety));
        Assert.Equal("old-state", File.ReadAllText(Path.Combine(safety, "old.txt")));

        var verbs = runner.Systemctl().Select(c => c[0]).ToList();
        Assert.Equal(["stop", "cat", "start", "is-active"], verbs);
        Assert.Contains(runner.Calls, c => c.File == "chown" && c.Args.Contains("idnet:idnet"));
        Assert.Contains(runner.Calls, c => c.File == "tar" && c.Args[0] == "-xzf");
        Assert.DoesNotContain("restored-key", stdout, StringComparison.Ordinal); // the credential dump is never echoed
    }

    [Fact]
    public void Non_root_refuses_and_touches_nothing()
    {
        var runner = new HybridRunner();
        var command = Command(runner);
        command.IsRootProbe = () => false;

        var (code, _, stderr) = Run(command, new RestoreOptions { Archive = Archive(), DataDir = DataDir() });

        Assert.Equal(1, code);
        Assert.Contains("root", stderr, StringComparison.Ordinal);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void A_missing_unit_refuses_unless_data_is_explicit()
    {
        var runner = new HybridRunner();
        var command = Command(runner);
        var archive = Archive();
        var data = DataDir();

        var refused = Run(command, new RestoreOptions { Archive = archive, DataDir = data });
        Assert.Equal(1, refused.Code);
        Assert.Contains("no idnet-server.service", refused.Err, StringComparison.Ordinal);
        Assert.Empty(runner.Calls);

        var manual = Run(command, new RestoreOptions { Archive = archive, DataDir = data, DataDirExplicit = true });
        Assert.Equal(0, manual.Code);
        Assert.DoesNotContain(runner.Systemctl(), c => c[0] is "stop" or "start");
    }

    [Fact]
    public void A_corrupt_archive_fails_the_probe_before_any_service_call()
    {
        var runner = new HybridRunner();
        var command = Command(runner);
        var bogus = Path.Combine(_dir, "not-an-archive.tar.gz");
        File.WriteAllText(bogus, "this is not a tarball");

        var (code, _, stderr) = Run(command, new RestoreOptions { Archive = bogus, DataDir = DataDir(), DataDirExplicit = true });

        Assert.Equal(1, code);
        Assert.Contains("not a readable tar.gz", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Systemctl(), c => c[0] is "stop" or "start");
    }

    [Fact]
    public void Dry_run_prints_the_steps_and_changes_nothing()
    {
        var runner = new HybridRunner();
        var command = Command(runner);
        File.WriteAllText(Path.Combine(UnitDirectory(), "idnet-server.service"), "[Service]\nUser=idnet\n");
        var data = DataDir();

        var (code, stdout, _) = Run(command, new RestoreOptions { Archive = Archive(), DataDir = data, DryRun = true });

        Assert.Equal(0, code);
        Assert.Contains("systemctl stop", stdout, StringComparison.Ordinal);
        Assert.Contains("safety copy", stdout, StringComparison.Ordinal);
        Assert.All(runner.Calls, c => Assert.Equal("tar", c.File)); // only the read-only archive probe ran
        Assert.Empty(Directory.GetFiles(data));
    }

    [Fact]
    public void An_archive_member_that_would_escape_the_data_dir_is_refused()
    {
        var runner = new HybridRunner();
        var command = Command(runner);
        File.WriteAllText(Path.Combine(UnitDirectory(), "idnet-server.service"), "[Service]\nUser=idnet\n");
        var archive = UnsafeArchive();

        var (code, _, stderr) = Run(command, new RestoreOptions { Archive = archive, DataDir = DataDir() });

        Assert.Equal(1, code);
        Assert.Contains("would escape", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Systemctl(), c => c[0] is "stop" or "start");
        Assert.DoesNotContain(runner.Calls, c => c.File == "tar" && c.Args[0] == "-xzf");
    }

    [Theory]
    [InlineData("ok/file", true)]
    [InlineData("./ok/file", true)]
    [InlineData("2026/state.json", true)]
    [InlineData("../evil", false)]
    [InlineData("a/../evil", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("a\\..\\evil", false)]
    public void Archive_member_safety_pins_the_traversal_rule(string member, bool expected)
    {
        Assert.Equal(expected, RestoreCommand.IsSafeArchiveMember(member));
    }

    [Fact]
    public void A_failed_chown_is_reported_as_a_note_not_silently_swallowed()
    {
        var runner = new HybridRunner { FailChown = true };
        var command = Command(runner);
        File.WriteAllText(Path.Combine(UnitDirectory(), "idnet-server.service"), "[Service]\nUser=idnet\n");

        var (code, stdout, _) = Run(command, new RestoreOptions { Archive = Archive(), DataDir = DataDir() });

        Assert.Equal(0, code); // the restore itself succeeded
        Assert.Contains("could not chown", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void Wait_active_really_polls_the_service_state()
    {
        var runner = new HybridRunner { FailIsActive = true };
        var command = Command(runner);
        File.WriteAllText(Path.Combine(UnitDirectory(), "idnet-server.service"), "[Service]\nUser=idnet\n");

        var (code, _, _) = Run(command, new RestoreOptions { Archive = Archive(), DataDir = DataDir() });

        Assert.Equal(0, code);
        Assert.Equal(10, runner.Systemctl().Count(c => c[0] == "is-active"));
    }

    [Fact]
    public void Parser_maps_flags_and_requires_an_archive()
    {
        var (options, error) = RestoreCommand.Parse(["restore", "/srv/backup.tar.gz", "--data", "/srv/data", "--unit", "custom", "--dry-run"]);

        Assert.Null(error);
        Assert.Equal("/srv/backup.tar.gz", options!.Archive);
        Assert.Equal("/srv/data", options.DataDir);
        Assert.True(options.DataDirExplicit);
        Assert.Equal("custom", options.UnitName);
        Assert.True(options.DryRun);

        var (_, missing) = RestoreCommand.Parse(["restore"]);
        Assert.Contains("usage:", missing!, StringComparison.Ordinal);

        var (_, unknown) = RestoreCommand.Parse(["restore", "x.tar.gz", "--bogus"]);
        Assert.Contains("unknown option", unknown!, StringComparison.Ordinal);
    }
}
