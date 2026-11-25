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

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
        {
            Calls.Add((fileName, [.. args]));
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
        DownloadsDir = Path.Combine(_dir, "downloads"),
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
        };
    }

    [Fact]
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

    [Fact]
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
        Assert.Contains("iptables", uninstallText, StringComparison.Ordinal);
        Assert.Contains("IDFWD", uninstallText, StringComparison.Ordinal);
        Assert.True(File.Exists(DropInPath())); // --dry-run writes (and deletes) nothing
        Assert.Empty(runner.Calls);
    }

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
    public async Task Fresh_install_creates_the_user_dirs_env_file_and_unit()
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

        var code = await service.InstallAsync(Options() with { WebToken = "s3cret" }, stdout, stderr);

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
        Assert.Contains("Environment=IDNET_DL=1", unit, StringComparison.Ordinal);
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
        Assert.True(Directory.Exists(Path.Combine(_dir, "downloads")));
        Assert.Equal(["daemon-reload", "enable", "is-active"], runner.Calls.Where(c => c.File == "systemctl").Select(c => c.Args[0]));
    }

    [Fact]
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

    [Fact]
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

    [Fact]
    public async Task Unit_renders_web_port_and_the_trust_proxy_env_without_the_removed_execstart_flags()
    {
        // Spec #236 ExecStart shape: boot values only (--tcp/--udp/--data/--web-port); the trust list rides the
        // IDNET_WEB_TRUST_PROXY env, downloads ride IDNET_DL/IDNET_DL_DIR — never per-entry --web-trust-proxy args.
        var service = Service(new RecordingRunner());

        var code = await service.InstallAsync(
            Options() with { WebPort = 9000, TrustProxy = ["127.0.0.1", "10.0.0.0/8"] },
            new StringWriter(), new StringWriter());

        Assert.Equal(0, code);
        var unit = File.ReadAllText(UnitPath());
        Assert.Contains("--web-port 9000", unit, StringComparison.Ordinal);
        Assert.Contains("Environment=IDNET_WEB_TRUST_PROXY=127.0.0.1,10.0.0.0/8", unit, StringComparison.Ordinal);
        Assert.Contains("Environment=IDNET_DL=1", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("--web-host", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("--web-trust-proxy", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("--dl", unit, StringComparison.Ordinal);
    }

    [Fact]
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
        Assert.Contains("User=idnet\n", rewritten, StringComparison.Ordinal); // the rest of the unit renders as before
        Assert.Contains(runner.Calls, c => c.File == "systemctl" && c.Args[0] == "daemon-reload");
        Assert.Contains(runner.Calls, c => c.File == "systemctl" && c.Args[0] == "restart" && c.Args[1] == "idnet-server.service");
    }

    [Fact]
    public async Task Wait_active_really_polls_until_the_unit_reports_active()
    {
        var isActiveCalls = 0;
        var runner = new RecordingRunner
        {
            Respond = (file, args) =>
            {
                if (file == "systemctl" && args.Count > 0 && args[0] == "is-active")
                {
                    isActiveCalls++;
                    return new ProcessResult(1, "inactive", "");
                }

                return new ProcessResult(0, "", "");
            },
        };
        var service = Service(runner);

        var code = await service.InstallAsync(Options(), new StringWriter(), new StringWriter());

        Assert.Equal(0, code); // a slow start is not an install failure
        Assert.Equal(10, isActiveCalls); // bounded polling, not a single best-effort probe
    }

    [Fact]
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

    [Fact]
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

    [Fact]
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
        Assert.Equal("/srv/dl", options.DownloadsDir);
        Assert.Equal("tok", options.WebToken);
        Assert.True(options.Force);
        Assert.True(options.DryRun);
    }

    [Fact]
    public void Parser_handles_web_off_no_dl_and_rejects_bad_input()
    {
        var (off, error) = ServerInstallService.ParseInstall(["install-service", "--web-port", "off"], () => null);
        Assert.Null(error);
        Assert.Null(off!.WebPort);

        var (_, webHostGone) = ServerInstallService.ParseInstall(["install-service", "--web-host", "0.0.0.0"], () => null);
        Assert.Contains("unknown option '--web-host'", webHostGone!, StringComparison.Ordinal); // spec #236: no compatibility shim

        var (noDl, noDlError) = ServerInstallService.ParseInstall(["install-service", "--no-dl"], () => null);
        Assert.Null(noDlError);
        Assert.False(noDl!.DownloadsEnabled);

        var (_, unknown) = ServerInstallService.ParseInstall(["install-service", "--bogus"], () => null);
        Assert.Contains("unknown option", unknown!, StringComparison.Ordinal);

        var (_, both) = ServerInstallService.ParseInstall(["install-service", "--web-token-stdin", "--web-token-file", "x"], () => "t");
        Assert.Contains("mutually exclusive", both!, StringComparison.Ordinal);

        var (_, empty) = ServerInstallService.ParseInstall(["install-service", "--web-token-stdin"], () => "");
        Assert.Contains("no token on stdin", empty!, StringComparison.Ordinal);

        var (_, badPort) = ServerInstallService.ParseInstall(["install-service", "--tcp", "abc"], () => null);
        Assert.Contains("--tcp needs a PORT", badPort!, StringComparison.Ordinal);
    }
}
