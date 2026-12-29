using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using IdNet.Core.Coordination;
using IdNet.Core.Logging;
using IdNet.Server.Logging;
using IdNet.Server.Web;
using IdNet.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>POST /api/logs/clean + GET /api/logs/archive over real HTTP (plan sqlite-storage-and-server-dashboard task 06), following the
/// LogsWebApiTests harness: temp data dir, ServerLog.Initialize attaching a SqliteLogStore, and seeding through an own store instance at
/// `<dataDir>/idnet.db` (the SQLite counterpart of raw day-file writes). Clean removes ONLY rows strictly older than 7 days and reports
/// {olderThanDays, deleted, oldestUtc, newestUtc} for what WAS deleted — nulls/omitted when nothing matched, zero answer with no store
/// attached. Archive answers application/gzip as logs-&lt;stamp&gt;.log.gz and gunzips to canonical rendered lines matching window+filters
/// (byte-identical to what GET /api/logs renders for the same query), empty ranges yielding valid empty gzip. Shares
/// [Collection("server-log")] for the process-wide ServerLog static.</summary>
[Collection("server-log")] // process-wide ServerLog state (ring/store attach) — serialized against every other class touching it
public class LogCleanArchiveWebApiTests : IAsyncLifetime
{
    private const string Token = "clean-archive-test-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private string _dataDir = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;
    private SqliteLogStore? _seed; // lazily opened on first seeding call so tests that never seed never create the DB file.

    public LogCleanArchiveWebApiTests()
    {
        ServerLog.ResetForTests();
        ServerLog.MinimumLevel = LogLevel.Debug; // spec #236 moved the default floor to warn — these fixtures log at Info.
    }

    public ValueTask InitializeAsync()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-clnarc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        ServerLog.ResetForTests(); // detach store + clear ring for every later suite.
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private HttpRequestMessage Req(HttpMethod m, string path) =>
        new(m, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        };

    // ---- seeding helpers (same canonical-line discipline as LogsWebApiTests) ---------------------------------------------

    private static DateTime Ms(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    private static string Iso(DateTime utcMs) => utcMs.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string LevelToken(LogLevel level) => level switch
    {
        LogLevel.Debug => "debug",
        LogLevel.Info => "info",
        LogLevel.Warn => "warn",
        _ => "error",
    };

    private static string Line(DateTime utcMs, LogLevel level, string message) => $"[{Iso(utcMs)}] [{LevelToken(level)}] {message}";

    /// <summary>Seeds persisted rows by parsing each canonical line back and inserting through an own SqliteLogStore over the SAME file the
    /// endpoint reads (WAL + per-op commits make them immediately visible). Call AFTER ServerLog.Initialize so the store-open retention
    /// prune has already run and cannot eat the deliberately-old rows.</summary>
    private void Seed(params LogEntry[] entries)
    {
        var seed = _seed ??= new SqliteLogStore(Path.Combine(_dataDir, "idnet.db"));
        foreach (var e in entries)
        {
            seed.Write(e);
        }
    }

    private static LogEntry EntryAt(DateTime utcMs, LogLevel level, string message) => new(Ms(utcMs), level, message);

    // ---- POST /api/logs/clean ------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Clean_Requires_Auth_Like_Every_Route()
    {
        using var anon = await _http.PostAsync("/api/logs/clean", content: null);
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);

        using var bad = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/logs/clean?token=nope")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "also-wrong") },
        });
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Clean_Removes_Only_Rows_Older_Than_Seven_Days_And_Reports_Deleted_Range()
    {
        ServerLog.Initialize(_dataDir); // store attached first — the seeded old rows below must survive its open-time prune.
        var t10 = Ms(DateTime.UtcNow.AddDays(-10));
        var t9 = Ms(DateTime.UtcNow.AddDays(-9).AddHours(3));
        var t6 = Ms(DateTime.UtcNow.AddDays(-6));
        Seed(
            EntryAt(t10, LogLevel.Info, "clean-old-a"),   // doomed: 10 days back…
            EntryAt(t9, LogLevel.Warn, "clean-old-b"),    // …and 9 days back — these two are exactly what gets deleted.
            EntryAt(t6, LogLevel.Error, "clean-keep"));   // 6 days back: inside retention, must survive every clean.

        using (var res = await _http.SendAsync(Req(HttpMethod.Post, "/api/logs/clean")))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(7, root.GetProperty("olderThanDays").GetInt32());
            Assert.Equal(2, root.GetProperty("deleted").GetInt32());                                  // only the >7d rows went…
            Assert.Equal(Iso(t10), root.GetProperty("oldestUtc").GetString());                        // …and the reported range is THEIRS,
            Assert.Equal(Iso(t9), root.GetProperty("newestUtc").GetString());                         // captured before the delete ran.
            Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", root.GetProperty("oldestUtc").GetString()); // canonical wire form.
        }

        // The store now answers exactly the retained row for a filtered query spanning everything.
        using (var afterRaw = await _http.SendAsync(Req(HttpMethod.Get, "/api/logs?q=clean-")))
        using (var after = System.Text.Json.JsonDocument.Parse(await afterRaw.Content.ReadAsStringAsync()))
        {
            var messages = after.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).ToArray();
            Assert.Equal(["clean-keep"], messages); // old-a/old-b gone from storage; the 6-day-old row untouched.
        }

        // Second clean: nothing left to remove → zero answer with null bounds (WhenWritingNull omits them).
        using (var res2 = await _http.SendAsync(Req(HttpMethod.Post, "/api/logs/clean")))
        {
            Assert.Equal(HttpStatusCode.OK, res2.StatusCode);
            using var doc2 = System.Text.Json.JsonDocument.Parse(await res2.Content.ReadAsStringAsync());
            Assert.Equal(7, doc2.RootElement.GetProperty("olderThanDays").GetInt32());
            Assert.Equal(0, doc2.RootElement.GetProperty("deleted").GetInt32());
            Assert.False(doc2.RootElement.TryGetProperty("oldestUtc", out _)); // "nulls when nothing matched" — omitted per the API's WhenWritingNull contract…
            Assert.False(doc2.RootElement.TryGetProperty("newestUtc", out _)); // …like nextCursor on legacy /api/logs answers.
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Clean_Without_A_Store_Answers_Zero_Not_Error()
    {
        // No ServerLog.Initialize in this test: Store is null (ring-only host) — clean must still answer its shape over the ring-only truth.
        using var res = await _http.SendAsync(Req(HttpMethod.Post, "/api/logs/clean"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(7, doc.RootElement.GetProperty("olderThanDays").GetInt32());
        Assert.Equal(0, doc.RootElement.GetProperty("deleted").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("oldestUtc", out _));
        Assert.False(File.Exists(Path.Combine(_dataDir, "idnet.db"))); // answering created no storage at all.
    }

    // ---- GET /api/logs/archive -------------------------------------------------------------------------------------------

    private static string Gunzip(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var gz = new GZipStream(ms, CompressionMode.Decompress); // throws on anything that is not a valid gzip stream — validity proven by reading it whole.
        using var sr = new StreamReader(gz, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Archive_Requires_Auth_Like_Every_Route()
    {
        using var anon = await _http.GetAsync("/api/logs/archive");
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);

        using var badToken = await _http.GetAsync($"/api/logs/archive?token=nope&level=info&q=x");
        Assert.Equal(HttpStatusCode.Unauthorized, badToken.StatusCode); // filters never bypass auth — it runs first.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Archive_Gunzips_To_Canonical_Lines_Matching_Window_And_Filters()
    {
        ServerLog.Initialize(_dataDir);
        var yesterday = DateTime.UtcNow.Date.AddDays(-1);
        var today = DateTime.UtcNow.Date;
        LogEntry At(DateTime day, int h, LogLevel lv, string msg) => EntryAt(new DateTime(day.Year, day.Month, day.Day, h, 0, 0, DateTimeKind.Utc), lv, msg);
        Seed(
            At(yesterday, 10, LogLevel.Info, "a-y-info"),
            At(yesterday, 11, LogLevel.Warn, "b-y-warn"),
            At(today, 8, LogLevel.Error, "c-t-error"),
            At(today, 9, LogLevel.Info, "d-t-info"));
        var liveMark = $"e-live-{Guid.NewGuid():N}";
        ServerLog.Info(liveMark); // ring-only right now: the archive merges live lines exactly like /download does…

        byte[] bytes;
        using (var res = await _http.SendAsync(Req(HttpMethod.Get, "/api/logs/archive?level=warn")))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("application/gzip", res.Content.Headers.ContentType?.ToString());
            Assert.Matches("""^attachment; filename="logs-\d{8}T\d{6}Z\.log\.gz"$""", res.Content.Headers.ContentDisposition!.ToString());
            bytes = await res.Content.ReadAsByteArrayAsync();
        }

        var warnLines = Gunzip(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries); // valid gzip proven by reading it whole.
        Assert.Equal(2, warnLines.Length); // floor warn over both days: exactly the warn + error rows, chronological…
        Assert.EndsWith("] [warn] b-y-warn", warnLines[0], StringComparison.Ordinal);      // …each line byte-for-byte LogEntry.Render().
        Assert.EndsWith("] [error] c-t-error", warnLines[1], StringComparison.Ordinal);

        using (var unfiltered = await _http.SendAsync(Req(HttpMethod.Get, "/api/logs/archive"))) // no filters → everything retained, live ring line included…
        {
            var all = Gunzip(await unfiltered.Content.ReadAsByteArrayAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Contains(all, l => l.EndsWith(liveMark, StringComparison.Ordinal) && l.Contains("] [info] ", StringComparison.Ordinal)); // merged from the ring without any flush wait.
            Assert.Equal(5, all.Length);                                                                                                     // 4 seeded + 1 live, in one chronology.
        }

        // Parity with the query route for ONE filter set — the archive carries exactly what GET /api/logs renders (same shared writer).
        using (var combinedRaw = await _http.SendAsync(Req(HttpMethod.Get, "/api/logs?level=warn")))
        using (var combined = System.Text.Json.JsonDocument.Parse(await combinedRaw.Content.ReadAsStringAsync()))
        using (var ares = await _http.SendAsync(Req(HttpMethod.Get, "/api/logs/archive?level=warn")))
        {
            var renderedQuery = combined.RootElement.GetProperty("entries").EnumerateArray()
                .Select(e => $"[{e.GetProperty("tsUtc").GetString()}] [{e.GetProperty("level").GetString()}] {e.GetProperty("message").GetString()}")
                .ToArray();
            Assert.Equal(renderedQuery, Gunzip(await ares.Content.ReadAsByteArrayAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Archive_Honors_Inclusive_Window_Boundaries_And_Text_Filters()
    {
        ServerLog.Initialize(_dataDir);
        var yesterday = DateTime.UtcNow.Date.AddDays(-1);
        var fromTs = new DateTime(yesterday.Year, yesterday.Month, yesterday.Day, 12, 0, 0, 0, DateTimeKind.Utc);
        Seed(
            EntryAt(fromTs.AddMilliseconds(-1), LogLevel.Info, "w-before"), // one ms under `from` — must fall out of the windowed call.
            EntryAt(fromTs, LogLevel.Warn, "w-from"),                       // exactly `from` — inclusive…
            EntryAt(Ms(DateTime.UtcNow), LogLevel.Error, "w-ci-KEEP"));     // now: inside every window below.

        async Task<string[]> LinesAsync(string query)
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Get, query));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return Gunzip(await res.Content.ReadAsByteArrayAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        var win = await LinesAsync($"/api/logs/archive?from={Iso(fromTs)}"); // no upper bound → w-from + the now-row; w-before is one ms outside.
        Assert.DoesNotContain(win, l => l.Contains("w-before", StringComparison.Ordinal));
        Assert.Equal(2, win.Length);
        Assert.EndsWith("] [warn] w-from", win[0], StringComparison.Ordinal);
        Assert.EndsWith("] [error] w-ci-KEEP", win[1], StringComparison.Ordinal);

        var txt = await LinesAsync($"/api/logs/archive?q=w-&qnot={Uri.EscapeDataString("before")}"); // full range (no window): q substring hits all three, ordinal qnot drops only w-before.
        Assert.Equal(2, txt.Length);
        Assert.EndsWith("] [warn] w-from", txt[0], StringComparison.Ordinal);
        Assert.EndsWith("] [error] w-ci-KEEP", txt[1], StringComparison.Ordinal);

        var ci = await LinesAsync("/api/logs/archive?ci=1&q=W-FROM"); // ci relaxes the ordinal default: matches "w-from"…
        Assert.Single(ci);
        Assert.EndsWith("] [warn] w-from", ci[0], StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Archive_Empty_Range_Yields_Valid_Empty_Gzip()
    {
        ServerLog.Initialize(_dataDir);
        Seed(EntryAt(Ms(DateTime.UtcNow.AddHours(-2)), LogLevel.Info, "er-solo"));

        foreach (var path in new[]
        {
            "/api/logs/archive?from=2020-01-01T00:00:00Z&to=2019-01-01T00:00:00Z", // inverted window → nothing, 200 not an error.
            $"/api/logs/archive?q={Uri.EscapeDataString("no-such-message-anywhere")}", // valid filter matching nothing.
        })
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Get, path));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("", Gunzip(await res.Content.ReadAsByteArrayAsync())); // gunzips cleanly to zero bytes.
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Archive_Bad_Filter_Params_Are_400s_With_Established_Wordings()
    {
        ServerLog.Initialize(_dataDir);
        foreach (var (path, expect) in new[]
        {
            ("/api/logs/archive?from=nonsense", "bad 'from'"),
            ("/api/logs/archive?to=@not-a-time", "bad 'to'"),
            ("/api/logs/archive?level=critical", "bad 'level' — expected debug|info|warn|error"),
            ("/api/logs/archive?levels=debug,trace", "bad 'levels'"),
        })
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Get, path));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Contains(expect, System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        }
    }

    // Stub: the clean/archive tests only need the registry for auth plumbing; the admin surfaces are never hit.
    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }
}
