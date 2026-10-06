using System.Text;

namespace IdNet.Client.Droid;

/// <summary>Process-wide ring buffer of timestamped lines, shown in the app's log panel and mirrored to logcat.
/// Deliberately static and lock-based: it must be writable from the VPN service's worker threads as well as the UI.</summary>
public static class AppLog
{
    private const int MaxLines = 500;

    private static readonly object Gate = new();
    private static readonly Queue<string> Lines = new();

    /// <summary>Raised after every line, from whichever thread logged it — UI subscribers must marshal.</summary>
    public static event Action? Changed;

    public static void Add(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {message}";
        lock (Gate)
        {
            Lines.Enqueue(line);
            while (Lines.Count > MaxLines) Lines.Dequeue();
        }
        Android.Util.Log.Info("idnet", message); // also visible via `adb logcat -s idnet`
        Changed?.Invoke();
    }

    public static int LineCount { get { lock (Gate) return Lines.Count; } }

    /// <summary>Drops every buffered line (UI "Clear log"); subscribers refresh so the panel empties immediately.</summary>
    public static void Clear()
    {
        lock (Gate) Lines.Clear();
        Changed?.Invoke();
    }

    public static string Snapshot()
    {
        lock (Gate) return new StringBuilder().AppendJoin('\n', Lines).ToString();
    }
}
