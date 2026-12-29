using System.IO;
using IdNet.Client.Mac;
using IdNet.Client.Updates;

namespace IdNet.Tests;

/// <summary>The macOS label + kickstart restart planner and the shared replace mechanics, the macOS half of the
/// divided SelfUpdateInstallTests (spec #621): the shared executable/leftover/relaunch logic lives in
/// IdNet.Client.Core.Tests, verified without root and without ever restarting anything — the PURE restart plan
/// (daemon active → launchctl kickstart vs not → re-exec with this process's own args — asserted through the
/// documented seams ExecutablePathProvider / DaemonActiveProbe / RestartRunner) and real file operations against
/// throwaway temp dirs only. Real-machine self-update + restart stays on the manual-checks list.</summary>
public class SelfUpdateInstallTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-selfupdate-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    // ---- macOS: label + kickstart construction (pure) and the shared replace mechanics ---------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Launch_Daemon_Label_Follows_The_Installer_Script() =>
        Assert.Equal("network.idnet.mac", MacPlatform.LaunchDaemonLabel); // the product installer installs the daemon under exactly this label — kickstart must address it or restart a ghost

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Kickstart_Command_Kills_And_Restarts_The_System_Daemon() =>
        Assert.Equal("kickstart -k system/network.idnet.mac", MacPlatform.KickstartCommand(MacPlatform.LaunchDaemonLabel)); // launchctl arguments: kill the running job (SIGTERM → our graceful handler) and start it again from the plist

    [Theory(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
}
