using IdNet.Core.Logging;
using IdNet.Storage;
using Serilog.Core;

namespace IdNet.Server.Logging;

/// <summary>Process-wide server logger (plan file-logging-incident-analysis task 03, storage cutover plan
/// sqlite-storage-and-server-dashboard task 05): every call mirrors to stdout EXACTLY as the raw Console.WriteLine it replaced did —
/// same string, same order, so journald output is unchanged — while also landing in a live ring and the shared SQLite store log
/// (<see cref="IdNetLogging.CreateStoreLog"/>) writing `<dataDir>/idnet.db` through an async buffer. <see cref="MinimumLevel"/>
/// (`--log-level` / IDNET_LOG_LEVEL, default warn since #236) gates ring + store; the stdout mirror applies
/// <see cref="IdNetLogging.ConsoleMinimumFor"/> = max(info, that level), so debug lines never reach journald. Before
/// <see cref="Initialize"/> runs there is no data dir to write into, so calls mirror + buffer only; Program initializes it right after
/// the directory resolves. The /api/logs endpoint merges <see cref="Recent"/> with queries against <see cref="Store"/>.</summary>
public static class ServerLog
{
    internal const int MaxEntries = 500; // live ring, ~one screenful per level: enough for /api/logs to serve recent lines without store IO (internal so the tests pin eviction against it).

    private static readonly object Gate = new();
    private static readonly Queue<LogEntry> Ring = new();
    private static readonly LoggingLevelSwitch LevelSwitch = new(CanonicalLogFormatter.ToSerilogLevel(IdNetLogging.DefaultLevel)); // ring gate + store logger minimum.
    private static StoreLog? _writer;   // null before Initialize and after Shutdown — mirror + ring only then, never blocking either way.
    private static ILogStore? _store;   // stays readable after Shutdown (the detached-writer posture of the old LogDirectory).

    /// <summary>Minimum level kept in the ring (/api/logs live part) and the store log; Program sets it from `--log-level` /
    /// IDNET_LOG_LEVEL before Initialize. The stdout mirror applies max(info, it) (<see cref="IdNetLogging.ConsoleMinimumFor"/>).</summary>
    internal static LogLevel MinimumLevel
    {
        get => CanonicalLogFormatter.ToLogLevel(LevelSwitch.MinimumLevel);
        set => LevelSwitch.MinimumLevel = CanonicalLogFormatter.ToSerilogLevel(value);
    }

    /// <summary>Where the currently effective <see cref="MinimumLevel"/> came from (plan sqlite-storage-and-server-dashboard task 06):
    /// <c>"flag"</c> (<c>--log-level</c>, hard override for this process) | <c>"env"</c> (IDNET_LOG_LEVEL, same) | <c>"settings"</c>
    /// (settings.json — at startup or after a successful PUT /api/logs/level) | <c>"default"</c>. Program seeds it once during startup;
    /// the level endpoint reports and updates it. Volatile: read on web threads while startup/PUT write.</summary>
    internal static volatile string LevelSource = "default";

    public static void Debug(string message) => Log(LogLevel.Debug, message);

    public static void Info(string message) => Log(LogLevel.Info, message);

    public static void Warn(string message) => Log(LogLevel.Warn, message);

    public static void Error(string message) => Log(LogLevel.Error, message);

    /// <summary>Leveled entry point — the wiring target for the server's <c>Action&lt;LogLevel, string&gt;</c> channels (BackupService,
    /// EmbeddedServerNode, NetworkStore).</summary>
    internal static void Log(LogLevel level, string message)
    {
        var minimum = MinimumLevel;
        if (level >= minimum)
        {
            var entry = new LogEntry(TruncateToMilliseconds(DateTime.UtcNow), level, message); // ms precision == stored render, so ring entries dedupe identically against store rows in /api/logs.

            lock (Gate)
            {
                Ring.Enqueue(entry);
                while (Ring.Count > MaxEntries)
                {
                    Ring.Dequeue();
                }
            }

            Volatile.Read(ref _writer)?.Write(entry); // never blocks: Serilog's async buffer absorbs bursts and counts drops.
        }

        if (level >= IdNetLogging.ConsoleMinimumFor(minimum))
        {
            try { Console.WriteLine(message); } catch { /* console may be gone (broken pipe / daemonized) — ring + store still keep the line */ }
        }
    }

    /// <summary>The buffered live lines, oldest first — up to MaxEntries of them. The endpoint merges this with its store query and
    /// dedupes; task 07 may surface counts/levels from it too.</summary>
    internal static IReadOnlyList<LogEntry> Recent()
    {
        lock (Gate)
        {
            return [.. Ring];
        }
    }

    /// <summary>The SQLite log store behind the writer — null before the first Initialize (ring-only answers), readable after Shutdown.
    /// The /api/logs endpoints query through here.</summary>
    internal static ILogStore? Store => Volatile.Read(ref _store);

    /// <summary>Attaches the shared SQLite log store at `<dataDir>/idnet.db`. Called ONCE by Program right after the data dir resolves,
    /// before anything logs through it; a re-attach (the test seam) flushes-and-replaces any previous writer. TOTAL (#411): a store that
    /// cannot be opened — corrupted file, foreign ownership, a lock held by a stray process, a full disk — never throws out of here
    /// (a crash would systemd-restart into the same failure forever): the logger stays in the pre-Initialize posture (no writer,
    /// <see cref="Store"/> null, mirror + ring only, which /api/logs already serves) and one Warn names the file and the cause. A
    /// restart after the file is fixed re-attaches; nothing is repaired or quarantined here — the same file holds
    /// traffic_monthly/host_samples, so only the operator decides.</summary>
    internal static void Initialize(string dataDir)
    {
        var path = Path.Combine(dataDir, "idnet.db"); // creates file + schema on open; retention prune runs there.
        SqliteLogStore store;
        try
        {
            store = new SqliteLogStore(path);
        }
        catch (Exception ex)
        {
            // Same posture as the guarded MetricsStore/HostSampleStore opens in Program: drop any previous writer (the re-attach
            // seam), stay ring-only, and tell the operator exactly what failed — the run continues either way.
            var previous = Interlocked.Exchange(ref _writer, null);
            Volatile.Write(ref _store, null);
            try { previous?.Dispose(); } catch { /* flush-on-drop is best effort */ }
            Warn($"log store unavailable — {path} could not be opened ({ex.Message}); this run logs to the journal and the in-memory ring only");
            return;
        }

        var writer = IdNetLogging.CreateStoreLog(store, LevelSwitch);
        var last = Interlocked.Exchange(ref _writer, writer);
        Volatile.Write(ref _store, store);
        try { last?.Dispose(); } catch { /* flush-on-replace is best effort */ }
    }

    /// <summary>Best-effort shutdown flush: drains everything queued into the store and checkpoints the WAL (per-commit writes already
    /// survive process death — this only pushes them out of the write-ahead log). Later calls go back to mirror + ring while
    /// <see cref="Store"/> stays readable for queries.</summary>
    internal static void Shutdown()
    {
        var writer = Interlocked.Exchange(ref _writer, null);
        try { writer?.Dispose(); } catch { /* teardown must never fail over log flushing */ }
        try { Volatile.Read(ref _store)?.Flush(); } catch { /* checkpoint is a nudge, not a guarantee */ }
    }

    /// <summary>Test seam: full state reset — drain and detach the store log, clear the ring, back to uninitialized and the default level. Every test class
    /// touching ServerLog calls this before AND after its tests so nothing leaks into parallel suites.</summary>
    internal static void ResetForTests()
    {
        var writer = Interlocked.Exchange(ref _writer, null);
        Volatile.Write(ref _store, null);
        try { writer?.Dispose(); } catch { /* flush-on-reset is best effort */ }
        MinimumLevel = IdNetLogging.DefaultLevel;
        LevelSource = "default"; // matches the reset switch — whatever source a test simulated is gone with it.

        lock (Gate)
        {
            Ring.Clear();
        }
    }

    private static DateTime TruncateToMilliseconds(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
}
