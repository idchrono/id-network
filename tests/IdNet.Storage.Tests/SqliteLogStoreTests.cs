using IdNet.Core.Logging;
using IdNet.Storage;

namespace IdNet.Tests;

/// <summary>The SQLite log store behind <see cref="ILogStore"/> (<see cref="SqliteLogStore"/>, plan
/// sqlite-storage-and-server-dashboard task 01): write→query round-trips every level, the UTC window is inclusive at both ends and
/// an inverted window matches nothing, `minLevel` floors while `exactLevel` pins (both ANDed), `contains` is an
/// ordinal CASE-sensitive substring over the message only, the limit caps oldest-first and rejects non-positive values, Prune deletes
/// strictly-older rows only and reports the count, Bounds answers on empty and populated stores, retention (7 whole UTC days) runs at
/// open and on day rollover through the fake-clock seam, Enumerate streams uncapped, concurrent writers and readers coexist under
/// WAL; newest-first paging/cursor parity lives in <see cref="SqliteLogStorePagingTests"/>. Every DB lives in a fresh temp file per test.</summary>
public class SqliteLogStoreTests : IDisposable
{
    private static readonly DateTime BaseUtc = new(2026, 10, 19, 8, 0, 0, DateTimeKind.Utc);

    private readonly string _dir;

    public SqliteLogStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "idnet-sqlite-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true); // includes the -wal/-shm siblings once connections are pooled-closed.
        }
        catch (IOException)
        {
            // Best-effort temp cleanup; a locked leftover file is not a test failure.
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Write_Query_RoundTrips_Every_Level_And_Message_Chars()
    {
        var store = OpenStore();
        var entries = new[]
        {
            new LogEntry(BaseUtc, LogLevel.Debug, "diag: probe [peer] ok"),
            new LogEntry(BaseUtc.AddMilliseconds(1), LogLevel.Info, ""),                  // empty message persists verbatim.
            new LogEntry(BaseUtc.AddSeconds(2), LogLevel.Warn, "brackets ] and [ and ünïcødé ✓"),
            new LogEntry(BaseUtc.AddMinutes(3), LogLevel.Error, "handshake timeout"),
        };
        foreach (var entry in entries)
        {
            store.Write(entry);
        }

        Assert.Equal(entries, store.Query()); // record equality per row, chronological order preserved.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Query_Window_Is_Inclusive_At_Both_Ends_And_Inverted_Matches_Nothing()
    {
        var store = OpenStore();
        store.Write(new LogEntry(BaseUtc.AddMilliseconds(-1), LogLevel.Info, "before"));
        store.Write(new LogEntry(BaseUtc, LogLevel.Info, "from-edge"));
        store.Write(new LogEntry(BaseUtc.AddHours(1), LogLevel.Info, "inside"));
        store.Write(new LogEntry(BaseUtc.AddHours(2), LogLevel.Info, "to-edge"));
        store.Write(new LogEntry(BaseUtc.AddHours(2).AddMilliseconds(1), LogLevel.Info, "after"));

        var page = store.Query(BaseUtc, BaseUtc.AddHours(2));

        Assert.Equal(["from-edge", "inside", "to-edge"], page.Select(e => e.Message));
        Assert.Empty(store.Query(BaseUtc.AddHours(5), BaseUtc)); // inverted window matches nothing — same contract as the reader.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Query_MinLevel_Floors_ExactLevel_Pins_And_Both_And_Together()
    {
        var store = OpenStore();
        foreach (var level in new[] { LogLevel.Debug, LogLevel.Info, LogLevel.Warn, LogLevel.Error })
        {
            store.Write(new LogEntry(BaseUtc.AddSeconds((int)level), level, $"at-{level}"));
        }

        Assert.Equal(["at-Warn", "at-Error"], store.Query(minLevel: LogLevel.Warn).Select(e => e.Message));
        Assert.Equal(["at-Info"], store.Query(exactLevel: LogLevel.Info).Select(e => e.Message));
        Assert.Equal(["at-Error"], store.Query(minLevel: LogLevel.Warn, exactLevel: LogLevel.Error).Select(e => e.Message)); // min and exact AND together.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Query_Contains_Is_Ordinal_Case_Sensitive_Substring()
    {
        var store = OpenStore();
        store.Write(new LogEntry(BaseUtc, LogLevel.Info, "handshake TIMEOUT peer"));
        store.Write(new LogEntry(BaseUtc.AddSeconds(1), LogLevel.Info, "Handshake timeout peer"));
        store.Write(new LogEntry(BaseUtc.AddSeconds(2), LogLevel.Info, "unrelated"));

        Assert.Equal(["handshake TIMEOUT peer"], store.Query(contains: "handshake").Select(e => e.Message)); // matches the lowercase spelling only…
        Assert.Equal(["Handshake timeout peer"], store.Query(contains: "timeout").Select(e => e.Message));   // …and likewise here: case distinguishes the two rows.
        Assert.Empty(store.Query(contains: "TIMEOUT peer", exactLevel: LogLevel.Debug));                     // filters compose by AND over message-only text.
        Assert.Equal(3, store.Query(contains: "").Count);                                                    // empty needle = no filter, like the reader.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Query_Limit_Caps_Oldest_First_And_Rejects_NonPositive()
    {
        var store = OpenStore();
        for (int i = 0; i < 50; i++)
        {
            store.Write(new LogEntry(BaseUtc.AddSeconds(i), LogLevel.Info, $"line-{i:D2}"));
        }

        var page = store.Query(maxEntries: 10);

        Assert.Equal(Enumerable.Range(0, 10).Select(i => $"line-{i:D2}"), page.Select(e => e.Message)); // cap keeps the OLDEST matches.
        Assert.Empty(store.Query(maxEntries: 0));
        Assert.Empty(store.Query(maxEntries: -1));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Prune_Deletes_Strictly_Older_Rows_Only_And_Counts_Them()
    {
        var store = OpenStore(clockUtc: () => BaseUtc); // freeze the clock so open/rollover prunes cannot touch this window.
        var cutoff = BaseUtc.AddDays(-7);
        store.Write(new LogEntry(cutoff.AddMilliseconds(-1), LogLevel.Info, "gone-1ms-before"));
        store.Write(new LogEntry(cutoff, LogLevel.Info, "kept-at-cutoff")); // strictly older goes — the boundary row stays.
        store.Write(new LogEntry(BaseUtc, LogLevel.Info, "kept-recent"));

        int deleted = store.Prune(cutoff);

        Assert.Equal(1, deleted);
        Assert.Equal(["kept-at-cutoff", "kept-recent"], store.Query().Select(e => e.Message));
        Assert.Equal(0, store.Prune(cutoff)); // idempotent: nothing left below the cutoff.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Bounds_Answers_Empty_And_Populated_Store()
    {
        var store = OpenStore();
        var empty = store.Bounds();
        Assert.Null(empty.Oldest);
        Assert.Null(empty.Newest);
        Assert.Equal(0L, empty.Count);

        store.Write(new LogEntry(BaseUtc, LogLevel.Info, "oldest"));
        store.Write(new LogEntry(BaseUtc.AddHours(3), LogLevel.Error, "newest"));
        store.Write(new LogEntry(BaseUtc.AddHours(1), LogLevel.Warn, "middle"));

        var (oldest, newest, count) = store.Bounds();
        Assert.Equal(BaseUtc, oldest);
        Assert.Equal(BaseUtc.AddHours(3), newest);
        Assert.Equal(3, count);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Retention_Runs_At_Open_And_Day_Rollover_With_Whole_Day_Cutoff()
    {
        var path = NewDbPath();
        var now = BaseUtc;
        {
            var store = new SqliteLogStore(path, () => now);
            store.Write(new LogEntry(now.AddDays(-9), LogLevel.Info, "ancient")); // day Oct-10: below the Oct-12 cutoff once today is Oct-19… but nothing prunes mid-day.
            store.Write(new LogEntry(now.Date.AddDays(-6).AddHours(1), LogLevel.Info, "six-days-old"));
            store.Write(new LogEntry(now, LogLevel.Info, "fresh"));

            now = now.AddDays(1).AddHours(1); // UTC rollover: next write expires whole days older than 7.
            store.Write(new LogEntry(now, LogLevel.Info, "next-day"));             // cutoff = Oct-13 → only "ancient" (Oct-10) goes.

            Assert.DoesNotContain("ancient", store.Query().Select(e => e.Message));
            Assert.Contains("six-days-old", store.Query().Select(e => e.Message));
            Assert.Equal(3, store.Query().Count);
        }

        {
            var reopened = new SqliteLogStore(path, () => now.AddDays(6)); // reopen at Oct-26: startup prune cutoff Oct-19.
            var messages = reopened.Query().Select(e => e.Message).ToList();
            Assert.DoesNotContain("six-days-old", messages); // Oct-13 row < Oct-19 midnight cutoff.
            Assert.Contains("next-day", messages);           // Oct-20 row stays.
            Assert.Equal(2, messages.Count);                 // fresh (Oct-19T08:00 ≥ cutoff) + next-day.
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Enumerate_Streams_Window_Oldest_First_Uncapped()
    {
        var store = OpenStore();
        const int total = ILogStore.DefaultMaxEntries + 100; // one past the forward-query cap to prove Enumerate has none.
        for (int i = 0; i < total; i++)
        {
            store.Write(new LogEntry(BaseUtc.AddSeconds(i), LogLevel.Info, $"row-{i}"));
        }

        Assert.Equal(total, store.Enumerate().Count());
        Assert.Equal(total - 10, store.Enumerate(fromUtc: BaseUtc.AddSeconds(10)).Count()); // inclusive window…
        Assert.Equal(10, store.Enumerate(toUtc: BaseUtc.AddSeconds(9)).Count());            // …both ends honored.
        Assert.Empty(store.Enumerate(BaseUtc.AddHours(5), BaseUtc));                        // inverted window yields nothing.
        Assert.Equal(ILogStore.DefaultMaxEntries, store.Query().Count);                     // sanity: Query itself stays capped at the default.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Concurrent_Writes_And_Reads_Coexist_Under_Wal()
    {
        var store = OpenStore();
        const int writers = 4;
        const int perWriter = 60;

        var readLoops = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 200; i++)
            {
                _ = store.Query(minLevel: LogLevel.Debug, maxEntries: 25).Count; // must never throw against live inserts.
                store.Bounds();
            }
        })).ToArray();

        var writeLoops = Enumerable.Range(0, writers).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < perWriter; i++)
            {
                store.Write(new LogEntry(BaseUtc.AddMilliseconds(i), LogLevel.Info, $"writer-{w}-{i}"));
            }
        })).ToArray();

        await Task.WhenAll(readLoops.Concat(writeLoops)); // any SQLite exception surfaces here as a test failure.

        Assert.Equal((long)writers * perWriter, store.Bounds().Count);
    }

    private SqliteLogStore OpenStore(Func<DateTime>? clockUtc = null) => new(NewDbPath(), clockUtc ?? (() => BaseUtc));

    private string NewDbPath() => Path.Combine(_dir, $"idnet-{Guid.NewGuid():N}.db");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Db_And_Wal_Sidecars_End_Up_0600_And_A_Loose_Db_Is_Tightened_On_Open()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        var secret = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        // Fresh open: the db is born at the umask mode — the store tightens it, and the WAL sidecars once present.
        var fresh = NewDbPath();
        var store = new SqliteLogStore(fresh);
        store.Write(new LogEntry(BaseUtc, LogLevel.Info, "hello"));
        Assert.Equal(secret, File.GetUnixFileMode(fresh));
        var wal = File.Exists(fresh + "-wal") ? fresh + "-wal" : null; // sidecars are lazy: assert the ones that exist
        if (wal is not null)
        {
            Assert.Equal(secret, File.GetUnixFileMode(wal));
        }

        // Pre-existing loose file (older build): opening tightens it, the data stays readable (#211 self-heal posture).
        var legacy = NewDbPath();
        File.WriteAllText(legacy, ""); // created at the umask mode (0644 under 022)
        File.SetUnixFileMode(legacy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var reopened = new SqliteLogStore(legacy); // a 0-byte file is a valid fresh SQLite db — must not throw
        reopened.Write(new LogEntry(BaseUtc, LogLevel.Info, "after"));
        Assert.Equal(secret, File.GetUnixFileMode(legacy));
    }
}
