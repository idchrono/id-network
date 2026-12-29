using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Client.Diagnostics.Trace;
using IdNet.Client.Web.Api;
using IdNet.Core.Logging;
using IdNet.Core.Mesh;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #300 (route trace), the report: the Markdown a user hands to a human or an AI agent carries every section
/// in order — Session, Target, DNS, Routing table, Gateways, Prediction, Observation, Probe, Verdict, Logs — names the
/// mismatching nodes, holds the log lines of the trace window (plus recent warn/error) within its budget, and never carries
/// a query value: the URL and a redirect's Location are rendered with their query values elided.</summary>
public sealed class RouteTraceReportTests
{
    private static readonly string[] Sections =
        ["## Session", "## Target", "## DNS", "## Routing table", "## Gateways", "## Prediction", "## Observation", "## Probe", "## Verdict", "## Logs"];

    private static async Task<(RouteTrace Trace, RouteTraceSnapshot Snapshot)> RunAsync(TraceFakeHost host, TraceFakeProbe probe, string url)
    {
        probe.Clock = host.Clock;
        Assert.True(RouteTraceTarget.TryParse(url, out var target, out _));
        var tracer = new RouteTracer(host, probe, host.Clock, () => host.Logs);
        var outcome = await tracer.RunAsync(target);
        return (outcome.Trace!, tracer.LastSnapshot!);
    }

    private static string Render(RouteTrace trace, RouteTraceSnapshot snapshot) =>
        RouteTraceReportBuilder.Build(new RouteTraceReportInput("1.2.3", "TestOS 1.0", "home", "vpn.example.net", "connected", trace, snapshot));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Mismatch_Report_Has_Every_Section_In_Order_And_Names_Both_Nodes()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Tap = new TraceFakeTap(new FlowTapResult("peer", TraceFakeHost.Y, 4, 3));
        var (trace, snapshot) = await RunAsync(host, new TraceFakeProbe(), "https://example.com/");

        var md = Render(trace, snapshot);

        var at = Sections.Select(s => md.IndexOf("\n" + s + "\n", StringComparison.Ordinal)).ToList();
        Assert.All(at, i => Assert.True(i >= 0, md));
        Assert.Equal(at.OrderBy(i => i), at); // fixed order
        Assert.Contains("status: problem", md);
        Assert.Contains("predicted frankfurt (row #1), engine sent via amsterdam", md);
        Assert.Contains($"- #1 [on] domain `example\\.com$` → gateway frankfurt ({TraceFakeHost.X})", md); // the table, node named
        Assert.Contains($"- frankfurt · {TraceFakeHost.X} · online", md);                                   // the gateways
        Assert.Contains("answeredBy: https://dns.example/dns-query", md);
        Assert.Contains("dnsChain: https://dns.example/dns-query", md);
        Assert.Contains("verdict: peer", md);
        Assert.Contains("httpStatus: 200", md);
        Assert.Equal("idnet-trace-20261123T100000Z.md", RouteTraceReportBuilder.FileName(trace.StartedUtc));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Query_Values_Never_Reach_The_Report_Or_The_Api_Json()
    {
        var host = TraceFakeHost.DomainRowToX();
        var probe = new TraceFakeProbe { Result = new TraceProbe(10, 20, 302, "https://login.example.com/cb?session=SECRET-LOC&state=x", 40, null) };
        var (trace, snapshot) = await RunAsync(host, probe, "https://example.com/account?token=SECRET-Q&page=2");

        var md = Render(trace, snapshot);
        var json = JsonSerializer.Serialize(trace, ApiJson.Options);

        Assert.Contains("url: https://example.com:443/account?token=…&page=…", md);
        Assert.Contains("location: https://login.example.com/cb?session=…&state=… (not followed)", md);
        Assert.DoesNotContain("SECRET-Q", md);
        Assert.DoesNotContain("SECRET-LOC", md);
        Assert.DoesNotContain("SECRET-Q", json); // the probe kept the query (it requested the real URL), the API shows only the elided form
        Assert.Equal("https://example.com:443/account?token=…&page=…",
            JsonDocument.Parse(json).RootElement.GetProperty("target").GetProperty("display").GetString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Logs_Section_Holds_The_Trace_Window_And_Recent_Warnings_Only()
    {
        var host = TraceFakeHost.DomainRowToX();
        var start = TraceFakeClock.Start.UtcDateTime;
        host.Logs.AddRange(
        [
            new LogEntry(start.AddHours(-1), LogLevel.Debug, "an hour-old debug line"),
            new LogEntry(start.AddMinutes(-20), LogLevel.Error, "a 20-minute-old error"),
            new LogEntry(start.AddMinutes(-5), LogLevel.Warn, "a 5-minute-old warning"),
            new LogEntry(start.AddMinutes(-5), LogLevel.Info, "a 5-minute-old info line"),
            new LogEntry(start.AddMilliseconds(500), LogLevel.Debug, "tun: probe flow left via frankfurt"),
        ]);
        var probe = new TraceFakeProbe { Result = new TraceProbe(null, null, null, null, 10_000, "connect timed out after 10000 ms") };
        var (trace, snapshot) = await RunAsync(host, probe, "https://example.com/");

        var md = Render(trace, snapshot);
        var logs = md[md.IndexOf("## Logs", StringComparison.Ordinal)..];

        Assert.Contains("no answer: connect timed out after 10000 ms", md);
        Assert.Contains("tun: probe flow left via frankfurt", logs); // every line of the trace window, debug included
        Assert.Contains("a 5-minute-old warning", logs);              // warn/error of the last 15 min
        Assert.DoesNotContain("a 5-minute-old info line", logs);
        Assert.DoesNotContain("a 20-minute-old error", logs);
        Assert.DoesNotContain("an hour-old debug line", logs);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Logs_Section_Stays_Within_Its_Budget_Keeping_The_Newest_Lines()
    {
        var host = TraceFakeHost.DomainRowToX();
        var start = TraceFakeClock.Start.UtcDateTime;
        var filler = new string('x', 1000);
        for (var i = 0; i < 200; i++)
        {
            host.Logs.Add(new LogEntry(start.AddMilliseconds(i), LogLevel.Debug, $"line {i:000} {filler}"));
        }

        var (trace, snapshot) = await RunAsync(host, new TraceFakeProbe { Result = new TraceProbe(12, 30, 200, null, 1000, null) }, "https://example.com/");
        var md = Render(trace, snapshot);
        var logs = md[(md.IndexOf("## Logs", StringComparison.Ordinal) + "## Logs".Length)..];

        Assert.True(Encoding.UTF8.GetByteCount(logs) <= RouteTraceReportBuilder.LogsBudgetBytes + 200, $"{Encoding.UTF8.GetByteCount(logs)} bytes");
        Assert.Contains("line 199", logs);        // the newest kept
        Assert.DoesNotContain("line 000", logs);   // the oldest dropped…
        Assert.Contains("[… truncated ", logs);    // …and announced
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Blocked_Trace_Still_Renders_A_Report()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Explain = _ => new RouteExplanation("block", "row", 0, null, [(0, "block", "block → refused")]);
        host.Tap = new TraceFakeTap(new FlowTapResult("refused", null, 1, 1));
        var (trace, snapshot) = await RunAsync(host, new TraceFakeProbe { Result = new TraceProbe(null, null, null, null, 3, "connect failed: connection refused (RST)") }, "http://example.com/");

        var md = Render(trace, snapshot);

        Assert.Contains("status: blocked", md);
        Assert.Contains("- row #1 block — block → refused", md);
        Assert.Contains("tls: (plain http)", md);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Report_Says_Whether_The_Mapping_Predates_The_Trace_And_States_An_Observation_Problem()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Facts = host.Facts! with { ObservationActive = false, ObservationInertReason = "pf disabled", ObservationBefore = [] };
        var (trace, snapshot) = await RunAsync(host, new TraceFakeProbe(), "https://example.com/account?token=SECRET-Q&page=2");

        var md = Render(trace, snapshot);

        Assert.Contains("mappedBefore: no", md);                       // spec #312: the trace's own lookup made the mapping
        Assert.Contains("observedDomains: www.example.com", md);
        Assert.Contains("- DNS observation is not running", md);       // the problem flows into the verdict block (reason included)
        Assert.Contains("(pf disabled)", md);
        Assert.Contains("url: https://example.com:443/account?token=…&page=…", md); // query elision unchanged
        Assert.DoesNotContain("SECRET-Q", md);
        var at = Sections.Select(s => md.IndexOf("\n" + s + "\n", StringComparison.Ordinal)).ToList();
        Assert.All(at, i => Assert.True(i >= 0, md));
        Assert.Equal(at.OrderBy(i => i), at);                          // every existing section, still in order
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Mapped_Before_Trace_Reports_MappedBefore_As_Yes()
    {
        var (trace, snapshot) = await RunAsync(TraceFakeHost.DomainRowToX(), new TraceFakeProbe(), "https://example.com/");

        var md = Render(trace, snapshot);

        Assert.True(trace.Dns.MappedBefore);
        Assert.Contains("mappedBefore: yes", md);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Report_Renders_Without_A_Snapshot()
    {
        var trace = new RouteTrace("t", TraceFakeClock.Start.UtcDateTime, 5, new RouteTraceTarget("https", "example.com", 443, "/"),
            new TraceSession("system", "udp", null, null, "a", "a"),
            new TraceDns("os", null, false, 1, [], null, [], false, "boom"),
            new TracePrediction("none", "none", "none", null, null, null, []),
            new TraceObservation(false, null, null, 0, 0), TraceProbe.NotRun("not attempted"), [], new TraceVerdict("problem", ["DNS failure: boom"]));

        var md = RouteTraceReportBuilder.Build(new RouteTraceReportInput("1", "os", null, null, "connected", trace, null));

        Assert.Contains("## Routing table\n\n(not captured)", md);
        Assert.Contains("- DNS failure: boom", md);
        Assert.Contains("(no log lines in the trace window", md);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Location_Keeps_Its_Path_And_Loses_Its_Query_Values()
    {
        Assert.Equal("/next?a=…", RouteTraceReportBuilder.ElideUrl("/next?a=1#frag"));
        Assert.Equal("https://x.example/", RouteTraceReportBuilder.ElideUrl("https://x.example/"));
        Assert.Equal(IPAddress.Loopback.ToString(), RouteTraceReportBuilder.ElideUrl("127.0.0.1"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Location_Never_Carries_Its_Fragment_Userinfo_Or_A_Bare_Query_Token()
    {
        // A sign-in redirect commonly carries a token in the fragment or the userinfo, with or without a query.
        Assert.Equal("https://sso.example/cb", RouteTraceReportBuilder.ElideUrl("https://sso.example/cb#access_token=abc123"));
        Assert.Equal("https://sso.example/cb", RouteTraceReportBuilder.ElideUrl("https://user:pa55@sso.example/cb#x"));
        Assert.Equal("//sso.example/cb?code=…", RouteTraceReportBuilder.ElideUrl("//user@sso.example/cb?code=s3cr3t#state=xyz"));
        Assert.Equal("/cb?…&next=…", RouteTraceReportBuilder.ElideUrl("/cb?AbCdEf123&next=/home"));
    }
}
