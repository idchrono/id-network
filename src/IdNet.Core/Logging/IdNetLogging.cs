using Serilog;
using Serilog.Core;

namespace IdNet.Core.Logging;

/// <summary>The shared log engine of the desktop client and the server (plan log-levels-serilog, Serilog engine): the factory for the
/// daily file log and the one place that knows the level configuration contract — env <see cref="LevelEnvVar"/> and the
/// `--log-level debug|info|warn|error` flag (flag beats env, default <see cref="DefaultLevel"/>), plus the stdout/stderr mirror's
/// (journald) minimum <see cref="ConsoleMinimumFor"/>: never below <see cref="ConsoleFloor"/>, raised by a stricter configured level.</summary>
public static class IdNetLogging
{
    /// <summary>Async buffer between callers and the file writer; when full the newest line is dropped (counted, announced by marker).</summary>
    public const int BufferSize = 8192;

    /// <summary>The environment variable naming the file/ring/UI minimum level.</summary>
    public const string LevelEnvVar = "IDNET_LOG_LEVEL";

    /// <summary>Default file/ring/UI minimum while the project is in stabilization: everything, debug included, is written.</summary>
    public const LogLevel DefaultLevel = LogLevel.Debug;

    /// <summary>The lowest level the console mirror (client stderr, server stdout → journald) ever shows: debug never reaches it.</summary>
    public const LogLevel ConsoleFloor = LogLevel.Info;

    /// <summary>Per-day file size cap (see <see cref="UtcDailyFileSink.DailySizeCapBytes"/>): a debug storm cannot fill the disk.</summary>
    public const long DailySizeCapBytes = UtcDailyFileSink.DailySizeCapBytes;

    /// <summary>The accepted level tokens, for usage/error texts.</summary>
    public const string LevelTokens = "debug|info|warn|error";

    /// <summary>The console mirror's minimum for a configured file/ring level: max(<see cref="ConsoleFloor"/>, configured) — the default
    /// debug keeps the mirror at info, `--log-level warn` keeps info off the console too.</summary>
    public static LogLevel ConsoleMinimumFor(LogLevel configured) => configured > ConsoleFloor ? configured : ConsoleFloor;

    /// <summary>Builds the daily file log `<directory>/<prefix>-YYYYMMDD.log` (UTC date, 7-day prune, <see cref="DailySizeCapBytes"/> per
    /// day, async non-blocking buffer of <see cref="BufferSize"/>) whose minimum level follows <paramref name="levelSwitch"/> at runtime.
    /// Never throws for IO reasons. <paramref name="sizeCapBytes"/> exists for tests (a tiny cap); production callers keep the default.</summary>
    public static DailyFileLog CreateDailyFileLog(string directory, string prefix, LoggingLevelSwitch? levelSwitch = null,
        long sizeCapBytes = DailySizeCapBytes) =>
        CreateDailyFileLog(directory, prefix, levelSwitch, clockUtc: null, beforeAppend: null, bufferSize: BufferSize, sizeCapBytes);

    /// <summary>Test seam: fake UTC clock, a hook run on the writer thread before each append, a small buffer and a tiny size cap.</summary>
    internal static DailyFileLog CreateDailyFileLog(string directory, string prefix, LoggingLevelSwitch? levelSwitch,
        Func<DateTime>? clockUtc, Action? beforeAppend, int bufferSize, long sizeCapBytes = DailySizeCapBytes)
    {
        var sink = new UtcDailyFileSink(directory, prefix, clockUtc, beforeAppend, sizeCapBytes);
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
        return new DailyFileLog(logger, sink);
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

/// <summary>One open daily file log (see <see cref="IdNetLogging.CreateDailyFileLog(string, string, LoggingLevelSwitch?, long)"/>).
/// <see cref="Write"/> never blocks and never throws; <see cref="Dispose"/> drains what was accepted, writes a final drop marker if
/// needed and closes the file. Writes after Dispose are counted as dropped.</summary>
public sealed class DailyFileLog : IDisposable
{
    private readonly Logger _logger;
    private readonly UtcDailyFileSink _sink;
    private long _lateDrops;
    private int _disposed;

    internal DailyFileLog(Logger logger, UtcDailyFileSink sink)
    {
        _logger = logger;
        _sink = sink;
    }

    /// <summary>Lines lost so far (buffer full, failed writes, writes after Dispose), cumulative.</summary>
    public long TotalDroppedLines => _sink.TotalDroppedLines + Interlocked.Read(ref _lateDrops);

    /// <summary>Lines kept out of a day file because it reached the daily size cap (they still went to ring/UI/console), cumulative.</summary>
    public long TotalCappedLines => _sink.TotalCappedLines;

    /// <summary>Queues one entry (its own UTC timestamp picks the day file); filtered by the level switch, dropped when the buffer is full.</summary>
    public void Write(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Increment(ref _lateDrops);
            return;
        }

        try
        {
            _logger.Write(CanonicalLogFormatter.ToEvent(entry));
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _lateDrops); // Serilog does not throw from Write; belt and braces for callers on hot paths.
        }
    }

    /// <summary>Flush-and-close: drains the async buffer into the file, emits the shutdown drop marker, closes the day file. Idempotent.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _logger.Dispose();
        }
        catch (Exception)
        {
            // Teardown must never fail over log flushing.
        }
    }
}
