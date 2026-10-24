using System.Text;
using IdNet.Core.Logging;
using Serilog.Core;

namespace IdNet.Client;

/// <summary>Process-wide ring buffer of timestamped lines, shown in the web UI's log panel and mirrored to
/// stderr (so a systemd-managed run shows up in the journal). Deliberately static and lock-based: it must be
/// writable from the engine's worker threads as well as the web server. Lines carry levels (plan
/// file-logging-incident-analysis): <see cref="Debug"/>, <see cref="Info"/>, <see cref="Warn"/>/<see cref="Error"/>;
/// every entry also lands in an optional Serilog daily file log (<see cref="IdNetLogging.CreateDailyFileLog(string, string, LoggingLevelSwitch?, long)"/>),
/// attached ONLY from desktop process entry paths via <see cref="AttachFileSink"/> — Android's separate buffer-only AppLog never
/// reaches this class. <see cref="MinimumLevel"/> (`--log-level` / IDNET_LOG_LEVEL, default debug) gates the ring, the UI live
/// tail and the file; the stderr mirror applies <see cref="IdNetLogging.ConsoleMinimumFor"/> = max(info, that level).</summary>
public static class AppLog
{
    private const int MaxLines = 500;

    /// <summary>The daily-file name prefix: `<dir>/idnet-YYYYMMDD.log` (the sink and the /api/logs reader agree on it).</summary>
    internal const string FilePrefix = "idnet";

    // One ring slot keeps BOTH renderings of a line so they can never drift: `Legacy` is today's exact format for the
    // UI snapshot + stderr mirror, `Entry` is the structured (UTC ms + level) form for files and /api/logs queries.
    private sealed record Line(LogEntry Entry, string Legacy);

    private static readonly object Gate = new();
    private static readonly Queue<Line> Lines = new();
    private static readonly LoggingLevelSwitch LevelSwitch = new(CanonicalLogFormatter.ToSerilogLevel(IdNetLogging.DefaultLevel)); // shared by the ring gate and the file logger.
    private static DailyFileLog? _file; // null until a desktop entry path attaches it (Android stays buffer-only).
    private static string _logDir = Path.Combine(ConfigPaths.Directory, "logs");

    /// <summary>Raised after every line, from whichever thread logged it — subscribers must marshal.</summary>
    public static event Action? Changed;

    /// <summary>Minimum level kept in the ring (UI snapshot + live tail) and the daily file; set once at start-up from
    /// `--log-level` / IDNET_LOG_LEVEL. Lines below it are discarded; the stderr mirror additionally never shows debug
    /// (<see cref="IdNetLogging.ConsoleMinimumFor"/>).</summary>
    public static LogLevel MinimumLevel
    {
        get => CanonicalLogFormatter.ToLogLevel(LevelSwitch.MinimumLevel);
        set => LevelSwitch.MinimumLevel = CanonicalLogFormatter.ToSerilogLevel(value);
    }

    public static void Debug(string message) => Log(LogLevel.Debug, message);

    public static void Info(string message) => Log(LogLevel.Info, message);

    public static void Warn(string message) => Log(LogLevel.Warn, message);

    public static void Error(string message) => Log(LogLevel.Error, message);

    private static void Log(LogLevel level, string message)
    {
        var legacy = $"{DateTime.Now:HH:mm:ss.fff} {message}"; // byte-identical to the pre-levels format (local time, no marker).
        var minimum = MinimumLevel;
        var kept = level >= minimum;

        if (kept)
        {
            var entry = new LogEntry(TruncateToMilliseconds(DateTime.UtcNow), level, message); // ms precision == on-disk render, so buffer and file entries dedupe identically in /api/logs.

            lock (Gate)
            {
                Lines.Enqueue(new Line(entry, legacy));
                while (Lines.Count > MaxLines)
                {
                    Lines.Dequeue();
                }
            }

            Volatile.Read(ref _file)?.Write(entry); // never blocks: Serilog's async buffer absorbs bursts and counts drops.
        }

        if (level >= IdNetLogging.ConsoleMinimumFor(minimum))
        {
            try { Console.Error.WriteLine(legacy); } catch { /* console may be gone (daemonized) — the buffer still keeps the line */ }
        }

        if (kept)
        {
            Changed?.Invoke();
        }
    }

    public static int LineCount { get { lock (Gate) { return Lines.Count; } } }

    /// <summary>The whole ring as today's legacy `HH:mm:ss.fff message` lines joined by \n — unchanged format for the UI log panel.</summary>
    public static string Snapshot()
    {
        lock (Gate)
        {
            var sb = new StringBuilder();
            foreach (var line in Lines)
            {
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                sb.Append(line.Legacy); // legacy lines are never empty, but the join must match AppendJoin's semantics regardless.
            }

            return sb.ToString();
        }
    }

    /// <summary>The ring as structured entries (UTC timestamp + level), oldest first — what the web layer filters over.</summary>
    public static IReadOnlyList<LogEntry> Entries()
    {
        lock (Gate)
        {
            return [.. Lines.Select(l => l.Entry)];
        }
    }

    /// <summary>The newest buffered line with its legacy render, or null while nothing has been logged. One lock step so an
    /// SSE frame's `line` and its level/timestamp can never describe two different entries.</summary>
    public static (string LegacyLine, LogEntry Entry)? Last()
    {
        lock (Gate)
        {
            return Lines.Count == 0 ? null : new(Lines.Last().Legacy, Lines.Last().Entry);
        }
    }

    /// <summary>The directory holding the daily sink files (`<ConfigPaths.Directory>/logs` unless a test seam moved it).</summary>
    internal static string LogDirectory => Volatile.Read(ref _logDir);

    /// <summary>Attaches (or re-attaches, flushing any previous first) the Serilog daily file log. Desktop process entry paths ONLY:
    /// ClientHost.RunAsync calls this — Android's IdNetVpnService never does and keeps its buffer-only behavior.</summary>
    internal static void AttachFileSink(string? directory = null)
    {
        if (directory is not null)
        {
            Volatile.Write(ref _logDir, Path.GetFullPath(directory)); // test seam: point the sink + queries at a scratch dir.
        }

        var file = IdNetLogging.CreateDailyFileLog(LogDirectory, FilePrefix, LevelSwitch);
        var previous = Interlocked.Exchange(ref _file, file);
        try { previous?.Dispose(); } catch { /* flush-on-replace is best effort */ }
    }

    /// <summary>Detaches and closes the current file log (flush + close; queued lines are written first). Idempotent —
    /// called from ClientHost's shutdown path so the last lines hit disk on a graceful stop.</summary>
    internal static void DetachFileSink()
    {
        var file = Interlocked.Exchange(ref _file, null);
        try { file?.Dispose(); } catch { /* teardown must never fail over log flushing */ }
    }

    private static DateTime TruncateToMilliseconds(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
}
