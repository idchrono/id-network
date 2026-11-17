using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Diagnostics;
using IdNet.Client.Web;
using IdNet.Client.Web.Api;
using Xunit;

namespace IdNet.Tests;

/// <summary>The diag API surface beyond the byte-goldens (plan diagnostics-doctor-page task 06): the single-flight 409 mapping over the
/// route pipeline seam, progress callbacks firing per check during an in-proc run (Skip included, so blocked layers grey out live), and —
/// through a real DesktopApp + ClientWebServer pair — that a run pushes "diag-progress" frames onto the shared SSE channel and caches its
/// report for GET /api/diag/last. All scenarios stay hermetic: the idle app has no server host to dial and control-session's failed gate
/// skips every probing layer, so nothing here ever opens a socket beyond loopback Kestrel.</summary>
public class DiagnosticsApiTests
{
    private const string Token = "diag-api-test-token";

    // ---- runner-level proofs over the DiagApi.RunAsync seam -------------------------------------

    /// <summary>A Server-layer check that holds the flight open until the test releases it — the deterministic way to catch the
    /// second POST while the first still owns the single flight (the generous budgets keep the runner's own timers out of play).</summary>
    private sealed class BlockingCheck : IDiagCheck
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public string Id => "blocker";
        public DiagLayer Layer => DiagLayer.Server;
        public string Title => "blocking check";
        public bool Gate => false;

        public async Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
        {
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
            return new DiagCheckResult(Id, Layer, Title, DiagStatus.Pass, "released", null, 0);
        }
    }

    [Fact]
    public async Task Second_Concurrent_Run_Maps_To_409()
    {
        var blocker = new BlockingCheck();
        var runner = new DiagRunner([blocker], perCheckTimeout: TimeSpan.FromSeconds(25), globalCap: TimeSpan.FromSeconds(30));

        var first = DiagApi.RunAsync(runner, () => DiagContext.Empty, null); // occupies the single flight synchronously inside TryStart
        try
        {
            var second = await DiagApi.RunAsync(runner, () => DiagContext.Empty, null).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(ApiStatus.Conflict, second.Status); // HTTP 409 while the first run is still in flight
            var body = JsonSerializer.SerializeToElement(second.Body, ApiJson.Options);
            Assert.NotNull(body.GetProperty("error").GetString()); // tiny canonical { error } body — nothing else
            Assert.False(body.TryGetProperty("layers", out _));
        }
        finally
        {
            blocker.Release();
        }

        var firstRes = await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ApiStatus.Ok, firstRes.Status);
        Assert.IsType<DiagRunReport>(firstRes.Body); // the winner returns the full report object for the host to serialize

        // The slot frees after completion: a fresh start is accepted again.
        var third = await DiagApi.RunAsync(runner, () => DiagContext.Empty, null).WaitAsync(TimeSpan.FromSeconds(35));
        Assert.Equal(ApiStatus.Ok, third.Status);
    }

    private sealed class ScriptedCheck : IDiagCheck
    {
        public ScriptedCheck(string id, DiagLayer layer, DiagStatus verdict, bool gate = false)
        {
            Id = id;
            Layer = layer;
            Verdict = verdict;
            Gate = gate;
        }

        public string Id { get; }
        public DiagLayer Layer { get; }
        public string Title => $"title:{Id}";
        public bool Gate { get; }
        public DiagStatus Verdict { get; }

        public Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
            => Task.FromResult(new DiagCheckResult(Id, Layer, Title, Verdict, "scripted", null, 0));
    }

    [Fact]
    public async Task Progress_Fires_Once_Per_Check_Including_Blocked_Skips()
    {
        var seen = new List<(string CheckId, DiagStatus Status)>();
        var runner = new DiagRunner([
            new ScriptedCheck("s1", DiagLayer.Server, DiagStatus.Fail, gate: true), // failed gate blocks everything above it
            new ScriptedCheck("d1", DiagLayer.Dns, DiagStatus.Pass),
            new ScriptedCheck("h1", DiagLayer.Health, DiagStatus.Pass),
        ]);

        var res = await DiagApi.RunAsync(runner, () => DiagContext.Empty, (id, status) => { lock (seen) { seen.Add((id, status)); } });

        Assert.Equal(ApiStatus.Ok, res.Status);
        lock (seen)
        {
            Assert.Equal(new[] { "s1", "d1", "h1" }, seen.Select(e => e.CheckId)); // one terminal event per check, in execution order…
            Assert.Equal(DiagStatus.Fail, seen[0].Status);
            Assert.All(seen.Skip(1), e => Assert.Equal(DiagStatus.Skip, e.Status)); // …blocked layers grey out live as Skip, not silently
        }
    }

    [Fact]
    public void EventStreams_DiagProgressFrame_Is_Tiny_CamelCase()
    {
        using var doc = JsonDocument.Parse(EventStreams.DiagProgressJson("mesh-dns", DiagStatus.Warn));
        Assert.Equal("""{"checkId":"mesh-dns","status":"warn"}""", doc.RootElement.GetRawText());
    }

    // ---- end-to-end through the desktop adapter ----------------------------------------------------

    [Fact]
    public async Task Run_Pushes_Progress_Frames_Onto_The_Sse_Channel()
    {
        using var fx = new Fixture();
        using var sseHttp = new HttpClient { BaseAddress = new Uri(fx.Web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        using var resp = await sseHttp.GetAsync($"/api/events?token={Token}", HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(resp.IsSuccessStatusCode, $"SSE open failed: {(int)resp.StatusCode}");
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        // Drain until the transport banner arrives — the endpoint subscribes BEFORE writing it, so from here on every progress frame is delivered.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string? banner = null;
        while (banner is null)
        {
            banner = await reader.ReadLineAsync(deadline.Token);
        }

        var runTask = fx.SendAsync(HttpMethod.Post, "/api/diag/run"); // runs concurrently with the live subscription
        string? data = null;
        bool expectData = false;
        while (data is null)
        {
            var line = await reader.ReadLineAsync(deadline.Token) ?? throw new IOException("SSE stream closed before any diag-progress frame");
            if (expectData && line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data = line["data: ".Length..];
            }

            expectData = line == "event: diag-progress";
        }

        using var frame = JsonDocument.Parse(data);
        Assert.True(frame.RootElement.TryGetProperty("checkId", out var idEl) && idEl.GetString()!.Length > 0);
        Assert.True(frame.RootElement.TryGetProperty("status", out _)); // {"checkId","status"} only — tiny by contract

        var run = await runTask; // the same run that produced the frames answers with its full report
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
    }

    [Fact]
    public async Task Last_Report_Served_From_Cache_After_A_Run()
    {
        using var fx = new Fixture();
        using var never = await JsonDocument.ParseAsync(await ContentAsync(fx, HttpMethod.Get, "/api/diag/last"));
        Assert.True(never.RootElement.GetProperty("never").GetBoolean()); // nothing ran yet on this instance

        using var run = await JsonDocument.ParseAsync(await ContentAsync(fx, HttpMethod.Post, "/api/diag/run"));
        var runId = run.RootElement.GetProperty("runId").GetString();
        Assert.False(string.IsNullOrEmpty(runId));
        Assert.NotNull(run.RootElement.GetProperty("startedUtc").GetString()); // ISO instant — parsed strictly in the runner's own tests
        Assert.True(run.RootElement.GetProperty("durationMs").GetDouble() >= 0);
        var layers = run.RootElement.GetProperty("layers");
        Assert.True(layers.GetArrayLength() >= 3); // Server + ControlPlane at minimum plus the skip-marked upper layers of an idle app
        foreach (var layer in layers.EnumerateArray())
        {
            Assert.False(string.IsNullOrEmpty(layer.GetProperty("layer").GetString()));
            Assert.True(layer.GetProperty("checks").GetArrayLength() > 0);
        }

        using var last = await JsonDocument.ParseAsync(await ContentAsync(fx, HttpMethod.Get, "/api/diag/last"));
        Assert.Equal(runId, last.RootElement.GetProperty("runId").GetString()); // GET last replays the cached report verbatim
    }

    [Fact]
    public async Task Diag_Routes_Reject_Unauthorized_Like_Every_Other_Area()
    {
        using var fx = new Fixture();
        using var unauth = new HttpClient { BaseAddress = new Uri(fx.Web.BaseUrl) };
        foreach (HttpMethod method in new[] { HttpMethod.Post, HttpMethod.Get })
        {
            string path = method == HttpMethod.Post ? "/api/diag/run" : "/api/diag/last";
            using var res = await unauth.SendAsync(new HttpRequestMessage(method, path));
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }
    }

    [Fact]
    public async Task Report_Downloads_As_Markdown_Attachment_And_Rejects_Unauthorized()
    {
        // plan #171: the one-file AI-ready report route — same auth wall as every diag route, an honest Markdown
        // attachment even on a never-doctored idle app.
        using var fx = new Fixture();
        using var unauth = new HttpClient { BaseAddress = new Uri(fx.Web.BaseUrl) };
        using var anon = await unauth.GetAsync("/api/diag/report");
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);

        using var res = await fx.SendAsync(HttpMethod.Get, "/api/diag/report");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/markdown; charset=utf-8", res.Content.Headers.ContentType!.ToString());
        var disposition = res.Content.Headers.ContentDisposition!.ToString();
        Assert.StartsWith("attachment", disposition, StringComparison.Ordinal);
        Assert.Contains("filename=\"idnet-diag-", disposition, StringComparison.Ordinal);
        Assert.EndsWith(".md\"", disposition, StringComparison.Ordinal);
        var body = await res.Content.ReadAsStringAsync();
        Assert.StartsWith("# idnet diagnostic report", body, StringComparison.Ordinal);
        Assert.Contains("## state", body, StringComparison.Ordinal);
        Assert.Contains("## dns", body, StringComparison.Ordinal);
        Assert.Contains("## doctor", body, StringComparison.Ordinal);
        Assert.Contains("no run yet", body, StringComparison.Ordinal); // the idle app has never run the suite — honest, not broken
        Assert.Contains("not probeable", body, StringComparison.Ordinal); // the test platform implements no diagnostics seam
    }

    [Fact]
    public void Registry_Appends_The_Diagnostics_Then_Temp_Areas_At_The_End_Of_All()
    {
        var paths = ClientApiRegistry.All.Select(r => $"{r.Method} {r.Path}").ToList();
        var diag = ClientApiRegistry.Diagnostics.Select(r => $"{r.Method} {r.Path}").ToList();
        var temp = ClientApiRegistry.Temp.Select(r => $"{r.Method} {r.Path}").ToList();
        // spec #237 S3: the temp area APPENDS last, after diag; the historical order stays intact and diag now ends just before it.
        Assert.Equal(temp, paths.TakeLast(temp.Count));
        Assert.Equal(diag, paths.Skip(paths.Count - temp.Count - diag.Count).Take(diag.Count));
        Assert.DoesNotContain(paths.Take(paths.Count - temp.Count - diag.Count), p => p.Contains("/api/diag", StringComparison.Ordinal));
        Assert.Contains("GET /api/diag/report", diag); // plan #171 route rides the area it belongs to
    }

    private static async Task<Stream> ContentAsync(Fixture fx, HttpMethod method, string path)
    {
        var res = await fx.SendAsync(method, path);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadAsStreamAsync();
    }

    /// <summary>A real DesktopApp + ClientWebServer over temp paths (the ApiContractGoldenTests discipline, trimmed to what the idle-run
    /// scenarios touch): no custom platform needed because nothing here ever connects — every probe is skipped or gate-blocked.</summary>
    private sealed class Fixture : IDisposable
    {
        public readonly string Dir;
        public readonly DesktopApp App;
        public readonly ClientWebServer Web;
        public readonly HttpClient Http;

        public Fixture()
        {
            Dir = Directory.CreateTempSubdirectory("idnet-diagapi-").FullName;
            App = new DesktopApp(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "rules.json"), Path.Combine(Dir, "port-forwards.json"), Path.Combine(Dir, "routing.json"), null,
                Path.Combine(Dir, "update-settings.json"), Path.Combine(Dir, "connection-state.json"));
            App.Engine.CapturedDomainsPath = Path.Combine(Dir, "captured-domains.json"); // keep engine-side state out of the real config dir
            Web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, App));
            Web.Start();
            Http = new HttpClient { BaseAddress = new Uri(Web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        }

        public Task<HttpResponseMessage> SendAsync(HttpMethod m, string path)
        {
            var req = new HttpRequestMessage(m, path)
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", Token) },
            };
            return Http.SendAsync(req);
        }

        public void Dispose()
        {
            Http.Dispose();
            Web.DisposeAsync().AsTask().GetAwaiter().GetResult();
            App.Engine.Shutdown();
            App.Dispose();
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }
}
