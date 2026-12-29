using IdNet.Client.App;
using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>
/// Plan leak-guard-desktop task 07: the doctor's leak-guard layer. Pinned end-to-end at the levels this feature lives on —
/// the check's verdict table (the canonical five), its LEAD position (the layer walks before Server and a failed Server
/// gate must never Skip it: the guard is what turns "unreachable" into "LAN only", the doctor must always be allowed to
/// say so), the per-platform pure parsers on fixture text (chain/jump/deny on Linux, the guard anchor's rules plus the
/// main ruleset's attachment and the host-conf parse-error distinction on macOS (#254),
/// profile policy + rule group + snapshot on Windows), and the exemptness wiring: the suite's probes are originated BY the
/// guarded process, which is exactly the traffic the guard exempts — so a standing guard never blinds the doctor.
/// </summary>
public sealed class DiagChecksLeakGuardTests
{
    private static GuardPolicy Policy(string? tun = null) => new(tun, ["203.0.113.9"], 7098, 7099, null, ["192.168.0.0/24"]);

    private sealed class FakeGuardPlatform : IClientDiagnostics
    {
        public string Name => "Linux";
        public LeakGuardObserved? Observed { get; init; }
        public GuardPolicy? SeenExpected { get; private set; }

        public DiagProbeResult TunProbe() => new(true, "fake");
        public DiagProbeResult RoutingProbe(TunnelRouting? active) => new(true, "fake");
        public LeakGuardObserved? LeakGuardProbe(GuardPolicy? expected)
        {
            SeenExpected = expected;
            return Observed;
        }
    }

    private static async Task<DiagCheckResult> Run(bool armed, LeakGuardObserved? observed, GuardPolicy? expected = null)
    {
        var ctx = new DiagContext
        {
            LeakGuardProvider = () => new DiagLeakGuardWanted(armed, expected),
            Platform = new FakeGuardPlatform { Observed = observed },
        };
        return await new LeakGuardCheck().RunAsync(ctx, CancellationToken.None);
    }

    // ---- the verdict table (the #123 decision record — texts are the wire contract) -------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Armed_And_Matching_Passes()
    {
        var r = await Run(armed: true, new(true, true, "chain + jump + deny in force"));
        Assert.Equal(DiagStatus.Pass, r.Status);
        Assert.Contains("leak guard armed: internet blocked, LAN allowed", r.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Armed_But_Open_Fails_With_The_Leak_Wording()
    {
        var r = await Run(armed: true, new(false, true, "chain 'IDNETGUARD' not loaded"));
        Assert.Equal(DiagStatus.Fail, r.Status); // the detector of the exact leak this feature removes
        Assert.Equal("leak guard armed but egress is not blocked — traffic is leaving direct", r.Detail);
        Assert.NotNull(r.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Armed_But_Stale_Warns()
    {
        var r = await Run(armed: true, new(true, false, "missing: -d 192.168.0.0/24"));
        Assert.Equal(DiagStatus.Warn, r.Status);
        Assert.Contains("stale allow-list", r.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Debris_While_Disconnected_Fails_Naming_Both_Remedies()
    {
        var r = await Run(armed: false, new(true, true, "31 rules, deny in force"));
        Assert.Equal(DiagStatus.Fail, r.Status);
        Assert.Contains("debris", r.Detail);
        Assert.Contains("cleanup-routing", r.Detail + r.Hint);
        Assert.Contains("Network settings", r.Hint); // spec #349: BOTH restore remedies named — the CLI and the #337 web action
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Quiet_Idle_Passes()
    {
        var r = await Run(armed: false, new(false, true, "chain 'IDNETGUARD' not loaded"));
        Assert.Equal(DiagStatus.Pass, r.Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Failed_Arm_For_A_Standing_Desire_Is_A_Leak_Not_Quiet_Idle()
    {
        // #177 (the incident): Install threw, the intent cleared itself — "not armed, nothing installed" used to read as
        // the honest idle pass while the session ran UNPROTECTED. The arm error now travels with the intent and FAILS.
        var ctx = new DiagContext
        {
            LeakGuardProvider = () => new DiagLeakGuardWanted(false, null, "`pfctl -n -f` failed: unknown command line argument (scripted)"),
            Platform = new FakeGuardPlatform { Observed = new(false, true, "no marker block in /etc/pf.conf") },
        };
        var r = await new LeakGuardCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, r.Status);
        Assert.Contains("install failed", r.Detail);
        Assert.Contains("traffic is leaving direct", r.Detail);
        Assert.Contains("pfctl", r.Hint); // the arm error itself reaches the operator
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #449: the partial install KEEPS the arm — the verdict table gains its armed-with-error row: the intent is
    // armed WITH the remembered error while only part of the block stands, so the check FAILS naming the error instead
    // of reading the standing block as a clean pass (the debris and failed-arm rows belong to not-armed intents).
    public async Task Armed_With_A_Partial_Install_Fails_Naming_The_Arm_Error()
    {
        const string armError = "the IPv4 guard stands; the IPv6 half failed: `ip6tables -t filter -A IDNETGUARD6 -d fe80::/10 -j ACCEPT` failed: scripted failure";

        // The AC's exact shape, at the pure verdict level:
        var judged = LeakGuardCheck.Judge(true, new LeakGuardObserved(true, true, "chain + jump + deny in force"), armError);
        Assert.Equal(DiagStatus.Fail, judged.Status);
        Assert.Equal("leak guard armed, but part of its install failed — some traffic may be leaving direct", judged.Detail);
        Assert.EndsWith("Arm error: " + armError, judged.Hint, StringComparison.Ordinal);

        // …and through the production wiring (intent + probe):
        var ctx = new DiagContext
        {
            LeakGuardProvider = () => new DiagLeakGuardWanted(true, Policy("idnet0"), armError),
            Platform = new FakeGuardPlatform { Observed = new(true, true, "chain + jump + deny in force") },
        };
        var r = await new LeakGuardCheck().RunAsync(ctx, CancellationToken.None);
        Assert.Equal(DiagStatus.Fail, r.Status);
        Assert.Contains("part of its install failed", r.Detail);
        Assert.Contains("fe80::/10", r.Hint); // the arm error itself reaches the operator

        // …with armError null every armed verdict is unchanged (the AC's second clause):
        var clean = await Run(armed: true, new(true, true, "chain + jump + deny in force"));
        Assert.Equal(DiagStatus.Pass, clean.Status);
        var stale = await Run(armed: true, new(true, false, "missing: -d 192.168.0.0/24"));
        Assert.Equal(DiagStatus.Warn, stale.Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Guard_Less_Hosts_Skip()
    {
        var noIntent = await new LeakGuardCheck().RunAsync(new DiagContext(), CancellationToken.None);
        Assert.Equal(DiagStatus.Skip, noIntent.Status); // Android / bare tests: no provider, no verdict invented

        var noProbe = await new LeakGuardCheck().RunAsync(
            new DiagContext { LeakGuardProvider = () => new DiagLeakGuardWanted(false, null), Platform = "something-else" },
            CancellationToken.None);
        Assert.Equal(DiagStatus.Skip, noProbe.Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Expected_Policy_Is_Forwarded_To_The_Probe()
    {
        var expected = Policy();
        var platform = new FakeGuardPlatform { Observed = new(true, true, "x") };
        await new LeakGuardCheck().RunAsync(new DiagContext
        {
            LeakGuardProvider = () => new DiagLeakGuardWanted(true, expected),
            Platform = platform,
        }, CancellationToken.None);
        Assert.Same(expected, platform.SeenExpected); // reality is diffed against the policy the APP handed the guard, never a re-guess
    }

    // ---- lead position: a failed Server gate must never hide the guard verdict ---------------------------------------

    private sealed class FailingGate : IDiagCheck
    {
        public string Id => "server-tcp"; // same id the real gate carries: the runner names the blocker with it
        public DiagLayer Layer => DiagLayer.Server;
        public string Title => "fake gate";
        public bool Gate => true;
        public Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct) =>
            Task.FromResult(new DiagCheckResult(Id, Layer, Title, DiagStatus.Fail, "down", null, 0));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Leak_Guard_Runs_First_And_Is_Not_Skipped_By_The_Server_Gate()
    {
        var runner = new DiagRunner([new LeakGuardCheck(), new FailingGate()]);
        var ctx = new DiagContext
        {
            LeakGuardProvider = () => new DiagLeakGuardWanted(true, Policy()),
            Platform = new FakeGuardPlatform { Observed = new(true, true, "in force") },
        };
        var run = runner.TryStart(ctx, null, CancellationToken.None)!; // a fresh runner never rejects a concurrent start — the `!` is the test's premise
        var report = (await run)!;

        Assert.Equal(DiagLayer.LeakGuard, report.Layers[0].Layer); // FIRST in the walk
        Assert.NotEqual(DiagStatus.Skip, report.Layers[0].Checks[0].Status);
        Assert.Equal(DiagStatus.Fail, report.Layers[^1].Checks[0].Status); // the gate still fails
        Assert.Equal(DiagStatus.Pass, report.Layers[0].Checks[0].Status); // the guard still answered — nothing hides it
    }

    // ---- probe-exemptness wiring: the doctor runs INSIDE the guarded, exempted process --------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Armed_Wiring_Forwards_Intent_And_Keeps_Proses_Process_Native()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-leakdiag-").FullName;
        try
        {
            var platform = new GuardedProbePlatform();
            var app = TestClientApp.Create(Path.Combine(dir, "profiles.json"), Path.Combine(dir, "stats.json"),
                Path.Combine(dir, "routing.json"), platform,
                Path.Combine(dir, "update-settings.json"), Path.Combine(dir, "connection-state.json"),
                desiredReconnectBackoff: _ => TimeSpan.FromHours(1));
            app.Engine.DohProviderRoutesStatePath = Path.Combine(dir, "doh-routes.json");
            app.Engine.LocalExitStatePath = Path.Combine(dir, "local-exit.json");
            app.Engine.ProviderHostResolver = _ => [];
            app.Routing.SetLeakGuard(true); // issue #490: the guard is opt-in — this wiring test pins the ARMED lifecycle

            var profile = app.AddProfile(new Profile
            {
                Name = "t",
                Host = "127.0.0.1",
                TcpPort = 1,
                UdpPort = 1,
                ServerPubHex = ControlClient.ServerPubHexPlaceholder,
                NodeKeyHex = new string('b', 64),
                Network = "default",
            });
            Assert.Null(app.RequestConnect(profile)); // arms the guard (task 05) before dialing the dead port

            var ctx = IdNet.Client.Web.Api.DiagApi.BuildContext(app); // the production wiring
            var intent = ctx.LeakGuardProvider!.Invoke();
            Assert.NotNull(intent);
            Assert.True(intent!.Armed);
            Assert.NotNull(intent.Expected); // the exact policy installed — the doctor compares reality against THIS
            Assert.Null(ctx.ProbeHandler);   // EXEMPTNESS: the suite deliberately dials with the process's own sockets —
            Assert.Null(ctx.TcpProbe);       // the very traffic the guard exempts by mark/program — a standing guard cannot blind the doctor

            var r = await new LeakGuardCheck().RunAsync(ctx, CancellationToken.None);
            Assert.Equal(DiagStatus.Pass, r.Status); // platform seam resolved via ctx.Platform → probe answered

            app.RequestDisconnect();
            app.Engine.Shutdown();
            app.Dispose();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* temp cleanup */ }
        }
    }

    private sealed class GuardedProbePlatform : IClientPlatform, ILeakGuard, IClientDiagnostics
    {
        public string Name => "guarded-probe";
        public ITun CreateTun() => IdNet.Core.Tun.LoopbackTun.CreatePair().A;
        public void ConfigureInterface(string iface, System.Net.IPAddress ip, string subnet) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => null;
        public void SetupExitNodeNat() { }
        public void SetupDnsRedirect(int localPort, System.Net.IPAddress? serverAddress = null) { }
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) { }
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(System.Net.IPAddress d) { }
        public void AddTunnelRoute(System.Net.IPAddress d) { }
        public void RemoveDirectRoute(System.Net.IPAddress d) { }
        public void RemoveTunnelRoute(System.Net.IPAddress d) { }
        public void AddTunnelPrefixRoute(string cidr) { }
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);

        public bool Armed;
        public void Install(GuardPolicy policy) => Armed = true;
        public bool Remove() { Armed = false; return true; }
        public bool GuardInstalled => Armed;

        public DiagProbeResult TunProbe() => new(false, "fake");
        public DiagProbeResult RoutingProbe(TunnelRouting? active) => new(true, "fake");
        public LeakGuardObserved? LeakGuardProbe(GuardPolicy? expected) =>
            Armed ? new(true, true, "fake: chain + jump + deny in force") : new(false, true, "fake: nothing installed");
    }

    // ---- the pure per-platform parsers on fixture text ------------------------------------------------------------

    // The verbatim `iptables -S IDNETGUARD` output (iptables 1.8.11 nf_tables) of what LeakGuard.InstallCommands(Policy("idnet0"))
    // writes: host destinations saved with /32, protocol rules with the explicit -m tcp/-m udp match module — the save-dialect
    // the probes must read (#175: matching these lines against install-dialect fragments reported every host entry missing forever).
    // Spec #373: the chain now carries the carve-out jump right before the DROP — the router's per-destination allows live in
    // IDNETCARVE itself, and the jump line is NOT an allow: the parser must never read it as drift.
    private const string LinuxChainOk = """
        -P IDNETGUARD ACCEPT
        -A IDNETGUARD -o idnet0 -j ACCEPT
        -A IDNETGUARD -o lo -j ACCEPT
        -A IDNETGUARD -d 127.0.0.0/8 ! -o lo -j ACCEPT
        -A IDNETGUARD -d 192.168.0.0/24 -j ACCEPT
        -A IDNETGUARD -d 255.255.255.255/32 -j ACCEPT
        -A IDNETGUARD -d 224.0.0.0/4 -j ACCEPT
        -A IDNETGUARD -p udp -m udp --sport 67 --dport 68 -j ACCEPT
        -A IDNETGUARD -m mark --mark 0x4944/0xffffffff -j ACCEPT
        -A IDNETGUARD -d 203.0.113.9/32 -p tcp -m tcp --dport 7098 -j ACCEPT
        -A IDNETGUARD -d 203.0.113.9/32 -p udp -m udp --dport 7099 -j ACCEPT
        -A IDNETGUARD -j IDNETCARVE
        -A IDNETGUARD -j DROP
        """;

    private const string LinuxOutputJumped = "-P OUTPUT ACCEPT\n-A OUTPUT -j IDNETGUARD\n";

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #175, the evidence shape: a healthy guard reads as healthy in the REAL saved dialect — the host-IP allows
    // (/32 + -m tcp) that the field reports listed as "missing: -d <server> tcp/…, doh <ip>/443" on every run must all match
    public void LinuxParser_Save_Dialect_Host_Entries_Are_Not_Stale()
    {
        var ok = LinuxProbe.AssessGuard(LinuxChainOk, LinuxOutputJumped, Policy("idnet0"));
        Assert.True(ok.Installed);
        Assert.True(ok.AllowListMatches, ok.Detail);
        Assert.DoesNotContain("missing", ok.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #175 the counterpart: drift in the saved dialect is still caught — removing the server TCP accept names it
    public void LinuxParser_Save_Dialect_Still_Reports_A_Removed_Host_Accept()
    {
        var noServerTcp = LinuxChainOk.Replace("-A IDNETGUARD -d 203.0.113.9/32 -p tcp -m tcp --dport 7098 -j ACCEPT\n", "");
        var stale = LinuxProbe.AssessGuard(noServerTcp, LinuxOutputJumped, Policy("idnet0"));
        Assert.True(stale.Installed);
        Assert.False(stale.AllowListMatches);
        Assert.Contains("-d 203.0.113.9 tcp/7098", stale.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #175: drift is caught on the exact line the field reports listed forever — dropping the DoH ACCEPT from the
    // save-dialect dump must name it ("doh <ip>/443"); the fix must never become "always matches"
    public void LinuxParser_Save_Dialect_Still_Reports_A_Removed_Doh_Accept()
    {
        var withDoH = Policy("idnet0") with { DoHAddresses = ["185.12.64.1"] };
        var dump = LinuxChainOk.Replace("-A IDNETGUARD -j DROP",
            "-A IDNETGUARD -d 185.12.64.1/32 -p tcp -m tcp --dport 443 -j ACCEPT\n-A IDNETGUARD -j DROP");
        Assert.True(LinuxProbe.AssessGuard(dump, LinuxOutputJumped, withDoH).AllowListMatches);
        var noDoH = dump.Replace("-A IDNETGUARD -d 185.12.64.1/32 -p tcp -m tcp --dport 443 -j ACCEPT\n", "");
        var stale = LinuxProbe.AssessGuard(noDoH, LinuxOutputJumped, withDoH);
        Assert.False(stale.AllowListMatches);
        Assert.Contains("doh 185.12.64.1/443", stale.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LinuxParser_Reads_Installed_Absent_Jumpless_And_Stale()
    {
        var output = LinuxOutputJumped;

        var ok = LinuxProbe.AssessGuard(LinuxChainOk, output, Policy("idnet0"));
        Assert.True(ok.Installed);
        Assert.True(ok.AllowListMatches);

        Assert.False(LinuxProbe.AssessGuard(null, "", Policy()).Installed);            // chain absent = not loaded
        Assert.False(LinuxProbe.AssessGuard(LinuxChainOk, "-P OUTPUT ACCEPT\n", Policy()).Installed); // loaded but not attached
        var withoutDeny = LinuxChainOk.Replace("-A IDNETGUARD -j DROP", "");
        Assert.False(LinuxProbe.AssessGuard(withoutDeny, output, Policy()).Installed); // deny edited away

        var stale = LinuxChainOk.Replace("-d 192.168.0.0/24 -j ACCEPT", "-d 10.9.9.0/24 -j ACCEPT");
        var verdict = LinuxProbe.AssessGuard(stale, output, Policy("idnet0"));
        Assert.True(verdict.Installed);
        Assert.False(verdict.AllowListMatches);
        Assert.Contains("192.168.0.0/24", verdict.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #246: the atomic rotation lives on two chain names — the doctor judges the chain the OUTPUT jump
    // actually targets (LiveChain resolves it; this parser takes it as `chain`), and every detail text names the LIVE
    // name, so a guard sitting on the rotation slot never reads as "primary not loaded"
    public void LinuxParser_Reads_The_Live_Rotation_Chain()
    {
        var altChain = LinuxChainOk.Replace("IDNETGUARD", "IDNETGUARD2");
        var altJump = "-P OUTPUT ACCEPT\n-A OUTPUT -j IDNETGUARD2\n";

        var ok = LinuxProbe.AssessGuard(altChain, altJump, Policy("idnet0"), LeakGuard.ChainAlt);
        Assert.True(ok.Installed);
        Assert.True(ok.AllowListMatches, ok.Detail); // the saved dialect matches identically on the slot name

        var noJump = LinuxProbe.AssessGuard(altChain, "-P OUTPUT ACCEPT\n", Policy("idnet0"), LeakGuard.ChainAlt);
        Assert.False(noJump.Installed);
        Assert.Contains("'IDNETGUARD2' loaded, OUTPUT does not jump", noJump.Detail);

        var noDeny = LinuxProbe.AssessGuard(altChain.Replace("-A IDNETGUARD2 -j DROP", ""), altJump, Policy("idnet0"), LeakGuard.ChainAlt);
        Assert.False(noDeny.Installed);
        Assert.Contains("'IDNETGUARD2' loaded but its catch-all DROP is gone", noDeny.Detail);

        Assert.Contains("'IDNETGUARD2' not loaded", LinuxProbe.AssessGuard(null, altJump, Policy(), LeakGuard.ChainAlt).Detail);

        // The default parameter keeps the primary-name reading byte-identical (the verdict-table texts above):
        Assert.Contains("'IDNETGUARD' not loaded", LinuxProbe.AssessGuard(null, "", Policy()).Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // spec #373: the carve-out surface is DYNAMIC router state, never allow-list drift — the guard chain's
    // jump line is not an allow (the fixture above carries it and still reads as a full match), and the carve chain's
    // own entries are counted for the detail and compared against NOTHING: a live carve-out must never read as a
    // stale allow-list (the AC's first clause), while debris without a guard stays the cleanup-routing verdict's
    // (NetConfig.RoutingLeftoversPresent's — pinned in CleanupRoutingCommandTests)
    public void LinuxParser_CarveOutEntries_Are_Dynamic_Never_Stale()
    {
        var ok = LinuxProbe.AssessGuard(LinuxChainOk, LinuxOutputJumped, Policy("idnet0"));
        Assert.True(ok.Installed);
        Assert.True(ok.AllowListMatches, ok.Detail); // the #373 jump line changed nothing — the jump is not an allow and drops nothing

        const string carveDump = """
            -P IDNETCARVE ACCEPT
            -A IDNETCARVE -d 198.51.100.7/32 -j ACCEPT
            -A IDNETCARVE -d 203.0.113.5/32 -j ACCEPT
            """;
        Assert.Equal(2, LinuxProbe.CountCarveEntries(carveDump)); // the count rides the probe's detail…
        Assert.Equal(0, LinuxProbe.CountCarveEntries(null));      // …absent chain (TryCapture's null) = no entries…
        Assert.Equal(0, LinuxProbe.CountCarveEntries("-P IDNETCARVE ACCEPT\n")); // …an emptied shell counts nothing…
        Assert.Equal(0, LinuxProbe.CountCarveEntries("-A IDNETCARVE -j RETURN\n")); // …and only per-destination ACCEPTs are entries

        // …and the count never feeds the verdict: the platform probe appends it to the DETAIL only, and the verdict
        // table reads Installed/AllowListMatches alone — an armed guard with live carve-out entries is a Pass.
        var judged = LeakGuardCheck.Judge(true, new LeakGuardObserved(true, true,
            "13 rules, deny in force, allow-list matches; 2 carve-out entries (dynamic, #373)"));
        Assert.Equal(DiagStatus.Pass, judged.Status);
        Assert.DoesNotContain("stale", judged.Detail, StringComparison.OrdinalIgnoreCase);
    }

    // The verbatim shape of `pfctl -a com.apple/000.idnet -s rules` (issue #254): pfctl's normalized kernel rule text. A
    // single port prints as `port = N`, an unset address family as `all`, and a `proto { udp, tcp }` list is expanded at
    // load time; the const tables print as <idnetguard>/<idnetguard_doh> — their CONTENTS never do.
    private const string MacAnchorRules = """
        pass in quick all flags S/SA keep state
        pass out quick on lo0 all flags S/SA keep state
        pass out quick on utun4 all flags S/SA keep state
        pass out quick inet from any to 192.168.0.0/24 flags S/SA keep state
        pass out quick inet from any to 255.255.255.255/32 flags S/SA keep state
        pass out quick inet from any to 224.0.0.0/4 flags S/SA keep state
        pass out quick proto tcp from any to <idnetguard> port = 7098 flags S/SA keep state
        pass out quick proto udp from any to <idnetguard> port = 7099 flags S/SA keep state
        block drop out quick all
        """;

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #254: the verdict reads the ANCHOR's kernel rules, so pfctl's dialect (port = N) must not read as drift
    public void MacParser_Judges_The_Anchor_Rules_And_Reports_Drift()
    {
        var ok = MacProbe.ParseGuard(MacAnchorRules, pfEnabled: true, Policy("utun4"));
        Assert.True(ok.Installed);
        Assert.True(ok.AllowListMatches, ok.Detail);
        Assert.DoesNotContain("missing", ok.Detail);

        Assert.False(MacProbe.ParseGuard(MacAnchorRules, pfEnabled: false, Policy("utun4")).Installed); // loaded ≠ enforced
        Assert.False(MacProbe.ParseGuard("", true, null).Installed);                                   // nothing in the anchor
        Assert.False(MacProbe.ParseGuard(MacAnchorRules.Replace("block drop out quick all", ""), true, null).Installed); // deny edited away

        var drifted = MacAnchorRules.Replace("to 192.168.0.0/24", "to 10.9.9.0/24");
        var verdict = MacProbe.ParseGuard(drifted, true, Policy("utun4"));
        Assert.True(verdict.Installed);
        Assert.False(verdict.AllowListMatches);
        Assert.Contains("192.168.0.0/24", verdict.Detail);

        // Plain-forwarder pair (plan dns-forwarding #135): pf expands the proto list into one rule per transport, so the
        // anchor must carry the pass — its absence is drift on the same read-back as every other allow.
        var plainPolicy = Policy("utun4") with { PlainDnsAddresses = [("192.168.1.1", 5300)] };
        var withPlain = MacAnchorRules.Replace("block drop out quick all",
            "pass out quick proto udp from any to 192.168.1.1 port = 5300 flags S/SA keep state\n" +
            "pass out quick proto tcp from any to 192.168.1.1 port = 5300 flags S/SA keep state\n" +
            "block drop out quick all");
        Assert.True(MacProbe.ParseGuard(withPlain, true, plainPolicy).AllowListMatches);
        var noPlain = withPlain.Replace("pass out quick proto udp from any to 192.168.1.1 port = 5300 flags S/SA keep state\n", "")
            .Replace("pass out quick proto tcp from any to 192.168.1.1 port = 5300 flags S/SA keep state\n", "");
        var plainVerdict = MacProbe.ParseGuard(noPlain, true, plainPolicy);
        Assert.True(plainVerdict.Installed);
        Assert.False(plainVerdict.AllowListMatches);
        Assert.Contains("plain 192.168.1.1/5300", plainVerdict.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // spec #373: the guard's carve-out passes (the runtime table <idnetguard_carve>) are DYNAMIC router state,
    // never allow-list drift — the kernel dump carries the table-referencing passes and the verdict still reads as a
    // full match. The allow-list checks name `to <idnetguard>` WITH the closing bracket, so they cannot substring-match
    // `to <idnetguard_carve>`; the passes match no expected signature, and a live carve-out never reads as stale.
    public void MacParser_CarveOut_Passes_Are_Dynamic_Never_Stale()
    {
        const string withCarve = """
            pass in quick all flags S/SA keep state
            pass out quick on lo0 all flags S/SA keep state
            pass out quick on utun4 all flags S/SA keep state
            pass out quick inet from any to 192.168.0.0/24 flags S/SA keep state
            pass out quick inet from any to 255.255.255.255/32 flags S/SA keep state
            pass out quick inet from any to 224.0.0.0/4 flags S/SA keep state
            pass out quick proto tcp from any to <idnetguard> port = 7098 flags S/SA keep state
            pass out quick proto udp from any to <idnetguard> port = 7099 flags S/SA keep state
            pass out quick proto tcp from any to <idnetguard_doh> port = 443 flags S/SA keep state
            pass out quick inet from any to <idnetguard_carve> flags S/SA keep state
            pass out quick inet6 from any to <idnetguard_carve> flags S/SA keep state
            block drop out quick all
            """;
        var verdict = MacProbe.ParseGuard(withCarve, pfEnabled: true, Policy("utun4"));
        Assert.True(verdict.Installed);
        Assert.True(verdict.AllowListMatches, verdict.Detail); // the #373 passes changed nothing — dynamic state, not drift
        Assert.DoesNotContain("missing", verdict.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #254: an anchor the live main ruleset does not attach is inert — never "installed", and it names the fix
    public void MacParser_Unattached_Anchor_Is_Not_Installed()
    {
        var inert = MacProbe.ParseGuard(MacAnchorRules, true, Policy("utun4"), anchorAttached: false);
        Assert.False(inert.Installed);
        Assert.Contains("com.apple/*", inert.Detail);
        Assert.Contains("sudo pfctl -n -f /etc/pf.conf", inert.Detail); // the host-file remediation, not a guard action
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #254: the main ruleset must carry the stock wildcard attachment — indentation and a trailing `all` are not facts
    public void MacParser_Reads_The_Apple_Wildcard_Attachment()
    {
        Assert.True(MacProbe.AttachesAppleWildcard("scrub-anchor \"com.apple/*\" all fragment reassemble\nanchor \"com.apple/*\" all\n"));
        Assert.True(MacProbe.AttachesAppleWildcard("  anchor \"com.apple/*\" all\n")); // indentation tolerated
        Assert.True(MacProbe.AttachesAppleWildcard("anchor \"com.apple/*\"\n"));       // no trailing `all` needed
        Assert.False(MacProbe.AttachesAppleWildcard("anchor \"com.apple/250.application_firewall\" all\n")); // Apple's child alone is not the wildcard
        Assert.False(MacProbe.AttachesAppleWildcard("pass out quick all flags S/SA keep state\n"));           // no anchors at all
        Assert.False(MacProbe.AttachesAppleWildcard(""));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #254: only the host file's syntax error is a host-parse fact; the -f warning, an EBUSY and anything else are not
    public void MacParser_Reads_A_Host_Conf_Parse_Error_Only()
    {
        // The Super User report's stderr, verbatim: the -f warning first, then the host file's error, then the summary.
        const string reported = """
            pfctl: Use of -f option, could result in flushing of rules present in the main ruleset added by the system at startup.
            See /etc/pf.conf for further details.
            pfctl: /etc/pf.conf:27: syntax error
            pfctl: pf rules not loaded
            """;
        Assert.Equal("/etc/pf.conf:27: syntax error", MacProbe.HostConfParseError(reported));

        Assert.Null(MacProbe.HostConfParseError("")); // a clean success carries no host-parse fact
        Assert.Null(MacProbe.HostConfParseError("pfctl: Use of -f option, could result in flushing of rules present in the main ruleset added by the system at startup.\nSee /etc/pf.conf for further details."));
        Assert.Null(MacProbe.HostConfParseError("pfctl: cannot define table idnetguard: Resource busy")); // EBUSY is not a parse error
        Assert.Null(MacProbe.HostConfParseError("pfctl: /dev/pf: Device busy"));
        Assert.Equal("Syntax error in config file: pf rules not loaded", MacProbe.HostConfParseError("pfctl: Syntax error in config file: pf rules not loaded")); // pfctl's summary form
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void WinParser_Reads_Policy_Rules_And_Snapshot()
    {
        Dictionary<string, string?> Rules(string? tun = "Ethernet 3") => new()
        {
            ["self"] = "Rule Name:  idnet-guard-self",
            ["tunnel"] = tun is null ? null : $"Rule Name:  idnet-guard-tunnel\nInterface Alias:  {tun}",
            ["mesh"] = "Rule Name:  idnet-guard-mesh",
            ["server-tcp"] = "Rule Name:  idnet-guard-server-tcp\nRemote Addresses:  203.0.113.9",
            ["server-udp"] = "Rule Name:  idnet-guard-server-udp",
            ["doh"] = null,
            ["lan"] = "Rule Name:  idnet-guard-lan\nRemote Addresses:  192.168.0.0/24",
        };
        var blocked = "Current Profile: Domain\n  Firewall Policy:  BlockInbound,blockoutbound\n";
        var allowed = "  Firewall Policy:  BlockInbound,AllowOutbound\n";
        const string state = """{"FirewallPolicy":"BlockInbound,AllowOutbound"}""";

        var ok = WinProbe.ParseGuard(blocked, Rules(), state, Policy("Ethernet 3"));
        Assert.True(ok.Installed);
        Assert.True(ok.AllowListMatches);

        Assert.False(WinProbe.ParseGuard(allowed, Rules(), state, Policy("Ethernet 3")).Installed); // the flip is the enforcement
        Assert.False(WinProbe.ParseGuard(null, Rules(), state, null).Installed);                    // profile unreadable

        var noLan = Rules();
        noLan["lan"] = null;
        Assert.False(WinProbe.ParseGuard(blocked, noLan, state, Policy("Ethernet 3")).AllowListMatches); // owed rule gone

        var drifted = Rules(tun: "Wi-Fi"); // alias moved — the tunnel allow no longer names this session's interface
        Assert.False(WinProbe.ParseGuard(blocked, drifted, state, Policy("Ethernet 3")).AllowListMatches);

        var noState = WinProbe.ParseGuard(blocked, Rules(), null, Policy("Ethernet 3"));
        Assert.True(noState.Installed); // a missing snapshot never unblocks the verdict — it only loses the restore memory
        Assert.Contains("snapshot", noState.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // plan dns-forwarding #135: drift is transport-aware — both rule kinds must stand for a mixed policy; an old install with only tcp/443 drifts
    public void Parsers_Require_Plain_Forwarders_On_Both_Transports()
    {
        var plainPolicy = Policy("idnet0") with { DoHAddresses = ["185.12.64.1"], PlainDnsAddresses = [("192.168.1.1", 5300)] };
        var output = "-P OUTPUT ACCEPT\n-A OUTPUT -j IDNETGUARD\n";
        var both = LinuxChainOk.Replace("-A IDNETGUARD -j DROP",
            "-A IDNETGUARD -d 185.12.64.1/32 -p tcp -m tcp --dport 443 -j ACCEPT\n-A IDNETGUARD -d 192.168.1.1/32 -p udp -m udp --dport 5300 -j ACCEPT\n-A IDNETGUARD -d 192.168.1.1/32 -p tcp -m tcp --dport 5300 -j ACCEPT\n-A IDNETGUARD -j DROP"); // the save-dialect forms of the #135 rule kinds
        var ok = LinuxProbe.AssessGuard(both, output, plainPolicy);
        Assert.True(ok.Installed);
        Assert.True(ok.AllowListMatches, ok.Detail);

        var tcp443Only = LinuxChainOk.Replace("-A IDNETGUARD -j DROP",
            "-A IDNETGUARD -d 185.12.64.1/32 -p tcp -m tcp --dport 443 -j ACCEPT\n-A IDNETGUARD -j DROP"); // the pre-#135 install
        var stale = LinuxProbe.AssessGuard(tcp443Only, output, plainPolicy);
        Assert.True(stale.Installed);
        Assert.False(stale.AllowListMatches);
        Assert.Contains("plain 192.168.1.1/udp/5300", stale.Detail);
        Assert.Contains("plain 192.168.1.1/tcp/5300", stale.Detail);

        var macPolicy = Policy("utun4") with { DoHAddresses = ["185.12.64.1"], PlainDnsAddresses = [("192.168.1.1", 5300)] };
        var anchor = MacAnchorRules.Replace("block drop out quick all",
            "pass out quick proto tcp from any to <idnetguard_doh> port = 443 flags S/SA keep state\n" +
            "pass out quick proto udp from any to 192.168.1.1 port = 5300 flags S/SA keep state\n" +
            "pass out quick proto tcp from any to 192.168.1.1 port = 5300 flags S/SA keep state\n" +
            "block drop out quick all");
        Assert.True(MacProbe.ParseGuard(anchor, pfEnabled: true, macPolicy).AllowListMatches);
        var pfDrift = anchor.Replace("pass out quick proto udp from any to 192.168.1.1 port = 5300 flags S/SA keep state\n", "")
            .Replace("pass out quick proto tcp from any to 192.168.1.1 port = 5300 flags S/SA keep state\n", "");
        var mv = MacProbe.ParseGuard(pfDrift, pfEnabled: true, macPolicy);
        Assert.True(mv.Installed);
        Assert.False(mv.AllowListMatches);
        Assert.Contains("plain 192.168.1.1", mv.Detail);

        Dictionary<string, string?> WinRules(bool withPlain) => new()
        {
            ["self"] = "Rule Name:  idnet-guard-self",
            ["tunnel"] = "Rule Name:  idnet-guard-tunnel\nInterface Alias:  Ethernet 3",
            ["mesh"] = "Rule Name:  idnet-guard-mesh",
            ["server-tcp"] = "Rule Name:  idnet-guard-server-tcp\nRemote Addresses:  203.0.113.9",
            ["server-udp"] = "Rule Name:  idnet-guard-server-udp",
            ["doh"] = "Rule Name:  idnet-guard-doh",
            ["lan"] = "Rule Name:  idnet-guard-lan\nRemote Addresses:  192.168.0.0/24",
            ["plain-udp-192.168.1.1-5300"] = withPlain ? "Rule Name:  idnet-guard-plain-udp-192.168.1.1-5300" : null,
            ["plain-tcp-192.168.1.1-5300"] = withPlain ? "Rule Name:  idnet-guard-plain-tcp-192.168.1.1-5300" : null,
        };
        const string blocked = "Current Profile: Domain\n  Firewall Policy:  BlockInbound,blockoutbound\n";
        const string state = """{"FirewallPolicy":"BlockInbound,AllowOutbound"}""";
        var winPolicy = Policy("Ethernet 3") with { DoHAddresses = ["185.12.64.1"], PlainDnsAddresses = [("192.168.1.1", 5300)] };
        Assert.True(WinProbe.ParseGuard(blocked, WinRules(true), state, winPolicy).AllowListMatches);
        Assert.False(WinProbe.ParseGuard(blocked, WinRules(false), state, winPolicy).AllowListMatches); // missing pair = drift
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // plan dns-doh-failover-cache AC12: the provider-route union reaches the guard — exactly one DoH ACCEPT per address, both providers stay reachable under an armed guard
    public void Guard_Commands_Expose_Exactly_One_Accept_Per_Provider_Address()
    {
        var union = new[] { "192.0.2.1", "192.0.2.8", "198.51.100.9" }; // provider A's two pins + provider B's re-pinned one
        var cmds = LeakGuard.InstallCommands(new GuardPolicy("idnet0", ["203.0.113.9"], 7098, 7099, union, []));
        foreach (var ip in union)
        {
            Assert.Single(cmds, c => c.Contains($"-d {ip} -p tcp --dport 443 -j ACCEPT"));
        }
    }
}
