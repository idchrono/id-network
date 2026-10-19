using System.Globalization;
using System.Net;
using IdNet.Core.Coordination;
using IdNet.Core.Logging;
using IdNet.Server.Logging;
using IdNet.Server.Web;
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
/// enums are never paths and `q` is only ever an in-memory substring, so no param can steer file IO outside ServerLog.LogDirectory (the
/// reader opens nothing but `<prefix>-YYYYMMDD.log` names inside it); truncated flagging past the newest-500 window; and the ring-only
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

    public LogsWebApiTests() => ServerLog.ResetForTests(); // clean ring/sink/dir even if a previous test died mid-swap.

    public Task InitializeAsync()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-logsweb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_dataDir, "networks.json"), """{"networks":[]}"""); // same boot fixture shape as BackupWebApiTests.
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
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

    // ---- raw day-file seeding (task 01's canonical line format; the reader parses it verbatim) ----------

    private static DateTime Ms(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    private static string Iso(DateTime utcMs) =>
        utcMs.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture); // canonical form; also the wire tsUtc format.

    private static string LevelToken(LogLevel level) => level switch
    {
        LogLevel.Info => "info",
        LogLevel.Warn => "warn",
        _ => "error",
    };

    private static string Line(DateTime utcMs, LogLevel level, string message) => $"[{Iso(utcMs)}] [{LevelToken(level)}] {message}";

    /// <summary>Appends raw canonical lines to `<dataDir>/logs/server-<day>.log`. Safe for any day the sink's writer never appends —
    /// today included as long as no ServerLog call was made in that test (the writer opens its own file lazily on first append).</summary>
    private void WriteDayFile(DateTime dayUtc, params string[] lines)
    {
        var dir = Path.Combine(_dataDir, "logs");
        Directory.CreateDirectory(dir);
        File.AppendAllLines(Path.Combine(dir, $"server-{dayUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log"), lines);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "the sink flush never landed within the wait window");
            await Task.Delay(10);
        }
    }

    private static string[] Messages(System.Text.Json.JsonDocument doc) =>
        doc.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).ToArray();

    // ---- auth (exactly like every other /api route) -----------------------------------------------------

    [Fact]
    public async Task Get_Without_A_Token_Is_401()
    {
        using var res = await _http.GetAsync("/api/logs");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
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

    [Fact]
    public async Task Query_Token_Fallback_Works_Like_The_Sse_Routes()
    {
        using var res = await _http.GetAsync($"/api/logs?token={Token}"); // ApiResults.Authorized's documented EventSource fallback.
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    // ---- default view: live ring + today's file tail ------------------------------------------------------

    [Fact]
    public async Task No_Params_Merges_Ring_And_Today_File_Deduping_Lines_Present_In_Both()
    {
        ServerLog.Initialize(_dataDir);
        var mark = Guid.NewGuid().ToString("N")[..8];

        // A line only in the file (raw, written before any sink append so today's handle is still free)...
        WriteDayFile(DateTime.UtcNow.Date, Line(Ms(DateTime.UtcNow.AddSeconds(-30)), LogLevel.Info, $"fileonly-{mark}"));
        // ... and one that lands in BOTH sources: the ring immediately, today's file once the async sink flushes it.
        ServerLog.Info($"dup-{mark}");
        var todayPath = Path.Combine(_dataDir, "logs", $"server-{DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");
        await WaitUntilAsync(() => File.ReadAllText(todayPath).Contains($"dup-{mark}", StringComparison.Ordinal));

        using var doc = await GetAsync("/api/logs");
        Assert.False(doc.RootElement.GetProperty("truncated").GetBoolean()); // far below the newest-window cap.
        var messages = Messages(doc);
        Assert.Contains($"fileonly-{mark}", messages); // file source feeds the default view...
        Assert.Equal(1, messages.Count(m => m == $"dup-{mark}")); // ...and ring+file copies of one line collapse to a single entry (exact ts+level+message key).

        // Wire shape pinned for tasks 06/07: canonical ms-UTC timestamp string + lowercase level token.
        var dup = doc.RootElement.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("message").GetString() == $"dup-{mark}");
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", dup.GetProperty("tsUtc").GetString());
        Assert.Equal("info", dup.GetProperty("level").GetString());
    }

    [Fact]
    public async Task Default_View_Serves_The_Newest_Window_And_Flags_Truncation()
    {
        ServerLog.Initialize(_dataDir); // sink attached (so LogDirectory is set) but never written — the raw file below owns today.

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

    [Fact]
    public async Task Before_Initialize_Answers_Ring_Only_Without_Touching_A_Directory()
    {
        // No ServerLog.Initialize in this test: LogDirectory is null — the endpoint must still answer from the (empty) ring, never open a dir.
        using var plain = await GetAsync("/api/logs");
        Assert.Empty(plain.RootElement.GetProperty("entries").EnumerateArray());
        Assert.False(plain.RootElement.GetProperty("truncated").GetBoolean());

        ServerLog.Warn("ring-only-warn"); // buffered with nowhere to flush — still served live, and filtered from the ring.
        using var filtered = await GetAsync("/api/logs?level=warn&q=ring-only");
        Assert.Equal(["ring-only-warn"], Messages(filtered));
    }

    // ---- filters: window / level floor / substring --------------------------------------------------------

    private static DateTime On(DateTime day, int h, int mi = 0, int s = 0, int ms = 0) =>
        new(day.Year, day.Month, day.Day, h, mi, s, ms, DateTimeKind.Utc); // an exact UTC instant on a given (day-file) date.

    [Fact]
    public async Task From_To_Are_Inclusive_And_Span_Day_Files()
    {
        ServerLog.Initialize(_dataDir); // dir set; sink never writes (no logging calls) so both day files stay raw-owned.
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

        // Traversal-shaped garbage: parsed as a DATE/ENUM (never a path) → 400; `q` is only ever an in-memory substring. The logs dir comes
        // solely from ServerLog.LogDirectory and the reader opens nothing but `<prefix>-YYYYMMDD.log` names inside it — no param can steer IO out.
        Assert.Contains("bad 'from'", await Assert400Async($"/api/logs?from={Uri.EscapeDataString("../../etc/passwd")}"));
        Assert.Contains("bad 'level'", await Assert400Async($"/api/logs?level={Uri.EscapeDataString("../warn")}"));

        using (var q = await GetAsync($"/api/logs?q={Uri.EscapeDataString("../../../../etc/passwd")}")) // valid filter shape: matches nothing, opens nothing outside.
        {
            Assert.Empty(q.RootElement.GetProperty("entries").EnumerateArray());
        }

        using var after = await GetAsync("/api/logs?level=info"); // server still healthy and serving afterwards — no crash on any of the above.
        Assert.Equal(["healthy-line"], Messages(after));
    }

    // Stubs: the logs tests only need the registry for auth plumbing; the admin surfaces are never hit.
    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, bool stealth, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }
}
