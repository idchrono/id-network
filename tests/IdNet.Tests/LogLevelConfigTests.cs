using System.Diagnostics;
using IdNet.Client.Cli;
using IdNet.Core.Logging;

namespace IdNet.Tests;

/// <summary>Level configuration (plan log-levels-serilog task 03; default flipped to warn by the spec #236 server CLI slim-down):
/// the desktop client's `--log-level` / IDNET_LOG_LEVEL parsing (valid, invalid, missing value, flag-beats-env precedence, the shared
/// built-in default = warn) through <see cref="CliOptions"/>, the SERVER's boot default through <see cref="StartupLogLevel"/> — unit and
/// on the real binary: a fresh data dir with no flag/env resolves warn from source "default" and stores no debug line — and the real
/// server + client binaries: `--help` documents the flag and env (the server's has no `--verbose`), a bad level exits 2 with usage,
/// and the server rejects the removed `--verbose` flag and `serve` alias.</summary>
public class LogLevelConfigTests
{
    private const string Usage = "usage: test-binary [options]";

    private static Func<string, string?> Env(string? logLevel) => name => name == IdNetLogging.LevelEnvVar ? logLevel : null;

    [Fact]
    public void Client_Default_Is_Warn_When_Neither_Flag_Nor_Env_Is_Set()
    {
        // Spec #236: the built-in default is warn now (IdNetLogging.DefaultLevel), and the desktop client rides the same constant.
        var (opts, err) = CliOptions.Parse([], Usage, getEnv: Env(null));

        Assert.Null(err);
        Assert.Equal(LogLevel.Warn, opts!.LogLevel);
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
    [InlineData(LogLevel.Debug, LogLevel.Info)] // an explicitly debug-configured boot keeps the console mirror at info (no debug on journald/stderr)…
    [InlineData(LogLevel.Info, LogLevel.Info)]
    [InlineData(LogLevel.Warn, LogLevel.Warn)]  // …`--log-level warn` keeps info off the console as well…
    [InlineData(LogLevel.Error, LogLevel.Error)]
    public void Console_Minimum_Is_Max_Of_Info_And_The_Configured_Level(LogLevel configured, LogLevel expected)
    {
        Assert.Equal(expected, IdNetLogging.ConsoleMinimumFor(configured)); // AppLog (stderr) and ServerLog (stdout) both gate on this.
    }

    [Fact]
    public void Server_Default_Is_Warn_From_Source_Default_When_Nothing_Is_Configured()
    {
        // Spec #236: a fresh server with neither flag nor env boots at warn, and the source token reports the fallback.
        var (level, source) = StartupLogLevel.Resolve(null, null, null);

        Assert.Equal(LogLevel.Warn, level);
        Assert.Equal(StartupLogLevel.SourceDefault, source);
        Assert.Equal(LogLevel.Warn, IdNetLogging.DefaultLevel); // the shared built-in default the slim-down flipped
    }

    [Fact]
    public async Task Server_Boots_At_Warn_By_Default_And_Stores_No_Debug_Line()
    {
        var data = TempDir();
        var path = Path.Combine(AppContext.BaseDirectory, "idnet-server.dll");
        Assert.True(File.Exists(path), $"idnet-server.dll not found next to the tests ({path})");

        var psi = StartInfo(path, ["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0"]);
        foreach (var name in new[] { "IDNET_WEB", "IDNET_WEB_PORT", "IDNET_WEB_TOKEN", "IDNET_DL", "IDNET_DL_DIR" })
        {
            psi.Environment.Remove(name); // fresh dir ⇒ generated token; its Warn (level ≥ the default floor) is the startup marker.
        }

        using var proc = Process.Start(psi)!;
        var reached = new TaskCompletionSource<bool>();
        void Mirror(object? sender, DataReceivedEventArgs e)
        {
            if (e.Data is not null && e.Data.Contains("generated admin code stored here"))
            {
                reached.TrySetResult(true);
            }
        }

        proc.OutputDataReceived += Mirror;
        proc.ErrorDataReceived += Mirror;
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        try
        {
            var completed = await Task.WhenAny(reached.Task, Task.Delay(TimeSpan.FromSeconds(60)));
            Assert.True(ReferenceEquals(completed, reached.Task), "server did not reach the token-file Warn within 60s");
        }
        finally
        {
            try { if (!proc.HasExited) { proc.Kill(entireProcessTree: true); } } catch { /* already gone */ }
            try { await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* killed anyway */ }
            proc.Dispose();
        }

        // The flushed store pins the boot choice: leveled lines made it through the warn floor, no Debug row ever did — debug
        // stays out of <data>/logs (and out of GET /api/logs) unless --log-level/IDNET_LOG_LEVEL asks for it.
        var store = new IdNet.Storage.SqliteLogStore(Path.Combine(data, "idnet.db"));
        var entries = store.Query().ToList();
        Assert.Contains(entries, e => e.Level == LogLevel.Warn);
        Assert.DoesNotContain(entries, e => e.Level == LogLevel.Debug);
        try { Directory.Delete(data, recursive: true); } catch { /* best effort */ }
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
    public async Task Server_Help_Documents_The_Log_Level_And_No_Verbose_Flag()
    {
        var (exit, stdout, _) = await RunToExit("idnet-server.dll", ["--help"]);

        Assert.Equal(0, exit);
        Assert.Contains("--log-level LEVEL", stdout);
        Assert.Contains("IDNET_LOG_LEVEL", stdout);
        Assert.DoesNotContain("--verbose", stdout);
        Assert.DoesNotContain("IDNET_VERBOSE", stdout);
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
        Assert.Contains("self-hosted Home Lab Network, server side", flagErr); // usage echo, like other bad options (ASCII part: the console code page may mangle the dash).
        Assert.Equal(2, envExit);
        Assert.Contains("error: IDNET_LOG_LEVEL 'trace' is not one of debug|info|warn|error", envErr);
        Assert.Equal(2, missingExit);
        Assert.Contains("error: --log-level needs debug|info|warn|error", missingErr);
        Assert.False(Directory.Exists(Path.Combine(data, "logs")), "a rejected level must fail before the file log is created");
    }

    [Theory]
    [InlineData("--verbose", "unknown option '--verbose'")]
    [InlineData("serve", "unknown command 'serve'")]
    public async Task Server_Rejects_The_Removed_Verbose_Flag_And_Serve_Alias_With_Exit_2_And_Usage(string arg, string error)
    {
        var (exit, _, stderr) = await RunToExit("idnet-server.dll", [arg, "--data", TempDir()]);

        Assert.Equal(2, exit);
        Assert.Contains(error, stderr);
        Assert.Contains("self-hosted Home Lab Network, server side", stderr);
    }

    // Plan per-client-keys #17: the network PSK is gone, so its flags are unknown options (exit 2 + usage) and --help no longer
    // documents them or their env vars.
    [Theory]
    [InlineData("--psk-hex", "0123456789abcdef")]
    [InlineData("--psk-file", "psk.hex")]
    public async Task Server_Rejects_The_Removed_Psk_Flags_With_Exit_2_And_Usage(string flag, string value)
    {
        var (exit, _, stderr) = await RunToExit("idnet-server.dll", [flag, value, "--data", TempDir()]);

        Assert.Equal(2, exit);
        Assert.Contains($"unknown option '{flag}'", stderr);
        Assert.Contains("self-hosted Home Lab Network, server side", stderr);
    }

    [Fact]
    public async Task Server_Help_Documents_No_Psk()
    {
        var (exit, stdout, _) = await RunToExit("idnet-server.dll", ["--help"]);

        Assert.Equal(0, exit);
        Assert.DoesNotContain("psk", stdout, StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<(int Exit, string Stdout, string Stderr)> RunToExit(string dll, string[] args, (string Name, string Value)? env = null)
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
