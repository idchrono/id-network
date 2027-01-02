using System.IO;
using IdNet.Core.Install;
using IdNet.Server.Install;
using Xunit;

namespace IdNet.Tests;

/// <summary>The server's self-installer (spec #215): the systemd unit golden, the service account + directory + 0600
/// env-file writes, the token staying out of argv/unit, the in-place update that keeps state/unit/env, non-root refusal,
/// uninstall/purge and the flag parser. Since spec #334: the built-in exit's forwarding drop-in (write/keep/revert +
/// the NAT teardown, ownership-gated) and the dry-run plan naming every one of those steps. Temp dirs and a recording
/// runner — no systemd, no root, no real /etc.</summary>
public class ServerInstallTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-install-server-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<(string File, string[] Args)> Calls { get; } = [];

        public Func<string, IReadOnlyList<string>, ProcessResult?>? Respond { get; set; }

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
            if (fileName == "systemctl" && args.Count > 0 && args[0] == "show")
            {
                var output = ShowSamples.Count == 0
                    ? HealthyShow
                    : ShowSamples[Math.Min(_showIndex++, ShowSamples.Count - 1)];
                return new ProcessResult(0, output, "");
            }

            return Respond?.Invoke(fileName, args) ?? new ProcessResult(0, "", "");
        }
    }

    private string Source()
    {
        var path = Path.Combine(_dir, "source", "idnet-server");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, "server-binary");
        }

        return path;
    }

    private string UnitDir() => Path.Combine(_dir, "units");

    private string UnitPath() => Path.Combine(UnitDir(), "idnet-server.service");

    private string Target() => Path.Combine(Path.Combine(_dir, "bin"), "idnet-server");

    private string SysctlDir() => Path.Combine(_dir, "sysctl.d");

    private string DropInPath() => Path.Combine(SysctlDir(), "90-idnet-server.conf");

    private ServerInstallOptions Options() => new()
    {
        Prefix = Path.Combine(_dir, "bin"),
        DataDir = Path.Combine(_dir, "data"),
    };

    private ServerInstallService Service(RecordingRunner runner)
    {
        Directory.CreateDirectory(UnitDir());
        return new ServerInstallService
        {
            UnitDirectory = UnitDir(),
            SysctlDropInDirectory = SysctlDir(),
            EtcIdnetDirectory = Path.Combine(_dir, "etc"),
            WebEnvFile = Path.Combine(_dir, "etc", "web.env"),
            IsRootProbe = () => true,
            Runner = runner,
            ExecutablePathProvider = () => Source(),
            WaitPause = () => Task.CompletedTask,
            SettleWait = () => Task.CompletedTask,
        };
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dry_run_prints_the_unit_and_touches_nothing()
    {
        var runner = new RecordingRunner();
        var service = Service(runner);
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await service.InstallAsync(Options() with { DryRun = true, WebToken = "x" }, stdout, stderr);

        Assert.Equal(0, code);
        var text = stdout.ToString();
        Assert.Contains("ExecStart=", text, StringComparison.Ordinal);
        Assert.Contains("AmbientCapabilities=CAP_NET_ADMIN\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CAP_NET_BIND_SERVICE", text, StringComparison.Ordinal);
        Assert.Contains("IDNET_WEB_TOKEN=***", text, StringComparison.Ordinal);
        Assert.Empty(runner.Calls);
        Assert.False(File.Exists(UnitPath()));
        Assert.False(File.Exists(Target()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dry_run_without_run_as_renders_the_root_unit_with_one_writable_path()
    {
        // Spec #461: the default unit runs as root, confined — CAP_NET_ADMIN bounding set, NoNewPrivileges, ProtectSystem=full
        // — with exactly one writable system path, the --prefix the Server updates card renames the new binary into.
        var runner = new RecordingRunner();
        var stdout = new StringWriter();

        var code = await Service(runner).InstallAsync(Options() with { DryRun = true }, stdout, new StringWriter());

        Assert.Equal(0, code);
        var text = stdout.ToString().Replace("\r\n", "\n", StringComparison.Ordinal); // the unit text is LF; the console lines around it follow the host
        Assert.Contains("User=root\n", text, StringComparison.Ordinal);
        Assert.Contains("Group=root\n", text, StringComparison.Ordinal);
        Assert.Contains($"ReadWritePaths={Path.Combine(_dir, "bin")}\n", text, StringComparison.Ordinal);
        Assert.Contains("ProtectSystem=full\n", text, StringComparison.Ordinal);
        Assert.Contains("NoNewPrivileges=true\n", text, StringComparison.Ordinal);
        Assert.Contains("CapabilityBoundingSet=CAP_NET_ADMIN\n", text, StringComparison.Ordinal);
        Assert.Contains($"chown -R root:root '{Path.Combine(_dir, "data")}'", text, StringComparison.Ordinal); // root owns its state (no CAP_DAC_OVERRIDE)
        Assert.DoesNotContain("useradd", text, StringComparison.Ordinal);                                      // no idnet user for root
        Assert.Empty(runner.Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dry_run_with_run_as_idnet_renders_the_unprivileged_unit_without_ReadWritePaths()
    {
        var stdout = new StringWriter();

        var code = await Service(new RecordingRunner()).InstallAsync(Options() with { DryRun = true, RunAs = "idnet" }, stdout, new StringWriter());

        Assert.Equal(0, code);
        var text = stdout.ToString().Replace("\r\n", "\n", StringComparison.Ordinal); // the unit text is LF; the console lines around it follow the host
        Assert.Contains("User=idnet\n", text, StringComparison.Ordinal);
        Assert.Contains("useradd --system --no-create-home --shell /usr/sbin/nologin idnet", text, StringComparison.Ordinal);
        Assert.Contains("chown -R idnet:idnet", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ReadWritePaths=", text, StringComparison.Ordinal);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("--dl")]
    [InlineData("--no-dl")]
    [InlineData("--dl-dir")]
    public async Task A_Legacy_Downloads_Flag_Warns_That_It_Is_Ignored_And_Renders_No_Downloads(string flag)
    {
        var args = flag == "--dl-dir"
            ? new[] { "install-service", flag, Path.Combine(_dir, "dl"), "--dry-run" } // the value is consumed with the flag
            : new[] { "install-service", flag, "--dry-run" };
        var (parsed, error) = ServerInstallService.ParseInstall(args, () => null);
        Assert.Null(error);
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await Service(new RecordingRunner()).InstallAsync(parsed! with { Prefix = Path.Combine(_dir, "bin"), DataDir = Path.Combine(_dir, "data") }, stdout, stderr);

        Assert.Equal(0, code);
        Assert.Equal(ServerInstallService.LegacyFlagWarning(flag) + Environment.NewLine, stderr.ToString()); // one warning, naming the flag…
        Assert.Contains("is ignored", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("GitHub Releases", stderr.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("IDNET_DL", stdout.ToString(), StringComparison.Ordinal); // …no downloads env in the unit…
        Assert.False(Directory.Exists(Path.Combine(_dir, "dl")));                        // …and no dl dir created
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dry_run_prints_the_forwarding_and_exit_nat_steps_and_touches_nothing()
    {
        var runner = new RecordingRunner();
        var service = Service(runner);
        var installOut = new StringWriter();

        var install = await service.InstallAsync(Options() with { DryRun = true }, installOut, new StringWriter());

        Assert.Equal(0, install);
        var installText = installOut.ToString();
        Assert.Contains("+ write " + DropInPath(), installText, StringComparison.Ordinal);
        Assert.Contains("net.ipv4.ip_forward=1", installText, StringComparison.Ordinal);
        Assert.Contains("sysctl -w net.ipv4.ip_forward=1", installText, StringComparison.Ordinal);
        Assert.False(File.Exists(DropInPath()));

        // A drop-in that exists survives the uninstall dry-run: the plan only prints the removal/revert/teardown.
        Directory.CreateDirectory(SysctlDir());
        File.WriteAllText(DropInPath(), "net.ipv4.ip_forward=1\n");
        var uninstallOut = new StringWriter();

        var uninstall = await service.UninstallAsync(new ServerUninstallOptions
        {
            Prefix = Path.Combine(_dir, "bin"),
            DataDir = Path.Combine(_dir, "data"),
            DryRun = true,
        }, uninstallOut, new StringWriter());

        Assert.Equal(0, uninstall);
        var uninstallText = uninstallOut.ToString();
        Assert.Contains("+ rm -f " + DropInPath(), uninstallText, StringComparison.Ordinal);
        Assert.Contains("sysctl -w net.ipv4.ip_forward=0", uninstallText, StringComparison.Ordinal);
        if (OperatingSystem.IsLinux())
        {
            // #334: the exit-NAT teardown is Linux-only — the service prints its plan line under the same gate.
            Assert.Contains("iptables", uninstallText, StringComparison.Ordinal);
            Assert.Contains("IDFWD", uninstallText, StringComparison.Ordinal);
        }
        else
        {
            // Elsewhere the teardown is a no-op and the service claims nothing about it — the plan names no NAT step.
            Assert.DoesNotContain("iptables", uninstallText, StringComparison.Ordinal);
            Assert.DoesNotContain("IDFWD", uninstallText, StringComparison.Ordinal);
        }
        Assert.True(File.Exists(DropInPath())); // --dry-run writes (and deletes) nothing
        Assert.Empty(runner.Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fresh_install_persists_forwarding_in_the_server_owned_drop_in()
    {
        var runner = new RecordingRunner();
        var service = Service(runner);

        var code = await service.InstallAsync(Options(), new StringWriter(), new StringWriter());

        Assert.Equal(0, code);
        Assert.Equal("90-idnet-server.conf", Path.GetFileName(DropInPath())); // never the client's 90-idnet.conf
        Assert.Equal("net.ipv4.ip_forward=1\n", File.ReadAllText(DropInPath()));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                File.GetUnixFileMode(DropInPath())); // 0644
        }

        var sysctl = runner.Calls.ToList().FindIndex(c => c.File == "sysctl" && c.Args.SequenceEqual(["-w", "net.ipv4.ip_forward=1"]));
        var start = runner.Calls.ToList().FindIndex(c => c.File == "systemctl" && c.Args.Contains("enable"));
        Assert.True(sysctl >= 0, "the installer must enable forwarding through the runner");
        Assert.True(sysctl < start, "forwarding is persisted before the unit starts");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Update_keeps_the_drop_in_and_writes_it_again_when_it_vanished()
    {
        var service = Service(new RecordingRunner());
        var options = Options() with { WebToken = "first" };
        await service.InstallAsync(options, new StringWriter(), new StringWriter());
        Assert.True(File.Exists(DropInPath()));

        // A plain re-run (unit exists) keeps the drop-in byte-identical.
        var keepRunner = new RecordingRunner();
        var updating = Service(keepRunner);
        var kept = await updating.InstallAsync(options with { WebToken = null }, new StringWriter(), new StringWriter());
        Assert.Equal(0, kept);
        Assert.Equal("net.ipv4.ip_forward=1\n", File.ReadAllText(DropInPath()));

        // …and an update on a host that lost it recreates it before the restart, with the runtime sysctl again.
        File.Delete(DropInPath());
        var rewriteRunner = new RecordingRunner();
        var rewriting = Service(rewriteRunner);
        var rewritten = await rewriting.InstallAsync(options with { WebToken = null }, new StringWriter(), new StringWriter());

        Assert.Equal(0, rewritten);
        Assert.Equal("net.ipv4.ip_forward=1\n", File.ReadAllText(DropInPath()));
        Assert.Contains(rewriteRunner.Calls, c => c.File == "sysctl" && c.Args.SequenceEqual(["-w", "net.ipv4.ip_forward=1"]));
        Assert.Contains(rewriteRunner.Calls, c => c.File == "systemctl" && c.Args[0] == "restart");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fresh_install_fails_with_an_actionable_message_when_forwarding_cannot_be_persisted()
    {
        var runner = new RecordingRunner();
        var service = Service(runner);
        // A regular file where the sysctl.d directory should be: the drop-in write cannot land (disk/permissions/read-only
        // /etc all reach the same branch).
        var blocker = Path.Combine(_dir, "blocked-sysctl");
        File.WriteAllText(blocker, "not a directory");
        service.SysctlDropInDirectory = Path.Combine(blocker, "sysctl.d");
        var stderr = new StringWriter();

        var code = await service.InstallAsync(Options(), new StringWriter(), stderr);

        Assert.Equal(1, code); // a fresh install owns forwarding persistence: failing to persist it fails the install
        Assert.Contains("could not persist ip forwarding in", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains(Path.Combine(blocker, "sysctl.d", "90-idnet-server.conf"), stderr.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(UnitPath())); // refused before the unit is written
        Assert.Contains(runner.Calls, c => c.File == "sysctl" && c.Args.SequenceEqual(["-w", "net.ipv4.ip_forward=1"])); // the runtime value is still applied best effort
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Update_notes_a_forwarding_persistence_failure_but_still_restarts()
    {
        var service = Service(new RecordingRunner());
        var options = Options();
        await service.InstallAsync(options, new StringWriter(), new StringWriter());
        Assert.True(File.Exists(UnitPath()));

        var runner = new RecordingRunner();
        var updating = Service(runner);
        var blocker = Path.Combine(_dir, "blocked-sysctl");
        File.WriteAllText(blocker, "not a directory");
        updating.SysctlDropInDirectory = Path.Combine(blocker, "sysctl.d");
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await updating.InstallAsync(options with { WebToken = null }, stdout, stderr);

        Assert.Equal(0, code); // an UPDATE keeps succeeding — the drop-in failure is a note, the binary + restart still land
        Assert.Contains("note: could not persist ip forwarding in", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("forwarding may not survive a reboot", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains(runner.Calls, c => c.File == "systemctl" && c.Args[0] == "restart");
        Assert.Contains("restarted idnet-server.service", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_removes_the_drop_in_reverts_forwarding_and_tears_down_the_exit_nat()
    {
        var service = Service(new RecordingRunner());
        await service.InstallAsync(Options(), new StringWriter(), new StringWriter());
        Assert.True(File.Exists(DropInPath()));

        var runner = new RecordingRunner();
        var uninstalling = Service(runner);
        var stdout = new StringWriter();

        var code = await uninstalling.UninstallAsync(new ServerUninstallOptions
        {
            Prefix = Path.Combine(_dir, "bin"),
            DataDir = Path.Combine(_dir, "data"),
        }, stdout, new StringWriter());

        Assert.Equal(0, code);
        Assert.False(File.Exists(DropInPath())); // the server's persistence leaves with the product
        var calls = runner.Calls.ToList();
        var disable = calls.FindIndex(c => c.File == "systemctl" && c.Args[0] == "disable");
        var revert = calls.FindIndex(c => c.File == "sysctl" && c.Args.SequenceEqual(["-w", "net.ipv4.ip_forward=0"]));
        Assert.True(disable >= 0, "uninstall disables the service first");
        Assert.True(revert > disable, "the revert runs after systemctl disable --now");

        if (OperatingSystem.IsLinux())
        {
            // #247/#334: the crashed exit's chains do not outlive the product — jump deletes, then flush + chain delete.
            Assert.Contains(calls, c => c.File == "iptables" && string.Join(' ', c.Args) == "-t nat -D POSTROUTING -j IDNET");
            Assert.Contains(calls, c => c.File == "iptables" && string.Join(' ', c.Args) == "-t nat -X IDNET");
            Assert.Contains(calls, c => c.File == "iptables" && string.Join(' ', c.Args) == "-D FORWARD -j IDFWD");
            Assert.Contains(calls, c => c.File == "iptables" && string.Join(' ', c.Args) == "-X IDFWD");
            Assert.True(calls.FindIndex(c => c.File == "iptables") > disable, "the NAT teardown runs after systemctl disable --now");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_without_the_drop_in_does_not_revert_forwarding()
    {
        // Nothing was installed, so the drop-in is absent — its presence is the ownership proof (#247/#334).
        var runner = new RecordingRunner();
        var service = Service(runner);

        var code = await service.UninstallAsync(new ServerUninstallOptions
        {
            Prefix = Path.Combine(_dir, "bin"),
            DataDir = Path.Combine(_dir, "data"),
        }, new StringWriter(), new StringWriter());

        Assert.Equal(0, code);
        Assert.DoesNotContain(runner.Calls, c => c.File == "sysctl"); // never flips a forwarding value this product did not persist
        Assert.False(Directory.Exists(SysctlDir()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fresh_install_as_idnet_creates_the_user_dirs_env_file_and_unit()
    {
        var runner = new RecordingRunner
        {
            Respond = (file, args) => file == "id" && args.Count > 0 && args[0] == "-u"
                ? new ProcessResult(1, "", "no such user")
                : new ProcessResult(0, file == "id" ? "idnet\n" : "", ""),
        };
        var service = Service(runner);
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await service.InstallAsync(Options() with { WebToken = "s3cret", RunAs = "idnet" }, stdout, stderr); // --run-as idnet keeps the unprivileged mode

        Assert.Equal(0, code);
        Assert.Empty(stderr.ToString());
        Assert.Equal("server-binary", File.ReadAllText(Target()));
        Assert.Contains(runner.Calls, c => c.File == "useradd" && c.Args.Contains("idnet"));
        Assert.Contains(runner.Calls, c => c.File == "chown" && c.Args.Contains("idnet:idnet"));

        var unit = File.ReadAllText(UnitPath());
        Assert.Contains("User=idnet", unit, StringComparison.Ordinal);
        Assert.Contains("Group=idnet", unit, StringComparison.Ordinal);
        Assert.Contains("AmbientCapabilities=CAP_NET_ADMIN\n", unit, StringComparison.Ordinal);
        Assert.Contains("CapabilityBoundingSet=CAP_NET_ADMIN\n", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("CAP_NET_BIND_SERVICE", unit, StringComparison.Ordinal);
        Assert.Contains("DeviceAllow=/dev/net/tun rw", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("IDNET_DL", unit, StringComparison.Ordinal);        // spec #461: no downloads env
        Assert.DoesNotContain("ReadWritePaths=", unit, StringComparison.Ordinal); // the unprivileged unit could not write --prefix anyway
        Assert.Contains("EnvironmentFile=-", unit, StringComparison.Ordinal);
        Assert.Contains("--tcp 7443 --udp 7443 --data", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", unit, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Calls, c => c.Args.Any(a => a.Contains("s3cret", StringComparison.Ordinal)));

        var envFile = Path.Combine(_dir, "etc", "web.env");
        Assert.Equal("IDNET_WEB_TOKEN=s3cret\n", File.ReadAllText(envFile));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(envFile));
        }

        Assert.True(Directory.Exists(Path.Combine(_dir, "data", "bundle-extract")));
        Assert.Equal(["daemon-reload", "enable", "is-active", "show", "show"], runner.Calls.Where(c => c.File == "systemctl").Select(c => c.Args[0]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fresh_install_as_root_creates_no_user_and_chowns_the_data_dir_to_root()
    {
        var runner = new RecordingRunner();
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await Service(runner).InstallAsync(Options() with { WebToken = "s3cret" }, stdout, stderr);

        Assert.Equal(0, code);
        Assert.Empty(stderr.ToString());
        Assert.DoesNotContain(runner.Calls, c => c.File == "useradd");
        var chown = Assert.Single(runner.Calls, c => c.File == "chown");
        Assert.Equal(["-R", "root:root", Path.Combine(_dir, "data")], chown.Args); // migrates a host installed as idnet: root must own its state
        var unit = File.ReadAllText(UnitPath());
        Assert.Contains("User=root\n", unit, StringComparison.Ordinal);
        Assert.Contains($"ReadWritePaths={Path.Combine(_dir, "bin")}\n", unit, StringComparison.Ordinal);
        Assert.Contains("Server updates", stdout.ToString(), StringComparison.Ordinal); // the closing hint points at the self-update card
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Root_install_also_re_owns_a_configured_backup_dir_outside_the_data_dir()
    {
        // Spec #461: root without CAP_DAC_OVERRIDE cannot write into a backup dir the old `idnet` unit created outside the
        // data dir, so the root migration re-owns it too — read from <data>/backups.json the way the server resolves it.
        // It is an operator-chosen dir, so only the dir itself and the backup archives directly in it are re-owned.
        var dataDir = Path.Combine(_dir, "data");
        var external = Path.Combine(_dir, "external-backups");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(Path.Combine(external, "nested"));
        var archive = Path.Combine(external, "idnet-backup-2026.01.02-030405.tar.gz");
        var unrelated = Path.Combine(external, "notes.txt");
        File.WriteAllText(archive, "archive");
        File.WriteAllText(unrelated, "operator file");
        File.WriteAllText(Path.Combine(external, "nested", "idnet-backup-2026.01.01-000000.tar.gz"), "nested archive");
        File.WriteAllText(Path.Combine(dataDir, "backups.json"), $$"""{ "enabled": true, "intervalHours": 24, "keep": 14, "directory": {{System.Text.Json.JsonSerializer.Serialize(external)}}, "entries": [] }""");
        var dryRunner = new RecordingRunner();
        var dryOut = new StringWriter();

        var dry = await Service(dryRunner).InstallAsync(Options() with { DryRun = true }, dryOut, new StringWriter());

        Assert.Equal(0, dry);
        var plan = dryOut.ToString();
        Assert.Contains($"+ chown root:root '{external}'", plan, StringComparison.Ordinal); // the plan names the steps
        Assert.Contains($"+ chown -h root:root '{archive}'", plan, StringComparison.Ordinal);
        Assert.DoesNotContain($"chown -R root:root '{external}'", plan, StringComparison.Ordinal);
        Assert.DoesNotContain(unrelated, plan, StringComparison.Ordinal);
        Assert.DoesNotContain("nested", plan, StringComparison.Ordinal);
        Assert.Empty(dryRunner.Calls);

        var runner = new RecordingRunner();
        var code = await Service(runner).InstallAsync(Options(), new StringWriter(), new StringWriter());

        Assert.Equal(0, code);
        var chowns = runner.Calls.Where(c => c.File == "chown").Select(c => c.Args).ToList();
        Assert.Equal(3, chowns.Count);
        Assert.Equal(["-R", "root:root", dataDir], chowns[0]);
        Assert.Equal(["root:root", external], chowns[1]); // the dir itself, not recursive
        Assert.Equal(["-h", "root:root", archive], chowns[2]);  // the archive directly in it; notes.txt and nested/ untouched
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Root_install_also_re_owns_a_sealed_backup_archive_in_the_external_backup_dir()
    {
        // Spec #655: the #638 sealed shape (idnet-backup-<stamp>.tar.gz.idnetenc) is a backup archive like any other —
        // the root migration re-owns it exactly like a plaintext one, and the selection is keyed off the backup
        // service's own name constants so the two never drift. A .part survivor of a publish in flight is not an
        // archive and stays out, like every non-archive file of the operator-chosen dir.
        var dataDir = Path.Combine(_dir, "data");
        var external = Path.Combine(_dir, "external-backups");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(external);
        var plaintext = Path.Combine(external, "idnet-backup-2026.01.02-030405.tar.gz");
        var sealedArchive = Path.Combine(external, "idnet-backup-2026.01.03-040506.tar.gz.idnetenc");
        var part = Path.Combine(external, "idnet-backup-2026.01.04-000000.tar.gz.idnetenc.part");
        var unrelated = Path.Combine(external, "notes.txt");
        File.WriteAllText(plaintext, "archive");
        File.WriteAllText(sealedArchive, "sealed");
        File.WriteAllText(part, "half written");
        File.WriteAllText(unrelated, "operator file");
        File.WriteAllText(Path.Combine(dataDir, "backups.json"), $$"""{ "enabled": true, "intervalHours": 24, "keep": 14, "directory": {{System.Text.Json.JsonSerializer.Serialize(external)}}, "entries": [] }""");

        Assert.Equal([plaintext, sealedArchive], ServerInstallService.BackupArchivesIn(external)); // ordinal order; the .part and notes.txt stay out

        var dryRunner = new RecordingRunner();
        var dryOut = new StringWriter();
        var dry = await Service(dryRunner).InstallAsync(Options() with { DryRun = true }, dryOut, new StringWriter());

        Assert.Equal(0, dry);
        var plan = dryOut.ToString();
        Assert.Contains($"+ chown root:root '{external}'", plan, StringComparison.Ordinal);
        Assert.Contains($"+ chown -h root:root '{plaintext}'", plan, StringComparison.Ordinal);
        Assert.Contains($"+ chown -h root:root '{sealedArchive}'", plan, StringComparison.Ordinal); // the sealed archive, named like the plaintext one
        Assert.DoesNotContain(part, plan, StringComparison.Ordinal);
        Assert.DoesNotContain(unrelated, plan, StringComparison.Ordinal);
        Assert.Empty(dryRunner.Calls);

        var runner = new RecordingRunner();
        var code = await Service(runner).InstallAsync(Options(), new StringWriter(), new StringWriter());

        Assert.Equal(0, code);
        var chowns = runner.Calls.Where(c => c.File == "chown").Select(c => c.Args).ToList();
        Assert.Equal(4, chowns.Count);
        Assert.Equal(["-R", "root:root", dataDir], chowns[0]);
        Assert.Equal(["root:root", external], chowns[1]); // the dir itself, not recursive
        Assert.Equal(["-h", "root:root", plaintext], chowns[2]);    // ordinal order: 030405 before 040506
        Assert.Equal(["-h", "root:root", sealedArchive], chowns[3]); // the sealed archive re-owned exactly like the plaintext one
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Root_install_never_re_owns_a_symlinked_archive_in_the_external_backup_dir()
    {
        // Spec #461: the old `idnet` user could write the external backup dir, so a link named like an archive must not make
        // the root installer re-own its target. Symlinks need privileges on Windows: the Linux CI run covers it.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var dataDir = Path.Combine(_dir, "data");
        var external = Path.Combine(_dir, "external-backups");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(external);
        var target = Path.Combine(_dir, "victim.conf");
        File.WriteAllText(target, "not a backup");
        var link = Path.Combine(external, "idnet-backup-2026.01.03-000000.tar.gz");
        File.CreateSymbolicLink(link, target);
        var sealedLink = Path.Combine(external, "idnet-backup-2026.01.04-000000.tar.gz.idnetenc"); // #655: the sealed shape rides the same guard
        File.CreateSymbolicLink(sealedLink, target);
        var archive = Path.Combine(external, "idnet-backup-2026.01.02-030405.tar.gz");
        File.WriteAllText(archive, "archive");
        File.WriteAllText(Path.Combine(dataDir, "backups.json"), $$"""{ "directory": {{System.Text.Json.JsonSerializer.Serialize(external)}} }""");

        Assert.Equal([archive], ServerInstallService.BackupArchivesIn(external));

        var runner = new RecordingRunner();
        Assert.Equal(0, await Service(runner).InstallAsync(Options(), new StringWriter(), new StringWriter()));
        Assert.DoesNotContain(runner.Calls, c => c.File == "chown" && c.Args.Contains(link));
        Assert.DoesNotContain(runner.Calls, c => c.File == "chown" && c.Args.Contains(sealedLink));
        Assert.Contains(runner.Calls, c => c.File == "chown" && c.Args.SequenceEqual(["-h", "root:root", archive]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Root_install_skips_a_configured_backup_dir_that_contains_the_data_dir_with_a_note()
    {
        // Spec #461: a backup dir that contains the data dir (e.g. /var/lib for /var/lib/idnet) is never re-owned.
        var dataDir = Path.Combine(_dir, "data");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "backups.json"), $$"""{ "directory": {{System.Text.Json.JsonSerializer.Serialize(_dir)}} }""");
        var dryRunner = new RecordingRunner();
        var dryOut = new StringWriter();

        Assert.Equal(0, await Service(dryRunner).InstallAsync(Options() with { DryRun = true }, dryOut, new StringWriter()));
        var plan = dryOut.ToString();
        Assert.Contains($"+ note: the backup dir '{Path.GetFullPath(_dir)}' contains the data dir", plan, StringComparison.Ordinal);
        Assert.DoesNotContain($"chown root:root '{Path.GetFullPath(_dir)}'", plan, StringComparison.Ordinal);
        Assert.Empty(dryRunner.Calls);

        var runner = new RecordingRunner();
        Assert.Equal(0, await Service(runner).InstallAsync(Options(), new StringWriter(), new StringWriter()));
        var chown = Assert.Single(runner.Calls, c => c.File == "chown");
        Assert.Equal(["-R", "root:root", dataDir], chown.Args); // only the data dir
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Root_install_re_owns_no_extra_dir_for_a_backup_dir_inside_the_data_dir_or_an_unreadable_config()
    {
        var dataDir = Path.Combine(_dir, "data");
        Directory.CreateDirectory(Path.Combine(dataDir, "inner"));
        File.WriteAllText(Path.Combine(dataDir, "backups.json"), $$"""{ "directory": {{System.Text.Json.JsonSerializer.Serialize(Path.Combine(dataDir, "inner"))}} }""");
        var runner = new RecordingRunner();

        Assert.Equal(0, await Service(runner).InstallAsync(Options(), new StringWriter(), new StringWriter()));
        Assert.Single(runner.Calls, c => c.File == "chown"); // the recursive data-dir chown already covers it

        File.WriteAllText(Path.Combine(dataDir, "backups.json"), "{ not json");
        var dryOut = new StringWriter();
        Assert.Equal(0, await Service(new RecordingRunner()).InstallAsync(Options() with { DryRun = true }, dryOut, new StringWriter()));
        Assert.Contains("+ note: could not read the backup dir", dryOut.ToString(), StringComparison.Ordinal); // skipped, said in the plan
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Re_run_replaces_the_binary_and_restarts_while_keeping_state_unit_and_env()
    {
        var service = Service(new RecordingRunner());
        var options = Options() with { WebToken = "first-token" };
        await service.InstallAsync(options, new StringWriter(), new StringWriter());
        var pinnedUnit = File.ReadAllText(UnitPath());
        var pinnedEnv = File.ReadAllText(Path.Combine(_dir, "etc", "web.env"));

        var runner = new RecordingRunner();
        var updating = Service(runner);
        File.WriteAllText(Target(), "old-server");
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await updating.InstallAsync(options with { WebToken = null }, stdout, stderr);

        Assert.Equal(0, code);
        Assert.Equal("server-binary", File.ReadAllText(Target()));
        Assert.Equal(pinnedUnit, File.ReadAllText(UnitPath()));
        Assert.Equal(pinnedEnv, File.ReadAllText(Path.Combine(_dir, "etc", "web.env")));
        Assert.Equal(["restart"], runner.Calls.Where(c => c.File == "systemctl").Select(c => c.Args[0]).Where(v => v is "restart" or "enable" or "daemon-reload"));
        Assert.Contains("restarted idnet-server.service", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Re_run_replaces_the_token_and_force_rewrites_the_unit()
    {
        var service = Service(new RecordingRunner());
        var options = Options() with { WebToken = "first" };
        await service.InstallAsync(options, new StringWriter(), new StringWriter());
        var envFile = Path.Combine(_dir, "etc", "web.env");
        var oldUnit = File.ReadAllText(UnitPath());
        Assert.Equal("IDNET_WEB_TOKEN=first\n", File.ReadAllText(envFile));

        var updating = Service(new RecordingRunner());

        var tokenOnly = await updating.InstallAsync(options with { WebToken = "second" }, new StringWriter(), new StringWriter());
        Assert.Equal(0, tokenOnly);
        Assert.Equal("IDNET_WEB_TOKEN=second\n", File.ReadAllText(envFile)); // rotation actually lands on a re-run
        Assert.Equal(oldUnit, File.ReadAllText(UnitPath())); // …without rewriting the unit

        var forced = await updating.InstallAsync(options with { WebToken = null, Force = true, WebPort = 9000 }, new StringWriter(), new StringWriter());
        Assert.Equal(0, forced);
        Assert.Contains("--web-port 9000", File.ReadAllText(UnitPath())); // --force is the supported way to change the flags
        Assert.Equal("IDNET_WEB_TOKEN=second\n", File.ReadAllText(envFile)); // no token given → the stored one is kept
        Assert.True(Directory.Exists(Path.Combine(_dir, "data"))); // state preserved
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Force_creates_a_new_run_as_user_and_data_dir()
    {
        // #444: --force may switch the service user and the data dir on an existing install, so it must create the new
        // user and the new data dir (with bundle-extract) BEFORE the unit is rewritten and restarted — a forced re-run
        // must not restart the unit as a user that does not exist or in a directory that was never made.
        var service = Service(new RecordingRunner());
        await service.InstallAsync(Options() with { WebToken = "first" }, new StringWriter(), new StringWriter());

        var newData = Path.Combine(_dir, "data-svc2");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => file == "id" && args.Count > 1 && args[0] == "-u" && args[1] == "svc2"
                ? new ProcessResult(1, "", "id: 'svc2': no such user") // the user does not exist yet → useradd must run
                : null,
        };
        var updating = Service(runner);

        var code = await updating.InstallAsync(
            Options() with { WebToken = null, Force = true, RunAs = "svc2", DataDir = newData },
            new StringWriter(), new StringWriter());

        Assert.Equal(0, code);
        Assert.Contains("User=svc2\n", File.ReadAllText(UnitPath()), StringComparison.Ordinal); // the unit switched user
        Assert.True(Directory.Exists(Path.Combine(newData, "bundle-extract"))); // the new data dir was created
        var useradd = runner.Calls.FindIndex(c => c.File == "useradd" && c.Args.Contains("svc2"));
        var restart = runner.Calls.FindIndex(c => c.File == "systemctl" && c.Args.Length > 0 && c.Args[0] == "restart");
        Assert.True(useradd >= 0, "useradd svc2 must run for the new run-as user");
        Assert.True(restart > useradd, "the user must exist before the restart");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unit_renders_web_port_and_the_trust_proxy_env_without_the_removed_execstart_flags()
    {
        // Spec #236 ExecStart shape: boot values only (--tcp/--udp/--data/--web-port); the trust list rides the
        // IDNET_WEB_TRUST_PROXY env — never per-entry --web-trust-proxy args; spec #461 removed the IDNET_DL* env.
        var service = Service(new RecordingRunner());

        var code = await service.InstallAsync(
            Options() with { WebPort = 9000, TrustProxy = ["127.0.0.1", "10.0.0.0/8"] },
            new StringWriter(), new StringWriter());

        Assert.Equal(0, code);
        var unit = File.ReadAllText(UnitPath());
        Assert.Contains("--web-port 9000", unit, StringComparison.Ordinal);
        Assert.Contains("Environment=IDNET_WEB_TRUST_PROXY=127.0.0.1,10.0.0.0/8", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("IDNET_DL", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("--web-host", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("--web-trust-proxy", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("--dl", unit, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Re_run_keeps_a_unit_with_the_removed_capability_until_force_rewrites_it()
    {
        // The removed built-in TLS host was the only reason for CAP_NET_BIND_SERVICE (#252), so a fresh unit carries
        // CAP_NET_ADMIN only. A unit installed before the removal still carries it: the #236 rule — an existing unit is
        // kept unless --force — leaves it alone on a re-run, and --force rewrites it without the capability while
        // keeping the state and the stored token.
        var service = Service(new RecordingRunner());
        var options = Options() with { WebToken = "first-token" };
        await service.InstallAsync(options, new StringWriter(), new StringWriter());
        var unit = File.ReadAllText(UnitPath());
        Assert.DoesNotContain("CAP_NET_BIND_SERVICE", unit, StringComparison.Ordinal);
        var legacy = unit
            .Replace("AmbientCapabilities=CAP_NET_ADMIN", "AmbientCapabilities=CAP_NET_ADMIN CAP_NET_BIND_SERVICE", StringComparison.Ordinal)
            .Replace("CapabilityBoundingSet=CAP_NET_ADMIN", "CapabilityBoundingSet=CAP_NET_ADMIN CAP_NET_BIND_SERVICE", StringComparison.Ordinal);
        Assert.Contains("CAP_NET_BIND_SERVICE", legacy, StringComparison.Ordinal);
        File.WriteAllText(UnitPath(), legacy);

        var runner = new RecordingRunner();
        var updating = Service(runner);

        var code = await updating.InstallAsync(options with { WebToken = null }, new StringWriter(), new StringWriter());

        Assert.Equal(0, code);
        Assert.Equal(legacy, File.ReadAllText(UnitPath())); // a re-run keeps the existing unit
        Assert.Equal("IDNET_WEB_TOKEN=first-token\n", File.ReadAllText(Path.Combine(_dir, "etc", "web.env"))); // state kept
        Assert.True(Directory.Exists(Path.Combine(_dir, "data")));
        Assert.DoesNotContain(runner.Calls, c => c.File == "systemctl" && c.Args[0] == "daemon-reload");

        var forced = await updating.InstallAsync(options with { WebToken = null, Force = true }, new StringWriter(), new StringWriter());

        Assert.Equal(0, forced);
        var rewritten = File.ReadAllText(UnitPath());
        Assert.DoesNotContain("CAP_NET_BIND_SERVICE", rewritten, StringComparison.Ordinal);
        Assert.Contains("AmbientCapabilities=CAP_NET_ADMIN\n", rewritten, StringComparison.Ordinal);
        Assert.Contains("CapabilityBoundingSet=CAP_NET_ADMIN\n", rewritten, StringComparison.Ordinal);
        Assert.Contains("User=root\n", rewritten, StringComparison.Ordinal); // spec #461: --force renders the root default…
        Assert.Contains($"ReadWritePaths={Path.Combine(_dir, "bin")}\n", rewritten, StringComparison.Ordinal);
        Assert.Contains(runner.Calls, c => c.File == "chown" && c.Args.SequenceEqual(["-R", "root:root", Path.Combine(_dir, "data")])); // …and migrates the state's ownership
        Assert.Contains(runner.Calls, c => c.File == "systemctl" && c.Args[0] == "daemon-reload");
        Assert.Contains(runner.Calls, c => c.File == "systemctl" && c.Args[0] == "restart" && c.Args[1] == "idnet-server.service");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_unit_that_never_becomes_active_fails_the_install()
    {
        // #444: a fresh install whose unit never reports active fails the install (exit 1 + a journalctl hint on stderr)
        // instead of printing the success line — the old bounded wait returned silently and the installer claimed
        // "installed … and started" while systemd kept the unit down.
        var runner = new RecordingRunner
        {
            Respond = (file, args) => file == "systemctl" && args.Count > 0 && args[0] == "is-active"
                ? new ProcessResult(1, "inactive", "")
                : new ProcessResult(0, "", ""),
        };
        var service = Service(runner);
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await service.InstallAsync(Options(), stdout, stderr);

        Assert.Equal(1, code);
        Assert.DoesNotContain("and started", stdout.ToString(), StringComparison.Ordinal); // no success line
        Assert.Contains("journalctl -u idnet-server.service", stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal(10, runner.Calls.Count(c => c.File == "systemctl" && c.Args.Length > 0 && c.Args[0] == "is-active")); // bounded polling, not a single probe
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_unit_that_restarts_during_the_settle_window_fails_the_install()
    {
        // #444: the unit reports active, but a crash-loop restarts it within the settle window — the second
        // systemctl show sample shows a new MainPID and a climbed NRestarts, so the update fails (exit 1 + journalctl
        // hint) instead of printing "updated … and restarted". Type=simple reports active the moment the process is
        // forked, so the first sample alone cannot see the crash-loop.
        var service = Service(new RecordingRunner());
        var options = Options() with { WebToken = "first-token" };
        await service.InstallAsync(options, new StringWriter(), new StringWriter()); // the first install lands healthy
        File.WriteAllText(Target(), "old-server");

        var runner = new RecordingRunner
        {
            ShowSamples =
            [
                "ActiveState=active\nSubState=running\nMainPID=4242\nNRestarts=0\n",            // first sample: up, no restarts
                "ActiveState=activating\nSubState=auto-restart\nMainPID=4343\nNRestarts=1\n",  // after the settle window: crash-loop
            ],
        };
        var updating = Service(runner);
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await updating.InstallAsync(options with { WebToken = null }, stdout, stderr);

        Assert.Equal(1, code);
        Assert.DoesNotContain("updated", stdout.ToString(), StringComparison.Ordinal); // no success line
        Assert.Contains("journalctl -u idnet-server.service", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Non_root_refuses_and_writes_nothing()
    {
        var runner = new RecordingRunner();
        var service = Service(runner);
        service.IsRootProbe = () => false;
        var stderr = new StringWriter();

        var code = await service.InstallAsync(Options(), new StringWriter(), stderr);

        Assert.Equal(1, code);
        Assert.Contains("root", stderr.ToString(), StringComparison.Ordinal);
        Assert.Empty(runner.Calls);
        Assert.False(File.Exists(Target()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_removes_the_service_and_purges_only_when_asked()
    {
        var service = Service(new RecordingRunner());
        await service.InstallAsync(Options() with { WebToken = "t" }, new StringWriter(), new StringWriter());
        Directory.CreateDirectory(Path.Combine(_dir, "etc"));
        var runner = new RecordingRunner();
        var updating = Service(runner);

        var kept = await updating.UninstallAsync(new ServerUninstallOptions { Prefix = Path.Combine(_dir, "bin"), DataDir = Path.Combine(_dir, "data") }, new StringWriter(), new StringWriter());
        Assert.Equal(0, kept);
        Assert.False(File.Exists(UnitPath()));
        Assert.False(File.Exists(Target()));
        Assert.True(Directory.Exists(Path.Combine(_dir, "data")));

        Directory.CreateDirectory(UnitDir());
        File.WriteAllText(UnitPath(), "[Service]\n");
        var purged = await updating.UninstallAsync(new ServerUninstallOptions
        {
            Prefix = Path.Combine(_dir, "bin"),
            DataDir = Path.Combine(_dir, "data"),
            PurgeData = true,
        }, new StringWriter(), new StringWriter());
        Assert.Equal(0, purged);
        Assert.False(Directory.Exists(Path.Combine(_dir, "data")));
        Assert.False(Directory.Exists(Path.Combine(_dir, "etc")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Purge_deletes_the_restore_safety_copies()
    {
        // #443 AC1: every `restore` leaves a full credential copy (<data>.pre-restore-<stamp>, server-key.json
        // included) that no command ever removed, and the purge claimed "the server key is gone" anyway. The
        // purge must delete the safety copy with the data dir and /etc/idnet and name each deleted path.
        // Pre-fix the copy survives the purge and the first assert below fails.
        var dataDir = Path.Combine(_dir, "data");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "server-key.json"), "{}");
        var safetyCopy = Path.Combine(_dir, "data.pre-restore-2026.11.15-163000");
        Directory.CreateDirectory(safetyCopy);
        File.WriteAllText(Path.Combine(safetyCopy, "server-key.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_dir, "etc"));
        File.WriteAllText(Path.Combine(_dir, "etc", "web.env"), "IDNET_WEB_TOKEN=t\n");
        var stdout = new StringWriter();

        var code = await Service(new RecordingRunner()).UninstallAsync(new ServerUninstallOptions
        {
            Prefix = Path.Combine(_dir, "bin"),
            DataDir = dataDir,
            PurgeData = true,
        }, stdout, new StringWriter());

        Assert.Equal(0, code);
        Assert.False(Directory.Exists(safetyCopy)); // the restore's credential copy is gone …
        Assert.False(Directory.Exists(dataDir));    // … with the data dir …
        Assert.False(Directory.Exists(Path.Combine(_dir, "etc"))); // … and /etc/idnet
        var text = stdout.ToString();
        Assert.Contains("removed " + safetyCopy, text, StringComparison.Ordinal);
        Assert.Contains("removed " + dataDir, text, StringComparison.Ordinal);
        Assert.Contains("removed " + Path.Combine(_dir, "etc"), text, StringComparison.Ordinal);
        Assert.Contains("the server key is gone from this host", text, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Purge_names_the_external_backup_archives_it_keeps()
    {
        // #443 AC2: backups.json naming an external backup dir with two archives — both archives stay (they are
        // the operator's recovery path), stdout names the dir and "2 backup archive(s)" as kept credential copies,
        // and the output never claims the server key is gone. Pre-fix the archives are not named and the fixed
        // "purged … (the server key is gone)." line is printed, so both content asserts fail.
        var dataDir = Path.Combine(_dir, "data");
        var external = Path.Combine(_dir, "external-backups");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(external);
        File.WriteAllText(Path.Combine(external, "idnet-backup-2026.01.02-030405.tar.gz"), "archive");
        File.WriteAllText(Path.Combine(external, "idnet-backup-2026.01.03-000000.tar.gz"), "archive");
        File.WriteAllText(Path.Combine(dataDir, "backups.json"), $$"""{ "enabled": true, "intervalHours": 24, "keep": 14, "directory": {{System.Text.Json.JsonSerializer.Serialize(external)}}, "entries": [] }""");
        Directory.CreateDirectory(Path.Combine(_dir, "etc"));
        var stdout = new StringWriter();

        var code = await Service(new RecordingRunner()).UninstallAsync(new ServerUninstallOptions
        {
            Prefix = Path.Combine(_dir, "bin"),
            DataDir = dataDir,
            PurgeData = true,
        }, stdout, new StringWriter());

        Assert.Equal(0, code);
        Assert.False(Directory.Exists(dataDir)); // the data dir (backups.json inside) is purged …
        Assert.True(File.Exists(Path.Combine(external, "idnet-backup-2026.01.02-030405.tar.gz"))); // … the archives stay
        Assert.True(File.Exists(Path.Combine(external, "idnet-backup-2026.01.03-000000.tar.gz")));
        var text = stdout.ToString();
        Assert.Contains(external, text, StringComparison.Ordinal);
        Assert.Contains("2 backup archive(s)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("the server key is gone", text, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Purge_targets_the_installed_units_data_dir()
    {
        // #443 AC4: without --data the purge must target the INSTALLED unit's --data, not the option default.
        // DataDirExplicit stays at its new false default (the data dir is not explicit), so the fix reads the
        // unit's ExecStart; the options carry a temp "default". Pre-fix the code purged that temp default and
        // left the unit's data dir — a credential dir — behind, so both directory asserts below fail.
        var unitDataDir = Path.Combine(_dir, "unit-data");
        var defaultDataDir = Path.Combine(_dir, "default-data");
        Directory.CreateDirectory(unitDataDir);
        Directory.CreateDirectory(defaultDataDir);
        File.WriteAllText(Path.Combine(unitDataDir, "server-key.json"), "{}");
        File.WriteAllText(Path.Combine(defaultDataDir, "keep-me.txt"), "the option default must not be purged");
        Directory.CreateDirectory(UnitDir());
        File.WriteAllText(UnitPath(), "[Service]\nExecStart=/usr/local/bin/idnet-server --tcp 7443 --udp 7443 --data " + unitDataDir + "\n");
        Directory.CreateDirectory(Path.Combine(_dir, "etc"));
        var stdout = new StringWriter();

        var code = await Service(new RecordingRunner()).UninstallAsync(new ServerUninstallOptions
        {
            Prefix = Path.Combine(_dir, "bin"),
            DataDir = defaultDataDir, // the option default — not explicit, so the installed unit wins
            PurgeData = true,
        }, stdout, new StringWriter());

        Assert.Equal(0, code);
        Assert.False(Directory.Exists(unitDataDir));    // the unit's data dir is purged …
        Assert.True(Directory.Exists(defaultDataDir)); // … not the option default
        Assert.Contains("removed " + unitDataDir, stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Purge_reads_the_unit_data_dir_from_systemctl_cat()
    {
        // #443 AC4, the real-systemd path the other purge tests never reach: their runner answers `systemctl cat`
        // with empty output, forcing the unit-file fallback. Here cat succeeds — the only path a real systemd host
        // takes — and its text, not the stale unit file on disk (hand-edited after the last daemon-reload, so the
        // flag is gone there), names the data dir. Both rendered token forms resolve end-to-end through
        // UninstallAsync: `--data DIR` and `--data=DIR`, the quoted token surviving (the dirs hold a space, so the
        // renderer quotes them — the same bytes cat prints for the loaded unit).
        var spacedDataDir = Path.Combine(_dir, "unit data");
        var equalsDataDir = Path.Combine(_dir, "unit data equals");
        var defaultDataDir = Path.Combine(_dir, "default-data");
        Directory.CreateDirectory(spacedDataDir);
        Directory.CreateDirectory(equalsDataDir);
        Directory.CreateDirectory(defaultDataDir);
        File.WriteAllText(Path.Combine(spacedDataDir, "server-key.json"), "{}");
        File.WriteAllText(Path.Combine(equalsDataDir, "server-key.json"), "{}");
        File.WriteAllText(Path.Combine(defaultDataDir, "keep-me.txt"), "the option default must not be purged");
        Directory.CreateDirectory(UnitDir());
        File.WriteAllText(UnitPath(), "[Service]\nExecStart=/usr/local/bin/idnet-server --tcp 7443 --udp 7443\n"); // stale: no --data

        // One runner answers every `systemctl cat` with the current phase's unit text, the way cat prints the loaded unit.
        string unitText = "[Service]\nExecStart=/usr/local/bin/idnet-server --tcp 7443 --udp 7443 --data " + SystemdUnit.QuoteArgument(spacedDataDir) + "\n";
        var runner = new RecordingRunner
        {
            Respond = (file, args) => file == "systemctl" && args.Count > 0 && args[0] == "cat"
                ? new ProcessResult(0, unitText, "")
                : new ProcessResult(0, "", ""),
        };
        var stdout = new StringWriter();

        var code = await Service(runner).UninstallAsync(new ServerUninstallOptions
        {
            Prefix = Path.Combine(_dir, "bin"),
            DataDir = defaultDataDir, // the option default — not explicit, so the unit's --data wins
            PurgeData = true,
        }, stdout, new StringWriter());

        Assert.Equal(0, code);
        Assert.Contains(runner.Calls, c => c.File == "systemctl" && c.Args.SequenceEqual(["cat", "idnet-server.service"]));
        Assert.False(Directory.Exists(spacedDataDir));    // the cat branch's data dir is purged …
        Assert.True(Directory.Exists(defaultDataDir));   // … not the option default
        Assert.Contains("removed " + spacedDataDir, stdout.ToString(), StringComparison.Ordinal);

        // The equals form: `--data=DIR` with the quoted token surviving — and the unit file is already gone from
        // the first uninstall, so only the cat branch can still name the dir.
        unitText = "[Service]\nExecStart=/usr/local/bin/idnet-server --tcp 7443 --udp 7443 --data=" + SystemdUnit.QuoteArgument(equalsDataDir) + "\n";
        var equalsStdout = new StringWriter();

        var second = await Service(runner).UninstallAsync(new ServerUninstallOptions
        {
            Prefix = Path.Combine(_dir, "bin"),
            DataDir = defaultDataDir,
            PurgeData = true,
        }, equalsStdout, new StringWriter());

        Assert.Equal(0, second);
        Assert.False(Directory.Exists(equalsDataDir));   // the equals form resolves the same way …
        Assert.True(Directory.Exists(defaultDataDir));  // … and still not the option default
        Assert.Contains("removed " + equalsDataDir, equalsStdout.ToString(), StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Purge_dry_run_lists_every_path()
    {
        // #443 AC5: --purge-data --dry-run lists the whole plan — /etc/idnet, the data dir, every safety copy,
        // every staging leftover and the kept external archives — and deletes nothing. Pre-fix the plan was one
        // "+ rm -rf <etc> <data>" line, so the safety-copy/staging/archive asserts fail.
        var dataDir = Path.Combine(_dir, "data");
        var external = Path.Combine(_dir, "external-backups");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(external);
        File.WriteAllText(Path.Combine(external, "idnet-backup-2026.01.02-030405.tar.gz"), "archive");
        File.WriteAllText(Path.Combine(external, "idnet-backup-2026.01.03-000000.tar.gz"), "archive");
        File.WriteAllText(Path.Combine(dataDir, "backups.json"), $$"""{ "enabled": true, "directory": {{System.Text.Json.JsonSerializer.Serialize(external)}}, "entries": [] }""");
        var safetyCopy = Path.Combine(_dir, "data.pre-restore-2026.11.15-163000");
        Directory.CreateDirectory(safetyCopy);
        File.WriteAllText(Path.Combine(safetyCopy, "server-key.json"), "{}");
        var staging = Path.Combine(_dir, ".data.restore-2026.11.15-163000");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(Path.Combine(_dir, "etc"));
        File.WriteAllText(Path.Combine(_dir, "etc", "web.env"), "IDNET_WEB_TOKEN=t\n");
        var runner = new RecordingRunner();
        var stdout = new StringWriter();

        var code = await Service(runner).UninstallAsync(new ServerUninstallOptions
        {
            Prefix = Path.Combine(_dir, "bin"),
            DataDir = dataDir,
            PurgeData = true,
            DryRun = true,
        }, stdout, new StringWriter());

        Assert.Equal(0, code);
        var text = stdout.ToString();
        Assert.Contains("+ rm -rf " + Path.Combine(_dir, "etc"), text, StringComparison.Ordinal);
        Assert.Contains("+ rm -rf " + dataDir, text, StringComparison.Ordinal);
        Assert.Contains("+ rm -rf " + safetyCopy, text, StringComparison.Ordinal);
        Assert.Contains("+ rm -rf " + staging, text, StringComparison.Ordinal);
        Assert.Contains(external, text, StringComparison.Ordinal);
        Assert.Contains("2 backup archive(s)", text, StringComparison.Ordinal);
        Assert.All(runner.Calls, c => // the only outside call is the read-only unit read
        {
            Assert.Equal("systemctl", c.File);
            Assert.Equal(["cat", "idnet-server.service"], c.Args);
        });

        // …and nothing was deleted: every planned path is still on disk.
        Assert.True(Directory.Exists(Path.Combine(_dir, "etc")));
        Assert.True(Directory.Exists(dataDir));
        Assert.True(Directory.Exists(safetyCopy));
        Assert.True(Directory.Exists(staging));
        Assert.True(File.Exists(Path.Combine(external, "idnet-backup-2026.01.02-030405.tar.gz")));
        Assert.True(File.Exists(Path.Combine(external, "idnet-backup-2026.01.03-000000.tar.gz")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Purge_reports_what_it_could_not_delete()
    {
        // #443 AC3: a path that cannot be deleted → exit 1, stderr names every remaining path, stdout never
        // claims the key is gone. A 0500 data-dir subdirectory holding a file makes the recursive delete of the
        // data dir fail for its owner (no write permission on the subdirectory). Linux-only (mode bits); root
        // bypasses the permission check, so the test returns early when the suite runs as root. Pre-fix the
        // failure was swallowed and exit 0 with "the server key is gone" printed, so the exit/stderr asserts fail.
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        if (Environment.IsPrivilegedProcess)
        {
            return;
        }

        var dataDir = Path.Combine(_dir, "data");
        var locked = Path.Combine(dataDir, "locked");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(locked, "secret.json"), "{}");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute); // 0500 — owner cannot write
        Directory.CreateDirectory(Path.Combine(_dir, "etc"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await Service(new RecordingRunner()).UninstallAsync(new ServerUninstallOptions
        {
            Prefix = Path.Combine(_dir, "bin"),
            DataDir = dataDir,
            PurgeData = true,
        }, stdout, stderr);

        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); // relax for the temp-dir cleanup

        Assert.Equal(1, code); // the purge failed — never a silent success
        Assert.Contains(dataDir, stderr.ToString(), StringComparison.Ordinal); // the remaining path is named
        Assert.DoesNotContain("the server key is gone", stdout.ToString(), StringComparison.Ordinal);
        Assert.True(Directory.Exists(dataDir)); // the undeletable dir is still on disk
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Uninstall_parser_marks_an_explicit_data_dir()
    {
        // #443 approach step 1: an explicit --data is the purge target as given (DataDirExplicit), while a missing
        // --data leaves the flag false so --purge-data resolves the installed unit's data dir instead.
        var (withData, withError) = ServerInstallService.ParseUninstall(["uninstall-service", "--data", "/srv/idnet", "--purge-data"]);
        Assert.Null(withError);
        Assert.Equal("/srv/idnet", withData!.DataDir);
        Assert.True(withData.DataDirExplicit);

        var (withoutData, withoutError) = ServerInstallService.ParseUninstall(["uninstall-service", "--purge-data"]);
        Assert.Null(withoutError);
        Assert.Equal("/var/lib/idnet", withoutData!.DataDir);
        Assert.False(withoutData.DataDirExplicit); // not explicit → the unit's --data wins at purge time
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Parser_maps_every_flag_and_reads_the_token_from_stdin()
    {
        var args = new[]
        {
            "install-service", "--prefix", "/opt/bin", "--unit", "custom", "--run-as", "root", "--tcp", "7000", "--udp", "7001",
            "--data", "/srv/idnet", "--web-port", "9000", "--trust-proxy", "127.0.0.1", "--trust-proxy", "10.0.0.0/8",
            "--dl-dir", "/srv/dl", "--web-token-stdin", "--force", "--dry-run",
        };

        var (options, error) = ServerInstallService.ParseInstall(args, () => "tok\n");

        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal("/opt/bin", options!.Prefix);
        Assert.Equal("custom", options.Unit);
        Assert.Equal("root", options.RunAs);
        Assert.Equal(7000, options.TcpPort);
        Assert.Equal(7001, options.UdpPort);
        Assert.Equal("/srv/idnet", options.DataDir);
        Assert.Equal(9000, options.WebPort);
        Assert.Equal(["127.0.0.1", "10.0.0.0/8"], options.TrustProxy);
        Assert.Equal([ServerInstallService.LegacyFlagWarning("--dl-dir")], options.Warnings); // spec #461: accepted, value consumed, warned
        Assert.Equal("tok", options.WebToken);
        Assert.True(options.Force);
        Assert.True(options.DryRun);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Parser_handles_web_off_legacy_no_dl_and_rejects_bad_input()
    {
        var (off, error) = ServerInstallService.ParseInstall(["install-service", "--web-port", "off"], () => null);
        Assert.Null(error);
        Assert.Null(off!.WebPort);

        var (_, webHostGone) = ServerInstallService.ParseInstall(["install-service", "--web-host", "0.0.0.0"], () => null);
        Assert.Contains("unknown option '--web-host'", webHostGone!, StringComparison.Ordinal); // spec #236: no compatibility shim

        var (noDl, noDlError) = ServerInstallService.ParseInstall(["install-service", "--no-dl"], () => null);
        Assert.Null(noDlError);
        Assert.Equal([ServerInstallService.LegacyFlagWarning("--no-dl")], noDl!.Warnings); // spec #461: ignored with a warning

        var (defaults, _) = ServerInstallService.ParseInstall(["install-service"], () => null);
        Assert.Equal("root", defaults!.RunAs); // spec #461: root by default

        var (_, unknown) = ServerInstallService.ParseInstall(["install-service", "--bogus"], () => null);
        Assert.Contains("unknown option", unknown!, StringComparison.Ordinal);

        var (_, both) = ServerInstallService.ParseInstall(["install-service", "--web-token-stdin", "--web-token-file", "x"], () => "t");
        Assert.Contains("mutually exclusive", both!, StringComparison.Ordinal);

        var (_, empty) = ServerInstallService.ParseInstall(["install-service", "--web-token-stdin"], () => "");
        Assert.Contains("no token on stdin", empty!, StringComparison.Ordinal);

        var (_, badPort) = ServerInstallService.ParseInstall(["install-service", "--tcp", "abc"], () => null);
        Assert.Contains("--tcp needs a PORT", badPort!, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_token_with_quotes_and_backslashes_is_written_quoted()
    {
        // #441: systemd's env-file parser drops a backslash in an unquoted value and reads a leading quote as a quote
        // start, so a token holding those (or whitespace/backtick/dollar) is written double-quoted with exactly the
        // escapes the parser unescapes inside double quotes; a plain token stays byte-identical, unquoted.
        Assert.Equal("IDNET_WEB_TOKEN=plain\n", ServerInstallService.WebEnvLine("plain"));
        Assert.Equal("IDNET_WEB_TOKEN=\"tok\\\"en\\\\x y\"\n", ServerInstallService.WebEnvLine("tok\"en\\x y"));

        var code = await Service(new RecordingRunner()).InstallAsync(Options() with { WebToken = "tok\"en\\x y" }, new StringWriter(), new StringWriter());

        Assert.Equal(0, code);
        Assert.Equal("IDNET_WEB_TOKEN=\"tok\\\"en\\\\x y\"\n", File.ReadAllText(Path.Combine(_dir, "etc", "web.env")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Control_characters_in_paths_or_the_token_are_refused()
    {
        // #441: a control character would split the unit's Environment= line or the web.env assignment systemd reads —
        // exit 2 naming the option, nothing installed.
        var (dataOptions, dataError) = ServerInstallService.ParseInstall(["install-service", "--data", "/srv/id\nnet"], () => null);
        Assert.Null(dataOptions);
        Assert.Contains("--data must be a single line without control characters", dataError!, StringComparison.Ordinal);

        var (proxyOptions, proxyError) = ServerInstallService.ParseInstall(["install-service", "--trust-proxy", "10.0.0.\n1"], () => null);
        Assert.Null(proxyOptions);
        Assert.Contains("--trust-proxy must be a single line without control characters", proxyError!, StringComparison.Ordinal);

        var tokenFile = Path.Combine(_dir, "two-line-token");
        File.WriteAllText(tokenFile, "first\nsecond\n");
        var (fileOptions, fileError) = ServerInstallService.ParseInstall(["install-service", "--web-token-file", tokenFile], () => null);
        Assert.Null(fileOptions);
        Assert.Contains("--web-token-file must be a single line without control characters", fileError!, StringComparison.Ordinal);

        var (stdinOptions, stdinError) = ServerInstallService.ParseInstall(["install-service", "--web-token-stdin"], () => "tok\rline2");
        Assert.Null(stdinOptions);
        Assert.Contains("--web-token-stdin must be a single line without control characters", stdinError!, StringComparison.Ordinal);

        var stderr = new StringWriter();
        var exit = ServerInstallService.RunInstall(["install-service", "--data", "/srv/id\nnet"], new StringReader(""), new StringWriter(), stderr);
        Assert.Equal(2, exit); // the refusal is a parse failure: RunInstall answers before any write
        Assert.Contains("--data", stderr.ToString(), StringComparison.Ordinal);
    }
}
