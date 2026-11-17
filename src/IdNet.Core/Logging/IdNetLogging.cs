using Serilog;
using Serilog.Core;

namespace IdNet.Core.Logging;

/// <summary>The shared log engine of the desktop client and the server (plan log-levels-serilog, Serilog engine): the factory for the
/// store-backed log and the one place that knows the level configuration contract — env <see cref="LevelEnvVar"/> and the
/// `--log-level debug|info|warn|error` flag (flag beats env, default <see cref="DefaultLevel"/>), plus the stdout/stderr mirror's
/// (journald) minimum <see cref="ConsoleMinimumFor"/>: never below <see cref="ConsoleFloor"/>, raised by a stricter configured level.</summary>
public static class IdNetLogging
{
    /// <summary>Async buffer between callers and the store writer; when full the newest line is dropped (counted, announced by marker).</summary>
    public const int BufferSize = 8192;

    /// <summary>The environment variable naming the file/ring/UI minimum level.</summary>
    public const string LevelEnvVar = "IDNET_LOG_LEVEL";

    /// <summary>Default file/ring/UI minimum (spec #236): the server ships quiet — debug is opt-in via <c>--log-level</c> /
    /// <see cref="LevelEnvVar"/> / settings. The SERVER default only: the client binaries keep their own debug default
    /// (<c>AppLog.ClientDefaultLevel</c> in IdNet.Client.Core), which #236 deliberately left untouched.</summary>
    public const LogLevel DefaultLevel = LogLevel.Warn;

    /// <summary>The lowest level the console mirror (client stderr, server stdout → journald) ever shows: debug never reaches it.</summary>
    public const LogLevel ConsoleFloor = LogLevel.Info;

    /// <summary>The accepted level tokens, for usage/error texts.</summary>
    public const string LevelTokens = "debug|info|warn|error";

    /// <summary>The console mirror's minimum for a configured file/ring level: max(<see cref="ConsoleFloor"/>, configured) — the default
    /// debug keeps the mirror at info, `--log-level warn` keeps info off the console too.</summary>
    public static LogLevel ConsoleMinimumFor(LogLevel configured) => configured > ConsoleFloor ? configured : ConsoleFloor;

    /// <summary>Builds the store-backed log (plan sqlite-storage-and-server-dashboard task 05) over an <see cref="ILogStore"/> — with
    /// an async non-blocking buffer of <see cref="BufferSize"/>, minimum level following <paramref name="levelSwitch"/> at runtime, drop
    /// accounting with per-drain warn markers written into the store itself. Never throws for IO reasons; the store keeps its own
    /// lifetime (closing the returned writer only drains and detaches). References only <see cref="ILogStore"/> + Serilog.</summary>
    public static StoreLog CreateStoreLog(ILogStore store, LoggingLevelSwitch? levelSwitch = null) =>
        CreateStoreLog(store, levelSwitch, clockUtc: null, bufferSize: BufferSize);

    /// <summary>Test seam: fake UTC clock (drop-marker timestamps) and a small buffer.</summary>
    internal static StoreLog CreateStoreLog(ILogStore store, LoggingLevelSwitch? levelSwitch, Func<DateTime>? clockUtc, int bufferSize)
    {
        ArgumentNullException.ThrowIfNull(store);
        var sink = new StoreLogSink(store, clockUtc);
        var config = new LoggerConfiguration();
        if (levelSwitch is not null)
        {
            config.MinimumLevel.ControlledBy(levelSwitch);
        }
        else
        {
            config.MinimumLevel.Verbose();
        }

        var logger = config
            .WriteTo.Async(a => a.Sink(sink), bufferSize: Math.Max(1, bufferSize), blockWhenFull: false, monitor: sink)
            .CreateLogger();
        return new StoreLog(logger, sink);
    }

    /// <summary>Parses one level token (`debug|info|warn|error`, case-insensitive, surrounding whitespace ignored).</summary>
    public static bool TryParseLevel(string? raw, out LogLevel level)
    {
        switch ((raw ?? "").Trim().ToLowerInvariant())
        {
            case "debug": level = LogLevel.Debug; return true;
            case "info": level = LogLevel.Info; return true;
            case "warn": level = LogLevel.Warn; return true;
            case "error": level = LogLevel.Error; return true;
            default: level = DefaultLevel; return false;
        }
    }

    /// <summary>The effective level: `--log-level` value (null = flag absent) beats the <see cref="LevelEnvVar"/> value (null/blank =
    /// unset), else <see cref="DefaultLevel"/>. An invalid value in whichever source decides is an error message (exit 2 at the caller).</summary>
    public static (LogLevel Level, string? Error) ResolveLevel(string? flagValue, string? envValue)
    {
        if (flagValue is not null)
        {
            return TryParseLevel(flagValue, out var fromFlag)
                ? (fromFlag, null)
                : (DefaultLevel, $"error: --log-level '{flagValue}' is not one of {LevelTokens}");
        }

        if (!string.IsNullOrWhiteSpace(envValue))
        {
            return TryParseLevel(envValue, out var fromEnv)
                ? (fromEnv, null)
                : (DefaultLevel, $"error: {LevelEnvVar} '{envValue}' is not one of {LevelTokens}");
        }

        return (DefaultLevel, null);
    }
}
