using System.Globalization;

namespace IdNet.Core.Logging;

/// <summary>One immutable log line: UTC timestamp + level + message. The canonical on-disk form rendered by
/// <see cref="Render"/> is <c>[2026-10-19T12:33:05.123Z] [warn] message</c> — ISO-8601 UTC with milliseconds, lowercase level token,
/// then a single space and the raw message (which may itself contain anything). <see cref="TryParse"/> reads exactly that format back,
/// so any process version's files stay queryable; lines it does not match are considered corrupt. Timestamps normalize to UTC at
/// construction: Local values convert, Unspecified ones are taken as already-UTC.</summary>
public sealed record LogEntry
{
    /// <summary>The timestamp portion of a rendered line: fixed-width 24 chars (`yyyy-MM-ddTHH:mm:ss.fffZ`).</summary>
    private const int TimestampLength = 24;

    internal const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public LogEntry(DateTime timestampUtc, LogLevel level, string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        TimestampUtc = NormalizeToUtc(timestampUtc);
        Level = level;
        Message = message;
    }

    /// <summary>When the line was logged (always Kind=Utc).</summary>
    public DateTime TimestampUtc { get; init; }

    /// <summary>Severity of the line.</summary>
    public LogLevel Level { get; init; }

    /// <summary>The raw message text — never null, may be empty and may contain any characters (including brackets).</summary>
    public string Message { get; init; }

    /// <summary>Renders the canonical line form `[2026-10-19T12:33:05.123Z] [warn] message`. An empty message still renders with its
    /// trailing space, which is what makes render → <see cref="TryParse"/> an exact round-trip.</summary>
    public string Render() => $"[{FormatTimestamp(TimestampUtc)}] [{Token(Level)}] {Message}";

    /// <summary>Parses one canonical line. Returns false (and a null entry) for anything that is not exactly the rendered format —
    /// wrong brackets, bad timestamp, unknown level token — so callers scanning files simply skip corrupt lines.</summary>
    public static bool TryParse(string? line, out LogEntry? entry)
    {
        entry = null;

        // Shortest possible canonical line: "[<24-char ts>] [info] " with an empty message.
        if (line is not { Length: >= TimestampLength + 10 } || line[0] != '[')
        {
            return false;
        }

        int timestampEnd = line.IndexOf(']', 1); // a canonical timestamp never contains ']' — the first one closes it.
        if (timestampEnd - 1 != TimestampLength || !DateTime.TryParseExact(
                line.Substring(1, TimestampLength),
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var timestampUtc))
        {
            return false;
        }

        int levelStart = timestampEnd + 3; // "] [" — a single space between the two bracketed fields.
        if (line[timestampEnd + 1] != ' ' || line[timestampEnd + 2] != '[')
        {
            return false;
        }

        int levelEnd = line.IndexOf(']', levelStart); // first ']' after "[ " ends the level token, whatever follows is message.
        if (levelEnd < 0 || levelEnd + 1 >= line.Length || line[levelEnd + 1] != ' ')
        {
            return false;
        }

        LogLevel? level = ParseLevel(line.Substring(levelStart, levelEnd - levelStart));
        if (level is null)
        {
            return false; // unknown token: corrupt or from a future format — skip rather than guess.
        }

        entry = new LogEntry(timestampUtc, level.Value, line.Substring(levelEnd + 2));
        return true;
    }

    private static string FormatTimestamp(DateTime timestampUtc) =>
        timestampUtc.ToString(TimestampFormat, CultureInfo.InvariantCulture);

    internal static DateTime NormalizeToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    private static string Token(LogLevel level) => level switch
    {
        LogLevel.Debug => "debug",
        LogLevel.Info => "info",
        LogLevel.Warn => "warn",
        LogLevel.Error => "error",
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, null),
    };

    private static LogLevel? ParseLevel(string token) => token switch
    {
        "debug" => LogLevel.Debug,
        "info" => LogLevel.Info,
        "warn" => LogLevel.Warn,
        "error" => LogLevel.Error,
        _ => null,
    };
}
