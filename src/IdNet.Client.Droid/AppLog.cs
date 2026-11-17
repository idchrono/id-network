using System.Text;
using IdNet.Core.Logging;
using Serilog.Core;
using Serilog.Events;

namespace IdNet.Client.Droid;

/// <summary>Process-wide ring buffer of timestamped, leveled lines, shown in the app's log panel and mirrored to logcat.
/// Deliberately static and lock-based: it must be writable from the tunnel service's worker threads as well as the UI.
/// Levels follow the desktop client (plan log-levels-serilog): <see cref="Debug"/> (every diag channel), <see cref="Info"/>
/// (lifecycle), <see cref="Warn"/> (degradation / retry / fallback), <see cref="Error"/> (did not happen, will not heal).
/// Logcat output goes through a Serilog logger with a tiny logcat sink (priority = level, tag `idnet`); there is NO file sink —
/// Android stays buffer-only. The minimum level is the client default (<see cref="IdNet.Client.AppLog.ClientDefaultLevel"/>).</summary>
public static class AppLog
{
    private const int MaxLines = 500;

    /// <summary>The logcat tag: `adb logcat -s idnet` shows every line (AndroidTun's direct logcat lines use it too).</summary>
    internal const string Tag = "idnet";

    // One ring slot: the legacy `HH:mm:ss.fff message` render (copy/share + panel text) and its level (panel marker/colour only).
    private sealed record Line(LogLevel Level, string Legacy);

    private static readonly object Gate = new();
    private static readonly Queue<Line> Lines = new();
    private static readonly LoggingLevelSwitch LevelSwitch = new(CanonicalLogFormatter.ToSerilogLevel(IdNet.Client.AppLog.ClientDefaultLevel)); // gates the ring and logcat alike.
    private static readonly Logger Logcat = new Serilog.LoggerConfiguration()
        .MinimumLevel.ControlledBy(LevelSwitch)
        .WriteTo.Sink(new LogcatSink())
        .CreateLogger(); // process-lifetime, never disposed: the sink is synchronous and holds nothing to flush.

    /// <summary>Raised after every line, from whichever thread logged it — UI subscribers must marshal.</summary>
    public static event Action? Changed;

    public static void Debug(string message) => Log(LogLevel.Debug, message);

    public static void Info(string message) => Log(LogLevel.Info, message);

    public static void Warn(string message) => Log(LogLevel.Warn, message);

    public static void Error(string message) => Log(LogLevel.Error, message);

    /// <summary>Logs at a level chosen at runtime (e.g. the tunnel service's notification lines); the four named methods are the usual entry points.</summary>
    internal static void Log(LogLevel level, string message)
    {
        if (level < CanonicalLogFormatter.ToLogLevel(LevelSwitch.MinimumLevel))
        {
            return;
        }

        var legacy = $"{DateTime.Now:HH:mm:ss.fff} {message}"; // unchanged pre-levels format (local time, no marker).
        lock (Gate)
        {
            Lines.Enqueue(new Line(level, legacy));
            while (Lines.Count > MaxLines)
            {
                Lines.Dequeue();
            }
        }

        try { Logcat.Write(CanonicalLogFormatter.ToEvent(new LogEntry(DateTime.UtcNow, level, message))); } catch { /* logcat is best effort — the ring keeps the line */ }
        Changed?.Invoke();
    }

    public static int LineCount { get { lock (Gate) { return Lines.Count; } } }

    /// <summary>Drops every buffered line (UI "Clear log"); subscribers refresh so the panel empties immediately.</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            Lines.Clear();
        }

        Changed?.Invoke();
    }

    /// <summary>The whole ring as legacy `HH:mm:ss.fff message` lines joined by \n — the unchanged copy/share format (no level marker).</summary>
    public static string Snapshot()
    {
        lock (Gate)
        {
            return new StringBuilder().AppendJoin('\n', Lines.Select(l => l.Legacy)).ToString();
        }
    }

    /// <summary>The ring with each line's level, oldest first — what the log panel renders (marker + colour per line).</summary>
    public static IReadOnlyList<(LogLevel Level, string Text)> LeveledLines()
    {
        lock (Gate)
        {
            return [.. Lines.Select(l => (l.Level, l.Legacy))];
        }
    }

    /// <summary>Serilog → logcat with the matching priority: debug → Log.Debug, info → Log.Info, warn → Log.Warn, error → Log.Error.
    /// Messages are literal text (<see cref="CanonicalLogFormatter.ToEvent"/>), so `{x}` in a message is never treated as a template.</summary>
    private sealed class LogcatSink : ILogEventSink
    {
        public void Emit(LogEvent logEvent)
        {
            var message = logEvent.RenderMessage(System.Globalization.CultureInfo.InvariantCulture);
            switch (CanonicalLogFormatter.ToLogLevel(logEvent.Level))
            {
                case LogLevel.Debug: global::Android.Util.Log.Debug(Tag, message); break;
                case LogLevel.Info: global::Android.Util.Log.Info(Tag, message); break;
                case LogLevel.Warn: global::Android.Util.Log.Warn(Tag, message); break;
                default: global::Android.Util.Log.Error(Tag, message); break;
            }
        }
    }
}
