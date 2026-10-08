using IdNet.Client;
using Xunit;

namespace IdNet.Tests;

/// <summary>The OS-aware home of per-machine client state (<see cref="ConfigPaths"/>): one place every store and the
/// single-instance channel resolve their default file. The XDG tests mutate a process-wide environment variable, so they
/// run in their own collection (never concurrently with anything else).</summary>
[Collection("config-paths")]
public class ConfigPathsTests
{
    [Fact]
    public void File_Is_Inside_The_Directory() =>
        Assert.Equal(Path.Combine(ConfigPaths.Directory, "profiles.json"), ConfigPaths.File("profiles.json"));

    [Fact]
    public void Directory_Ends_In_Idnet_On_Every_Platform() =>
        Assert.EndsWith(OperatingSystem.IsWindows() ? @"idnet" : "/idnet", ConfigPaths.Directory);

    [Fact]
    public void Unix_Default_Is_Home_Config_Idnet_When_Xdg_Unset()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the Windows half reads %LOCALAPPDATA% — exercised on a Windows runner
        }

        WithXdg(null, () =>
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet"), ConfigPaths.Directory));
    }

    [Fact]
    public void Unix_Blank_Xdg_Falls_Back_To_Home_Config()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the Windows half reads %LOCALAPPDATA% — exercised on a Windows runner
        }

        WithXdg("   ", () =>
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet"), ConfigPaths.Directory));
    }

    [Fact]
    public void XdgConfigHome_Override_Wins()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the Windows half reads %LOCALAPPDATA% — exercised on a Windows runner
        }

        var xdgHome = Path.Combine(Path.GetTempPath(), "idnet-xdg-test-" + Guid.NewGuid().ToString("N"));
        WithXdg(xdgHome, () => Assert.Equal(Path.Combine(xdgHome, "idnet"), ConfigPaths.Directory));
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
