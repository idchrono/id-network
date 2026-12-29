using System.Diagnostics;
using System.Text;
using IdNet.Core.Logging;
using IdNet.Storage;

namespace IdNet.Tests;

/// <summary>Newest-first paging of <see cref="SqliteLogStore.QueryBackward(LogPageQuery,string?)"/> against the frozen wire semantics
/// inherited from the retired day-file pipeline (plan sqlite-storage-and-server-dashboard task 15 removed the reference backend):
/// chronological entry sequences, page sizes and cursor/workCapped flags across multi-day walks, cross-day-boundary transitions with
/// manual `<yyyyMMdd>:<offset>` cursors (`-1` = EOF-of-day), inclusive windows, level sets, Contains AND-NOT Exclude under both case
/// modes, message-only NonBacktracking regexes, limit clamping to [1, DefaultMaxEntries], and clock-skewed out-of-order timestamps —
/// paged in physical write order. Work-capped partial pages resume to completion without dupes or gaps, appends above an issued cursor
/// stay invisible until a fresh query, malformed cursors answer empty + null, and the newest page over a large table reads bounded work.
/// Enumerate (the download stream) is asserted too. Unterminated-last-line and missing-directory cases were file-format artifacts with
/// no SQLite counterpart by construction (rows always round-trip; the constructor creates the DB).</summary>
public class SqliteLogStorePagingTests : IDisposable
{
    private static readonly DateTime Day19 = new(2026, 10, 19, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Frozen store clock inside the seeded window's retention horizon so open/rollover prunes never touch fixtures.</summary>
    private static readonly DateTime ClockNow = Day19.AddDays(3);

    private readonly string _dbDir; // every test opens its own DB file here.

    public SqliteLogStorePagingTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "idnet-sqlite-page-" + Guid.NewGuid().ToString("N"));
        _dbDir = Path.Combine(root, "db");
        Directory.CreateDirectory(_dbDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(_dbDir)!, recursive: true); // includes pooled -wal/-shm siblings once connections close.
        }
        catch (IOException)
        {
            // Best-effort temp cleanup; a locked leftover file is not a test failure.
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Multi_Day_Paging_Walk_Covers_Everything_Once_Newest_First()
    {
        var store = OpenStore();
        var seeded = SeedDay(store, Day19, 5).Concat(SeedDay(store, Day19.AddDays(1), 4)).Concat(SeedDay(store, Day19.AddDays(2), 5));

        var query = new LogPageQuery(Limit: 4); // forces several pages across all three days.
        var walk = DrainStore(store, query);

        Assert.Equal(seeded.Select(e => e.Message).Reverse(), walk.Messages);                                        // newest-first, each exactly once…
        Assert.True(walk.Pages.Count >= 4, $"expected multiple pages, got {walk.Pages.Count}");                      // …over several full pages…
        Assert.All(walk.Pages.SkipLast(1), p => Assert.True(p.Count == 4 && p.HasCursor));                           // …every page that was continued was full and carried a cursor…
        Assert.False(walk.Pages[^1].HasCursor);                                                                      // …and the walk ends on an exhausted page.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cross_Day_Boundary_And_Manual_Eof_Of_Day_Cursors()
    {
        var store = OpenStore();
        SeedDay(store, Day19, 5);       // d19: five entries.
        SeedDay(store, Day19.AddDays(1), 5);   // d20
        SeedDay(store, Day19.AddDays(2), 5);   // d21 (newest)

        var firstSqlite = store.QueryBackward(new LogPageQuery(Limit: 7));

        Assert.Equal(                                                                                       // all of d21 + two newest of d20.
            DayMessages(Day19.AddDays(2)).Reverse().Concat(DayMessages(Day19.AddDays(1)).Reverse().Take(2)),
            firstSqlite.Entries.Select(e => e.Message));
        Assert.NotNull(firstSqlite.NextCursor);
        var sqliteToken = Decode(firstSqlite.NextCursor!);
        Assert.Equal("20261020", sqliteToken.DayKey); // day-crossing encoding names the partially consumed day…
        Assert.True(sqliteToken.Offset >= 0);         // …with a real row-id cutoff below EOF/-1 in the codec.

        var restSqlite = DrainStoreFrom(store, new LogPageQuery(Limit: 5), firstSqlite.NextCursor).Messages;
        var expectedRest = DayMessages(Day19).Concat(DayMessages(Day19.AddDays(1))).Concat(DayMessages(Day19.AddDays(2)))
            .Reverse().Skip(7);
        Assert.Equal(expectedRest, restSqlite); // together they cover everything exactly once.

        // Manual `-1` cursor = EOF of that day: starts fresh at its newest line; later pages continue into older days.
        var eof = Convert.ToBase64String(Encoding.UTF8.GetBytes("20261020:-1"));
        var fromD20EofSqlite = store.QueryBackward(new LogPageQuery(Limit: 5), eof);
        Assert.Equal(DayMessages(Day19.AddDays(1)).Reverse(), fromD20EofSqlite.Entries.Select(e => e.Message));
        Assert.NotNull(fromD20EofSqlite.NextCursor); // page filled on d20's oldest row → resumable below it…

        var afterEofSqlite = store.QueryBackward(new LogPageQuery(Limit: 5), fromD20EofSqlite.NextCursor);
        Assert.Equal(DayMessages(Day19).Reverse(), afterEofSqlite.Entries.Select(e => e.Message)); // …d20 has nothing left, so this is all of d19.
        Assert.Equal("20261019", Decode(afterEofSqlite.NextCursor!).DayKey);

        var tailSqlite = store.QueryBackward(new LogPageQuery(Limit: 5), afterEofSqlite.NextCursor);
        Assert.Empty(tailSqlite.Entries); // nothing before d19's first row exists.
        Assert.Null(tailSqlite.NextCursor);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Filters_Combined_With_Paging()
    {
        var store = OpenStore();
        Seed(store,
            new LogEntry(Day19.AddHours(1), LogLevel.Error, "handshake timeout"),
            new LogEntry(Day19.AddHours(2), LogLevel.Info, "HANDSHAKE ok"),
            new LogEntry(Day19.AddHours(3), LogLevel.Debug, "timeout after 3 retries"),
            new LogEntry(Day19.AddDays(1).AddHours(1), LogLevel.Warn, "alpha timeout"),
            new LogEntry(Day19.AddDays(1).AddHours(2), LogLevel.Info, "beta alpha"),
            new LogEntry(Day19.AddDays(1).AddHours(3), LogLevel.Info, "gamma ünïcødé ✓"),
            new LogEntry(Day19.AddDays(2).AddHours(1), LogLevel.Error, "TIMEOUT hard"),
            new LogEntry(Day19.AddDays(2).AddHours(2), LogLevel.Debug, "unrelated"));

        var cases = new (LogPageQuery Query, string[] Expected)[]
        {
            (new LogPageQuery(Levels: new HashSet<LogLevel> { LogLevel.Info, LogLevel.Error }, Limit: 2),
                ["TIMEOUT hard", "gamma ünïcødé ✓", "beta alpha", "HANDSHAKE ok", "handshake timeout"]),
            (new LogPageQuery(Contains: "handshake", Limit: 2), // default CaseSensitive=false → OrdinalIgnoreCase both spellings.
                ["HANDSHAKE ok", "handshake timeout"]),
            (new LogPageQuery(Contains: "handshake", CaseSensitive: true, Limit: 2),
                ["handshake timeout"]),
            (new LogPageQuery(Exclude: "HANDSHAKE", Limit: 2), // ci Exclude kills both handshake lines.
                ["unrelated", "TIMEOUT hard", "gamma ünïcødé ✓", "beta alpha", "alpha timeout", "timeout after 3 retries"]),
            (new LogPageQuery(Exclude: "HANDSHAKE", CaseSensitive: true, Limit: 2), // cs spares the lowercase one.
                ["unrelated", "TIMEOUT hard", "gamma ünïcødé ✓", "beta alpha", "alpha timeout", "timeout after 3 retries", "handshake timeout"]),
            (new LogPageQuery(Levels: new HashSet<LogLevel> { LogLevel.Info, LogLevel.Warn }, Contains: "alpha", Exclude: "timeout", Limit: 1),
                ["beta alpha"]),
            (new LogPageQuery(Contains: @"after \d+ retr", Regex: true, Limit: 2),
                ["timeout after 3 retries"]),
            (new LogPageQuery(Contains: @"\[|\d{4}-\d{2}", Regex: true, Limit: 2), Array.Empty<string>()), // message-only match never sees ts/level prefix.
            (new LogPageQuery(Contains: "TIMEOUT", Regex: true, Limit: 2), // regex is IgnoreCase unless CaseSensitive is set…
                ["TIMEOUT hard", "alpha timeout", "timeout after 3 retries", "handshake timeout"]),
            (new LogPageQuery(Contains: "TIMEOUT", CaseSensitive: true, Regex: true, Limit: 2), // …cs matches only the uppercase spellings.
                ["TIMEOUT hard"]),
        };

        foreach (var (query, expected) in cases)
        {
            var sqliteWalk = DrainStore(store, query);
            Assert.Equal(expected, sqliteWalk.Messages); // newest-first over the fixture, page by page…
            Assert.All(sqliteWalk.Pages.SkipLast(1), p => Assert.True(p.Count == query.Limit && p.HasCursor)); // every continued page was full with a cursor…
            Assert.False(sqliteWalk.Pages[^1].HasCursor);                                                      // …and exhaustion ends the walk cleanly.
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Window_Inclusive_At_Millisecond_Bounds_And_Inverted_Empty()
    {
        var store = OpenStore();
        Seed(store,
            new LogEntry(Day19.AddHours(8), LogLevel.Info, "before window"),
            new LogEntry(Day19.AddHours(9).AddMilliseconds(500), LogLevel.Warn, "first in window"),
            new LogEntry(Day19.AddHours(10), LogLevel.Error, "last in window"),
            new LogEntry(Day19.AddHours(11), LogLevel.Info, "after window"),
            new LogEntry(Day19.AddDays(1).AddHours(3), LogLevel.Info, "next day"));

        var window = new LogPageQuery(Day19.AddHours(9).AddMilliseconds(500), Day19.AddHours(10));
        var sqlitePage = store.QueryBackward(window);
        Assert.Equal(new[] { "last in window", "first in window" }, sqlitePage.Entries.Select(e => e.Message)); // inclusive both ends, newest first.
        Assert.Null(sqlitePage.NextCursor); // nothing older exists inside the window.

        var future = new LogPageQuery(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Empty(store.QueryBackward(future).Entries);
        Assert.Null(store.QueryBackward(future).NextCursor);

        var inverted = new LogPageQuery(Day19.AddDays(5), Day19); // from > to matches nothing…
        var invertedSqlite = store.QueryBackward(inverted);
        Assert.Empty(invertedSqlite.Entries);
        Assert.Null(invertedSqlite.NextCursor);
        Assert.False(invertedSqlite.WorkCapped);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sqlite_Limit_Clamps_To_One_Until_DefaultMaxEntries()
    {
        var small = OpenStore();
        Seed(small, Enumerable.Range(1, 6).Select(i => new LogEntry(Day19.AddHours(i), LogLevel.Info, $"s{i}")));

        foreach (var limit in new[] { 0, -5 }) // non-positive falls back to the default page size like the retired reader.
        {
            var page = small.QueryBackward(new LogPageQuery(Limit: limit));
            Assert.Equal(6, page.Entries.Count);
            Assert.Null(page.NextCursor);
        }

        var oneByOne = DrainStore(small, new LogPageQuery(Limit: 1)); // clamped lower bound: pages of exactly one…
        Assert.Equal(Enumerable.Range(1, 6).Select(i => $"s{7 - i}"), oneByOne.Messages); // …newest-first with no dupes or gaps.
        Assert.All(oneByOne.Pages.Take(6), p => Assert.Equal((1, true, false), p));       // every full page carries a cursor…
        Assert.Equal((0, false, false), oneByOne.Pages[^1]);                              // …and the walk ends on an empty null-cursor page.

        const int total = ILogStore.DefaultMaxEntries + 200; // clamp upper bound: one page never exceeds DefaultMaxEntries.
        var big = OpenStore();
        for (var i = 0; i < total; i++)
        {
            big.Write(new LogEntry(Day19.AddSeconds(i), LogLevel.Info, $"big-{i:D5}"));
        }

        var firstPage = big.QueryBackward(new LogPageQuery(Limit: int.MaxValue));
        Assert.Equal(ILogStore.DefaultMaxEntries, firstPage.Entries.Count);
        Assert.NotNull(firstPage.NextCursor);
        var rest = DrainStoreFrom(big, new LogPageQuery(Limit: int.MaxValue), firstPage.NextCursor).Messages;
        Assert.Equal(
            Enumerable.Range(0, total).Select(i => $"big-{i:D5}").Reverse(),
            firstPage.Entries.Select(e => e.Message).Concat(rest)); // exactly once each across the clamped pages.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sqlite_WorkCap_Partial_Pages_Resume_To_Completion()
    {
        var store = OpenStore(clockUtc: () => ClockNow);
        const int lines = 400;
        for (var i = 0; i < lines; i++)
        {
            store.Write(new LogEntry(Day19.AddSeconds(i), LogLevel.Info, i % 2 == 0 ? $"needle {i}" : $"clear {i}"));
        }

        var expected = Enumerable.Range(0, lines).Where(i => i % 2 == 0).Select(i => $"needle {i}").Reverse();

        // Tiny row cap forces many partial pages below the fill limit; every one must carry a resumable cursor until exhausted.
        store.MaxRowsScannedPerPageOverride = 9;
        var drained = new List<string>();
        string? cursor = null;
        var cappedPages = 0;
        while (true)
        {
            var (entries, next, workCapped) = store.QueryBackward(new LogPageQuery(Contains: "needle", CaseSensitive: true, Limit: 50), cursor);
            drained.AddRange(entries.Select(e => e.Message));
            if (workCapped)
            {
                Assert.NotNull(next); // a work-capped page always resumes…
                Assert.True(entries.Count < 50, "a capped page stopped on work, not on fill");
                cappedPages++;
            }

            if (next is null)
            {
                break;
            }

            cursor = next;
        }

        Assert.True(cappedPages >= 2, $"expected multiple work-capped pages, got {cappedPages}");
        Assert.Equal(expected, drained); // resume-to-completion: no dupes, no gaps.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sqlite_Millisecond_WorkCap_Still_Terminates_And_Resumes()
    {
        var store = OpenStore();
        for (var i = 0; i < 60; i++)
        {
            store.Write(new LogEntry(Day19.AddSeconds(i), LogLevel.Info, $"line {i}"));
        }

        store.MaxMillisecondsPerPageOverride = 0; // every page caps after its first scanned row — the walk must still drain everything once.
        var drained = DrainStore(store, new LogPageQuery(Limit: 500));
        Assert.Equal(Enumerable.Range(0, 60).Select(i => $"line {60 - 1 - i}"), drained.Messages);
        Assert.All(drained.Pages.Take(drained.Pages.Count - 1), p => Assert.True(p.WorkCapped && p.HasCursor));
        Assert.False(drained.Pages[^1].WorkCapped); // exhaustion is a clean end, never a spurious cap.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Malformed_Cursors_Return_Empty_Page_And_Null_Cursor()
    {
        var store = OpenStore();
        SeedDay(store, Day19, 3);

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
            var page = store.QueryBackward(new LogPageQuery(), cursor);
            Assert.Empty(page.Entries);
            Assert.Null(page.NextCursor);
            Assert.False(page.WorkCapped);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unsupported_Regex_Construct_Pages_Empty_Instead_Of_Throwing()
    {
        // #436: the NonBacktracking engine reports constructs it cannot run (backreference, lookaround, atomic group, conditional,
        // oversized automaton) as NotSupportedException — like an invalid pattern they answer the empty page, never a throw.
        var store = OpenStore();
        SeedDay(store, Day19, 3);

        foreach (var pattern in new[] { @"(a)\1", "(?=a)b", "(?<!debug)error", "(?>a)", "a(?(b)c|d)", "(a{1000}){1000}" })
        {
            var page = store.QueryBackward(new LogPageQuery(Contains: pattern, Regex: true));
            Assert.Empty(page.Entries);
            Assert.Null(page.NextCursor);
            Assert.False(page.WorkCapped);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Clock_Skew_Out_Of_Order_Timestamps_Page_In_Write_Order()
    {
        // A clock adjustment makes ts run backwards mid-day. The SQLite store's (day DESC, id DESC) keyset pages by physical reverse-append
        // order — a pure-ts ordering could not resume through the frozen two-part cursor.
        var store = OpenStore();
        var skewed = new List<LogEntry>();
        for (var i = 0; i < 10; i++)
        {
            var backwinded = i < 5 ? Day19.AddMinutes(i) : Day19.AddMinutes(10 - i); // rises, then falls again.
            skewed.Add(new LogEntry(backwinded, LogLevel.Info, $"skew {i}"));
        }

        Seed(store, skewed);
        Assert.NotEqual(skewed.OrderByDescending(e => e.TimestampUtc).Select(e => e.Message), skewed.Select(e => e.Message)); // fixture really diverges from ts order.

        var sqliteWalk = DrainStore(store, new LogPageQuery(Limit: 3));
        Assert.Equal(skewed.AsEnumerable().Reverse().Select(e => e.Message), sqliteWalk.Messages); // newest append first, row for row.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Appends_Above_An_Issued_Cursor_Stay_Invisible_Until_A_Fresh_Query()
    {
        var store = OpenStore();
        for (var i = 0; i < 100; i++)
        {
            store.Write(new LogEntry(Day19.AddHours(1).AddSeconds(i), LogLevel.Info, $"line {i}"));
        }

        var original = Enumerable.Range(0, 100).Select(i => $"line {i}");

        var drained = new List<string>();
        string? cursor = null;
        var fetched = 0;
        while (true)
        {
            var (entries, next, _) = store.QueryBackward(new LogPageQuery(Limit: 7), cursor);
            drained.AddRange(entries.Select(e => e.Message));
            fetched++;
            if (next is null)
            {
                break;
            }

            cursor = next;

            // Grow the table mid-pagination: rows above an issued cursor must stay invisible to the remaining older pages…
            for (var k = 0; k < 5; k++)
            {
                store.Write(new LogEntry(Day19.AddHours(2).AddMinutes(fetched).AddSeconds(k), LogLevel.Info, $"late {fetched}-{k}"));
            }
        }

        Assert.Equal(original.Reverse(), drained); // exactly the pre-cursor content, each row once, newest-first.
        Assert.True(fetched >= 14);                // appends really happened between fetches.
        Assert.Equal(100 + ((fetched - 1) * 5), store.Bounds().Count); // …and they are on disk for fresh queries.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Enumerate_Forward_Stream_Is_Chronological_And_Window_Inclusive()
    {
        var store = OpenStore();
        var seeded = SeedDay(store, Day19, 5).Concat(SeedDay(store, Day19.AddDays(1), 4)).Concat(SeedDay(store, Day19.AddDays(2), 5));

        Assert.Equal(seeded.Select(e => e.Message), store.Enumerate().Select(e => e.Message)); // oldest-first over everything, lazily streamed.

        var from = Day19.AddHours(1).AddMinutes(3);
        var to = Day19.AddDays(1).AddHours(1).AddMinutes(2);
        Assert.Equal(
            seeded.Where(e => e.TimestampUtc >= from && e.TimestampUtc <= to).Select(e => e.Message),
            store.Enumerate(from, to).Select(e => e.Message)); // inclusive window honored…
        Assert.NotEmpty(store.Enumerate(from, to));
        Assert.Empty(store.Enumerate(to, from));               // …and an inverted window yields nothing.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Newest_Page_Over_Large_Table_Is_Correct_And_Reads_Bounded_Work()
    {
        const int Rows = 8_000; // far more than one page or work cap's worth of scanning for a small Limit.
        var store = OpenStore();
        for (var i = 0; i < Rows; i++)
        {
            store.Write(new LogEntry(Day19.AddMilliseconds(i), LogLevel.Info, $"line {i}"));
        }

        var stopwatch = Stopwatch.StartNew();
        var page = store.QueryBackward(new LogPageQuery(Limit: 200));
        stopwatch.Stop();

        Assert.Equal(Enumerable.Range(0, 200).Select(k => $"line {Rows - 1 - k}"), page.Entries.Select(e => e.Message)); // the newest 200, newest first.
        Assert.False(page.WorkCapped);                                             // finished well inside the caps…
        Assert.NotNull(page.NextCursor);
        var token = Decode(page.NextCursor!);
        Assert.Equal("20261019", token.DayKey);                                    // same day — no full-table walk was needed to fill the page.
        Assert.InRange(token.Offset, (long)(Rows / 2), Rows + 1L);                 // …the cutoff sits in the newest half of the table…
        Assert.True(stopwatch.ElapsedMilliseconds < 3_000, $"first page took {stopwatch.ElapsedMilliseconds} ms over {Rows} rows");
    }

    private SqliteLogStore OpenStore(Func<DateTime>? clockUtc = null) =>
        new(Path.Combine(_dbDir, $"idnet-{Guid.NewGuid():N}.db"), clockUtc ?? (() => ClockNow));

    /// <summary>Writes `count` canonical entries for `day` ("<yyyyMMdd> entry i" at day+1h+i minutes, matching
    /// <see cref="DayMessages"/>) through the store in order and returns them chronologically.</summary>
    private static List<LogEntry> SeedDay(SqliteLogStore store, DateTime day, int count = 5)
    {
        var written = new List<LogEntry>();
        for (var i = 1; i <= count; i++)
        {
            var entry = new LogEntry(day.AddHours(1).AddMinutes(i), LogLevel.Info, $"{day:yyyyMMdd} entry {i}");
            store.Write(entry);
            written.Add(entry);
        }

        return written;
    }

    private static void Seed(SqliteLogStore store, params LogEntry[] entries) => Seed(store, (IEnumerable<LogEntry>)entries);

    private static void Seed(SqliteLogStore store, IEnumerable<LogEntry> entries)
    {
        foreach (var entry in entries)
        {
            store.Write(entry);
        }
    }

    private static IEnumerable<string> DayMessages(DateTime day) =>
        Enumerable.Range(1, 5).Select(i => $"{day:yyyyMMdd} entry {i}"); // must match SeedDay's message format exactly.

    private Walk DrainStore(SqliteLogStore store, LogPageQuery query) => DrainStoreFrom(store, query, cursor: null);

    private Walk DrainStoreFrom(SqliteLogStore store, LogPageQuery query, string? cursor)
    {
        var walk = new Walk();
        for (var guard = 0; guard < 10_000; guard++)
        {
            var (entries, next, workCapped) = store.QueryBackward(query, cursor);
            walk.Add(entries.Select(e => e.Message), next, workCapped);
            if (next is null)
            {
                return walk;
            }

            cursor = next;
        }

        throw new InvalidOperationException("SQLite pagination never terminated");
    }

    private static (string DayKey, long Offset) Decode(string cursor)
    {
        var raw = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
        var parts = raw.Split(':');
        Assert.Matches("^[0-9]{8}$", parts[0]); // endpoint IsValidCursor shape: an 8-digit day key…
        return (parts[0], long.Parse(parts[1])); // …and a parseable integer offset — SQLite row ids included.
    }

    /// <summary>A page-by-page walk result: newest-first messages plus per-page (count, carried-a-cursor, work-capped) flags.</summary>
    private sealed class Walk
    {
        public List<string> Messages { get; } = [];

        public List<(int Count, bool HasCursor, bool WorkCapped)> Pages { get; } = [];

        public void Add(IEnumerable<string> pageMessages, string? nextCursor, bool workCapped)
        {
            var page = pageMessages.ToList();
            Messages.AddRange(page);
            Pages.Add((page.Count, nextCursor is not null, workCapped));
        }
    }
}
