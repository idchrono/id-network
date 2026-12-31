using IdNet.Client;
using IdNet.Client.Mac;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The OS-aware home of per-machine client state (<see cref="ConfigPaths"/>): one place every store and the
/// single-instance channel resolve their default file. The XDG tests mutate a process-wide environment variable and
/// <see cref="ConfigPaths.OverrideDirectory"/>, so they ride the <c>engine-shared</c> lane — the collection of every
/// class that shares a process-wide client static (spec #617 split; the old serialized <c>config-paths</c> collection
/// folded into it because xUnit allows one collection per class and the shared statics are transitively connected).</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class ConfigPathsTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void File_Is_Inside_The_Directory() =>
        Assert.Equal(Path.Combine(ConfigPaths.Directory, "profiles.json"), ConfigPaths.File("profiles.json"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Directory_Ends_In_Idnet_On_Every_Platform() =>
        Assert.EndsWith(OperatingSystem.IsWindows() ? @"idnet" : "/idnet", ConfigPaths.Directory);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unix_Default_Is_Home_Config_Idnet_When_Xdg_Unset()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the Windows half reads %LOCALAPPDATA% — exercised on a Windows runner
        }

        WithXdg(null, () =>
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet"), ConfigPaths.Directory));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unix_Blank_Xdg_Falls_Back_To_Home_Config()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the Windows half reads %LOCALAPPDATA% — exercised on a Windows runner
        }

        WithXdg("   ", () =>
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet"), ConfigPaths.Directory));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void XdgConfigHome_Override_Wins()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the Windows half reads %LOCALAPPDATA% — exercised on a Windows runner
        }

        var xdgHome = Path.Combine(Path.GetTempPath(), "idnet-xdg-test-" + Guid.NewGuid().ToString("N"));
        WithXdg(xdgHome, () => Assert.Equal(Path.Combine(xdgHome, "idnet"), ConfigPaths.Directory));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void OverrideDirectory_Is_Honored_And_Stores_Resolve_Inside_It()
    {
        // plan android-web-ui-parity task 01: the Android app shell assigns its private files dir once at startup;
        // it must win over every platform default (XDG included) so all stores land inside it verbatim.
        var root = Path.Combine(Path.GetTempPath(), "idnet-override-test-" + Guid.NewGuid().ToString("N"));
        var previous = ConfigPaths.OverrideDirectory;
        try
        {
            ConfigPaths.OverrideDirectory = root;
            Assert.Equal(root, ConfigPaths.Directory);
            Assert.Equal(Path.Combine(root, "profiles.json"), ConfigPaths.File("profiles.json"));
        }
        finally
        {
            ConfigPaths.OverrideDirectory = previous;
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void UnsetOverrideDirectory_Keeps_Todays_Platform_Default()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the Windows half reads %LOCALAPPDATA% — exercised on a Windows runner
        }

        WithXdg(null, () =>
        {
            Assert.Null(ConfigPaths.OverrideDirectory); // desktop runs never set it…
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet"), ConfigPaths.Directory); // …and get exactly yesterday's resolution
        });
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Root_Pin_Moves_Every_Config_Consumer_To_Var_Root()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the pin is macOS-only (issue #453); /var/root does not exist on a Windows runner
        }

        // sudo keeps HOME (stock sudoers env_keep) — the pin must move every consumer off it: ConfigPaths, the
        // instance socket and the pf temp directory all resolve $XDG_CONFIG_HOME/idnet once it is set.
        var fakeHome = Path.Combine(Path.GetTempPath(), "idnet-fake-home-" + Guid.NewGuid().ToString("N"));
        var previousHome = Environment.GetEnvironmentVariable("HOME");
        try
        {
            Environment.SetEnvironmentVariable("HOME", fakeHome);
            WithXdg(null, () =>
            {
                Assert.Equal(MacPlatform.RootConfigHome, MacPlatform.PinRootConfigHome(isRoot: true));
                Assert.Equal(MacPlatform.RootConfigHome, Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
                Assert.Equal(Path.Combine(MacPlatform.RootConfigHome, "idnet"), ConfigPaths.Directory);
                Assert.Equal(Path.Combine(MacPlatform.RootConfigHome, "idnet", "ctl.sock"), UnixInstanceChannel.DefaultSocketPath());
                Assert.Equal(Path.Combine(MacPlatform.RootConfigHome, "idnet"), PfAnchorTestSupport.DefaultTempDirectory());
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", previousHome);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Root_Pin_Leaves_An_Explicit_Xdg_And_Non_Root_Runs_Alone()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the pin is macOS-only (issue #453)
        }

        var xdg = Path.Combine(Path.GetTempPath(), "idnet-xdg-pin-" + Guid.NewGuid().ToString("N"));
        WithXdg(xdg, () =>
        {
            // an explicit XDG_CONFIG_HOME was set on purpose — the pin returns null and changes nothing
            Assert.Null(MacPlatform.PinRootConfigHome(isRoot: true));
            Assert.Equal(xdg, Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
            Assert.Equal(Path.Combine(xdg, "idnet"), ConfigPaths.Directory);
        });

        WithXdg(null, () =>
        {
            // a non-root process keeps today's resolution — no pin, no environment change
            Assert.Null(MacPlatform.PinRootConfigHome(isRoot: false));
            Assert.Null(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet"), ConfigPaths.Directory);
        });
    }

    private static void WithXdg(string? value, Action assert)
    {
        var previous = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            if (value is null)
            {
                Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", null);
            }
            else
            {
                Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", value);
            }

            assert();
        }
        finally
        {
            if (previous is null)
            {
                Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", null);
            }
            else
            {
                Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", previous);
            }
        }
    }
}
