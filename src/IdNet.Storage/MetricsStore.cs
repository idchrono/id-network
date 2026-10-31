using Microsoft.Data.Sqlite;

namespace IdNet.Storage;

/// <summary>SQLite-backed monthly traffic rollup (plan sqlite-storage-and-server-dashboard task 07): one
/// <c>traffic_monthly</c> row per (node, calendar month) accumulating relayed byte counts for the admin Dashboard.
/// Written exclusively by <c>TrafficPersister</c> (one UPSERT per node per 60 s tick), read by future dashboard/API
/// tasks via <see cref="GetTrafficByMonths"/>.<para/>
/// Connection discipline mirrors <see cref="SqliteLogStore"/> exactly: WAL set once at open (it persists in the file
/// header), <c>synchronous=NORMAL</c> + busy timeout re-applied on every pooled checkout, and no shared mutable
/// connection — each operation checks out its own. This store intentionally shares the SAME database file as the log
/// store (<c>&lt;data&gt;/idnet.db</c>): tables are disjoint and SQLite's own locking plus the busy timeout arbitrate
/// the low-frequency writers, so there is nothing to coordinate beyond that.<para/>
/// The <c>month</c> key is a <c>"yyyy-MM"</c> string supplied by the caller — deliberately SERVER LOCAL time (the
/// operator-facing calendar bucket of the machine hosting the server), computed once per persist tick; raw bookkeeping
/// elsewhere stays UTC.</summary>
public sealed class MetricsStore
{
    /// <summary>How long an operation waits on a lock held by another connection before failing — same posture as
    /// <see cref="SqliteLogStore"/>.</summary>
    private const int BusyTimeoutMs = 5000;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS traffic_monthly (
            node_id  TEXT    NOT NULL,
            month    TEXT    NOT NULL,
            tx       INTEGER NOT NULL DEFAULT 0,
            rx       INTEGER NOT NULL DEFAULT 0,
            exit_tx  INTEGER NOT NULL DEFAULT 0,
            exit_rx  INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (node_id, month)
        );
        """;

    private readonly string _connectionString;

    /// <summary>One accumulated row: total bytes for one node in one month. tx/rx cover every frame the server
    /// relayed for that node; exit_tx/exit_rx is the internet-exit subset attributed exactly like the existing
    /// client↔gateway pair accounting.</summary>
    public readonly record struct TrafficRow(string NodeId, string Month, long Tx, long Rx, long ExitTx, long ExitRx);

    /// <summary>Opens (creating parent directory, file and schema as needed) the rollup store at <paramref name="path"/>.
    /// No retention pruning ever — monthly history is the point; rows are tiny and bounded by nodes × months.</summary>
    public MetricsStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = fullPath }.ToString();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL;" + SchemaSql; // WAL persists in the DB header, so set it once here…
        command.ExecuteNonQuery();
    }

    /// <summary>Add one delta to the (node, month) row, creating it on first touch: the UPSERT accumulation seam for
    /// the persister loop. All four counters grow monotonically; a zero delta still materializes the row (harmless).</summary>
    public void AddDelta(string nodeId, string month, long tx, long rx, long exitTx, long exitRx)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(month);

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO traffic_monthly (node_id, month, tx, rx, exit_tx, exit_rx)
            VALUES ($n, $m, $tx, $rx, $xtx, $exrx)
            ON CONFLICT (node_id, month) DO UPDATE SET
                tx       = tx       + excluded.tx,
                rx       = rx       + excluded.rx,
                exit_tx  = exit_tx  + excluded.exit_tx,
                exit_rx  = exit_rx  + excluded.exit_rx;
            """;
        command.Parameters.AddWithValue("$n", nodeId);
        command.Parameters.AddWithValue("$m", month);
        command.Parameters.AddWithValue("$tx", tx);
        command.Parameters.AddWithValue("$rx", rx);
        command.Parameters.AddWithValue("$xtx", exitTx);
        command.Parameters.AddWithValue("$exrx", exitRx);
        command.ExecuteNonQuery();
    }

    /// <summary>Rows for exactly the given "yyyy-MM" months, bucketed by month (months with no rows are absent). The
    /// Dashboard's current+previous-month query — an IN list over the PK prefix is a cheap index range scan. Rows come
    /// back ordered by node_id for deterministic rendering.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<TrafficRow>> GetTrafficByMonths(IReadOnlyCollection<string> months)
    {
        var result = new Dictionary<string, IReadOnlyList<TrafficRow>>(StringComparer.Ordinal);
        if (months.Count == 0)
        {
            return result; // nothing asked for: run no query
        }

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var placeholders = new List<string>(months.Count);
        var i = 0;
        foreach (var month in months)
        {
            var name = $"$m{i++}";
            placeholders.Add(name);
            command.Parameters.AddWithValue(name, month);
        }

        command.CommandText = $"SELECT node_id, month, tx, rx, exit_tx, exit_rx FROM traffic_monthly WHERE month IN ({string.Join(", ", placeholders)}) ORDER BY node_id;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var row = new TrafficRow(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5));
            if (!result.TryGetValue(row.Month, out var rows))
            {
                rows = new List<TrafficRow>();
                result[row.Month] = rows;
            }

            ((List<TrafficRow>)rows).Add(row);
        }

        return result;
    }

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
