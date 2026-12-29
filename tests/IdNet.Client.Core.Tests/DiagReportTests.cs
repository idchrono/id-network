using System.Text;
using IdNet.Client.Cli;
using IdNet.Client.Diagnostics;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Logging;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan #171: the one-file AI-ready diagnostic report. Builder-level proofs are golden-shaped strings over a
/// fabricated <see cref="DiagReportInput"/> (no app, no sockets); the download route lives in DiagnosticsApiTests where
/// the real DesktopApp+web fixture already stands.</summary>
public class DiagReportTests
{
    private static readonly DateTime Now = new(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);

    private static Engine.DnsObservationStatus Frame(long receiveErrors = 7) =>
        new(Port: 15353, Mode: "doh", RedirectInstalled: true, ForwardedQueries: 42, FailedForwards: 2, AnsweredLocal: 7, MappedNames: 1, Recent: [], CapturedDomainCount: 3,
            DnsMode: "dns-forwarding", DnsProviders: ["https://cloudflare.example/dns-query"], DnsPinned: [["203.0.113.53"]],
            DoH: new DohStats(Now.AddHours(-1), 4, "upstream timeout"), ReceiveErrors: receiveErrors, BindAddress: "127.0.0.54");

    private static DiagReportInput Input(
        IReadOnlyList<LogEntry>? logs = null,
        DiagRunReport? run = null,
        StatsSnapshot? stats = null) =>
        new(
            Version: "2026.11.13.115500",
            Os: "Linux 6.12 #1 SMP",
            ProfileName: "home",
            ServerHost: "mesh.example",
            State: "connected",
            Status: "connected — 3 peers",
            OverlayIp: "100.64.0.9",
            Subnet: "100.64.0.0/10",
            NodeId: "aa11bb22",
            LeakGuard: true,
            ExitNode: false,
            Transport: "udp",
            DnsConfiguredMode: "dns-forwarding",
            DnsProviders: ["https://cloudflare.example/dns-query"],
            Stats: stats ?? new StatsSnapshot(0, 0, null, null!, [], [], Dns: Frame()),
            LastDiagRun: run,
            Redirect: new DnsRedirectObserved(true, true, 15353, true, "REDIRECT → :15353, OUTPUT jump ok, guard-allow ok"),
            GuardDetail: "4 rules, deny in force, allow-list matches",
            LogTail: logs ?? [],
            NowUtc: Now);

    private static LogEntry Log(LogLevel level, DateTime at, string message) => new(at, level, message);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Golden_Sections_In_Order_With_Counters_And_Run_And_Log_Filtering()
    {
        var run = new DiagRunReport("r1", Now.AddMinutes(-5), 1200,
        [
            new DiagLayerReport(DiagLayer.Dns,
            [
                new DiagCheckResult("mesh-dns", DiagLayer.Dns, "t", DiagStatus.Pass, "answered", null, 4),
                new DiagCheckResult("system-dns-path", DiagLayer.Dns, "t", DiagStatus.Fail, "resolver not answering", "reconnect the session", 9),
            ]),
        ]);
        var logs = new[]
        {
            Log(LogLevel.Warn, Now.AddMinutes(-10), "dns-path: resolver silent · mode dns-forwarding/dns-forwarding"),
            Log(LogLevel.Error, Now.AddMinutes(-9), "control link dropped"),
            Log(LogLevel.Info, Now.AddMinutes(-9), "info line must never ride"),
            Log(LogLevel.Debug, Now.AddMinutes(-9), "some debug noise must never ride"),
            Log(LogLevel.Debug, Now.AddMinutes(-8), "stats: rx=1 tx=2 dns fwd=42"),
        };

        var doc = DiagReportBuilder.Build(Input(logs: logs, run: run));

        var state = doc.IndexOf("\n## state\n", StringComparison.Ordinal);
        var dns = doc.IndexOf("\n## dns\n", StringComparison.Ordinal);
        var doctor = doc.IndexOf("\n## doctor\n", StringComparison.Ordinal);
        var platform = doc.IndexOf("\n## platform\n", StringComparison.Ordinal);
        var logSection = doc.IndexOf("\n## logs\n", StringComparison.Ordinal);
        Assert.StartsWith("# idnet diagnostic report", doc, StringComparison.Ordinal);
        Assert.True(0 < state && state < dns && dns < doctor && doctor < platform && platform < logSection);

        Assert.Contains("receiveErrors: 7", doc, StringComparison.Ordinal); // the #171 tell rides the dns section
        Assert.Contains("bindAddress: 127.0.0.54", doc, StringComparison.Ordinal);
        Assert.Contains("mesh-dns · pass · answered", doc, StringComparison.Ordinal);
        Assert.Contains("system-dns-path · fail · resolver not answering", doc, StringComparison.Ordinal);
        Assert.Contains("hint: reconnect the session", doc, StringComparison.Ordinal);
        Assert.Contains("REDIRECT → :15353", doc, StringComparison.Ordinal); // platform details verbatim
        var logBlock = doc[logSection..];
        Assert.Contains("[warn] dns-path: resolver silent", logBlock, StringComparison.Ordinal);
        Assert.Contains("[error] control link dropped", logBlock, StringComparison.Ordinal);
        Assert.Contains("[debug] stats: rx=1", logBlock, StringComparison.Ordinal); // the heartbeat exception rides along
        Assert.DoesNotContain("info line must never ride", doc, StringComparison.Ordinal);
        Assert.DoesNotContain("some debug noise", doc, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void No_Run_Yet_And_No_Resolver_Stay_Honest_Not_Broken()
    {
        var doc = DiagReportBuilder.Build(Input(stats: new StatsSnapshot(0, 0, null, null!, [], [], Dns: null)));
        Assert.Contains("no run yet", doc, StringComparison.Ordinal);
        Assert.Contains("resolver: not running", doc, StringComparison.Ordinal);
        Assert.Contains("effective: dns-forwarding (no live resolver", doc, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Logs_Section_Is_Capped_And_Announces_Truncation()
    {
        // ~600 KiB of warn lines: only the newest fit under the 256 KiB budget; the older tail is announced, never silent.
        var logs = Enumerable.Range(0, 4000)
            .Select(i => Log(LogLevel.Warn, Now.AddSeconds(-i), $"warn {i} {new string('w', 120)}")) // all inside the 24 h window: newest is i=0
            .ToList();

        var doc = DiagReportBuilder.Build(Input(logs: logs));

        var logBlock = doc[doc.IndexOf("\n## logs\n", StringComparison.Ordinal)..];
        Assert.Matches(@"\[… truncated \d+ earlier lines …\]", logBlock);
        Assert.True(Encoding.UTF8.GetByteCount(logBlock) <= DiagReportBuilder.LogsBudgetBytes + 4096,
            $"log block ballooned to {Encoding.UTF8.GetByteCount(logBlock)} bytes");
        Assert.Contains("warn 0 ", logBlock, StringComparison.Ordinal); // NEWEST first — the fresh end survives the cut
        Assert.DoesNotContain("warn 3999", logBlock, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Secrets_In_Non_Whitelisted_Corners_Never_Reach_The_Document()
    {
        const string planted = "secret-token-9f8e7d6c";
        var logs = new[]
        {
            Log(LogLevel.Info, Now.AddMinutes(-1), $"web token {planted} accepted"), // filtered by level
            Log(LogLevel.Warn, Now.AddHours(-48), $"stale warn mentioning {planted}"), // filtered by the 24 h window
            Log(LogLevel.Debug, Now.AddHours(-20), "stats: rx=1 tx=1"), // the one debug kind that may ride — clean at the source by design of the writer
            Log(LogLevel.Debug, Now.AddMinutes(-2), $"unrelated debug noise {planted}"), // debug never rides except stats: lines
        };

        var doc = DiagReportBuilder.Build(Input(logs: logs));
        Assert.DoesNotContain(planted, doc, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Heartbeats_Come_From_The_Busiest_Warn_Hour_And_Are_Limited()
    {
        var quiet = Enumerable.Range(0, 10).Select(i => Log(LogLevel.Debug, Now.AddHours(-6).AddMinutes(i), "stats: quiet hour")).ToList();
        var loudHour = Now.AddHours(-2);
        var warns = Enumerable.Range(0, 8).Select(i => Log(LogLevel.Warn, loudHour.AddMinutes(i), "boom")).ToList();
        var loudHeartbeats = Enumerable.Range(0, 9).Select(i => Log(LogLevel.Debug, loudHour.AddMinutes(20 + i), $"stats: loud {i}")).ToList();

        var doc = DiagReportBuilder.Build(Input(logs: [.. quiet, .. warns, .. loudHeartbeats]));

        var logBlock = doc[doc.IndexOf("\n## logs\n", StringComparison.Ordinal)..];
        Assert.DoesNotContain("quiet hour", logBlock, StringComparison.Ordinal); // the quiet hour's heartbeats are not the interesting ones
        Assert.Equal(DiagReportBuilder.HeartbeatLimit, logBlock.Split("stats: loud ").Length - 1);
        Assert.Contains("stats: loud 8", logBlock, StringComparison.Ordinal); // the NEWEST of the busiest hour survive
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void FileName_Carries_Utc_Stamp_And_Extension()
    {
        Assert.Equal("idnet-diag-20261113T120000Z.md", DiagReportBuilder.FileName(Now));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cli_Usage_Grows_The_Report_Line()
    {
        var usage = CliUsage.For("idnet", "test tagline", includeRun: false);
        Assert.Contains("doctor report [file]", usage, StringComparison.Ordinal);
    }
}
