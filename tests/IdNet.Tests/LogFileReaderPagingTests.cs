using System.Diagnostics;
using System.Text;
using IdNet.Core.Logging;

namespace IdNet.Tests;

/// <summary>The paged newest-first reader (<see cref="LogFileReader.QueryBackward"/>): reverse pages concatenate to the forward
/// <see cref="LogFileReader.Query"/> result reversed (multi-day, corrupt lines included); no dupes or gaps across cursors while new lines
/// append between fetches; inclusive UTC window / level-set / Contains-AND-NOT-Exclude / case-sensitivity / message-only NonBacktracking
/// regex semantics; work caps return a partial page that resumes to completion; base64 `<yyyyMMdd>:<offset>` cursor day-crossing with -1
/// meaning EOF-of-day; malformed cursors yield an empty page + null cursor — all without ever throwing on IO trouble.</summary>
public class LogFileReaderPagingTests : IDisposable
{
    private static readonly DateTime Day19 = new(2026, 10, 19, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _dir;

    public LogFileReaderPagingTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "idnet-log-page-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void Reverse_Pages_Concatenate_To_Forward_Query_Reversed_Multi_Day_With_Corrupt_Lines()
    {
        WriteDay(Day19, 3, corruptEvery: 2);
        WriteDay(Day19.AddDays(1), 4, corruptEvery: 3);
        WriteDay(Day19.AddDays(2), 5, corruptEvery: 0);

        var forward = LogFileReader.Query(_dir, "t");
        Assert.True(forward.Count > 10); // fixture sanity: real content plus skipped corrupt lines.

        // Page size 4 forces several pages across all three day files.
        var drained = new List<LogEntry>();
        string? cursor = null;
        var pages = 0;
        while (true)
        {
            var (entries, next, _) = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Limit: 4), cursor);
            pages++;
            drained.AddRange(entries);
            if (next is null)
            {
                break;
            }

            cursor = next;
        }

        Assert.True(pages >= 4, $"expected multiple pages, got {pages}");
        Assert.Equal(forward.Select(e => e.Message).Reverse(), drained.Select(e => e.Message)); // newest-first == forward reversed.
    }

    [Fact]
    public void No_Dupes_Or_Gaps_When_New_Lines_Append_Between_Page_Fetches()
    {
        Write("t-20261019.log", Entries(Day19.AddHours(1), 100, "line"));
        var original = Enumerable.Range(0, 100).Select(i => $"line {i}").ToList();

        var drained = new List<string>();
        string? cursor = null;
        var fetched = 0;
        while (true)
        {
            var (entries, next, _) = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Limit: 7), cursor);
            drained.AddRange(entries.Select(e => e.Message));
            fetched++;
            if (next is null)
            {
                break;
            }

            cursor = next;

            // Grow the file mid-pagination: lines above an issued cursor must stay invisible to the remaining older pages…
            Write("t-20261019.log", Entries(Day19.AddHours(2).AddSeconds(fetched), 5, "late"));
        }

        Assert.Equal(original.AsEnumerable().Reverse(), drained);       // exactly the pre-cursor content, each line once, newest-first.
        Assert.True(fetched >= 14);                                     // appends really happened between fetches.
        Assert.Equal(100 + ((fetched - 1) * 5), LogFileReader.Query(_dir, "t").Count); // …and they are on disk for fresh queries.
    }

    [Fact]
    public void Window_Is_Inclusive_And_Outside_The_Day_Range_Matches_Nothing()
    {
        Write("t-20261019.log",
            new LogEntry(Day19.AddHours(8), LogLevel.Info, "before window"),
            new LogEntry(Day19.AddHours(9).AddMilliseconds(500), LogLevel.Warn, "first in window"),
            new LogEntry(Day19.AddHours(10), LogLevel.Error, "last in window"),
            new LogEntry(Day19.AddHours(11), LogLevel.Info, "after window"));
        Write("t-20261020.log", new LogEntry(Day19.AddDays(1).AddHours(3), LogLevel.Info, "next day"));

        var page = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Day19.AddHours(9).AddMilliseconds(500), Day19.AddHours(10)));
        Assert.Equal(new[] { "last in window", "first in window" }, page.Entries.Select(e => e.Message)); // inclusive both ends, newest first.
        Assert.Null(page.NextCursor);                                                                      // nothing older exists inside the window.

        var future = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Empty(future.Entries);
        Assert.Null(future.NextCursor);
    }

    [Fact]
    public void Levels_Is_Explicit_Set_Membership()
    {
        Write("t-20261019.log",
            new LogEntry(Day19.AddHours(1), LogLevel.Info, "info line"),
            new LogEntry(Day19.AddHours(2), LogLevel.Warn, "warn line"),
            new LogEntry(Day19.AddHours(3), LogLevel.Error, "error line"));

        var picked = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Levels: new HashSet<LogLevel> { LogLevel.Info, LogLevel.Error }));
        Assert.Equal(new[] { "error line", "info line" }, picked.Entries.Select(e => e.Message));

        var all = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery()); // null set → every level.
        Assert.Equal(3, all.Entries.Count);
    }

    [Fact]
    public void Debug_Entries_Page_Backward_And_Respect_The_Levels_Set()
    {
        Write("t-20261019.log",
            new LogEntry(Day19.AddHours(1), LogLevel.Debug, "debug line"),
            new LogEntry(Day19.AddHours(2), LogLevel.Info, "info line"),
            new LogEntry(Day19.AddHours(3), LogLevel.Error, "error line"));

        var all = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery()); // null set -> debug included, newest first.
        Assert.Equal(new[] { "error line", "info line", "debug line" }, all.Entries.Select(e => e.Message));
        Assert.Equal(LogLevel.Debug, all.Entries[^1].Level);

        var debugAndError = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Levels: new HashSet<LogLevel> { LogLevel.Debug, LogLevel.Error }));
        Assert.Equal(new[] { "error line", "debug line" }, debugAndError.Entries.Select(e => e.Message));

        var noDebug = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Levels: new HashSet<LogLevel> { LogLevel.Info, LogLevel.Warn, LogLevel.Error }));
        Assert.Equal(new[] { "error line", "info line" }, noDebug.Entries.Select(e => e.Message));
    }

    [Fact]
    public void Contains_And_Exclude_AND_Together()
    {
        Write("t-20261019.log",
            new LogEntry(Day19.AddHours(1), LogLevel.Info, "alpha timeout"),
            new LogEntry(Day19.AddHours(2), LogLevel.Info, "beta alpha"),
            new LogEntry(Day19.AddHours(3), LogLevel.Info, "gamma"));

        var page = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Contains: "alpha", Exclude: "timeout"));
        Assert.Equal(new[] { "beta alpha" }, page.Entries.Select(e => e.Message)); // must contain AND not exclude.
    }

    [Fact]
    public void Case_Sensitivity_Defaults_Ignores_Flag_Cases_Substring_And_Exclude_Both_Ways()
    {
        Write("t-20261019.log",
            new LogEntry(Day19.AddHours(1), LogLevel.Error, "handshake timeout"),
            new LogEntry(Day19.AddHours(2), LogLevel.Info, "HANDSHAKE ok"),
            new LogEntry(Day19.AddHours(3), LogLevel.Info, "unrelated"));

        var insensitive = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Contains: "handshake"));
        Assert.Equal(2, insensitive.Entries.Count); // default CaseSensitive=false → OrdinalIgnoreCase matches both spellings.

        var sensitive = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Contains: "handshake", CaseSensitive: true));
        Assert.Equal(new[] { "handshake timeout" }, sensitive.Entries.Select(e => e.Message));

        var excludeCi = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Exclude: "HANDSHAKE"));
        Assert.Equal(new[] { "unrelated" }, excludeCi.Entries.Select(e => e.Message)); // ci Exclude kills both handshake lines.

        var excludeCs = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Exclude: "HANDSHAKE", CaseSensitive: true));
        Assert.Equal(new[] { "unrelated", "handshake timeout" }, excludeCs.Entries.Select(e => e.Message)); // cs spares the lowercase one.
    }

    [Fact]
    public void Regex_Matches_Message_Only_And_Honors_Case_Flag()
    {
        Write("t-20261019.log",
            new LogEntry(Day19.AddHours(1), LogLevel.Error, "timeout after 3 retries"),
            new LogEntry(Day19.AddHours(2), LogLevel.Info, "all good"));

        var hits = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Contains: @"after \d+ retr", Regex: true));
        Assert.Equal(new[] { "timeout after 3 retries" }, hits.Entries.Select(e => e.Message));

        // The raw line contains "[error]" and ISO timestamps — a message-only match must not see either…
        Assert.Empty(LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Contains: @"\[|\d{4}-\d{2}", Regex: true)).Entries);

        var ci = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Contains: "TIMEOUT", Regex: true));
        Assert.Single(ci.Entries); // regex is IgnoreCase unless CaseSensitive is set.

        var cs = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Contains: "TIMEOUT", CaseSensitive: true, Regex: true));
        Assert.Empty(cs.Entries);
    }

    [Fact]
    public void Invalid_Regex_Returns_No_Matches_Without_Throwing()
    {
        Write("t-20261019.log", new LogEntry(Day19.AddHours(1), LogLevel.Info, "anything"));

        var page = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Contains: "(unclosed(", Regex: true));
        Assert.Empty(page.Entries);
        Assert.Null(page.NextCursor);
        Assert.False(page.WorkCapped);
    }

    [Fact]
    public void WorkCap_Partial_Page_Resumes_To_Completion()
    {
        const int lines = 500;
        Write("t-20261019.log", Entries(Day19.AddHours(1), lines, "line"));
        var forward = LogFileReader.Query(_dir, "t");

        // Tiny caps force many partial pages; every one must carry a resumable cursor until the file is exhausted.
        (int, long, int) saved = (LogFileReader.BackwardBlockSize, LogFileReader.MaxBytesPerPageOverride, LogFileReader.MaxMillisecondsPerPageOverride);
        try
        {
            LogFileReader.BackwardBlockSize = 300;                  // ~7 short lines per block — also hammers the stitching path.
            LogFileReader.MaxBytesPerPageOverride = 4 * 300;        // stop after four blocks → several capped pages over the ~20 KiB file.
            LogFileReader.MaxMillisecondsPerPageOverride = 60_000;  // keep the byte cap as the only trigger.

            var drained = new List<string>();
            string? cursor = null;
            var cappedPages = 0;
            while (true)
            {
                var (entries, next, capped) = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Limit: 50), cursor);
                drained.AddRange(entries.Select(e => e.Message));
                if (capped)
                {
                    Assert.NotNull(next); // a work-capped page always resumes.
                    cappedPages++;
                }

                if (next is null)
                {
                    break;
                }

                cursor = next;
            }

            Assert.True(cappedPages >= 2, $"expected multiple work-capped pages, got {cappedPages}");
            Assert.Equal(forward.Select(e => e.Message).Reverse(), drained); // resume-to-completion: no dupes, no gaps.
        }
        finally
        {
            (LogFileReader.BackwardBlockSize, LogFileReader.MaxBytesPerPageOverride, LogFileReader.MaxMillisecondsPerPageOverride) = saved;
        }
    }

    [Fact]
    public void Tiny_Blocks_With_Stitching_Lose_Nothing_Across_Days()
    {
        WriteDay(Day19, 6, corruptEvery: 3);
        WriteDay(Day19.AddDays(1), 7, corruptEvery: 0);
        var forward = LogFileReader.Query(_dir, "t");

        int savedBlock = LogFileReader.BackwardBlockSize;
        long savedBytes = LogFileReader.MaxBytesPerPageOverride;
        int savedMs = LogFileReader.MaxMillisecondsPerPageOverride;
        try
        {
            LogFileReader.BackwardBlockSize = 9; // blocks smaller than most lines → the carry/stitch path on nearly every read.
            LogFileReader.MaxBytesPerPageOverride = long.MaxValue / 2;
            LogFileReader.MaxMillisecondsPerPageOverride = 60_000;

            var drained = new List<string>();
            string? cursor = null;
            while (true)
            {
                var (entries, next, _) = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Limit: 5), cursor);
                drained.AddRange(entries.Select(e => e.Message));
                if (next is null)
                {
                    break;
                }

                cursor = next;
            }

            Assert.Equal(forward.Select(e => e.Message).Reverse(), drained);
        }
        finally
        {
            LogFileReader.BackwardBlockSize = savedBlock;
            LogFileReader.MaxBytesPerPageOverride = savedBytes;
            LogFileReader.MaxMillisecondsPerPageOverride = savedMs;
        }
    }

    [Fact]
    public void Newest_Two_Hundred_Of_A_Large_File_Is_Correct_And_Reads_Bounded_Work()
    {
        const int Lines = 500_000; // ~23 MB single day file — far more than one backward block.
        var path = Path.Combine(_dir, "big-20261019.log");
        using (var writer = new StreamWriter(path)) // default UTF-8 without BOM, same on-disk shape as the Serilog engine.
        {
            for (var i = 0; i < Lines; i++)
            {
                writer.WriteLine(new LogEntry(Day19.AddMilliseconds(i), LogLevel.Info, $"line {i}").Render());
            }
        }

        var length = new FileInfo(path).Length;
        var stopwatch = Stopwatch.StartNew();
        var page = LogFileReader.QueryBackward(_dir, "big", new LogPageQuery(Limit: 200));
        stopwatch.Stop();

        Assert.Equal(200, page.Entries.Count);                                                            // the newest 200 regardless of file size…
        Assert.Equal(Enumerable.Range(0, 200).Select(k => $"line {Lines - 1 - k}"), page.Entries.Select(e => e.Message)); // …newest first.
        Assert.False(page.WorkCapped);                                                                    // finished well inside the caps.
        Assert.NotNull(page.NextCursor);

        var raw = Encoding.UTF8.GetString(Convert.FromBase64String(page.NextCursor!));
        var offset = long.Parse(raw.Split(':')[1]);
        Assert.StartsWith("20261019:", raw);                       // same day — no full-file walk was needed to fill the page…
        Assert.InRange(offset, length / 2, length);                // …the cursor sits near EOF…
        Assert.True(length - offset < 512 * 1024, $"page read {length - offset} bytes from the tail"); // …after at most a couple of blocks.
        Assert.True(stopwatch.ElapsedMilliseconds < 3_000, $"first page took {stopwatch.ElapsedMilliseconds} ms over {length} bytes");
    }

    [Fact]
    public void Day_Boundary_Cursor_Transitions_And_Manual_Eof_Of_Day_Cursors()
    {
        WriteDay(Day19, 5, corruptEvery: 0);      // d19: five entries.
        WriteDay(Day19.AddDays(1), 5, corruptEvery: 0);   // d20
        WriteDay(Day19.AddDays(2), 5, corruptEvery: 0);   // d21 (newest)

        var first = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Limit: 7));
        Assert.Equal(7, first.Entries.Count);                       // all of d21 + two newest of d20 → cursor crossed into d20 mid-file.
        Assert.NotNull(first.NextCursor);
        var rawFirst = Encoding.UTF8.GetString(Convert.FromBase64String(first.NextCursor!));
        Assert.StartsWith("20261020:", rawFirst);                   // transition is encoded as the older day with a real byte offset.
        Assert.True(long.Parse(rawFirst.Split(':')[1]) >= 0);

        var rest = DrainFrom("t", first.NextCursor);                // finish the walk — together they must cover everything exactly once.
        Assert.Equal(LogFileReader.Query(_dir, "t").Select(e => e.Message).Reverse().Skip(7), rest.Select(e => e.Message));

        // Manual `-1` cursor = EOF of that day: starts fresh at its newest line; later pages continue into older days.
        var fromD20Eof = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Limit: 5), LogPageCursor.Encode("20261020", -1));
        Assert.Equal(DayMessages(Day19.AddDays(1)).Reverse(), fromD20Eof.Entries.Select(e => e.Message));
        Assert.NotNull(fromD20Eof.NextCursor);                      // page filled on d20's oldest line → resumable below it…
        var afterEof = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Limit: 5), fromD20Eof.NextCursor);
        Assert.Equal(DayMessages(Day19).Reverse(), afterEof.Entries.Select(e => e.Message)); // …d20 has nothing left, so this is all of d19.
        Assert.StartsWith("20261019:", Encoding.UTF8.GetString(Convert.FromBase64String(afterEof.NextCursor!)));
        var tail = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Limit: 5), afterEof.NextCursor);
        Assert.Empty(tail.Entries);                                 // nothing before d19's first byte exists.
        Assert.Null(tail.NextCursor);

        // A manual mid-file offset on the newest day honors the exclusive upper bound: only lines starting below it are visible.
        var d21Bytes = File.ReadAllBytes(Path.Combine(_dir, "t-20261021.log"));
        int firstLineEnd = Array.IndexOf(d21Bytes, (byte)'\n') + 1; // start of line #2 == exclusive cut hiding line #2 and everything newer.
        var cut = LogPageCursor.Encode("20261021", firstLineEnd);
        var aboveCut = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Limit: 1), cut);
        Assert.Equal(new[] { "20261021 entry 1" }, aboveCut.Entries.Select(e => e.Message)); // only the oldest line sits below the cut.
        Assert.StartsWith("20261021:", Encoding.UTF8.GetString(Convert.FromBase64String(aboveCut.NextCursor!)));
    }

    [Fact]
    public void Malformed_Cursors_Return_Empty_Page_And_Null_Cursor()
    {
        WriteDay(Day19, 3, corruptEvery: 0);

        string[] garbage =
        [
            "",                                        // empty string decodes to nothing shaped like a day.
            "!!!not base64!!!",                        // not even base64.
            Convert.ToBase64String(Encoding.UTF8.GetBytes("garbage")),          // valid b64, wrong shape.
            Convert.ToBase64String(Encoding.UTF8.GetBytes("20261019:notanumber")),
            Convert.ToBase64String(Encoding.UTF8.GetBytes("20261019:-5")),      // only -1 is legal for negatives.
            Convert.ToBase64String(Encoding.UTF8.GetBytes("2026-10-19:5")),     // date must be yyyyMMdd.
            Convert.ToBase64String(Encoding.UTF8.GetBytes("20261301:5")),       // impossible calendar date.
            Convert.ToBase64String(Encoding.UTF8.GetBytes("20261019:5:7")),     // too many parts.
        ];

        foreach (var cursor in garbage)
        {
            var page = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(), cursor);
            Assert.Empty(page.Entries);
            Assert.Null(page.NextCursor);
            Assert.False(page.WorkCapped);
        }
    }

    [Fact]
    public void Missing_Directory_And_Inverted_Window_Stay_Mute()
    {
        var missing = Path.Combine(_dir, "does-not-exist");
        var page = LogFileReader.QueryBackward(missing, "t", new LogPageQuery());
        Assert.Empty(page.Entries);
        Assert.Null(page.NextCursor);
        Assert.False(page.WorkCapped);

        WriteDay(Day19, 3, corruptEvery: 0);
        var inverted = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Day19.AddDays(5), Day19)); // from > to matches nothing.
        Assert.Empty(inverted.Entries);
        Assert.Null(inverted.NextCursor);
    }

    [Fact]
    public void Unterminated_Last_Line_Is_Still_Returned()
    {
        var first = new LogEntry(Day19.AddHours(1), LogLevel.Info, "first line").Render();
        var last = new LogEntry(Day19.AddHours(2), LogLevel.Warn, "torn last line");
        File.WriteAllText(Path.Combine(_dir, "t-20261019.log"), first + "\n" + last.Render()); // half-flushed final line without trailing '\n', as a crash can leave.

        var page = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery());
        Assert.Equal(new[] { "torn last line", "first line" }, page.Entries.Select(e => e.Message)); // EOF is its own terminator for the reader.
        Assert.Null(page.NextCursor);
    }

    private static IEnumerable<LogEntry> Entries(DateTime start, int count, string tag) =>
        Enumerable.Range(0, count).Select(i => new LogEntry(start.AddSeconds(i), LogLevel.Info, $"{tag} {i}"));

    private static IEnumerable<string> DayMessages(DateTime day) =>
        Enumerable.Range(1, 5).Select(i => $"{day:yyyyMMdd} entry {i}"); // must match WriteDay's message format exactly.

    /// <summary>Writes five entries for `day` (matching <see cref="DayMessages"/>) with a corrupt junk line after every Nth good one.</summary>
    private void WriteDay(DateTime day, int count, int corruptEvery)
    {
        var lines = new List<string>();
        for (var i = 1; i <= count; i++)
        {
            lines.Add(new LogEntry(day.AddHours(1).AddMinutes(i), LogLevel.Info, $"{day:yyyyMMdd} entry {i}").Render());
            if (corruptEvery > 0 && i % corruptEvery == 0)
            {
                lines.Add("!!! corrupt torn write !!!"); // skipped silently by both readers.
            }
        }

        File.AppendAllLines(Path.Combine(_dir, $"t-{day:yyyyMMdd}.log"), lines);
    }

    private void Write(string fileName, params LogEntry[] entries) =>
        File.AppendAllLines(Path.Combine(_dir, fileName), entries.Select(e => e.Render()));

    private void Write(string fileName, IEnumerable<LogEntry> entries) =>
        File.AppendAllLines(Path.Combine(_dir, fileName), entries.Select(e => e.Render()));

    /// <summary>Drives QueryBackward to exhaustion from `cursor`, returning the messages page-collected (guard against infinite loops).</summary>
    private List<LogEntry> DrainFrom(string prefix, string? cursor)
    {
        var all = new List<LogEntry>();
        for (var guard = 0; guard < 10_000; guard++)
        {
            var (entries, next, _) = LogFileReader.QueryBackward(_dir, prefix, new LogPageQuery(Limit: 5), cursor);
            all.AddRange(entries);
            if (next is null)
            {
                return all;
            }

            cursor = next;
        }

        throw new InvalidOperationException("pagination never terminated");
    }
}
