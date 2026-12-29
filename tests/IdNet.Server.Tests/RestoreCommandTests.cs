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

        /// <summary>#444: the <c>systemctl show</c> samples the health check reads, in order. Empty = the stable healthy
        /// default below (every sample identical → the unit never looks restarted). A test scripts a sequence (a changed
        /// <c>MainPID</c> or a climbed <c>NRestarts</c>) to drive a crash-loop failure; the last sample repeats once the
        /// list is exhausted.</summary>
        public List<string> ShowSamples { get; set; } = [];

        private int _showIndex;

        private const string HealthyShow = "ActiveState=active\nSubState=running\nMainPID=4242\nNRestarts=0\n";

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

            if (fileName == "systemctl" && args.Count > 0 && args[0] == "show")
            {
                var output = ShowSamples.Count == 0
                    ? HealthyShow
                    : ShowSamples[Math.Min(_showIndex++, ShowSamples.Count - 1)];
                return new ProcessResult(0, output, "");
            }

            if (fileName == "id" && args.Count > 0 && args[0] == "-gn")
            {
                return new ProcessResult(0, "idnet\n", "");
            }

            if (fileName == "chown" && FailChown)
            {
                return new ProcessResult(1, "", "chown: Operation not permitted");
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
        SettleWait = () => Task.CompletedTask,
    };

    private static (int Code, string Out, string Err) Run(RestoreCommand command, RestoreOptions options)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = command.RestoreAsync(options, stdout, stderr).GetAwaiter().GetResult();
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
        Assert.Equal(["stop", "cat", "start", "is-active", "show", "show"], verbs);
        Assert.Contains(runner.Calls, c => c.File == "chown" && c.Args.Contains("idnet:idnet"));
        Assert.Contains(runner.Calls, c => c.File == "tar" && c.Args[0] == "-xzf"
            && c.Args.Contains("--no-same-owner") && c.Args.Contains("--no-same-permissions")); // #277: the archive never imposes owner or mode on the host
        Assert.DoesNotContain("restored-key", stdout, StringComparison.Ordinal); // the credential dump is never echoed
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Theory(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_failed_chown_is_reported_as_a_note_not_silently_swallowed()
    {
        var runner = new HybridRunner { FailChown = true };
        var command = Command(runner);
        File.WriteAllText(Path.Combine(UnitDirectory(), "idnet-server.service"), "[Service]\nUser=idnet\n");

        var (code, stdout, _) = Run(command, new RestoreOptions { Archive = Archive(), DataDir = DataDir() });

        Assert.Equal(0, code); // the restore itself succeeded
        Assert.Contains("could not chown", stdout, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_service_that_does_not_stay_running_fails_the_restore()
    {
        // #444: the data landed, but the unit crash-loops within the settle window — the second systemctl show sample
        // shows a new MainPID and a climbed NRestarts. The restore fails (exit 1) and stderr names the safety copy and
        // the journalctl hint, instead of reporting success while the service is down.
        var runner = new HybridRunner
        {
            ShowSamples =
            [
                "ActiveState=active\nSubState=running\nMainPID=4242\nNRestarts=0\n",            // first sample: up, no restarts
                "ActiveState=activating\nSubState=auto-restart\nMainPID=4343\nNRestarts=1\n",  // after the settle window: crash-loop
            ],
        };
        var command = Command(runner);
        File.WriteAllText(Path.Combine(UnitDirectory(), "idnet-server.service"), "[Service]\nUser=idnet\n");
        var data = DataDir();

        var (code, stdout, stderr) = Run(command, new RestoreOptions { Archive = Archive(), DataDir = data });

        Assert.Equal(1, code);
        Assert.DoesNotContain("restored", stdout, StringComparison.Ordinal); // no success line
        Assert.Contains("journalctl -u idnet-server.service", stderr, StringComparison.Ordinal);
        Assert.Contains("data.pre-restore-2026.11.15-163000", stderr, StringComparison.Ordinal); // the safety copy is named
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    // ---- #277: a restore never leaves a secret world-readable and never runs tar as owner/permission-preserving ----

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Restore_Ends_The_Secrets_0600_And_The_Data_Dir_0700_Even_From_Old_0644_Archives()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // modes do not exist there
        }

        var data = DataDir();
        File.WriteAllText(Path.Combine(UnitDirectory(), "idnet-server.service"), "[Service]\nUser=idnet\n");
        var archive = Archive(); // the fixture archive: real tar of a 0644 server-key.json — the pre-#277 header shape
        var runner = new HybridRunner();

        var (code, _, stderr) = Run(Command(runner), new RestoreOptions { Archive = archive, DataDir = data });

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        var key = Path.Combine(data, "server-key.json");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(key)); // header said 0644 — restore wins
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(data)); // 0700 territory
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Fresh_Data_Dir_Born_By_The_Restore_Is_0700()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var fresh = Path.Combine(_dir, "fresh-data"); // umask would have made this 0755 — the AC's fresh --data case
        var runner = new HybridRunner();

        var (code, _, _) = Run(Command(runner), new RestoreOptions { Archive = Archive(), DataDir = fresh, DataDirExplicit = true });

        Assert.Equal(0, code);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(fresh));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(fresh, "server-key.json")));
    }

    // ---- #277: member-type preflight — name-safe but type-hostile members never reach the root extraction ---------

    /// <summary>Plants one member of the given type through System.Formats.Tar (the foreign-archive shape) —
    /// symlink/hardlink with a chosen link target. Device nodes need privileges (mknod) — their type letters
    /// (<c>c</c>/<c>b</c>/<c>p</c>) are pinned at the listing-parser level instead.</summary>
    private string PlantedArchive(System.Formats.Tar.TarEntryType type, string name, string linkTarget)
    {
        var path = Path.Combine(_dir, $"planted-{type}-{Guid.NewGuid():N}.tar.gz");
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var writer = new TarWriter(gzip, TarEntryFormat.Pax);
        if (type == System.Formats.Tar.TarEntryType.HardLink)
        {
            var seed = new PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "seed.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("seed")),
            };
            writer.WriteEntry(seed); // a hardlink names another member — keep the archive consistent
        }

        var entry = new PaxTarEntry(type, name) { LinkName = linkTarget, Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite };
        writer.WriteEntry(entry);
        return path;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_symlink_member_with_a_relative_escaping_target_is_refused_before_extraction()
    {
        var runner = new HybridRunner();
        var command = Command(runner);
        File.WriteAllText(Path.Combine(UnitDirectory(), "idnet-server.service"), "[Service]\nUser=idnet\n");
        var data = DataDir();
        var archive = PlantedArchive(System.Formats.Tar.TarEntryType.SymbolicLink, "web-token", "../../etc/passwd"); // the NAME is safe — the link is the weapon

        var (code, _, stderr) = Run(command, new RestoreOptions { Archive = archive, DataDir = data });

        Assert.Equal(1, code);
        Assert.Contains("refusing to restore", stderr, StringComparison.Ordinal);
        Assert.Contains("web-token", stderr, StringComparison.Ordinal); // the refusal names the member
        Assert.Empty(Directory.GetFileSystemEntries(data)); // nothing was extracted
        Assert.DoesNotContain(runner.Calls, c => c.File == "tar" && c.Args[0] == "-xzf");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_symlink_to_an_absolute_target_is_refused()
    {
        var runner = new HybridRunner();
        var command = Command(runner);
        File.WriteAllText(Path.Combine(UnitDirectory(), "idnet-server.service"), "[Service]\nUser=idnet\n");

        var (code, _, stderr) = Run(command, new RestoreOptions { Archive = PlantedArchive(System.Formats.Tar.TarEntryType.SymbolicLink, "link", "/etc/passwd"), DataDir = DataDir() });

        Assert.Equal(1, code);
        Assert.Contains("refusing to restore", stderr, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_hardlink_member_is_refused()
    {
        var runner = new HybridRunner();
        var command = Command(runner);
        File.WriteAllText(Path.Combine(UnitDirectory(), "idnet-server.service"), "[Service]\nUser=idnet\n");

        var (code, _, stderr) = Run(command, new RestoreOptions { Archive = PlantedArchive(System.Formats.Tar.TarEntryType.HardLink, "twice", "seed.txt"), DataDir = DataDir() });

        Assert.Equal(1, code);
        Assert.Contains("refusing to restore", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Calls, c => c.File == "tar" && c.Args[0] == "-xzf");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Dry_run_reports_a_type_hostile_archive_instead_of_previewing_it()
    {
        var runner = new HybridRunner();
        var command = Command(runner);
        File.WriteAllText(Path.Combine(UnitDirectory(), "idnet-server.service"), "[Service]\nUser=idnet\n");
        var archive = PlantedArchive(System.Formats.Tar.TarEntryType.SymbolicLink, "web-token", "/etc/shadow");

        var (code, stdout, stderr) = Run(command, new RestoreOptions { Archive = archive, DataDir = DataDir(), DryRun = true });

        Assert.Equal(1, code); // the gate sits before the dry-run branch (#277)
        Assert.Contains("refusing to restore", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("systemctl stop", stdout, StringComparison.Ordinal);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)] // the listing-parser level: real GNU tar -tvzf shapes for every type letter
    [InlineData("-rw-r--r-- root/root 12 2026-01-01 00:00 ./server-key.json", true)]
    [InlineData("drwxr-xr-x root/root 0 2026-01-01 00:00 ./", true)]
    [InlineData("-rw-rw-r-- idc/idc 2 2026-11-20 03:55 ./a -> b", true)] // a plain file whose NAME carries the arrow shape
    [InlineData("lrwxrwxrwx root/root 0 2026-01-01 00:00 ./web-token -> ../../etc/passwd", false)]
    [InlineData("lrwxrwxrwx root/root 0 2026-01-01 00:00 ./web-token -> networks.json", false)] // even an in-tree link: symlinks never extract as root
    [InlineData("hrw-r--r-- root/root 0 2026-01-01 00:00 ./a link to ./b", false)]
    [InlineData("crw-rw-rw- root/root 1,3 2026-01-01 00:00 ./mem", false)]
    [InlineData("brw-rw---- root/root 8,0 2026-01-01 00:00 ./disk", false)]
    [InlineData("prw-r--r-- root/root 0 2026-01-01 00:00 ./fifo", false)]
    [InlineData("-rw-rw-r-- idc/idc 2 2026-11-20 03:55 ./weird -> /etc/passwd", false)] // a name faking an absolute link target still meets the containment check
    public void The_listing_gate_allows_only_regular_files_and_directories(string line, bool expected)
    {
        Assert.Equal(expected, RestoreCommand.IsOrdinaryMemberListing(line));
    }
}
