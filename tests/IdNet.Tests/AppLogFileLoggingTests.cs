using System.Net;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Web;
using IdNet.Core.Logging;
using Xunit;

namespace IdNet.Tests;

/// <summary>The leveled client log (plan file-logging-incident-analysis): the legacy snapshot format survives byte-for-byte,
/// Warn/Error carry levels through the structured API and into the attached Serilog daily file log's day file, unattached AppLog writes no
/// files (the Android path stays buffer-only), and GET /api/logs keeps its legacy payload without filters while answering merged
/// { entries } from files + live buffer with them. One class on purpose: it mutates the process-wide AppLog sink state, so every
/// test here runs serialized against each other; foreign lines logged by parallel classes are dodged via GUID markers.
/// [Collection("engine-session")]: the level-switch test flips the process-wide AppLog.MinimumLevel to info, which would silently
/// drop the debug (diag-channel) lines the engine-session classes assert on (e.g. DesktopAlwaysSealedTests' sealing line).
/// Tests that hand-write a day file the sink could also open use <see cref="PointLogDirectoryAt"/> (no live writer) or write it
/// BEFORE attaching: the Serilog writer holds the current day file with FileShare.Read, so ANY foreign parallel-class line flushed
/// while attached makes a later File.AppendAllLines on that file fail with a sharing violation (the old midwalk flake).</summary>
[Collection("engine-session")]
public class AppLogFileLoggingTests : IAsyncLifetime
{
    private const string Token = "sink-test-token";

    private readonly string _profilesPath;
    private ClientWebServer? _web;
    private HttpClient? _http;
    private DesktopApp? _app; // created lazily — the pure AppLog tests need no web plane.

    public AppLogFileLoggingTests()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "idnet-test-" + Guid.NewGuid().ToString("N"));
        _profilesPath = tmp + "-profiles.json";
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        AppLog.DetachFileSink(); // never leave a sink from this class attached behind the tests.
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

    [Fact]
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

    [Fact]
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

    [Fact]
    public void Message_Without_Spaces_Still_Renders_As_One_Legacy_Line()
    {
        var mark = Mark();
        AppLog.Info(mark); // no spaces at all — the rendering must still be exactly `HH:mm:ss.fff <msg>`.
        Assert.Matches($@"^\d{{2}}:\d{{2}}:\d{{2}}\.\d{{3}} {mark}$", SnapshotLines().Single(l => l.EndsWith(mark, StringComparison.Ordinal)));
    }

    // ---- file sink ------------------------------------------------------------------------------------------

    [Fact]
    public void Attached_Sink_Lands_Canonical_Leveled_Lines_In_The_Day_File()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idnet-sink-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();

        AppLog.AttachFileSink(dir); // test override of the default `<config>/logs` — production attaches with no argument.
        try
        {
            AppLog.Info($"fs-info-{mark}");
            AppLog.Warn($"fs-warn-{mark}");
            AppLog.Error($"fs-err-{mark}");
        }
        finally
        {
            AppLog.DetachFileSink(); // flush-and-stop: everything enqueued is on disk when this returns.
        }

        var path = Path.Combine(dir, $"idnet-{DateTime.UtcNow:yyyyMMdd}.log"); // the core sink's UTC-day naming under our prefix.
        Assert.True(File.Exists(path), $"expected day file {path} after attach + dispose-flush");
        var text = File.ReadAllText(path);

        foreach (var msg in new[] { $"fs-info-{mark}", $"fs-warn-{mark}", $"fs-err-{mark}" })
        {
            Assert.Contains(EntriesFor(msg).Render(), text); // the canonical `[ts] [level] message` line, exactly as LogEntry renders it.
        }

        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void Console_Minimum_Info_Keeps_Debug_Off_Stderr_But_In_Ring_And_File_At_The_Default_Level()
    {
        Assert.Equal(LogLevel.Debug, AppLog.MinimumLevel); // default while stabilizing (no --log-level / IDNET_LOG_LEVEL in tests).
        var dir = Path.Combine(Path.GetTempPath(), "idnet-sink-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();
        var capture = new StringWriter();
        var originalErr = Console.Error;

        AppLog.AttachFileSink(dir);
        try
        {
            Console.SetError(capture); // foreign stderr lines from parallel classes are filtered out by the GUID marker below.
            AppLog.Debug($"cm-debug-{mark}");
            AppLog.Info($"cm-info-{mark}");
        }
        finally
        {
            Console.SetError(originalErr);
            AppLog.DetachFileSink();
        }

        var mirrored = capture.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.Contains(mark, StringComparison.Ordinal)).ToList();
        Assert.Single(mirrored);                                                         // the stderr mirror (journal) keeps info…
        Assert.EndsWith($" cm-info-{mark}", mirrored[0], StringComparison.Ordinal);       // …in the legacy `HH:mm:ss.fff message` form,

        Assert.Equal(LogLevel.Debug, EntriesFor($"cm-debug-{mark}").Level);               // …while debug still lands in the ring
        Assert.Contains(SnapshotLines(), l => l.EndsWith($" cm-debug-{mark}", StringComparison.Ordinal)); // (legacy snapshot too)
        var lines = LogFileReader.Query(dir, AppLog.FilePrefix);
        Assert.Contains(lines, e => e.Message == $"cm-debug-{mark}" && e.Level == LogLevel.Debug);     // …and in the day file.

        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void Level_Switch_At_Info_Drops_Debug_From_Ring_And_File()
    {
        // Only debug is filtered here, and no production code logs at debug yet — parallel classes counting info lines are unaffected.
        var dir = Path.Combine(Path.GetTempPath(), "idnet-sink-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();

        AppLog.MinimumLevel = LogLevel.Info; // what `--log-level info` / IDNET_LOG_LEVEL=info sets at start-up (ClientHost).
        AppLog.AttachFileSink(dir);
        try
        {
            AppLog.Debug($"ls-debug-{mark}");
            AppLog.Info($"ls-info-{mark}");
        }
        finally
        {
            AppLog.MinimumLevel = LogLevel.Debug;
            AppLog.DetachFileSink();
        }

        Assert.DoesNotContain(AppLog.Entries(), e => e.Message == $"ls-debug-{mark}");                 // not in the ring / UI…
        Assert.Equal(LogLevel.Info, EntriesFor($"ls-info-{mark}").Level);
        var messages = LogFileReader.Query(dir, AppLog.FilePrefix).Select(e => e.Message).Where(m => m.Contains(mark, StringComparison.Ordinal));
        Assert.Equal([$"ls-info-{mark}"], messages);                                                    // …and not in the file.

        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void Unattached_AppLog_Writes_No_Files_And_Keeps_Buffer_Behavior()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idnet-nosink-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();

        AppLog.AttachFileSink(dir); // prove the pipeline works once, then detach and show later lines never reach disk…
        try
        {
            AppLog.Info($"ns-pre-{mark}");
        }
        finally
        {
            AppLog.DetachFileSink();
        }

        var path = Path.Combine(dir, $"idnet-{DateTime.UtcNow:yyyyMMdd}.log");
        Assert.Contains(EntriesFor($"ns-pre-{mark}").Render(), File.ReadAllText(path)); // the attached line landed.

        AppLog.Info($"ns-post-{mark}");  // …and it does not: an unattached AppLog only touches buffer + stderr, exactly as before files existed (the Android path).

        Assert.DoesNotContain("ns-post", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(dir)); // still just the one day file — nothing opened or created while detached.

        var snapshot = SnapshotLines();
        Assert.Contains(snapshot, l => l.EndsWith($" ns-post-{mark}", StringComparison.Ordinal)); // buffer kept it (legacy format).

        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void Reattach_Flushes_The_Previous_Sink_And_Routes_New_Lines_To_The_New_Directory()
    {
        var dirA = Path.Combine(Path.GetTempPath(), "idnet-sinka-" + Guid.NewGuid().ToString("N"));
        var dirB = Path.Combine(Path.GetTempPath(), "idnet-sinkb-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();

        AppLog.AttachFileSink(dirA);
        AppLog.Info($"ra-{mark}");
        try
        {
            AppLog.AttachFileSink(dirB); // re-attach flushes and disposes A's sink first; from here writes go to B only.

            var text = File.ReadAllText(Path.Combine(dirA, $"idnet-{DateTime.UtcNow:yyyyMMdd}.log"));
            Assert.Contains(EntriesFor($"ra-{mark}").Render(), text); // the A-era line made it through dispose-flush…
        }
        finally
        {
            AppLog.Info($"rb-{mark}"); // still attached (to B) until the detach below.
        }

        var pathA = Path.Combine(dirA, $"idnet-{DateTime.UtcNow:yyyyMMdd}.log");
        AppLog.DetachFileSink();                                       // flush B so its file is complete for both final assertions…
        Assert.DoesNotContain("rb-" + mark, File.ReadAllText(pathA));  // …and the B-era line never bled back into A.

        Assert.Contains(EntriesFor($"rb-{mark}").Render(), File.ReadAllText(Path.Combine(dirB, $"idnet-{DateTime.UtcNow:yyyyMMdd}.log")));

        Directory.Delete(dirA, recursive: true);
        Directory.Delete(dirB, recursive: true);
    }

    // ---- GET /api/logs --------------------------------------------------------------------------------------

    [Fact]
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

    [Fact]
    public async Task Logs_Endpoint_Level_And_Q_Filter_Merge_Buffer_And_Files_Deduping()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idnet-q-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();

        AppLog.AttachFileSink(dir); // the endpoint reads exactly this directory (AppLog.LogDirectory).
        try
        {
            AppLog.Info($"mq-info-{mark}");
            AppLog.Warn($"mq-warn-{mark}");
            AppLog.Error($"mq-err-{mark}");

            using var doc = JsonDocument.Parse(await BodyAsync("/api/logs?level=warn&q=-" + mark)); // floor: warn matches warn+error.
            var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
            Assert.Equal(2, entries.Count);                                    // the two matching levels only — each exactly once despite living in BOTH buffer and file (dedup).
            Assert.Equal(new[] { "warn", "error" }, entries.Select(e => e.GetProperty("level").GetString())); // chronological: warn before error.
            Assert.All(entries, e => Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", e.GetProperty("tsUtc").GetString()!));

            using var docQ = JsonDocument.Parse(await BodyAsync("/api/logs?q=mq-info-" + mark)); // no level → everything matching q, incl. Info (file copy deduped against the buffer entry).
            Assert.Single(docQ.RootElement.GetProperty("entries").EnumerateArray());

            using var docE = JsonDocument.Parse(await BodyAsync("/api/logs?level=error&q=-" + mark)); // floor error → only the err line.
            var errs = docE.RootElement.GetProperty("entries").EnumerateArray().ToList();
            Assert.Single(errs);
            Assert.Equal($"mq-err-{mark}", errs[0].GetProperty("message").GetString());
        }
        finally
        {
            AppLog.DetachFileSink();
        }

        Directory.Delete(dir, recursive: true);
    }

    [Fact]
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

        var inverted = await GetAsync($"/api/logs?q=win-{mark}&from={ApiIso(now)}&to={ApiIso(now.AddMinutes(-1))}"); // to < from → 200 with an empty list (the reader's documented behavior).
        Assert.Equal(HttpStatusCode.OK, inverted.StatusCode);
    }

    [Fact]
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

    [Fact]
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

    [Fact]
    public async Task Logs_Endpoint_Levels_Is_A_Set_And_Wins_Over_The_Floor()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idnet-lv-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();
        AppLog.AttachFileSink(dir); // the endpoint reads exactly this directory (AppLog.LogDirectory).
        try
        {
            WriteDayFile(dir, DateTime.UtcNow.Date.AddDays(-1),
                RawLine(OnYesterday(10), LogLevel.Info, $"a-{mark}"),
                RawLine(OnYesterday(11), LogLevel.Warn, $"b-{mark}"),
                RawLine(OnYesterday(12), LogLevel.Error, $"c-{mark}"));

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
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode); // unknown/empty tokens → 400 before any file IO.
                using var err = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Contains("bad 'levels'", err.RootElement.GetProperty("error").GetString());
            }
        }
        finally
        {
            AppLog.DetachFileSink();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Logs_Endpoint_Debug_Level_Flows_Through_Floor_Set_And_400_Text()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idnet-dbg-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();
        AppLog.AttachFileSink(dir); // the endpoint reads exactly this directory (AppLog.LogDirectory).
        try
        {
            WriteDayFile(dir, DateTime.UtcNow.Date.AddDays(-1),
                RawLine(OnYesterday(9), LogLevel.Debug, $"d-{mark}"),
                RawLine(OnYesterday(10), LogLevel.Info, $"i-{mark}"),
                RawLine(OnYesterday(12), LogLevel.Error, $"e-{mark}"));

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
            AppLog.DetachFileSink();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Logs_Endpoint_Qnot_Ci_Re_Filter_Messages_And_Bad_Regex_Is_400()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idnet-tx-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();
        AppLog.AttachFileSink(dir);
        try
        {
            WriteDayFile(dir, DateTime.UtcNow.Date.AddDays(-1),
                RawLine(OnYesterday(10), LogLevel.Info, $"Ax-{mark}"),
                RawLine(OnYesterday(11), LogLevel.Info, $"ax-{mark}"),
                RawLine(OnYesterday(12), LogLevel.Info, $"skipme-{mark}"),
                RawLine(OnYesterday(13), LogLevel.Warn, $"keepit-{mark}"));

            Assert.Equal([$"Ax-{mark}", $"ax-{mark}", $"skipme-{mark}"], Messages(await GetDocAsync($"/api/logs?q={mark}&qnot=keepit-"))); // exclusion alone alongside q.
            Assert.Equal([$"Ax-{mark}", $"ax-{mark}"], Messages(await GetDocAsync($"/api/logs?ci=1&q=ax-{mark}"))); // ci relaxes the ordinal default…
            Assert.Equal([$"ax-{mark}"], Messages(await GetDocAsync($"/api/logs?q=ax-{mark}"))); // …which stays case-sensitive without it.
            Assert.Equal([$"Ax-{mark}", $"ax-{mark}"], Messages(await GetDocAsync($"/api/logs?re=1&q={Uri.EscapeDataString("^(Ax|ax)-")}"))); // anchors/alternation over the raw message text only…
            Assert.Empty(Messages(await GetDocAsync("/api/logs?re=1&q=%5C%5B%5Cd%7B4%7D-"))); // `\\[\\d{4}-` hits EVERY rendered line's `[2026-` timestamp — and must match nothing: the pattern never sees the prefix.

            var bad = await GetAsync($"/api/logs?re=1&q={Uri.EscapeDataString("(unclosed")}");
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode); // validation runs before any file IO beyond day-file selection.
            using var err = JsonDocument.Parse(await bad.Content.ReadAsStringAsync());
            Assert.Contains("invalid regular expression", err.RootElement.GetProperty("error").GetString());
        }
        finally
        {
            AppLog.DetachFileSink();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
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
        Assert.Contains("bad 'cursor'", await Assert400Async($"/api/logs?sort=newest&cursor={Uri.EscapeDataString(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("20261301:5")))}")); // month 13 — shape-checked like the reader decodes it.
        Assert.Contains("bad 'cursor'", await Assert400Async($"/api/logs?sort=newest&cursor={Uri.EscapeDataString(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("20261019:-2")))}")); // only -1 is legal-negative.
        Assert.Contains("only valid with sort=newest", await Assert400Async($"/api/logs?cursor={Uri.EscapeDataString(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("20261019:-1")))}"));
        Assert.Contains("bad 'limit'", await Assert400Async("/api/logs?limit=abc"));
        Assert.Contains("bad 'limit'", await Assert400Async("/api/logs?limit=0"));
        Assert.Contains("bad 'sort'", await Assert400Async("/api/logs?sort=latest"));

        using var clamped = await GetDocAsync("/api/logs?q=nosuchmarker-" + Mark() + "&limit=99999"); // over-cap limits clamp silently, they never error.
        Assert.Empty(clamped.RootElement.GetProperty("entries").EnumerateArray());
    }

    [Fact]
    public async Task Logs_Endpoint_Newest_Pages_Backward_Without_Dupes_Gaps_While_Appending_Midwalk()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idnet-pg-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();
        PointLogDirectoryAt(dir); // directory only, NO live writer: the raw file below owns today, and the mid-walk append must never race a foreign line's flush for the file handle.
        try
        {
            var today = DateTime.UtcNow.Date;
            const int total = 50;
            var seeded = new string[total];
            for (var i = 0; i < total; i++)
            {
                seeded[i] = RawLine(today.AddSeconds(i + 1), LogLevel.Info, $"{mark}-pg{i:D2}"); // oldest first on disk, all inside "today".
            }

            WriteDayFile(dir, today, seeded);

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
                    File.AppendAllLines( // an append lands BETWEEN pages and matches q — by design invisible to every older page (it sits above the issued cursor).
                        Path.Combine(dir, $"idnet-{today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)}.log"),
                        [RawLine(today.AddSeconds(total + 60), LogLevel.Info, $"{mark}-pglate")]); // collection expression → the IEnumerable<string> overload.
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
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Logs_Endpoint_Newest_Ring_Entry_Lands_Once_On_First_Page_Now_And_Never_On_Cursor_Pages()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idnet-rm-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();
        var today = DateTime.UtcNow.Date;
        WriteDayFile(dir, today, // BEFORE attaching: once the writer holds today's file, this append could hit a sharing violation.
            RawLine(new DateTime(today.Ticks + TimeSpan.TicksPerSecond, DateTimeKind.Utc), LogLevel.Info, $"diskold-{mark}"),
            RawLine(new DateTime(today.Ticks + 2 * TimeSpan.TicksPerSecond, DateTimeKind.Utc), LogLevel.Info, $"disknew-{mark}")); // timestamps at the day's start so any real-time ring entry is strictly newer.
        AppLog.AttachFileSink(dir);
        try
        {
            AppLog.Info($"livehead-{mark}"); // in the ring now, in the file once the sink flushes — dedupe must collapse both worlds to ONE occurrence.

            using var first = await GetDocAsync($"/api/logs?q={mark}&sort=newest&limit=1"); // limit=1 keeps pages small enough that disknew lands on page 1 OR 2 depending purely on when the async flush hits disk — both are legal, the invariants below are what matter.
            var firstMessages = Messages(first);
            Assert.Contains($"livehead-{mark}", firstMessages); // head-side merge puts the live line on the first page whose window reaches now…
            Assert.Equal(1, firstMessages.Count(m => m == $"livehead-{mark}")); // …exactly once even though it may ALSO already be flushed into the file.
            Assert.True(first.RootElement.TryGetProperty("nextCursor", out var nc)); // older content exists below this window…
            var cursor = nc.GetString()!;

            using var second = await GetDocAsync($"/api/logs?q={mark}&sort=newest&limit=5&cursor={Uri.EscapeDataString(cursor)}");
            var secondMessages = Messages(second);
            Assert.DoesNotContain($"livehead-{mark}", secondMessages); // pure-file page: no ring re-merge even though livehead is still buffered…
            Assert.False(second.RootElement.TryGetProperty("nextCursor", out _)); // …and after it the walk is complete (nothing between the two windows).
            var all = firstMessages.Concat(secondMessages);
            Assert.Equal(new[] { $"disknew-{mark}", $"diskold-{mark}", $"livehead-{mark}" }.OrderBy(m => m).ToArray(), all.OrderBy(m => m).ToArray()); // every logical line exactly once across the whole walk — no dupes from the double source, no gaps at the live edge.
        }
        finally
        {
            AppLog.DetachFileSink();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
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

    [Fact]
    public async Task Logs_Endpoint_Missing_Log_Directory_Answers_Ring_Only()
    {
        // Android posture: no sink files ever — point LogDirectory at a directory that does not exist and keep AppLog buffer-only.
        var dir = Path.Combine(Path.GetTempPath(), "idnet-gone-" + Guid.NewGuid().ToString("N"));
        AppLog.AttachFileSink(dir);
        AppLog.DetachFileSink();
        try { Directory.Delete(dir, recursive: true); } catch (DirectoryNotFoundException) { /* already gone — that is exactly the state we want */ }
        Assert.False(Directory.Exists(dir));

        var mark = Mark();
        AppLog.Info($"ro-{mark}"); // buffered with nowhere to flush.

        using var oldest = await GetDocAsync($"/api/logs?q=ro-{mark}"); // filtered forward path: empty file part, ring entry served.
        Assert.Equal([$"ro-{mark}"], Messages(oldest));

        using var newest = await GetDocAsync($"/api/logs?q=ro-{mark}&sort=newest"); // paged newest path over the missing dir: ring-only head answer.
        Assert.Equal([$"ro-{mark}"], Messages(newest));
        Assert.False(newest.RootElement.GetProperty("truncated").GetBoolean());
        Assert.False(newest.RootElement.TryGetProperty("nextCursor", out _));
    }

    [Fact]
    public async Task Logs_Endpoint_Download_Streams_Filtered_Rendered_Lines_And_Requires_Auth()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idnet-dl-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();
        PointLogDirectoryAt(dir); // no live writer: today's hand-written file below must not race a foreign line's flush.
        try
        {
            var yesterday = DateTime.UtcNow.Date.AddDays(-1);
            WriteDayFile(dir, yesterday,
                RawLine(OnYesterday(10), LogLevel.Info, $"dl-y-info-{mark}"),
                RawLine(OnYesterday(11), LogLevel.Warn, $"dl-y-warn-{mark}"));
            WriteDayFile(dir, DateTime.UtcNow.Date,
                RawLine(new DateTime(DateTime.UtcNow.Date.Ticks + 8 * TimeSpan.TicksPerHour, DateTimeKind.Utc), LogLevel.Error, $"dl-t-error-{mark}"),
                RawLine(new DateTime(DateTime.UtcNow.Date.Ticks + 9 * TimeSpan.TicksPerHour, DateTimeKind.Utc), LogLevel.Info, $"dl-t-info-{mark}"));

            string[] warnLines;
            using (var res = await GetAsync($"/api/logs/download?level=warn&q={mark}"))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.Equal("text/plain; charset=utf-8", res.Content.Headers.ContentType?.ToString());
                var disposition = res.Content.Headers.ContentDisposition!.ToString();
                Assert.Matches("""^attachment; filename="idnet-client-\d{8}T\d{6}Z\.log"$""", disposition); // attachment + client-prefixed utcstamp filename per the contract.
                warnLines = (await res.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries); // LF-rendered canonical lines…
            }

            Assert.Equal(2, warnLines.Length); // floor warn over both day files: exactly the warn + error lines…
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
            Directory.Delete(dir, recursive: true);
        }

        using var anon = await GetAsync("/api/logs/download", authed: false);
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        using var err = JsonDocument.Parse(await anon.Content.ReadAsStringAsync());
        Assert.Equal("unauthorized", err.RootElement.GetProperty("error").GetString()); // filters never bypass auth — it runs first.
    }

    // ---- helpers -----------------------------------------------------------------------------------------------

    private async Task<string> BodyAsync(string path)
    {
        var res = await GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadAsStringAsync();
    }

    private async Task<HttpResponseMessage> GetAsync(string path, bool authed = true)
    {
        if (_http is null)
        {
            _app = new DesktopApp(_profilesPath, accessRulesPath: _profilesPath + "-rules", routingPath: _profilesPath + "-routing"); // temp paths — keep the test off ~/.config/idnet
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

    // ---- phase 2 helpers (mirroring LogsWebApiTests' raw-seeding kit against the client's `idnet` prefix) --------------------------

    /// <summary>An exact UTC instant on yesterday's day-file date.</summary>
    private static DateTime OnYesterday(int h, int mi = 0, int s = 0, int ms = 0) =>
        DateTime.UtcNow.Date.AddDays(-1).AddHours(h).AddMinutes(mi).AddSeconds(s).AddMilliseconds(ms); // `.Date` yields Kind=Utc and Add* preserve it.

    private static string RawLine(DateTime utcMs, LogLevel level, string message) =>
        $"[{ApiIso(utcMs)}] [{LevelToken(level)}] {message}"; // task 01's canonical line format; the reader parses it verbatim.

    private static string LevelToken(LogLevel level) => level switch
    {
        LogLevel.Debug => "debug",
        LogLevel.Info => "info",
        LogLevel.Warn => "warn",
        _ => "error",
    };

    /// <summary>Points AppLog.LogDirectory (what /api/logs reads) at <paramref name="dir"/> WITHOUT leaving a writer attached —
    /// attach sets the directory seam, the immediate detach closes the writer before any line can open a day file there.</summary>
    private static void PointLogDirectoryAt(string dir)
    {
        AppLog.AttachFileSink(dir);
        AppLog.DetachFileSink();
    }

    /// <summary>Appends raw canonical lines to `<dir>/idnet-<day>.log` — safe for any day the sink's writer never appends within the test
    /// beyond foreign parallel-class flushes, which never carry this test's GUID marker and thus never match its queries.</summary>
    private static void WriteDayFile(string dir, DateTime dayUtc, params string[] lines)
    {
        Directory.CreateDirectory(dir);
        File.AppendAllLines(Path.Combine(dir, $"idnet-{dayUtc.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)}.log"), lines);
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
