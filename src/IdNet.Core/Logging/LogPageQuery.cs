namespace IdNet.Core.Logging;

/// <summary>Filter/page options for <see cref="ILogStore.QueryBackward(LogPageQuery,string?)"/>: inclusive UTC window
/// (`FromUtc`/`ToUtc`, any DateTimeKind), explicit level set (null = all levels), `Contains` must match AND `Exclude` must not under
/// the ordinal/case-insensitive comparison chosen by `CaseSensitive`, Regex mode over the message only, and a page size clamped to
/// `[1, ILogStore.DefaultMaxEntries]` inside. Introduced with plan sqlite-storage-and-server-dashboard task 01 as the one query record
/// shared by the storage seam; its shape and defaults are frozen.</summary>
public sealed record LogPageQuery(
    DateTime? FromUtc = null,
    DateTime? ToUtc = null,
    IReadOnlySet<LogLevel>? Levels = null,   // explicit set; null = all levels
    string? Contains = null,
    string? Exclude = null,
    bool CaseSensitive = false,
    bool Regex = false,
    int Limit = ILogStore.DefaultMaxEntries);
