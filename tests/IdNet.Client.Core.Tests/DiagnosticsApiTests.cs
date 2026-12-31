using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Diagnostics;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Client.Web;
using IdNet.Client.Web.Api;
using IdNet.Core.Coordination;
using IdNet.Core.Net;
using IdNet.Core.Tun;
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Progress_Fires_Once_Per_Check_Including_Blocked_Skips()
    {
        var seen = new List<(string CheckId, DiagStatus Status)>();
        var runner = new DiagRunner([
            new ScriptedCheck("s1", DiagLayer.Server, DiagStatus.Fail, gate: true), // failed gate blocks everything above it
            new ScriptedCheck("d1", DiagLayer.Dns, DiagStatus.Pass),
            new ScriptedCheck("h1", DiagLayer.Health, DiagStatus.Pass),
        ]);

        var res = await DiagApi.RunAsync(runner, () => DiagContext.Empty, (p) => { lock (seen) { seen.Add((p.CheckId, p.Status)); } });

        Assert.Equal(ApiStatus.Ok, res.Status);
        lock (seen)
        {
            Assert.Equal(new[] { "s1", "d1", "h1" }, seen.Select(e => e.CheckId)); // one terminal event per check, in execution order…
            Assert.Equal(DiagStatus.Fail, seen[0].Status);
            Assert.All(seen.Skip(1), e => Assert.Equal(DiagStatus.Skip, e.Status)); // …blocked layers grey out live as Skip, not silently
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void EventStreams_DiagProgressFrame_Is_Tiny_CamelCase()
    {
        using var doc = JsonDocument.Parse(EventStreams.DiagProgressJson(new DiagProgress("run-1", "mesh-dns", DiagStatus.Warn)));
        Assert.Equal("""{"runId":"run-1","checkId":"mesh-dns","status":"warn"}""", doc.RootElement.GetRawText());
    }

    // ---- end-to-end through the desktop adapter ----------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
        Assert.True(frame.RootElement.TryGetProperty("status", out _));
        Assert.True(frame.RootElement.TryGetProperty("runId", out var frameRunId) && frameRunId.GetString()!.Length > 0); // #459: the frame carries the run's identity…

        var run = await runTask; // the same run that produced the frames answers with its full report
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        using var report = JsonDocument.Parse(await run.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(report.RootElement.GetProperty("runId").GetString(), frameRunId.GetString()); // …and it IS the report's runId
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    // ---- spec #337: the network-settings reset action over the real route pipeline --------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reset_Idle_Runs_The_Shared_Sequence_And_Pins_The_State_Capability()
    {
        var platform = new ResetPlatform();
        using var fx = new Fixture(platform);

        using var res = await fx.SendAsync(HttpMethod.Post, "/api/diag/reset-network");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(body.RootElement.GetProperty("leftovers").GetBoolean());
        Assert.Equal(NetworkReset.SuccessDetail, body.RootElement.GetProperty("detail").GetString());

        // The ONE shared NetworkReset.Run sequence, in order, with the guard chains counted — this run was allowed to lift them.
        Assert.Equal(new[]
        {
            "CleanupRouting",
            "CleanupLeakGuardDebris",
            "TeardownExitNodeNat",
            "RoutingLeftoversPresent(includeLeakGuard:true)",
        }, platform.Calls);

        using var state = JsonDocument.Parse(await (await fx.SendAsync(HttpMethod.Get, "/api/state")).Content.ReadAsStringAsync());
        var capability = state.RootElement.GetProperty("platform");
        Assert.True(capability.GetProperty("networkReset").GetBoolean());        // the recording host is reset-capable…
        Assert.False(capability.TryGetProperty("networkResetReason", out _));    // …so no reason key rides the wire
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reset_While_Connecting_Is_Refused_With_No_Drain()
    {
        var platform = new ResetPlatform();
        using var fx = new Fixture(platform);
        using var hanging = new TcpListener(IPAddress.Loopback, 0); // accepts into its backlog, never Accept()s — stays Connecting
        hanging.Start();
        var id = fx.AddProfile("reset-connecting", ((IPEndPoint)hanging.LocalEndpoint).Port);
        Assert.Equal(HttpStatusCode.Accepted, (await fx.SendAsync(HttpMethod.Post, "/api/connect", new { profileId = id })).StatusCode);

        using var res = await fx.SendAsync(HttpMethod.Post, "/api/diag/reset-network");
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        using var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Contains("disconnect first", body.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(platform.Calls); // a refusal never touches the host's routing
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reset_While_Connected_Is_Refused_With_No_Drain()
    {
        var platform = new ResetPlatform();
        using var fx = new Fixture(platform);
        await using var server = MeshServerFixture.Create();
        var (cfg, _) = server.Mint();
        var profile = fx.App.AddProfile(new Profile
        {
            Name = "reset-connected",
            Host = "127.0.0.1",
            TcpPort = server.Server.TcpPort,
            UdpPort = server.Server.UdpPort,
            ServerPubHex = cfg.ServerPubHex,
            NodeKeyHex = cfg.NodeKeyHex,
            Network = cfg.Network,
        });
        Assert.Equal(HttpStatusCode.Accepted, (await fx.SendAsync(HttpMethod.Post, "/api/connect", new { profileId = profile.Id })).StatusCode);
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Connected, CancellationToken.None, 20_000);

        using var res = await fx.SendAsync(HttpMethod.Post, "/api/diag/reset-network");
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        using var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Contains("disconnect first", body.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(platform.Calls);

        await fx.App.Engine.DisconnectAsync(); // before the server fixture goes away
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reset_While_A_Connect_Desire_Stands_Is_Refused_With_No_Drain()
    {
        var platform = new ResetPlatform();
        using var fx = new Fixture(platform, connectOnStartProfileId: "p1"); // a restored desire, engine idle — what a fresh start sees
        Assert.True(fx.App.ConnectionState.ConnectOnStart);

        using var res = await fx.SendAsync(HttpMethod.Post, "/api/diag/reset-network");
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        using var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Contains("disconnect first", body.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(platform.Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reset_On_A_Host_That_Cannot_Reset_Carries_The_Reason()
    {
        var platform = new ResetPlatform { Unavailable = "network settings reset is desktop-only — VpnService owns the tunnel routes" };
        using var fx = new Fixture(platform);

        using var res = await fx.SendAsync(HttpMethod.Post, "/api/diag/reset-network");
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        using var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(platform.Unavailable, body.RootElement.GetProperty("error").GetString()); // the platform's own sentence, verbatim
        Assert.Empty(platform.Calls);

        using var state = JsonDocument.Parse(await (await fx.SendAsync(HttpMethod.Get, "/api/state")).Content.ReadAsStringAsync());
        var capability = state.RootElement.GetProperty("platform");
        Assert.False(capability.GetProperty("networkReset").GetBoolean());
        Assert.Equal(platform.Unavailable, capability.GetProperty("networkResetReason").GetString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reset_With_Leftovers_Names_The_Administrator_Remedy()
    {
        var platform = new ResetPlatform { Leftovers = true };
        using var fx = new Fixture(platform);

        using var res = await fx.SendAsync(HttpMethod.Post, "/api/diag/reset-network");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode); // the run happened — the verdict is the honest part
        using var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.False(body.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(body.RootElement.GetProperty("leftovers").GetBoolean());
        var detail = body.RootElement.GetProperty("detail").GetString();
        Assert.Equal(NetworkReset.LeftoversDetail, detail);
        Assert.Contains("administrator rights", detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reset_Lifts_A_Standing_Guard_And_Pushes_A_State_Frame()
    {
        var platform = new ResetPlatform();
        using var fx = new Fixture(platform);
        var id = fx.AddProfile("reset-guarded", FreeLoopbackPort());
        fx.App.Routing.SetLeakGuard(true); // issue #490: the guard is opt-in — this reset test pins the standing-block (armed) lifecycle
        Assert.Null(fx.App.RequestConnect(id)); // the press arms the block…
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // …the dead dial settles
        fx.App.RequestDisconnect(keepLeakGuard: true); // the reconnect banner's drop half: the desire clears, the block STANDS
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000);
        Assert.False(fx.App.ConnectionState.ConnectOnStart);
        Assert.True(LeakGuardFlag(fx.App));

        using var sseHttp = new HttpClient { BaseAddress = new Uri(fx.Web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        using var sse = await sseHttp.GetAsync($"/api/events?token={Token}", HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(sse.IsSuccessStatusCode, $"SSE open failed: {(int)sse.StatusCode}");
        using var reader = new StreamReader(await sse.Content.ReadAsStreamAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        string? banner = null;
        while (banner is null)
        {
            banner = await reader.ReadLineAsync(deadline.Token); // the subscription is live once the banner lands
        }

        using (var before = await NextStateFrameAsync(reader, deadline.Token))
        {
            Assert.True(before.RootElement.GetProperty("leakGuard").GetBoolean()); // the standing block the reset must lift
        }

        using var res = await fx.SendAsync(HttpMethod.Post, "/api/diag/reset-network");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        // The observed FRAMES, not just the final state: keep reading until the reset's own frame (a stale teardown settle may interleave).
        JsonDocument? after = null;
        while (after is null)
        {
            var frame = await NextStateFrameAsync(reader, deadline.Token);
            if (frame.RootElement.GetProperty("leakGuard").GetBoolean())
            {
                frame.Dispose();
            }
            else
            {
                after = frame;
            }
        }

        using (after)
        {
            Assert.False(after.RootElement.GetProperty("leakGuard").GetBoolean()); // the reset's own frame says the block is gone
        }

        Assert.True(platform.Removes >= 1); // it went through the platform seam, not just the flag

        using var state = JsonDocument.Parse(await (await fx.SendAsync(HttpMethod.Get, "/api/state")).Content.ReadAsStringAsync());
        Assert.False(state.RootElement.GetProperty("leakGuard").GetBoolean()); // /api/state agrees with the pushed frame
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reset_With_An_Unverified_Removal_Keeps_The_Retry_Contract_Honest()
    {
        // Spec #349 F1 pin: the reset path converges the #172 latch from the VERIFIED removal result ALONE — a reset whose
        // removal does NOT verify keeps the block standing on the record AND keeps the latch open, so a later lift event
        // retries and a later VERIFIED convergence clears it. No silent success on the reset path either.
        var platform = new ResetPlatform();
        using var fx = new Fixture(platform);
        var id = fx.AddProfile("reset-unverified", FreeLoopbackPort());
        fx.App.Routing.SetLeakGuard(true); // issue #490: the guard is opt-in — this reset test pins the standing-block (armed) lifecycle
        Assert.Null(fx.App.RequestConnect(id)); // the press arms the block…
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000); // …the dead dial settles
        fx.App.RequestDisconnect(keepLeakGuard: true); // the desire clears (the reset gate requires it), the block STANDS
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000);
        Assert.False(fx.App.ConnectionState.ConnectOnStart);
        Assert.True(LeakGuardFlag(fx.App));

        platform.RemoveVerified = false; // the scripted shape: the flush ran, the read-back still shows the deny
        var (result, refused) = fx.App.ResetNetworkSettings(); // the remedy itself — its removal does NOT verify
        Assert.Null(refused);
        Assert.NotNull(result);
        Assert.True(platform.Removes >= 1); // the reset went through the platform seam, not just the flag…
        Assert.True(LeakGuardFlag(fx.App)); // …and the honest reading holds: the block still stands, the latch stays OPEN

        var removes = platform.Removes;
        Assert.Null(fx.App.Routing.MergeRules(null, setDefault: true, defaultRaw: Gateway.Local)); // a later lift event (the picker's persist)
        Assert.True(platform.Removes > removes); // the latch stayed OPEN — the retry happened inside the save itself
        Assert.True(LeakGuardFlag(fx.App)); // still unverified → still standing

        platform.RemoveVerified = true; // the OS converges (a later cleanup-routing finally lifts it)
        removes = platform.Removes;
        Assert.Null(fx.App.Routing.MergeRules(null, setDefault: true, defaultRaw: Gateway.Local)); // another save → another event
        Assert.True(platform.Removes > removes);
        Assert.False(LeakGuardFlag(fx.App)); // VERIFIED → the truth clears
    }

    private static bool LeakGuardFlag(DesktopApp app)
        => JsonSerializer.SerializeToElement(app.GetState()).GetProperty("leakGuard").GetBoolean();

    /// <summary>Spec #337 F1: one gate between the reset and every connect press — a connect that arrives while the
    /// blocking drain runs waits for it, then dials a host the drain already cleaned.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reset_Serializes_Against_A_Concurrent_Connect_Press()
    {
        var drainEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var platform = new ResetPlatform { DrainEntered = drainEntered, DrainRelease = releaseDrain };
        using var fx = new Fixture(platform);
        var id = fx.AddProfile("reset-race", FreeLoopbackPort());

        var reset = Task.Run(() => fx.App.ResetNetworkSettings());
        await drainEntered.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the reset owns the gate and is inside the drain

        var connect = Task.Run(() => fx.App.RequestConnect(id));
        await ControlClient.WaitUntilAsync(() => connect.Status == TaskStatus.Running, CancellationToken.None, 10_000);
        Assert.False(connect.IsCompleted);                  // the press is waiting on the reset gate…
        Assert.DoesNotContain("CreateTun", platform.Events); // …and no session started under the drain

        releaseDrain.TrySetResult();
        var (result, refused) = await reset.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(refused);
        Assert.NotNull(result);
        Assert.True(result!.Ok);                                         // the reset finished its verified run
        Assert.Null(await connect.WaitAsync(TimeSpan.FromSeconds(30)));  // then the press proceeds — on a clean host

        fx.App.RequestDisconnect(); // the failing dial leaves a standing desire; stop its supervisor retries before asserting the order
        await ControlClient.WaitUntilAsync(() => fx.App.Engine.State == TunnelState.Idle, CancellationToken.None, 20_000);

        var events = platform.Events.ToList();
        var drainAt = events.IndexOf("CleanupRouting");
        var tunAt = events.IndexOf("CreateTun");
        Assert.True(drainAt >= 0, "the reset never drained");
        Assert.True(tunAt > drainAt, $"the connect opened its TUN before the drain finished: [{string.Join(", ", events)}]");
    }

    /// <summary>The next "state" SSE frame as a document (non-state events are skipped; the data line follows its event line).</summary>
    private static async Task<JsonDocument> NextStateFrameAsync(StreamReader reader, CancellationToken ct)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(ct) ?? throw new IOException("SSE stream closed before a state frame");
            if (line != "event: state")
            {
                continue;
            }

            var data = await reader.ReadLineAsync(ct) ?? throw new IOException("SSE stream closed inside a state frame");
            return JsonDocument.Parse(data["data: ".Length..]);
        }
    }

    private static int FreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint!).Port;
    }

    /// <summary>Spec #337: a recording platform whose reset half is observable — <see cref="Calls"/> proves the shared
    /// NetworkReset.Run order, <see cref="Unavailable"/>/<see cref="Leftovers"/> script the refusal and leftover branches, and
    /// the guard seam lets the standing-block case run its real lifecycle. Kernel members are no-ops; CreateTun only feeds the
    /// connect scenarios a loopback pair.</summary>
    private sealed class ResetPlatform : IClientPlatform, ILeakGuard
    {
        public readonly List<string> Calls = [];
        private readonly List<string> _events = [];
        public string? Unavailable;
        public bool Leftovers;
        public int Removes;

        /// <summary>Spec #337 F1: the ordered reset/connect events (a create-TUN records here, NOT in <see cref="Calls"/> —
        /// the refusal scenarios assert the reset touched nothing) and the drain TCS pair that lets a test hold the drain open.</summary>
        public IReadOnlyList<string> Events { get { lock (_events) { return [.. _events]; } } }
        private void Event(string e) { lock (_events) { _events.Add(e); } }

        public TaskCompletionSource? DrainEntered;
        public TaskCompletionSource? DrainRelease;

        public string Name => "reset-recording";
        public ITun CreateTun()
        {
            Event("CreateTun");
            return LoopbackTun.CreatePair().A;
        }
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => null;
        public void SetupExitNodeNat() { }
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) { }
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) { }
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) { }
        public void AddTunnelRoute(IPAddress d) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void AddTunnelPrefixRoute(string cidr) { }
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
        public string? NetworkResetUnavailableReason => Unavailable;

        public void CleanupRouting()
        {
            Calls.Add("CleanupRouting");
            Event("CleanupRouting");
            DrainEntered?.TrySetResult();
            DrainRelease?.Task.Wait(TimeSpan.FromSeconds(30));
        }
        public void CleanupLeakGuardDebris() { Calls.Add("CleanupLeakGuardDebris"); Remove(); }
        public void TeardownExitNodeNat() => Calls.Add("TeardownExitNodeNat");
        public bool RoutingLeftoversPresent(bool includeLeakGuard = true)
        {
            Calls.Add($"RoutingLeftoversPresent(includeLeakGuard:{(includeLeakGuard ? "true" : "false")})");
            return Leftovers;
        }

        public void Install(GuardPolicy policy) { } // the arm/refresh flow is covered by LeakGuardLifecycleTests, not these scenarios
        public bool RemoveVerified = true; // spec #349: the scripted verdict of the guard seam — false scripts an UNVERIFIED removal (the block may still stand)
        public bool Remove() { Removes++; return RemoveVerified; }
        public bool GuardInstalled => Removes == 0; // never probed here: the lifecycle scenarios read /api/state, not the doctor
    }

    private static async Task<Stream> ContentAsync(Fixture fx, HttpMethod method, string path)
    {
        var res = await fx.SendAsync(method, path);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadAsStreamAsync();
    }

    /// <summary>A real DesktopApp + ClientWebServer over temp paths (the ApiContractGoldenTests discipline, trimmed to what the idle-run
    /// scenarios touch): <paramref name="platform"/> defaults to none (nothing here ever connects on it); <paramref name="connectOnStartProfileId"/>
    /// seeds the persisted desire BEFORE the app reads it, the deterministic ConnectOnStart refusal case.</summary>
    private sealed class Fixture : IDisposable
    {
        public readonly string Dir;
        public readonly DesktopApp App;
        public readonly ClientWebServer Web;
        public readonly HttpClient Http;

        public Fixture(IClientPlatform? platform = null, string? connectOnStartProfileId = null)
        {
            Dir = Directory.CreateTempSubdirectory("idnet-diagapi-").FullName;
            var connectionStatePath = Path.Combine(Dir, "connection-state.json");
            if (connectOnStartProfileId is not null)
            {
                File.WriteAllText(connectionStatePath, $$"""{"connectOnStart":true,"profileId":"{{connectOnStartProfileId}}"}""");
            }

            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), platform,
                Path.Combine(Dir, "update-settings.json"), connectionStatePath);
            Web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, App));
            Web.Start();
            Http = new HttpClient { BaseAddress = new Uri(Web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        }

        /// <summary>A profile straight into the store (the golden fixture's shape): a dead control port means the dial
        /// refuses deterministically — enough for the guard arm/settle lifecycle, never a real session.</summary>
        public string AddProfile(string name, int tcpPort) => App.AddProfile(new Profile
        {
            Name = name,
            Host = "127.0.0.1",
            TcpPort = tcpPort,
            UdpPort = tcpPort,
            ServerPubHex = ControlClient.ServerPubHexPlaceholder,
            NodeKeyHex = new string('b', 64),
            Network = "default",
        }).Id;

        public Task<HttpResponseMessage> SendAsync(HttpMethod m, string path, object? body = null)
        {
            var req = new HttpRequestMessage(m, path)
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", Token) },
            };
            if (body is not null)
            {
                req.Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
            }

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
