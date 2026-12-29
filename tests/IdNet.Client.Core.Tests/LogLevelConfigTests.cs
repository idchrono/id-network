using IdNet.Client.Cli;
using IdNet.Core.Logging;

namespace IdNet.Tests;

/// <summary>Level configuration (plan log-levels-serilog task 03; default flipped to warn by the spec #236 server CLI slim-down):
/// the desktop client's `--log-level` / IDNET_LOG_LEVEL parsing (valid, invalid, missing value, flag-beats-env precedence, the shared
/// built-in default = warn) through <see cref="CliOptions"/>, and the shared console-mirror floor. The server-side half of the
/// divided LogLevelConfigTests (spec #621): the SERVER's boot default and the real server/client binary surfaces moved to
/// IdNet.Server.Tests and the three platform test projects — this project carries no server stack.</summary>
public class LogLevelConfigTests
{
    private const string Usage = "usage: test-binary [options]";

    private static Func<string, string?> Env(string? logLevel) => name => name == IdNetLogging.LevelEnvVar ? logLevel : null;

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Client_Default_Is_Warn_When_Neither_Flag_Nor_Env_Is_Set()
    {
        // Spec #236: the built-in default is warn now (IdNetLogging.DefaultLevel), and the desktop client rides the same constant.
        var (opts, err) = CliOptions.Parse([], Usage, getEnv: Env(null));

        Assert.Null(err);
        Assert.Equal(LogLevel.Warn, opts!.LogLevel);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(LogLevel.Debug, LogLevel.Info)] // an explicitly debug-configured boot keeps the console mirror at info (no debug on journald/stderr)…
    [InlineData(LogLevel.Info, LogLevel.Info)]
    [InlineData(LogLevel.Warn, LogLevel.Warn)]  // …`--log-level warn` keeps info off the console as well…
    [InlineData(LogLevel.Error, LogLevel.Error)]
    public void Console_Minimum_Is_Max_Of_Info_And_The_Configured_Level(LogLevel configured, LogLevel expected)
    {
        Assert.Equal(expected, IdNetLogging.ConsoleMinimumFor(configured)); // AppLog (stderr) and ServerLog (stdout) both gate on this.
    }
}
