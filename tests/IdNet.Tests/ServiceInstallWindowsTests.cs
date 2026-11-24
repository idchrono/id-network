using System.IO;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Windows;
using IdNet.Core.Install;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Windows side of the self-installing client (spec #215), proved off-Windows with temp dirs and a fake
/// <c>sc.exe</c> that carries the SCM's state: the argument file round-trips through the service's own
/// <see cref="ServiceArgs.Load"/>, the pinned <c>sc.exe create</c>/<c>failure</c>/<c>failureflag</c> argv, the stop →
/// replace → verified start that keeps <c>service-args.json</c> intact, the equal-version branch that ensures the
/// service is running (#304), the version guard and purge. The real-host SCM smoke stays on the manual-checks list.</summary>
[Collection("secret-acl")] // #277: swaps the process-wide WindowsSecretAcl.ApplierOverride — serializes with WindowsSecretAclTests
public class ServiceInstallWindowsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-install-win-").FullName;

    private static readonly Action<string> NoDrain = _ => { }; // the RoutingDrain default: a silent no-op keeps the host firewall untouched from tests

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

        public IReadOnlyList<string[]> Sc() =>
            Calls.Where(c => c.File == "sc.exe").Select(c => c.Args).ToList();
    }

    /// <summary>A fake SCM behind the recording runner: <c>sc.exe query</c> answers with sc.exe's real STATE line and
    /// the verbs move its state (<c>create</c> registers, <c>stop</c> parks, <c>start</c> brings it up), so the
    /// bounded STOPPED/RUNNING waits converge the way they do on a host instead of burning their whole attempt budget.
    /// <see cref="StartExitCode"/> answers a start with an SCM error code (1056 = <c>ERROR_SERVICE_ALREADY_RUNNING</c>)
    /// and <see cref="StartBringsItUp"/> = false is the start request that never comes up — the case #304 says must
    /// never be reported as success. Tests use it instead of touching a live SCM.</summary>
    private sealed class FakeScm
    {
        public bool Exists { get; set; }
        public bool Running { get; set; }
        public string? InstalledVersion { get; set; }
        public int StartExitCode { get; set; }
        public bool StartBringsItUp { get; set; } = true;
        public bool StopTakesItDown { get; set; } = true;

        public ProcessResult? Answer(string file, IReadOnlyList<string> args)
        {
            if (args.Contains("--version"))
            {
                return new ProcessResult(0, InstalledVersion is null ? "" : $"idnet-client-win v{InstalledVersion}\n", "");
            }

            if (file != "sc.exe" || args.Count == 0)
            {
                return null;
            }

            return args[0] switch
            {
                "query" => Exists
                    ? new ProcessResult(0, Running ? "STATE : 4  RUNNING" : "STATE : 1  STOPPED", "")
                    : new ProcessResult(1, "", "The specified service does not exist"),
                "create" => Register(),
                "start" => Start(),
                "stop" => Stop(),
                _ => new ProcessResult(0, "[SC] ChangeServiceConfig2 SUCCESS", ""),
            };
        }

        private ProcessResult Register()
        {
            Exists = true;
            return new ProcessResult(0, "[SC] CreateService SUCCESS", "");
        }

        private ProcessResult Start()
        {
            if (StartExitCode is 0 or 1056)
            {
                Running = StartBringsItUp; // 1056 is the SCM saying it is already up — same state as a 0 that lands
            }

            return StartExitCode == 0
                ? new ProcessResult(0, "\nSTART_PENDING\n", "")
                : new ProcessResult(StartExitCode, "", StartExitCode == 1056 ? "The service is already running." : "The service could not be started.");
        }

        private ProcessResult Stop()
        {
            if (StopTakesItDown)
            {
                Running = false;
            }

            return new ProcessResult(0, "", "");
        }
    }

    private static RecordingRunner ScmRunner(FakeScm scm) => new() { Respond = scm.Answer };

    private string Source()
    {
        var path = Path.Combine(_dir, "source", "idnet-client-win.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, "win-binary");
        }

        return path;
    }

    private string InstallDir()
    {
        var p = Path.Combine(_dir, "Program Files", "idnet");
        Directory.CreateDirectory(p);
        return p;
    }

    private WinPlatform Platform(RecordingRunner runner, string version = "2026.11.15.160000", Action<string>? routingDrain = null) => new()
    {
        InstallDirectoryOverride = InstallDir(),
        LocalSystemStateDirectoryOverride = Path.Combine(_dir, "local-system-state"),
        IsAdminProbe = () => true,
        ServiceRunner = runner,
        RoutingDrain = routingDrain ?? NoDrain, // #247: the uninstall's host-state drain stays a recorded no-op here too — no firewall tool is ever spawned from tests
        CurrentVersionProvider = () => version,
        ExecutablePathProvider = () => Source(),
        NativeSearchDirectoriesProvider = () => [], // isolate from the test host's own single-file layout
    };

    /// <summary>A host with no idnet service yet: <c>query</c> refuses until <c>create</c> registers it, and the
    /// verified start then brings it up (#304: the fake keeps the state the RUNNING probe looks for).</summary>
    private static RecordingRunner FreshRunner() => ScmRunner(new FakeScm());

    private static RecordingRunner ExistingRunner() => new();

    private string Target(string dir) => Path.Combine(dir, WinPlatform.InstalledName);

    [Fact]
    public async Task Dry_run_prints_the_sc_plan_and_writes_nothing()
    {
        var runner = new RecordingRunner(); // query exits 0 with no STATE line: the service is there but not running
        var platform = Platform(runner);
        var dir = InstallDir();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { DryRun = true }, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains(result.Lines, l => l.Contains("sc.exe create idnet-client-win binPath=", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.Contains("wintun.dll", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.Contains("sc.exe failure idnet-client-win reset= 86400", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.Contains("sc.exe start idnet-client-win", StringComparison.Ordinal)); // #304: the plan names the ensure-start step the probe says is needed
        Assert.Equal(["query"], runner.Sc().Select(c => c[0])); // the state comes from a read-only query — no writer is ever spawned for a dry run
        Assert.False(File.Exists(Target(dir)));
    }

    [Fact]
    public async Task Dry_run_of_a_running_service_names_no_start_step_and_still_writes_nothing()
    {
        var scm = new FakeScm { Exists = true, Running = true };
        var runner = ScmRunner(scm);
        var platform = Platform(runner);
        var dir = InstallDir();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { DryRun = true }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.DoesNotContain(result.Lines, l => l.Contains("sc.exe start", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.Contains("ensure-start: the probe says idnet-client-win is already running — no start step", StringComparison.Ordinal)); // #304: the line speaks about the ensure-start decision only, not the create lines beside it
        Assert.DoesNotContain(runner.Sc(), c => c[0] is "create" or "start" or "stop" or "delete");
        Assert.False(File.Exists(Target(dir)));
    }

    [Fact]
    public async Task Fresh_install_writes_the_args_file_and_registers_the_service()
    {
        var scm = new FakeScm(); // nothing installed yet
        var runner = ScmRunner(scm);
        var platform = Platform(runner);
        var dir = InstallDir();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { ExitNode = true, WebPort = 9000 }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("win-binary", File.ReadAllText(Target(dir)));
        Assert.Equal(["--exit-node", "--web", "9000"], ServiceArgs.Load(Path.Combine(dir, "service-args.json")));
        Assert.True(File.Exists(Path.Combine(dir, "web-token.txt")));
        Assert.Equal(0, new FileInfo(Path.Combine(dir, "web-token.txt")).Length);

        var sc = runner.Sc();
        var create = Assert.Single(sc, c => c[0] == "create");
        Assert.Equal(["create", "idnet-client-win", "binPath=", $"\"{Target(dir)}\" --service", "start=", "auto", "DisplayName=", "idnet mesh client"], create);
        Assert.Single(sc, c => c[0] == "failure" && c[2] == "reset=");
        Assert.Single(sc, c => c[0] == "failureflag" && c[1] == "idnet-client-win");
        Assert.Contains(sc, c => c[0] == "start" && c[1] == "idnet-client-win");
        Assert.Equal("query", sc[^1][0]); // #304: the last thing the install does is ask the SCM whether the service is up
        Assert.True(scm.Running); // ...and "installed ... and started" only prints once that says RUNNING
        Assert.Contains(result.Lines, l => l.Contains("LocalSystem", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Update_stops_replaces_and_starts_keeping_the_args_file()
    {
        var dir = InstallDir();
        var scm = new FakeScm { Exists = true, Running = true, InstalledVersion = "2026.11.14.000000" };
        var runner = ScmRunner(scm);
        var platform = Platform(runner);
        File.WriteAllText(Target(dir), "old-win");
        var pinned = """["--web","9001"]""";
        File.WriteAllText(Path.Combine(dir, "service-args.json"), pinned);

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("win-binary", File.ReadAllText(Target(dir)));
        Assert.Equal(pinned, File.ReadAllText(Path.Combine(dir, "service-args.json")));
        var verbs = runner.Sc().Select(c => c[0]).ToList();
        Assert.Equal(["query", "stop", "query", "start", "query"], verbs); // query = the STOPPED wait, then start + the RUNNING wait (#304)
        Assert.Contains(result.Lines, l => l.Contains("updated to v2026.11.15.160000", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Update_waits_for_the_scm_to_report_stopped_before_replacing()
    {
        var dir = InstallDir();
        File.WriteAllText(Target(dir), "old-win");
        File.WriteAllText(Path.Combine(dir, "service-args.json"), "[]");
        var scm = new FakeScm
        {
            Exists = true,
            Running = true,
            InstalledVersion = "2026.11.14.000000",
            StopTakesItDown = false, // the graceful teardown is slow: the SCM keeps answering RUNNING for a while
        };
        var runner = ScmRunner(scm);
        var platform = Platform(runner);
        platform.StopWaitAttempts = () => 5;
        platform.StopPause = () => { };

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);

        Assert.True(result.Ok, result.Error); // bounded: the wait ends at its deadline and the run reports what it did
        Assert.Contains(result.Lines, l => l.Contains("did not report STOPPED in time", StringComparison.Ordinal));
        Assert.Equal(["query", "stop", "query", "query", "query", "query", "query", "query", "start", "query"], runner.Sc().Select(c => c[0])); // never replace a running image: 5 polls + the verdict poll, then the verified start
    }

    [Fact]
    public async Task A_service_with_a_missing_args_file_is_repaired_instead_of_left_broken()
    {
        var dir = InstallDir();
        File.WriteAllText(Target(dir), "win-binary");
        var scm = new FakeScm { Exists = true, Running = false };
        var runner = ScmRunner(scm);
        var platform = Platform(runner);

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { WebPort = 9001 }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(["--web", "9001"], ServiceArgs.Load(Path.Combine(dir, "service-args.json")));
        var verbs = runner.Sc().Select(c => c[0]).ToList();
        Assert.DoesNotContain("create", verbs);
        Assert.Equal(["query", "failure", "failureflag", "start", "query"], verbs); // #304: the repair's start is verified by the RUNNING probe, so "repaired ... and started" is true
        Assert.True(scm.Running);
        Assert.Contains("repaired", result.Lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_secret_file_write_goes_through_the_acl_helper()
    {
        // #277: a plain write inherits the directory's Users-readable ACL — every first-install and repair write of
        // service-args.json / web-token.txt must end with WindowsSecretAcl.Apply (the real-ACL check is a Windows-host manual).
        var seen = new List<string>();
        WindowsSecretAcl.ApplierOverride = p => { seen.Add(p); return true; };
        try
        {
            var dir = InstallDir();
            var freshRunner = FreshRunner();
            Assert.True((await Platform(freshRunner).InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None)).Ok);

            var seenAfterFresh = seen.ToList();
            Assert.Contains(Path.Combine(dir, "service-args.json"), seenAfterFresh);
            Assert.Contains(Path.Combine(dir, "web-token.txt"), seenAfterFresh);

            seen.Clear();
            var dir2 = Path.Combine(_dir, "repair");
            Directory.CreateDirectory(dir2);
            File.WriteAllText(Path.Combine(dir2, WinPlatform.InstalledName), "win-binary"); // service installed, args file gone
            var repairRunner = ScmRunner(new FakeScm { Exists = true, Running = false });
            var repair = Platform(repairRunner);
            repair.InstallDirectoryOverride = dir2;
            Assert.True((await repair.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None)).Ok);

            Assert.Contains(Path.Combine(dir2, "service-args.json"), seen);
            Assert.Contains(Path.Combine(dir2, "web-token.txt"), seen);
        }
        finally
        {
            WindowsSecretAcl.ApplierOverride = null;
        }
    }

    [Fact]
    public async Task Fresh_install_copies_a_sibling_wintun_dll_beside_the_installed_exe()
    {
        var dir = InstallDir();
        var source = Source();
        var sibling = Path.Combine(Path.GetDirectoryName(source)!, "wintun.dll");
        File.WriteAllText(sibling, "wintun-binary");
        var platform = Platform(FreshRunner());

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("wintun-binary", File.ReadAllText(Path.Combine(dir, "wintun.dll")));
        Assert.Contains(result.Lines, l => l.Contains("wintun", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Fresh_install_copies_wintun_from_the_single_file_extraction_directory()
    {
        var dir = InstallDir();
        var extract = Path.Combine(_dir, "extract");
        Directory.CreateDirectory(extract);
        File.WriteAllText(Path.Combine(extract, "wintun.dll"), "extracted-wintun");
        var platform = Platform(FreshRunner());
        platform.NativeSearchDirectoriesProvider = () => [extract];

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("extracted-wintun", File.ReadAllText(Path.Combine(dir, "wintun.dll")));
    }

    [Fact]
    public async Task Update_refreshes_the_wintun_beside_the_exe()
    {
        var dir = InstallDir();
        File.WriteAllText(Target(dir), "old-win");
        File.WriteAllText(Path.Combine(dir, "service-args.json"), "[]");
        File.WriteAllText(Path.Combine(dir, "wintun.dll"), "old-wintun");
        var source = Source();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(source)!, "wintun.dll"), "new-wintun");
        var runner = ScmRunner(new FakeScm { Exists = true, Running = true, InstalledVersion = "2026.11.14.000000" });
        var platform = Platform(runner);

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("new-wintun", File.ReadAllText(Path.Combine(dir, "wintun.dll")));
    }

    [Fact]
    public async Task Same_version_and_a_running_service_is_a_true_no_op_and_a_downgrade_refuses()
    {
        var dir = InstallDir();
        File.WriteAllText(Target(dir), "old-win");
        File.WriteAllText(Path.Combine(dir, "service-args.json"), "[]");
        var scm = new FakeScm { Exists = true, Running = true, InstalledVersion = "2026.11.15.160000" };
        var runner = ScmRunner(scm);
        var platform = Platform(runner);

        var same = await platform.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);
        Assert.True(same.Ok, same.Error);
        Assert.Contains(same.Lines, l => l.Contains("already up to date (v2026.11.15.160000) — service is running", StringComparison.Ordinal));
        Assert.DoesNotContain(runner.Sc(), c => c[0] is "start" or "stop"); // #304: running is a no-op — the SCM is only read, never written
        Assert.Equal("old-win", File.ReadAllText(Target(dir)));

        var newerRunner = ScmRunner(new FakeScm { Exists = true, Running = true, InstalledVersion = "2026.12.01.000000" });
        var refused = await Platform(newerRunner).InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);
        Assert.False(refused.Ok);
        Assert.Contains("refusing to downgrade", refused.Error!, StringComparison.Ordinal);
        Assert.DoesNotContain(newerRunner.Sc(), c => c[0] == "stop");
    }

    [Fact]
    public async Task Same_version_with_the_service_down_starts_it_and_only_then_says_started_it()
    {
        // The incident's shape (#304): the artifact is current but the service is not up — the re-run has to bring it
        // up and only call it started once the SCM agrees.
        var dir = InstallDir();
        File.WriteAllText(Target(dir), "old-win");
        File.WriteAllText(Path.Combine(dir, "service-args.json"), "[]");
        var scm = new FakeScm { Exists = true, Running = false, InstalledVersion = "2026.11.15.160000" };
        var runner = ScmRunner(scm);
        var platform = Platform(runner);

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(["query", "query", "start", "query"], runner.Sc().Select(c => c[0])); // exists probe, state probe, start, the bounded RUNNING probe
        Assert.Contains(result.Lines, l => l.Contains("already up to date (v2026.11.15.160000) — service was not running; started it", StringComparison.Ordinal));
        Assert.Equal("old-win", File.ReadAllText(Target(dir))); // an in-place run still never rewrites the binary (#215)
    }

    [Fact]
    public async Task A_start_the_scm_answers_1056_already_running_counts_as_success()
    {
        var dir = InstallDir();
        File.WriteAllText(Target(dir), "old-win");
        File.WriteAllText(Path.Combine(dir, "service-args.json"), "[]");
        var scm = new FakeScm { Exists = true, Running = false, InstalledVersion = "2026.11.15.160000", StartExitCode = 1056 };
        var runner = ScmRunner(scm);
        var platform = Platform(runner);

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);

        Assert.True(result.Ok, result.Error); // 1056 = ERROR_SERVICE_ALREADY_RUNNING: the service is up, which is what the run wanted
        Assert.Equal(["query", "query", "start", "query"], runner.Sc().Select(c => c[0])); // the "already running" answer did not abort the verified start
        Assert.Contains(result.Lines, l => l.Contains("service was not running; started it", StringComparison.Ordinal));
        Assert.True(scm.Running);
    }

    [Fact]
    public async Task Same_version_with_a_service_that_never_comes_up_fails_with_the_manual_start_command()
    {
        var dir = InstallDir();
        File.WriteAllText(Target(dir), "old-win");
        File.WriteAllText(Path.Combine(dir, "service-args.json"), "[]");
        var scm = new FakeScm { Exists = true, Running = false, InstalledVersion = "2026.11.15.160000", StartBringsItUp = false };
        var runner = ScmRunner(scm);
        var platform = Platform(runner);
        platform.StartWaitAttempts = () => 2; // the bounded wait ends at its deadline — it never hangs (#245)
        platform.StartPause = () => { };

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("did not report RUNNING", result.Error!, StringComparison.Ordinal);
        Assert.Contains("sc.exe start idnet-client-win", result.Error!, StringComparison.Ordinal); // the command the operator runs by hand
    }

    [Fact]
    public async Task Update_prints_the_success_line_only_once_the_service_reports_running()
    {
        // The binary is already replaced by the time the start is asked for, so a service that stays down is a Fail
        // carrying the manual start — never an "updated to vX and restarted" line (#304).
        var dir = InstallDir();
        File.WriteAllText(Target(dir), "old-win");
        File.WriteAllText(Path.Combine(dir, "service-args.json"), "[]");
        var scm = new FakeScm { Exists = true, Running = true, InstalledVersion = "2026.11.14.000000", StartBringsItUp = false };
        var runner = ScmRunner(scm);
        var platform = Platform(runner);
        platform.StartWaitAttempts = () => 2;
        platform.StartPause = () => { };

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("sc.exe start idnet-client-win", result.Error!, StringComparison.Ordinal);
        Assert.Empty(result.Lines); // no "updated to v… and restarted …" line
        Assert.Equal("win-binary", File.ReadAllText(Target(dir))); // the new binary IS in place — the honest answer is the manual start
    }

    [Fact]
    public async Task First_install_that_cannot_bring_the_service_up_reports_the_manual_start_not_a_success_line()
    {
        var scm = new FakeScm { StartBringsItUp = false };
        var runner = ScmRunner(scm);
        var platform = Platform(runner);
        platform.StartWaitAttempts = () => 2;
        platform.StartPause = () => { };

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("sc.exe start idnet-client-win", result.Error!, StringComparison.Ordinal);
        Assert.Contains(runner.Sc(), c => c[0] == "create"); // the service IS registered — what failed is the verified start
    }

    [Fact]
    public async Task Non_admin_refuses_and_writes_nothing()
    {
        var runner = FreshRunner();
        var platform = Platform(runner);
        platform.IsAdminProbe = () => false;
        var dir = InstallDir();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions(), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("administrator", result.Error!, StringComparison.Ordinal);
        Assert.Empty(runner.Calls);
        Assert.False(File.Exists(Target(dir)));
    }

    [Fact]
    public async Task Uninstall_removes_the_service_and_keeps_state_unless_purged()
    {
        var dir = InstallDir();
        File.WriteAllText(Target(dir), "win-binary");
        File.WriteAllText(Path.Combine(dir, "service-args.json"), "[]");
        Directory.CreateDirectory(Path.Combine(_dir, "local-system-state"));
        var runner = new RecordingRunner();
        var platform = Platform(runner);

        var kept = await platform.UninstallServiceAsync(new ServiceUninstallOptions(), CancellationToken.None);
        Assert.True(kept.Ok, kept.Error);
        Assert.Contains(kept.Lines, l => l.Contains("drained the leak-guard block", StringComparison.Ordinal)); // #247: the runtime output reports the drain it just ran
        Assert.False(File.Exists(Target(dir)));
        Assert.False(File.Exists(Path.Combine(dir, "service-args.json")));
        Assert.True(Directory.Exists(Path.Combine(_dir, "local-system-state")));
        Assert.Equal(["stop", "query", "delete"], runner.Sc().Select(c => c[0])); // query = the bounded STOPPED wait

        Directory.CreateDirectory(Path.Combine(_dir, "local-system-state"));
        var purged = await platform.UninstallServiceAsync(new ServiceUninstallOptions { PurgeData = true }, CancellationToken.None);
        Assert.True(purged.Ok, purged.Error);
        Assert.False(Directory.Exists(Path.Combine(_dir, "local-system-state")));
    }

    [Fact]
    public async Task Uninstall_drains_guard_state_after_the_stop_and_before_the_deletes()
    {
        // AC3: uninstall after a crash with the guard armed clears the profile block BEFORE deleting the binary —
        // the recorded seam proves the order: after sc stop (+ the STOPPED wait), before sc delete and the file
        // deletes — and records what the seam saw: the guard snapshot path inside the SERVICE (LocalSystem) state
        // dir, where the crashed guarded service left it — not the elevated user's own dir, which would leave the
        // service's block standing after the drain deleted the guard's allow rules.
        var dir = InstallDir();
        File.WriteAllText(Target(dir), "win-binary");
        var serviceState = Path.Combine(_dir, "local-system-state");
        Directory.CreateDirectory(serviceState);
        File.WriteAllText(Path.Combine(serviceState, "leak-guard.json"), """{"FirewallPolicy":"BlockInbound,AllowOutbound"}""");
        var runner = new RecordingRunner();
        var steps = new List<string>();
        var seenServiceSnapshots = new List<string>();
        var binaryThereAtDrain = false;
        var platform = Platform(runner, routingDrain: serviceGuardStatePath =>
        {
            steps.Add("drain");
            steps.AddRange(runner.Sc().Select(c => c[0]));
            binaryThereAtDrain = File.Exists(Target(dir));
            seenServiceSnapshots.Add(serviceGuardStatePath);
        });

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions(), CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.True(binaryThereAtDrain); // the drain runs while the only tool that could clear the block still exists
        Assert.Equal(["drain", "stop", "query"], steps); // after the stop + STOPPED query, before sc delete
        Assert.Equal(["stop", "query", "delete"], runner.Sc().Select(c => c[0]));
        Assert.Equal([Path.Combine(serviceState, "leak-guard.json")], seenServiceSnapshots); // one drain, pointed at the service's snapshot
        Assert.False(File.Exists(Target(dir)));
    }

    [Fact]
    public async Task Uninstall_dry_run_plans_the_guard_drain_and_writes_nothing()
    {
        var dir = InstallDir();
        var runner = new RecordingRunner();
        var platform = Platform(runner);

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions { DryRun = true }, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains(result.Lines, l => l.Contains("cleanup-routing", StringComparison.Ordinal) && l.Contains("guard", StringComparison.Ordinal));
        var lines = result.Lines.ToList();
        var drainAt = lines.FindIndex(l => l.Contains("cleanup-routing", StringComparison.Ordinal));
        var deleteAt = lines.FindIndex(l => l.Contains("sc.exe delete", StringComparison.Ordinal));
        Assert.True(drainAt >= 0 && drainAt < deleteAt); // the plan lists the drain where it runs: after the stop, before sc delete
        Assert.Empty(runner.Calls);
        Assert.False(File.Exists(Target(dir)));
    }

    // ---- #277: the service-args artifact loses its one-time --config after the first import -----------------------

    [Fact]
    public void Scrubbing_bootstrap_args_drops_the_one_time_config_pair_and_rewrites_under_the_acl()
    {
        var platform = Platform(ExistingRunner());
        var path = Path.Combine(InstallDir(), "service-args.json");
        ServiceArgs.Save(path, ["--service", "--config", "https://s.example.test/j/tokenish", "--web", "off"]);

        var applied = new List<string>();
        WindowsSecretAcl.ApplierOverride = p => { applied.Add(p); return true; };
        try
        {
            platform.ScrubBootstrapArgs(); // what the service does after the first successful bootstrap import (#277)
        }
        finally
        {
            WindowsSecretAcl.ApplierOverride = null;
        }

        Assert.Equal(["--service", "--web", "off"], ServiceArgs.Load(path));
        Assert.DoesNotContain("--config", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Equal([path], applied); // the rewrite went out through the same SYSTEM + Administrators helper

        platform.ScrubBootstrapArgs(); // idempotent: nothing left to drop, nothing rewritten
        Assert.Single(applied);
    }

    [Fact]
    public void Scrubbing_a_missing_or_unreadable_artifact_stays_silent()
    {
        var platform = Platform(ExistingRunner()); // nothing was installed into the overridden dir — no service-args.json
        platform.ScrubBootstrapArgs(); // best effort by contract: no throw, no writes (#277)

        var junk = Path.Combine(InstallDir(), "service-args.json");
        File.WriteAllText(junk, "{ not json"); // even an unreadable artifact must not take the service down
        platform.ScrubBootstrapArgs();
        Assert.Equal("{ not json", File.ReadAllText(junk)); // left exactly as found
    }
}
