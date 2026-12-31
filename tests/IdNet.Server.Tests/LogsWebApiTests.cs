using System.Globalization;
using System.Net;
using IdNet.Core.Coordination;
using IdNet.Core.Logging;
using IdNet.Server.Logging;
using IdNet.Server.Web;
using IdNet.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>xunit runs test classes in parallel by default — this collection serializes every class that mutates the process-wide
/// <see cref="ServerLog"/> static (its ring, sink and log directory), so LogsWebApiTests cannot race ServerLogTests.</summary>
[CollectionDefinition("server-log")]
public sealed class ServerLogCollection;

/// <summary>The GET /api/logs surface (plan file-logging-incident-analysis task 04) over real HTTP against a temp data dir, following the
/// BackupWebApiTests harness: auth (missing/wrong bearer and query token), the no-param newest-window view merging the live ring with
/// today's day-file tail — deduped on exact ms timestamp + level + message, proven by logging through ServerLog AND waiting for the sink
/// flush so that line exists in BOTH sources at query time; inclusive from/to windows spanning two day files; the level floor (warn matches
/// warn and error); ordinal case-sensitive q; 400s with clear error text for malformed params including traversal-shaped garbage — dates and
/// enums are never paths and `q` is only ever an in-memory substring, so no param can steer storage access anywhere (reads go through
/// ServerLog.Store with fully typed query values); truncated flagging past the newest-500 window; and the ring-only
/// answer before Initialize. Shares [Collection("server-log")] with ServerLogTests for the shared static.</summary>
[Collection("server-log")] // process-wide ServerLog state (ring/sink/dir) — serialized against every other class touching it
public class LogsWebApiTests : IAsyncLifetime
{
    private const string Token = "logs-web-test-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private string _dataDir = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public LogsWebApiTests()
    {
        ServerLog.ResetForTests(); // clean ring/sink/dir even if a previous test died mid-swap.
        ServerLog.MinimumLevel = LogLevel.Debug; // spec #236 moved the default floor to warn — these fixtures log at Info.
    }

    public ValueTask InitializeAsync()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-logsweb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_dataDir, "networks.json"), """{"networks":[]}"""); // same boot fixture shape as BackupWebApiTests.
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        ServerLog.ResetForTests(); // never leave an attached sink or buffered lines behind for other suites.
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private HttpRequestMessage Req(HttpMethod m, string path) =>
        new(m, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        };

    private async Task<System.Text.Json.JsonDocument> GetAsync(string path)
    {
        using var res = await _http.SendAsync(Req(HttpMethod.Get, path));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync());
    }

    // ---- persisted-entry seeding (task 05: canonical lines parsed back and inserted through a SqliteLogStore over <dataDir>/idnet.db) ----------

    private static DateTime Ms(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    private static string Iso(DateTime utcMs) =>
        utcMs.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture); // canonical form; also the wire tsUtc format.

    private static string LevelToken(LogLevel level) => level switch
    {
        LogLevel.Debug => "debug",
        LogLevel.Info => "info",
        LogLevel.Warn => "warn",
        _ => "error",
    };

    private static string Line(DateTime utcMs, LogLevel level, string message) => $"[{Iso(utcMs)}] [{LevelToken(level)}] {message}";

    /// <summary>Seeds entries by parsing each canonical line back and inserting it through an own <see cref="SqliteLogStore"/> opened at
    /// `<dataDir>/idnet.db` — the SQLite counterpart of appending raw day-file lines (WAL + per-op pooled connections make every insert
    /// immediately visible to the endpoint's store). Safe for any day regardless of what the live sink writes.</summary>
    private void WriteDayFile(DateTime dayUtc, params string[] lines)
    {
        var seed = _seed ??= new SqliteLogStore(Path.Combine(_dataDir, "idnet.db"));
        foreach (var line in lines)
        {
            Assert.True(LogEntry.TryParse(line, out var entry) && entry is not null, $"seeding helper got a non-canonical line: {line}");
            seed.Write(entry!);
        }
    }

    private SqliteLogStore? _seed; // lazily opened on first seeding call so tests that never seed never create the DB file.

    /// <summary>Spec #617: rides the shared <see cref="Wait"/> helper — the old magic-ms deadline (and its
    /// sink-flush failure message) becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat.</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    private static string[] Messages(System.Text.Json.JsonDocument doc) =>
        doc.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).ToArray();

    // ---- auth (exactly like every other /api route) -----------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_Without_A_Token_Is_401()
    {
        using var res = await _http.GetAsync("/api/logs");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Wrong_Bearer_And_Wrong_Query_Token_Are_401_Even_With_Filters()
    {
        using (var badBearer = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/logs")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "not-" + Token) },
        }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, badBearer.StatusCode); // no body leak either way — the shape is just 401 like every route.
        }

        using var q = await _http.GetAsync($"/api/logs?token=wrong&level=warn&q=x"); // auth runs before parsing: filters never bypass it.
        Assert.Equal(HttpStatusCode.Unauthorized, q.StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Query_Token_Fallback_Works_Like_The_Sse_Routes()
    {
        using var res = await _http.GetAsync($"/api/logs?token={Token}"); // ApiResults.Authorized's documented EventSource fallback.
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    // ---- default view: live ring + today's file tail ------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task No_Params_Merges_Ring_And_Today_File_Deduping_Lines_Present_In_Both()
    {
        ServerLog.Initialize(_dataDir);
        var mark = Guid.NewGuid().ToString("N")[..8];

        // #671: the file-only line is stamped inside the day the endpoint's default view windows from — its
        // `DateTime.UtcNow.Date` read at request time — from that day's first second forward (the discipline
        // Default_View_Serves_The_Newest_Window_And_Flags_Truncation already uses): a `now - 30 s` stamp fell on
        // the previous UTC day for any run inside a day's first 30 s, and the view then legitimately excluded
        // the row. A midnight straddle between seed and view moves that window the same way — so the sequence
        // re-runs against the new day instead of asserting against a stale one. The dup line is logged exactly
        // once: the ring keeps it across a retry, and the view's ring merge carries no window filter, so it
        // still appears exactly once after the day moves.
        bool dupCommitted = false;
        while (true)
        {
            var today = DateTime.UtcNow.Date;
            WriteDayFile(today, Line(Ms(today.AddSeconds(1)), LogLevel.Info, $"fileonly-{mark}")); // seeded before any live logging so nothing else touches today...
            if (!dupCommitted)
            {
                ServerLog.Info($"dup-{mark}"); // ...and one that lands in BOTH sources: the ring immediately, the store once the async writer flushes it.
                await WaitUntilAsync(() => ServerLog.Store!.Query(contains: $"dup-{mark}", maxEntries: 1).Count > 0); // poll through a fresh read until the async sink's insert is committed.
                dupCommitted = true;
            }

            using var doc = await GetAsync("/api/logs");
            var messages = Messages(doc);
            if (!messages.Contains($"fileonly-{mark}"))
            {
                // The seeded day left the view's window: only a midnight straddle explains it — a missing row with
                // the day still held would be a real regression, so fail there instead of spinning. Re-seed for the
                // new day and re-query; the day moves at most once per pass and the test's timeout bounds any pass.
                Assert.True(DateTime.UtcNow.Date > today, $"fileonly-{mark} missing from the default view without a midnight straddle since the {today:yyyy-MM-dd} seed");
                continue;
            }

            Assert.False(doc.RootElement.GetProperty("truncated").GetBoolean()); // far below the newest-window cap.
            Assert.Contains($"fileonly-{mark}", messages); // file source feeds the default view...
            Assert.Equal(1, messages.Count(m => m == $"dup-{mark}")); // ...and ring+file copies of one line collapse to a single entry (exact ts+level+message key).

            // Wire shape pinned for tasks 06/07: canonical ms-UTC timestamp string + lowercase level token.
            var dup = doc.RootElement.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("message").GetString() == $"dup-{mark}");
            Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", dup.GetProperty("tsUtc").GetString());
            Assert.Equal("info", dup.GetProperty("level").GetString());
            break;
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Default_View_Serves_The_Newest_Window_And_Flags_Truncation()
    {
        ServerLog.Initialize(_dataDir); // store attached (so Store is set) but never written — the seeded rows below own today.

        using (var empty = await GetAsync("/api/logs"))
        {
            Assert.Empty(empty.RootElement.GetProperty("entries").EnumerateArray()); // fresh state answers cleanly, no logs dir yet.
            Assert.False(empty.RootElement.GetProperty("truncated").GetBoolean());
        }

        var total = ServerLog.MaxEntries + 100; // one over the newest-500 window. Timestamps run forward from today's start so they stay inside "today" whenever this runs (no midnight straddle).
        var lines = new string[total];
        for (var i = 0; i < total; i++)
        {
            lines[i] = Line(DateTime.UtcNow.Date.AddSeconds(i + 1), LogLevel.Info, $"line-{i:D4}"); // oldest first on disk.
        }

        WriteDayFile(DateTime.UtcNow.Date, lines);

        using var doc = await GetAsync("/api/logs");
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean()); // older matches existed beyond the returned window...
        var messages = Messages(doc);
        Assert.Equal(ServerLog.MaxEntries, messages.Length); // ...and exactly the newest ones survived: oldest dropped from the top of the chronology.
        Assert.Equal($"line-{total - 1:D4}", messages[^1]);
        Assert.Equal("line-0100", messages[0]);

        using var full = await GetAsync("/api/logs?level=info"); // filtered mode reads ALL matches up to its own (much larger) cap: nothing truncated.
        Assert.False(full.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(total, Messages(full).Length);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Before_Initialize_Answers_Ring_Only_Without_Touching_A_Directory()
    {
        // No ServerLog.Initialize in this test: Store is null — the endpoint must still answer from the (empty) ring, never touch storage.
        using var plain = await GetAsync("/api/logs");
        Assert.Empty(plain.RootElement.GetProperty("entries").EnumerateArray());
        Assert.False(plain.RootElement.GetProperty("truncated").GetBoolean());

        ServerLog.Warn("ring-only-warn"); // buffered with nowhere to flush — still served live, and filtered from the ring.
        using var filtered = await GetAsync("/api/logs?level=warn&q=ring-only");
        Assert.Equal(["ring-only-warn"], Messages(filtered));

        Assert.False(File.Exists(Path.Combine(_dataDir, "idnet.db"))); // answering from the ring created no DB file at all.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_answer_from_the_ring_when_the_store_failed_to_open()
    {
        // Spec #411: the degraded state ServerLogTests pins — Initialize over a non-SQLite idnet.db no longer throws, it stays
        // ring-only — and the endpoint answers the ring exactly like it does on a ring-only host. Fails on f4a65376, where the
        // setup's Initialize threw "file is not a database" out of the test.
        File.WriteAllText(Path.Combine(_dataDir, "idnet.db"), new string('x', 4096)); // non-zero non-SQLite bytes: the store cannot open.
        ServerLog.Initialize(_dataDir); // degrades to ring-only instead of throwing.

        Assert.Null(ServerLog.Store); // ring-only posture: the endpoint must never touch storage below.

        var mark = Guid.NewGuid().ToString("N")[..8];
        ServerLog.Warn($"ring-only-after-degrade-{mark}"); // a live line the endpoint must serve alongside the degraded Warn.

        using var doc = await GetAsync("/api/logs"); // 200 from the ring alone — no storage IO.
        var messages = Messages(doc);
        Assert.Contains(messages, m => m.Contains("idnet.db", StringComparison.Ordinal) && m.Contains("could not be opened", StringComparison.Ordinal)); // the degradation Warn itself is served…
        Assert.Contains(messages, m => m == $"ring-only-after-degrade-{mark}"); // …together with the following ring entry.

        using var filtered = await GetAsync($"/api/logs?level=warn&q={Uri.EscapeDataString($"ring-only-after-degrade-{mark}")}");
        Assert.Equal([$"ring-only-after-degrade-{mark}"], Messages(filtered)); // filtered mode reads the ring the same way.
    }

    // ---- filters: window / level floor / substring --------------------------------------------------------

    private static DateTime On(DateTime day, int h, int mi = 0, int s = 0, int ms = 0) =>
        new(day.Year, day.Month, day.Day, h, mi, s, ms, DateTimeKind.Utc); // an exact UTC instant on a given (day-file) date.

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task From_To_Are_Inclusive_And_Span_Day_Files()
    {
        ServerLog.Initialize(_dataDir); // store attached; nothing logged live, so only the seeded rows from both days exist.
        var yesterday = DateTime.UtcNow.Date.AddDays(-1);
        var today = DateTime.UtcNow.Date;

        WriteDayFile(yesterday,
            Line(On(yesterday, 11, 59, 59, 999), LogLevel.Info, "a-before"), // one ms below the from-boundary — must fall out.
            Line(On(yesterday, 12), LogLevel.Warn, "b-from-boundary"),       // exactly `from` — inclusive...
            Line(On(yesterday, 18, 30), LogLevel.Info, "c-mid"));            // ...and a cross-day ordering carrier.

        WriteDayFile(today,
            Line(On(today, 8), LogLevel.Error, "e-to-boundary"), // exactly `to` — inclusive.
            Line(On(today, 12), LogLevel.Info, "f-after"));      // above the window entirely (absent from every expected sequence below).

        var from = Iso(On(yesterday, 12));
        var to = Iso(On(today, 8));

        using (var spanned = await GetAsync($"/api/logs?from={from}&to={to}"))
        {
            Assert.Equal(["b-from-boundary", "c-mid", "e-to-boundary"], Messages(spanned)); // both boundaries in, everything outside out, chronological across the two day files.
            Assert.False(spanned.RootElement.GetProperty("truncated").GetBoolean());
        }

        using (var toMinusOneMs = await GetAsync($"/api/logs?from={from}&to={Iso(On(today, 7, 59, 59, 999))}"))
        {
            Assert.Equal(["b-from-boundary", "c-mid"], Messages(toMinusOneMs)); // one ms under `to` drops the boundary entry — proves it was equality that let it in.
        }

        using (var fromPlusOneMs = await GetAsync($"/api/logs?from={Iso(On(yesterday, 12, 0, 0, 1))}&to={to}"))
        {
            Assert.Equal(["c-mid", "e-to-boundary"], Messages(fromPlusOneMs)); // and one ms over `from` drops its boundary entry.
        }

        using (var inverted = await GetAsync($"/api/logs?from={to}&to={from}"))
        {
            Assert.Empty(inverted.RootElement.GetProperty("entries").EnumerateArray()); // from > to matches nothing, 200 not an error — the reader's documented contract.
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Level_Is_A_Floor()
    {
        ServerLog.Initialize(_dataDir);
        var yesterday = DateTime.UtcNow.Date.AddDays(-1); // one raw day file, no ring entries: level answers come purely from the files.
        WriteDayFile(yesterday,
            Line(On(yesterday, 10), LogLevel.Info, "l-info"),
            Line(On(yesterday, 11), LogLevel.Warn, "l-warn"),
            Line(On(yesterday, 12), LogLevel.Error, "l-error"));

        Assert.Equal(["l-warn", "l-error"], Messages(await GetAsync("/api/logs?level=warn"))); // floor semantics (the client-side choice): warn matches warn AND error.
        using var upper = await GetAsync("/api/logs?level=WARN"); // tokens are case-insensitive, same as the day files' parser is not — query accepts both shapes.
        Assert.Equal(["l-warn", "l-error"], Messages(upper));

        using var all = await GetAsync("/api/logs?level=info");
        Assert.Equal(["l-info", "l-warn", "l-error"], Messages(all));

        using var onlyErrors = await GetAsync("/api/logs?level=error");
        Assert.Equal(["l-error"], Messages(onlyErrors));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Debug_Level_Flows_Through_Floor_Set_And_400_Text()
    {
        ServerLog.Initialize(_dataDir);
        var yesterday = DateTime.UtcNow.Date.AddDays(-1);
        WriteDayFile(yesterday,
            Line(On(yesterday, 9), LogLevel.Debug, "d-debug"),
            Line(On(yesterday, 10), LogLevel.Info, "d-info"),
            Line(On(yesterday, 11), LogLevel.Warn, "d-warn"),
            Line(On(yesterday, 12), LogLevel.Error, "d-error"));

        using var all = await GetAsync("/api/logs?level=debug"); // debug floor = every level.
        Assert.Equal(["d-debug", "d-info", "d-warn", "d-error"], Messages(all));
        Assert.Equal("debug", all.RootElement.GetProperty("entries")[0].GetProperty("level").GetString()); // wire token is the lowercase name.
        Assert.Equal(["d-info", "d-warn", "d-error"], Messages(await GetAsync("/api/logs?level=info"))); // info floor excludes debug.
        Assert.Equal(["d-debug", "d-error"], Messages(await GetAsync("/api/logs?levels=debug,error"))); // set membership with debug.
        Assert.Equal(["d-error", "d-debug"], Messages(await GetAsync("/api/logs?sort=newest&levels=DEBUG,error"))); // paged reader + case-insensitive.
        Assert.Equal(["d-error", "d-warn", "d-info"], Messages(await GetAsync("/api/logs?sort=newest&level=info"))); // floor expansion excludes debug there too.

        async Task<string> Assert400Async(string path)
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Get, path));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            return System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString()!;
        }

        Assert.Equal("bad 'level' — expected debug|info|warn|error", await Assert400Async("/api/logs?level=trace"));
        Assert.Equal("bad 'levels' — expected comma-separated debug|info|warn|error", await Assert400Async("/api/logs?levels=debug,trace"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Q_Is_An_Ordinal_Case_Sensitive_Substring()
    {
        ServerLog.Initialize(_dataDir);
        var yesterday = DateTime.UtcNow.Date.AddDays(-1);
        WriteDayFile(yesterday,
            Line(On(yesterday, 10), LogLevel.Info, "Alpha beta"),
            Line(On(yesterday, 11), LogLevel.Info, "gamma alpha"),
            Line(On(yesterday, 12), LogLevel.Info, "plain"));

        Assert.Equal(["gamma alpha"], Messages(await GetAsync("/api/logs?q=alpha")));   // case-sensitive: no match against "Alpha".
        Assert.Equal(["Alpha beta"], Messages(await GetAsync("/api/logs?q=Alph")));     // substring anywhere in the message.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Malformed_Params_Are_400s_And_Traversal_Shaped_Garbage_Names_No_File()
    {
        ServerLog.Initialize(_dataDir);
        var yesterday = DateTime.UtcNow.Date.AddDays(-1); // one real day file so a valid query has something to return afterwards.
        WriteDayFile(yesterday, Line(On(yesterday, 10), LogLevel.Info, "healthy-line"));

        async Task<string> Assert400Async(string path)
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Get, path));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            var err = System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();
            Assert.False(string.IsNullOrEmpty(err), "the 400 carries the reason"); // { error } shape like every other endpoint.
            return err!;
        }

        Assert.Contains("bad 'from'", await Assert400Async("/api/logs?from=nonsense"));
        Assert.Contains("bad 'to'", await Assert400Async("/api/logs?to=@not-a-time"));
        Assert.Contains("bad 'level'", await Assert400Async("/api/logs?level=critical"));

        // Traversal-shaped garbage: parsed as a DATE/ENUM (never a path) → 400; `q` is only ever an in-memory substring. Reads come
        // solely from ServerLog.Store with typed parameters — no request value is ever used as a path or raw statement.
        Assert.Contains("bad 'from'", await Assert400Async($"/api/logs?from={Uri.EscapeDataString("../../etc/passwd")}"));
        Assert.Contains("bad 'level'", await Assert400Async($"/api/logs?level={Uri.EscapeDataString("../warn")}"));

        using (var q = await GetAsync($"/api/logs?q={Uri.EscapeDataString("../../../../etc/passwd")}")) // valid filter shape: matches nothing, opens nothing outside.
        {
            Assert.Empty(q.RootElement.GetProperty("entries").EnumerateArray());
        }

        using var after = await GetAsync("/api/logs?level=info"); // server still healthy and serving afterwards — no crash on any of the above.
        Assert.Equal(["healthy-line"], Messages(after));
    }

    // ---- phase 2 (log-search-console): levels set / qnot / ci / re ---------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Levels_Is_A_Set_And_Wins_Over_The_Floor()
    {
        ServerLog.Initialize(_dataDir);
        var yesterday = DateTime.UtcNow.Date.AddDays(-1);
        WriteDayFile(yesterday,
            Line(On(yesterday, 10), LogLevel.Info, "s-info"),
            Line(On(yesterday, 11), LogLevel.Warn, "s-warn"),
            Line(On(yesterday, 12), LogLevel.Error, "s-error"));

        Assert.Equal(["s-warn"], Messages(await GetAsync("/api/logs?levels=warn"))); // SET semantics — unlike the floor, warn excludes error.
        Assert.Equal(["s-info", "s-error"], Messages(await GetAsync("/api/logs?levels=info,error"))); // multi-token membership, chronological.
        Assert.Equal(["s-warn", "s-error"], Messages(await GetAsync("/api/logs?levels=WARN,Error"))); // tokens case-insensitive like `level`.

        using var precedence = await GetAsync("/api/logs?level=error&levels=info,warn"); // both present → the set takes precedence over the floor.
        Assert.Equal(["s-info", "s-warn"], Messages(precedence));

        using var newestMode = await GetAsync("/api/logs?sort=newest&levels=info,warn"); // same precedence through QueryBackward…
        Assert.Equal(["s-warn", "s-info"], Messages(newestMode)); // …and newest-first ordering.
        using var newestFloor = await GetAsync("/api/logs?sort=newest&level=warn"); // floor expands to {warn,error} for the paged reader.
        Assert.Equal(["s-error", "s-warn"], Messages(newestFloor));

        async Task<string> Assert400Async(string path)
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Get, path));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            return System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString()!;
        }

        Assert.Contains("bad 'levels'", await Assert400Async("/api/logs?levels=critical")); // unknown token → 400 before any file IO.
        Assert.Contains("bad 'levels'", await Assert400Async("/api/logs?levels=warn,,error")); // empty segments are invalid tokens too.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Qnot_Ci_And_Re_Filter_Messages_As_Documented()
    {
        ServerLog.Initialize(_dataDir);
        var yesterday = DateTime.UtcNow.Date.AddDays(-1);
        WriteDayFile(yesterday,
            Line(On(yesterday, 10), LogLevel.Info, "Alpha beta"),
            Line(On(yesterday, 11), LogLevel.Info, "gamma alpha"),
            Line(On(yesterday, 12), LogLevel.Info, "plain text"),
            Line(On(yesterday, 13), LogLevel.Warn, "PLAIN LOUD"));

        Assert.Equal(["gamma alpha", "plain text", "PLAIN LOUD"], Messages(await GetAsync("/api/logs?qnot=beta"))); // exclusion alone (no q).
        Assert.Equal(["Alpha beta", "gamma alpha"], Messages(await GetAsync("/api/logs?ci=1&q=alpha"))); // ci relaxes the ordinal default…
        Assert.Equal(["gamma alpha"], Messages(await GetAsync("/api/logs?q=alpha"))); // …which stays case-sensitive without it.
        Assert.Equal(["Alpha beta", "gamma alpha", "plain text"], Messages(await GetAsync("/api/logs?ci=1&q=a&qnot=loud"))); // q AND NOT qnot under one comparison — ci makes the lowercase exclude hit "PLAIN LOUD"…
        Assert.Equal(["Alpha beta", "gamma alpha", "PLAIN LOUD"], Messages(await GetAsync("/api/logs?qnot=text"))); // …while plain qnot stays ordinal and only drops "plain text".
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Re_Is_A_Message_Only_Regex_And_Bad_Patterns_Get_400()
    {
        ServerLog.Initialize(_dataDir);
        var yesterday = DateTime.UtcNow.Date.AddDays(-1);
        WriteDayFile(yesterday,
            Line(On(yesterday, 10), LogLevel.Info, "Alpha beta"),
            Line(On(yesterday, 11), LogLevel.Info, "gamma alpha"),
            Line(On(yesterday, 12), LogLevel.Error, "error: boom"));

        Assert.Equal(["Alpha beta", "gamma alpha"], Messages(await GetAsync($"/api/logs?re=1&q={Uri.EscapeDataString("(ga|Al)")}"))); // alternation over the raw message text, chronological.
        Assert.Equal(["gamma alpha"], Messages(await GetAsync("/api/logs?re=1&ci=1&q=%5EGAMMA"))); // ci feeds IgnoreCase into the compiled pattern…
        Assert.Empty(Messages(await GetAsync("/api/logs?re=1&q=%5EGAMMA"))); // …and without it re stays case-sensitive.
        Assert.Equal(["error: boom"], Messages(await GetAsync("/api/logs?re=1&q=^error%3A.%2B"))); // anchors/quantifiers work on the message alone.
        using var tsProbe = await GetAsync("/api/logs?re=1&q=%5C%5B%5Cd%7B4%7D-"); // `\[\d{4}-` hits EVERY rendered line's `[2026-` timestamp — and must match nothing: the pattern only ever sees the message.
        Assert.Empty(Messages(tsProbe));

        using var bad = await _http.SendAsync(Req(HttpMethod.Get, "/api/logs?re=1&q=%28unclosed"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode); // validation runs before any file IO beyond day-file selection.
        Assert.Contains("invalid regular expression", System.Text.Json.JsonDocument.Parse(await bad.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(@"(a)\1")]           // backreference
    [InlineData("(?=a)b")]          // positive lookahead
    [InlineData("(?<!debug)error")] // negative lookbehind
    [InlineData("(?>a)")]           // atomic group
    [InlineData("a(?(b)c|d)")]      // conditional
    [InlineData("(a{1000}){1000}")] // automaton beyond the engine's node limit
    public async Task Re_Unsupported_Constructs_Get_400_Not_500(string pattern)
    {
        // #436: the NonBacktracking engine reports these as NotSupportedException, which the ArgumentException-only catch used to let
        // escape as an empty 500 — every route must answer the documented 400 with the unsupported-construct wording instead.
        const string expected = "bad 'q' — unsupported regular expression (log search runs a linear-time engine: no backreferences, lookarounds, atomic groups or conditionals, and no very large repetitions)";
        foreach (var route in new[] { "/api/logs", "/api/logs/download", "/api/logs/archive" })
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Get, $"{route}?re=1&q={Uri.EscapeDataString(pattern)}"));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode); // a 500 here is the regression this pins.
            var err = System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();
            Assert.Equal(expected, err);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Bad_Cursor_Limit_And_Sort_Are_400s_With_Established_Wording()
    {
        ServerLog.Initialize(_dataDir);

        async Task<string> Assert400Async(string path)
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Get, path));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            return System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString()!;
        }

        Assert.Contains("bad 'cursor'", await Assert400Async($"/api/logs?sort=newest&cursor={Uri.EscapeDataString("not base64!!")}"));
        Assert.Contains("bad 'cursor'", await Assert400Async($"/api/logs?sort=newest&cursor={Uri.EscapeDataString(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("20261301:5")))}")); // month 13 — shape-checked like the reader decodes it.
        Assert.Contains("bad 'cursor'", await Assert400Async($"/api/logs?sort=newest&cursor={Uri.EscapeDataString(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("20261019:-2")))}")); // only -1 is legal-negative.
        Assert.Contains("only valid with sort=newest", await Assert400Async($"/api/logs?cursor={Uri.EscapeDataString(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("20261019:-1")))}"));
        Assert.Contains("bad 'limit'", await Assert400Async("/api/logs?limit=abc"));
        Assert.Contains("bad 'limit'", await Assert400Async("/api/logs?limit=0"));
        Assert.Contains("bad 'sort'", await Assert400Async("/api/logs?sort=latest"));

        using var clamped = await GetAsync("/api/logs?level=info&limit=99999"); // over-cap limits clamp silently, they never error.
        Assert.False(clamped.RootElement.GetProperty("entries").EnumerateArray().Any());
    }

    // ---- phase 2: newest-first cursor paging ------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Sort_Newest_Pages_Backward_Without_Dupes_Gaps_While_Appending_Midwalk()
    {
        ServerLog.Initialize(_dataDir); // store attached but never written live — only seeded rows until the mid-walk insert.
        var today = DateTime.UtcNow.Date;
        const int total = 50;
        var seeded = new string[total];
        for (var i = 0; i < total; i++)
        {
            seeded[i] = Line(today.AddSeconds(i + 1), LogLevel.Info, $"pg-{i:D2}"); // oldest first on disk, all inside "today".
        }

        WriteDayFile(today, seeded);

        var collected = new List<string>();
        string? cursor = null;
        var pages = 0;
        while (true)
        {
            using var page = await GetAsync($"/api/logs?q=pg-&sort=newest&limit=7{(cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")}");
            var messages = Messages(page).ToList();
            collected.AddRange(messages);
            Assert.True(messages.Count <= 7); // limit holds per page (ring is empty here so there are no head additions).
            pages++;
            var root = page.RootElement;
            var hasNext = root.TryGetProperty("nextCursor", out var nc);
            if (!hasNext)
            {
                Assert.False(root.GetProperty("truncated").GetBoolean()); // final page: nothing beyond it exists…
                break;
            }

            Assert.True(root.GetProperty("truncated").GetBoolean()); // …intermediate pages flag more matches behind them and carry the resume token.
            cursor = nc.GetString();
            if (pages == 1)
            {
                WriteDayFile(today, Line(today.AddSeconds(total + 60), LogLevel.Info, "pg-late")); // an insert lands BETWEEN pages and matches q — by design invisible to every older page (it sits above the issued cursor).
            }
        }

        Assert.Equal(8, pages); // ceil(50 / 7): seven full newest-first windows plus the single oldest line as the terminal page.
        var expected = Enumerable.Range(0, total).Select(i => $"pg-{i:D2}").ToArray(); // oldest-first chronology…
        Array.Reverse(expected); // …the concatenated newest-first pages must reproduce its exact reverse.
        Assert.Equal(expected, collected.ToArray());
        Assert.DoesNotContain("pg-late", collected); // never shown: newer than every issued cursor, deliberately not re-read from below.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Ring_Entry_Lands_Once_On_First_Page_Now_And_Never_On_Cursor_Pages()
    {
        ServerLog.Initialize(_dataDir);
        var today = DateTime.UtcNow.Date;
        WriteDayFile(today,
            Line(On(today, 0, 0, 1), LogLevel.Info, "disk-old"),
            Line(On(today, 0, 0, 2), LogLevel.Info, "disk-new")); // timestamps at the day's start so any real-time ring entry is strictly newer.
        ServerLog.Info("live-head"); // in the ring now, in the file once the sink flushes — dedupe must collapse both worlds to ONE occurrence.

        using var first = await GetAsync("/api/logs?sort=newest&limit=1"); // limit=1 keeps pages small enough that disk-new lands on page 1 OR 2 depending purely on when the async flush hits disk — both are legal, the invariants below are what matter.
        var firstMessages = Messages(first);
        Assert.Contains("live-head", firstMessages); // head-side merge puts the live line on the first page whose window reaches now…
        Assert.Equal(1, firstMessages.Count(m => m == "live-head")); // …exactly once even though it may ALSO already be flushed into the file.
        Assert.True(first.RootElement.TryGetProperty("nextCursor", out var nc)); // older content exists below this window…
        var cursor = nc.GetString()!;

        using var second = await GetAsync($"/api/logs?sort=newest&limit=5&cursor={Uri.EscapeDataString(cursor)}");
        var secondMessages = Messages(second);
        Assert.DoesNotContain("live-head", secondMessages); // pure-file page: no ring re-merge even though live-head is still buffered…
        Assert.False(second.RootElement.TryGetProperty("nextCursor", out _)); // …and after it the walk is complete (nothing between the two windows).
        var all = firstMessages.Concat(secondMessages);
        Assert.Equal(["disk-new", "disk-old", "live-head"], all.OrderBy(m => m).ToArray()); // every logical line exactly once across the whole walk — no dupes from the double source, no gaps at the live edge.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Legacy_Responses_Never_Carry_A_NextCursor_Key()
    {
        ServerLog.Initialize(_dataDir);
        WriteDayFile(DateTime.UtcNow.Date.AddDays(-1), Line(On(DateTime.UtcNow.Date.AddDays(-1), 9), LogLevel.Info, "legacy-line"));

        foreach (var path in new[] { "/api/logs", "/api/logs?level=info", "/api/logs?q=legacy" })
        {
            using var doc = await GetAsync(path);
            Assert.False(doc.RootElement.TryGetProperty("nextCursor", out _)); // byte-shape of every pre-phase-2 answer stays entries+truncated only.
            Assert.True(doc.RootElement.TryGetProperty("entries", out _));
            Assert.True(doc.RootElement.TryGetProperty("truncated", out _));
        }
    }

    // ---- phase 2: /api/logs/download ----------------------------------------------------------------------------------

    private static string[] RenderedFromQuery(System.Text.Json.JsonDocument doc) =>
        doc.RootElement.GetProperty("entries").EnumerateArray()
            .Select(e => $"[{e.GetProperty("tsUtc").GetString()}] [{e.GetProperty("level").GetString()}] {e.GetProperty("message").GetString()}")
            .ToArray(); // the wire's own canonical rendering — equals LogEntry.Render() by contract.

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Download_Streams_Rendered_Lines_Matching_The_Filtered_Query()
    {
        ServerLog.Initialize(_dataDir);
        var yesterday = DateTime.UtcNow.Date.AddDays(-1);
        WriteDayFile(yesterday,
            Line(On(yesterday, 10), LogLevel.Info, "d-y-info"),
            Line(On(yesterday, 11), LogLevel.Warn, "d-y-warn"));
        WriteDayFile(DateTime.UtcNow.Date,
            Line(On(DateTime.UtcNow.Date, 8), LogLevel.Error, "d-t-error"),
            Line(On(DateTime.UtcNow.Date, 9), LogLevel.Info, "d-t-info"));

        string[] warnLines;
        using (var res = await _http.SendAsync(Req(HttpMethod.Get, "/api/logs/download?level=warn")))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("text/plain; charset=utf-8", res.Content.Headers.ContentType?.ToString());
            var disposition = res.Content.Headers.ContentDisposition!.ToString();
            Assert.Matches("""^attachment; filename="server-logs-\d{8}T\d{6}Z\.log"$""", disposition); // attachment + utcstamp filename per the contract.
            var body = await res.Content.ReadAsStringAsync();
            warnLines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries); // LF-rendered canonical lines...
        }

        Assert.Equal(2, warnLines.Length); // floor warn over both day files: exactly the warn + error lines...
        Assert.StartsWith("[", warnLines[0]); // ...in chronological order, each byte-for-byte LogEntry.Render().
        Assert.Contains("] [warn] d-y-warn", warnLines[0], StringComparison.Ordinal);
        Assert.Contains("] [error] d-t-error", warnLines[1], StringComparison.Ordinal);

        using (var combined = await GetAsync($"/api/logs?q=d-&qnot={Uri.EscapeDataString("t-info")}")) // same filters on the query route...
        using (var res = await _http.SendAsync(Req(HttpMethod.Get, $"/api/logs/download?q=d-&qnot={Uri.EscapeDataString("t-info")}"))) // ...must stream exactly what it answers.
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var renderedQuery = RenderedFromQuery(combined);
            Assert.Equal(["d-y-info", "d-y-warn", "d-t-error"], Messages(combined).Select(m => m).ToArray());
            var downloadLines = (await res.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(renderedQuery, downloadLines); // rendered-lines equality between /api/logs and /api/logs/download for one filter set.
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Download_Requires_Auth_Like_Every_Route()
    {
        using var anon = await _http.GetAsync("/api/logs/download");
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);

        using var badToken = await _http.GetAsync($"/api/logs/download?token=nope&level=info&q=x");
        Assert.Equal(HttpStatusCode.Unauthorized, badToken.StatusCode); // filters never bypass auth — it runs first.
    }

    // Stubs: the logs tests only need the registry for auth plumbing; the admin surfaces are never hit.
    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }
}
