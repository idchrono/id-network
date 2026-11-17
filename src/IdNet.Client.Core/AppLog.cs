using System.Text;
using IdNet.Core.Logging;
using Serilog.Core;

namespace IdNet.Client;

/// <summary>Process-wide ring buffer of timestamped lines, shown in the web UI's log panel and mirrored to
/// stderr (so a systemd-managed run shows up in the journal). Deliberately static and lock-based: it must be
/// writable from the engine's worker threads as well as the web server. Lines carry levels (plan
/// file-logging-incident-analysis): <see cref="Debug"/>, <see cref="Info"/>, <see cref="Warn"/>/<see cref="Error"/>;
/// every entry also lands in an optional SQLite log store (<see cref="IdNetLogging.CreateStoreLog"/>) over the host-supplied
/// <see cref="ILogStore"/> (`&lt;ConfigPaths.Directory&gt;/idnet.db`), attached ONLY from desktop process entry paths via
/// <see cref="AttachStore"/> — Android's separate buffer-only AppLog never reaches this class, and neither does a desktop
/// run whose store failed to open at the entry point (<see cref="Store"/> stays null → ring-only).
/// <see cref="MinimumLevel"/> (`--log-level` / IDNET_LOG_LEVEL, default debug) gates the ring, the UI live
/// tail and the store; the stderr mirror applies <see cref="IdNetLogging.ConsoleMinimumFor"/> = max(info, that level).</summary>
public static class AppLog
{
    /// <summary>The built-in client minimum level (spec #236: only the SERVER's <c>--log-level</c> default moved to warn — client
    /// binaries keep debug). The single source of the client-side fallback: <see cref="App.StartupLogLevel"/>'s last resort,
    /// <see cref="Cli.StartOptions.LogLevel"/>'s parameter default and the Droid AppLog's ring gate.</summary>
    public const LogLevel ClientDefaultLevel = LogLevel.Debug;

    private const int MaxLines = 500;

    // One ring slot keeps BOTH renderings of a line so they can never drift: `Legacy` is today's exact format for the
    // UI snapshot + stderr mirror, `Entry` is the structured (UTC ms + level) form for the store and /api/logs queries.
    private sealed record Line(LogEntry Entry, string Legacy);

    private static readonly object Gate = new();
    private static readonly Queue<Line> Lines = new();
    private static readonly LoggingLevelSwitch LevelSwitch = new(CanonicalLogFormatter.ToSerilogLevel(ClientDefaultLevel)); // shared by the ring gate and the store writer.
    private static StoreLog? _writer;     // null until a desktop entry path attaches a store (Android stays buffer-only).
    private static ILogStore? _store;     // what /api/logs queries through; cleared again by DetachStore → ring-only answers.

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

    /// <summary>Where the current minimum level came from — mirrors <c>ServerLog.LevelSource</c> (plan sqlite-storage-and-server-dashboard
    /// task 13): <c>"flag"</c> (<c>--log-level</c>, hard override for this process) | <c>"env"</c> (IDNET_LOG_LEVEL, same) |
    /// <c>"settings"</c> (settings.json seed or a successful PUT /api/logs/level) | <c>"default"</c>. ClientHost seeds it once at start-up
    /// through <see cref="App.StartupLogLevel"/>; GET /api/logs/level reports it verbatim.</summary>
    internal static volatile string LevelSource = "default";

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

            Volatile.Read(ref _writer)?.Write(entry); // never blocks: Serilog's async buffer absorbs bursts and counts drops.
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

    /// <summary>The SQLite log store behind the writer — null while nothing is attached (the ring-only posture: Android, and desktop
    /// runs whose store failed to open), set by <see cref="AttachStore"/> and cleared again by <see cref="DetachStore"/>.
    /// The /api/logs endpoints query through here.</summary>
    internal static ILogStore? Store => Volatile.Read(ref _store);

    /// <summary>Attaches (or re-attaches, flushing any previous writer first) a Serilog-backed writer over <paramref name="store"/>
    /// (<see cref="IdNetLogging.CreateStoreLog"/>, same pipeline shape as the old daily-file sink). Desktop process entry paths ONLY:
    /// ClientHost.RunAsync calls this when the host opened a store — Android's IdNetVpnService never does and keeps its
    /// buffer-only behavior.</summary>
    internal static void AttachStore(ILogStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var writer = IdNetLogging.CreateStoreLog(store, LevelSwitch); // shares the ring gate's switch, so ring and store filter identically.
        var previous = Interlocked.Exchange(ref _writer, writer);
        Volatile.Write(ref _store, store);
        try { previous?.Dispose(); } catch { /* flush-on-replace is best effort */ }
    }

    /// <summary>Detaches and closes the current store writer (drain + close; queued lines land in the store first — the exact
    /// flush discipline the old DetachFileSink had). Idempotent — called from ClientHost's shutdown path so the last lines are
    /// persisted on a graceful stop. Clears <see cref="Store"/> afterwards, returning /api/logs to ring-only answers.</summary>
    internal static void DetachStore()
    {
        var writer = Interlocked.Exchange(ref _writer, null);
        try { writer?.Dispose(); } catch { /* teardown must never fail over log flushing */ }
        Volatile.Write(ref _store, null); // detached state == Android posture: no file part anywhere, ring only.
    }

    private static DateTime TruncateToMilliseconds(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
}
