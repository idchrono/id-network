using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Core.Logging;

namespace IdNet.Client.Web;

/// <summary>The observability area: traffic/drop statistics (persisted by the StatsStore) + the log tail (plan
/// file-logging-incident-analysis, extended by log-search-console phase 2 exactly like the server's LogsEndpoints): GET /api/logs
/// without any filter param still answers today's legacy payload byte-for-byte ({ lines } = AppLog.Snapshot()). With any of
/// from/to (UTC ISO), level or q present it instead answers { entries: [...] } — file day-slices merged chronologically with the live
/// ring buffer, deduped on exact timestamp+level+message; that shape stays key-for-key unchanged when none of the new params is used.
/// Additive params: `qnot` excludes matching messages, `re=1` makes `q` a .NET regex over the message only, `ci=1` case-insensitizes
/// q/qnot substring compares, `levels=info,warn,error` an explicit set that takes precedence over the legacy floor `level`,
/// `sort=newest|oldest` (default oldest — every pre-existing response keeps its exact behavior), `limit` clamped to [1, 5000], and
/// `cursor` (opaque base64 `<yyyyMMdd>:<offset>` from a previous answer, valid only with sort=newest); paged newest-first answers carry
/// `truncated` plus an optional `nextCursor` (omitted while null by ApiResults' WhenWritingNull convention). GET /api/logs/download
/// streams chronologically-rendered matches as a text/plain attachment named idnet-client-&lt;utcstamp&gt;.log (~64 MiB cap then a final
/// `[truncated at 64 MiB]` line). The logs directory is only ever AppLog.LogDirectory and the reader opens nothing but
/// `<prefix>-YYYYMMDD.log` names inside it — dates/enums/cursors are parsed or shape-validated before any file IO beyond day-file-name
/// selection, so query params cannot steer paths anywhere. A missing/empty log dir (the Android buffer-only posture: no sink files)
/// yields empty file parts and ring-only answers. Auth exactly like every other /api route.</summary>
internal static class StatsLogEndpoints
{
    private const long DownloadCapBytes = 64L * 1024 * 1024; // rendered-text budget for one download; past it a marker line closes the file.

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
        // GET /api/logs?from=&to=&level=&q=&qnot=&re=&ci=&levels=&sort=&limit=&cursor= — `from`/`to` are inclusive UTC ISO timestamps;
        // `level` is a FLOOR (`warn` matches warn AND error), `levels` an explicit set that wins over the floor when both are present; `q`
        // is an ordinal case-sensitive substring (the core reader's contract) unless `ci=1` relaxes it or `re=1` turns it into a message-only
        // regex; `qnot` excludes under the same comparison. Merged results dedupe on exact (timestamp-ms, level, message) so lines present in
        // both the ring and today's flushed file appear once. Chronological order always — except sort=newest, which answers newest-first with
        // a resumable nextCursor. Without any filter param the legacy `{ lines }` snapshot answers unchanged.
        app.MapGet("/api/logs", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var query = ctx.Request.Query;
            if (ParseFilters(query, out var f) is (string filterErr, int filterStatus))
            {
                return ApiResults.Err(ctx, filterErr, filterStatus);
            }

            string sort = "oldest"; // default keeps every pre-existing response byte-identical: forward scan, earliest-first window.
            if (HasValue(query["sort"]))
            {
                sort = query["sort"].ToString().ToLowerInvariant();
                if (sort != "newest" && sort != "oldest")
                {
                    return ApiResults.Err(ctx, "bad 'sort' — expected newest|oldest", StatusCodes.Status400BadRequest);
                }
            }

            int limit = LogFileReader.DefaultMaxEntries; // absent → the reader's own cap, exactly as before the param existed.
            if (HasValue(query["limit"]))
            {
                if (!int.TryParse(query["limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit < 1)
                {
                    return ApiResults.Err(ctx, $"bad 'limit' — expected an integer between 1 and {LogFileReader.DefaultMaxEntries}", StatusCodes.Status400BadRequest);
                }

                limit = Math.Min(limit, LogFileReader.DefaultMaxEntries); // over-cap values clamp instead of erroring.
            }

            string? cursor = HasValue(query["cursor"]) ? query["cursor"].ToString() : null;
            if (cursor is not null)
            {
                if (sort != "newest")
                {
                    return ApiResults.Err(ctx, "bad 'cursor' — only valid with sort=newest", StatusCodes.Status400BadRequest);
                }

                if (!IsValidCursor(cursor))
                {
                    return ApiResults.Err(ctx, "bad 'cursor' — expected an opaque token from a previous response", StatusCodes.Status400BadRequest);
                }
            }

            bool pagedNewest = sort == "newest";
            if (!f.AnyFilter && !pagedNewest)
            {
                return ApiResults.Ok(ctx, new { lines = AppLog.Snapshot() }); // byte-for-byte legacy payload: the gate switches modes on filter params only, exactly as before the new ones existed.
            }

            if (pagedNewest)
            {
                return QueryNewest(ctx, f, limit, cursor);
            }

            return ApiResults.Ok(ctx, new { entries = QueryMerged(f, limit) });
        });

        // GET /api/logs/download?from=&to=&level=&q=&qnot=&re=&ci=&levels= — streams every matching rendered line chronologically as a
        // text/plain attachment named idnet-client-<utcstamp>.log (sort/limit/cursor are meaningless here and ignored). Same auth and
        // validation as the query route; ring lines merge in deduped exactly like the filtered view. The stream stops at ~64 MiB with a
        // final `[truncated at 64 MiB]` marker line. A missing log dir (Android buffer-only) still streams the ring part alone.
        app.MapGet("/api/logs/download", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                await WriteErrAsync(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
                return;
            }

            if (ParseFilters(ctx.Request.Query, out var f) is (string filterErr, int filterStatus))
            {
                await WriteErrAsync(ctx, filterErr, filterStatus);
                return;
            }

            var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"idnet-client-{stamp}.log\"";

            IEnumerable<LogEntry> files = LogFileReader.Enumerate(AppLog.LogDirectory, AppLog.FilePrefix, f.FromUtc, f.ToUtc); // lazy forward scan; only its timestamp window pre-filters…
            files = files.Where(e => LevelOk(e.Level, f) && TextOk(f, e.Message)); // …levels and text predicates ride on top, still lazily under the byte budget.
            List<LogEntry> ring = [.. AppLog.Entries()
                .Where(e => InWindow(e.TimestampUtc, f) && LevelOk(e.Level, f) && TextOk(f, e.Message))
                .OrderBy(e => e.TimestampUtc)]; // ascending for the merge; deduped against file lines on the shared key as we go.

            var seen = new HashSet<(long Ticks, LogLevel Level, string Message)>();
            using var fe = files.GetEnumerator();
            bool hasFile = fe.MoveNext();
            int ri = 0;
            long bytes = 0;
            bool capped = false;
            await using var writer = new StreamWriter(ctx.Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true);
            writer.NewLine = "\n"; // canonical LF line endings, identical to the day files.
            while (true)
            {
                LogEntry entry;
                bool tookFile;
                if (ri < ring.Count && (!hasFile || ring[ri].TimestampUtc < fe.Current.TimestampUtc))
                {
                    entry = ring[ri++]; // strict `<` keeps same-ms ties file-then-ring — the established stable order.
                    tookFile = false;
                }
                else if (hasFile)
                {
                    entry = fe.Current;
                    tookFile = true;
                }
                else
                {
                    break;
                }

                if (tookFile)
                {
                    hasFile = fe.MoveNext();
                }

                if (!seen.Add((entry.TimestampUtc.Ticks, entry.Level, entry.Message)))
                {
                    continue; // a ring copy of an already-written flushed line collapses to one occurrence.
                }

                var line = entry.Render();
                int lineBytes = Encoding.UTF8.GetByteCount(line) + 1; // + the newline.
                if (bytes + lineBytes > DownloadCapBytes)
                {
                    capped = true;
                    break;
                }

                await writer.WriteLineAsync(line);
                bytes += lineBytes;
            }

            if (capped)
            {
                await writer.WriteLineAsync("[truncated at 64 MiB]");
            }

            await writer.FlushAsync();
        });
    }

    /// <summary>The filtered /api/logs view: day-file slices from the core reader first, then live ring-buffer entries that have not
    /// reached a file yet — merged chronologically and deduped on exact (timestamp-ms, level, message), so lines present in both the
    /// buffer and today's sink file appear once. Capped at `limit` entries like <see cref="LogFileReader"/>.</summary>
    private static IReadOnlyList<object> QueryMerged(Filters f, int limit)
    {
        // Pass through to the reader only what its own filters express exactly (window, floor-as-minLevel, case-sensitive substring);
        // level sets, regex and ci stay caller-side so one forward pass serves every combination without over-filtering.
        LogLevel? minLevel = f.Levels is null && f.HasFloor ? f.FloorLevel : null;
        string? contains = !f.RegexOn && f.CaseSensitive && !string.IsNullOrEmpty(f.Contains) ? f.Contains : null;

        var seen = new HashSet<(long Ticks, LogLevel Level, string Message)>();
        var merged = new List<LogEntry>();
        foreach (var entry in LogFileReader.Query(AppLog.LogDirectory, AppLog.FilePrefix, f.FromUtc, f.ToUtc, minLevel: minLevel, contains: contains, maxEntries: limit))
        {
            if (LevelOk(entry.Level, f) && TextOk(f, entry.Message) &&
                seen.Add((entry.TimestampUtc.Ticks, entry.Level, entry.Message)))
            {
                merged.Add(entry);
            }
        }

        foreach (var entry in AppLog.Entries()) // lines logged after the last sink flush — or all of them when no sink is attached.
        {
            if (InWindow(entry.TimestampUtc, f) && LevelOk(entry.Level, f) && TextOk(f, entry.Message) &&
                seen.Add((entry.TimestampUtc.Ticks, entry.Level, entry.Message)))
            {
                merged.Add(entry);
            }
        }

        return [.. merged.OrderBy(e => e.TimestampUtc).Take(limit)
            .Select(e => (object)new { tsUtc = ApiResults.IsoUtc(e.TimestampUtc), level = e.Level, message = e.Message })];
    }

    /// <summary>sort=newest: one page via <see cref="LogFileReader.QueryBackward"/> plus head-side ring merge on a first page whose window
    /// reaches now — unflushed live lines appear above the file content exactly once (shared dedupe key), and pages carrying a cursor are
    /// pure-file so nothing shown above can reappear or slip. A missing log directory (Android buffer-only) answers from the ring alone.</summary>
    private static IResult QueryNewest(HttpContext ctx, Filters f, int limit, string? cursor)
    {
        IReadOnlySet<LogLevel>? levels = f.Levels ?? (!f.HasFloor ? null : new HashSet<LogLevel>(Enum.GetValues<LogLevel>().Where(l => l >= f.FloorLevel)));
        var pq = new LogPageQuery(f.FromUtc, f.ToUtc, levels, NullIfEmpty(f.Contains), NullIfEmpty(f.Exclude), f.CaseSensitive, f.RegexOn, limit);
        var (fileEntries, nextCursor, workCapped) = LogFileReader.QueryBackward(AppLog.LogDirectory, AppLog.FilePrefix, pq, cursor); // missing dir → empty file part, documented reader posture.

        bool truncated = workCapped || nextCursor is not null; // more matches exist past this window: resumable via nextCursor, or cut by the reader's scan caps.
        List<LogEntry> page = [.. fileEntries]; // newest-first as scanned.
        if (cursor is null && (f.ToUtc is null || f.ToUtc.Value >= DateTime.UtcNow))
        {
            var seen = new HashSet<(long Ticks, LogLevel Level, string Message)>();
            foreach (var entry in fileEntries)
            {
                seen.Add((entry.TimestampUtc.Ticks, entry.Level, entry.Message));
            }

            var head = new List<LogEntry>();
            foreach (var entry in AppLog.Entries()) // first page whose window reaches "now": live-not-yet-flushed lines join at the head…
            {
                if (InWindow(entry.TimestampUtc, f) && LevelOk(entry.Level, f) && TextOk(f, entry.Message) &&
                    seen.Add((entry.TimestampUtc.Ticks, entry.Level, entry.Message)))
                {
                    head.Add(entry);
                }
            }

            if (head.Count > 0)
            {
                page = [.. page.Concat(head).OrderByDescending(e => e.TimestampUtc)]; // …and a stable re-sort keeps file order among equal-ms ties without disturbing anything else.
            }
        }

        return ApiResults.Ok(ctx, new
        {
            entries = page.Select(e => new { tsUtc = ApiResults.IsoUtc(e.TimestampUtc), level = e.Level, message = e.Message }).ToArray(),
            truncated,
            nextCursor, // null when no older content exists — omitted from the JSON by ApiResults' WhenWritingNull convention.
        });
    }

    /// <summary>Parses + validates every shared filter param of both routes (query and download) BEFORE any file IO beyond day-file-name
    /// selection: bad dates/level tokens/regex produce the established `bad '<param>' — …` 400 wording; `qnot`, `re=1`, `ci=1` extend the text
    /// predicate; `levels=a,b` is an explicit set that takes precedence over the legacy floor `level` (the floor still has to parse).</summary>
    private static (string Error, int Status)? ParseFilters(IQueryCollection query, out Filters f)
    {
        DateTime? fromUtc = null;
        if (HasValue(query["from"]))
        {
            fromUtc = ParseIsoUtc(query["from"].ToString());
            if (fromUtc is null)
            {
                f = null!;
                return ("bad 'from' — expected a UTC ISO timestamp like 2026-10-19T12:33:05.123Z", StatusCodes.Status400BadRequest);
            }
        }

        DateTime? toUtc = null;
        if (HasValue(query["to"]))
        {
            toUtc = ParseIsoUtc(query["to"].ToString());
            if (toUtc is null)
            {
                f = null!;
                return ("bad 'to' — expected a UTC ISO timestamp like 2026-10-19T12:33:05.123Z", StatusCodes.Status400BadRequest);
            }
        }

        bool hasFloor = false;
        LogLevel floor = default; // only read when hasFloor is set above — the compiler needs it definite.
        if (HasValue(query["level"]))
        {
            var token = query["level"].ToString(); // debug|info|warn|error, case-insensitive — the same tokens the day files carry.
            floor = token.ToLowerInvariant() switch
            {
                "debug" => LogLevel.Debug,
                "info" => LogLevel.Info,
                "warn" => LogLevel.Warn,
                "error" => LogLevel.Error,
                _ => (LogLevel)(-1),
            };

            if ((int)floor < 0)
            {
                f = null!;
                return ("bad 'level' — expected debug|info|warn|error", StatusCodes.Status400BadRequest);
            }

            hasFloor = true;
        }

        IReadOnlySet<LogLevel>? levels = null;
        if (HasValue(query["levels"]))
        {
            var set = new HashSet<LogLevel>();
            foreach (var raw in query["levels"].ToString().Split(','))
            {
                if (!TryLevelToken(raw, out var lv))
                {
                    f = null!;
                    return ("bad 'levels' — expected comma-separated debug|info|warn|error", StatusCodes.Status400BadRequest);
                }

                set.Add(lv);
            }

            if (set.Count == 0)
            {
                f = null!;
                return ("bad 'levels' — expected comma-separated debug|info|warn|error", StatusCodes.Status400BadRequest);
            }

            levels = set; // takes precedence over the floor when both are present.
        }

        string contains = query["q"].ToString(); // missing param reads as "" — treated as "no text filter" below.
        string exclude = query["qnot"].ToString(); // same: "" means no exclusion predicate at all.
        bool regexOn = FlagOn(query["re"]);
        bool ci = FlagOn(query["ci"]);
        Regex? pattern = null;
        if (regexOn && !string.IsNullOrEmpty(contains))
        {
            try
            {
                // Same options QueryBackward compiles with, so highlights/results never disagree between surfaces; NonBacktracking bounds worst-case cost.
                pattern = new Regex(contains, RegexOptions.Compiled | RegexOptions.NonBacktracking | (ci ? RegexOptions.IgnoreCase : RegexOptions.None));
            }
            catch (ArgumentException)
            {
                f = null!;
                return ("bad 'q' — invalid regular expression", StatusCodes.Status400BadRequest);
            }
        }

        bool anyFilter = HasValue(query["from"]) || HasValue(query["to"]) || HasValue(query["level"]) || HasValue(query["q"]) ||
                         HasValue(query["qnot"]) || regexOn || ci || HasValue(query["levels"]); // sort/limit/cursor are paging, not filters.
        f = new Filters(fromUtc, toUtc, hasFloor, floor, levels, contains, exclude, regexOn, !ci, pattern, anyFilter);
        return null;
    }

    /// <summary>Level predicate: explicit set membership wins over the legacy floor; neither → everything passes.</summary>
    private static bool LevelOk(LogLevel level, Filters f) =>
        f.Levels is not null ? f.Levels.Contains(level) : (!f.HasFloor || level >= f.FloorLevel);

    /// <summary>Text predicate mirroring the reader's paged contract: `qnot` must NOT match, then (regex mode) the compiled message-only
    /// pattern must match, else `q` matches as a substring under the ordinal/case-insensitive comparison chosen by ci.</summary>
    private static bool TextOk(Filters f, string message)
    {
        var comparison = f.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!string.IsNullOrEmpty(f.Exclude) && message.Contains(f.Exclude, comparison))
        {
            return false;
        }

        if (f.Pattern is not null)
        {
            return f.Pattern.IsMatch(message);
        }

        return string.IsNullOrEmpty(f.Contains) || message.Contains(f.Contains, comparison);
    }

    private static bool InWindow(DateTime tsUtc, Filters f) =>
        (f.FromUtc is null || tsUtc >= f.FromUtc.Value) && (f.ToUtc is null || tsUtc <= f.ToUtc.Value);

    private static bool TryLevelToken(string token, out LogLevel level)
    {
        switch (token.Trim().ToLowerInvariant())
        {
            case "debug":
                level = LogLevel.Debug;
                return true;
            case "info":
                level = LogLevel.Info;
                return true;
            case "warn":
                level = LogLevel.Warn;
                return true;
            case "error":
                level = LogLevel.Error;
                return true;
            default:
                level = default;
                return false; // empty segments and anything else are invalid tokens → 400.
        }
    }

    /// <summary>Shape check mirroring the reader's cursor codec (which itself answers an undecodable cursor with an empty page): base64 of
    /// `<yyyyMMdd>:<-1|offset>` with a real calendar date — garbage never reaches file IO.</summary>
    private static bool IsValidCursor(string cursor)
    {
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
            || !long.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var offset))
        {
            return false; // wrong shape / bogus date / non-numeric offset.
        }

        return offset == -1 || offset >= 0; // only -1 is legal for negative offsets.
    }

    private static bool HasValue(Microsoft.Extensions.Primitives.StringValues v) => !Microsoft.Extensions.Primitives.StringValues.IsNullOrEmpty(v);

    // Flag params: presence means on (`re=1`, `ci=1`); an explicit `0` keeps them off without dropping the param from copied URLs.
    private static bool FlagOn(Microsoft.Extensions.Primitives.StringValues v) => HasValue(v) && v.ToString() != "0";

    private static string? NullIfEmpty(string s) => string.IsNullOrEmpty(s) ? null : s;

    // The download route's error path: same `{ error }` JSON + status as ApiResults.Err, over a handler that otherwise streams bytes.
    private static Task WriteErrAsync(HttpContext ctx, string message, int status)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new { error = message }, ApiResults.Json);
    }

    // Accepts the canonical `...Z` form and any ISO-8601 instant a browser pastes; naive values are taken as UTC (same contract as the server endpoint).
    private static DateTime? ParseIsoUtc(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dto)
            ? dto.UtcDateTime
            : null;

    /// <summary>Validated filter set shared by GET /api/logs and GET /api/logs/download: inclusive UTC window, floor (`HasFloor`/`FloorLevel`)
    /// vs explicit `Levels` set (set wins), text predicates under one compiled pattern or ordinal/case-insensitive substrings, and whether any
    /// actual filter param was present at all (drives legacy-{lines} vs filtered-query mode).</summary>
    private sealed record Filters(
        DateTime? FromUtc,
        DateTime? ToUtc,
        bool HasFloor,
        LogLevel FloorLevel,
        IReadOnlySet<LogLevel>? Levels,
        string Contains,
        string Exclude,
        bool RegexOn,
        bool CaseSensitive,
        Regex? Pattern,
        bool AnyFilter);
}
