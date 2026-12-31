using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Diagnostics.Trace;
using IdNet.Client.Platform;
using IdNet.Client.Web.Api;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #300 (route trace), the web API: POST /api/diag/trace answers 400 for a URL it will not request, 409 with the
/// reason when it cannot trace (not connected, an exit node, a trace already running, a host without the desktop seam —
/// Android), 200 with the trace otherwise; GET /api/diag/trace/report is the last trace as a Markdown attachment (404 before
/// any); the steps stream as SSE "trace-progress" frames; and /api/state.platform.routeTrace tells the SPA whether the tab
/// exists. Real DesktopApp over temp paths, the engine never connected — the connected scenarios swap in the tracer's fakes.</summary>
public sealed class RouteTraceApiTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-trace-api-").FullName;
    private readonly List<DesktopApp> _apps = [];

    private DesktopApp NewApp(IClientPlatform? platform = null)
    {
        var app = TestClientApp.Create(Path.Combine(_dir, $"profiles{_apps.Count}.json"), Path.Combine(_dir, $"stats{_apps.Count}.json"),
            Path.Combine(_dir, $"routing{_apps.Count}.json"),
            platform, Path.Combine(_dir, $"update{_apps.Count}.json"), Path.Combine(_dir, $"conn{_apps.Count}.json"));
        _apps.Add(app);
        return app;
    }

    public void Dispose()
    {
        foreach (var app in _apps)
        {
            app.Engine.Shutdown();
            app.Dispose();
        }

        try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
    }

    private static ApiRequest Post(string? body) => new("POST", "/api/diag/trace", new Dictionary<string, string>(), body);

    private static async Task<ApiResponse> CallAsync(DesktopApp app, string method, string path, string? body = null)
    {
        Assert.True(ClientApiRegistry.TryFind(method, path, out var route, out var id));
        return await route!.Handler(new ApiRequest(method, path, new Dictionary<string, string>(), body, id), app);
    }

    private static JsonElement Json(ApiResponse res) => JsonSerializer.SerializeToElement(res.Body, ApiJson.Options);

    private static RouteTracer FakeTracer(TraceFakeHost? host = null) =>
        new(host ??= TraceFakeHost.DomainRowToX(), new TraceFakeProbe(), host.Clock, () => []);

    // ---- 400 -----------------------------------------------------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("{\"url\":\"ftp://example.com/\"}", "enter an http(s) URL")]
    [InlineData("{\"url\":\"https://user:pass@example.com/\"}", "user:pass@ is not accepted")]
    [InlineData("{}", "enter an http(s) URL")]
    [InlineData("{not json", "enter an http(s) URL")]
    [InlineData("", "enter an http(s) URL")]
    public async Task An_Unusable_Url_Is_A_400_And_Nothing_Runs(string body, string error)
    {
        var host = TraceFakeHost.DomainRowToX();
        var probe = new TraceFakeProbe();
        var res = await DiagApi.TraceAsync(Post(body), new RouteTracer(host, probe), null);

        Assert.Equal(ApiStatus.BadRequest, res.Status);
        Assert.Equal(error, Json(res).GetProperty("error").GetString());
        Assert.Equal(0, probe.Runs);
        Assert.Equal(0, host.SessionLookups);
    }

    // ---- 409 -----------------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Disconnected_Or_Exit_Node_Session_Is_A_409_Naming_The_Reason()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Facts = null;
        var disconnected = await DiagApi.TraceAsync(Post("{\"url\":\"https://example.com/\"}"), new RouteTracer(host, new TraceFakeProbe()), null);
        host.Facts = new TraceSessionFacts(true, "system", [], "udp", null, null);
        var exitNode = await DiagApi.TraceAsync(Post("{\"url\":\"https://example.com/\"}"), new RouteTracer(host, new TraceFakeProbe()), null);

        Assert.Equal(ApiStatus.Conflict, disconnected.Status);
        Assert.Equal("connect first", Json(disconnected).GetProperty("error").GetString());
        Assert.Equal(ApiStatus.Conflict, exitNode.Status);
        Assert.Equal("this device is an exit node", Json(exitNode).GetProperty("error").GetString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Second_Trace_While_One_Runs_Is_A_409()
    {
        var host = TraceFakeHost.DomainRowToX();
        var probe = new TraceFakeProbe { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var tracer = new RouteTracer(host, probe, host.Clock, () => []);

        var first = DiagApi.TraceAsync(Post("{\"url\":\"https://example.com/\"}"), tracer, null);
        await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = await DiagApi.TraceAsync(Post("{\"url\":\"https://example.com/\"}"), tracer, null);
        probe.Gate.SetResult();
        var firstRes = await first.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ApiStatus.Conflict, second.Status);
        Assert.Equal("a trace is already running", Json(second).GetProperty("error").GetString());
        Assert.Equal(ApiStatus.Ok, firstRes.Status);
    }

    // ---- the platform gate (Android vs desktop) ----------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Host_Without_The_Desktop_Seam_Reports_No_Route_Trace_And_Refuses_It()
    {
        var app = NewApp(); // NoClientPlatform implements no IClientDiagnostics — exactly Android's position

        var platform = JsonSerializer.SerializeToElement(app.GetState(), ApiJson.Options).GetProperty("platform");
        var res = await CallAsync(app, "POST", "/api/diag/trace", "{\"url\":\"https://example.com/\"}");

        Assert.False(platform.GetProperty("routeTrace").GetBoolean());
        Assert.Equal("route trace is desktop-only", platform.GetProperty("routeTraceReason").GetString());
        Assert.Equal(ApiStatus.Conflict, res.Status);
        Assert.Equal("route trace is desktop-only", Json(res).GetProperty("error").GetString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Desktop_Host_Reports_Route_Trace_And_Asks_To_Connect_While_Idle()
    {
        var app = NewApp(new DesktopPlatform());

        var platform = JsonSerializer.SerializeToElement(app.GetState(), ApiJson.Options).GetProperty("platform");
        var res = await CallAsync(app, "POST", "/api/diag/trace", "{\"url\":\"https://example.com/\"}");

        Assert.True(platform.GetProperty("routeTrace").GetBoolean());
        Assert.False(platform.TryGetProperty("routeTraceReason", out _)); // null is omitted on the wire
        Assert.Equal(ApiStatus.Conflict, res.Status);
        Assert.Equal("connect first", Json(res).GetProperty("error").GetString());
    }

    // ---- 200 + report + SSE --------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Trace_Answers_200_Streams_Progress_And_Its_Report_Downloads()
    {
        var app = NewApp(new DesktopPlatform());
        var host = TraceFakeHost.DomainRowToX();
        host.Tap = new TraceFakeTap(new FlowTapResult("peer", TraceFakeHost.Y, 4, 3)); // a mismatch: the report is the point
        app.RouteTracer = FakeTracer(host);
        var frames = new List<(string Name, string Data)>();
        using var sub = EventStreams.Subscribe(app, (name, data) => { lock (frames) { frames.Add((name, data)); } });

        var before = await CallAsync(app, "GET", "/api/diag/trace/report");
        var res = await CallAsync(app, "POST", "/api/diag/trace", "{\"url\":\"https://example.com/\"}");
        var report = await CallAsync(app, "GET", "/api/diag/trace/report");

        Assert.Equal(ApiStatus.NotFound, before.Status);
        Assert.Equal("no trace yet", Json(before).GetProperty("error").GetString());

        Assert.Equal(ApiStatus.Ok, res.Status);
        var body = Json(res);
        Assert.Equal("problem", body.GetProperty("verdict").GetProperty("status").GetString());
        Assert.Equal(TraceFakeHost.X, body.GetProperty("predicted").GetProperty("nodeId").GetString());
        Assert.Equal(TraceFakeHost.Y, body.GetProperty("observed").GetProperty("nodeId").GetString());

        List<(string Name, string Data)> progress;
        lock (frames)
        {
            progress = frames.Where(f => f.Name == "trace-progress").ToList();
        }

        Assert.Equal("{\"step\":\"dns\",\"status\":\"running\"}", progress[0].Data);
        Assert.Equal("{\"step\":\"verdict\",\"status\":\"fail\"}", progress[^1].Data);

        Assert.Equal(ApiStatus.Ok, report.Status);
        Assert.Equal("text/markdown; charset=utf-8", report.ContentType);
        Assert.Equal("attachment; filename=\"idnet-trace-20261123T100000Z.md\"", report.ContentDisposition);
        using var ms = new MemoryStream();
        await report.StreamBody!(ms, CancellationToken.None);
        var md = Encoding.UTF8.GetString(ms.ToArray());
        foreach (var section in new[] { "Session", "Routing table", "DNS", "Prediction", "Observation", "Probe", "Gateways", "Logs" })
        {
            Assert.Contains($"\n## {section}\n", md);
        }

        Assert.Contains("predicted frankfurt (row #1), engine sent via amsterdam", md);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Blocked_Trace_Is_200_And_Its_Report_Downloads()
    {
        var app = NewApp(new DesktopPlatform());
        var host = TraceFakeHost.DomainRowToX();
        host.Explain = _ => new RouteExplanation("block", "row", 0, null, [(0, "block", "block → refused")]);
        host.Tap = new TraceFakeTap(new FlowTapResult("refused", null, 1, 1));
        app.RouteTracer = new RouteTracer(host, new TraceFakeProbe { Result = new TraceProbe(null, null, null, null, 2, "connect failed: connection refused (RST)") }, host.Clock, () => []);

        var res = await CallAsync(app, "POST", "/api/diag/trace", "{\"url\":\"https://example.com/\"}");
        var report = await CallAsync(app, "GET", "/api/diag/trace/report");

        Assert.Equal(ApiStatus.Ok, res.Status);
        Assert.Equal("blocked", Json(res).GetProperty("verdict").GetProperty("status").GetString());
        Assert.Equal(ApiStatus.Ok, report.Status);
    }

    /// <summary>A desktop OS layer: the kernel seam as a no-op recorder plus the read-only diagnostics seam.</summary>
    private sealed class DesktopPlatform : IClientPlatform, IClientDiagnostics
    {
        public string Name => "desktop-test";
        public ITun CreateTun() => LoopbackTun.CreatePair().A;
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
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
        public DiagProbeResult TunProbe() => new(true, "test");
        public DiagProbeResult RoutingProbe(TunnelRouting? active) => new(true, "test");
        public LeakGuardObserved? LeakGuardProbe(IdNet.Core.Net.GuardPolicy? expected) => null;
    }
}
