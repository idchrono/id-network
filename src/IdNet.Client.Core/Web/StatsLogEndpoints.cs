using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Core.Logging;

namespace IdNet.Client.Web;

/// <summary>The observability area: traffic/drop statistics (persisted by the StatsStore) + the log tail.</summary>
internal static class StatsLogEndpoints
{
    public static void Map(WebApplication app, WebOptions o)
    {
        // ---- statistics (traffic, speed, drops — persisted by the StatsStore) ---------------
        app.MapGet("/api/stats", (HttpContext ctx) =>
            ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, o.App.Stats.Snapshot()) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // POST /api/stats/clear — resets the journal (cumulative + drop/session history, memory AND disk); a live session keeps counting from its own start.
        app.MapPost("/api/stats/clear", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            o.App.Stats.Clear();
            return ApiResults.Ok(ctx, new { ok = true });
        });

        // ---- log tail ----------------------------------------------------------------------
        // Without filters this answers with today's legacy payload byte-for-byte ({ lines } = AppLog.Snapshot()). With any of
        // from/to (UTC ISO), level or q present it instead answers { entries: [...] } — file day-slices merged chronologically
        // with the live ring buffer, deduped on exact timestamp+level+message. `from`/`to` are inclusive; `level` is a FLOOR
        // (`warn` matches warn AND error); `q` is an ordinal case-sensitive substring (the core reader's contract).
        app.MapGet("/api/logs", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var query = ctx.Request.Query;
            bool filtered = HasValue(query["from"]) || HasValue(query["to"]) || HasValue(query["level"]) || HasValue(query["q"]);
            if (!filtered)
            {
                return ApiResults.Ok(ctx, new { lines = AppLog.Snapshot() });
            }

            DateTime? fromUtc = null;
            DateTime? toUtc = null;
            LogLevel level = default; // only read when hasLevel is set below — the compiler needs it definite.
            bool hasLevel = false;
            string contains = query["q"].ToString(); // missing param reads as "" — treated as "no text filter" below.


            if (HasValue(query["from"]))
            {
                fromUtc = ParseIsoUtc(query["from"].ToString());
                if (fromUtc is null)
                {
                    return ApiResults.Err(ctx, "bad 'from' — expected a UTC ISO timestamp like 2026-10-19T12:33:05.123Z", StatusCodes.Status400BadRequest);
                }
            }

            if (HasValue(query["to"]))
            {
                toUtc = ParseIsoUtc(query["to"].ToString());
                if (toUtc is null)
                {
                    return ApiResults.Err(ctx, "bad 'to' — expected a UTC ISO timestamp like 2026-10-19T12:33:05.123Z", StatusCodes.Status400BadRequest);
                }
            }

            if (HasValue(query["level"]))
            {
                hasLevel = true;
                var token = query["level"].ToString(); // info|warn|error, case-insensitive — the same tokens the day files carry.
                level = token.ToLowerInvariant() switch
                {
                    "info" => LogLevel.Info,
                    "warn" => LogLevel.Warn,
                    "error" => LogLevel.Error,
                    _ => (LogLevel)(-1),
                };

                if ((int)level < 0)
                {
                    return ApiResults.Err(ctx, "bad 'level' — expected info|warn|error", StatusCodes.Status400BadRequest);
                }
            }

            LogLevel? minLevel = hasLevel ? level : null; // floor semantics: warn matches warn and error.
            var entries = QueryMerged(fromUtc, toUtc, minLevel, string.IsNullOrEmpty(contains) ? null : contains);
            return ApiResults.Ok(ctx, new { entries });
        });

        static bool HasValue(Microsoft.Extensions.Primitives.StringValues v) => !Microsoft.Extensions.Primitives.StringValues.IsNullOrEmpty(v);

        // Accepts the canonical `...Z` form and any ISO-8601 instant a browser pastes; naive values are taken as UTC.
        static DateTime? ParseIsoUtc(string value) =>
            DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var dto)
                ? dto.UtcDateTime
                : null;

    }

    /// <summary>The filtered /api/logs view: day-file slices from the core reader first, then live ring-buffer entries that have not
    /// reached a file yet — merged chronologically and deduped on exact (timestamp-ms, level, message), so lines present in both the
    /// buffer and today's sink file appear once. Capped at 5000 entries like <see cref="LogFileReader"/>.</summary>
    private static IReadOnlyList<object> QueryMerged(DateTime? fromUtc, DateTime? toUtc, LogLevel? minLevel, string? contains)
    {
        const int MaxEntries = LogFileReader.DefaultMaxEntries;

        var seen = new HashSet<(long Ticks, LogLevel Level, string Message)>();
        var merged = new List<LogEntry>();
        foreach (var entry in LogFileReader.Query(AppLog.LogDirectory, AppLog.FilePrefix, fromUtc, toUtc, minLevel: minLevel, contains: contains))
        {
            if (seen.Add((entry.TimestampUtc.Ticks, entry.Level, entry.Message)))
            {
                merged.Add(entry);
            }
        }

        foreach (var entry in AppLog.Entries()) // lines logged after the last sink flush — or all of them when no sink is attached.
        {
            if ((fromUtc is null || entry.TimestampUtc >= fromUtc.Value) &&
                (toUtc is null || entry.TimestampUtc <= toUtc.Value) &&
                (minLevel is null || entry.Level >= minLevel.Value) &&
                (contains is null || entry.Message.Contains(contains, StringComparison.Ordinal)) &&
                seen.Add((entry.TimestampUtc.Ticks, entry.Level, entry.Message)))
            {
                merged.Add(entry);
            }
        }

        return [.. merged.OrderBy(e => e.TimestampUtc).Take(MaxEntries)
            .Select(e => (object)new { tsUtc = ApiResults.IsoUtc(e.TimestampUtc), level = e.Level, message = e.Message })];
    }
}
