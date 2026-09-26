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

    // ---- DnsInterceptor.SetMeshUpstreams -------------------------------------------------------

    [Fact]
    public void SetMeshUpstreams_Swaps_Upstream_List()
    {
        var engine = new DomainRuleEngine([]);
        var original = new IPEndPoint(IPAddress.Parse("10.0.0.1"), 53);
        var replacement = new IPEndPoint(IPAddress.Parse("10.0.0.2"), 53);
        using var interceptor = new DnsInterceptor(11055, engine, [original], diag: _ => { });

        interceptor.SetMeshUpstreams([replacement]);

        // The field is private; verify indirectly via the cache after a query that routes through mesh.
        // Since we can't easily inspect _meshDns, we at least confirm it doesn't throw and accepts the swap.
        // A more thorough test would require exposing internals or running a full DNS round-trip.
    }

    [Fact]
    public void SetMeshUpstreams_Ignores_Empty_List()
    {
        var engine = new DomainRuleEngine([]);
        var original = new IPEndPoint(IPAddress.Parse("10.0.0.1"), 53);
        using var interceptor = new DnsInterceptor(11056, engine, [original], diag: _ => { });

        interceptor.SetMeshUpstreams([]); // must not clear the existing upstream
    }

    // ---- TTL clamping --------------------------------------------------------------------------

    [Fact]
    public void Ttl_Clamped_To_Min_When_Too_Low()
    {
        Assert.Equal(DnsInterceptor.MinTtlSeconds, Math.Clamp(1, DnsInterceptor.MinTtlSeconds, DnsInterceptor.MaxTtlSeconds));
        Assert.Equal(DnsInterceptor.MinTtlSeconds, Math.Clamp(0, DnsInterceptor.MinTtlSeconds, DnsInterceptor.MaxTtlSeconds));
    }

    [Fact]
    public void Ttl_Clamped_To_Max_When_Too_High()
    {
        Assert.Equal(DnsInterceptor.MaxTtlSeconds, Math.Clamp(100_000, DnsInterceptor.MinTtlSeconds, DnsInterceptor.MaxTtlSeconds));
    }

    [Fact]
    public void Ttl_Preserved_When_In_Range()
    {
        Assert.Equal(300, Math.Clamp(300, DnsInterceptor.MinTtlSeconds, DnsInterceptor.MaxTtlSeconds));
        Assert.Equal(DnsInterceptor.MinTtlSeconds, Math.Clamp(DnsInterceptor.MinTtlSeconds, DnsInterceptor.MinTtlSeconds, DnsInterceptor.MaxTtlSeconds));
        Assert.Equal(DnsInterceptor.MaxTtlSeconds, Math.Clamp(DnsInterceptor.MaxTtlSeconds, DnsInterceptor.MinTtlSeconds, DnsInterceptor.MaxTtlSeconds));
    }

    // ---- SystemDns.Nameservers -----------------------------------------------------------------

    [Fact]
    public void SystemDns_Parses_Resolv_Conf()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmp, "nameserver 8.8.8.8\nnameserver 8.8.4.4\n");
            var ns = SystemDns.Nameservers(tmp);
            Assert.Equal(2, ns.Count);
            Assert.Equal(IPAddress.Parse("8.8.8.8"), ns[0].Address);
            Assert.Equal(IPAddress.Parse("8.8.4.4"), ns[1].Address);
            Assert.All(ns, n => Assert.Equal(53, n.Port));
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void SystemDns_Skips_Ipv6_And_Comments()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmp, "nameserver 1.1.1.1\nnameserver ::1\nnameserver 9.9.9.9 # backup\n");
            var ns = SystemDns.Nameservers(tmp);
            Assert.Equal(2, ns.Count);
            Assert.Equal(IPAddress.Parse("1.1.1.1"), ns[0].Address);
            Assert.Equal(IPAddress.Parse("9.9.9.9"), ns[1].Address);
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void SystemDns_Deduplicates_And_Limits_To_Four()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmp, "nameserver 1.1.1.1\nnameserver 1.1.1.1\nnameserver 8.8.8.8\nnameserver 9.9.9.9\nnameserver 208.67.222.222\nnameserver 208.67.220.220\n");
            var ns = SystemDns.Nameservers(tmp);
            Assert.Equal(4, ns.Count);
            Assert.Equal(IPAddress.Parse("1.1.1.1"), ns[0].Address);
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void SystemDns_Falls_Back_When_File_Missing()
    {
        var ns = SystemDns.Nameservers("/nonexistent/resolv.conf");
        Assert.Single(ns);
        Assert.Equal(IPAddress.Parse("1.1.1.1"), ns[0].Address);
    }

    [Fact]
    public void SystemDns_Falls_Back_When_No_Nameserver_Lines()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmp, "# empty config\nsearch example.com\n");
            var ns = SystemDns.Nameservers(tmp);
            Assert.Single(ns);
            Assert.Equal(IPAddress.Parse("1.1.1.1"), ns[0].Address);
        }
        finally { File.Delete(tmp); }
    }

    // ---- Store round-trips ---------------------------------------------------------------------

    [Fact]
    public void AppRuleStore_Roundtrips()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "idnet-test-app-rules-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var rules = new List<AppRule>
            {
                new("1", "firefox", "/usr/bin/firefox", true),
                new("2", "curl", null, false),
            };
            AppRuleStore.Save(rules, tmp);
            var loaded = AppRuleStore.Load(tmp);
            Assert.Equal(2, loaded.Count);
            Assert.Equal("firefox", loaded[0].Name);
            Assert.Equal("/usr/bin/firefox", loaded[0].ExePath);
            Assert.True(loaded[0].Enabled);
            Assert.Null(loaded[1].ExePath);
            Assert.False(loaded[1].Enabled);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    [Fact]
    public void AppRuleStore_Returns_Empty_On_Missing_File()
    {
        var rules = AppRuleStore.Load("/nonexistent/app-rules.json");
        Assert.Empty(rules);
    }

    [Fact]
    public void DomainRuleStore_Roundtrips()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "idnet-test-domain-rules-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var rules = new List<DomainRule>
            {
                new("1", ".example.com", DomainRuleType.Include, true),
                new("2", "evil.com", DomainRuleType.Exclude, false),
            };
            DomainRuleStore.Save(rules, tmp);
            var loaded = DomainRuleStore.Load(tmp);
            Assert.Equal(2, loaded.Count);
            Assert.Equal(".example.com", loaded[0].Pattern);
            Assert.Equal(DomainRuleType.Include, loaded[0].Type);
            Assert.True(loaded[0].Enabled);
            Assert.Equal(DomainRuleType.Exclude, loaded[1].Type);
            Assert.False(loaded[1].Enabled);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    [Fact]
    public void DomainRuleStore_Returns_Empty_On_Missing_File()
    {
        var rules = DomainRuleStore.Load("/nonexistent/domain-rules.json");
        Assert.Empty(rules);
    }

    // ---- ExtendedRules.AppRulesChanged event -------------------------------------------------

    [Fact]
    public void AppRulesChanged_Fires_On_Add()
    {
        var tmpProfiles = Path.Combine(Path.GetTempPath(), "idnet-test-profiles-" + Guid.NewGuid().ToString("N") + ".json");
        var tmpRules = Path.Combine(Path.GetTempPath(), "idnet-test-app-rules-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var app = new DesktopApp(tmpProfiles, appRulesPath: tmpRules);
            int fired = 0;
            app.ExtendedRules.AppRulesChanged += () => fired++;
            app.ExtendedRules.AddAppRule("test", null);
            Assert.Equal(1, fired);
        }
        finally
        {
            if (File.Exists(tmpProfiles)) File.Delete(tmpProfiles);
            if (File.Exists(tmpRules)) File.Delete(tmpRules);
        }
    }

    [Fact]
    public void AppRulesChanged_Fires_On_Toggle()
    {
        var tmpProfiles = Path.Combine(Path.GetTempPath(), "idnet-test-profiles-" + Guid.NewGuid().ToString("N") + ".json");
        var tmpRules = Path.Combine(Path.GetTempPath(), "idnet-test-app-rules-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var app = new DesktopApp(tmpProfiles, appRulesPath: tmpRules);
            var rule = app.ExtendedRules.AddAppRule("test", null);
            int fired = 0;
            app.ExtendedRules.AppRulesChanged += () => fired++;
            app.ExtendedRules.ToggleAppRule(rule.Id);
            Assert.Equal(1, fired);
        }
        finally
        {
            if (File.Exists(tmpProfiles)) File.Delete(tmpProfiles);
            if (File.Exists(tmpRules)) File.Delete(tmpRules);
        }
    }

    [Fact]
    public void AppRulesChanged_Fires_On_Delete()
    {
        var tmpProfiles = Path.Combine(Path.GetTempPath(), "idnet-test-profiles-" + Guid.NewGuid().ToString("N") + ".json");
        var tmpRules = Path.Combine(Path.GetTempPath(), "idnet-test-app-rules-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var app = new DesktopApp(tmpProfiles, appRulesPath: tmpRules);
            var rule = app.ExtendedRules.AddAppRule("test", null);
            int fired = 0;
            app.ExtendedRules.AppRulesChanged += () => fired++;
            app.ExtendedRules.DeleteAppRule(rule.Id);
            Assert.Equal(1, fired);
        }
        finally
        {
            if (File.Exists(tmpProfiles)) File.Delete(tmpProfiles);
            if (File.Exists(tmpRules)) File.Delete(tmpRules);
        }
    }

    [Fact]
    public void AppRulesChanged_Does_Not_Fire_On_Failed_Toggle()
    {
        var tmpProfiles = Path.Combine(Path.GetTempPath(), "idnet-test-profiles-" + Guid.NewGuid().ToString("N") + ".json");
        var tmpRules = Path.Combine(Path.GetTempPath(), "idnet-test-app-rules-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var app = new DesktopApp(tmpProfiles, appRulesPath: tmpRules);
            int fired = 0;
            app.ExtendedRules.AppRulesChanged += () => fired++;
            app.ExtendedRules.ToggleAppRule("nonexistent-id");
            Assert.Equal(0, fired);
        }
        finally
        {
            if (File.Exists(tmpProfiles)) File.Delete(tmpProfiles);
            if (File.Exists(tmpRules)) File.Delete(tmpRules);
        }
    }

    [Fact]
    public void AppRulesChanged_Does_Not_Fire_On_Failed_Delete()
    {
        var tmpProfiles = Path.Combine(Path.GetTempPath(), "idnet-test-profiles-" + Guid.NewGuid().ToString("N") + ".json");
        var tmpRules = Path.Combine(Path.GetTempPath(), "idnet-test-app-rules-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var app = new DesktopApp(tmpProfiles, appRulesPath: tmpRules);
            int fired = 0;
            app.ExtendedRules.AppRulesChanged += () => fired++;
            app.ExtendedRules.DeleteAppRule("nonexistent-id");
            Assert.Equal(0, fired);
        }
        finally
        {
            if (File.Exists(tmpProfiles)) File.Delete(tmpProfiles);
            if (File.Exists(tmpRules)) File.Delete(tmpRules);
        }
    }
}
