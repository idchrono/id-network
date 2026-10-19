namespace IdNet.Core.Logging;

/// <summary>Static query reader over the day files written by <see cref="FileLogSink"/>: filters `<dir>/<prefix>-YYYYMMDD.log` by an
/// optional inclusive UTC from/to window, a level floor and/or exact level, and an ordinal (case-sensitive) substring match. Only files
/// whose date intersects the requested window are opened when `fromUtc`/`toUtc` are present; corrupt lines are skipped silently and a
/// missing directory yields an empty result rather than throwing — incident tooling must stay usable over half-written or damaged logs.</summary>
public static class LogFileReader
{
    /// <summary>Hard cap on entries returned by one query (files are read oldest-day-first; the scan stops once this many match).</summary>
    public const int DefaultMaxEntries = 5000;

    /// <summary>Returns matching entries in chronological order. `fromUtc`/`toUtc` bound the entry timestamp inclusively and may be given
    /// as any DateTimeKind (converted to UTC); pass both null for "all days". Set at most one of `minLevel` / `exactLevel` normally — if
    /// both are supplied they AND together. Returns at most `maxEntries` lines.</summary>
    public static IReadOnlyList<LogEntry> Query(
        string directory,
        string prefix,
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        LogLevel? minLevel = null,
        LogLevel? exactLevel = null,
        string? contains = null,
        int maxEntries = DefaultMaxEntries)
    {
        var results = new List<LogEntry>();
        if (maxEntries <= 0 || !Directory.Exists(directory))
        {
            return results; // missing directory is a normal state before the first log line was ever written.
        }

        DateTime? fromInstant = null;
        DateTime? toInstant = null;
        if (fromUtc.HasValue)
        {
            var fromValue = LogEntry.NormalizeToUtc(fromUtc.Value);
            fromInstant = fromValue;
        }

        if (toUtc.HasValue)
        {
            var toValue = LogEntry.NormalizeToUtc(toUtc.Value);
            toInstant = toValue;
        }

        if (fromInstant > toInstant)
        {
            return results; // inverted window matches nothing.
        }

        List<DateTime> days = []; // file dates intersecting the window, ascending — day files are chronological within and across each other.
        try
        {
            foreach (var path in Directory.GetFiles(directory, $"{prefix}-*.log"))
            {
                if (!FileLogSink.TryParseDayFromFileName(Path.GetFileName(path), prefix, out var day)
                    || (fromInstant.HasValue && day < fromInstant.Value.Date)
                    || (toInstant.HasValue && day > toInstant.Value.Date))
                {
                    continue; // foreign file or entirely outside the requested window.
                }

                days.Add(day);
            }
        }
        catch (Exception)
        {
            return results; // enumeration raced with deletion/permissions — treat like "nothing readable".
        }

        days.Sort();

        foreach (var day in days)
        {
            var path = Path.Combine(directory, $"{prefix}-{day:yyyyMMdd}.log");
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    if (!LogEntry.TryParse(line, out var entry) || !Matches(entry!, fromInstant, toInstant, minLevel, exactLevel, contains))
                    {
                        continue; // corrupt or filtered-out lines are skipped silently.
                    }

                    results.Add(entry!);
                    if (results.Count >= maxEntries)
                    {
                        return SortAndTrim(results); // day-ordered scan means what we have already holds the earliest matches.
                    }
                }
            }
            catch (Exception)
            {
                continue; // unreadable/locked file: skip it, keep serving results from the rest of the window.
            }
        }

        return SortAndTrim(results);
    }

    private static bool Matches(LogEntry entry, DateTime? fromInstant, DateTime? toInstant, LogLevel? minLevel, LogLevel? exactLevel, string? contains)
    {
        if (fromInstant.HasValue && entry.TimestampUtc < fromInstant.Value)
        {
            return false;
        }

        if (toInstant.HasValue && entry.TimestampUtc > toInstant.Value)
        {
            return false;
        }

        if (minLevel.HasValue && entry.Level < minLevel.Value)
        {
            return false;
        }

        if (exactLevel.HasValue && entry.Level != exactLevel.Value)
        {
            return false;
        }

        // Ordinal substring match, case-sensitive by design — the query endpoint documents this and users paste exact text.
        return string.IsNullOrEmpty(contains) || entry.Message.Contains(contains, StringComparison.Ordinal);
    }

    private static IReadOnlyList<LogEntry> SortAndTrim(List<LogEntry> results)
    {
        // OrderBy is stable: same-timestamp lines keep their file order (write order), which is the honest tie-break.
        return [.. results.OrderBy(e => e.TimestampUtc)];
    }
}
