using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace IdNet.Core.Logging;

/// <summary>Static query reader over the day files written by <see cref="UtcDailyFileSink"/> (via <see cref="IdNetLogging"/>): filters `<dir>/<prefix>-YYYYMMDD.log` by an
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
                if (!UtcDailyFileSink.TryParseDayFromFileName(Path.GetFileName(path), prefix, out var day)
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
                foreach (var line in ReadLiveLines(path))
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

    /// <summary>Uncapped forward (chronological, oldest-day-first) lazy stream over the day files intersecting an inclusive UTC window —
    /// the download counterpart of <see cref="Query"/>: same file selection (<c>`<prefix>-YYYYMMDD.log`</c> names inside `directory` only),
    /// corrupt lines skipped silently, unreadable files skipped, missing directory yields nothing. Unlike Query there is NO entry cap and
    /// no materialization: callers stream into a response writer and stop whenever they like (the endpoint enforces its own byte budget).
    /// Only the timestamp window is applied here; text/level predicates stay caller-side so one pass serves every filter combination.</summary>
    public static IEnumerable<LogEntry> Enumerate(
        string directory,
        string prefix,
        DateTime? fromUtc = null,
        DateTime? toUtc = null)
    {
        if (!Directory.Exists(directory))
        {
            yield break; // missing directory is a normal state before the first log line was ever written.
        }

        var fromInstant = fromUtc.HasValue ? LogEntry.NormalizeToUtc(fromUtc.Value) : (DateTime?)null;
        var toInstant = toUtc.HasValue ? LogEntry.NormalizeToUtc(toUtc.Value) : (DateTime?)null;
        if (fromInstant > toInstant)
        {
            yield break; // inverted window matches nothing — same contract as Query.
        }

        List<DateTime> days = [];
        try
        {
            foreach (var path in Directory.GetFiles(directory, $"{prefix}-*.log"))
            {
                if (!UtcDailyFileSink.TryParseDayFromFileName(Path.GetFileName(path), prefix, out var day)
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
            yield break; // enumeration raced with deletion/permissions — treat like "nothing readable".
        }

        days.Sort();

        foreach (var day in days)
        {
            var path = Path.Combine(directory, $"{prefix}-{day:yyyyMMdd}.log");
            IEnumerator<LogEntry>? dayLines = null;
            try
            {
                dayLines = ReadDayFiltered(path, fromInstant, toInstant).GetEnumerator();
            }
            catch (Exception)
            {
                continue; // unreadable/locked file: skip it, keep streaming the rest of the window.
            }

            using (dayLines)
            {
                while (true)
                {
                    LogEntry? entry;
                    try
                    {
                        if (!dayLines.MoveNext())
                        {
                            break;
                        }

                        entry = dayLines.Current;
                    }
                    catch (Exception)
                    {
                        break; // mid-file IO error: abandon this day, same posture as Query's per-file catch.
                    }

                    yield return entry; // legal here: no enclosing try/catch around this yield (CS1626).
                }
            }
        }
    }

    private static IEnumerable<LogEntry> ReadDayFiltered(string path, DateTime? fromInstant, DateTime? toInstant)
    {
        foreach (var line in ReadLiveLines(path))
        {
            if (!LogEntry.TryParse(line, out var entry))
            {
                continue; // corrupt lines are skipped silently, same posture as every other reader path.
            }

            if ((!fromInstant.HasValue || entry!.TimestampUtc >= fromInstant.Value)
                && (!toInstant.HasValue || entry!.TimestampUtc <= toInstant.Value))
            {
                yield return entry!;
            }
        }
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

    /// <summary>Block size for the backward block reads of <see cref="QueryBackward"/> (~256 KiB per the plan). Internal seam so tests can
    /// force many tiny blocks and exercise the partial-line stitching without megabytes of fixture logs.</summary>
    internal static int BackwardBlockSize = 256 * 1024;

    /// <summary>Work cap on one <see cref="QueryBackward"/> page: raw bytes read from disk before the scan stops with `WorkCapped` and a
    /// resumable cursor. Internal seam so tests can force a mid-file stop without building 32 MiB of logs.</summary>
    internal static long MaxBytesPerPageOverride = 32L * 1024 * 1024;

    /// <summary>Wall-clock work cap in milliseconds on one <see cref="QueryBackward"/> page (same resume semantics).</summary>
    internal static int MaxMillisecondsPerPageOverride = 1000;

    /// <summary>Newest-first page over the day files plus an opaque resumable cursor for "load older" — the paged counterpart of
    /// <see cref="Query"/>, which stays byte-for-byte behaviorally intact for its callers. Day files are iterated DESCENDING by date;
    /// within a day the file is scanned backwards from the cursor offset (or EOF) in ~256 KiB blocks, stitching line boundaries and
    /// skipping a leading partial block fragment whose start is not file position 0. Filters: inclusive UTC window (any DateTimeKind),
    /// explicit <see cref="LogPageQuery.Levels"/> set membership when non-null, `Contains` must match AND `Exclude` must not (ordinal or
    /// case-insensitive per <see cref="LogPageQuery.CaseSensitive"/>), and with Regex=true the pattern matches the MESSAGE only under
    /// <see cref="RegexOptions.NonBacktracking"/> (+ IgnoreCase unless CaseSensitive). A still-invalid pattern simply never matches —
    /// endpoints pre-validate syntax. The scan stops at Limit matches, after 32 MiB read, or after ~1000 ms elapsed: the latter two
    /// return what matched so far with `WorkCapped = true` and a resumable cursor at the reached line boundary (never mid-line, so no
    /// line can slip between pages); sink appends never invalidate issued cursors. Corrupt lines are skipped silently and IO trouble
    /// (missing dir, locked file, garbage cursor) yields an empty page rather than throwing — same posture as <see cref="Query"/>.
    /// Returned entries are newest-first; `NextCursor == null` means "no older entries exist".</summary>
    public static (IReadOnlyList<LogEntry> Entries, string? NextCursor, bool WorkCapped) QueryBackward(
        string directory, string prefix, LogPageQuery q, string? cursor = null)
    {
        var results = new List<LogEntry>(); // collected in scan order = newest first.
        if (!Directory.Exists(directory))
        {
            return (results, null, false); // missing directory is a normal state before the first log line was ever written.
        }

        var query = q ?? new LogPageQuery();
        var limit = Math.Clamp(query.Limit <= 0 ? DefaultMaxEntries : query.Limit, 1, DefaultMaxEntries);

        DateTime? fromInstant = null;
        DateTime? toInstant = null;
        if (query.FromUtc.HasValue)
        {
            var fromValue = LogEntry.NormalizeToUtc(query.FromUtc.Value);
            fromInstant = fromValue;
        }

        if (query.ToUtc.HasValue)
        {
            var toValue = LogEntry.NormalizeToUtc(query.ToUtc.Value);
            toInstant = toValue;
        }

        if (fromInstant > toInstant)
        {
            return (results, null, false); // inverted window matches nothing.
        }

        Regex? regex = null;
        if (query.Regex && !string.IsNullOrEmpty(query.Contains))
        {
            try
            {
                var options = RegexOptions.Compiled | RegexOptions.NonBacktracking;
                if (!query.CaseSensitive)
                {
                    options |= RegexOptions.IgnoreCase;
                }

                regex = new Regex(query.Contains!, options);
            }
            catch (ArgumentException)
            {
                return (results, null, false); // invalid pattern: documented as "no matches" — the endpoint pre-validates syntax.
            }
        }

        // Cursor day is a hard upper bound on which files may be opened: days newer than it were fully consumed by earlier pages and
        // lines appended there since are deliberately invisible ("new lines above a cursor are simply not seen by older pages").
        string? resumeDayKey = null;
        long cursorOffset = -1;
        if (cursor is not null && !TryDecodeCursor(cursor, out resumeDayKey, out cursorOffset))
        {
            return (results, null, false); // undecodable/garbage cursor → empty page + null cursor (endpoints pre-validate the shape).
        }

        List<DateTime> days = []; // file dates intersecting the window, descending — newest content first.
        try
        {
            foreach (var path in Directory.GetFiles(directory, $"{prefix}-*.log"))
            {
                if (!UtcDailyFileSink.TryParseDayFromFileName(Path.GetFileName(path), prefix, out var day)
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
            return (results, null, false); // enumeration raced with deletion/permissions — treat like "nothing readable".
        }

        days.Sort();
        days.Reverse();

        var stopwatch = Stopwatch.StartNew();
        long bytesRead = 0;
        var byteCap = MaxBytesPerPageOverride;
        var msCap = MaxMillisecondsPerPageOverride;
        string? nextCursor = null;
        var workCapped = false;
        var done = false;

        for (int i = 0; i < days.Count && !done; i++)
        {
            var day = days[i];
            var dayKey = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            if (resumeDayKey is not null && string.CompareOrdinal(dayKey, resumeDayKey) > 0)
            {
                continue; // newer than the cursor's day: already served by earlier pages.
            }

            var upperBound = resumeDayKey is not null && dayKey == resumeDayKey ? cursorOffset : -1L; // only the cursor's own day honors the offset; older days start at EOF.
            var path = Path.Combine(directory, $"{prefix}-{dayKey}.log");
            try
            {
                using var stream = OpenLive(path);
                long hi = upperBound < 0 ? stream.Length : Math.Min(upperBound, stream.Length); // clamp defensively against truncation.
                var carry = Array.Empty<byte>(); // physically [hi, hi + carry.Length): tail half of one line that starts below `hi`.

                while (true)
                {
                    if (results.Count >= limit)
                    {
                        break; // page full — NextCursor was set when the boundary line was collected.
                    }

                    if (hi <= 0)
                    {
                        break; // day exhausted below position 0 → continue with the previous day at EOF (a leftover carry from a corrupt cursor offset dies here).
                    }

                    // Cap only where a safe resume point exists: bare boundary, or just past a carried half-line's terminator. A carry
                    // still missing its terminator (pathological single line spanning blocks up to an unterminated EOF) defers the cap by
                    // at most one line's bytes rather than risking a duplicate re-scan from EOF.
                    var capPoint = hi + carry.LongLength;
                    if ((carry.Length == 0 || carry[^1] == (byte)'\n') && (bytesRead >= byteCap || stopwatch.ElapsedMilliseconds >= msCap))
                    {
                        workCapped = true;
                        nextCursor = EncodeCursor(dayKey, capPoint); // returned lines sit above it; the carried half-line is re-stitched later.
                        done = true;
                        break;
                    }

                    var blockStart = Math.Max(0, hi - BackwardBlockSize);
                    var chunk = new byte[hi - blockStart];
                    ReadFully(stream, blockStart, chunk);
                    bytesRead += chunk.LongLength;

                    var view = new byte[chunk.LongLength + carry.LongLength]; // physically contiguous [blockStart, hi + carry.Length).
                    Buffer.BlockCopy(chunk, 0, view, 0, chunk.Length);
                    Buffer.BlockCopy(carry, 0, view, chunk.Length, carry.Length);
                    carry = Array.Empty<byte>();
                    var frontierIsEof = blockStart + view.LongLength == stream.Length; // top edge of the stitched view coincides with EOF.

                    var scan = ScanViewBackward(view, blockStart, frontierIsEof, results, fromInstant, toInstant, query, regex, limit);
                    if (scan.Kind == ViewScanKind.Filled)
                    {
                        nextCursor = EncodeCursor(dayKey, scan.ResumeOffset!.Value); // start of the oldest returned line.
                        done = true;
                        break;
                    }

                    if (scan.Kind == ViewScanKind.Partial)
                    {
                        var carryLen = (int)scan.ResumeOffset!.Value; // bytes at the bottom that are half of a line starting below blockStart.
                        carry = new byte[carryLen];
                        Buffer.BlockCopy(view, 0, carry, 0, carryLen);
                    }

                    hi = blockStart; // rest of the view consumed without filling the page.
                }
            }
            catch (Exception)
            {
                continue; // unreadable/locked file: skip it, keep serving pages from the older days of the window.
            }
        }

        return (results, nextCursor, workCapped);
    }

    private enum ViewScanKind
    {
        /// <summary>The whole view was consumed — every complete line in it was emitted or filtered out.</summary>
        Done,

        /// <summary>The page filled mid-view; ResumeOffset is the byte offset of the oldest collected line's start.</summary>
        Filled,

        /// <summary>The bottom segment is the tail half of a line starting below this block; ResumeOffset is its length for stitching.</summary>
        Partial,

        /// <summary>The top edge cuts through a line (only hand-crafted mid-line cursor offsets can do this): untrustworthy remainder, skip the day.</summary>
        Corrupt,
    }

    /// <summary>Scans one stitched backward view (bytes `[viewStartAbs, viewStartAbs + view.Length)` whose top edge is EOF or a line-start
    /// boundary) newest-line-first, appending matches to `results`. A line is only ever emitted when BOTH its boundaries are visible in
    /// this view: start = a '\n' inside the view or physical offset 0, end = its own '\n' or the file's EOF. That rule plus returning the
    /// oldest collected line's start as the resume point means no line can slip between two blocks or two pages — and corrupt lines fail
    /// <see cref="LogEntry.TryParse"/> and vanish silently.</summary>
    private static (ViewScanKind Kind, long? ResumeOffset) ScanViewBackward(
        byte[] view,
        long viewStartAbs,
        bool frontierIsEof,
        List<LogEntry> results,
        DateTime? fromInstant,
        DateTime? toInstant,
        LogPageQuery q,
        Regex? regex,
        int limit)
    {
        var pos = view.Length; // exclusive within-view edge of the not-yet-consumed region.
        while (pos > 0)
        {
            var terminated = view[pos - 1] == (byte)'\n'; // does the current newest line end with its own delimiter here?
            if (!terminated && !frontierIsEof)
            {
                return (ViewScanKind.Corrupt, null); // top edge mid-line: hand-crafted cursor into a line interior — nothing trustworthy left.
            }

            var textEnd = terminated ? pos - 1 : pos; // drop the '\n' delimiter…
            if (textEnd > 0 && view[textEnd - 1] == '\r')
            {
                textEnd--; // …and a CR before it (tolerate CRLF files even though the engine writes LF on Linux).
            }

            var nl = LastIndexOfNewline(view, textEnd); // start boundary: terminator of the NEXT-older line.
            if (nl < 0 && viewStartAbs != 0)
            {
                return (ViewScanKind.Partial, pos); // tail half of a line starting below this block — stitch it in the next read down.
            }

            if (textEnd > nl + 1 || (nl < 0 && textEnd > 0)) // empty lines between consecutive newlines fail TryParse anyway — skip cheaply.
            {
                var line = Encoding.UTF8.GetString(view, nl + 1, textEnd - nl - 1);
                if (LogEntry.TryParse(line, out var entry) && MatchesPaged(entry!, fromInstant, toInstant, q, regex))
                {
                    results.Add(entry!);
                    if (results.Count >= limit)
                    {
                        return (ViewScanKind.Filled, nl >= 0 ? viewStartAbs + nl + 1 : viewStartAbs); // oldest returned line's start.
                    }
                }
            }

            pos = nl + 1; // step down past the consumed line (+ its delimiter); when nl < 0 this exits at 0.
        }

        return (ViewScanKind.Done, null);
    }

    private static int LastIndexOfNewline(byte[] buffer, int endExclusive)
    {
        for (var i = endExclusive - 1; i >= 0; i--)
        {
            if (buffer[i] == (byte)'\n')
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Paged-surface filter: inclusive UTC window, explicit level-set membership when non-null, Contains AND NOT Exclude under the
    /// configured comparison, and Regex mode matching the MESSAGE only (the pattern never sees the timestamp/level prefix).</summary>
    private static bool MatchesPaged(LogEntry entry, DateTime? fromInstant, DateTime? toInstant, LogPageQuery q, Regex? regex)
    {
        if (fromInstant.HasValue && entry.TimestampUtc < fromInstant.Value)
        {
            return false;
        }

        if (toInstant.HasValue && entry.TimestampUtc > toInstant.Value)
        {
            return false;
        }

        if (q.Levels is not null && !q.Levels.Contains(entry.Level))
        {
            return false;
        }

        var comparison = q.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!string.IsNullOrEmpty(q.Exclude) && entry.Message.Contains(q.Exclude!, comparison))
        {
            return false;
        }

        if (regex is not null)
        {
            return regex.IsMatch(entry.Message); // message-only match — compiled NonBacktracking (+ IgnoreCase unless CaseSensitive).
        }

        return string.IsNullOrEmpty(q.Contains) || entry.Message.Contains(q.Contains!, comparison);
    }

    private static void ReadFully(FileStream stream, long offset, byte[] buffer)
    {
        stream.Position = offset;
        var done = 0;
        while (done < buffer.Length)
        {
            var n = stream.Read(buffer, done, buffer.Length - done);
            if (n <= 0)
            {
                break; // torn read at EOF: the short remainder decodes as-is and corrupt content fails TryParse.
            }

            done += n;
        }
    }

    private static string EncodeCursor(string dayKey, long offset) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{dayKey}:{offset}"));

    /// <summary>Parses the opaque base64 `<yyyyMMdd>:<byteOffset>` cursor. False (→ empty page per QueryBackward docs) unless it decodes to
    /// exactly that shape with a real calendar date and an offset of -1 (EOF-of-day) or a non-negative byte position.</summary>
    private static bool TryDecodeCursor(string cursor, out string dayKey, out long offset)
    {
        dayKey = "";
        offset = -1;

        string raw;
        try
        {
            raw = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
        }
        catch (FormatException)
        {
            return false; // not even valid base64.
        }

        var parts = raw.Split(':');
        if (parts.Length != 2
            || !DateTime.TryParseExact(parts[0], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            || !long.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out offset))
        {
            return false; // wrong shape / bogus date / non-numeric offset.
        }

        if (offset != -1 && offset < 0)
        {
            return false; // only -1 is legal for negative offsets.
        }

        dayKey = parts[0];
        return true;
    }

    /// <summary>Opens a day file for reading while the engine may still hold it open for appending: Windows refuses a
    /// `FileShare.Read` reader once a writer owns the handle (the live file then read as empty), so readers share ReadWrite +
    /// Delete (retention may prune the file underneath a long scan).</summary>
    private static FileStream OpenLive(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>`File.ReadLines` with the live-file share mode of <see cref="OpenLive"/> (UTF-8, BOM-tolerant, lazy).</summary>
    private static IEnumerable<string> ReadLiveLines(string path)
    {
        using var reader = new StreamReader(OpenLive(path), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }
}

/// <summary>Filter/page options for <see cref="LogFileReader.QueryBackward"/>: inclusive UTC window (`FromUtc`/`ToUtc`, any DateTimeKind),
/// explicit level set (null = all levels), `Contains` must match AND `Exclude` must not under the ordinal/case-insensitive comparison chosen
/// by `CaseSensitive`, Regex mode over the message only, and a page size clamped to `[1, LogFileReader.DefaultMaxEntries]` inside.</summary>
public sealed record LogPageQuery(
    DateTime? FromUtc = null,
    DateTime? ToUtc = null,
    IReadOnlySet<LogLevel>? Levels = null,   // explicit set; null = all levels
    string? Contains = null,
    string? Exclude = null,
    bool CaseSensitive = false,
    bool Regex = false,
    int Limit = LogFileReader.DefaultMaxEntries);

/// <summary>Internal seam exposing the opaque base64 `<yyyyMMdd>:<byteOffset>` cursor format of <see cref="LogFileReader.QueryBackward"/>
/// so tests can build day-crossing cursors directly. `DayKey` is an 8-digit UTC date; offset `-1` means "EOF of that day".</summary>
internal static class LogPageCursor
{
    public static string Encode(string dayKey, long offset) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{dayKey}:{offset}"));
}
