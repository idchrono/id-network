using System.Collections.Concurrent;
using System.Diagnostics;
using IdNet.Client.Cli;
using IdNet.Core.Logging;

namespace IdNet.Tests;

/// <summary>Level configuration (plan log-levels-serilog task 03): the desktop client's `--log-level` / IDNET_LOG_LEVEL parsing (valid,
/// invalid, missing value, flag-beats-env precedence, default debug) through <see cref="CliOptions"/>, and the real server + client
/// binaries: `--help` documents the flag and env (server marks `--verbose` deprecated/ignored), a bad level exits 2 with usage, and the
/// server still starts with the deprecated `--verbose`.</summary>
public class LogLevelConfigTests
{
    private const string Usage = "usage: test-binary [options]";

    private static Func<string, string?> Env(string? logLevel) => name => name == IdNetLogging.LevelEnvVar ? logLevel : null;

    [Fact]
    public void Client_Default_Is_Debug_When_Neither_Flag_Nor_Env_Is_Set()
    {
        var (opts, err) = CliOptions.Parse([], Usage, getEnv: Env(null));

        Assert.Null(err);
        Assert.Equal(LogLevel.Debug, opts!.LogLevel);
    }

    [Theory]
    [InlineData("debug", LogLevel.Debug)]
    [InlineData("info", LogLevel.Info)]
    [InlineData("warn", LogLevel.Warn)]
    [InlineData("ERROR", LogLevel.Error)]
    public void Client_Flag_Sets_The_Level(string value, LogLevel expected)
    {
        var (opts, err) = CliOptions.Parse(["--log-level", value], Usage, getEnv: Env(null));

        Assert.Null(err);
        Assert.Equal(expected, opts!.LogLevel);
    }

    [Fact]
    public void Client_Env_Sets_The_Level_And_The_Flag_Beats_It()
    {
        var (fromEnv, err1) = CliOptions.Parse([], Usage, getEnv: Env("warn"));
        var (flagWins, err2) = CliOptions.Parse(["--log-level", "info"], Usage, getEnv: Env("error"));
        var (flagWinsOverBadEnv, err3) = CliOptions.Parse(["--log-level", "info"], Usage, getEnv: Env("bogus"));

        Assert.Null(err1);
        Assert.Equal(LogLevel.Warn, fromEnv!.LogLevel);
        Assert.Null(err2);
        Assert.Equal(LogLevel.Info, flagWins!.LogLevel);
        Assert.Null(err3); // the env is never consulted once the flag decides.
        Assert.Equal(LogLevel.Info, flagWinsOverBadEnv!.LogLevel);
    }

    [Fact]
    public void Client_Invalid_Flag_Missing_Value_And_Invalid_Env_Are_Usage_Errors()
    {
        var (o1, badFlag) = CliOptions.Parse(["--log-level", "verbose"], Usage, getEnv: Env(null));
        var (o2, missing) = CliOptions.Parse(["--log-level"], Usage, getEnv: Env(null));
        var (o3, badEnv) = CliOptions.Parse([], Usage, getEnv: Env("trace"));

        Assert.Null(o1);
        Assert.Equal($"error: --log-level 'verbose' is not one of debug|info|warn|error\n{Usage}", badFlag);
        Assert.Null(o2);
        Assert.Equal("error: --log-level needs debug|info|warn|error", missing);
        Assert.Null(o3);
        Assert.Equal($"error: IDNET_LOG_LEVEL 'trace' is not one of debug|info|warn|error\n{Usage}", badEnv);
    }

    [Theory]
    [InlineData(LogLevel.Debug, LogLevel.Info)] // default debug: the console mirror stays at info (no debug on journald/stderr)…
    [InlineData(LogLevel.Info, LogLevel.Info)]
    [InlineData(LogLevel.Warn, LogLevel.Warn)]  // …`--log-level warn` keeps info off the console as well…
    [InlineData(LogLevel.Error, LogLevel.Error)]
    public void Console_Minimum_Is_Max_Of_Info_And_The_Configured_Level(LogLevel configured, LogLevel expected)
    {
        Assert.Equal(expected, IdNetLogging.ConsoleMinimumFor(configured)); // AppLog (stderr) and ServerLog (stdout) both gate on this.
    }

    [Theory]
    [InlineData("idnet-client-linux.dll")]
    [InlineData("idnet-client-mac.dll")]
    [InlineData("idnet-client-win.dll")]
    public async Task Client_Help_Documents_The_Log_Level_Flag_And_Env(string dll)
    {
        var (exit, stdout, _) = await RunToExit(dll, ["--help"]);

        Assert.Equal(0, exit);
        Assert.Contains("--log-level LEVEL", stdout);
        Assert.Contains("IDNET_LOG_LEVEL", stdout);
        Assert.Contains("debug|info|warn|error", stdout);
    }

    [Fact]
    public async Task Server_Help_Documents_The_Log_Level_And_Marks_Verbose_Deprecated()
    {
        var (exit, stdout, _) = await RunToExit("idnet-server.dll", ["--help"]);

        Assert.Equal(0, exit);
        Assert.Contains("--log-level LEVEL", stdout);
        Assert.Contains("IDNET_LOG_LEVEL", stdout);
        Assert.Contains("--verbose              DEPRECATED and ignored", stdout);
        Assert.Contains("IDNET_VERBOSE (deprecated, ignored)", stdout);
    }

    [Fact]
    public async Task Server_Rejects_An_Invalid_Level_From_Flag_Or_Env_With_Exit_2_And_Usage()
    {
        var data = TempDir();
        var (flagExit, _, flagErr) = await RunToExit("idnet-server.dll", ["--data", data, "--log-level", "loud"]);
        var (envExit, _, envErr) = await RunToExit("idnet-server.dll", ["--data", data], env: ("IDNET_LOG_LEVEL", "trace"));
        var (missingExit, _, missingErr) = await RunToExit("idnet-server.dll", ["--data", data, "--log-level"]);

        Assert.Equal(2, flagExit);
        Assert.Contains("error: --log-level 'loud' is not one of debug|info|warn|error", flagErr);
        Assert.Contains("lightweight self-hosted mesh VPN, server side", flagErr); // usage echo, like other bad options (ASCII part: the console code page may mangle the dash).
        Assert.Equal(2, envExit);
        Assert.Contains("error: IDNET_LOG_LEVEL 'trace' is not one of debug|info|warn|error", envErr);
        Assert.Equal(2, missingExit);
        Assert.Contains("error: --log-level needs debug|info|warn|error", missingErr);
        Assert.False(Directory.Exists(Path.Combine(data, "logs")), "a rejected level must fail before the file log is created");
    }

    [Fact]
    public async Task Server_Still_Starts_With_The_Deprecated_Verbose_Flag_And_A_Log_Level()
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "idnet-server.dll");
        var psi = StartInfo(dll, ["--verbose", "--log-level", "info", "--data", TempDir(), "--psk-hex", "0123456789abcdef",
            "--tcp", "0", "--udp", "0"]); // ephemeral binds: a probed-then-released port (TCP-probed for UDP, at that) races the parallel socket tests
        using var proc = Process.Start(psi)!;
        var lines = new ConcurrentQueue<string>();
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) { lines.Enqueue(e.Data); } };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lines.Enqueue(e.Data); } };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        try
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.ElapsedMilliseconds < 60_000 && !lines.Any(l => l.Contains("Ctrl+C to stop.")) && !proc.HasExited)
            {
                await Task.Delay(50);
            }

            Assert.True(lines.Any(l => l.Contains("Ctrl+C to stop.")), "server did not start with --verbose:\n" + string.Join("\n", lines));
        }
        finally
        {
            try { if (!proc.HasExited) { proc.Kill(entireProcessTree: true); } } catch { /* already gone */ }
            try { await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* killed anyway */ }
        }
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> RunToExit(string dll, string[] args, (string Name, string Value)? env = null)
    {
        var path = Path.Combine(AppContext.BaseDirectory, dll);
        Assert.True(File.Exists(path), $"{dll} not found next to the tests ({path})");

        var psi = StartInfo(path, args);
        if (env is { } e)
        {
            psi.Environment[e.Name] = e.Value;
        }

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        try
        {
            await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException)
        {
            proc.Kill(entireProcessTree: true);
            throw;
        }

        return (proc.ExitCode, await stdout, await stderr);
    }

    private static ProcessStartInfo StartInfo(string dll, string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(dll);
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment.Remove(IdNetLogging.LevelEnvVar); // the developer's own shell setting must not leak into the assertions.
        return psi;
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), $"idnet-loglevel-{Guid.NewGuid():N}");
}
