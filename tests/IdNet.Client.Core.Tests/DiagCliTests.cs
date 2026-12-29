using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.Cli;
using Xunit;

namespace IdNet.Tests;

/// <summary>The one-shot <c>doctor</c> CLI (plan diagnostics-doctor-page step 4): pure report-JSON → table-row/hint
/// rendering, the exit-code matrix (all-pass = 0, any fail = 1, warns-only = 0), usage errors (= 2) and an end-to-end
/// smoke over a loopback HttpListener standing in for the running instance's /api/diag/run — covering Bearer auth,
/// the unauthorized hint wording, the unreachable message and the verbatim --json passthrough. Console-swapping facts
/// ride the serialized collection like the other CLI suites.</summary>
// Issue #628: was "WatcherSerial" — a lane with no other member, while RunCli swaps the very process-wide
// statics engine-shared serializes (the Console capture + the ConfigPaths override). In parallel with that lane
// it cross-captured CLI output (the --json test captured a status run's table) and raced the token-file
// directory (the status test's token read landed in the swapper's dir → 401 → exit 1) — both observed under
// full-suite load. The other CLI suites live in engine-shared; this class touches the same connected component.
[Collection("engine-shared")]
public class DiagCliTests
{
    // A canned /api/diag/run body in the golden shape (cf. goldens/diag-last-after-run.json): pass, fail+hint, skip
    // and warn(+hint-that-must-not-render) rows across three layers.
    private const string ReportWithFail = """
        {"runId":"r1","startedUtc":"2026-10-27T10:00:00Z","durationMs":123,"layers":[
          {"layer":"server","checks":[{"id":"server-tcp","layer":"server","title":"Server control port reachable","status":"pass","detail":"connected in 12 ms","durationMs":12}]},
          {"layer":"controlPlane","checks":[{"id":"control-session","layer":"controlPlane","title":"Control session registered and alive","status":"fail","detail":"not connected (state: idle)","hint":"start a connection first — every higher layer rides on this session","durationMs":1}]},
          {"layer":"dns","checks":[
            {"id":"mesh-dns","layer":"dns","title":"Mesh zone answers locally","status":"skip","detail":"blocked by control-session","durationMs":0},
            {"id":"doh-reachability","layer":"dns","title":"DNS-over-HTTPS provider reachable","status":"warn","detail":"degraded to system mode","hint":"a warn never renders a hint line","durationMs":2}]}
        ]}
        """;

    private const string ReportAllPass = """
        {"runId":"r2","startedUtc":"2026-10-27T10:00:00Z","durationMs":40,"layers":[
          {"layer":"server","checks":[{"id":"server-tcp","layer":"server","title":"Server control port reachable","status":"pass","detail":"connected in 9 ms","durationMs":9}]},
          {"layer":"controlPlane","checks":[{"id":"control-session","layer":"controlPlane","title":"Control session registered and alive","status":"pass","detail":"up, last rx 2 s ago","durationMs":1}]}
        ]}
        """;

    private const string ReportWarnsOnly = """
        {"runId":"r3","startedUtc":"2026-10-27T10:00:00Z","durationMs":55,"layers":[
          {"layer":"dns","checks":[{"id":"doh-reachability","layer":"dns","title":"DNS-over-HTTPS provider reachable","status":"warn","detail":"degraded to system mode","hint":"reconnect to re-install doh","durationMs":5}]},
          {"layer":"health","checks":[{"id":"data-plane-health","layer":"health","title":"Receive path alive","status":"skip","detail":"no session","durationMs":0}]}
        ]}
        """;

    // ---- pure rendering (ParseReport) ---------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ParseReport_Projects_Rows_In_Layer_Order_With_Status_And_Detail()
    {
        var view = DiagCommand.ParseReport(ReportWithFail);

        Assert.Equal(new[] { "controlPlane", "control-session", "fail", "not connected (state: idle)" }, view.Rows[1]);
        Assert.Equal(new[] { "dns", "mesh-dns", "skip", "blocked by control-session" }, view.Rows[2]);
        Assert.Equal(4, view.Rows.Length); // one per check, layers flattened in document order
        Assert.True(view.HasFail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ParseReport_Attaches_Hints_Only_Under_Failed_Rows()
    {
        var view = DiagCommand.ParseReport(ReportWithFail);

        Assert.Null(view.Notes[0]); // pass row has no hint at all
        Assert.Equal("start a connection first — every higher layer rides on this session", view.Notes[1]); // fail row's hint
        Assert.Null(view.Notes[2]); // skip row without hint
        Assert.Null(view.Notes[3]); // the warn row carries a hint in JSON — it must NOT render under non-fail rows
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ParseReport_Exit_Flag_Matrix_AllPass_Zero_OneFail_One_WarnsOnly_Zero()
    {
        static int ExitCode(string body) => DiagCommand.ParseReport(body).HasFail ? 1 : 0;

        Assert.Equal(0, ExitCode(ReportAllPass));
        Assert.Equal(1, ExitCode(ReportWithFail));
        Assert.Equal(0, ExitCode(ReportWarnsOnly)); // warns and skips never fail the command
    }

    // ---- usage errors ---------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task BadWebPort_Is_A_Usage_Error_Exit_2()
    {
        var (_, err, code) = await RunCli(["doctor", "--web-port", "not-a-number"]);
        Assert.Equal(2, code);
        Assert.Contains("error: bad --web-port 'not-a-number'", err);
    }

    // ---- end-to-end smoke against a loopback stub of the running instance ------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doctor_Prints_Checklist_Table_With_Hint_Under_Failed_Row_And_Exits_1()
    {
        using var stub = new StubDiagApi(token: "tok", body: ReportWithFail);
        var (o, _, code) = await RunCli(["doctor", "--web-port", PortOf(stub.Prefix), "--web-token", "tok"]);

        Assert.Equal(1, code); // one check failed
        var lines = o.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        Assert.Contains("LAYER", lines[0]);
        Assert.Contains("CHECK", lines[0]);
        Assert.Contains("STATUS", lines[0]);
        Assert.Contains("DETAIL", lines[0]);
        Assert.Contains(lines, l => l.Contains("server-tcp") && l.Contains("pass") && l.Contains("connected in 12 ms"));
        Assert.Contains(lines, l => l.Contains("mesh-dns") && l.Contains("skip"));
        var failIdx = lines.FindIndex(l => l.Contains("control-session"));
        Assert.True(failIdx >= 0);
        Assert.StartsWith("hint: start a connection first", lines[failIdx + 1].TrimStart()); // hint rides directly under the fail row
        Assert.StartsWith(" ", lines[failIdx + 1]); // and is indented past the LAYER column
        Assert.DoesNotContain("a warn never renders a hint line", o);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doctor_Exits_0_On_AllPass_And_On_WarnsOnly()
    {
        using var passStub = new StubDiagApi(token: "tok", body: ReportAllPass);
        var (_, _, passCode) = await RunCli(["doctor", "--web-port", PortOf(passStub.Prefix), "--web-token", "tok"]);
        Assert.Equal(0, passCode);

        using var warnStub = new StubDiagApi(token: "tok", body: ReportWarnsOnly);
        var (warnOut, _, warnCode) = await RunCli(["doctor", "--web-port", PortOf(warnStub.Prefix), "--web-token", "tok"]);
        Assert.Equal(0, warnCode);
        Assert.Contains("degraded to system mode", warnOut); // warns still show their detail…
        Assert.DoesNotContain("reconnect to re-install doh", warnOut); // …but no hint line under them
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doctor_Json_Prints_Raw_Body_Verbatim_And_Keeps_Fail_Exit_Code()
    {
        using var stub = new StubDiagApi(token: "tok", body: ReportWithFail);
        var (o, _, code) = await RunCli(["doctor", "--json", "--web-port", PortOf(stub.Prefix), "--web-token", "tok"]);

        Assert.Equal(1, code);
        Assert.Equal(ReportWithFail, o.TrimEnd('\r', '\n')); // verbatim — the only addition is the trailing newline
        using var doc = JsonDocument.Parse(o); // and it parses as-is
        Assert.Equal("r1", doc.RootElement.GetProperty("runId").GetString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doctor_Unauthorized_Mirrors_Peers_Wording_And_Exits_1()
    {
        using var stub = new StubDiagApi(token: "right", body: ReportAllPass);
        var (_, err, code) = await RunCli(["doctor", "--web-port", PortOf(stub.Prefix), "--web-token", "wrong"]);
        Assert.Equal(1, code);
        // Plan manage-running-client task 10: the hint names the three REAL token sources — the "printed when …
        // started" claim died with task 04 (a generated token is never printed). The wording is pinned up to the
        // token-file path, whose directory another parallel suite may be overriding at this instant; the exact
        // path-through-an-override is pinned by OneShotTokenFallbackTests.
        Assert.Contains("error: unauthorized — pass --web-token TOKEN, set IDNET_WEB_TOKEN, or put the token in ", err);
        Assert.EndsWith("web-token", err.Split('\n').Single(l => l.StartsWith("error: unauthorized", StringComparison.Ordinal)).TrimEnd('\r'));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doctor_Unreachable_Instance_Mirrors_Peers_Message_And_Exits_1()
    {
        var deadPort = FreePort(); // bound once then released — nothing listens there
        var (_, err, code) = await RunCli(["doctor", "--web-port", deadPort.ToString(), "--web-token", "tok"]);
        Assert.Equal(1, code);
        Assert.Contains($"cannot reach the running idnet-client-test web ui at 127.0.0.1:{deadPort}", err);
    }

    // ---- harness -----------------------------------------------------------------------------------------------

    private static string PortOf(string prefix) => new Uri(prefix).Port.ToString();

    /// <summary>Runs DiagCommand with both consoles redirected (same pattern as the doctor CLI facts).</summary>
    private static async Task<(string Out, string Error, int Code)> RunCli(string[] args)
    {
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        var prevDir = ConfigPaths.OverrideDirectory;
        // #447: the one-shot target resolves off the token file's URL line — an empty fixture dir keeps a real
        // config dir (and any {url}\n{token} file in it) from steering the target (the ManageCliTests discipline).
        var dir = Directory.CreateTempSubdirectory("idnet-diag-cli-").FullName;
        try
        {
            Console.SetOut(@out);
            Console.SetError(err);
            ConfigPaths.OverrideDirectory = dir;
            var code = await DiagCommand.RunAsync(args, "idnet-client-test");
            return (@out.ToString(), err.ToString(), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
            ConfigPaths.OverrideDirectory = prevDir;
            try { Directory.Delete(dir, true); } catch { /* temp cleanup */ }
        }
    }

    private static string FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port.ToString();
    }

    /// <summary>Loopback HttpListener standing in for the running instance's POST /api/diag/run: answers 401 unless the
    /// request carries the expected Bearer token, 404 on any other path/method, else the canned report body.</summary>
    private sealed class StubDiagApi : IDisposable
    {
        private readonly HttpListener _listener = new();

        public string Prefix { get; }
        public int RequestsSeen { get; private set; }

        public StubDiagApi(string token, string body)
        {
            Prefix = $"http://127.0.0.1:{FreePort()}/";
            _listener.Prefixes.Add(Prefix);
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; } // Stop() mid-wait
                    RequestsSeen++;
                    var authed = ctx.Request.Headers["Authorization"] == $"Bearer {token}";
                    var (status, payload) = ctx.Request.HttpMethod != "POST" || ctx.Request.Url!.AbsolutePath != "/api/diag/run"
                        ? (404, """{"error":"not found"}""")
                        : !authed ? (401, """{"error":"unauthorized"}""")
                        : (200, body);
                    var bytes = Encoding.UTF8.GetBytes(payload);
                    ctx.Response.StatusCode = status;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            });
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { /* already stopped */ }
            try { _listener.Close(); } catch { /* already closed */ }
        }
    }
}
