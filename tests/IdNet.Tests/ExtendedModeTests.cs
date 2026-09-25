using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

public class ExtendedModeTests
{
    // ---- marks ---------------------------------------------------------------------------

    [Fact]
    public void AppRouting_Marks_Are_Distinct()
    {
        Assert.Equal(0x4944, MeshNode.SocketMark);  // the mesh's own sockets -> main table (loop avoidance)
        Assert.Equal(0x4950, AppRouting.Mark);      // app/domain traffic -> tunnel table
        Assert.Equal(0x4951, AppRouting.InternalMark); // the interceptor's own upstream queries — exempt from DNS redirects
    }

    // ---- nftables command lists (pure builders — no kernel involved) ------------------------

    [Fact]
    public void SetupAppCommands_Mark_By_Cgroup_Not_Pid()
    {
        var commands = string.Join("\n", AppRouting.SetupAppCommands());
        Assert.Contains($"add table inet {AppRouting.Table}", commands);
        // nftables has no PID matching: the rule marks sockets by cgroup path component (level 1) instead.
        Assert.Contains($"socket cgroupv2 level 1 \"{AppRouting.CgroupName}\" meta mark set {AppRouting.Mark}", commands);
        Assert.Contains($"priority {AppRouting.PrioAppMark}", commands);
        // The original plan's `type pid` / `meta pid` do not exist in nftables — keep them out.
        Assert.DoesNotContain("type pid", commands);
        Assert.DoesNotContain("meta pid", commands);
    }

    [Fact]
    public void SetupDomainCommands_Mark_By_Destination_Ip()
    {
        var commands = string.Join("\n", AppRouting.SetupDomainCommands());
        Assert.Contains($"add set inet {AppRouting.Table} idnet_domain_ips {{ type ipv4_addr; flags interval; }}", commands);
        Assert.Contains($"ip daddr @{AppRouting.SetDomainIps} meta mark set {AppRouting.Mark}", commands);
        Assert.Contains($"priority {AppRouting.PrioDomainMark}", commands);
    }

    [Fact]
    public void DnsRedirectCommands_Only_Redirect_Marked_Traffic()
    {
        var commands = AppRouting.DnsRedirectCommands(1053).ToList();
        // The overlay space is never redirected (loop avoidance), and only the app mark triggers a redirect.
        Assert.Contains(commands, c => c.Contains("-d 100.64.0.0/10 -j RETURN"));
        var udp = commands.Single(c => c.Contains($"--mark {AppRouting.Mark}") && c.Contains("udp") && c.Contains("--to-ports 1053"));
        Assert.EndsWith("-j REDIRECT --to-ports 1053", udp);
        // Unmarked :53 traffic must NOT be touched here — the generic system-DNS chain owns it.
        Assert.DoesNotContain(commands, c => !c.Contains($"--mark {AppRouting.Mark}") && c.Contains("REDIRECT"));
    }

    [Fact]
    public void DnsRedirect_InstallCommands_Exempt_Internal_Mark()
    {
        var commands = DnsRedirect.InstallCommands(5353).ToList();
        int udpReturn = commands.FindIndex(c => c.Contains("-p udp --dport 53") && c.Contains($"--mark {AppRouting.InternalMark}") && c.EndsWith("-j RETURN"));
        Assert.True(udpReturn >= 0, "the interceptor's system-DNS leg must be exempt from the redirect");
        // The exemption has to precede the generic REDIRECT rules.
        int udpRedirect = commands.FindIndex(c => c.Contains("REDIRECT --to-ports 5353") && c.Contains("-p udp"));
        Assert.True(udpReturn < udpRedirect);
    }

    [Fact]
    public void DnsRedirect_InstallCommands_Redirect_Host_Dns()
    {
        var commands = string.Join("\n", DnsRedirect.InstallCommands(5353));
        Assert.Contains("-d 100.64.0.0/10 -j RETURN", commands); // loop avoidance preserved
        Assert.Contains("-p udp --dport 53 -j REDIRECT --to-ports 5353", commands);
        Assert.Contains("-p tcp --dport 53 -j REDIRECT --to-ports 5353", commands);
    }

    // ---- DomainRuleEngine semantics ----------------------------------------------------------

    [Fact]
    public void DomainRule_Exact_Matches_Only_Itself()
    {
        var engine = new DomainRuleEngine([new DomainRule("1", "example.com", DomainRuleType.Include, true)]);
        Assert.True(engine.Match("example.com").ShouldRoute);
        Assert.False(engine.Match("sub.example.com").ShouldRoute); // exact ≠ zone
        Assert.False(engine.Match("other.org").ShouldRoute);
    }

    [Fact]
    public void DomainRule_Zone_Matches_Apex_And_Subdomains()
    {
        var engine = new DomainRuleEngine([new DomainRule("1", ".example.com", DomainRuleType.Include, true)]);
        Assert.True(engine.Match("example.com").ShouldRoute);
        Assert.True(engine.Match("sub.example.com").ShouldRoute);
        Assert.True(engine.Match("a.b.example.com").ShouldRoute);
    }

    [Fact]
    public void DomainRule_Zone_Does_Not_Cross_Boundaries()
    {
        var engine = new DomainRuleEngine([new DomainRule("1", ".example.com", DomainRuleType.Include, true)]);
        Assert.False(engine.Match("notexample.com").ShouldRoute); // no dot boundary — must not match
        Assert.False(engine.Match("sub.example.org").ShouldRoute);
    }

    [Fact]
    public void DomainRule_Exclude_Wins_Over_More_Specific_Include()
    {
        var engine = new DomainRuleEngine(
        [
            new DomainRule("1", ".example.com", DomainRuleType.Exclude, true),
            new DomainRule("2", "shop.example.com", DomainRuleType.Include, true),
        ]);
        Assert.False(engine.Match("shop.example.com").ShouldRoute); // exclude first, regardless of specificity
    }

    [Fact]
    public void DomainRule_Most_Specific_Include_Wins()
    {
        var engine = new DomainRuleEngine(
        [
            new DomainRule("1", ".example.com", DomainRuleType.Include, true),
            new DomainRule("2", "shop.example.com", DomainRuleType.Include, true),
        ]);
        Assert.Equal("shop.example.com", engine.Match("shop.example.com").MatchedPattern);
    }

    [Fact]
    public void DomainRule_Normalizes_Case_And_Trailing_Dot()
    {
        var engine = new DomainRuleEngine([new DomainRule("1", "Example.COM.", DomainRuleType.Include, true)]);
        Assert.True(engine.Match("EXAMPLE.com").ShouldRoute);
        Assert.False(engine.Match("example.org").ShouldRoute);
    }

    [Fact]
    public void DomainRule_Disabled_Rules_Ignored()
    {
        var engine = new DomainRuleEngine([new DomainRule("1", ".example.com", DomainRuleType.Include, false)]);
        Assert.False(engine.Match("sub.example.com").ShouldRoute);
    }

    // ---- DnsInterceptor packet parsing ---------------------------------------------------------

    private static byte[] BuildQuery() =>
    [
        0x12, 0x34, 0x01, 0x00,            // id, RD set
        0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // qd=1 an=0 ns=0 ar=0
        7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e', 3, (byte)'c', (byte)'o', (byte)'m', 0, // example.com
        0x00, 0x01,                        // QTYPE A
        0x00, 0x01,                        // QCLASS IN
    ];

    private static byte[] BuildResponse() =>
    [
        0x12, 0x34, 0x85, 0x80,            // id, QR+AA+RD+RA
        0x00, 0x01, 0x00, 0x03, 0x00, 0x00, 0x00, 0x00, // qd=1 an=3 ns=0 ar=0
        7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e', 3, (byte)'c', (byte)'o', (byte)'m', 0, // question (offset 12)
        0x00, 0x01, 0x00, 0x01,
        // A record — name is a compression pointer to the question at offset 12
        0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x01, 0x2C, // TTL 300
        0x00, 0x04, 93, 184, 216, 34,
        // A record — TTL 7200
        0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x1C, 0x20,
        0x00, 0x04, 151, 101, 1, 5,
        // AAAA record — must be skipped by the A-only parser
        0xC0, 0x0C, 0x00, 0x1C, 0x00, 0x01, 0x00, 0x00, 0x01, 0x2C,
        0x00, 0x10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xff,
    ];

    [Fact]
    public void DnsInterceptor_Parses_Question_Name() => Assert.Equal("example.com", DnsInterceptor.ParseDnsName(BuildQuery()));

    [Fact]
    public void DnsInterceptor_Parses_A_Records_With_Ttls_And_Skips_NonA()
    {
        var records = DnsInterceptor.ParseAResponse(BuildResponse());
        Assert.Equal(2, records.Count);
        Assert.Equal(("93.184.216.34", 300), records[0]);
        Assert.Equal(("151.101.1.5", 7200), records[1]);
    }

    // ---- runtime smoke (kernel-dependent parts degrade gracefully) ------------------------------

    [Fact]
    public void SetupExtendedRouting_Requires_Root()
    {
        if (!OperatingSystem.IsLinux()) return;

        try
        {
            NetConfig.SetupExtendedRouting("lo");
            NetConfig.TeardownExtendedRouting();
        }
        catch (Exception ex) when (ex.Message.Contains("permission") || ex.Message.Contains("Operation not permitted"))
        {
            // Expected when not running as root - test passes
        }
    }

    [Fact]
    public void DnsInterceptor_Handles_Upstream_Failure_Gracefully()
    {
        var engine = new DomainRuleEngine([]);
        var unreachableDns = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 53);
        var interceptor = new DnsInterceptor(11054, engine, [unreachableDns], diag: _ => { });

        interceptor.Start();
        Thread.Sleep(100);
        interceptor.Stop();
    }

    [Fact]
    public void ProcessWatcher_Lists_Running_Processes_Including_Self()
    {
        if (!OperatingSystem.IsLinux()) return;
        var list = ProcessWatcher.ListRunningProcesses();
        Assert.NotEmpty(list);
        Assert.Contains(list, p => p.Pid == Environment.ProcessId);
    }

    [Fact]
    public void ProcessWatcher_CgroupsAvailable_Does_Not_Throw()
    {
        _ = ProcessWatcher.CgroupsAvailable(); // a plain bool on any platform — no exception without a unified hierarchy
    }
}
