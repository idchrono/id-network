using System.Net;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Client.Web;
using IdNet.Core.Logging;
using IdNet.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>The leveled client log (plan file-logging-incident-analysis, storage cutover plan
/// sqlite-storage-and-server-dashboard task 12): the legacy snapshot format survives byte-for-byte, Warn/Error carry levels
/// structurally, and every entry also lands in the attached SQLite store (`idnet.db` — day files are gone). A detached or
/// never-attached AppLog writes nothing and stays buffer-only (the Android path), and GET /api/logs keeps its legacy payload
/// without filters while answering merged { entries } from store + live buffer with them. One class on purpose: it mutates the
/// process-wide AppLog store state, so every test here runs serialized against each other; foreign lines logged by parallel
/// classes are dodged via GUID markers. [Collection("engine-shared")]: the level-switch test flips the process-wide
/// AppLog.MinimumLevel to info, which would silently drop the debug (diag-channel) lines of any test running beside it.
/// Seeding goes through a temp-dir <see cref="SqliteLogStore"/> written directly
/// (the "already persisted" side); no file-handle sharing concerns remain — concurrent writers were always the store's model.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class AppLogFileLoggingTests : IAsyncLifetime
{
    private const string Token = "sink-test-token";

    private readonly string _dir;
    private readonly string _profilesPath;
    private ClientWebServer? _web;
    private HttpClient? _http;
    private DesktopApp? _app; // created lazily — the pure AppLog tests need no web plane.

    public AppLogFileLoggingTests()
    {
        _dir = TestTempDir.Create("applog"); // #578: the state paths live in a self-owned subdir — the stores' chmod-on-save (#211) must never aim at the temp root itself (#504's trap)
        _profilesPath = Path.Combine(_dir, "profiles.json");
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        AppLog.DetachStore(); // never leave a store from this class attached behind the tests.
        _http?.Dispose();
        if (_web is not null)
        {
            await _web.DisposeAsync();
        }

        _app?.Dispose();
        try { File.Delete(_profilesPath); } catch { /* temp cleanup */ }
    }

    private static string Mark() => Guid.NewGuid().ToString("N")[..8];

    // ---- levels + legacy compatibility ---------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Add_Renders_The_Legacy_Line_Unchanged_And_Maps_To_Info()
    {
        var mark = Mark();
        AppLog.Info($"legacy-{mark}");

        var line = Assert.Single(SnapshotLines(), l => l.EndsWith($" legacy-{mark}", StringComparison.Ordinal)); // the ring holds exactly one line for this marker…
        Assert.Matches(@"^\d{2}:\d{2}:\d{2}\.\d{3} ", line);            // …and it is today's `HH:mm:ss.fff message` format: local-clock prefix, no level token anywhere on the line.

        var entry = EntriesFor($"legacy-{mark}");
        Assert.Equal(LogLevel.Info, entry.Level);                       // Add() == Info (source-compatible).
        Assert.Equal(DateTimeKind.Utc, entry.TimestampUtc.Kind);
        Assert.InRange(entry.TimestampUtc, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Warn_And_Error_Carry_Their_Level_Structurally_But_Not_In_The_Legacy_Snapshot()
    {
        var mark = Mark();
        AppLog.Warn($"warn-{mark}");
        AppLog.Error($"err-{mark}");

        Assert.Equal(LogLevel.Warn, EntriesFor($"warn-{mark}").Level);
        Assert.Equal(LogLevel.Error, EntriesFor($"err-{mark}").Level);

        foreach (var msg in new[] { $"warn-{mark}", $"err-{mark}" })
        {
            var line = Assert.Single(SnapshotLines(), l => l.EndsWith(" " + msg, StringComparison.Ordinal)); // still rendered…
            Assert.Matches(@"^\d{2}:\d{2}:\d{2}\.\d{3} ", line);          // …with the legacy timestamp prefix only — no "[warn]"/"[error]" marker in Snapshot() ever (UI heuristic + TokenFileTests depend on it).
            Assert.DoesNotContain("[", line);                             // our own messages carry no brackets, so any bracket here could only be a level token leaking into the legacy render.
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Message_Without_Spaces_Still_Renders_As_One_Legacy_Line()
    {
        var mark = Mark();
        AppLog.Info(mark); // no spaces at all — the rendering must still be exactly `HH:mm:ss.fff <msg>`.
        Assert.Matches($@"^\d{{2}}:\d{{2}}:\d{{2}}\.\d{{3}} {mark}$", SnapshotLines().Single(l => l.EndsWith(mark, StringComparison.Ordinal)));
    }

    // ---- store sink ------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Attached_Store_Lands_Canonical_Entries_In_Idnet_Db_And_No_Day_File_Appears()
    {
        var dir = TmpDir("store");
        var dbPath = Path.Combine(dir, "idnet.db");
        var mark = Mark();

        AppLog.AttachStore(new SqliteLogStore(dbPath)); // production passes the host-opened `<ConfigPaths.Directory>/idnet.db` store.
        try
        {
            AppLog.Info($"fs-info-{mark}");
            AppLog.Warn($"fs-warn-{mark}");
            AppLog.Error($"fs-err-{mark}");
        }
        finally
        {
            AppLog.DetachStore(); // drain-and-stop: everything enqueued is in the store when this returns.
        }

        Assert.True(File.Exists(dbPath), $"expected SQLite log store {dbPath} after attach + detach-drain");
        Assert.DoesNotContain(Directory.GetFiles(dir), f => f.EndsWith(".log", StringComparison.OrdinalIgnoreCase)); // no day file ever appears — persistence is idnet.db now (AC).

        var reader = new SqliteLogStore(dbPath); // a FRESH opener proves the rows are durably committed in the database file…
        foreach (var msg in new[] { $"fs-info-{mark}", $"fs-warn-{mark}", $"fs-err-{mark}" })
        {
            var stored = Assert.Single(reader.Query(contains: msg));       // …exactly one row per line, and it round-trips canonical:
            Assert.Equal(EntriesFor(msg).Render(), stored.Render());       // same ms timestamp + level + message as the ring entry renders.
        }

        DeleteDir(dir);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Console_Minimum_Info_Keeps_Debug_Off_Stderr_But_In_Ring_And_Store_At_The_Default_Level()
    {
        Assert.Equal(LogLevel.Debug, AppLog.MinimumLevel); // default while stabilizing (no --log-level / IDNET_LOG_LEVEL in tests).
        var dir = TmpDir("sink");
        var mark = Mark();
        var capture = new StringWriter();
        var originalErr = Console.Error;

        var store = OpenAttachedStore(dir);
        try
        {
            Console.SetError(capture); // foreign stderr lines from parallel classes are filtered out by the GUID marker below.
            AppLog.Debug($"cm-debug-{mark}");
            AppLog.Info($"cm-info-{mark}");
        }
        finally
        {
            Console.SetError(originalErr);
            AppLog.DetachStore();
        }

        var mirrored = capture.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.Contains(mark, StringComparison.Ordinal)).ToList();
        Assert.Single(mirrored);                                                         // the stderr mirror (journal) keeps info…
        Assert.EndsWith($" cm-info-{mark}", mirrored[0], StringComparison.Ordinal);       // …in the legacy `HH:mm:ss.fff message` form,

        Assert.Equal(LogLevel.Debug, EntriesFor($"cm-debug-{mark}").Level);               // …while debug still lands in the ring
        Assert.Contains(SnapshotLines(), l => l.EndsWith($" cm-debug-{mark}", StringComparison.Ordinal)); // (legacy snapshot too)
        Assert.Contains(store.Query(contains: $"cm-debug-{mark}"), e => e.Message == $"cm-debug-{mark}" && e.Level == LogLevel.Debug);     // …and in the store.

        DeleteDir(dir);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Level_Switch_At_Info_Drops_Debug_From_Ring_And_Store()
    {
        // Only debug is filtered here, and no production code logs at debug yet — parallel classes counting info lines are unaffected.
        var dir = TmpDir("sink");
        var mark = Mark();

        AppLog.MinimumLevel = LogLevel.Info; // what `--log-level info` / IDNET_LOG_LEVEL=info sets at start-up (ClientHost).
        var store = OpenAttachedStore(dir);
        try
        {
            AppLog.Debug($"ls-debug-{mark}");
            AppLog.Info($"ls-info-{mark}");
        }
        finally
        {
            AppLog.MinimumLevel = LogLevel.Debug;
            AppLog.DetachStore();
        }

        Assert.DoesNotContain(AppLog.Entries(), e => e.Message == $"ls-debug-{mark}");                 // not in the ring / UI…
        Assert.Equal(LogLevel.Info, EntriesFor($"ls-info-{mark}").Level);
        var messages = store.Query(contains: mark).Select(e => e.Message);                              // GUID marker ⇒ only this test's rows.
        Assert.Equal([$"ls-info-{mark}"], messages);                                                    // …and not in the store.

        DeleteDir(dir);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Detached_AppLog_Writes_Nothing_And_Keeps_Buffer_Behavior()
    {
        var dir = TmpDir("nostore");
        var mark = Mark();
        var dbPath = Path.Combine(dir, "idnet.db");

        var store = new SqliteLogStore(dbPath);
        AppLog.AttachStore(store); // prove the pipeline works once, then detach and show later lines never reach the store…
        try
        {
            AppLog.Info($"ns-pre-{mark}");
        }
        finally
        {
            AppLog.DetachStore();
        }

        Assert.Contains(store.Query(contains: $"ns-pre-{mark}"), e => e.Message == $"ns-pre-{mark}" && e.Render() == EntriesFor($"ns-pre-{mark}").Render()); // the attached line landed.
        Assert.Null(AppLog.Store); // detaching clears the query seam too — /api/logs goes back to ring-only (the Android posture).

        AppLog.Info($"ns-post-{mark}");  // …and it does not: a detached AppLog only touches buffer + stderr, exactly as before stores existed (the Android path).

        Assert.DoesNotContain(store.Query(contains: $"ns-post-{mark}"), e => e.Message == $"ns-post-{mark}");
        Assert.Empty(Directory.GetFiles(dir, "*.log")); // nothing file-based opened or created while detached.

        var snapshot = SnapshotLines();
        Assert.Contains(snapshot, l => l.EndsWith($" ns-post-{mark}", StringComparison.Ordinal)); // buffer kept it (legacy format).

        DeleteDir(dir);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reattach_Flushes_The_Previous_Writer_And_Routes_New_Lines_To_The_New_Store()
    {
        var dirA = TmpDir("sinka");
        var dirB = TmpDir("sinkb");
        var mark = Mark();

        var storeA = OpenAttachedStore(dirA);
        AppLog.Info($"ra-{mark}");
        try
        {
            OpenAttachedStore(dirB); // re-attach drains and disposes A's writer first; from here writes go to B only.

            Assert.Contains(storeA.Query(contains: $"ra-{mark}"), e => e.Message == $"ra-{mark}" && e.Render() == EntriesFor($"ra-{mark}").Render()); // the A-era line made it through the drain…
        }
        finally
        {
            AppLog.Info($"rb-{mark}"); // still attached (to B) until the detach below.
        }

        AppLog.DetachStore();                                                                                     // drain B so its rows are complete for both final assertions…
        Assert.DoesNotContain(storeA.Query(contains: mark), e => e.Message == $"rb-{mark}");                       // …and the B-era line never bled back into A.
        Assert.Equal([$"ra-{mark}"], storeA.Query(contains: mark).Select(e => e.Message));                        // A holds exactly its one line — replacement routed everything else away.
        Assert.Contains(AppLog.Entries(), e => e.Message == $"rb-{mark}");                                         // the ring kept the B-era line throughout.
        var freshB = OpenStore(dirB);                                                                              // a FRESH opener proves B's row is durably committed:
        Assert.Contains(freshB.Query(contains: $"rb-{mark}"), e => e.Message == $"rb-{mark}" && e.Render() == EntriesFor($"rb-{mark}").Render());

        DeleteDir(dirA);
        DeleteDir(dirB);
    }

    // ---- GET /api/logs --------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_Without_Params_Returns_Legacy_Lines_Payload()
    {
        var mark = Mark();
        AppLog.Info($"plain-{mark}");

        using var doc = JsonDocument.Parse(await BodyAsync("/api/logs"));
        Assert.True(doc.RootElement.TryGetProperty("lines", out var lines)); // byte-compatible legacy shape…
        Assert.Equal(JsonValueKind.String, lines.ValueKind);
        Assert.Contains($"plain-{mark}", lines.GetString());                 // …still carrying the ring buffer.
        Assert.False(doc.RootElement.TryGetProperty("entries", out _));      // no query-mode fields leak in.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_Level_And_Q_Filter_Merge_Buffer_And_Store_Deduping()
    {
        var dir = TmpDir("q");
        var mark = Mark();

        OpenAttachedStore(dir); // the endpoint reads exactly this store (AppLog.Store).
        try
        {
            AppLog.Info($"mq-info-{mark}");
            AppLog.Warn($"mq-warn-{mark}");
            AppLog.Error($"mq-err-{mark}");

            using var doc = JsonDocument.Parse(await BodyAsync("/api/logs?level=warn&q=-" + mark)); // floor: warn matches warn+error.
            var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
            Assert.Equal(2, entries.Count);                                    // the two matching levels only — each exactly once despite living in BOTH buffer and store (dedup), whichever side flushed by query time.
            Assert.Equal(new[] { "warn", "error" }, entries.Select(e => e.GetProperty("level").GetString())); // chronological: warn before error.
            Assert.All(entries, e => Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", e.GetProperty("tsUtc").GetString()!));

            using var docQ = JsonDocument.Parse(await BodyAsync("/api/logs?q=mq-info-" + mark)); // no level → everything matching q, incl. Info (store copy deduped against the buffer entry).
            Assert.Single(docQ.RootElement.GetProperty("entries").EnumerateArray());

            using var docE = JsonDocument.Parse(await BodyAsync("/api/logs?level=error&q=-" + mark)); // floor error → only the err line.
            var errs = docE.RootElement.GetProperty("entries").EnumerateArray().ToList();
            Assert.Single(errs);
            Assert.Equal($"mq-err-{mark}", errs[0].GetProperty("message").GetString());
        }
        finally
        {
            AppLog.DetachStore();
        }

        DeleteDir(dir);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_From_To_Window_Is_Inclusive_And_Exact()
    {
        var mark = Mark();
        var now = DateTime.UtcNow; // buffer entries carry ms-truncated UTC stamps — the window brackets them inclusively.
        AppLog.Info($"win-{mark}");

        using (var hit = JsonDocument.Parse(await BodyAsync($"/api/logs?q=win-{mark}&from={ApiIso(now.AddMinutes(-5))}&to={ApiIso(now.AddMinutes(5))}")))
        {
            Assert.Single(hit.RootElement.GetProperty("entries").EnumerateArray()); // inside the window: found.
        }

        using (var miss = JsonDocument.Parse(await BodyAsync($"/api/logs?q=win-{mark}&from={ApiIso(now.AddHours(1))}&to={ApiIso(now.AddHours(2))}")))
        {
            Assert.Empty(miss.RootElement.GetProperty("entries").EnumerateArray()); // window in the future: nothing.
        }

        var inverted = await GetAsync($"/api/logs?q=win-{mark}&from={ApiIso(now)}&to={ApiIso(now.AddMinutes(-1))}"); // to < from → 200 with an empty list (the store's documented behavior).
        Assert.Equal(HttpStatusCode.OK, inverted.StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_Bad_Filter_Params_400()
    {
        foreach (var path in new[] { "/api/logs?level=verbose", "/api/logs?from=yesterday" })
        {
            var res = await GetAsync(path);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode); // a typo'd filter answers 400 with the error envelope instead of silently unfiltering.
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.TryGetProperty("error", out _));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_Unauthorized_Requests_Still_401_Filtered_Or_Not()
    {
        foreach (var path in new[] { "/api/logs", "/api/logs?level=warn&q=x" }) // the legacy gate is untouched by the query mode.
        {
            var res = await GetAsync(path, authed: false);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal("unauthorized", doc.RootElement.GetProperty("error").GetString());
        }
    }

    // ---- phase 2 (log-search-console task 04): additive params mirroring the server contract ------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_Levels_Is_A_Set_And_Wins_Over_The_Floor()
    {
        var dir = TmpDir("lv");
        var mark = Mark();
        var store = OpenAttachedStore(dir); // the endpoint reads exactly this store (AppLog.Store).
        try
        {
            SeedInto(store, // direct writes = the persisted side only (the old hand-written day file), never in the live ring.
                (OnYesterday(10), LogLevel.Info, $"a-{mark}"),
                (OnYesterday(11), LogLevel.Warn, $"b-{mark}"),
                (OnYesterday(12), LogLevel.Error, $"c-{mark}"));

            Assert.Equal([$"b-{mark}"], Messages(await GetDocAsync($"/api/logs?levels=warn&q={mark}"))); // SET semantics — unlike the floor, warn excludes error.
            Assert.Equal([$"a-{mark}", $"c-{mark}"], Messages(await GetDocAsync($"/api/logs?levels=info,error&q={mark}"))); // multi-token membership, chronological.
            Assert.Equal([$"b-{mark}", $"c-{mark}"], Messages(await GetDocAsync($"/api/logs?levels=WARN,Error&q={mark}"))); // tokens case-insensitive like `level`.

            using var precedence = await GetDocAsync($"/api/logs?level=error&levels=info,warn&q={mark}"); // both present → the set takes precedence over the floor.
            Assert.Equal([$"a-{mark}", $"b-{mark}"], Messages(precedence));

            using var newestMode = await GetDocAsync($"/api/logs?sort=newest&levels=info,warn&q={mark}"); // same precedence through QueryBackward…
            Assert.Equal([$"b-{mark}", $"a-{mark}"], Messages(newestMode)); // …and newest-first ordering.
            using var newestFloor = await GetDocAsync($"/api/logs?sort=newest&level=warn&q={mark}"); // floor expands to {warn,error} for the paged reader.
            Assert.Equal([$"c-{mark}", $"b-{mark}"], Messages(newestFloor));

            foreach (var bad in new[] { "critical", "warn,,error" })
            {
                var res = await GetAsync($"/api/logs?levels={bad}");
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode); // unknown/empty tokens → 400 before any store IO.
                using var err = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Contains("bad 'levels'", err.RootElement.GetProperty("error").GetString());
            }
        }
        finally
        {
            AppLog.DetachStore();
            DeleteDir(dir);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_Debug_Level_Flows_Through_Floor_Set_And_400_Text()
    {
        var dir = TmpDir("dbg");
        var mark = Mark();
        var store = OpenAttachedStore(dir); // the endpoint reads exactly this store (AppLog.Store).
        try
        {
            SeedInto(store,
                (OnYesterday(9), LogLevel.Debug, $"d-{mark}"),
                (OnYesterday(10), LogLevel.Info, $"i-{mark}"),
                (OnYesterday(12), LogLevel.Error, $"e-{mark}"));

            using var all = await GetDocAsync($"/api/logs?level=debug&q={mark}"); // debug floor = every level.
            Assert.Equal([$"d-{mark}", $"i-{mark}", $"e-{mark}"], Messages(all));
            Assert.Equal("debug", all.RootElement.GetProperty("entries")[0].GetProperty("level").GetString()); // camelCase enum -> "debug".
            Assert.Equal([$"i-{mark}", $"e-{mark}"], Messages(await GetDocAsync($"/api/logs?level=info&q={mark}"))); // info floor excludes debug.
            Assert.Equal([$"d-{mark}", $"e-{mark}"], Messages(await GetDocAsync($"/api/logs?levels=debug,error&q={mark}"))); // set membership with debug.
            Assert.Equal([$"e-{mark}", $"d-{mark}"], Messages(await GetDocAsync($"/api/logs?sort=newest&levels=Debug,error&q={mark}"))); // paged reader + case-insensitive.
            Assert.Equal([$"e-{mark}", $"i-{mark}"], Messages(await GetDocAsync($"/api/logs?sort=newest&level=info&q={mark}"))); // floor expansion excludes debug.

            foreach (var (path, text) in new[]
            {
                ("/api/logs?level=trace", "bad 'level' — expected debug|info|warn|error"),
                ("/api/logs?levels=debug,trace", "bad 'levels' — expected comma-separated debug|info|warn|error"),
            })
            {
                var res = await GetAsync(path);
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                using var err = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal(text, err.RootElement.GetProperty("error").GetString());
            }
        }
        finally
        {
            AppLog.DetachStore();
            DeleteDir(dir);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_Qnot_Ci_Re_Filter_Messages_And_Bad_Regex_Is_400()
    {
        var dir = TmpDir("tx");
        var mark = Mark();
        var store = OpenAttachedStore(dir);
        try
        {
            SeedInto(store,
                (OnYesterday(10), LogLevel.Info, $"Ax-{mark}"),
                (OnYesterday(11), LogLevel.Info, $"ax-{mark}"),
                (OnYesterday(12), LogLevel.Info, $"skipme-{mark}"),
                (OnYesterday(13), LogLevel.Warn, $"keepit-{mark}"));

            Assert.Equal([$"Ax-{mark}", $"ax-{mark}", $"skipme-{mark}"], Messages(await GetDocAsync($"/api/logs?q={mark}&qnot=keepit-"))); // exclusion alone alongside q.
            Assert.Equal([$"Ax-{mark}", $"ax-{mark}"], Messages(await GetDocAsync($"/api/logs?ci=1&q=ax-{mark}"))); // ci relaxes the ordinal default…
            Assert.Equal([$"ax-{mark}"], Messages(await GetDocAsync($"/api/logs?q=ax-{mark}"))); // …which stays case-sensitive without it.
            Assert.Equal([$"Ax-{mark}", $"ax-{mark}"], Messages(await GetDocAsync($"/api/logs?re=1&q={Uri.EscapeDataString("^(Ax|ax)-")}"))); // anchors/alternation over the raw message text only…
            Assert.Empty(Messages(await GetDocAsync("/api/logs?re=1&q=%5C%5B%5Cd%7B4%7D-"))); // `\\[\\d{4}-` hits EVERY rendered line's `[2026-` timestamp — and must match nothing: the pattern never sees the prefix.

            var bad = await GetAsync($"/api/logs?re=1&q={Uri.EscapeDataString("(unclosed")}");
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode); // validation runs before any store access.
            using var err = JsonDocument.Parse(await bad.Content.ReadAsStringAsync());
            Assert.Contains("invalid regular expression", err.RootElement.GetProperty("error").GetString());
        }
        finally
        {
            AppLog.DetachStore();
            DeleteDir(dir);
        }
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(@"(a)\1")]           // backreference
    [InlineData("(?=a)b")]          // positive lookahead
    [InlineData("(?<!debug)error")] // negative lookbehind
    [InlineData("(?>a)")]           // atomic group
    [InlineData("a(?(b)c|d)")]      // conditional
    [InlineData("(a{1000}){1000}")] // automaton beyond the engine's node limit
    public async Task Logs_Endpoint_Unsupported_Regex_Construct_Is_400(string pattern)
    {
        // #436: the client host answers the server's unsupported-construct 400 identically — the NonBacktracking engine's
        // NotSupportedException used to escape the ArgumentException-only catch as a 500 on all three routes.
        const string expected = "bad 'q' — unsupported regular expression (log search runs a linear-time engine: no backreferences, lookarounds, atomic groups or conditionals, and no very large repetitions)";
        foreach (var route in new[] { "/api/logs", "/api/logs/download", "/api/logs/archive" })
        {
            var res = await GetAsync($"{route}?re=1&q={Uri.EscapeDataString(pattern)}");
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode); // a 500 here is the regression this pins.
            using var err = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(expected, err.RootElement.GetProperty("error").GetString());
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_Bad_Cursor_Limit_And_Sort_Are_400s_With_Established_Wording()
    {
        async Task<string> Assert400Async(string path)
        {
            var res = await GetAsync(path);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("error").GetString()!;
        }

        Assert.Contains("bad 'cursor'", await Assert400Async($"/api/logs?sort=newest&cursor={Uri.EscapeDataString("not base64!!")}"));
        Assert.Contains("bad 'cursor'", await Assert400Async($"/api/logs?sort=newest&cursor={Uri.EscapeDataString(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("20261301:5")))}")); // month 13 — shape-checked like the store decodes it.
        Assert.Contains("bad 'cursor'", await Assert400Async($"/api/logs?sort=newest&cursor={Uri.EscapeDataString(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("20261019:-2")))}")); // only -1 is legal-negative.
        Assert.Contains("only valid with sort=newest", await Assert400Async($"/api/logs?cursor={Uri.EscapeDataString(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("20261019:-1")))}"));
        Assert.Contains("bad 'limit'", await Assert400Async("/api/logs?limit=abc"));
        Assert.Contains("bad 'limit'", await Assert400Async("/api/logs?limit=0"));
        Assert.Contains("bad 'sort'", await Assert400Async("/api/logs?sort=latest"));

        using var clamped = await GetDocAsync("/api/logs?q=nosuchmarker-" + Mark() + "&limit=99999"); // over-cap limits clamp silently, they never error.
        Assert.Empty(clamped.RootElement.GetProperty("entries").EnumerateArray());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_Newest_Pages_Backward_Without_Dupes_Gaps_While_Appending_Midwalk()
    {
        var dir = TmpDir("pg");
        var mark = Mark();
        var store = OpenAttachedStore(dir); // attached for the endpoint's reads; our own lines never carry this test's -pg marker, and SQLite has no file-handle races to dodge anymore.
        try
        {
            var today = DateTime.UtcNow.Date;
            const int total = 50;
            for (var i = 0; i < total; i++)
            {
                store.Write(new LogEntry(today.AddSeconds(i + 1), LogLevel.Info, $"{mark}-pg{i:D2}")); // oldest first in write order, all inside "today".
            }

            var collected = new List<string>();
            string? cursor = null;
            var pages = 0;
            while (true)
            {
                using var page = await GetDocAsync($"/api/logs?q={mark}-pg&sort=newest&limit=7{(cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")}");
                var messages = Messages(page).ToList();
                collected.AddRange(messages);
                Assert.True(messages.Count <= 7); // limit holds per page (ring has no marker matches here so there are no head additions).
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
                    store.Write(new LogEntry(today.AddSeconds(total + 60), LogLevel.Info, $"{mark}-pglate")); // an append lands BETWEEN pages and matches q — by design invisible to every older page (it sits above the issued cursor's row-id cutoff).
                }
            }

            Assert.Equal(8, pages); // ceil(50 / 7): seven full newest-first windows plus the single oldest line as the terminal page.
            var expected = Enumerable.Range(0, total).Select(i => $"{mark}-pg{i:D2}").ToArray(); // oldest-first chronology…
            Array.Reverse(expected); // …the concatenated newest-first pages must reproduce its exact reverse.
            Assert.Equal(expected, collected.ToArray());
            Assert.DoesNotContain($"{mark}-pglate", collected); // never shown: newer than every issued cursor, deliberately not re-read from below.
        }
        finally
        {
            AppLog.DetachStore();
            DeleteDir(dir);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_Newest_Ring_Entry_Lands_Once_On_First_Page_Now_And_Never_On_Cursor_Pages()
    {
        var dir = TmpDir("rm");
        var mark = Mark();
        var today = DateTime.UtcNow.Date;
        var store = OpenStore(dir);
        SeedInto(store, // BEFORE attaching: the persisted side only — timestamps at the day's start so any real-time ring entry is strictly newer.
            (new DateTime(today.Ticks + TimeSpan.TicksPerSecond, DateTimeKind.Utc), LogLevel.Info, $"diskold-{mark}"),
            (new DateTime(today.Ticks + 2 * TimeSpan.TicksPerSecond, DateTimeKind.Utc), LogLevel.Info, $"disknew-{mark}"));
        AppLog.AttachStore(store);
        try
        {
            AppLog.Info($"livehead-{mark}"); // in the ring now, in the store once the writer drains — dedupe must collapse both worlds to ONE occurrence.

            using var first = await GetDocAsync($"/api/logs?q={mark}&sort=newest&limit=1"); // limit=1 keeps pages small enough that disknew lands on page 1 OR 2 depending purely on when the async drain hits the store — both are legal, the invariants below are what matter.
            var firstMessages = Messages(first);
            Assert.Contains($"livehead-{mark}", firstMessages); // head-side merge puts the live line on the first page whose window reaches now…
            Assert.Equal(1, firstMessages.Count(m => m == $"livehead-{mark}")); // …exactly once even though it may ALSO already be drained into the store.
            Assert.True(first.RootElement.TryGetProperty("nextCursor", out var nc)); // older content exists below this window…
            var cursor = nc.GetString()!;

            using var second = await GetDocAsync($"/api/logs?q={mark}&sort=newest&limit=5&cursor={Uri.EscapeDataString(cursor)}");
            var secondMessages = Messages(second);
            Assert.DoesNotContain($"livehead-{mark}", secondMessages); // pure-store page: no ring re-merge even though livehead is still buffered…
            Assert.False(second.RootElement.TryGetProperty("nextCursor", out _)); // …and after it the walk is complete (nothing between the two windows).
            var all = firstMessages.Concat(secondMessages);
            Assert.Equal(new[] { $"disknew-{mark}", $"diskold-{mark}", $"livehead-{mark}" }.OrderBy(m => m).ToArray(), all.OrderBy(m => m).ToArray()); // every logical line exactly once across the whole walk — no dupes from the double source, no gaps at the live edge.
        }
        finally
        {
            AppLog.DetachStore();
            DeleteDir(dir);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_Legacy_Shapes_Provably_Unchanged_And_Paging_Keys_Additive()
    {
        var mark = Mark();
        AppLog.Info($"shape-{mark}");

        using (var legacy = await GetDocAsync("/api/logs")) // raw JSON keys of the no-param answer stay exactly { lines }.
        {
            Assert.Equal(["lines"], legacy.RootElement.EnumerateObject().Select(p => p.Name));
        }

        foreach (var path in new[] { "/api/logs?level=warn&q=x", $"/api/logs?q=shape-{mark}", $"/api/logs?q={mark}&from={ApiIso(DateTime.UtcNow.AddMinutes(-5))}&to={ApiIso(DateTime.UtcNow.AddMinutes(5))}" })
        {
            using var filtered = await GetDocAsync(path); // pre-phase-2 filtered answers keep their entries-only key set — no truncated/nextCursor leak in.
            Assert.Equal(["entries"], filtered.RootElement.EnumerateObject().Select(p => p.Name));
        }

        using (var newest = await GetDocAsync($"/api/logs?q=shape-{mark}&sort=newest")) // the NEW paging mode is where the additive keys appear…
        {
            var keys = newest.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
            Assert.Contains("entries", keys);
            Assert.Contains("truncated", keys);
            Assert.DoesNotContain("nextCursor", keys); // null cursor omitted by WhenWritingNull until a page actually continues.
            Assert.False(newest.RootElement.GetProperty("truncated").GetBoolean());
        }

        using (var legacyAfter = await GetDocAsync("/api/logs")) // …and never retroactively: the legacy gate still answers exactly as before.
        {
            Assert.Equal(["lines"], legacyAfter.RootElement.EnumerateObject().Select(p => p.Name));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_No_Store_Attached_Answers_Ring_Only()
    {
        // Android posture / explicit NO-store parity (AC): with AppLog.Store null, both filtered modes answer from the ring alone —
        // byte-identical shapes to every store-backed answer, just without any persisted part.
        AppLog.DetachStore(); // idempotent; guarantees the detached state even if an earlier test died mid-swap.
        Assert.Null(AppLog.Store);

        var mark = Mark();
        AppLog.Info($"ro-{mark}"); // buffered with nowhere to persist.

        using var oldest = await GetDocAsync($"/api/logs?q=ro-{mark}"); // filtered forward path: empty persisted part, ring entry served.
        Assert.Equal([$"ro-{mark}"], Messages(oldest));

        using var newest = await GetDocAsync($"/api/logs?q=ro-{mark}&sort=newest"); // paged newest path with no store: ring-only head answer.
        Assert.Equal([$"ro-{mark}"], Messages(newest));
        Assert.False(newest.RootElement.GetProperty("truncated").GetBoolean());
        Assert.False(newest.RootElement.TryGetProperty("nextCursor", out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Endpoint_Download_Streams_Filtered_Rendered_Lines_And_Requires_Auth()
    {
        var dir = TmpDir("dl");
        var mark = Mark();
        var store = OpenAttachedStore(dir); // attached for the endpoint's reads; SQLite readers never race the writer's handle.
        try
        {
            SeedInto(store,
                (OnYesterday(10), LogLevel.Info, $"dl-y-info-{mark}"),
                (OnYesterday(11), LogLevel.Warn, $"dl-y-warn-{mark}"));
            SeedInto(store,
                (new DateTime(DateTime.UtcNow.Date.Ticks + 8 * TimeSpan.TicksPerHour, DateTimeKind.Utc), LogLevel.Error, $"dl-t-error-{mark}"),
                (new DateTime(DateTime.UtcNow.Date.Ticks + 9 * TimeSpan.TicksPerHour, DateTimeKind.Utc), LogLevel.Info, $"dl-t-info-{mark}"));

            string[] warnLines;
            using (var res = await GetAsync($"/api/logs/download?level=warn&q={mark}"))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.Equal("text/plain; charset=utf-8", res.Content.Headers.ContentType?.ToString());
                var disposition = res.Content.Headers.ContentDisposition!.ToString();
                Assert.Matches("""^attachment; filename="idnet-client-\d{8}T\d{6}Z\.log"$""", disposition); // attachment + client-prefixed utcstamp filename per the contract.
                warnLines = (await res.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries); // LF-rendered canonical lines…
            }

            Assert.Equal(2, warnLines.Length); // floor warn over both days: exactly the warn + error lines…
            Assert.StartsWith("[", warnLines[0]); // …in chronological order, each byte-for-byte LogEntry.Render().
            Assert.Contains($"] [warn] dl-y-warn-{mark}", warnLines[0], StringComparison.Ordinal);
            Assert.Contains($"] [error] dl-t-error-{mark}", warnLines[1], StringComparison.Ordinal);

            using (var combined = await GetDocAsync($"/api/logs?q={mark}&qnot=t-info-")) // same filters on the query route…
            using (var res = await GetAsync($"/api/logs/download?q={mark}&qnot=t-info-")) // …must stream exactly what it answers.
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                var renderedQuery = combined.RootElement.GetProperty("entries").EnumerateArray()
                    .Select(e => $"[{e.GetProperty("tsUtc").GetString()}] [{e.GetProperty("level").GetString()}] {e.GetProperty("message").GetString()}")
                    .ToArray(); // the wire's own canonical rendering — equals LogEntry.Render() by contract.
                Assert.Equal([$"dl-y-info-{mark}", $"dl-y-warn-{mark}", $"dl-t-error-{mark}"], Messages(combined));
                var downloadLines = (await res.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(renderedQuery, downloadLines); // rendered-lines equality between /api/logs and /api/logs/download for one filter set.
            }
        }
        finally
        {
            AppLog.DetachStore();
            DeleteDir(dir);
        }

        using var anon = await GetAsync("/api/logs/download", authed: false);
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        using var err = JsonDocument.Parse(await anon.Content.ReadAsStringAsync());
        Assert.Equal("unauthorized", err.RootElement.GetProperty("error").GetString()); // filters never bypass auth — it runs first.
    }

    // ---- fixture hygiene (#578): the three state paths sit in a TestTempDir subdir, so a store save's chmod-on-save (#211) aims at the owned subdir, never at the temp root ----

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Profile_Routing_And_Update_Settings_Saves_Land_In_The_Owned_TestTempDir_Subdir()
    {
        var profile = new Profile { Name = "applog", Host = "vps.example.com", NodeKeyHex = new string('a', 64) };
        ProfileStore.Save([profile], profile.Id, _profilesPath); // EnsureDirectory(dirname) 0700 — the old root-level shape aimed that chmod at the temp root itself (#504's trap)
        var app = EnsureApp();
        Assert.Null(app.Routing.SetTransport("tcp")); // persists routing.json — null = no validation error, the save ran
        app.UpdateSettings.SetAutoUpdate(true); // persists update-settings.json

        foreach (var path in new[] { _profilesPath, _profilesPath + "-routing", _profilesPath + "-updates" })
        {
            Assert.Equal(_dir, Path.GetDirectoryName(path)); // all three sit inside the owned subdir — none directly under the temp root
            Assert.True(File.Exists(path)); // and the save really landed: the chmod-on-save succeeded against the owned dir
        }
    }

    // ---- helpers -----------------------------------------------------------------------------------------------

    private async Task<string> BodyAsync(string path)
    {
        var res = await GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadAsStringAsync();
    }

    /// <summary>The lazily-created app owning the fixture's three state paths (profiles/routing/update-settings) — shared by
    /// the save-triggering hygiene test and the web-plane tests, so the paths exist in exactly one place.</summary>
    private DesktopApp EnsureApp() =>
        _app ??= TestClientApp.Create(_profilesPath, routingPath: _profilesPath + "-routing", updateSettingsPath: _profilesPath + "-updates"); // temp paths — keep the test off ~/.config/idnet

    private async Task<HttpResponseMessage> GetAsync(string path, bool authed = true)
    {
        if (_http is null)
        {
            _app = EnsureApp();
            _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, _app));
            _web.Start();
            _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        }

        var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (authed)
        {
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
        }

        return await _http.SendAsync(req);
    }

    private static string ApiIso(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static LogEntry EntriesFor(string messageContains)
        => AppLog.Entries().Last(e => e.Message.Contains(messageContains, StringComparison.Ordinal)); // unique GUID markers ⇒ unambiguous even with parallel classes logging.

    private static string[] SnapshotLines() => AppLog.Snapshot().Split('\n');

    // ---- store seeding helpers (mirroring LogsWebApiTests' SQLite kit against the client's AppLog seam) --------------------------

    /// <summary>A scratch directory path for one test's idnet.db.</summary>
    private static string TmpDir(string tag) => Path.Combine(Path.GetTempPath(), $"idnet-{tag}-{Guid.NewGuid():N}");

    /// <summary>The desktop store at `<dir>/idnet.db` — exactly what the host entry points open under ConfigPaths.Directory.</summary>
    private static SqliteLogStore OpenStore(string dir) => new(Path.Combine(dir, "idnet.db"));

    /// <summary>Opens a temp-dir store and attaches it as the process-wide sink + query seam.</summary>
    private static SqliteLogStore OpenAttachedStore(string dir)
    {
        var store = OpenStore(dir);
        AppLog.AttachStore(store);
        return store;
    }

    /// <summary>An exact UTC instant on yesterday's day boundary hour.</summary>
    private static DateTime OnYesterday(int h, int mi = 0, int s = 0, int ms = 0) =>
        DateTime.UtcNow.Date.AddDays(-1).AddHours(h).AddMinutes(mi).AddSeconds(s).AddMilliseconds(ms); // `.Date` yields Kind=Utc and Add* preserve it.

    /// <summary>Writes rows straight into the store (bypassing AppLog): the "already persisted" side of the merge/dedupe tests,
    /// never present in the live ring — the direct-store counterpart of the old hand-written day file.</summary>
    private static void SeedInto(ILogStore store, params (DateTime UtcMs, LogLevel Level, string Message)[] rows)
    {
        foreach (var (utcMs, level, message) in rows)
        {
            store.Write(new LogEntry(utcMs, level, message));
        }
    }

    private static void DeleteDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* temp cleanup — pooled SQLite handles may outlive the test */ }
    }

    private async Task<JsonDocument> GetDocAsync(string path)
    {
        var res = await GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
    }

    private static string[] Messages(JsonDocument doc) =>
        doc.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).ToArray();
}
