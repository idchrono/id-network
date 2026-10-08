using System.Text;

namespace IdNet.Client;

/// <summary>Process-wide ring buffer of timestamped lines, shown in the web UI's log panel and mirrored to
/// stderr (so a systemd-managed run shows up in the journal). Deliberately static and lock-based: it must be
/// writable from the engine's worker threads as well as the web server.</summary>
public static class AppLog
{
    private const int MaxLines = 500;

    private static readonly object Gate = new();
    private static readonly Queue<string> Lines = new();

    /// <summary>Raised after every line, from whichever thread logged it — subscribers must marshal.</summary>
    public static event Action? Changed;

    public static void Add(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {message}";
        lock (Gate)
        {
            Lines.Enqueue(line);
            while (Lines.Count > MaxLines)
            {
                Lines.Dequeue();
            }
        }
        try { Console.Error.WriteLine(line); } catch { /* console may be gone (daemonized) — the buffer still keeps the line */ }
        Changed?.Invoke();
    }

    public static int LineCount { get { lock (Gate) { return Lines.Count; } } }

    public static string Snapshot()
    {
        lock (Gate)
        {
            return new StringBuilder().AppendJoin('\n', Lines).ToString();
        }
    }
}
