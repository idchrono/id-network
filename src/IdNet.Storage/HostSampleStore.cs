using Microsoft.Data.Sqlite;

namespace IdNet.Storage;

/// <summary>SQLite-backed whole-host metric samples for the admin Dashboard (plan sqlite-storage-and-server-dashboard
/// task 08): one row per sampler tick with CPU %, RAM and data-dir disk usage, pruned to a rolling 7-day window.<para/>
/// Connection discipline mirrors <see cref="SqliteLogStore"/> / <c>MetricsStore</c> exactly: WAL set once at open (it
/// persists in the file header), <c>synchronous=NORMAL</c> + busy timeout re-applied on every pooled checkout, and no
/// shared mutable connection. This store intentionally opens the SAME database file as both of them
/// (<c>&lt;data&gt;/idnet.db</c>): tables are disjoint and SQLite's locking plus the busy timeout arbitrate the few
/// low-frequency writers.<para/>
/// Timestamps are UTC milliseconds since the epoch (INTEGER). The clock is injectable so retention-boundary behaviour
/// (exactly-7-days) is testable without sleeping; production uses <see cref="DateTime.UtcNow"/>.<para/>
/// The table is a disposable rolling 7-day window, not a record of anything durable, so schema upgrades never migrate
/// it: a <c>host_samples</c> from an older build (one lacking the swap columns) is dropped and recreated on open — the
/// Dashboard just starts its history afresh. There is deliberately no in-place column-migration path.</summary>
public sealed class HostSampleStore
{
    /// <summary>How long an operation waits on a lock held by another connection before failing — same posture as
    /// <see cref="SqliteLogStore"/>.</summary>
    private const int BusyTimeoutMs = 5000;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS host_samples (
            ts_utc    INTEGER NOT NULL,
            cpu_pct   REAL    NULL,
            ram_used  INTEGER NULL,
            ram_total INTEGER NULL,
            disk_free INTEGER NULL,
            disk_total INTEGER NULL,
            swap_used INTEGER NULL,
            swap_total INTEGER NULL
        );
        CREATE INDEX IF NOT EXISTS host_samples_ts ON host_samples(ts_utc);
        """;

    private readonly string _connectionString;
    private readonly Func<DateTime> _clock;

    private static readonly Func<DateTime> DefaultClock = () => DateTime.UtcNow;

    /// <summary>One persisted sample row. Every metric column is nullable end-to-end: a source that failed to read
    /// this tick lands as SQL NULL rather than a fabricated zero. The swap pair trails with null defaults (plan #8) so
    /// existing positional constructions keep compiling; a host with no swap configured stores a real 0 / 0.</summary>
    public readonly record struct Sample(DateTime TimestampUtc, double? CpuPct, long? RamUsedBytes, long? RamTotalBytes, long? DiskFreeBytes, long? DiskTotalBytes, long? SwapUsedBytes = null, long? SwapTotalBytes = null);

    /// <summary>One aggregated time bucket (plan #6): the UTC-epoch-aligned bucket start plus SQL AVG/MAX over that
    /// bucket's rows (plan #8 adds the swap-used average). A column whose rows are all NULL aggregates to null (SQL
    /// semantics), never a fabricated zero.</summary>
    public readonly record struct Bucket(DateTime StartUtc, double? CpuAvgPct, double? CpuMaxPct, double? RamUsedAvgBytes, double? SwapUsedAvgBytes);

    /// <summary>Opens (creating parent directory, file and schema as needed) the samples store at <paramref name="path"/>.
    /// Cheap to call repeatedly — schema creation is IF-NOT-EXISTS, so co-locating with other stores on one file works.
    /// An outdated <c>host_samples</c> (missing either swap column) is dropped first — its index goes with it — and
    /// recreated with the current schema; that discards up to 7 days of samples, which is acceptable for this
    /// disposable rolling window. A current table is left untouched, so reopening keeps its rows.</summary>
    /// <param name="path">Database file path (&lt;data&gt;/idnet.db).</param>
    /// <param name="clock">"Now" for retention pruning (null = UTC wall clock). Seam for boundary tests.</param>
    public HostSampleStore(string path, Func<DateTime>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = fullPath }.ToString();
        _clock = clock ?? DefaultClock;

        using var connection = OpenConnection();
        DropOutdatedTable(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL;" + SchemaSql; // WAL persists in the DB header, so set it once here…
        command.ExecuteNonQuery();
    }

    /// <summary>Drops <c>host_samples</c> when it exists but predates the swap columns (fewer than both present), so
    /// the IF-NOT-EXISTS schema that follows recreates it in full. A missing table (fresh DB) or a current one is a
    /// no-op.</summary>
    private static void DropOutdatedTable(SqliteConnection connection)
    {
        using var probe = connection.CreateCommand();
        probe.CommandText = """
            SELECT COUNT(*), COUNT(CASE WHEN name IN ('swap_used', 'swap_total') THEN 1 END)
            FROM pragma_table_info('host_samples');
            """;
        long columns;
        long swapColumns;
        using (var reader = probe.ExecuteReader())
        {
            reader.Read();
            columns = reader.GetInt64(0);
            swapColumns = reader.GetInt64(1);
        }

        if (columns > 0 && swapColumns < 2)
        {
            using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TABLE host_samples;";
            drop.ExecuteNonQuery();
        }
    }

    /// <summary>Persist one sampler tick. The caller owns the timestamp (the reporter loop stamps it with its own
    /// clock), keeping this store a pure persistence surface.</summary>
    public void Insert(Sample sample)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO host_samples (ts_utc, cpu_pct, ram_used, ram_total, disk_free, disk_total, swap_used, swap_total)
            VALUES ($ts, $cpu, $ru, $rt, $df, $dt, $su, $st);
            """;
        command.Parameters.AddWithValue("$ts", ToUnixMs(sample.TimestampUtc));
        AddNullable(command, "$cpu", sample.CpuPct);
        AddNullable(command, "$ru", sample.RamUsedBytes);
        AddNullable(command, "$rt", sample.RamTotalBytes);
        AddNullable(command, "$df", sample.DiskFreeBytes);
        AddNullable(command, "$dt", sample.DiskTotalBytes);
        AddNullable(command, "$su", sample.SwapUsedBytes);
        AddNullable(command, "$st", sample.SwapTotalBytes);
        command.ExecuteNonQuery();
    }

    /// <summary>Rows from <paramref name="fromUtc"/> onwards aggregated into <paramref name="bucket"/>-sized buckets,
    /// oldest → newest. <paramref name="fromUtc"/> is floored to the bucket size (UTC-epoch aligned), so a mid-bucket
    /// start still includes that bucket's earlier rows and every returned bucket is complete. Buckets with no rows are
    /// simply absent (the caller decides how to render gaps).</summary>
    public IReadOnlyList<Bucket> Buckets(DateTime fromUtc, TimeSpan bucket)
    {
        var bucketMs = (long)bucket.TotalMilliseconds;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(bucketMs, 0L, nameof(bucket));

        var fromMs = ToUnixMs(fromUtc);
        var flooredFrom = fromMs - (((fromMs % bucketMs) + bucketMs) % bucketMs); // floor (not truncate) for pre-epoch safety
        var result = new List<Bucket>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (ts_utc / $b) * $b AS start, AVG(cpu_pct), MAX(cpu_pct), AVG(ram_used), AVG(swap_used)
            FROM host_samples WHERE ts_utc >= $from GROUP BY start ORDER BY start;
            """;
        command.Parameters.AddWithValue("$b", bucketMs);
        command.Parameters.AddWithValue("$from", flooredFrom);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new Bucket(
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)).UtcDateTime,
                ReadNullableDouble(reader, 1),
                ReadNullableDouble(reader, 2),
                ReadNullableDouble(reader, 3),
                ReadNullableDouble(reader, 4)));
        }

        return result;
    }

    /// <summary>The newest persisted sample (the Dashboard's live gauges), or null when the table is empty.</summary>
    public Sample? Latest()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ts_utc, cpu_pct, ram_used, ram_total, disk_free, disk_total, swap_used, swap_total FROM host_samples ORDER BY ts_utc DESC LIMIT 1;";
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new Sample(
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)).UtcDateTime,
            ReadNullableDouble(reader, 1),
            ReadNullableInt64(reader, 2),
            ReadNullableInt64(reader, 3),
            ReadNullableInt64(reader, 4),
            ReadNullableInt64(reader, 5),
            ReadNullableInt64(reader, 6),
            ReadNullableInt64(reader, 7));
    }

    /// <summary>Delete rows strictly older than <paramref name="olderThan"/> before now (a row stamped exactly at the
    /// boundary survives — pruning ages data out, it does not punish the tick that lands on the line). Returns the
    /// number of deleted rows. Called by the reporter loop every insert tick.</summary>
    public int Prune(TimeSpan olderThan)
    {
        var cutoff = ToUnixMs(_clock() - olderThan);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM host_samples WHERE ts_utc < $cutoff;";
        command.Parameters.AddWithValue("$cutoff", cutoff);
        return command.ExecuteNonQuery();
    }

    private static void AddNullable(SqliteCommand command, string name, double? value)
        => command.Parameters.AddWithValue(name, value.HasValue ? (object)value.Value : DBNull.Value);

    private static void AddNullable(SqliteCommand command, string name, long? value)
        => command.Parameters.AddWithValue(name, value.HasValue ? (object)value.Value : DBNull.Value);

    private static double? ReadNullableDouble(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);

    private static long? ReadNullableInt64(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static long ToUnixMs(DateTime utc) => new DateTimeOffset(utc.ToUniversalTime(), TimeSpan.Zero).ToUnixTimeMilliseconds();

    /// <summary>Checks out a pooled connection and re-applies the session pragmas (<c>synchronous</c>,
    /// <c>busy_timeout</c>) because a freshly created pool connection does not carry them — same as SqliteLogStore.</summary>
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
}
