using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using IdNet.Core.Logging;
using Microsoft.Data.Sqlite;

namespace IdNet.Storage;

/// <summary>SQLite-backed <see cref="ILogStore"/> (plan sqlite-storage-and-server-dashboard): one <c>logs</c> table keyed by a
/// rowid plus an indexed UTC millisecond timestamp, replacing the retired day-file pipeline for
/// the server and desktop clients. The database opens in WAL (<c>journal_mode=WAL</c>, <c>synchronous=NORMAL</c>, busy timeout):
/// WAL lets API-thread readers run concurrently with the Serilog async writer's inserts instead of queueing behind them, NORMAL
/// keeps every commit crash-safe (survives process death) while deferring the fsync to SQLite's checkpoint machinery, and the
/// busy timeout turns a stray second opener into a short wait rather than a hard failure.<para/>
/// Threading model: no shared mutable connection — every operation checks out its own pooled <see cref="SqliteConnection"/>
/// (Microsoft.Data.Sqlite pools per data source). A single connection guarded by a lock was rejected because
/// <see cref="Enumerate"/> holds its read open across an arbitrarily long download and would stall logging writes for its whole
/// duration; per-operation connections make Write/Query/Enumerate genuinely concurrent, and same-connection ordering is irrelevant
/// since each write is its own autocommit transaction. Session pragmas are re-applied on every open because a freshly created
/// pool connection does not carry them (<c>journal_mode</c> alone persists in the file header).<para/>
/// Query semantics are ported from the frozen day-file contract exactly: inclusive window both ends, level floor / exact level ANDed, ordinal
/// case-sensitive substring via <c>INSTR</c> (BINARY collation = byte comparison, matching <c>StringComparison.Ordinal</c>; LIKE
/// would wrongly add wildcards and case folding), oldest-first with write order as the tie-break, non-positive limit = empty. Forward-query
/// regex stays caller-side like the endpoints already keep it; the paged backward path compiles patterns itself — see
/// <see cref="QueryBackward(LogPageQuery,string?)"/>.</summary>
public sealed class SqliteLogStore : ILogStore
{
    /// <summary>Retention window mirroring the retired day-file sink's 7-day rule: rows older than 7 whole UTC days go at store-open
    /// and once per day rollover while the store lives.</summary>
    public const int RetentionDays = 7;

    /// <summary>How long an operation waits on a lock held by another connection (stray second process) before failing.</summary>
    private const int BusyTimeoutMs = 5000;

    /// <summary>Work cap on one <see cref="QueryBackward"/> page: rows examined from the index scan before the read stops with
    /// <c>WorkCapped</c> and a resumable cursor — the row-scan counterpart of the retired reader's 32 MiB per-page byte cap (≈ half
    /// a million typical lines). Instance state (not static like the reader's seam) so parallel test classes cannot race each other's caps.</summary>
    internal long MaxRowsScannedPerPageOverride = 500_000;

    /// <summary>Wall-clock work cap in milliseconds on one <see cref="QueryBackward"/> page (same resume semantics as the row cap).</summary>
    internal int MaxMillisecondsPerPageOverride = 1000;

    /// <summary>Row layout: <c>ts_utc</c> is Unix milliseconds UTC (the canonical render format is millisecond-precise anyway, so
    /// sub-ms ticks carry no information worth storing); <c>day</c> is yyyyMMdd derived from ts_utc — the retention cutoff and the
    /// future archive grouping read it directly without date functions over every row.</summary>
    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS logs (
            id      INTEGER PRIMARY KEY,
            ts_utc  INTEGER NOT NULL,
            day     INTEGER NOT NULL,
            level   INTEGER NOT NULL,
            message TEXT    NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_logs_day   ON logs(day);
        CREATE INDEX IF NOT EXISTS idx_logs_level ON logs(level);
        CREATE INDEX IF NOT EXISTS idx_logs_ts    ON logs(ts_utc);
        """;

    private readonly string _connectionString;
    private static readonly Func<DateTime> DefaultClock = () => DateTime.UtcNow; // (a plain field: bare lambdas do not target-type across ??)
    private readonly Func<DateTime> _clockUtc; // UTC clock seam: deterministic rollover-prune tests.
    private int _prunedDayUtc;                 // yyyyMMdd of the last completed retention prune; Volatile-accessed (writes race on it).

    /// <summary>Opens (creating parent directory, file, schema and indexes as needed) the store at `path` and runs the startup
    /// retention prune before anything else touches the database — same posture as the retired day-file pipeline, which pruned
    /// before its first write.</summary>
    public SqliteLogStore(string path, Func<DateTime>? clockUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _clockUtc = clockUtc ?? DefaultClock;

        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = fullPath }.ToString();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL;" + SchemaSql; // WAL persists in the DB header, so set it once here...
        command.ExecuteNonQuery();

        TightenFileModes(fullPath); // #211: the db and its WAL sidecars are born at the umask mode — credentials-adjacent data goes 0600

        PruneExpired();
        _prunedDayUtc = DayKey(_clockUtc());
    }

    /// <summary>Best-effort 0600 on the database file and its <c>-wal</c>/<c>-shm</c> sidecars (#211). The sidecars appear lazily
    /// (only while the WAL is hot) and may be gone again by the checkpoint — an absent file is normal, never an error; each file is
    /// independent and a failure (foreign platform, racing permission change) degrades to today's behavior, never a crash. Same-user
    /// SQLite keeps working over a tightened file: the owner always keeps its own mode.</summary>
    private static void TightenFileModes(string dbPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix mode bits have no Windows meaning here
        }

        foreach (var p in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
        {
            try
            {
                File.SetUnixFileMode(p, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception)
            {
                // missing or untightenable — best effort, the store stays open
            }
        }
    }

    /// <inheritdoc/>
    public void Write(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var timestampUtc = NormalizeToUtc(entry.TimestampUtc);
        using (var connection = OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO logs (ts_utc, day, level, message) VALUES ($ts, $day, $level, $message);";
            command.Parameters.AddWithValue("$ts", ToUnixMilliseconds(timestampUtc));
            command.Parameters.AddWithValue("$day", DayKey(timestampUtc));
            command.Parameters.AddWithValue("$level", (int)entry.Level); // enum ordinal: Debug<Info<Warn<Error ordering survives as integers.
            command.Parameters.AddWithValue("$message", entry.Message);
            command.ExecuteNonQuery();
        }

        PruneOnRollover(); // cheap volatile compare until the UTC date actually changes (mirrors RotateTo → PruneExpiredFiles).
    }

    /// <inheritdoc/>
    public IReadOnlyList<LogEntry> Query(
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        LogLevel? minLevel = null,
        LogLevel? exactLevel = null,
        string? contains = null,
        int maxEntries = ILogStore.DefaultMaxEntries)
    {
        var results = new List<LogEntry>();
        if (maxEntries <= 0)
        {
            return results; // frozen day-file contract: a non-positive limit matches nothing.
        }

        DateTime? fromInstant = fromUtc.HasValue ? NormalizeToUtc(fromUtc.Value) : null;
        DateTime? toInstant = toUtc.HasValue ? NormalizeToUtc(toUtc.Value) : null;
        if (fromInstant > toInstant)
        {
            return results; // inverted window matches nothing.
        }

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ts_utc, level, message FROM logs
            WHERE ($from IS NULL OR ts_utc >= $from)
              AND ($to IS NULL OR ts_utc <= $to)
              AND ($minLevel IS NULL OR level >= $minLevel)
              AND ($exactLevel IS NULL OR level = $exactLevel)
              AND ($needle IS NULL OR INSTR(message, $needle) > 0)
            ORDER BY ts_utc ASC, id ASC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$from", fromInstant.HasValue ? ToUnixMilliseconds(fromInstant.Value) : (object)DBNull.Value);
        command.Parameters.AddWithValue("$to", toInstant.HasValue ? ToUnixMilliseconds(toInstant.Value) : (object)DBNull.Value);
        command.Parameters.AddWithValue("$minLevel", minLevel.HasValue ? (int)minLevel.Value : DBNull.Value);
        command.Parameters.AddWithValue("$exactLevel", exactLevel.HasValue ? (int)exactLevel.Value : DBNull.Value);
        command.Parameters.AddWithValue("$needle", string.IsNullOrEmpty(contains) ? DBNull.Value : contains); // empty filter = no filter, like the reader.
        command.Parameters.AddWithValue("$limit", maxEntries);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            results.Add(ReadEntry(reader));
        }

        return results;
    }

    /// <summary>Newest-first page over the table plus an opaque resumable cursor — byte-for-byte wire semantics with the
    /// retired paged day-file reader.
    /// <para/>Ordering and the cursor codec: the frozen token is base64 <c>&lt;yyyyMMdd&gt;:&lt;offset&gt;</c> holding exactly one integer,
    /// so the keyset position must be a single value inside one day. We therefore order by <c>(day DESC, id DESC)</c> instead of raw
    /// <c>(ts_utc DESC, id DESC)</c>: because <c>day</c> is derived from <c>ts_utc</c>, every row of a newer day still sorts above every
    /// row of an older day (the ts-desc property survives), while within a day the tie-break is insertion order — which is precisely how
    /// the file reader walks a day file backwards (physical reverse-append order), so even clock-skewed writes that go backwards in ts
    /// page identically on both backends. A pure-ts keyset could not resume through the two-part token without risking dupes/gaps when
    /// ts and write order disagree. Cursor mapping: <c>dayKey</c> = calendar day of the oldest returned row (a hard upper bound — rows in
    /// newer days were served already or appended since and stay invisible, mirroring "new lines above a cursor are simply not seen"),
    /// <c>offset</c> = that row's <c>id</c> as an exclusive cutoff within its day (<c>-1</c> keeps its wire meaning "EOF of that day":
    /// whole day visible). The codec shape and validation match the retired reader's cursor decoder exactly, so endpoint pre-validation
    /// never notices the backend changed.
    /// <para/>Filters port the retired paged path verbatim: inclusive UTC window (any DateTimeKind; inverted matches
    /// nothing), explicit <see cref="LogPageQuery.Levels"/> set membership when non-null (empty set matches nothing), then over the message
    /// only Exclude-must-NOT-match AND Contains-must-match under ordinal/case-insensitive chosen by <c>CaseSensitive</c>, with Regex=true
    /// compiling NonBacktracking (+IgnoreCase unless CaseSensitive) against the message — an invalid or engine-unsupported pattern
    /// (the linear-time engine refuses backreferences, lookarounds, atomic groups, conditionals and oversized automata) answers the
    /// empty page like the reader. Text predicates run C#-side while streaming (SQLite has no Unicode-correct OrdinalIgnoreCase folding nor REGEXP); the
    /// window and level set ride in SQL. Limit clamps to <c>[1, DefaultMaxEntries]</c> with non-positive falling back to the default.
    /// Like the file version a page that fills at <c>Limit</c> always carries a cursor even if nothing older remains (the next fetch comes
    /// back empty with a null cursor). Work caps stop a scan mid-page with what matched so far, <c>WorkCapped = true</c> and a resumable
    /// cursor below the last consumed row (never skipping or repeating one): rows examined stand in for bytes read on disk.</summary>
    public (IReadOnlyList<LogEntry> Entries, string? NextCursor, bool WorkCapped) QueryBackward(LogPageQuery query, string? cursor = null)
    {
        var results = new List<LogEntry>(); // collected newest-first.
        var q = query ?? new LogPageQuery();
        var limit = Math.Clamp(q.Limit <= 0 ? ILogStore.DefaultMaxEntries : q.Limit, 1, ILogStore.DefaultMaxEntries);

        DateTime? fromInstant = q.FromUtc.HasValue ? NormalizeToUtc(q.FromUtc.Value) : null;
        DateTime? toInstant = q.ToUtc.HasValue ? NormalizeToUtc(q.ToUtc.Value) : null;
        if (fromInstant > toInstant)
        {
            return (results, null, false); // inverted window matches nothing.
        }

        Regex? regex = null;
        if (q.Regex && !string.IsNullOrEmpty(q.Contains))
        {
            try
            {
                var options = RegexOptions.Compiled | RegexOptions.NonBacktracking;
                if (!q.CaseSensitive)
                {
                    options |= RegexOptions.IgnoreCase;
                }

                regex = new Regex(q.Contains!, options);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException)
            {
                return (results, null, false); // invalid or engine-unsupported pattern: documented as "no matches" — the endpoints pre-validate both.
            }
        }

        string? resumeDayKey = null;
        long cutoffId = -1;
        if (cursor is not null && !TryDecodeCursor(cursor, out resumeDayKey, out cutoffId))
        {
            return (results, null, false); // undecodable/garbage cursor → empty page + null cursor (endpoints pre-validate the shape).
        }

        if (q.Levels is { Count: 0 })
        {
            return (results, null, false); // explicit empty set: membership fails every row, so no scan can ever match.
        }

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var sql = new StringBuilder(
            "SELECT id, ts_utc, day, level, message FROM logs WHERE ($from IS NULL OR ts_utc >= $from) AND ($to IS NULL OR ts_utc <= $to)");
        if (q.Levels is not null)
        {
            var levels = q.Levels.OrderBy(level => (int)level).ToList(); // sorted for a stable statement shape across calls.
            sql.Append(" AND level IN (");
            for (var i = 0; i < levels.Count; i++)
            {
                if (i > 0)
                {
                    sql.Append(',');
                }

                sql.Append("$lv").Append(i);
                command.Parameters.AddWithValue($"$lv{i}", (int)levels[i]);
            }

            sql.Append(')');
        }

        if (resumeDayKey is not null)
        {
            command.Parameters.AddWithValue("$curDay", int.Parse(resumeDayKey, NumberStyles.None, CultureInfo.InvariantCulture));
            sql.Append(cutoffId < 0
                ? " AND day <= $curDay" // EOF-of-day: the whole cursor day visible, newer days are not.
                : " AND (day < $curDay OR (day = $curDay AND id < $cutoff))"); // strictly below the oldest row of the previous page…
            if (cutoffId >= 0)
            {
                command.Parameters.AddWithValue("$cutoff", cutoffId); // …which also hides rows appended to that day since the cursor was issued.
            }
        }

        sql.Append(" ORDER BY day DESC, id DESC;"); // reverse scan of idx_logs_day (an index on (day) carries the rowid): newest day first, write order reversed within it.
        command.CommandText = sql.ToString();
        command.Parameters.AddWithValue("$from", fromInstant.HasValue ? ToUnixMilliseconds(fromInstant.Value) : (object)DBNull.Value);
        command.Parameters.AddWithValue("$to", toInstant.HasValue ? ToUnixMilliseconds(toInstant.Value) : (object)DBNull.Value);

        var rowCap = MaxRowsScannedPerPageOverride;
        var msCap = MaxMillisecondsPerPageOverride;
        var stopwatch = Stopwatch.StartNew();
        long scanned = 0;
        int lastConsumedDay = 0;
        long lastConsumedId = -1;
        string? nextCursor = null;
        var workCapped = false;

        using var reader = command.ExecuteReader(); // streaming: a capped or filled page abandons the read without materializing older rows.
        while (reader.Read())
        {
            if (scanned > 0 && (scanned >= rowCap || stopwatch.ElapsedMilliseconds >= msCap))
            {
                // This freshly-read row is NOT consumed — resume strictly below the last fully processed one so nothing slips or repeats.
                workCapped = true;
                nextCursor = EncodeCursor(lastConsumedDay, lastConsumedId);
                break;
            }

            scanned++;
            var id = reader.GetInt64(0);
            var tsUtc = reader.GetInt64(1);
            var day = reader.GetInt32(2);
            var level = (LogLevel)reader.GetInt32(3);
            var message = reader.GetString(4);

            if (TextMatches(q, regex, message))
            {
                results.Add(new LogEntry(FromUnixMilliseconds(tsUtc), level, message));
                if (results.Count >= limit)
                {
                    nextCursor = EncodeCursor(day, id); // oldest returned line's analogue: exclusive cutoff at this row.
                    break;                              // like the file version we do not peek ahead — a full page always carries a cursor.
                }
            }

            lastConsumedDay = day;
            lastConsumedId = id;
        }

        return (results, nextCursor, workCapped);
    }

    /// <inheritdoc/>
    public IEnumerable<LogEntry> Enumerate(DateTime? fromUtc = null, DateTime? toUtc = null)
    {
        DateTime? fromInstant = fromUtc.HasValue ? NormalizeToUtc(fromUtc.Value) : null;
        DateTime? toInstant = toUtc.HasValue ? NormalizeToUtc(toUtc.Value) : null;
        if (fromInstant > toInstant)
        {
            yield break; // inverted window yields nothing — same contract as Query.
        }

        using var connection = OpenConnection(); // checked out lazily: enumerating nothing never opens anything twice.
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ts_utc, level, message FROM logs
            WHERE ($from IS NULL OR ts_utc >= $from)
              AND ($to IS NULL OR ts_utc <= $to)
            ORDER BY ts_utc ASC, id ASC;
            """;
        command.Parameters.AddWithValue("$from", fromInstant.HasValue ? ToUnixMilliseconds(fromInstant.Value) : (object)DBNull.Value);
        command.Parameters.AddWithValue("$to", toInstant.HasValue ? ToUnixMilliseconds(toInstant.Value) : (object)DBNull.Value);

        using var reader = command.ExecuteReader(); // forward-only streaming: rows materialize one at a time for the download budget.
        while (reader.Read())
        {
            yield return ReadEntry(reader);
        }
    }

    /// <inheritdoc/>
    public int Prune(DateTime olderThanUtc)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM logs WHERE ts_utc < $cutoff;";
        command.Parameters.AddWithValue("$cutoff", ToUnixMilliseconds(NormalizeToUtc(olderThanUtc)));
        return command.ExecuteNonQuery();
    }

    /// <inheritdoc/>
    public (DateTime? Oldest, DateTime? Newest, long Count) Bounds()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT MIN(ts_utc), MAX(ts_utc), COUNT(*) FROM logs;";
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(0))
        {
            return (null, null, 0); // empty table: MIN/MAX are NULL and COUNT is 0 — report exactly that.
        }

        return (
            FromUnixMilliseconds(reader.GetInt64(0)),
            FromUnixMilliseconds(reader.GetInt64(1)),
            reader.GetInt64(2));
    }

    /// <inheritdoc/>
    public void Flush()
    {
        // Every Write commits immediately (autocommit), so nothing is buffered in this class; the checkpoint additionally pushes the
        // WAL into the main DB best-effort. PASSIVE never blocks writers and returns promptly even under load.
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
        command.ExecuteNonQuery();
    }

    /// <summary>Runs the retention prune when the UTC date has advanced past the last one — long-running processes expire old rows
    /// without a restart, mirroring the file sink pruning after every rotation. Failures are swallowed (pruning must never take
    /// logging down) and simply retried on the next write.</summary>
    private void PruneOnRollover()
    {
        var today = DayKey(_clockUtc());
        if (today == Volatile.Read(ref _prunedDayUtc))
        {
            return;
        }

        try
        {
            PruneExpired();
        }
        catch (Exception)
        {
            return; // stay stale: the next write retries. Concurrent double prunes are harmless (idempotent DELETE).
        }

        Volatile.Write(ref _prunedDayUtc, today);
    }

    private void PruneExpired() => Prune(_clockUtc().Date.AddDays(-RetentionDays)); // strictly older than this instant goes — with a midnight argument that is exactly the whole-UTC-day rule inherited from the retired day-file sink.

    /// <summary>Checks out a pooled connection and re-applies the session pragmas (<c>synchronous</c>, <c>busy_timeout</c>) because a
    /// freshly created pool connection does not carry them; both are no-ops cost-wise.</summary>
    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"PRAGMA synchronous=NORMAL; PRAGMA busy_timeout={BusyTimeoutMs};";
            command.ExecuteNonQuery();
        }

        return connection;
    }

    /// <summary>Paged-surface text filter ported verbatim from the retired paged path: Exclude must NOT match AND Contains
    /// (or the compiled regex) must, over the message only, under ordinal/case-insensitive chosen by <c>CaseSensitive</c>. Runs C#-side so
    /// Unicode-correct <see cref="StringComparison.OrdinalIgnoreCase"/> folding and NonBacktracking semantics survive exactly — SQLite's
    /// LIKE/lower() fold ASCII only and would diverge on non-ASCII text.</summary>
    private static bool TextMatches(LogPageQuery q, Regex? regex, string message)
    {
        var comparison = q.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!string.IsNullOrEmpty(q.Exclude) && message.Contains(q.Exclude!, comparison))
        {
            return false;
        }

        if (regex is not null)
        {
            return regex.IsMatch(message); // message-only match — compiled NonBacktracking (+ IgnoreCase unless CaseSensitive).
        }

        return string.IsNullOrEmpty(q.Contains) || message.Contains(q.Contains!, comparison);
    }

    private static string EncodeCursor(int dayKey, long id) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{dayKey}:{id}"));

    /// <summary>Parses the opaque base64 <c>&lt;yyyyMMdd&gt;:&lt;offset&gt;</c> cursor with validation identical to the
    /// retired reader's decoder: False (→ empty page per <see cref="QueryBackward(LogPageQuery,string?)"/> docs) unless it
    /// decodes to exactly that shape with a real calendar date and an offset of -1 ("EOF of that day") or a non-negative value — on this
    /// backend the offset is the exclusive row-id cutoff inside the cursor's day.</summary>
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

    private static LogEntry ReadEntry(SqliteDataReader reader) =>
        new(FromUnixMilliseconds(reader.GetInt64(0)), (LogLevel)reader.GetInt32(1), reader.GetString(2));

    /// <summary>Mirrors the internal <c>LogEntry.NormalizeToUtc</c> contract (Local converts, Unspecified counts as already-UTC) at
    /// arm's length — Core keeps that helper internal and the seam should not widen just to share three switch arms.</summary>
    private static DateTime NormalizeToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    private static long ToUnixMilliseconds(DateTime utc) => new DateTimeOffset(utc.Ticks, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static DateTime FromUnixMilliseconds(long unixMs) => DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime;

    /// <summary>The yyyyMMdd integer form of a UTC instant — same day key the day files encoded in their names.</summary>
    private static int DayKey(DateTime utc) => utc.Year * 10000 + utc.Month * 100 + utc.Day;
}
