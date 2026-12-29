using System.Diagnostics;

namespace IdNet.Tests;

/// <summary>The platform client binary's `--help` documents the log-level flag and env (spec #236), the Linux half of the
/// divided LogLevelConfigTests (spec #621): the shared client CLI parsing lives in IdNet.Client.Core.Tests and the server's
/// surface in IdNet.Server.Tests; each platform binary's own `--help` is pinned here through its real output.</summary>
public class LogLevelClientHelpTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Client_Help_Documents_The_Log_Level_Flag_And_Env()
    {
        var (exit, stdout, _) = await RunToExit("idnet-client-linux.dll", ["--help"]);

        Assert.Equal(0, exit);
        Assert.Contains("--log-level LEVEL", stdout);
        Assert.Contains("IDNET_LOG_LEVEL", stdout);
        Assert.Contains("debug|info|warn|error", stdout);
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> RunToExit(string dll, string[] args)
    {
        var path = Path.Combine(AppContext.BaseDirectory, dll);
        Assert.True(File.Exists(path), $"{dll} not found next to the tests ({path})");

        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(path);
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (proc.ExitCode, await stdout, await stderr);
    }
}
