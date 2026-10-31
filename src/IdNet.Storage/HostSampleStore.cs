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
/// (exactly-7-days) is testable without sleeping; production uses <see cref="DateTime.UtcNow"/>.</summary>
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
            disk_total INTEGER NULL
        );
        CREATE INDEX IF NOT EXISTS host_samples_ts ON host_samples(ts_utc);
        """;

    private readonly string _connectionString;
    private readonly Func<DateTime> _clock;

    private static readonly Func<DateTime> DefaultClock = () => DateTime.UtcNow;

    /// <summary>One persisted sample row. Every metric column is nullable end-to-end: a source that failed to read
    /// this tick lands as SQL NULL rather than a fabricated zero.</summary>
    public readonly record struct Sample(DateTime TimestampUtc, double? CpuPct, long? RamUsedBytes, long? RamTotalBytes, long? DiskFreeBytes, long? DiskTotalBytes);

    /// <summary>Opens (creating parent directory, file and schema as needed) the samples store at <paramref name="path"/>.
    /// Cheap to call repeatedly — schema creation is IF-NOT-EXISTS, so co-locating with other stores on one file works.</summary>
    /// <param name="path">Database file path (&lt;data&gt;/idnet.db).</param>
    /// <param name="clock">"Now" for retention pruning and window queries (null = UTC wall clock). Seam for boundary tests.</param>
    public HostSampleStore(string path, Func<DateTime>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = fullPath }.ToString();
        _clock = clock ?? DefaultClock;

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL;" + SchemaSql; // WAL persists in the DB header, so set it once here…
        command.ExecuteNonQuery();
    }

    /// <summary>Persist one sampler tick. The caller owns the timestamp (the reporter loop stamps it with its own
    /// clock), keeping this store a pure persistence surface.</summary>
    public void Insert(Sample sample)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO host_samples (ts_utc, cpu_pct, ram_used, ram_total, disk_free, disk_total)
            VALUES ($ts, $cpu, $ru, $rt, $df, $dt);
            """;
        command.Parameters.AddWithValue("$ts", ToUnixMs(sample.TimestampUtc));
        AddNullable(command, "$cpu", sample.CpuPct);
        AddNullable(command, "$ru", sample.RamUsedBytes);
        AddNullable(command, "$rt", sample.RamTotalBytes);
        AddNullable(command, "$df", sample.DiskFreeBytes);
        AddNullable(command, "$dt", sample.DiskTotalBytes);
        command.ExecuteNonQuery();
    }

    /// <summary>Samples from the last <paramref name="window"/> (inclusive of its start boundary), oldest → newest —
    /// the Dashboard's chart feed. Rows stamped in the future are included too (a caller-clock skew should not hide data).</summary>
    public IReadOnlyList<Sample> Recent(TimeSpan window)
    {
        var cutoff = ToUnixMs(_clock() - window);
        var result = new List<Sample>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ts_utc, cpu_pct, ram_used, ram_total, disk_free, disk_total FROM host_samples WHERE ts_utc >= $cutoff ORDER BY ts_utc ASC;";
        command.Parameters.AddWithValue("$cutoff", cutoff);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new Sample(
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)).UtcDateTime,
                ReadNullableDouble(reader, 1),
                ReadNullableInt64(reader, 2),
                ReadNullableInt64(reader, 3),
                ReadNullableInt64(reader, 4),
                ReadNullableInt64(reader, 5)));
        }

        return result;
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
