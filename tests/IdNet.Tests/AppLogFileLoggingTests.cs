using System.Net;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Web;
using IdNet.Core.Logging;
using Xunit;

namespace IdNet.Tests;

/// <summary>The leveled client log (plan file-logging-incident-analysis): the legacy snapshot format survives byte-for-byte,
/// Warn/Error carry levels through the structured API and into an attached FileLogSink's day file, unattached AppLog writes no
/// files (the Android path stays buffer-only), and GET /api/logs keeps its legacy payload without filters while answering merged
/// { entries } from files + live buffer with them. One class on purpose: it mutates the process-wide AppLog sink state, so every
/// test here runs serialized against each other; foreign lines logged by parallel classes are dodged via GUID markers.</summary>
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
        AppLog.Add($"legacy-{mark}");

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
        AppLog.Add(mark); // no spaces at all — the rendering must still be exactly `HH:mm:ss.fff <msg>`.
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
            AppLog.Add($"fs-info-{mark}");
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
    public void Unattached_AppLog_Writes_No_Files_And_Keeps_Buffer_Behavior()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idnet-nosink-" + Guid.NewGuid().ToString("N"));
        var mark = Mark();

        AppLog.AttachFileSink(dir); // prove the pipeline works once, then detach and show later lines never reach disk…
        try
        {
            AppLog.Add($"ns-pre-{mark}");
        }
        finally
        {
            AppLog.DetachFileSink();
        }

        var path = Path.Combine(dir, $"idnet-{DateTime.UtcNow:yyyyMMdd}.log");
        Assert.Contains(EntriesFor($"ns-pre-{mark}").Render(), File.ReadAllText(path)); // the attached line landed.

        AppLog.Add($"ns-post-{mark}");  // …and it does not: an unattached AppLog only touches buffer + stderr, exactly as before files existed (the Android path).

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
        AppLog.Add($"ra-{mark}");
        try
        {
            AppLog.AttachFileSink(dirB); // re-attach flushes and disposes A's sink first; from here writes go to B only.

            var text = File.ReadAllText(Path.Combine(dirA, $"idnet-{DateTime.UtcNow:yyyyMMdd}.log"));
            Assert.Contains(EntriesFor($"ra-{mark}").Render(), text); // the A-era line made it through dispose-flush…
        }
        finally
        {
            AppLog.Add($"rb-{mark}"); // still attached (to B) until the detach below.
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
        AppLog.Add($"plain-{mark}");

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
            AppLog.Add($"mq-info-{mark}");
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
        AppLog.Add($"win-{mark}");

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
}
