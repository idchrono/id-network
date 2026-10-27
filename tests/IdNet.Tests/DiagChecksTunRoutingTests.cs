using System.Net;
using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using IdNet.Client.Platform;
using IdNet.Core.Net;

namespace IdNet.Tests;

/// <summary>The tun-routing doctor check and its pure per-platform parsers (plan diagnostics-doctor-page task 04): every parse
/// test feeds REAL-FORMAT fixture text captured from live hosts — Linux <c>ip -o addr</c>/<c>ip rule show</c> including the FM2
/// regression case (catch-all alive while the fwmark escape is gone), macOS indented <c>ifconfig</c>/<c>route -n get</c> output,
/// Windows netsh adapter tables and dns-override.json marker variants — so nothing here shells out or needs a real device.
/// Check-level tests drive fake <see cref="IClientDiagnostics"/> implementations through direct calls and one full DiagRunner
/// walk proving the gate blocks higher layers.</summary>
public class DiagChecksTunRoutingTests
{
    // ---- Linux parsers ---------------------------------------------------------------------------------------------

    private const string LinuxAddrOutput = """
        1: lo    inet 127.0.0.1/8 scope host lo\       valid_lft forever preferred_lft forever
        1: lo    inet6 ::1/128 scope host \       valid_lft forever preferred_lft forever
        2: eth0    inet 192.168.1.50/24 brd 192.168.1.255 scope global dynamic noprefixroute eth0\       valid_lft 3186sec preferred_lft 3186sec
        7: idnet0    inet 100.64.0.7/16 scope global idnet0\       valid_lft forever preferred_lft forever
        """;

    [Fact]
    public void LinuxProbe_ParsesAddresses_AndFindsOverlayOnIdnetIface()
    {
        var entries = LinuxProbe.ParseAddresses(LinuxAddrOutput);

        Assert.Contains(new LinuxProbe.AddrEntry("idnet0", IPAddress.Parse("100.64.0.7")), entries);
        Assert.DoesNotContain(entries, e => e.Iface == "lo" && e.Ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork); // v6 lines never enter the list
        var overlay = LinuxProbe.FindOverlayAddress(entries);
        Assert.Equal("idnet0", overlay!.Iface);
        Assert.Equal("100.64.0.7", overlay.Ip.ToString());
    }

    [Fact]
    public void LinuxProbe_NoTunInterface_FindsNothing()
    {
        const string noTun = """
            1: lo    inet 127.0.0.1/8 scope host lo\       valid_lft forever preferred_lft forever
            2: eth0    inet 192.168.1.50/24 brd 192.168.1.255 scope global dynamic noprefixroute eth0\       valid_lft 3186sec preferred_lft 3186sec
            """;

        Assert.Null(LinuxProbe.FindOverlayAddress(LinuxProbe.ParseAddresses(noTun)));
    }

    private const string LinuxRulesHealthy = """
        0:	from all lookup local
        98:	from all to 192.168.0.0/16 lookup main
        99:	from all fwmark 0x4944/0xffffffff lookup main
        100:	from all lookup 200
        32766:	from all lookup main
        32767:	from all lookup default
        """;

    [Fact]
    public void LinuxProbe_FullRulePairIsComplete()
    {
        var verdict = LinuxProbe.ParseRules(LinuxRulesHealthy);

        Assert.True(verdict.FwmarkEscapeToMain);
        Assert.True(verdict.TunnelRuleAtPrio100);
        Assert.True(verdict.Complete);
    }

    [Fact]
    public void LinuxProbe_MissingFwmarkRule_Fm2RegressionDetected()
    {
        // The FM2 self-DoS shape: the catch-all drags everything (incl. idnet's own control traffic) into table 200 while
        // the fwmark escape that should exempt it is gone — exactly what a half-torn-down SetupFullTunnel leaves behind.
        const string fm2 = """
            0:	from all lookup local
            100:	from all lookup 200
            32766:	from all lookup main
            32767:	from all lookup default
            """;

        var verdict = LinuxProbe.ParseRules(fm2);

        Assert.False(verdict.FwmarkEscapeToMain);
        Assert.True(verdict.TunnelRuleAtPrio100);
        Assert.False(verdict.Complete);
    }

    [Fact]
    public void LinuxProbe_PerDestinationAndLocalDefaultShapesParse()
    {
        // A per-destination /32 shares the prio-100 slot in local-exit mode and counts as tunnel wiring just the same…
        var withPerDest = LinuxProbe.ParseRules(LinuxRulesHealthy + "\n100:\tfrom all to 203.0.113.9/32 lookup 200");
        Assert.True(withPerDest.Complete);

        // …while the local-default base (fwmark only, no catch-all) is honestly incomplete for a full-tunnel claim.
        const string localBase = """
            0:	from all lookup local
            99:	from all fwmark 0x4944/0xffffffff lookup main
            32766:	from all lookup main
            32767:	from all lookup default
            """;
        var verdict = LinuxProbe.ParseRules(localBase);
        Assert.True(verdict.FwmarkEscapeToMain);
        Assert.False(verdict.TunnelRuleAtPrio100);
    }

    // ---- macOS parsers ---------------------------------------------------------------------------------------------

    private const string MacIfconfigOutput = """
        lo0: flags=8049<UP,LOOPBACK,RUNNING,MULTICAST> mtu 16384
        	inet 127.0.0.1 netmask 0xff000000
        en0: flags=8863<UP,BROADCAST,SMARTHAVING,RUNNING,SIMPLEX,MULTICAST> mtu 1500
        	inet 192.168.1.23 netmask 0xffffff00 broadcast 192.168.1.255
        	inet6 fe80::a1b2:c3ff:fe4d:5e6f%en0 prefixlen 64 secured scopeid 0x4
        utun4: flags=8051<UP,POINTOPOINT,RUNNING,MULTICAST> mtu 1400
        	inet 100.64.0.9 --> 100.64.0.9 netmask 0xffffffff
        	nd6 options=201<PERFORMNUD,DAD>
        """;

    [Fact]
    public void MacProbe_ParsesIndentedIfconfig_AndFindsOverlayUtn()
    {
        var entries = MacProbe.ParseUtnAddresses(MacIfconfigOutput);

        var entry = Assert.Single(entries); // only the utun's inet line belongs — en0/lo0 addresses must not leak in
        Assert.Equal("utun4", entry.Iface);
        Assert.Equal("100.64.0.9", entry.Ip.ToString());
        Assert.True(MacProbe.IsOverlayAddress(entry.Ip));
        Assert.False(MacProbe.IsOverlayAddress(IPAddress.Parse("192.168.1.23")));
        Assert.NotNull(MacProbe.FindOverlayAddress(entries));
    }

    [Fact]
    public void MacProbe_ForeignVpnUtnIsNotTheMesh()
    {
        const string wireguard = """
            utun7: flags=8051<UP,POINTOPOINT,RUNNING,MULTICAST> mtu 1280
            	inet 10.5.0.2 --> 10.5.0.1 netmask 0xff000000
            """;

        var entries = MacProbe.ParseUtnAddresses(wireguard);
        Assert.NotEmpty(entries);                       // parsed fine…
        Assert.Null(MacProbe.FindOverlayAddress(entries)); // …but it is no overlay address (outside CGNAT 100.64.0.0/10)
    }

    private const string MacRouteGetPhysical = """
           route to: 203.0.113.7
        destination: default
                  mask: default
              gateway: 192.168.1.1
            interface: en0
        """;

    [Fact]
    public void MacProbe_RouteGetIndentedOutput_EscapeRouteParsed()
    {
        // FM2 lesson pinned as a fixture: every field is indented — an untrimmed match would never hit on a real mac.
        Assert.True(MacProbe.EscapeRouteIsPhysical(MacRouteGetPhysical));
        Assert.Equal("en0", MacProbe.ParseField(MacRouteGetPhysical, "interface"));
        Assert.Equal("192.168.1.1", MacProbe.ParseField(MacRouteGetPhysical, "gateway"));
    }

    [Fact]
    public void MacProbe_RouteGetViaUtn_EscapeRouteGone()
    {
        const string viaTunnel = """
               route to: 203.0.113.7
            destination: default
                      mask: default
                interface: utun4
            """;

        Assert.False(MacProbe.EscapeRouteIsPhysical(viaTunnel));
        Assert.Null(MacProbe.ParseField(viaTunnel, "gateway"));
    }

    // ---- Windows parsers -------------------------------------------------------------------------------------------

    private const string NetshInterfacesOutput = """

        Idx     Met         MTU          State                Name
        ---  ----------  ----------  ------------  ---------------------------
          1          75        1500  connected     Ethernet
          9           0        1500  disconnected  vEthernet (Default Switch)
         18           5        1420  connected     idnet
        """;

    [Fact]
    public void WinProbe_ParsesNetshTable_IncludingSpacedNames()
    {
        var rows = WinProbe.ParseInterfaces(NetshInterfacesOutput);

        Assert.Equal(3, rows.Count); // header + separator skipped; the spaced Hyper-V name survives verbatim
        Assert.Equal("vEthernet (Default Switch)", rows[1].Name);
        var adapter = WinProbe.FindTunnelAdapter(rows);
        Assert.NotNull(adapter);
        Assert.Equal(18, adapter.IfIndex);
        Assert.Equal("connected", adapter.State);
    }

    [Fact]
    public void WinProbe_NoIdnetAdapter_FindsNothing()
    {
        const string noTun = """

            Idx     Met         MTU          State                Name
            ---  ----------  ----------  ------------  ---------------------------
              1          75        1500  connected     Ethernet
            """;

        Assert.Null(WinProbe.FindTunnelAdapter(WinProbe.ParseInterfaces(noTun)));
    }

    [Fact]
    public void WinDnsOverrideState_AbsentFileIsHealthyNothingInstalled()
    {
        var verdict = WinProbe.ParseDnsOverrideState(null);

        Assert.False(verdict.Installed);
        Assert.True(verdict.Healthy);
    }

    [Theory]
    [InlineData("""{"Adapters":[{"InterfaceIndex":18,"PreviousStaticServers":["8.8.8.8"]}],"MarkerIp":null}""", true)] // plain loopback resolver bind
    [InlineData("""{"Adapters":[{"InterfaceIndex":18,"PreviousStaticServers":null},{"InterfaceIndex":6,"PreviousStaticServers":["9.9.9.9"]}],"MarkerIp":"127.0.0.54"}""", true)] // bind-fallback alias (plan windows-exit-rules-dns-observation)
    [InlineData("""{"Adapters":[],"MarkerIp":"127.0.0.58"}""", true)] // last alias of the chain still recognized
    [InlineData("""{"InterfaceIndex":6,"PreviousServers":["1.1.1.1"]}""", true)] // v1 flat record migrates cleanly
    [InlineData("""{"Adapters":[{"InterfaceIndex":18,"PreviousStaticServers":null}],"MarkerIp":"10.0.0.9"}""", false)] // override pointing somewhere foreign — half-state
    [InlineData("""{"Adapters":[{"InterfaceIndex":18,"PreviousStaticServers":null}],"MarkerIp":"127.0.0.53"}""", false)] // Win11's dnscache stub is never ours
    [InlineData("not json {{{", false)]
    public void WinDnsOverrideState_MarkerRecognition(string json, bool healthy)
    {
        var verdict = WinProbe.ParseDnsOverrideState(json);

        Assert.True(verdict.Installed); // a present file always means "something was installed"
        Assert.Equal(healthy, verdict.Healthy);
    }

    [Fact]
    public void WinDnsOverrideState_AliasDetailNamesTheFallback()
    {
        var verdict = WinProbe.ParseDnsOverrideState("""{"Adapters":[{"InterfaceIndex":18,"PreviousStaticServers":null}],"MarkerIp":"127.0.0.55"}""");

        Assert.Contains("127.0.0.55", verdict.Detail);
        Assert.Contains("bind-fallback alias", verdict.Detail);
        Assert.Contains("1 adapter(s)", verdict.Detail);
    }

    // ---- route-mode adaptation (plan full-tunnel-app-domain-rules) -------------------------------------------------

    [Fact]
    public void LinuxRules_FullMode_TunBaseWithAppRule_Passes()
    {
        var rules = LinuxProbe.ParseRules("""
            0:	from all lookup local
            96:	from all to 192.168.1.0/24 lookup main
            97:	from all fwmark 0x4945 lookup 200
            98:	from all to 203.0.113.9 lookup main
            99:	from all fwmark 0x4944/0xffffffff lookup main
            100:	from all lookup 200
            32766:	from all lookup main
            32767:	from all lookup default
            """);
        Assert.True(rules.AppRuleAtPrio97);
        Assert.False(rules.LegacyAppRuleAtPrio101);

        var (ok, detail) = LinuxProbe.Assess(rules, "full");

        Assert.True(ok);
        Assert.Contains("selected-app rule at prio 97", detail);
        Assert.Contains("lookup 200 at prio 100", detail);
    }

    [Fact]
    public void LinuxRules_FullMode_LocalBase_FwmarkOnly_ZeroTunnelRulesYetPasses()
    {
        // "this device" target: no catch-all; per-domain into-tunnel rules appear on demand — their absence is not a fault
        var rules = LinuxProbe.ParseRules("""
            0:	from all lookup local
            99:	from all fwmark 0x4944/0xffffffff lookup main
            101:	from all to 10.20.0.0/16 lookup 200
            32766:	from all lookup main
            """);
        Assert.True(rules.TunnelSubnetAtPrio101); // an advertised LAN subnet, not the old app rule
        Assert.False(rules.LegacyAppRuleAtPrio101);

        var (ok, detail) = LinuxProbe.Assess(rules, "full");

        Assert.True(ok);
        Assert.Contains("no rule at prio 100 yet", detail);
    }

    [Fact]
    public void LinuxRules_FullMode_OlderBuildsAppRuleAt101_IsDebris()
    {
        var rules = LinuxProbe.ParseRules("""
            99:	from all fwmark 0x4944/0xffffffff lookup main
            100:	from all lookup 200
            101:	from all fwmark 0x4945 lookup 200
            """);
        Assert.True(rules.LegacyAppRuleAtPrio101);
        Assert.False(rules.TunnelSubnetAtPrio101);

        var (ok, detail) = LinuxProbe.Assess(rules, "full");

        Assert.False(ok);
        Assert.Contains("stale app rule from an older build at prio 101", detail);
        Assert.Contains("cleanup-routing", detail);
    }

    // ---- app groups (plan traffic-rules-app-groups): the masked tunnel-app rule, the "this device" rules ---------------

    private const string LinuxRulesAppGroups = """
        0:	from all lookup local
        96:	from all to 192.168.1.0/24 lookup main
        97:	from all fwmark 0x4945/0xffff lookup 200
        97:	from all to 10.20.0.0/16 fwmark 0x4946/0xffff lookup 200
        98:	from all to 203.0.113.9 lookup main
        98:	from all fwmark 0x4946/0xffff lookup main
        99:	from all fwmark 0x4944/0xffffffff lookup main
        100:	from all lookup 200
        32766:	from all lookup main
        32767:	from all lookup default
        """;

    [Fact]
    public void LinuxRules_FullMode_AppGroupRules_AreCurrent()
    {
        var rules = LinuxProbe.ParseRules(LinuxRulesAppGroups);
        Assert.True(rules.AppRuleAtPrio97);         // the masked rule routes every tunnel slot
        Assert.True(rules.LocalAppSubnetAtPrio97);  // a "this device" app's advertised LAN — not mistaken for the tunnel-app rule…
        Assert.True(rules.LocalAppRuleAtPrio98);    // …and their rule next to the direct carve-outs (which carry no fwmark)
        Assert.False(rules.LegacyAppRuleAtPrio101);
        Assert.False(rules.TunnelSubnetAtPrio101);

        var (ok, detail) = LinuxProbe.Assess(rules, "full");

        Assert.True(ok); // no stale-rule finding for the new rules
        Assert.Contains("selected-app rule at prio 97", detail);
        Assert.Contains("this-device app rule at prio 98", detail);
        Assert.Contains("this-device advertised-LAN rules at prio 97", detail);
        Assert.DoesNotContain("stale", detail);
    }

    [Fact]
    public void LinuxRules_FullMode_ThisDeviceRulesAloneAreCurrent_AndTheDirectCarveOutsAreNotThem()
    {
        var onlyLocal = LinuxProbe.ParseRules("""
            98:	from all fwmark 0x4946/0xffff lookup main
            99:	from all fwmark 0x4944/0xffffffff lookup main
            """);
        Assert.True(onlyLocal.LocalAppRuleAtPrio98);
        Assert.False(onlyLocal.AppRuleAtPrio97);
        Assert.True(LinuxProbe.Assess(onlyLocal, "full").Ok);

        var carveOutsOnly = LinuxProbe.ParseRules("98:\tfrom all to 203.0.113.9 lookup main\n99:\tfrom all fwmark 0x4944/0xffffffff lookup main\n");
        Assert.False(carveOutsOnly.LocalAppRuleAtPrio98);
    }

    [Fact]
    public void LinuxRules_FullMode_TheLegacySlotIsStillFlaggedNextToTheNewRules()
    {
        var rules = LinuxProbe.ParseRules(LinuxRulesAppGroups + "\n101:\tfrom all fwmark 0x4945 lookup 200\n");
        Assert.True(rules.LegacyAppRuleAtPrio101);

        var (ok, detail) = LinuxProbe.Assess(rules, "full");

        Assert.False(ok);
        Assert.Contains("stale app rule from an older build at prio 101", detail);
        Assert.Contains("cleanup-routing", detail);
    }

    [Fact]
    public void LinuxRules_MeshMode_ThisDeviceLeftoversFail()
    {
        var localRule = LinuxProbe.Assess(LinuxProbe.ParseRules("98:\tfrom all fwmark 0x4946/0xffff lookup main\n"), "mesh");
        Assert.False(localRule.Ok); // a killed app session's "this device" rule
        Assert.Contains("local-app@98:True", localRule.Detail);

        Assert.False(LinuxProbe.Assess(LinuxProbe.ParseRules("97:\tfrom all to 10.20.0.0/16 fwmark 0x4946/0xffff lookup 200\n"), "mesh").Ok);
        Assert.True(LinuxProbe.Assess(LinuxProbe.ParseRules("98:\tfrom all to 203.0.113.9 lookup main\n"), "mesh").Ok); // a direct carve-out is no app rule — judged exactly as before
    }

    [Fact]
    public void LinuxRules_FullMode_AppRuleWithoutFwmarkEscape_IsTheFm2Signature()
    {
        var (ok, detail) = LinuxProbe.Assess(LinuxProbe.ParseRules("97:\tfrom all fwmark 0x4945 lookup 200\n"), "full");

        Assert.False(ok);
        Assert.Contains("FM2 self-loop signature", detail);
    }

    [Fact]
    public void LinuxRules_MeshMode_CleanHostPasses_LeftoversFail()
    {
        var clean = LinuxProbe.ParseRules("0:\tfrom all lookup local\n32766:\tfrom all lookup main\n");
        Assert.True(LinuxProbe.Assess(clean, "mesh").Ok);

        var debris = LinuxProbe.ParseRules("99:\tfrom all fwmark 0x4944/0xffffffff lookup main\n100:\tfrom all lookup 200\n");
        var (ok, detail) = LinuxProbe.Assess(debris, "mesh");
        Assert.False(ok); // mesh-only touches nothing — any idnet rule is a killed run's debris
        Assert.Contains("leftover idnet rules", detail);

        Assert.False(LinuxProbe.Assess(LinuxProbe.ParseRules("97:\tfrom all fwmark 0x4945 lookup 200\n"), "mesh").Ok); // a lone app rule too
    }

    [Fact]
    public void LinuxRules_NullOrFullMode_RequiresTheFwmarkEscape()
    {
        var pair = LinuxProbe.ParseRules("""
            99:	from all fwmark 0x4944/0xffffffff lookup main
            100:	from all lookup 200
            """);
        Assert.True(LinuxProbe.Assess(pair, null).Ok);
        Assert.True(LinuxProbe.Assess(pair, "full").Ok);
        Assert.True(LinuxProbe.Assess(new LinuxProbe.RuleVerdict(true, false), null).Ok); // LOCAL base — the probe cannot see the picked target
        var (ok, detail) = LinuxProbe.Assess(new LinuxProbe.RuleVerdict(false, false), null);
        Assert.False(ok);
        Assert.Contains("missing fwmark escape to main at prio 99", detail);
    }

    [Fact]
    public async Task TunRouting_ForwardsEffectiveRouteMode_ToTheProbe()
    {
        var probe = new FakeProbe();
        var ctx = new DiagContext { Platform = probe, ControlStatusProvider = () => Status(routeMode: "mesh") };
        await new TunRoutingCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal("mesh", probe.SeenRouteMode); // the check must judge against what the session actually installed
    }

    // ---- check-level behaviour ---------------------------------------------------------------------------------------

    /// <summary>A scripted probe seam: OS name + the two verdicts, so every branch of the check runs hermetically on CI.</summary>
    private sealed class FakeProbe : IClientDiagnostics
    {
        public string Os { get; init; } = "Linux";
        public bool TunOk { get; init; } = true;
        public bool RouteOk { get; init; } = true;
        public string? SeenRouteMode { get; private set; } // what the check forwarded from the live control snapshot

        public string Name => Os;
        public DiagProbeResult TunProbe() => new(TunOk, TunOk ? "'idnet0' up with 100.64.0.7" : "no 'idnet*' TUN interface carries an IPv4 address");
        public DiagProbeResult RoutingProbe(TunnelRouting? active, string? routeMode = null)
        {
            SeenRouteMode = routeMode;
            return new(RouteOk, RouteOk ? "policy routing in place" : "policy routing incomplete — missing fwmark escape to main at prio 99 (its absence while the catch-all lives is the FM2 self-loop signature)");
        }
    }

    private static DiagControlStatus Status(bool connected = true, bool fullTunnel = true, string? routeMode = null)
        => new(connected, connected ? "connected" : "idle", true, DateTime.UtcNow.AddSeconds(-3), true, fullTunnel, 42, routeMode);

    [Fact]
    public async Task TunRouting_Skip_WhenDisconnected()
    {
        var ctx = new DiagContext { Platform = new FakeProbe(), ControlStatusProvider = () => Status(connected: false) };
        var result = await new TunRoutingCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status); // nothing installed yet is not a failure while offline
        Assert.Contains("not connected", result.Detail);
    }

    [Fact]
    public async Task TunRouting_Skip_WithoutPlatformProbe()
    {
        var bare = await new TunRoutingCheck().RunAsync(DiagContext.Empty, CancellationToken.None);
        Assert.Equal(DiagStatus.Skip, bare.Status);

        var noDiag = await new TunRoutingCheck().RunAsync(
            new DiagContext { Platform = NoClientPlatform.Instance, ControlStatusProvider = () => Status() }, CancellationToken.None);
        Assert.Equal(DiagStatus.Skip, noDiag.Status);
        Assert.Equal("no diagnostics probe for this platform", noDiag.Detail);
    }

    [Fact]
    public async Task TunRouting_Pass_JoinsBothProbeFacts()
    {
        var ctx = new DiagContext { Platform = new FakeProbe(), ControlStatusProvider = () => Status() };
        var result = await new TunRoutingCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("'idnet0' up with 100.64.0.7", result.Detail);
        Assert.Contains("policy routing in place", result.Detail);
        Assert.Null(result.Hint);
    }

    [Fact]
    public async Task TunRouting_Fail_MissingTunOnLinux_HintsCapNetAdmin_AndCleanupForNothingInstalled()
    {
        var ctx = new DiagContext { Platform = new FakeProbe { TunOk = false, RouteOk = false }, ControlStatusProvider = () => Status() };
        var result = await new TunRoutingCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status); // connected but the kernel state is simply gone
        Assert.Contains("CAP_NET_ADMIN", result.Hint);
        Assert.Contains("cleanup-routing", result.Hint);
    }

    [Fact]
    public async Task TunRouting_Fail_RoutingMissingUnderFullTunnel_GatesWithPerOsCleanupCommand()
    {
        var linux = await new TunRoutingCheck().RunAsync(
            new DiagContext { Platform = new FakeProbe { RouteOk = false }, ControlStatusProvider = () => Status(fullTunnel: true) }, CancellationToken.None);
        Assert.Equal(DiagStatus.Fail, linux.Status);
        Assert.Contains("half-installed", linux.Hint);
        Assert.Contains("idnet-client-linux cleanup-routing", linux.Hint);

        var mac = await new TunRoutingCheck().RunAsync(
            new DiagContext { Platform = new FakeProbe { Os = "macOS", RouteOk = false }, ControlStatusProvider = () => Status() }, CancellationToken.None);
        Assert.Contains("idnet-client-mac cleanup-routing", mac.Hint);
    }

    [Fact]
    public async Task TunRouting_Warn_RoutingAbsentOutsideFullTunnel_NotGating()
    {
        // A mesh-only / local-default session legitimately lacks the global rules — failing would gate DataPlane on state that was never supposed to exist.
        var ctx = new DiagContext { Platform = new FakeProbe { RouteOk = false }, ControlStatusProvider = () => Status(fullTunnel: false) };
        var result = await new TunRoutingCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status);
        Assert.Contains("full tunnel not active", result.Detail);
    }

    [Fact]
    public async Task TunRouting_GateFail_BlocksHigherLayersViaRunner()
    {
        var runner = new DiagRunner([new TunRoutingCheck(), new DataPlaneHealthCheck()]);
        var ctx = new DiagContext { Platform = new FakeProbe { TunOk = false }, ControlStatusProvider = () => Status() };

        var report = await runner.TryStart(ctx)!;

        var tun = Assert.Single(report.Layers.Single(l => l.Layer == DiagLayer.TunRouting).Checks);
        Assert.Equal(DiagStatus.Fail, tun.Status);
        var health = Assert.Single(report.Layers.Single(l => l.Layer == DiagLayer.Health).Checks);
        Assert.Equal(DiagStatus.Skip, health.Status); // the layer above never ran — it would only measure noise
        Assert.Contains("blocked by failed gate 'tun-routing'", health.Detail);
    }
}
