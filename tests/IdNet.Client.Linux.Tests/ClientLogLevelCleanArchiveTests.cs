using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Web;
using IdNet.Client.Web.Api;
using IdNet.Core.Logging;
using IdNet.Core.Settings;
using IdNet.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>The client-side log-management routes (plan sqlite-storage-and-server-dashboard task 13): GET/PUT /api/logs/level,
/// POST /api/logs/clean and GET /api/logs/archive over real HTTP through the desktop adapter, with shapes/status codes/wordings pinned to
/// the server's task-06 contract (LogLevelWebApiTests + LogCleanArchiveWebApiTests are the reference). Level persistence rides a
/// SettingsStore opened at &lt;configDir&gt;/settings.json — the exact composition ClientHost wires via ClientSettings.OpenDefault — injected
/// on DesktopApp.Settings. Clean prunes ONLY rows strictly older than 7 days and reports {olderThanDays, deleted, oldestUtc, newestUtc}
/// for what WAS deleted; archive gunzips to canonical rendered lines matching window+filters, byte-identical to /download for one query.
/// The no-store posture (Android's ring-only dispatch) is proven twice: over HTTP with a detached store AND by invoking the registry
/// handlers directly against a bare DesktopApp exactly like ApiDispatcher does. [Collection("engine-shared")]: this class flips the
/// process-wide AppLog level switch, LevelSource and store attach — serialized with every other class touching them.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class ClientLogLevelCleanArchiveTests : IAsyncLifetime
{
    private const string Token = "client-mgmt-test-token";

    private readonly string _tmp;
    private readonly string _configDir;
    private readonly DesktopApp _app;
    private ClientWebServer _web = null!;
    private HttpClient _http = null!;
    private SqliteLogStore? _seed; // lazily opened on first seeding call so tests that never seed never create the DB file.

    public ClientLogLevelCleanArchiveTests()
    {
        _tmp = Path.Combine(Path.GetTempPath(), $"idnet-cllog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tmp);
        _configDir = Path.Combine(_tmp, "config");
        _app = TestClientApp.Create(
            profilesPath: Path.Combine(_tmp, "profiles.json"),
            routingPath: Path.Combine(_tmp, "routing.json"),
            updateSettingsPath: Path.Combine(_tmp, "update-settings.json"));
        // The machine settings document exactly where ClientHost opens it (ConfigPaths.File("settings.json")) — here under a temp dir.
        _app.Settings = SettingsStore.Open(ClientSettingsFilePathIn(_configDir));
        AppLog.MinimumLevel = AppLog.ClientDefaultLevel;
        AppLog.LevelSource = "default";
    }

    public ValueTask InitializeAsync()
    {
        _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, _app));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        AppLog.DetachStore(); // drain + release the SQLite file before deleting the temp tree.
        AppLog.MinimumLevel = AppLog.ClientDefaultLevel;
        AppLog.LevelSource = "default";
        _http.Dispose();
        await _web.DisposeAsync();
        _app.Dispose();
        try { Directory.Delete(_tmp, recursive: true); } catch { /* temp cleanup */ }
    }

    /// <summary>The path composition ClientHost uses (ClientSettings.OpenDefault → ConfigPaths.File(ClientSettings.FileName)) — pinned here
    /// against a directory so the persistence test proves WHERE the document lands without racing the process-wide ConfigPaths override.</summary>
    private static string ClientSettingsFilePathIn(string configDir) => Path.Combine(configDir, ClientSettings.FileName);

    private HttpRequestMessage Req(HttpMethod m, string path, object? body = null, string? rawBody = null)
    {
        var req = new HttpRequestMessage(m, path)
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", Token) },
        };
        if (body is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }
        else if (rawBody is not null)
        {
            req.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");
        }

        return req;
    }

    // ---- seeding helpers (same canonical-line discipline as LogCleanArchiveWebApiTests) ---------------------------------------

    private static DateTime Ms(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    private static string Iso(DateTime utcMs) => utcMs.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static LogEntry EntryAt(DateTime utcMs, LogLevel level, string message) => new(Ms(utcMs), level, message);

    /// <summary>Attaches a fresh SQLite store over the temp db to the process-wide AppLog and returns it for direct seeding — writes go
    /// through the SAME file the endpoints read (WAL makes them immediately visible). Deliberately-old rows survive because retention prune
    /// runs at store OPEN, which this construction already performed before any seed lands.</summary>
    private SqliteLogStore AttachSeededStore()
    {
        var store = _seed ??= new SqliteLogStore(Path.Combine(_tmp, "idnet.db"));
        AppLog.AttachStore(store);
        return store;
    }

    private static string Gunzip(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var gz = new GZipStream(ms, CompressionMode.Decompress); // throws on anything that is not a valid gzip stream — validity proven by reading it whole.
        using var sr = new StreamReader(gz, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    // ---- route table ---------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Four_Management_Routes_Are_Registered_For_The_Client_Api()
    {
        foreach (var (method, path) in new[]
        {
            ("GET", "/api/logs/level"), ("PUT", "/api/logs/level"), ("POST", "/api/logs/clean"), ("GET", "/api/logs/archive"),
        })
        {
            Assert.True(ClientApiRegistry.TryFind(method, path, out var route, out _), $"{method} {path} must resolve through the client table");
            Assert.NotNull(route);
            Assert.Equal(path, route!.Path);
            Assert.Contains(route, ClientApiRegistry.StatsLog); // flows via StatsLog → All spread for both hosts.
        }

        // Wrong verbs never resolve: these are literal method matches like every other entry.
        Assert.False(ClientApiRegistry.TryFind("DELETE", "/api/logs/clean", out _, out _));
        Assert.False(ClientApiRegistry.TryFind("POST", "/api/logs/level", out _, out _));

        // PUT carries the raw-body flag (server-parse semantics, no 415 guard ahead of the unified 400 wording).
        Assert.True(ClientApiRegistry.TryFind("PUT", "/api/logs/level", out var put, out _));
        Assert.True(put!.ReadsRawBody);
        Assert.False(put.ConsumesJson);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Management_Routes_All_Demand_Auth_Like_Every_Route()
    {
        using var anonLevel = await _http.GetAsync("/api/logs/level");
        Assert.Equal(HttpStatusCode.Unauthorized, anonLevel.StatusCode);

        using var anonPut = await _http.PutAsync("/api/logs/level", new StringContent("""{"level":"error"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonPut.StatusCode);

        using var anonClean = await _http.PostAsync("/api/logs/clean", content: null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonClean.StatusCode);

        using var anonArchive = await _http.GetAsync($"/api/logs/archive?token=nope&level=info&q=x");
        Assert.Equal(HttpStatusCode.Unauthorized, anonArchive.StatusCode); // filters never bypass auth — it runs first.
    }

    // ---- GET/PUT /api/logs/level ---------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Level_Get_Put_Round_Trip_Persists_Settings_Under_The_Config_Dir()
    {
        AppLog.MinimumLevel = AppLog.ClientDefaultLevel;
        AppLog.LevelSource = "default";

        using (var fresh = await _http.SendAsync(Req(HttpMethod.Get, "/api/logs/level")))
        {
            Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
            using var doc = JsonDocument.Parse(await fresh.Content.ReadAsStringAsync());
            Assert.Equal("debug", doc.RootElement.GetProperty("level").GetString()); // the client default's canonical token (spec #236: clients keep debug)…
            Assert.Equal("default", doc.RootElement.GetProperty("source").GetString()); // …from nobody-configured-anything.
        }

        using (var put = await _http.SendAsync(Req(HttpMethod.Put, "/api/logs/level", body: new { level = "warn" })))
        {
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var doc = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
            Assert.Equal("warn", doc.RootElement.GetProperty("level").GetString());
            Assert.Equal("settings", doc.RootElement.GetProperty("source").GetString()); // a successful PUT makes the source settings.
        }

        Assert.Equal(LogLevel.Warn, AppLog.MinimumLevel); // applied live through the LoggingLevelSwitch — no restart involved.
        Assert.Equal("settings", AppLog.LevelSource);

        var path = ClientSettingsFilePathIn(_configDir);
        Assert.True(File.Exists(path)); // written under the config dir at exactly <dir>/settings.json…
        Assert.Contains("\"logLevel\": \"warn\"", File.ReadAllText(path), StringComparison.Ordinal); // …with the canonical lowercase token.

        using (var after = await _http.SendAsync(Req(HttpMethod.Get, "/api/logs/level"))) // GET now answers from there too.
        {
            using var doc = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
            Assert.Equal(("warn", "settings"), (doc.RootElement.GetProperty("level").GetString(), doc.RootElement.GetProperty("source").GetString()));
        }

        // Reopen proves durability: the next boot's seed reads Warn back out of the same document.
        var reopened = SettingsStore.Open(path);
        Assert.Equal(LogLevel.Warn, reopened.LogLevel);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Put_Level_Bad_Request_Shapes_Answer_One_Exact_400_And_Change_Nothing()
    {
        AppLog.MinimumLevel = LogLevel.Info;
        AppLog.LevelSource = "default";
        var settingsPath = ClientSettingsFilePathIn(_configDir);

        foreach (var raw in new[]
        {
            """{"level":"trace"}""",  // unknown token
            "{}",                     // missing member
            """{"level":5}""",        // wrong JSON type
            """["debug"]""",          // non-object root
            "{oops",                  // malformed JSON
            "",                       // empty body
        })
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Put, "/api/logs/level", rawBody: raw));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal("bad 'level' — expected debug|info|warn|error", doc.RootElement.GetProperty("error").GetString());
        }

        Assert.Equal(LogLevel.Info, AppLog.MinimumLevel);   // the switch never moved…
        Assert.Equal("default", AppLog.LevelSource);        // …nor the source…
        Assert.False(File.Exists(settingsPath));            // …nor did anything get persisted.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Put_Level_Without_A_Wired_Settings_Store_Still_Moves_The_Switch()
    {
        // The bare-host posture (Android's dispatcher app has no Settings): persistence is skipped, everything else behaves identically.
        var savedSettings = _app.Settings;
        _app.Settings = null;
        try
        {
            using var put = await _http.SendAsync(Req(HttpMethod.Put, "/api/logs/level", body: new { level = "error" }));
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            Assert.Equal(LogLevel.Error, AppLog.MinimumLevel);
            Assert.Equal("settings", AppLog.LevelSource);
            Assert.False(File.Exists(ClientSettingsFilePathIn(_configDir))); // nothing was written anywhere.
        }
        finally
        {
            _app.Settings = savedSettings;
        }
    }

    // Fully qualified on purpose: the server's global-namespace StartupLogLevel (InternalsVisibleTo) shadows the client's
    // IdNet.Client.App one in name lookup, and its default is warn; the client default stays debug (AppLog.ClientDefaultLevel).
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("error", "warn", "debug", LogLevel.Error, IdNet.Client.App.StartupLogLevel.SourceFlag)]   // flag beats env beats settings.
    [InlineData(null, "error", "warn", LogLevel.Error, IdNet.Client.App.StartupLogLevel.SourceEnv)]
    [InlineData(null, null, "warn", LogLevel.Warn, IdNet.Client.App.StartupLogLevel.SourceSettings)]      // a PUT-persisted token seeds the next plain boot…
    [InlineData(null, null, null, AppLog.ClientDefaultLevel, IdNet.Client.App.StartupLogLevel.SourceDefault)]
    [InlineData(null, "  ", "garbage", AppLog.ClientDefaultLevel, IdNet.Client.App.StartupLogLevel.SourceDefault)] // blank env + garbage setting read as unset.
    public void Startup_Precedence_Flag_Beats_Env_Beats_Settings_Beats_Default(
        string? flag, string? env, string? settingsToken, LogLevel expectedLevel, string expectedSource) =>
        Assert.Equal((expectedLevel, expectedSource), IdNet.Client.App.StartupLogLevel.Resolve(flag, env, settingsToken));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Persisting_Never_Undoes_An_In_Effect_Flag_For_The_Current_Process()
    {
        // Boot simulation exactly like ClientHost: settings carries warn, but --log-level error is present → HARD override for this process.
        _app.Settings!.LogLevel = LogLevel.Warn;
        var (seedLevel, seedSource) = IdNet.Client.App.StartupLogLevel.Resolve("error", null,
            _app.Settings.Get<string?>(SettingsStore.LogLevelKey, null));
        AppLog.MinimumLevel = seedLevel;
        AppLog.LevelSource = seedSource;
        using (var beforePut = await _http.SendAsync(Req(HttpMethod.Get, "/api/logs/level")))
        {
            using var doc = JsonDocument.Parse(await beforePut.Content.ReadAsStringAsync());
            Assert.Equal(("error", "flag"), (doc.RootElement.GetProperty("level").GetString(), doc.RootElement.GetProperty("source").GetString()));
        }

        // A UI PUT applies NOW and flips the source…
        using (var put = await _http.SendAsync(Req(HttpMethod.Put, "/api/logs/level", body: new { level = "info" })))
        {
            using var doc = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
            Assert.Equal(("info", "settings"), (doc.RootElement.GetProperty("level").GetString(), doc.RootElement.GetProperty("source").GetString()));
        }

        // …but the NEXT boot's precedence still lets the standing flag win over what was persisted.
        Assert.Equal(LogLevel.Info, _app.Settings!.LogLevel);
        Assert.Equal((LogLevel.Error, IdNet.Client.App.StartupLogLevel.SourceFlag),
            IdNet.Client.App.StartupLogLevel.Resolve("error", null, _app.Settings.Get<string?>(SettingsStore.LogLevelKey, null)));
        // And without the flag the very next start picks up exactly what the PUT wrote.
        Assert.Equal((LogLevel.Info, IdNet.Client.App.StartupLogLevel.SourceSettings),
            IdNet.Client.App.StartupLogLevel.Resolve(null, null, _app.Settings.Get<string?>(SettingsStore.LogLevelKey, null)));
    }

    // ---- POST /api/logs/clean ------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Clean_Removes_Only_Rows_Older_Than_Seven_Days_And_Reports_Deleted_Range()
    {
        var store = AttachSeededStore();
        var mark = Guid.NewGuid().ToString("N")[..8];
        var t10 = Ms(DateTime.UtcNow.AddDays(-10));
        var t9 = Ms(DateTime.UtcNow.AddDays(-9).AddHours(3));
        var t6 = Ms(DateTime.UtcNow.AddDays(-6));
        store.Write(EntryAt(t10, LogLevel.Info, $"clean-old-a-{mark}"));   // doomed: 10 days back…
        store.Write(EntryAt(t9, LogLevel.Warn, $"clean-old-b-{mark}"));    // …and 9 days back — these two are exactly what gets deleted.
        store.Write(EntryAt(t6, LogLevel.Error, $"clean-keep-{mark}"));    // 6 days back: inside retention, must survive every clean.

        using (var res = await _http.SendAsync(Req(HttpMethod.Post, "/api/logs/clean")))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(7, root.GetProperty("olderThanDays").GetInt32());
            Assert.Equal(2, root.GetProperty("deleted").GetInt32());                                 // only the >7d rows went…
            Assert.Equal(Iso(t10), root.GetProperty("oldestUtc").GetString());                      // …and the reported range is THEIRS,
            Assert.Equal(Iso(t9), root.GetProperty("newestUtc").GetString());                       // captured before the delete ran.
            Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", root.GetProperty("oldestUtc").GetString()); // canonical wire form.
        }

        // The store now answers exactly the retained row for a filtered query over everything.
        using (var afterRaw = await _http.SendAsync(Req(HttpMethod.Get, $"/api/logs?q={mark}")))
        using (var after = JsonDocument.Parse(await afterRaw.Content.ReadAsStringAsync()))
        {
            var messages = after.RootElement.GetProperty("entries").EnumerateArray()
                .Select(e => e.GetProperty("message").GetString()!)
                .Where(m => m.Contains(mark, StringComparison.Ordinal))
                .ToArray();
            Assert.Equal([$"clean-keep-{mark}"], messages); // old-a/old-b gone from storage; the 6-day-old row untouched.
        }

        // Second clean: nothing left to remove → zero answer with null bounds (null-omission drops them).
        using (var res2 = await _http.SendAsync(Req(HttpMethod.Post, "/api/logs/clean")))
        {
            Assert.Equal(HttpStatusCode.OK, res2.StatusCode);
            using var doc2 = JsonDocument.Parse(await res2.Content.ReadAsStringAsync());
            Assert.Equal(7, doc2.RootElement.GetProperty("olderThanDays").GetInt32());
            Assert.Equal(0, doc2.RootElement.GetProperty("deleted").GetInt32());
            Assert.False(doc2.RootElement.TryGetProperty("oldestUtc", out _));
            Assert.False(doc2.RootElement.TryGetProperty("newestUtc", out _));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Clean_Without_A_Store_Answers_Zero_Not_Error_And_Creates_Nothing()
    {
        // No store attached — the Android ring-only posture over HTTP: clean must still answer its shape without touching any DB.
        AppLog.DetachStore();
        using var res = await _http.SendAsync(Req(HttpMethod.Post, "/api/logs/clean"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(7, doc.RootElement.GetProperty("olderThanDays").GetInt32());
        Assert.Equal(0, doc.RootElement.GetProperty("deleted").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("oldestUtc", out _));
        Assert.False(File.Exists(Path.Combine(_tmp, "idnet.db"))); // answering created no storage at all.
    }

    // ---- GET /api/logs/archive -------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Archive_Gunzips_To_Canonical_Lines_Matching_Window_And_Filters()
    {
        var store = AttachSeededStore();
        var dayA = DateTime.UtcNow.Date.AddDays(-4); // a window fully in the past: concurrent suite logging (ts ≈ now) can never leak in.
        var dayB = DateTime.UtcNow.Date.AddDays(-3);
        LogEntry At(DateTime day, int h, LogLevel lv, string msg) => EntryAt(new DateTime(day.Year, day.Month, day.Day, h, 0, 0, DateTimeKind.Utc), lv, msg);
        store.Write(At(dayA, 10, LogLevel.Info, "a-a-info"));
        store.Write(At(dayA, 11, LogLevel.Warn, "b-b-warn"));
        store.Write(At(dayB, 8, LogLevel.Error, "c-c-error"));
        store.Write(At(dayB, 9, LogLevel.Info, "d-d-info"));
        var from = Iso(dayA);
        var to = Iso(dayB.AddDays(1).AddMilliseconds(-1));

        byte[] bytes;
        using (var res = await _http.SendAsync(Req(HttpMethod.Get, $"/api/logs/archive?level=warn&from={from}&to={to}")))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("application/gzip", res.Content.Headers.ContentType?.ToString());
            Assert.Matches("""^attachment; filename="logs-\d{8}T\d{6}Z\.log\.gz"$""", res.Content.Headers.ContentDisposition!.ToString());
            bytes = await res.Content.ReadAsByteArrayAsync();
        }

        var warnLines = Gunzip(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries); // valid gzip proven by reading it whole.
        Assert.Equal(2, warnLines.Length); // floor warn over the window: exactly the warn + error rows, chronological…
        Assert.Matches(@"^\[\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z\] \[warn\] b-b-warn$", warnLines[0]); // …each line canonical LogEntry.Render().
        Assert.Matches(@"^\[\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z\] \[error\] c-c-error$", warnLines[1]);

        using (var winRaw = await _http.SendAsync(Req(HttpMethod.Get, $"/api/logs?from={from}&to={to}&level=warn")))
        {
            using var win = JsonDocument.Parse(await winRaw.Content.ReadAsStringAsync());
            var renderedQuery = win.RootElement.GetProperty("entries").EnumerateArray()
                .Select(e => $"[{e.GetProperty("tsUtc").GetString()}] [{e.GetProperty("level").GetString()}] {e.GetProperty("message").GetString()}")
                .ToArray();
            Assert.Equal(renderedQuery, warnLines); // parity with the query route — same shared renderer as the server.
        }

        // Parity with /download for one bounded query: byte-identical content, gzipped or not.
        using (var dl = await _http.SendAsync(Req(HttpMethod.Get, $"/api/logs/download?from={from}&to={to}&level=warn")))
        {
            Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
            var plain = await dl.Content.ReadAsStringAsync();
            Assert.Equal(string.Join('\n', warnLines) + "\n", plain);
        }

        // Text filters ride exactly like the query route: q substring, ordinal qnot exclusion, ci relaxation.
        async Task<string[]> LinesAsync(string query)
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Get, $"{query}&from={from}&to={to}"));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return Gunzip(await res.Content.ReadAsByteArrayAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        var txt = await LinesAsync("/api/logs/archive?q=-&qnot=" + Uri.EscapeDataString("-info")); // drops both info rows.
        Assert.Equal(2, txt.Length);
        Assert.EndsWith("] [warn] b-b-warn", txt[0], StringComparison.Ordinal);
        Assert.EndsWith("] [error] c-c-error", txt[1], StringComparison.Ordinal);

        var ci = await LinesAsync("/api/logs/archive?ci=1&q=B-B-WARN"); // ci relaxes the ordinal default.
        Assert.Single(ci);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Archive_Empty_Range_Yields_Valid_Empty_Gzip_And_Bad_Params_Are_Exact_400s()
    {
        AttachSeededStore();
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
            Assert.Contains(expect, JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        }
    }

    // ---- Android posture: direct handler invocation with NO store and a bare app -------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Handlers_Answer_Gracefully_With_No_Store_And_A_Bare_App_Like_ApiDispatcher()
    {
        AppLog.DetachStore(); // the ring-only posture; nothing below may touch storage or throw.
        var bareApp = TestClientApp.Create(profilesPath: Path.Combine(_tmp, "bare-profiles.json"), updateSettingsPath: Path.Combine(_tmp, "bare-update-settings.json")); // no Settings wired — Android's shape.
        try
        {
            foreach (var (method, path) in new[]
            {
                ("GET", "/api/logs/level"), ("POST", "/api/logs/clean"), ("GET", "/api/logs/archive"),
            })
            {
                Assert.True(ClientApiRegistry.TryFind(method, path, out var route, out var idPath));
                var req = new ApiRequest(method, path, new Dictionary<string, string>(), Body: null, idPath);
                var resp = await route!.Handler(req, bareApp); // exactly how Droid's ApiDispatcher calls through.
                Assert.Equal(200, resp.Status);
                if (resp.StreamBody is { } write) // archive: streams a valid gzip over the empty persisted set + live ring.
                {
                    using var ms = new MemoryStream();
                    await write(ms, CancellationToken.None);
                    _ = Gunzip(ms.ToArray()); // parses cleanly — an empty-ish archive, not garbage.
                }
            }

            // PUT with no Settings: switch moves, persistence silently skipped, 200 answer — never an exception.
            Assert.True(ClientApiRegistry.TryFind("PUT", "/api/logs/level", out var put, out var putId));
            var putResp = await put!.Handler(new ApiRequest("PUT", "/api/logs/level", new Dictionary<string, string>(), """{"level":"error"}""", putId), bareApp);
            Assert.Equal(200, putResp.Status);
            Assert.Equal(LogLevel.Error, AppLog.MinimumLevel);
        }
        finally
        {
            bareApp.Dispose();
        }
    }
}
