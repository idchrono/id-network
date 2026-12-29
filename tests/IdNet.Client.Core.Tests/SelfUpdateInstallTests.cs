using System.Globalization;
using System.IO;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Updates;

namespace IdNet.Tests;

/// <summary>The self-update install + restart half (plan client-auto-update), verified without root and without ever restarting anything: the shared executable-path / leftover-cleanup logic, the relaunch hand-over (issue #417), and the Android refusal seam. The shared half of the divided SelfUpdateInstallTests (spec #621): each platform's PURE restart planner and install mechanics moved to the platform test projects (Linux/Mac/Windows), asserted through the documented seams ExecutablePathProvider / *ActiveProbe / RestartRunner there. A non-writable install path must yield an actionable error string, never a crash; real-machine self-update + restart stays on the manual-checks list.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class SelfUpdateInstallTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-selfupdate-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    // ---- shared: executable resolution + startup leftover cleanup ----------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Current_Executable_Path_Is_The_Running_Binary()
    {
        var exe = SelfInstall.CurrentExecutablePath();

        Assert.NotNull(exe);
        Assert.True(File.Exists(exe!)); // Environment.ProcessPath — the apphost itself, not a single-file extraction dir (see its docs)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cleanup_Leftovers_Is_Quiet_When_Nothing_Was_Left()
    {
        var installed = Path.Combine(_dir, "idnet-client-linux");
        File.WriteAllBytes(installed, new byte[] { 1 }); // the only thing in the dir — an install the quiet pass must leave alone

        SelfInstall.CleanupLeftovers(Path.Combine(_dir, "never-installed")); // absence is the normal case — no throw
        SelfInstall.CleanupLeftovers(null);                                 // exotic hosts without a resolvable exe — still quiet (startup must not fail on it)

        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(installed));             // the quiet pass left the install byte-for-byte
        Assert.Equal(installed, Assert.Single(Directory.GetFiles(_dir))); // …and it created no leftover of its own — exactly the one untouched file stands
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Own_Arguments_Are_This_Process_Args_Minus_The_Binary() =>
        Assert.Equal(Environment.GetCommandLineArgs().Skip(1).ToArray(), SelfInstall.OwnArguments()); // what a re-exec passes to the new binary so it comes back doing exactly this one's job

    // ---- the relaunch hand-over (issue #417): the child learns the old PID and waits for it -------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reexec_Start_Info_Hands_The_Child_The_Parent_Pid()
    {
        var args = new[] { "--config", "/etc/idnet/office.json" };

        var psi = SelfInstall.ReexecStartInfo(SelfRestart.Reexec("/usr/local/bin/idnet-client-linux", args));

        Assert.Equal("/usr/local/bin/idnet-client-linux", psi.FileName);
        Assert.Equal(args, psi.ArgumentList);                                      // exactly the planned args, in order — no quoting surprises
        Assert.False(psi.UseShellExecute);                                         // a direct spawn, not a shell launch
        Assert.Equal(Environment.ProcessId.ToString(CultureInfo.InvariantCulture), psi.EnvironmentVariables[SelfInstall.ReexecParentPidVariable]); // the child waits for THIS process to exit before it binds the single-instance channel
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Android_Reports_Self_Update_Unsupported_Otherwise_Null()
    {
        var reason = SelfInstall.UnsupportedReasonFor(true);

        Assert.NotNull(reason); // actionable, names where APK updates actually go instead of a bare "no"
        Assert.Contains("package manager", reason);
        Assert.Null(SelfInstall.UnsupportedReasonFor(false)); // Linux/macOS/Windows keep their in-place installers
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void No_Platform_Refuses_The_Self_Update_By_Name()
    {
        var ex = Record.Exception(() => { NoClientPlatform.Instance.InstallSelfUpdateAsync("/tmp/staged", CancellationToken.None); }); // the refusal is synchronous (the body throws before a task exists) — like its other kernel-touching members; Assert.Throws would misread that as async

        Assert.IsType<PlatformNotSupportedException>(ex);
    }
}
