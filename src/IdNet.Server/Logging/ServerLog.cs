using IdNet.Core.Logging;
using Serilog.Core;

namespace IdNet.Server.Logging;

/// <summary>Process-wide server logger (plan file-logging-incident-analysis task 03): every call mirrors to stdout EXACTLY as the raw
/// Console.WriteLine it replaced did — same string, same order, so journald output is unchanged — while also landing in a live ring and
/// one shared Serilog daily file log (<see cref="IdNetLogging"/>) writing `<dataDir>/logs/server-YYYYMMDD.log` (flush-per-line).
/// <see cref="MinimumLevel"/> (`--log-level` / IDNET_LOG_LEVEL, default debug) gates ring + file; the stdout mirror applies
/// <see cref="IdNetLogging.ConsoleMinimumFor"/> = max(info, that level), so debug lines never reach journald. Before
/// <see cref="Initialize"/> runs there is no data dir to write into, so calls mirror + buffer only; Program initializes it right after
/// the directory resolves. Task 04's /api/logs endpoint merges <see cref="Recent"/> with files read from <see cref="LogDirectory"/>
/// under <see cref="FilePrefix"/>.</summary>
public static class ServerLog
{
    /// <summary>Daily-file name prefix: `<dir>/server-YYYYMMDD.log` — the sink and task 04's query reader agree on it.</summary>
    internal const string FilePrefix = "server";

    internal const int MaxEntries = 500; // live ring, ~one screenful per level: enough for /api/logs to serve recent lines without file IO (internal so the tests pin eviction against it).

    private static readonly object Gate = new();
    private static readonly Queue<LogEntry> Ring = new();
    private static readonly LoggingLevelSwitch LevelSwitch = new(CanonicalLogFormatter.ToSerilogLevel(IdNetLogging.DefaultLevel)); // ring gate + file logger minimum.
    private static DailyFileLog? _file;    // null before Initialize and after Shutdown — mirror + ring only then, never blocking either way.
    private static string? _logDirectory;  // full path holding the day files while initialized (kept readable after Shutdown).

    /// <summary>Minimum level kept in the ring (/api/logs live part) and the daily file; Program sets it from `--log-level` /
    /// IDNET_LOG_LEVEL before Initialize. The stdout mirror applies max(info, it) (<see cref="IdNetLogging.ConsoleMinimumFor"/>).</summary>
    internal static LogLevel MinimumLevel
    {
        get => CanonicalLogFormatter.ToLogLevel(LevelSwitch.MinimumLevel);
        set => LevelSwitch.MinimumLevel = CanonicalLogFormatter.ToSerilogLevel(value);
    }

    public static void Debug(string message) => Log(LogLevel.Debug, message);

    public static void Info(string message) => Log(LogLevel.Info, message);

    public static void Warn(string message) => Log(LogLevel.Warn, message);

    public static void Error(string message) => Log(LogLevel.Error, message);

    /// <summary>Leveled entry point — the wiring target for the server's <c>Action&lt;LogLevel, string&gt;</c> channels (BackupService,
    /// EmbeddedExitNode, NetworkStore).</summary>
    internal static void Log(LogLevel level, string message)
    {
        var minimum = MinimumLevel;
        if (level >= minimum)
        {
            var entry = new LogEntry(TruncateToMilliseconds(DateTime.UtcNow), level, message); // ms precision == on-disk render, so ring entries dedupe identically against file lines in /api/logs.

            lock (Gate)
            {
                Ring.Enqueue(entry);
                while (Ring.Count > MaxEntries)
                {
                    Ring.Dequeue();
                }
            }

            Volatile.Read(ref _file)?.Write(entry); // never blocks: Serilog's async buffer absorbs bursts and counts drops.
        }

        if (level >= IdNetLogging.ConsoleMinimumFor(minimum))
        {
            try { Console.WriteLine(message); } catch { /* console may be gone (broken pipe / daemonized) — ring + file still keep the line */ }
        }
    }

    /// <summary>The buffered live lines, oldest first — up to MaxEntries of them. Task 04's endpoint merges this with its file query and
    /// dedupes; task 07 may surface counts/levels from it too.</summary>
    internal static IReadOnlyList<LogEntry> Recent()
    {
        lock (Gate)
        {
            return [.. Ring];
        }
    }

    /// <summary>The directory holding `server-YYYYMMDD.log` — null before the first Initialize. Task 04 reads its queries from here.</summary>
    internal static string? LogDirectory => Volatile.Read(ref _logDirectory);

    /// <summary>Attaches the shared daily file log under `<dataDir>/logs`. Called ONCE by Program right after the data dir resolves, before
    /// anything logs through it; a re-attach (the test seam) flushes-and-replaces any previous sink.</summary>
    internal static void Initialize(string dataDir) => Initialize(dataDir, IdNetLogging.DailySizeCapBytes);

    /// <summary>Test seam: <see cref="Initialize(string)"/> with a tiny per-day size cap.</summary>
    internal static void Initialize(string dataDir, long sizeCapBytes)
    {
        var directory = Path.GetFullPath(Path.Combine(dataDir, "logs"));
        Volatile.Write(ref _logDirectory, directory);

        var file = IdNetLogging.CreateDailyFileLog(directory, FilePrefix, LevelSwitch, sizeCapBytes); // day files open on first append.
        var previous = Interlocked.Exchange(ref _file, file);
        try { previous?.Dispose(); } catch { /* flush-on-replace is best effort */ }
    }

    /// <summary>Best-effort shutdown flush: drains everything queued and closes the day file (per-line AutoFlush means a missed call only
    /// loses drop-marker bookkeeping, never lines already accepted). Later calls go back to mirror + ring.</summary>
    internal static void Shutdown()
    {
        var file = Interlocked.Exchange(ref _file, null);
        try { file?.Dispose(); } catch { /* teardown must never fail over log flushing */ }
    }

    /// <summary>Test seam: full state reset — close the file log (flushing it), clear the ring, back to uninitialized and the default level. Every test class
    /// touching ServerLog calls this before AND after its tests so nothing leaks into parallel suites.</summary>
    internal static void ResetForTests()
    {
        Shutdown();
        Volatile.Write(ref _logDirectory, null);
        MinimumLevel = IdNetLogging.DefaultLevel;

        lock (Gate)
        {
            Ring.Clear();
        }
    }

    private static DateTime TruncateToMilliseconds(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
}
