using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdNet.Core.Logging;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral observability area (plan android-web-ui-parity task 03): traffic/drop statistics (persisted by the StatsStore)
/// + the log tail (plan file-logging-incident-analysis, extended by log-search-console phase 2 exactly like the server's LogsEndpoints),
/// moved verbatim out of <c>StatsLogEndpoints</c>' lambdas. GET /api/logs
/// without any filter param still answers today's legacy payload byte-for-byte ({ lines } = AppLog.Snapshot()). With any of
/// from/to (UTC ISO), level or q present it instead answers { entries: [...] } — persisted-store rows merged chronologically with the live
/// ring buffer, deduped on exact timestamp+level+message; that shape stays key-for-key unchanged when none of the new params is used.
/// Additive params: `qnot` excludes matching messages, `re=1` makes `q` a .NET regex over the message only, `ci=1` case-insensitizes
/// q/qnot substring compares, `levels=info,warn,error` an explicit set that takes precedence over the legacy floor `level`,
/// `sort=newest|oldest` (default oldest — every pre-existing response keeps its exact behavior), `limit` clamped to [1, 5000], and
/// `cursor` (opaque base64 `<yyyyMMdd>:<offset>` from a previous answer, valid only with sort=newest); paged newest-first answers carry
/// `truncated` plus an optional `nextCursor` (omitted while null by ApiResults' WhenWritingNull convention). GET /api/logs/download
/// streams chronologically-rendered matches as a text/plain attachment named idnet-client-&lt;utcstamp&gt;.log (~64 MiB cap then a final
/// `[truncated at 64 MiB]` line) — carried here as <see cref="ApiResponse.Stream"/> so both hosts pipe the same provider onto their own
/// sinks. The persisted part is always queried through <see cref="AppLog.Store"/> (plan sqlite-storage-and-server-dashboard task 12:
/// the SQLite store replaced the day-file reader here; the cursor codec stayed wire-identical) — dates/enums/cursors are parsed or
/// shape-validated before any storage access, so query params cannot steer anything anywhere. No attached store (the Android buffer-only
/// posture, or a desktop run whose store failed to open) yields empty persisted parts and ring-only answers. Auth exactly like every other /api route.
/// Log management (plan sqlite-storage-and-server-dashboard task 13, mirroring the server's task-06 routes key-for-key): GET/PUT
/// /api/logs/level reads/applies the live level through <see cref="AppLog.MinimumLevel"/>, reporting its source (`flag` &gt; `env` &gt;
/// `settings` &gt; `default`; a successful PUT makes it `settings`) and persisting via <c>DesktopApp.Settings</c>. POST /api/logs/clean
/// prunes rows older than 7 days through <see cref="ILogStore.Prune"/> and answers {olderThanDays, deleted, oldestUtc, newestUtc} for what
/// WAS deleted (bounds null when nothing matched; zero answer with no store). GET /api/logs/archive streams the download route's content
/// gzipped as logs-&lt;stamp&gt;.log.gz (application/gzip), same filters, same rendered lines, same ~64 MiB rendered-byte budget + marker
/// inside the archive.</summary>
internal static class StatsLogApi
{
    private const long DownloadCapBytes = 64L * 1024 * 1024; // rendered-text budget for one download; past it a marker line closes the file.
    private const int CleanOlderThanDays = 7; // POST /api/logs/clean's fixed horizon — same retention the store's own prune-on-open keeps.

    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        // ---- statistics (traffic, speed, drops — persisted by the StatsStore) ---------------
        new("GET", "/api/stats", (_, app) => Task.FromResult(ApiResponse.Ok(app.Stats.Snapshot()))),

        // POST /api/stats/clear — resets the journal (cumulative + drop/session history, memory AND disk); a live session keeps counting from its own start.
        new("POST", "/api/stats/clear", (_, app) =>
        {
            app.Stats.Clear();
            return Task.FromResult(ApiResponse.Ok(new { ok = true }));
        }),

        // GET /api/logs?from=&to=&level=&q=&qnot=&re=&ci=&levels=&sort=&limit=&cursor= — `from`/`to` are inclusive UTC ISO timestamps;
        // `level` is a FLOOR (`warn` matches warn AND error), `levels` an explicit set that wins over the floor when both are present; `q`
        // is an ordinal case-sensitive substring (the core reader's contract) unless `ci=1` relaxes it or `re=1` turns it into a message-only
        // regex; `qnot` excludes under the same comparison. Merged results dedupe on exact (timestamp-ms, level, message) so lines present in
        // both the ring and today's flushed file appear once. Chronological order always — except sort=newest, which answers newest-first with
        // a resumable nextCursor. Without any filter param the legacy `{ lines }` snapshot answers unchanged.
        new("GET", "/api/logs", (req, _) =>
        {
            if (ParseFilters(req, out var f) is (string filterErr, int filterStatus))
            {
                return Task.FromResult(ApiResponse.Err(filterErr, filterStatus));
            }

            string sort = "oldest"; // default keeps every pre-existing response byte-identical: forward scan, earliest-first window.
            if (req.QueryValue("sort") is { } sortParam)
            {
                sort = sortParam.ToLowerInvariant();
                if (sort != "newest" && sort != "oldest")
                {
                    return Task.FromResult(ApiResponse.Err("bad 'sort' — expected newest|oldest", ApiStatus.BadRequest));
                }
            }

            int limit = ILogStore.DefaultMaxEntries; // absent → the store's own cap, exactly as before the param existed.
            if (req.QueryValue("limit") is { } limitParam)
            {
                if (!int.TryParse(limitParam, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit < 1)
                {
                    return Task.FromResult(ApiResponse.Err($"bad 'limit' — expected an integer between 1 and {ILogStore.DefaultMaxEntries}", ApiStatus.BadRequest));
                }

                limit = Math.Min(limit, ILogStore.DefaultMaxEntries); // over-cap values clamp instead of erroring.
            }

            var cursor = req.QueryValue("cursor");
            if (cursor is not null)
            {
                if (sort != "newest")
                {
                    return Task.FromResult(ApiResponse.Err("bad 'cursor' — only valid with sort=newest", ApiStatus.BadRequest));
                }

                if (!IsValidCursor(cursor))
                {
                    return Task.FromResult(ApiResponse.Err("bad 'cursor' — expected an opaque token from a previous response", ApiStatus.BadRequest));
                }
            }

            bool pagedNewest = sort == "newest";
            if (!f.AnyFilter && !pagedNewest)
            {
                return Task.FromResult(ApiResponse.Ok(new { lines = AppLog.Snapshot() })); // byte-for-byte legacy payload: the gate switches modes on filter params only, exactly as before the new ones existed.
            }

            if (pagedNewest)
            {
                return Task.FromResult(QueryNewest(f, limit, cursor));
            }

            return Task.FromResult(ApiResponse.Ok(new { entries = QueryMerged(f, limit) }));
        }),

        // GET /api/logs/download?from=&to=&level=&q=&qnot=&re=&ci=&levels= — streams every matching rendered line chronologically as a
        // text/plain attachment named idnet-client-<utcstamp>.log (sort/limit/cursor are meaningless here and ignored). Same auth and
        // validation as the query route; ring lines merge in deduped exactly like the filtered view. The stream stops at ~64 MiB with a
        // final `[truncated at 64 MiB]` marker line. A missing log dir (Android buffer-only) still streams the ring part alone.
        new("GET", "/api/logs/download", (req, _) =>
        {
            if (ParseFilters(req, out var f) is (string filterErr, int filterStatus))
            {
                return Task.FromResult(ErrStream(filterErr, filterStatus));
            }

            var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            return Task.FromResult(ApiResponse.Stream(
                (stream, ct) => WriteDownloadAsync(stream, f, ct),
                "text/plain; charset=utf-8", ApiStatus.Ok,
                $"attachment; filename=\"idnet-client-{stamp}.log\""));
        }),

        // GET /api/logs/archive?from=&to=&level=&q=&qnot=&re=&ci=&levels= — the download route's gzip sibling (plan
        // sqlite-storage-and-server-dashboard task 13): same auth, same filters, byte-for-byte the same rendered lines and merge/dedupe/
        // budget discipline, just wrapped in an in-box GZipStream and named logs-<stamp>.log.gz. The ~64 MiB cap counts RENDERED bytes
        // before compression (same marker line inside the archive), so both answers carry the same content for the same query.
        new("GET", "/api/logs/archive", (req, _) =>
        {
            if (ParseFilters(req, out var f) is (string filterErr, int filterStatus))
            {
                return Task.FromResult(ErrStream(filterErr, filterStatus));
            }

            var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            return Task.FromResult(ApiResponse.Stream(
                (stream, ct) => WriteArchiveAsync(stream, f, ct),
                "application/gzip", ApiStatus.Ok,
                $"attachment; filename=\"logs-{stamp}.log.gz\""));
        }),

        // GET /api/logs/level — where the live level stands and WHERE it came from (plan sqlite-storage-and-server-dashboard task 13):
        // `flag` (--log-level) and `env` (IDNET_LOG_LEVEL) are hard overrides for this process, `settings` is settings.json (startup seed
        // or a previous PUT), `default` means nobody configured anything. Auth exactly like every other /api route.
        new("GET", "/api/logs/level", (_, _) => Task.FromResult(LevelAnswer())),

        // PUT /api/logs/level {"level":"debug|info|warn|error"} — applies immediately through AppLog's LoggingLevelSwitch (ring + store
        // sink follow without a restart), persists the canonical token via DesktopApp.Settings so the next start WITHOUT flag/env picks it
        // up, and answers the GET shape with source now "settings" — the effective level genuinely comes from there from now on; a startup
        // override only re-asserts itself at the NEXT boot, which is what makes the flag an in-process-only hard override. A bad or missing
        // token → 400 with the established `bad 'level' — expected debug|info|warn|error` wording; nothing changes then. Without a wired
        // SettingsStore (bare test hosts, Android) the switch still moves but persistence is skipped. ReadsRawBody rather than ConsumesJson:
        // like the server route this parses JSON out of the raw bytes with ONE unified 400 wording for every bad request shape — no 415
        // content-type guard ahead of it.
        new("PUT", "/api/logs/level", (req, app) =>
        {
            string? raw = null;
            try
            {
                using var doc = JsonDocument.Parse(req.Body ?? "");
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
                return Task.FromResult(ApiResponse.Err("bad 'level' — expected debug|info|warn|error", ApiStatus.BadRequest));
            }

            AppLog.MinimumLevel = level;      // the LoggingLevelSwitch: ring gate + store writer move on the next line logged.
            if (app.Settings is { } settings)
            {
                settings.LogLevel = level;    // canonical lowercase token under settings.json's "logLevel" key.
            }

            AppLog.LevelSource = "settings";
            return Task.FromResult(LevelAnswer());
        }) { ReadsRawBody = true },

        // POST /api/logs/clean — on-demand retention trigger (plan sqlite-storage-and-server-dashboard task 13): deletes everything strictly
        // older than 7 days through ILogStore.Prune and reports what WAS deleted: count plus the inclusive ts range of the removed rows
        // (null/omitted per the API's null-omission contract when nothing matched). The range is captured before the delete because after
        // it the evidence is gone. No body; no store attached (Android posture) → a zero answer over an empty persisted set, never an error.
        new("POST", "/api/logs/clean", (_, _) =>
        {
            var cutoff = DateTime.UtcNow.AddDays(-CleanOlderThanDays);
            int deleted = 0;
            DateTime? oldest = null, newest = null;
            if (AppLog.Store is { } store)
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

            return Task.FromResult(ApiResponse.Ok(new
            {
                olderThanDays = CleanOlderThanDays,
                deleted,
                oldestUtc = oldest is null ? null : Wire.IsoUtc(oldest.Value),
                newestUtc = newest is null ? null : Wire.IsoUtc(newest.Value),
            }));
        }),
    ];

    /// <summary>The download body: a StreamWriter over the host sink with canonical LF endings feeding the shared rendered-matches merge —
    /// byte-identical to what this method wrote before the archive route factored the loop out (<see cref="WriteRenderedMatchesAsync"/>).</summary>
    private static async Task WriteDownloadAsync(Stream stream, Filters f, CancellationToken ct)
    {
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true);
        writer.NewLine = "\n"; // canonical LF line endings, identical to the day files.
        await WriteRenderedMatchesAsync(writer, f, ct);
        await writer.FlushAsync(ct);
    }

    /// <summary>Streams every filter-matching line in canonical render form chronologically — shared by /download and /archive so both carry
    /// byte-identical content for one query (plan sqlite-storage-and-server-dashboard task 13, mirroring the server's shared writer): lazy
    /// store scan under the caller-side level/text predicates, ascending ring merge deduped on the exact (ts-ms, level, message) key with
    /// file-before-ring tie order, hard stop at ~64 MiB of RENDERED bytes followed by the final `[truncated at 64 MiB]` marker line.</summary>
    private static async Task WriteRenderedMatchesAsync(StreamWriter writer, Filters f, CancellationToken ct)
    {
        IEnumerable<LogEntry> files = AppLog.Store?.Enumerate(f.FromUtc, f.ToUtc) ?? []; // lazy forward scan; only its timestamp window pre-filters… no store attached → empty persisted part, ring-only stream.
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

            await writer.WriteLineAsync(line.AsMemory(), ct);
            bytes += lineBytes;
        }

        if (capped)
        {
            await writer.WriteLineAsync("[truncated at 64 MiB]".AsMemory(), ct);
        }
    }

    /// <summary>The archive body: exactly what /download renders, gzipped (plan sqlite-storage-and-server-dashboard task 13). Buffered in
    /// memory first for the lesson task 06 learned on the server: GZipStream finalizes with a SYNCHRONOUS trailer write that Kestrel's
    /// response stream rejects ("Synchronous operations are disallowed") — and this client adapter pipes StreamBody onto that very stream.
    /// Bounded exactly like /download: WriteRenderedMatchesAsync stops at ~64 MiB of rendered text before compression, so the gzip output
    /// can never inflate beyond its input plus framing. Android's PipeOutputStream sink tolerates either shape.</summary>
    private static async Task WriteArchiveAsync(Stream stream, Filters f, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
        await using (var writer = new StreamWriter(gz, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true))
        {
            writer.NewLine = "\n";
            await WriteRenderedMatchesAsync(writer, f, ct); // sync-safe here: everything lands in ms, streamed out below.
            await writer.FlushAsync(ct);
        }

        await stream.WriteAsync(ms.GetBuffer(), 0, (int)ms.Length, ct);
    }

    /// <summary>The GET/PUT /api/logs/level answer shape: effective lowercase token + source string (<see cref="AppLog.LevelSource"/>).</summary>
    private static ApiResponse LevelAnswer() => ApiResponse.Ok(new
    {
        level = Token(AppLog.MinimumLevel),
        source = AppLog.LevelSource,
    });

    // Lowercase level tokens, identical to the day files and the server's /api/logs/level — stable regardless of JSON converter choices.
    private static string Token(LogLevel level) => level switch
    {
        LogLevel.Debug => "debug",
        LogLevel.Info => "info",
        LogLevel.Warn => "warn",
        LogLevel.Error => "error",
        _ => level.ToString().ToLowerInvariant(), // a future enum value must never crash the endpoint — pass it through lowercased.
    };

    /// <summary>The filtered /api/logs view: persisted-store rows first, then live ring-buffer entries that have not
    /// reached the store yet — merged chronologically and deduped on exact (timestamp-ms, level, message), so lines present in both the
    /// buffer and the store appear once. Capped at `limit` entries like <see cref="ILogStore.Query"/>.</summary>
    private static IReadOnlyList<object> QueryMerged(Filters f, int limit)
    {
        // Pass through to the store only what its own filters express exactly (window, floor-as-minLevel, case-sensitive substring);
        // level sets, regex and ci stay caller-side so one forward pass serves every combination without over-filtering.
        LogLevel? minLevel = f.Levels is null && f.HasFloor ? f.FloorLevel : null;
        string? contains = !f.RegexOn && f.CaseSensitive && !string.IsNullOrEmpty(f.Contains) ? f.Contains : null;

        var seen = new HashSet<(long Ticks, LogLevel Level, string Message)>();
        var merged = new List<LogEntry>();
        IReadOnlyList<LogEntry> persisted = AppLog.Store is { } store // no store attached → empty persisted part (the Android posture).
            ? store.Query(f.FromUtc, f.ToUtc, minLevel: minLevel, contains: contains, maxEntries: limit)
            : [];
        foreach (var entry in persisted)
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
            .Select(e => (object)new { tsUtc = Wire.IsoUtc(e.TimestampUtc), level = e.Level, message = e.Message })];
    }

    /// <summary>sort=newest: one page via <see cref="ILogStore.QueryBackward"/> plus head-side ring merge on a first page whose window
    /// reaches now — unflushed live lines appear above the persisted content exactly once (shared dedupe key), and pages carrying a
    /// cursor are pure-store so nothing shown above can reappear or slip. No attached store (Android buffer-only) answers from the ring alone.</summary>
    private static ApiResponse QueryNewest(Filters f, int limit, string? cursor)
    {
        IReadOnlySet<LogLevel>? levels = f.Levels ?? (!f.HasFloor ? null : new HashSet<LogLevel>(Enum.GetValues<LogLevel>().Where(l => l >= f.FloorLevel)));
        var pq = new LogPageQuery(f.FromUtc, f.ToUtc, levels, NullIfEmpty(f.Contains), NullIfEmpty(f.Exclude), f.CaseSensitive, f.RegexOn, limit);
        IReadOnlyList<LogEntry> fileEntries;
        string? nextCursor;
        bool workCapped;
        if (AppLog.Store is { } store)
        {
            (fileEntries, nextCursor, workCapped) = store.QueryBackward(pq, cursor); // wire-compatible cursor codec + scan caps.
        }
        else
        {
            (fileEntries, nextCursor, workCapped) = (Array.Empty<LogEntry>(), null, false); // no store → empty persisted part, documented posture.
        }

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

        return ApiResponse.Ok(new
        {
            entries = page.Select(e => new { tsUtc = Wire.IsoUtc(e.TimestampUtc), level = e.Level, message = e.Message }).ToArray(),
            truncated,
            nextCursor, // null when no older content exists — omitted from the JSON by ApiResults' WhenWritingNull convention.
        });
    }

    /// <summary>Parses + validates every shared filter param of both routes (query and download) BEFORE any file IO beyond day-file-name
    /// selection: bad dates/level tokens/regex produce the established `bad '<param>' — …` 400 wording; `qnot`, `re=1`, `ci=1` extend the text
    /// predicate; `levels=a,b` is an explicit set that takes precedence over the legacy floor `level` (the floor still has to parse).</summary>
    private static (string Error, int Status)? ParseFilters(ApiRequest req, out Filters f)
    {
        DateTime? fromUtc = null;
        if (req.QueryValue("from") is { } from)
        {
            fromUtc = ParseIsoUtc(from);
            if (fromUtc is null)
            {
                f = null!;
                return ("bad 'from' — expected a UTC ISO timestamp like 2026-10-19T12:33:05.123Z", ApiStatus.BadRequest);
            }
        }

        DateTime? toUtc = null;
        if (req.QueryValue("to") is { } to)
        {
            toUtc = ParseIsoUtc(to);
            if (toUtc is null)
            {
                f = null!;
                return ("bad 'to' — expected a UTC ISO timestamp like 2026-10-19T12:33:05.123Z", ApiStatus.BadRequest);
            }
        }

        bool hasFloor = false;
        LogLevel floor = default; // only read when hasFloor is set above — the compiler needs it definite.
        if (req.QueryValue("level") is { } levelParam)
        {
            var token = levelParam; // debug|info|warn|error, case-insensitive — the same tokens the day files carry.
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
                return ("bad 'level' — expected debug|info|warn|error", ApiStatus.BadRequest);
            }

            hasFloor = true;
        }

        IReadOnlySet<LogLevel>? levels = null;
        if (req.QueryValue("levels") is { } levelsParam)
        {
            var set = new HashSet<LogLevel>();
            foreach (var raw in levelsParam.Split(','))
            {
                if (!TryLevelToken(raw, out var lv))
                {
                    f = null!;
                    return ("bad 'levels' — expected comma-separated debug|info|warn|error", ApiStatus.BadRequest);
                }

                set.Add(lv);
            }

            if (set.Count == 0)
            {
                f = null!;
                return ("bad 'levels' — expected comma-separated debug|info|warn|error", ApiStatus.BadRequest);
            }

            levels = set; // takes precedence over the floor when both are present.
        }

        string contains = req.QueryValue("q") ?? ""; // missing param reads as "" — treated as "no text filter" below.
        string exclude = req.QueryValue("qnot") ?? ""; // same: "" means no exclusion predicate at all.
        bool regexOn = FlagOn(req.QueryValue("re"));
        bool ci = FlagOn(req.QueryValue("ci"));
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
                return ("bad 'q' — invalid regular expression", ApiStatus.BadRequest);
            }
            catch (NotSupportedException) // #436: a valid .NET pattern the linear-time engine refuses (backreferences, lookarounds, atomic groups, conditionals, oversized automata) — same text as the server so both hosts answer identically.
            {
                f = null!;
                return ("bad 'q' — unsupported regular expression (log search runs a linear-time engine: no backreferences, lookarounds, atomic groups or conditionals, and no very large repetitions)", ApiStatus.BadRequest);
            }
        }

        bool anyFilter = req.QueryValue("from") is not null || req.QueryValue("to") is not null || req.QueryValue("level") is not null || req.QueryValue("q") is not null ||
                         req.QueryValue("qnot") is not null || regexOn || ci || req.QueryValue("levels") is not null; // sort/limit/cursor are paging, not filters.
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

    // Flag params: presence means on (`re=1`, `ci=1`); an explicit `0` keeps them off without dropping the param from copied URLs.
    private static bool FlagOn(string? v) => v is not null && v != "0";

    private static string? NullIfEmpty(string s) => string.IsNullOrEmpty(s) ? null : s;

    /// <summary>The download route's error path: same `{ error }` JSON + status as ApiResults.Err over a handler that otherwise streams bytes —
    /// but serialized like the pre-migration <c>ctx.Response.WriteAsJsonAsync</c> did (the framework Default encoder escapes `'` and non-ASCII,
    /// unlike the registry's relaxed pass-through), so even these bodies stay byte-for-byte identical.</summary>
    private static ApiResponse ErrStream(string message, int status) => ApiResponse.Stream(
        (stream, ct) => JsonSerializer.SerializeAsync(stream, new { error = message }, StreamErrJson, ct),
        "application/json; charset=utf-8", status);

    private static readonly JsonSerializerOptions StreamErrJson = new() { Encoder = JavaScriptEncoder.Default };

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
