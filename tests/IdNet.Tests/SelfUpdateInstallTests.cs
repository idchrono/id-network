using System.Globalization;
using System.IO;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Mac;
using IdNet.Client.Platform;
using IdNet.Client.Updates;
using IdNet.Client.Windows;
using Xunit;

namespace IdNet.Tests;

/// <summary>The self-update install + restart half (plan client-auto-update), verified without root and without ever restarting anything: the shared executable-path / leftover-cleanup logic, each platform's PURE restart planner (unit active → service manager vs not → re-exec with this process's own args — asserted through the documented seams ExecutablePathProvider / *ActiveProbe / RestartRunner), and real file operations against throwaway temp dirs only. A non-writable install path must yield an actionable error string, never a crash; real-machine self-update + restart stays on the manual-checks list.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class SelfUpdateInstallTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-selfupdate-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    // ---- shared: executable resolution + startup leftover cleanup ----------------------------------------------

    [Fact]
    public void Current_Executable_Path_Is_The_Running_Binary()
    {
        var exe = SelfInstall.CurrentExecutablePath();

        Assert.NotNull(exe);
        Assert.True(File.Exists(exe!)); // Environment.ProcessPath — the apphost itself, not a single-file extraction dir (see its docs)
    }

    [Fact]
    public void Cleanup_Leftovers_Removes_A_Crashed_Attempt_And_Ignores_The_Binary()
    {
        var exe = Path.Combine(_dir, "idnet-client-linux");
        File.WriteAllBytes(exe, new byte[] { 1, 2, 3 });
        File.WriteAllBytes(exe + ".new", new byte[] { 9 }); // a crashed write-new + rename leaves this behind (Linux/macOS)
        File.WriteAllBytes(exe + ".old", new byte[] { 8 }); // ...and a crashed Windows rename-aside leaves this

        SelfInstall.CleanupLeftovers(exe);

        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(exe)); // the installed binary itself is untouched
        Assert.False(File.Exists(exe + ".new"));
        Assert.False(File.Exists(exe + ".old"));
    }

    [Fact]
    public void Cleanup_Leftovers_Is_Quiet_When_Nothing_Was_Left()
    {
        SelfInstall.CleanupLeftovers(Path.Combine(_dir, "never-installed")); // absence is the normal case — no throw
        SelfInstall.CleanupLeftovers(null);                                 // exotic hosts without a resolvable exe — still quiet (startup must not fail on it)
    }

    [Fact]
    public void Own_Arguments_Are_This_Process_Args_Minus_The_Binary() =>
        Assert.Equal(Environment.GetCommandLineArgs().Skip(1).ToArray(), SelfInstall.OwnArguments()); // what a re-exec passes to the new binary so it comes back doing exactly this one's job

    // ---- the relaunch hand-over (issue #417): the child learns the old PID and waits for it -------------------------

    [Fact]
    public void Reexec_Start_Info_Hands_The_Child_The_Parent_Pid()
    {
        var args = new[] { "--config", "/etc/idnet/office.json" };

        var psi = SelfInstall.ReexecStartInfo(SelfRestart.Reexec("/usr/local/bin/idnet-client-linux", args));

        Assert.Equal("/usr/local/bin/idnet-client-linux", psi.FileName);
        Assert.Equal(args, psi.ArgumentList);                                      // exactly the planned args, in order — no quoting surprises
        Assert.False(psi.UseShellExecute);                                         // a direct spawn, not a shell launch
        Assert.Equal(Environment.ProcessId.ToString(CultureInfo.InvariantCulture), psi.EnvironmentVariables[SelfInstall.ReexecParentPidVariable]); // the child waits for THIS process to exit before it binds the single-instance channel
    }

    [Fact]
    public void Relaunch_Waits_Only_For_An_Announced_Parent()
    {
        var selfPid = Environment.ProcessId;
        var bound = TimeSpan.FromSeconds(30);
        var waited = new List<(int Pid, TimeSpan Bound)>();
        bool Wait(int pid, TimeSpan b) { waited.Add((pid, b)); return true; } // the wait seam — no real process is ever waited on

        Environment.SetEnvironmentVariable(SelfInstall.ReexecParentPidVariable, "4242"); // the announcement a relaunched child would see
        try
        {
            SelfInstall.WaitForReexecParent("4242", selfPid, bound, Wait);

            Assert.Equal([(4242, bound)], waited);                                              // it waits for the announced PID, with the given bound...
            Assert.Null(Environment.GetEnvironmentVariable(SelfInstall.ReexecParentPidVariable)); // ...and consumes the announcement, so a browser or tool this client launches later does not inherit it
        }
        finally { Environment.SetEnvironmentVariable(SelfInstall.ReexecParentPidVariable, null); }

        foreach (var noise in new string?[] { null, "not-a-pid", "0", "-5", selfPid.ToString(CultureInfo.InvariantCulture) })
        {
            SelfInstall.WaitForReexecParent(noise, selfPid, bound, Wait); // absent / not a PID / not positive / this process's own PID
        }
        Assert.Single(waited); // none of them waits
    }

    [Fact]
    public void Relaunch_Starts_Anyway_When_The_Parent_Outlives_The_Bound() // the bound expiry: the old instance is STILL up after the bound — the child says so and binds anyway, it never throws and never keeps waiting
    {
        var selfPid = Environment.ProcessId;
        var bound = TimeSpan.FromSeconds(30);
        var waited = new List<(int Pid, TimeSpan Bound)>();
        bool Wait(int pid, TimeSpan b) { waited.Add((pid, b)); return false; } // the wait seam answers "did not exit within the bound" — no real process is ever waited on

        Environment.SetEnvironmentVariable(SelfInstall.ReexecParentPidVariable, "4242"); // the announcement a relaunched child would see
        try
        {
            var ex = Record.Exception(() => SelfInstall.WaitForReexecParent("4242", selfPid, bound, Wait));

            Assert.Null(ex);                                                                      // expiring is log-only: the child starts anyway instead of dying "already running" with no client left
            Assert.Equal([(4242, bound)], waited);                                              // ...and it waits exactly ONCE for the announced PID with the given bound — no retry, no longer wait
            Assert.Null(Environment.GetEnvironmentVariable(SelfInstall.ReexecParentPidVariable)); // the announcement is consumed even on expiry, as on success
            Assert.Contains(AppLog.Entries(), e => e.Level == IdNet.Core.Logging.LogLevel.Warn && e.Message.StartsWith("self-update: the previous instance (pid 4242) is still running after", StringComparison.Ordinal)); // the Warn the expiry takes
        }
        finally { Environment.SetEnvironmentVariable(SelfInstall.ReexecParentPidVariable, null); }
    }

    [Fact]
    public void Public_Wait_Reads_The_Announcement_From_The_Environment_And_No_Ops_Without_One() // the env-read wiring of the public overload: everything it decides comes out of IDNET_REEXEC_PARENT_PID, and a start without one is the pre-#417 no-op
    {
        var variable = SelfInstall.ReexecParentPidVariable;
        var saved = Environment.GetEnvironmentVariable(variable);
        var bound = TimeSpan.FromMilliseconds(1); // never reached below — every case has nothing to wait for, so a regression that waited would cost 1 ms instead of hanging the run

        try
        {
            Environment.SetEnvironmentVariable(variable, null); // a plain start: no announcement in the environment at all
            Assert.Null(Record.Exception(() => SelfInstall.WaitForReexecParent(bound)));
            Assert.Null(Environment.GetEnvironmentVariable(variable));

            foreach (var noise in new[] { "not-a-pid", "0", "-5" })
            {
                Environment.SetEnvironmentVariable(variable, noise); // an announcement that names no process to wait for
                Assert.Null(Record.Exception(() => SelfInstall.WaitForReexecParent(bound))); // read from the environment, consumed, never a wait
                Assert.Null(Environment.GetEnvironmentVariable(variable));                   // ...even when there is nothing to wait for
            }
        }
        finally { Environment.SetEnvironmentVariable(variable, saved); } // the process environment goes back exactly as found — never leak an announcement into a later test
    }

    // ---- Android refusal seam (plan android-web-ui-parity task 01) — pinned without a device ----------------------

    [Fact]
    public void Android_Reports_Self_Update_Unsupported_Otherwise_Null()
    {
        var reason = SelfInstall.UnsupportedReasonFor(true);

        Assert.NotNull(reason); // actionable, names where APK updates actually go instead of a bare "no"
        Assert.Contains("package manager", reason);
        Assert.Null(SelfInstall.UnsupportedReasonFor(false)); // Linux/macOS/Windows keep their in-place installers
    }

    [Fact]
    public void UnsupportedReason_Mirrors_The_Current_Os_And_Desktop_Replacement_Still_Runs()
    {
        Assert.Equal(SelfInstall.UnsupportedReasonFor(OperatingSystem.IsAndroid()), SelfInstall.UnsupportedReason);

        if (SelfInstall.UnsupportedReason is not null)
        {
            return; // an actual Android host: ReplaceExecutable must refuse with that reason rather than touch files
        }

        var staged = Path.Combine(_dir, "staged");
        var target = Path.Combine(_dir, "idnet-client-x");
        File.WriteAllBytes(staged, new byte[] { 7 });
        Assert.Null(SelfInstall.ReplaceExecutable(staged, target)); // the guard never fires on desktop — the normal rename path still succeeds
        Assert.True(File.Exists(target));
    }

    [Fact]
    public void No_Platform_Refuses_The_Self_Update_By_Name()
    {
        var ex = Record.Exception(() => { NoClientPlatform.Instance.InstallSelfUpdateAsync("/tmp/staged", CancellationToken.None); }); // the refusal is synchronous (the body throws before a task exists) — like its other kernel-touching members; Assert.Throws would misread that as async

        Assert.IsType<PlatformNotSupportedException>(ex);
    }

    // ---- Linux: restart plan construction (pure — no systemctl in CI) -------------------------------------------

    [Fact]
    public void Service_Unit_Is_Derived_From_The_Binary_Name() =>
        Assert.Equal("idnet-client-linux.service", LinuxPlatform.ServiceUnitFor("/usr/local/bin/idnet-client-linux")); // the product installer's default desktop install; a custom --unit NAME simply fails is-active and takes the re-exec branch

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Restart_Plan_Follows_The_Unit_Active_State(bool unitActive)
    {
        var plan = LinuxPlatform.PlanSelfRestart("/usr/local/bin/idnet-client-linux", ["--config", "/etc/idnet/office.json"], unitActive);

        if (unitActive)
        {
            Assert.True(plan.ViaService);
            Assert.Equal("idnet-client-linux.service", plan.ServiceName); // systemctl restart <basename>.service — the installer's default naming
        }
        else
        {
            Assert.False(plan.ViaService);
            Assert.Null(plan.ServiceName);
            Assert.Equal(["--config", "/etc/idnet/office.json"], plan.Args); // re-exec self with exactly this process's args (env inherited by the spawn)
        }
    }

    [Fact]
    public async Task Install_Replaces_The_Binary_And_Restarts_Via_Systemd_When_Active() // real file ops on a throwaway dir; the restart is recorded through the seam — nothing actually runs in CI
    {
        var exe = Path.Combine(_dir, "idnet-client-linux");
        File.WriteAllBytes(exe, new byte[] { 1 });
        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2, 3 });

        SelfRestart? plan = null; // captured by the injected runner — CI never restarts anything
        var platform = new LinuxPlatform
        {
            ExecutablePathProvider = () => exe,
            UnitActiveProbe = _ => true, // unit active → systemctl branch (the real probe would run `systemctl is-active --quiet <unit>`)
            RestartRunner = p => { plan = p; return null; },
        };

        var err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);

        Assert.Null(err);
        Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(exe)); // the staged artifact is now the installed binary...
        Assert.False(File.Exists(exe + ".new"));                  // ...and no .new survived (rename-over consumed it)
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) // exactly 0755 — a non-executable update would be worse than none (SetUnixFileMode is Unix-only, so the check goes with it)
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute, File.GetUnixFileMode(exe));
        }

        Assert.NotNull(plan);
        Assert.True(plan!.ViaService);
        Assert.Equal("idnet-client-linux.service", plan.ServiceName); // named after the binary — what the product installer installs by default
    }

    [Fact]
    public async Task Install_Reexecs_With_Own_Args_When_No_Unit_Is_Active()
    {
        var exe = Path.Combine(_dir, "idnet-client-linux");
        File.WriteAllBytes(exe, new byte[] { 1 });
        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2 });

        SelfRestart? plan = null; // captured by the injected runner — CI never restarts anything
        var platform = new LinuxPlatform
        {
            ExecutablePathProvider = () => exe,
            UnitActiveProbe = _ => false, // no active unit (interactive run) → re-exec branch
            RestartRunner = p => { plan = p; return null; },
        };

        var err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);

        Assert.Null(err);
        Assert.NotNull(plan);
        Assert.False(plan!.ViaService);
        Assert.Equal(SelfInstall.OwnArguments(), plan.Args); // exactly this process's args — the new binary comes back doing what we were told to do (env inherited)
    }

    [Fact]
    public async Task Non_Writable_Install_Path_Returns_An_Actionable_Error() // real file ops on a throwaway dir only — never the running binary; needs an unprivileged Unix process (a read-only temp dir), skips itself when elevated or off-Unix
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) { return; } // read-only-dir simulation is Unix-only — the error contract itself is shared (SelfInstall.CannotWriteError) and exercised on Linux CI

        var installDir = Path.Combine(_dir, "ro");
        Directory.CreateDirectory(installDir);
        var exe = Path.Combine(installDir, "idnet-client-linux"); // a fake installed binary — ExecutablePathProvider aims the platform at it
        File.WriteAllBytes(exe, new byte[] { 1, 2, 3 });

        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 4, 5, 6 });

        new DirectoryInfo(installDir).UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserExecute; // 0r-x: the write-new step must fail with access denied... (directories take it via the DirectoryInfo.UnixFileMode property)
        var privileged = false;
        try { File.WriteAllBytes(Path.Combine(installDir, "probe"), new byte[] { 0 }); privileged = true; } catch (UnauthorizedAccessException) { /* expected — we cannot write here */ }

        string? err;
        try
        {
            if (privileged) { return; } // running with elevated privileges — a read-only dir is not non-writable for this process (Linux CI runs unprivileged, so the real assertions do run there)
            var platform = new LinuxPlatform { ExecutablePathProvider = () => exe }; // no runner injected: the error must come BEFORE any restart step, so nothing can run anyway
            err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);
        }
        finally { new DirectoryInfo(installDir).UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute; } // restore so Dispose can clean up

        Assert.NotNull(err);
        Assert.Contains("cannot write", err!);   // names the failure...
        Assert.Contains(exe, err);               // ...at this exact path...
        Assert.Contains("/releases/latest", err);      // ...and points at the manual fallback (the latest GitHub release) — an actionable error, not a crash
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(exe)); // the installed binary is untouched
        Assert.False(File.Exists(exe + ".new")); // no partial artifact left behind
    }

    [Fact]
    public async Task Missing_Staged_Artifact_Is_An_Actionable_Error_Not_A_Crash()
    {
        var exe = Path.Combine(_dir, "idnet-client-linux");
        File.WriteAllBytes(exe, new byte[] { 1 });

        var platform = new LinuxPlatform { ExecutablePathProvider = () => exe }; // no runner injected: the error must come BEFORE any restart step

        var err = await platform.InstallSelfUpdateAsync(Path.Combine(_dir, "gone"), CancellationToken.None);

        Assert.NotNull(err);
        Assert.Contains("missing", err!);
        Assert.Contains("/releases/latest", err); // manual fallback stays available
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(exe)); // the installed binary is untouched
    }

    [Fact]
    public void Cancellation_Before_The_First_Destructive_Step_Propagates_And_Touches_Nothing()
    {
        var exe = Path.Combine(_dir, "idnet-client-linux");
        File.WriteAllBytes(exe, new byte[] { 1 });

        var platform = new LinuxPlatform { ExecutablePathProvider = () => exe }; // no runner injected: a cancelled run must not reach the restart step at all

        Assert.Throws<OperationCanceledException>(() => platform.InstallSelfUpdateAsync(Path.Combine(_dir, "staged"), new CancellationToken(canceled: true)).GetAwaiter().GetResult());
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(exe)); // untouched — cancellation is honored before any destructive step (same contract as UpdateService.DownloadAsync)
    }

    [Fact]
    public async Task Unresolvable_Target_Path_Is_An_Actionable_Error_Before_Anything_Is_Touched() // the install target is this process's own exe; when it cannot be resolved (or no longer exists) the run must refuse with the manual-fallback pointer, not aim a rename at nothing
    {
        var missing = Path.Combine(_dir, "no-such-binary");

        SelfRestart? plan = null; // a refused install must never reach a restart step
        var platform = new LinuxPlatform
        {
            ExecutablePathProvider = () => missing, // resolution yields a path that is not an existing file — same guard on all three platforms
            RestartRunner = p => { plan = p; return null; },
        };

        var err = await platform.InstallSelfUpdateAsync(Path.Combine(_dir, "staged"), CancellationToken.None);

        Assert.NotNull(err);
        Assert.Contains("executable path", err!); // names what went wrong...
        Assert.Contains("/releases/latest", err);       // ...and points at the manual fallback — actionable, never a crash
        Assert.False(File.Exists(missing));       // nothing was created or replaced
        Assert.Null(plan);
    }

    // ---- macOS: label + kickstart construction (pure) and the shared replace mechanics ---------------------------

    [Fact]
    public void Launch_Daemon_Label_Follows_The_Installer_Script() =>
        Assert.Equal("network.idnet.mac", MacPlatform.LaunchDaemonLabel); // the product installer installs the daemon under exactly this label — kickstart must address it or restart a ghost

    [Fact]
    public void Kickstart_Command_Kills_And_Restarts_The_System_Daemon() =>
        Assert.Equal("kickstart -k system/network.idnet.mac", MacPlatform.KickstartCommand(MacPlatform.LaunchDaemonLabel)); // launchctl arguments: kill the running job (SIGTERM → our graceful handler) and start it again from the plist

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Mac_Restart_Plan_Follows_The_Daemon_Active_State(bool daemonActive)
    {
        var plan = MacPlatform.PlanSelfRestart("/usr/local/bin/idnet-client-mac", ["--config", "/etc/idnet/office.json"], daemonActive);

        if (daemonActive)
        {
            Assert.True(plan.ViaService);
            Assert.Equal("network.idnet.mac", plan.ServiceName); // launchctl kickstart -k system/<label> — the installer's label convention
        }
        else
        {
            Assert.False(plan.ViaService);
            Assert.Null(plan.ServiceName);
            Assert.Equal(["--config", "/etc/idnet/office.json"], plan.Args); // re-exec self with exactly this process's args (env inherited by the spawn)
        }
    }

    [Fact]
    public async Task Mac_Install_Replaces_At_The_Target_And_Plans_Kickstart() // real file ops on a throwaway dir; the replace mechanics are OS-neutral, so they run off-macOS too — restart recorded through the seam
    {
        var exe = Path.Combine(_dir, "idnet-client-mac");
        File.WriteAllBytes(exe, new byte[] { 1 });
        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2, 3 });

        SelfRestart? plan = null; // captured by the injected runner — CI never restarts anything
        var platform = new MacPlatform
        {
            ExecutablePathProvider = () => exe,
            DaemonActiveProbe = _ => true, // daemon loaded → kickstart branch (the real probe would run `launchctl print system/<label>`)
            RestartRunner = p => { plan = p; return null; },
        };

        var err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);

        Assert.Null(err);
        Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(exe)); // write-new + rename-over at the install path...
        Assert.False(File.Exists(exe + ".new"));                  // ...with no .new surviving (see SelfInstall.ReplaceExecutable)
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) // exactly 0755 — a non-executable update would be worse than none (SetUnixFileMode is Unix-only, so the check goes with it)
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute, File.GetUnixFileMode(exe));
        }

        Assert.NotNull(plan);
        Assert.True(plan!.ViaService);
        Assert.Equal("network.idnet.mac", plan.ServiceName);
    }

    // ---- Windows: rename-aside replace + service/relaunch plan ----------------------------------------------------

    [Fact]
    public void Old_Path_Parks_The_Running_Exe_Aside() =>
        Assert.Equal(@"C:\Program Files\idnet\idnet-client-win.exe.old", WinPlatform.OldPathFor(@"C:\Program Files\idnet\idnet-client-win.exe")); // cleaned at the next start by SelfInstall.CleanupLeftovers

    [Fact]
    public void Sc_Query_Parse_Recognizes_A_Running_Service()
    {
        Assert.True(WinPlatform.ServiceRunningFromQuery("SERVICE_NAME:   idnet-client-win : RUNNING\n        TYPE :   10 WIN32_OWN_PROCESS\n        PID :    4242\n        STATE :   4 : RUNNING (STOPPABLE|NOT_PAUSABLE|ACCEPTS_SHUTDOWN)\n"));
        Assert.False(WinPlatform.ServiceRunningFromQuery("SERVICE_NAME:   idnet-client-win : STOPPED\n        TYPE :   10 WIN32_OWN_PROCESS\n        PID :    0\n        STATE :   1 : STOPPED\n")); // stopped / not installed → relaunch branch
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Win_Restart_Plan_Follows_The_Service_State(bool serviceRunning)
    {
        var plan = WinPlatform.PlanSelfRestart(@"C:\Program Files\idnet\idnet-client-win.exe", ["--config", @"C:\etc\idnet\office.json"], serviceRunning);

        if (serviceRunning)
        {
            Assert.True(plan.ViaService);
            Assert.Equal("idnet-client-win", plan.ServiceName); // the LocalSystem service the product installer registers — stop/start brings the new binary up
        }
        else
        {
            Assert.False(plan.ViaService);
            Assert.Null(plan.ServiceName);
            Assert.Equal(["--config", @"C:\etc\idnet\office.json"], plan.Args); // interactive relaunch with exactly this process's args (env inherited by the spawn)
        }
    }

    [Fact]
    public async Task Win_Install_Renames_Aside_Copies_Under_The_Original_Name_And_Plans_The_Service_Restart() // real file ops on a throwaway dir; the rename-aside mechanics are OS-neutral, so they run off-Windows too — restart recorded through the seam
    {
        var exe = Path.Combine(_dir, "idnet-client-win.exe");
        File.WriteAllBytes(exe, new byte[] { 1 }); // a fake running image (the real one is never touched)
        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2, 3 });

        SelfRestart? plan = null; // captured by the injected runner — CI never restarts anything
        var platform = new WinPlatform
        {
            ExecutablePathProvider = () => exe,
            ServiceRunningProbe = () => true, // service running → sc.exe stop/start branch (the real probe would run `sc.exe query idnet-client-win`)
            RestartRunner = p => { plan = p; return null; },
        };

        var err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);

        Assert.Null(err);
        Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(exe));          // the new binary under the original name...
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(WinPlatform.OldPathFor(exe))); // ...with the old one parked aside for next-start cleanup — a crash between copy and restart leaves an OLD binary, never an empty install path

        Assert.NotNull(plan);
        Assert.True(plan!.ViaService);
        Assert.Equal("idnet-client-win", plan.ServiceName);
    }

    [Fact]
    public async Task Win_Service_Mode_Self_Update_Regrants_The_Install_Dir_Before_The_Copy() // #319: the SERVICE's install dir keeps its protected DACL ahead of the rename-aside + copy — pinned through the InstallDirApplierOverride seam (the real icacls grant stays a Windows-host manual check)
    {
        var exe = Path.Combine(_dir, "idnet-client-win.exe");
        File.WriteAllBytes(exe, new byte[] { 1 });
        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2, 3 });

        var grants = new List<string>();
        WindowsSecretAcl.InstallDirApplierOverride = dir =>
        {
            grants.Add($"{dir} target-still-old={File.ReadAllBytes(exe)[0] == 1}"); // recorded while the OLD image still sits at the install path — i.e. BEFORE the rename-aside + copy
            return true;
        };
        var platform = new WinPlatform
        {
            ExecutablePathProvider = () => exe,
            ServiceRunningProbe = () => false, // the grant gate keys on the service-process shape, never on the probe
            RestartRunner = _ => null, // the restart stays recorded away — only the grant ordering is under test
        };

        ServiceRuntime.IsServiceMode = true; // the installed service performing its own update
        try
        {
            var err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);

            Assert.Null(err);
            Assert.Equal([$"{_dir} target-still-old=True"], grants); // exactly one grant, on the dir holding the service image, before the copy...
            Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(exe)); // ...and the service update still installed
        }
        finally
        {
            ServiceRuntime.IsServiceMode = false; // the static outlives the test — never leak the service-mode mark
            WindowsSecretAcl.InstallDirApplierOverride = null;
        }
    }

    [Fact]
    public async Task Win_Interactive_Self_Update_Touches_No_Acl_And_Still_Updates() // #319: the interactive client's dir is the user's own folder (e.g. Downloads) — the protected InstallDirSddl would strip the owner's inherited write ACE and break the copy, so a non-service self-update must never reach the grant. The REFUSING seam proves the call site is gone: reaching it would fail this update with the ACL error instead.
    {
        var exe = Path.Combine(_dir, "idnet-client-win.exe");
        File.WriteAllBytes(exe, new byte[] { 1 });
        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2, 3 });

        var grants = new List<string>();
        WindowsSecretAcl.InstallDirApplierOverride = dir => { grants.Add(dir); return false; };
        var platform = new WinPlatform
        {
            ExecutablePathProvider = () => exe,
            ServiceRunningProbe = () => false, // a plain desktop run — IsServiceProcess stays false
            RestartRunner = _ => null,
        };

        var err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);

        Assert.Null(err); // no ACL refusal — the non-service path never asks for the grant
        Assert.Empty(grants); // and the seam was never reached, to any dir
        Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(exe)); // the interactive update works exactly as before
        WindowsSecretAcl.InstallDirApplierOverride = null;
    }

    [Fact]
    public async Task Win_Install_Rolls_Back_To_The_Old_Binary_When_Staged_Artifact_Is_Missing() // the rename-aside rollback: a failure between renaming and copying must never leave the install path empty — the old exe comes back home
    {
        var exe = Path.Combine(_dir, "idnet-client-win.exe");
        File.WriteAllBytes(exe, new byte[] { 1 });

        SelfRestart? plan = null; // a rolled-back install must not reach any restart step
        var platform = new WinPlatform
        {
            ExecutablePathProvider = () => exe,
            ServiceRunningProbe = () => true,
            RestartRunner = p => { plan = p; return null; },
        };

        var err = await platform.InstallSelfUpdateAsync(Path.Combine(_dir, "gone"), CancellationToken.None); // staged artifact missing after the rename-aside → rollback branch

        Assert.NotNull(err);
        Assert.Contains("missing", err!);      // same actionable contract as Linux/macOS...
        Assert.Contains("/releases/latest", err);    // ...naming the manual fallback
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(exe));            // the old binary is back at the install path — never an empty one
        Assert.False(File.Exists(WinPlatform.OldPathFor(exe)));            // rollback moved it home, nothing parked behind
        Assert.Null(plan);                                                 // no restart was planned for a failed install
    }

    [Fact]
    public async Task Win_Install_Replaces_A_Stale_Old_From_A_Previous_Failed_Attempt() // an attempt that installed but failed to restart leaves <exe>.old behind WHILE this process keeps running (startup cleanup already ran) — the next rename-aside must replace it, not die on "file exists"
    {
        var exe = Path.Combine(_dir, "idnet-client-win.exe");
        File.WriteAllBytes(exe, new byte[] { 1 }); // current binary
        File.WriteAllBytes(WinPlatform.OldPathFor(exe), new byte[] { 7, 7 }); // stale leftover from the previous failed attempt

        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2, 3 });

        SelfRestart? plan = null;
        var platform = new WinPlatform
        {
            ExecutablePathProvider = () => exe,
            ServiceRunningProbe = () => false, // interactive relaunch branch this time — also proves the probe/runner stay behind their seams
            RestartRunner = p => { plan = p; return null; },
        };

        var err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);

        Assert.Null(err);
        Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(exe));                       // new binary in place...
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(WinPlatform.OldPathFor(exe)));   // ...and the stale leftover was replaced by THIS attempt's old one (the previous {7,7} is gone)

        Assert.NotNull(plan);
        Assert.False(plan!.ViaService);
    }

    [Fact]
    public async Task Win_Service_Mode_Restart_Records_The_Self_Stop_And_The_Recovery_Service_Without_Spawning_Anything() // plan windows-service-self-update-restart: the service branch self-stops through ServiceRuntime and self-ensures the recovery line — no cmd child, no sc stop/start chain, no ExitSelfGracefully
    {
        var exe = Path.Combine(_dir, "idnet-client-win.exe");
        File.WriteAllBytes(exe, new byte[] { 1 });
        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2, 3 });

        var requested = new List<int>();
        var ensured = new List<string>();
        var platform = new WinPlatform
        {
            ExecutablePathProvider = () => exe,
            ServiceRunningProbe = () => true, // service running → the REAL service branch of RunRestartPlan runs (RestartRunner is deliberately NOT injected)
            RecoveryActionsRunner = args => { ensured.Add(args); return true; }, // recorded, never run — no test ever touches the SCM
            RestartRequester = code => { requested.Add(code); return null; },          // the self-stop is recorded, never requested for real
        };

        var err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);

        Assert.Null(err); // null = "installed; the service restarts itself through the SCM" — nothing else happens in-process
        Assert.Equal([ServiceRuntime.UpdateRestartExitCode], requested);                                // the self-stop carries the distinctive update-restart exit code (1066 — ServiceMain resolves it to the 1066/specific-1 shape)
        Assert.Equal(                                                                                   // the recovery self-ensure ran BEFORE the self-stop, for the installed service: the installer's exact actions line AND the non-crash failure flag (without it the (1066, specific 1) self-stop never triggers the actions)
            ["failure idnet-client-win reset= 86400 actions= restart/5000/restart/5000/restart/5000", "failureflag idnet-client-win 1"],
            ensured);
        Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(exe));                                      // the new binary is in place — the old instance will be restarted by the SCM, not by this process
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(WinPlatform.OldPathFor(exe)));                 // with the old one parked aside for next-start cleanup, as always
    }

    [Fact]
    public void Recovery_Failure_Line_Is_The_Installer_Exact_Shape() =>
        Assert.Equal("failure idnet-client-win reset= 86400 actions= restart/5000/restart/5000/restart/5000", WinPlatform.RecoveryFailureArguments(WinPlatform.ServiceName)); // the installer's line, verbatim: reset= clears the failure counter after a clean day, restart/5000 ×3 = restart after 5 s

    [Fact]
    public void Recovery_Failure_Flag_Line_Is_The_Installer_Exact_Shape() =>
        Assert.Equal("failureflag idnet-client-win 1", WinPlatform.RecoveryFailureFlagArguments(WinPlatform.ServiceName)); // the installer's line, verbatim: the recovery actions also fire on a STOPPED-with-error report, not only on a crash

    [Fact]
    public async Task Win_Write_Retries_A_Transient_Failure_And_Succeeds_On_A_Later_Attempt() // plan windows-service-self-update-restart: the incident's transient "cannot write" must not kill the update — fail twice, succeed on the third
    {
        if (!OperatingSystem.IsWindows()) { return; } // the failure is injected with a Windows share-mode lock on the staged artifact (the rename-aside + copy mechanics are OS-neutral; the injection is not)

        var exe = Path.Combine(_dir, "idnet-client-win.exe");
        File.WriteAllBytes(exe, new byte[] { 1 });
        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2, 3 });

        var pauses = 0;
        FileStream? lockHolder = null; // the transient lock — held across attempts 1+2, released by the second pause
        SelfRestart? plan = null;
        var platform = new WinPlatform
        {
            ExecutablePathProvider = () => exe,
            ServiceRunningProbe = () => false,
            RestartRunner = p => { plan = p; return null; },
            WriteRetryPause = () => { if (++pauses >= 2) { lockHolder?.Dispose(); lockHolder = null; } return Task.CompletedTask; }, // the pause seam drives the lock's lifetime: attempts 1+2 fail on it, attempt 3 succeeds
        };

        lockHolder = File.Open(staged, FileMode.Open, FileAccess.Read, FileShare.None); // File.Copy's source open hits the sharing violation — every locked attempt fails
        try
        {
            var err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);

            Assert.Null(err);                                                                // the third attempt installed — no error ever surfaced
            Assert.Equal(2, pauses);                                                         // two failed attempts, two pauses between them (the default budget of three attempts)
            Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(exe));                       // the new binary is in place...
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(WinPlatform.OldPathFor(exe)));  // ...with the old one parked aside
            Assert.NotNull(plan);                                                            // the successful attempt went on to plan the restart
        }
        finally { lockHolder?.Dispose(); }
    }

    [Fact]
    public async Task Win_Write_Failure_After_The_Final_Attempt_Returns_The_Unchanged_Error_Text() // the CannotWriteError contract is untouched — the retry only delays it, never rewrites it
    {
        if (!OperatingSystem.IsWindows()) { return; } // same injection as the retry test — a Windows share-mode lock

        var exe = Path.Combine(_dir, "idnet-client-win.exe");
        File.WriteAllBytes(exe, new byte[] { 1 });
        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2, 3 });

        var pauses = 0;
        SelfRestart? plan = null;
        var platform = new WinPlatform
        {
            ExecutablePathProvider = () => exe,
            ServiceRunningProbe = () => false,
            RestartRunner = p => { plan = p; return null; },
            WriteAttempts = () => 1, // the failure path stays fast: one attempt, no pause
            WriteRetryPause = () => { pauses++; return Task.CompletedTask; },
        };

        string? err;
        using (File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.None)) // the lock that fails the rename-aside on the (only) attempt
        {
            err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);
        }

        Assert.NotNull(err);
        Assert.Contains("cannot write", err!);                  // the unchanged actionable error...
        Assert.Contains(exe, err);                              // ...naming the exact install path...
        Assert.Contains("/releases/latest", err);                     // ...and pointing at the manual fallback
        Assert.Equal(0, pauses);                                // a single exhausted attempt never paused
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(exe)); // the binary is untouched (the rename never took)
        Assert.False(File.Exists(WinPlatform.OldPathFor(exe))); // nothing parked aside either
        Assert.Null(plan);                                      // no restart was planned for a failed install
    }

    // ---- plan windows-service-self-update-restart follow-up: the three defects the live 2026-10-18 press exposed ----

    [Fact]
    public async Task Win_Service_Mode_Takes_The_Self_Stop_Branch_Even_When_The_Probe_Says_Not_Running() // the probe's child spawn can fail under AV pressure and read as "not running" — a service process knows it is one (ServiceRuntime.IsServiceMode), so its answer wins outright
    {
        var exe = Path.Combine(_dir, "idnet-client-win.exe");
        File.WriteAllBytes(exe, new byte[] { 1 });
        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2, 3 });

        var requested = new List<int>();
        var ensured = new List<string>();
        var platform = new WinPlatform
        {
            ExecutablePathProvider = () => exe,
            ServiceRunningProbe = () => false, // the lying probe (a failed sc.exe spawn) — must NOT decide the branch in service mode
            RecoveryActionsRunner = args => { ensured.Add(args); return true; },
            RestartRequester = code => { requested.Add(code); return null; },
        };

        ServiceRuntime.IsServiceMode = true;
        try
        {
            var err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);

            Assert.Null(err); // null = "installed; the service restarts itself through the SCM"
            Assert.Equal([ServiceRuntime.UpdateRestartExitCode], requested); // the self-stop ran DESPITE the probe's "not running"
            Assert.Equal([WinPlatform.RecoveryFailureArguments(WinPlatform.ServiceName), WinPlatform.RecoveryFailureFlagArguments(WinPlatform.ServiceName)], ensured); // the recovery self-ensure ran first, as always
            Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(exe));       // the install itself was untouched by any of this
        }
        finally { ServiceRuntime.IsServiceMode = false; } // the static outlives the test — never leak the service-mode mark into other tests
    }

    [Fact]
    public async Task Win_Interactive_Run_Still_Follows_The_Probe_When_Not_In_Service_Mode() // the mode short-circuit only wins in service mode — an interactive run keeps probing sc.exe (the reexec branch is a desktop run's normal restart)
    {
        var exe = Path.Combine(_dir, "idnet-client-win.exe");
        File.WriteAllBytes(exe, new byte[] { 1 });
        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2, 3 });

        SelfRestart? plan = null;
        var platform = new WinPlatform
        {
            ExecutablePathProvider = () => exe,
            ServiceRunningProbe = () => false, // not running → interactive relaunch, exactly as before the follow-up
            RestartRunner = p => { plan = p; return null; },
        };

        var err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);

        Assert.Null(err);
        Assert.NotNull(plan);
        Assert.False(plan!.ViaService);                          // the probe decided — the reexec branch
        Assert.Equal(SelfInstall.OwnArguments(), plan.Args);
        Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(exe));
    }

    [Fact]
    public async Task Win_Occupied_Old_With_Already_Installed_Staged_Skips_The_Copy_And_Restarts() // the 2026-10-18 second press: .old IS the running image and the previous press's bytes are already on disk — the retry must stop copying and restart instead of dying on "cannot write"
    {
        if (!OperatingSystem.IsWindows()) { return; } // the lock injection is a Windows share-mode lock (the mechanics are OS-neutral; the injection is not)

        var exe = Path.Combine(_dir, "idnet-client-win.exe");
        File.WriteAllBytes(exe, new byte[] { 9, 9 }); // the PREVIOUS press's staged artifact, already installed but never brought up
        File.SetLastWriteTimeUtc(exe, new DateTime(2026, 10, 18, 4, 4, 30, DateTimeKind.Utc)); // File.Copy preserved the staged file's timestamp at install time

        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 9, 9 }); // the server still offers the same build — the same bytes again
        File.SetLastWriteTimeUtc(staged, new DateTime(2026, 10, 18, 4, 4, 30, DateTimeKind.Utc));

        var old = WinPlatform.OldPathFor(exe);
        File.WriteAllBytes(old, new byte[] { 1 }); // the binary the RUNNING process still executes — locked below

        SelfRestart? plan = null;
        var platform = new WinPlatform
        {
            ExecutablePathProvider = () => exe,
            ServiceRunningProbe = () => false,
            RestartRunner = p => { plan = p; return null; },
            WriteAttempts = () => 1, // one attempt: the occupied-.old decision must happen inside the first catch, not after retries
            WriteRetryPause = () => Task.CompletedTask,
        };

        string? err;
        using (File.Open(old, FileMode.Open, FileAccess.Read, FileShare.None)) // the running image's own lock — the rename-aside cannot overwrite it, and neither can the cleanup delete
        {
            err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);
        }

        Assert.Null(err);                                          // "restart to complete the install" — not a write failure
        Assert.Equal(new byte[] { 9, 9 }, File.ReadAllBytes(exe)); // the install path was NOT touched — its bytes were already the right ones
        Assert.True(File.Exists(old));                             // the running image stayed parked where it is (it cannot be deleted, and nothing needed to)
        Assert.False(File.Exists(staged));                         // the now-redundant staged artifact was cleaned up
        Assert.NotNull(plan);                                      // ...and the flow went on to plan the restart
    }

    [Fact]
    public async Task Win_Occupied_Old_With_Unrelated_Bytes_Keeps_The_Ordinary_Retry_And_Error() // a locked .old that does NOT match the staged artifact (e.g. an AV's lock, not the running image) must NOT trigger the restart-instead-of-copy shortcut — the ordinary retry and its final error stay
    {
        if (!OperatingSystem.IsWindows()) { return; } // same lock injection as above

        var exe = Path.Combine(_dir, "idnet-client-win.exe");
        File.WriteAllBytes(exe, new byte[] { 1 }); // the RUNNING binary — NOT the staged build
        var staged = Path.Combine(_dir, "staged");
        File.WriteAllBytes(staged, new byte[] { 2, 3 }); // a genuinely new build — different length, different timestamp

        var old = WinPlatform.OldPathFor(exe);
        File.WriteAllBytes(old, new byte[] { 7 }); // locked below — but its contents have nothing to do with the staged bytes

        var pauses = 0;
        SelfRestart? plan = null;
        var platform = new WinPlatform
        {
            ExecutablePathProvider = () => exe,
            ServiceRunningProbe = () => false,
            RestartRunner = p => { plan = p; return null; },
            WriteAttempts = () => 1,
            WriteRetryPause = () => { pauses++; return Task.CompletedTask; },
        };

        string? err;
        using (File.Open(old, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);
        }

        Assert.NotNull(err);
        Assert.Contains("cannot write", err!);                  // the ordinary CannotWriteError contract...
        Assert.Contains("/releases/latest", err);                     // ...unchanged
        Assert.Equal(0, pauses);                                // a single exhausted attempt never paused
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(exe)); // the binary is untouched (the copy never happened — correctly)
        Assert.True(File.Exists(old));                          // the locked leftover stayed (nothing could delete it)
        Assert.Null(plan);                                      // no restart was planned for a failed install
    }

    [Fact]
    public void Win_Console_Less_Self_Exit_Skips_The_Ctrlc_Lie_And_Kills() // GenerateConsoleCtrlEvent answers TRUE for a console-less process (measured 2026-10-18: ret=True with the signal going nowhere) — the console PRESENCE must gate the call, never its return value
    {
        var killed = 0;
        var signalled = 0;
        WinPlatform.ConsolePresent = () => false;
        WinPlatform.ConsoleSignal = () => { signalled++; return true; }; // even a "successful" ctrlc must not be reached without a console
        WinPlatform.SelfKiller = () => killed++;
        try
        {
            WinPlatform.ExitSelfGracefully();
        }
        finally { WinPlatform.ConsolePresent = null; WinPlatform.ConsoleSignal = null; WinPlatform.SelfKiller = null; }

        Assert.Equal(0, signalled); // the lie was never asked
        Assert.Equal(1, killed);    // the process dies by TerminateProcess instead
    }

    [Fact]
    public void Win_Console_Self_Exit_Signals_Ctrlc_And_Does_Not_Kill() // with a console the signal path is the graceful one — ClientHost's CancelKeyPress handler owns the teardown + exit
    {
        var killed = 0;
        var signalled = 0;
        WinPlatform.ConsolePresent = () => true;
        WinPlatform.ConsoleSignal = () => { signalled++; return true; };
        WinPlatform.SelfKiller = () => killed++;
        try
        {
            WinPlatform.ExitSelfGracefully();
        }
        finally { WinPlatform.ConsolePresent = null; WinPlatform.ConsoleSignal = null; WinPlatform.SelfKiller = null; }

        Assert.Equal(1, signalled);
        Assert.Equal(0, killed); // the console handler owns the exit — no kill
    }

    [Fact]
    public void Win_Failed_Ctrlc_Signal_Falls_Back_To_The_Self_Kill() // a console that exists but refuses the signal (GenerateConsoleCtrlEvent false) → kill, never a silent no-op
    {
        var killed = 0;
        var signalled = 0;
        WinPlatform.ConsolePresent = () => true;
        WinPlatform.ConsoleSignal = () => { signalled++; return false; };
        WinPlatform.SelfKiller = () => killed++;
        try
        {
            WinPlatform.ExitSelfGracefully();
        }
        finally { WinPlatform.ConsolePresent = null; WinPlatform.ConsoleSignal = null; WinPlatform.SelfKiller = null; }

        Assert.Equal(1, signalled);
        Assert.Equal(1, killed);
    }
}
