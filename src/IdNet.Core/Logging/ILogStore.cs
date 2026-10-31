namespace IdNet.Core.Logging;

/// <summary>The storage seam the API layers (<c>LogsEndpoints</c>, <c>StatsLogApi</c>) code against once persistence moves from
/// day files to SQLite (plan sqlite-storage-and-server-dashboard). Lives in Core — not <c>IdNet.Storage</c> — so
/// <c>IdNet.Client.Core</c> and <c>IdNet.Client.Droid</c> can compile against it without ever pulling the native
/// <c>libe_sqlite3</c>; only server/desktop host projects bind an implementation behind it (Android attaches none and stays
/// ring-only, exactly like today's "no directory yet" branch). Semantics follow the frozen contract of the retired day-file pipeline
/// wherever they overlap:
/// inclusive UTC windows accepting any DateTimeKind, case-SENSITIVE ordinal substring matching, oldest-first capped forward
/// queries, and corrupt-free reads (the store never yields a row it could not round-trip).</summary>
public interface ILogStore
{
    /// <summary>Hard cap on entries returned by one forward query (the page ceiling inherited from the retired day-file reader;
    /// 5000 is now the canonical default for every log query).</summary>
    const int DefaultMaxEntries = 5000;

    /// <summary>Persists one entry. Implementations must be safe to call from the Serilog async writer thread while API threads
    /// read.</summary>
    void Write(LogEntry entry);

    /// <summary>Forward (oldest-first) capped query:
    /// `fromUtc`/`toUtc` bound the timestamp inclusively (any DateTimeKind; both null = everything), at most one of
    /// `minLevel`/`exactLevel` is normally set but both AND together when supplied, `contains` is an ordinal CASE-SENSITIVE
    /// substring match over the message only (empty/null = no text filter), and at most `maxEntries` rows come back (a
    /// non-positive limit yields none). Ties on equal timestamps keep write order.</summary>
    IReadOnlyList<LogEntry> Query(
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        LogLevel? minLevel = null,
        LogLevel? exactLevel = null,
        string? contains = null,
        int maxEntries = DefaultMaxEntries);

    /// <summary>Newest-first page + opaque resumable cursor ("load older"), keeping the tuple shape the endpoints already port.
    /// The wire-opaque cursor is base64 `<yyyyMMdd>:<byteOffset>` where offset `-1` means "EOF of that day"
    /// and a non-negative value is the start of the oldest line returned by the previous page; the SQLite backend keeps the exact token
    /// shape and validation but reads the offset as an exclusive write-order row-id cutoff inside the calendar day named by the date part
    /// (a per-day keyset that resumes newest-first paging through the frozen two-part encoding — see <c>SqliteLogStore.QueryBackward</c>,
    /// plan task 02).</summary>
    (IReadOnlyList<LogEntry> Entries, string? NextCursor, bool WorkCapped) QueryBackward(LogPageQuery query, string? cursor = null);

    /// <summary>Uncapped forward lazy stream over everything intersecting an inclusive UTC window — the download/archive counterpart
    /// of <see cref="Query"/>: only the timestamp window is applied here (text/level predicates stay caller-side so one pass serves
    /// every filter combination), rows materialize lazily, and callers may stop enumerating at any point. An inverted window yields
    /// nothing, same contract as <see cref="Query"/>.</summary>
    IEnumerable<LogEntry> Enumerate(DateTime? fromUtc = null, DateTime? toUtc = null);

    /// <summary>Deletes every entry strictly older than `olderThanUtc` and reports how many went. The retention engine calls it with
    /// `today.Date.AddDays(-RetentionDays)` to reproduce the retired day-file sink's whole-UTC-day cutoff exactly.</summary>
    int Prune(DateTime olderThanUtc);

    /// <summary>The retained range in one cheap read (clean/archive reporting): null bounds + zero count on an empty store.</summary>
    (DateTime? Oldest, DateTime? Newest, long Count) Bounds();

    /// <summary>Best-effort durability nudge for hosts that want persisted data out of the write-ahead log before answering a reader
    /// or shutting down; returns promptly even under load.</summary>
    void Flush();
}
