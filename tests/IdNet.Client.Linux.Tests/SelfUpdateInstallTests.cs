using System.IO;
using IdNet.Client.Linux;
using IdNet.Client.Updates;

namespace IdNet.Tests;

/// <summary>The Linux restart planner + install mechanics (plan client-auto-update), the Linux half of the divided
/// SelfUpdateInstallTests (spec #621): the shared executable/leftover/relaunch logic lives in IdNet.Client.Core.Tests,
/// verified without root and without ever restarting anything — the PURE restart plan (unit active → systemctl vs not →
/// re-exec with this process's own args — asserted through the documented seams ExecutablePathProvider / UnitActiveProbe
/// / RestartRunner) and real file operations against throwaway temp dirs only. Real-machine self-update + restart stays
/// on the manual-checks list.</summary>
public class SelfUpdateInstallTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-selfupdate-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    // ---- Linux: restart plan construction (pure — no systemctl in CI) -------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Service_Unit_Is_Derived_From_The_Binary_Name() =>
        Assert.Equal("idnet-client-linux.service", LinuxPlatform.ServiceUnitFor("/usr/local/bin/idnet-client-linux")); // the product installer's default desktop install; a custom --unit NAME simply fails is-active and takes the re-exec branch

    [Theory(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cancellation_Before_The_First_Destructive_Step_Propagates_And_Touches_Nothing()
    {
        var exe = Path.Combine(_dir, "idnet-client-linux");
        File.WriteAllBytes(exe, new byte[] { 1 });

        var platform = new LinuxPlatform { ExecutablePathProvider = () => exe }; // no runner injected: a cancelled run must not reach the restart step at all

        Assert.Throws<OperationCanceledException>(() => platform.InstallSelfUpdateAsync(Path.Combine(_dir, "staged"), new CancellationToken(canceled: true)).GetAwaiter().GetResult());
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(exe)); // untouched — cancellation is honored before any destructive step (same contract as UpdateService.DownloadAsync)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
}
