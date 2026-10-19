using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Core.Logging;
using IdNet.Server.Logging;

namespace IdNet.Server.Web;

/// <summary>The server log query area (plan file-logging-incident-analysis task 04): GET /api/logs exposes the day files under
/// `<dataDir>/logs` plus <see cref="ServerLog"/>'s live ring to the loopback admin UI. Wire shape: every success answers
/// `{ entries: [{ tsUtc, level, message }], truncated }` — `tsUtc` is the canonical file timestamp form (`2026-10-19T12:33:05.123Z`,
/// byte-for-byte what a rendered day-file line carries), `level` is the lowercase token (info|warn|error, same strings as the client's
/// /api/logs) and `truncated` says entries beyond the returned window exist (or may — see <see cref="QueryFiltered"/>). No params →
/// newest ~500 lines: today's file tail merged with the live ring; any of from/to/level/q switches to a filtered query over ALL day
/// files via <see cref="LogFileReader"/>, capped at 5000. The logs directory is only ever ServerLog.LogDirectory and the reader opens
/// nothing but `<prefix>-YYYYMMDD.log` names inside it — `from`/`to`/`level` are parsed as date/enum (garbage → 400) and `q` never
/// touches a path, so query params cannot steer file IO anywhere. Auth exactly like every other /api route; the full contract lives in
/// knowledge-base/server/web-api-contract.md.</summary>
internal static class LogsEndpoints
{
    public static void Map(WebApplication app, WebOptions o)
    {
        // GET /api/logs?from=&to=&level=&q= — `from`/`to` are inclusive UTC ISO timestamps; `level` is a FLOOR (`warn` matches warn AND
        // error); `q` is an ordinal case-sensitive substring (the core reader's contract). Merged results dedupe on exact
        // (timestamp-ms, level, message) so lines present in both the ring and today's flushed file appear once. Chronological order always.
        app.MapGet("/api/logs", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var query = ctx.Request.Query;
            bool filtered = HasValue(query["from"]) || HasValue(query["to"]) || HasValue(query["level"]) || HasValue(query["q"]);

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

            var dir = ServerLog.LogDirectory; // null before Initialize (early boot / bare test hosts): ring-only answer, no file IO at all.
            List<LogEntry> merged;
            bool truncated = false; // default-view stays honest when nothing was dropped past the newest window.
            if (filtered)
            {
                LogLevel? minLevel = hasLevel ? level : null; // floor semantics: warn matches warn and error — the client-side choice this mirrors.
                IReadOnlyList<LogEntry> fileMatches = dir is not null
                    ? LogFileReader.Query(dir, ServerLog.FilePrefix, fromUtc, toUtc, minLevel, contains: string.IsNullOrEmpty(contains) ? null : contains)
                    : []; // at most LogFileReader.DefaultMaxEntries — the reader's own cap.
                merged = [.. fileMatches];
                truncated = fileMatches.Count >= LogFileReader.DefaultMaxEntries; // scan stopped at the cap: more matches may exist beyond it (exact-cap answers over-report true, never miss a truncation).
            }
            else
            {
                // Newest ~500 view: today's whole tail from the reader + the ring. maxEntries=int.MaxValue so TakeLast below can pick the NEWEST window — capping at 500 here would bias toward the earliest lines of today.
                IReadOnlyList<LogEntry> fileTail = dir is not null
                    ? LogFileReader.Query(dir, ServerLog.FilePrefix, fromUtc: DateTime.UtcNow.Date, maxEntries: int.MaxValue)
                    : [];
                merged = [.. fileTail];
            }

            var seen = new HashSet<(long Ticks, LogLevel Level, string Message)>();
            foreach (var entry in merged)
            {
                seen.Add((entry.TimestampUtc.Ticks, entry.Level, entry.Message)); // the ring pass below must not re-add what already came from a file.
            }

            foreach (var entry in ServerLog.Recent()) // lines logged after the last sink flush — or all of them when no sink is attached. Filtered mode only keeps those inside the window/floor/q: merging unconditionally equals "merge when `to` covers now" plus correct answers for windows ending just before it.
            {
                if ((fromUtc is null || entry.TimestampUtc >= fromUtc.Value) &&
                    (toUtc is null || entry.TimestampUtc <= toUtc.Value) &&
                    (!filtered || !hasLevel || entry.Level >= level) &&
                    (string.IsNullOrEmpty(contains) || entry.Message.Contains(contains, StringComparison.Ordinal)) &&
                    seen.Add((entry.TimestampUtc.Ticks, entry.Level, entry.Message))) // dedupe key: exact ms timestamp + level + message.
                {
                    merged.Add(entry);
                }
            }

            IReadOnlyList<LogEntry> page;
            if (filtered)
            {
                var sorted = new List<LogEntry>(merged.Count);
                foreach (var entry in merged.OrderBy(e => e.TimestampUtc)) // stable: same-ms lines keep file-then-ring order, the honest tie-break.
                {
                    sorted.Add(entry);
                }

                if (sorted.Count > LogFileReader.DefaultMaxEntries)
                {
                    truncated = true;
                    page = [.. sorted.Take(LogFileReader.DefaultMaxEntries)]; // earliest-first window per the reader's cap convention.
                }
                else
                {
                    page = sorted;
                }
            }
            else
            {
                var all = merged.OrderBy(e => e.TimestampUtc).ToList();
                if (all.Count > ServerLog.MaxEntries)
                {
                    truncated = true; // older matches existed beyond the newest-ring-sized window we serve.
                    page = [.. all.TakeLast(ServerLog.MaxEntries)]; // "newest ~500" — drop from the top of the chronology.
                }
                else
                {
                    page = all;
                }
            }

            return ApiResults.Ok(ctx, new
            {
                entries = page.Select(e => new { tsUtc = IsoUtc(e.TimestampUtc), level = Token(e.Level), message = e.Message }).ToArray(),
                truncated,
            });
        });

        static bool HasValue(Microsoft.Extensions.Primitives.StringValues v) => !Microsoft.Extensions.Primitives.StringValues.IsNullOrEmpty(v);

        // Accepts the canonical `...Z` form and any ISO-8601 instant a browser pastes; naive values are taken as UTC (same contract as the client endpoint).
        static DateTime? ParseIsoUtc(string value) =>
            DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var dto)
                ? dto.UtcDateTime
                : null;

        // The canonical UTC ISO timestamp on the log wire shapes — byte-for-byte LogEntry's rendered file timestamps.
        static string IsoUtc(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

        // Lowercase level tokens, identical to the day files and the client /api/logs enum-as-camelCase strings — stable regardless of JSON converter choices on this side.
        static string Token(LogLevel level) => level switch
        {
            LogLevel.Info => "info",
            LogLevel.Warn => "warn",
            LogLevel.Error => "error",
            _ => level.ToString().ToLowerInvariant(), // a future enum value must never crash the endpoint — pass it through lowercased.
        };
    }
}
