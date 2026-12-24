using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Core.Logging;
using IdNet.Server.Logging;

namespace IdNet.Server.Web;

/// <summary>The server log query area (plan file-logging-incident-analysis task 04, extended by log-search-console phase 2 and the SQLite
/// cutover of plan sqlite-storage-and-server-dashboard task 05): GET /api/logs exposes <see cref="ServerLog.Store"/>'s persisted rows plus
/// <see cref="ServerLog"/>'s live ring to the admin UI. Wire shape: every success
/// answers `{ entries: [{ tsUtc, level, message }], truncated[, nextCursor] }` — `tsUtc` is the canonical file timestamp form
/// (`2026-10-19T12:33:05.123Z`, byte-for-byte what a rendered day-file line carries), `level` is the lowercase token (debug|info|warn|error, same
/// strings as the client's /api/logs), `truncated` says entries beyond the returned window exist (or may) and `nextCursor` appears ONLY on
/// paged sort=newest answers. Legacy contract unchanged: no params → newest ~500 lines (today's stored tail merged with the live ring); any of
/// from/to/level/q (or the new filter params) switches to a filtered query over ALL stored entries via <see cref="ILogStore.Query"/> capped at 5000.
/// Additive params: `qnot` excludes matching messages, `re=1` makes `q` a .NET regex over the message only, `ci=1` case-insensitizes q/qnot
/// substring compares, `levels=info,warn,error` an explicit set that takes precedence over the legacy floor `level`, `sort=newest|oldest`
/// (default oldest — every pre-existing response keeps its exact behavior), `limit` clamped to [1, 5000], and `cursor` (opaque base64
/// `<yyyyMMdd>:<offset>` from a previous answer, valid only with sort=newest). GET /api/logs/download streams chronologically-rendered
/// matches as a text/plain attachment (same filters minus paging; ~64 MiB cap then a final `[truncated at 64 MiB]` line). The store is only
/// ever ServerLog.Store (null before Initialize → ring-only, no storage IO) and every param is parsed or shape-validated into typed query
/// values before any read runs, so nothing a request carries can steer storage access anywhere. Auth exactly
/// like every other /api route; the full contract lives in knowledge-base/server/web-api-contract.md.
/// Log management (plan sqlite-storage-and-server-dashboard task 06): GET/PUT /api/logs/level reads/applies the live level through
/// <see cref="ServerLog.MinimumLevel"/>, reporting its source (`flag` &gt; `env` &gt; `settings` &gt; `default`; a successful PUT makes it
/// `settings`) and persisting via WebOptions.Settings. POST /api/logs/clean prunes rows older than 7 days through
/// <see cref="ILogStore.Prune"/> and answers {olderThanDays, deleted, oldestUtc, newestUtc} for what WAS deleted (bounds null when nothing
/// matched). GET /api/logs/archive streams the download route's content gzipped as logs-&lt;stamp&gt;.log.gz (application/gzip), same filters,
/// same rendered lines, same ~64 MiB rendered-byte budget + marker inside the archive.</summary>
internal static class LogsEndpoints
{
    private const long DownloadCapBytes = 64L * 1024 * 1024; // rendered-text budget for one download; past it a marker line closes the file.
    private const int CleanOlderThanDays = 7; // POST /api/logs/clean's fixed horizon — same retention the store's own prune-on-open keeps.

    public static void Map(WebApplication app, WebOptions o)
    {
        // GET /api/logs?from=&to=&level=&q=&qnot=&re=&ci=&levels=&sort=&limit=&cursor= — `from`/`to` are inclusive UTC ISO timestamps;
        // `level` is a FLOOR (`warn` matches warn AND error), `levels` an explicit set that wins over the floor when both are present; `q`
        // is an ordinal case-sensitive substring (the core reader's contract) unless `ci=1` relaxes it or `re=1` turns it into a message-only
        // regex; `qnot` excludes under the same comparison. Merged results dedupe on exact (timestamp-ms, level, message) so lines present in
        // both the ring and today's flushed file appear once. Chronological order always — except sort=newest, which answers newest-first with
        // a resumable nextCursor.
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

            bool filtered = f.AnyFilter;

            string sort = "oldest"; // default keeps every pre-existing response byte-identical: forward scan, earliest-first window.
            if (HasValue(query["sort"]))
            {
                sort = query["sort"].ToString().ToLowerInvariant();
                if (sort != "newest" && sort != "oldest")
                {
                    return ApiResults.Err(ctx, "bad 'sort' — expected newest|oldest", StatusCodes.Status400BadRequest);
                }
            }

            int limit = ILogStore.DefaultMaxEntries; // absent → the store's own cap (the same 5000 the file reader had), exactly as before the param existed.
            if (HasValue(query["limit"]))
            {
                if (!int.TryParse(query["limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit < 1)
                {
                    return ApiResults.Err(ctx, $"bad 'limit' — expected an integer between 1 and {ILogStore.DefaultMaxEntries}", StatusCodes.Status400BadRequest);
                }

                limit = Math.Min(limit, ILogStore.DefaultMaxEntries); // over-cap values clamp instead of erroring.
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

            var store = ServerLog.Store; // null before Initialize (early boot / bare test hosts): ring-only answer, no storage IO at all.

            if (sort == "newest")
            {
                return QueryNewest(ctx, f, store, limit, cursor);
            }

            List<LogEntry> merged;
            bool truncated = false; // default-view stays honest when nothing was dropped past the newest window.
            if (filtered)
            {
                // Pass through to the reader only what its own filters express exactly (window, floor-as-minLevel, case-sensitive substring);
                // level sets, regex and ci stay caller-side so one forward pass serves every combination without over-filtering.
                LogLevel? minLevel = f.Levels is null && f.HasFloor ? f.FloorLevel : null;
                string? contains = !f.RegexOn && f.CaseSensitive && !string.IsNullOrEmpty(f.Contains) ? f.Contains : null;
                IReadOnlyList<LogEntry> fileMatches = store is not null
                    ? store.Query(f.FromUtc, f.ToUtc, minLevel, contains: contains, maxEntries: limit)
                    : []; // at most `limit` — the query stops there, so truncation below stays honest.
                truncated = fileMatches.Count >= limit; // scan stopped at the cap: more matches may exist beyond it (exact-cap answers over-report true, never miss a truncation).
                merged = [.. fileMatches.Where(e => LevelOk(e.Level, f) && TextOk(f, e.Message))];
            }
            else
            {
                // Newest ~500 view: today's whole stored tail + the ring. maxEntries=int.MaxValue so TakeLast below can pick the NEWEST window — capping at 500 here would bias toward the earliest lines of today.
                IReadOnlyList<LogEntry> fileTail = store is not null
                    ? store.Query(fromUtc: DateTime.UtcNow.Date, maxEntries: int.MaxValue)
                    : [];
                merged = [.. fileTail];
            }

            var seen = new HashSet<(long Ticks, LogLevel Level, string Message)>();
            foreach (var entry in merged)
            {
                seen.Add((entry.TimestampUtc.Ticks, entry.Level, entry.Message)); // the ring pass below must not re-add what already came from a file.
            }

            foreach (var entry in ServerLog.Recent()) // lines logged after the last sink flush — or all of them when no sink is attached. Filtered mode only keeps those inside the window/levels/q: merging unconditionally equals "merge when `to` covers now" plus correct answers for windows ending just before it.
            {
                if ((f.FromUtc is null || entry.TimestampUtc >= f.FromUtc.Value) &&
                    (f.ToUtc is null || entry.TimestampUtc <= f.ToUtc.Value) &&
                    (!filtered || LevelOk(entry.Level, f)) &&
                    (!filtered || TextOk(f, entry.Message)) &&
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

                if (sorted.Count > limit)
                {
                    truncated = true;
                    page = [.. sorted.Take(limit)]; // earliest-first window per the reader's cap convention.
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
                nextCursor = (string?)null, // present only on paged sort=newest answers — WhenWritingNull keeps legacy shapes byte-identical.
            });
        });

        // GET /api/logs/download?from=&to=&level=&q=&qnot=&re=&ci=&levels= — streams every matching rendered line chronologically as a
        // text/plain attachment (sort/limit/cursor are meaningless here and ignored). Same auth and validation as the query route; ring lines
        // merge in deduped exactly like the filtered view. The stream stops at ~64 MiB with a final `[truncated at 64 MiB]` marker line.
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
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"server-logs-{stamp}.log\"";

            await using var writer = new StreamWriter(ctx.Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true);
            writer.NewLine = "\n"; // canonical LF line endings, identical to the day files.
            await WriteRenderedMatchesAsync(f, writer);
            await writer.FlushAsync();
        });

        // GET /api/logs/archive?from=&to=&level=&q=&qnot=&re=&ci=&levels= — the download route's gzip sibling (plan
        // sqlite-storage-and-server-dashboard task 06): same auth, same filters, byte-for-byte the same rendered lines and merge/dedupe/
        // budget discipline, just wrapped in an in-box GZipStream and named logs-<stamp>.log.gz. The ~64 MiB cap counts RENDERED bytes
        // before compression (same marker line inside the archive), so both answers carry the same content for the same query.
        app.MapGet("/api/logs/archive", async (HttpContext ctx) =>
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
            ctx.Response.ContentType = "application/gzip";
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"logs-{stamp}.log.gz\"";

            // Buffered on purpose: GZipStream finalizes with a SYNCHRONOUS trailer write that Kestrel's response stream rejects
            // ("Synchronous operations are disallowed"), so the archive is gzipped into memory first — bounded exactly like /download:
            // WriteRenderedMatchesAsync stops at ~64 MiB of rendered text, and gzip never inflates beyond its input plus framing.
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
            await using (var writer = new StreamWriter(gz, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true))
            {
                writer.NewLine = "\n";
                await WriteRenderedMatchesAsync(f, writer); // sync-safe here: everything lands in ms, streamed out below.
            }

            ctx.Response.ContentLength = ms.Length; // exact size known up front — chunked encoding not needed.
            await ctx.Response.Body.WriteAsync(ms.GetBuffer(), 0, (int)ms.Length);
        });

        // GET /api/logs/level — where the live level stands and WHERE it came from (plan sqlite-storage-and-server-dashboard task 06):
        // `flag` (--log-level) and `env` (IDNET_LOG_LEVEL) are hard overrides for this process, `settings` is settings.json (startup seed
        // or a previous PUT), `default` means nobody configured anything. Auth exactly like every other /api route.
        app.MapGet("/api/logs/level", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            return LevelAnswer(ctx);
        });

        // PUT /api/logs/level {"level":"debug|info|warn|error"} — applies immediately through ServerLog's LoggingLevelSwitch (ring + store
        // sink follow without a restart), persists the canonical token via SettingsStore so the next start WITHOUT flag/env picks it up,
        // and answers the GET shape with source now "settings" — the effective level genuinely comes from there from now on; a startup
        // override only re-asserts itself at the NEXT boot, which is what makes the flag an in-process-only hard override. A bad or missing
        // token → 400 with the established `bad 'level' — expected debug|info|warn|error` wording; nothing changes then. Without a wired
        // SettingsStore (bare test hosts) the switch still moves but persistence is skipped.
        app.MapPut("/api/logs/level", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            string? raw = null;
            try
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("level", out var lv) && lv.ValueKind == JsonValueKind.String)
                {
                    raw = lv.GetString();
                }
            }
            catch (JsonException)
            {
                raw = null; // malformed body reads exactly like a missing level: one 400 wording for every bad request shape.
            }

            if (!IdNetLogging.TryParseLevel(raw, out var level))
            {
                return ApiResults.Err(ctx, "bad 'level' — expected debug|info|warn|error", StatusCodes.Status400BadRequest);
            }

            ServerLog.MinimumLevel = level;   // the LoggingLevelSwitch: ring gate + store sink move on the next line logged.
            if (o.Settings is not null)
            {
                o.Settings.LogLevel = level;  // canonical lowercase token under settings.json's "logLevel" key.
            }

            ServerLog.LevelSource = "settings";
            return LevelAnswer(ctx);
        });

        // POST /api/logs/clean — on-demand retention trigger (plan sqlite-storage-and-server-dashboard task 06): deletes everything strictly
        // older than 7 days through ILogStore.Prune and reports what WAS deleted: count plus the inclusive ts range of the removed rows
        // (null/omitted per the API's WhenWritingNull contract when nothing matched). The range is captured before the delete because after
        // it the evidence is gone. No body; no store attached yet → a zero answer, never an error.
        app.MapPost("/api/logs/clean", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var cutoff = DateTime.UtcNow.AddDays(-CleanOlderThanDays);
            int deleted = 0;
            DateTime? oldest = null, newest = null;
            var store = ServerLog.Store;
            if (store is not null)
            {
                foreach (var entry in store.Enumerate(toUtc: cutoff)) // lazy forward pass over exactly the doomed window (`<` below drops the boundary row Prune keeps — Enumerate's window is inclusive, Prune's cut strict)
                {
                    if (entry.TimestampUtc >= cutoff)
                    {
                        continue;
                    }

                    oldest ??= entry.TimestampUtc; // forward order: first hit is the oldest, last one the newest of the deleted set.
                    newest = entry.TimestampUtc;
                }

                deleted = store.Prune(cutoff);
            }

            return ApiResults.Ok(ctx, new
            {
                olderThanDays = CleanOlderThanDays,
                deleted,
                oldestUtc = oldest is null ? null : IsoUtc(oldest.Value),
                newestUtc = newest is null ? null : IsoUtc(newest.Value),
            });
        });
    }

    /// <summary>The GET/PUT /api/logs/level answer shape: effective lowercase token + source string (<see cref="ServerLog.LevelSource"/>).</summary>
    private static IResult LevelAnswer(HttpContext ctx) => ApiResults.Ok(ctx, new
    {
        level = Token(ServerLog.MinimumLevel),
        source = ServerLog.LevelSource,
    });

    /// <summary>Streams every filter-matching line in canonical render form chronologically — shared by /download and /archive so both carry
    /// byte-identical content for one query: lazy store scan under the caller-side level/text predicates, ascending ring merge deduped on the
    /// exact (ts-ms, level, message) key with file-before-ring tie order, hard stop at ~64 MiB of RENDERED bytes followed by the final
    /// `[truncated at 64 MiB]` marker line.</summary>
    private static async Task WriteRenderedMatchesAsync(Filters f, StreamWriter writer)
    {
        var store = ServerLog.Store;
        IEnumerable<LogEntry> files = store is not null
            ? store.Enumerate(f.FromUtc, f.ToUtc) // lazy forward scan; only its timestamp window pre-filters…
            : [];
        files = files.Where(e => LevelOk(e.Level, f) && TextOk(f, e.Message)); // …levels and text predicates ride on top, still lazily under the byte budget.
        List<LogEntry> ring = [.. ServerLog.Recent()
            .Where(e => InWindow(e.TimestampUtc, f) && LevelOk(e.Level, f) && TextOk(f, e.Message))
            .OrderBy(e => e.TimestampUtc)]; // ascending for the merge; deduped against file lines on the shared key as we go.

        var seen = new HashSet<(long Ticks, LogLevel Level, string Message)>();
        using var fe = files.GetEnumerator();
        bool hasFile = fe.MoveNext();
        int ri = 0;
        long bytes = 0;
        bool capped = false;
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
    }

    /// <summary>sort=newest: one page via <see cref="ILogStore.QueryBackward"/> plus head-side ring merge on a first page whose window
    /// reaches now — unflushed live lines appear above the persisted content exactly once (shared dedupe key), and pages carrying a cursor are
    /// pure-store so nothing shown above can reappear or slip.</summary>
    private static IResult QueryNewest(HttpContext ctx, Filters f, ILogStore? store, int limit, string? cursor)
    {
        IReadOnlySet<LogLevel>? levels = f.Levels ?? (!f.HasFloor ? null : new HashSet<LogLevel>(Enum.GetValues<LogLevel>().Where(l => l >= f.FloorLevel)));
        var pq = new LogPageQuery(f.FromUtc, f.ToUtc, levels, NullIfEmpty(f.Contains), NullIfEmpty(f.Exclude), f.CaseSensitive, f.RegexOn, limit);
        var (fileEntries, nextCursor, workCapped) = store is not null
            ? store.QueryBackward(pq, cursor)
            : ((IReadOnlyList<LogEntry>)[], null, false); // no store yet → ring-only answer below.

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
            foreach (var entry in ServerLog.Recent()) // first page whose window reaches "now": live-not-yet-flushed lines join at the head…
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
            entries = page.Select(e => new { tsUtc = IsoUtc(e.TimestampUtc), level = Token(e.Level), message = e.Message }).ToArray(),
            truncated,
            nextCursor, // null when no older content exists — omitted from the JSON by WhenWritingNull.
        });
    }

    /// <summary>Parses + validates every shared filter param of both routes (query and download) BEFORE any storage read runs: bad
    /// dates/level tokens/regex produce the established `bad '<param>' — …` 400 wording; `qnot`, `re=1`, `ci=1` extend the text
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
            catch (NotSupportedException) // #436: a valid .NET pattern the linear-time engine refuses (backreferences, lookarounds, atomic groups, conditionals, oversized automata) — a distinct 400 so a typo reads differently from an unsupported feature.
            {
                f = null!;
                return ("bad 'q' — unsupported regular expression (log search runs a linear-time engine: no backreferences, lookarounds, atomic groups or conditionals, and no very large repetitions)", StatusCodes.Status400BadRequest);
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
    /// `<yyyyMMdd>:<-1|offset>` with a real calendar date — garbage never reaches a storage read.</summary>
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

    // Accepts the canonical `...Z` form and any ISO-8601 instant a browser pastes; naive values are taken as UTC (same contract as the client endpoint).
    private static DateTime? ParseIsoUtc(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dto)
            ? dto.UtcDateTime
            : null;

    // The canonical UTC ISO timestamp on the log wire shapes — byte-for-byte LogEntry's rendered file timestamps.
    private static string IsoUtc(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    // Lowercase level tokens, identical to the day files and the client /api/logs enum-as-camelCase strings — stable regardless of JSON converter choices on this side.
    private static string Token(LogLevel level) => level switch
    {
        LogLevel.Debug => "debug",
        LogLevel.Info => "info",
        LogLevel.Warn => "warn",
        LogLevel.Error => "error",
        _ => level.ToString().ToLowerInvariant(), // a future enum value must never crash the endpoint — pass it through lowercased.
    };

    /// <summary>Validated filter set shared by GET /api/logs and GET /api/logs/download: inclusive UTC window, floor (`HasFloor`/`FloorLevel`)
    /// vs explicit `Levels` set (set wins), text predicates under one compiled pattern or ordinal/case-insensitive substrings, and whether any
    /// actual filter param was present at all (drives default-view vs filtered-query mode).</summary>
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
