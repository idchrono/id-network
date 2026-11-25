using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan full-tunnel-app-domain-rules: every non-exit-node session is full tunnel — it hands the rule hooks to the
/// MeshNode, observes DNS, creates the local-exit router and accepts <c>SelectGateway("local")</c>; the unmatched-traffic
/// target decides the base (missing = auto and a node → TUN-default, <c>local</c> → LOCAL-default). On a platform without
/// per-destination routing (Android-like) a <c>local</c> target turns into a per-app tunnel when an app group uses the tunnel
/// (no fallback warning) and falls back to the full-tunnel base with a warning when none does ("this device" groups don't
/// count, plan traffic-rules-app-groups). End-to-end against a real CoordinationServer behind a recording platform.</summary>
[Collection("engine-session")] // a real Engine logging to the process-wide AppLog — and these tests count AppLog lines
public sealed class FullTunnelEngineTests
{
    /// <summary>What the fake DoH provider answers for every name — the address observation would record.</summary>
    private static readonly IPAddress Answer = IPAddress.Parse("198.51.100.7");

    private const string ReapplyLine = "exit routing: settings changed mid-session";
    private const string FallbackLine = "local exit node not supported on recording";
    private const string PerAppVpnLine = "local exit: unmatched traffic of non-selected apps goes direct (per-app tunnel)";

    // ---- engine: full tunnel, target auto / node (TUN-default) ------------------------------------------------------------

    static RoutingSettings.RuleRecord Row(string id, string kind, string match, string action, string? node = null, bool? enabled = null) =>
        new(id, kind, match, action, node, enabled);

    [Theory]
    [InlineData(null)]     // a missing default is auto — no longer "this device"
    [InlineData("gw-eu")]  // a node target keeps the RU/EU steering: TUN-default, "local" rules carve their domains OUT
    public async Task Full_With_Auto_Or_Node_Target_Runs_Tun_Base_With_Router_Rule_Hooks_And_Observation(string? target)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile());
        var policy = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^direct\\.", RouteActionKind.Local)], target);
        engine.ExitRouting = policy;
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            Assert.True(engine.RuleHooksWired);                    // RouteFor — the table's pick hook — on the node
            Assert.Equal(1, platform.Count("setup-full-tunnel"));  // unmatched traffic enters the tunnel…
            Assert.Equal(0, platform.Count("setup-local-exit-base"));
            Assert.NotEqual(Gateway.Local, engine.ActiveGatewayNodeId);
            Assert.Equal(0, platform.Count("remove-global"));      // …and the router's first apply kept the TUN-default
            Assert.True(engine.DnsStatus!.ObservationActive);
            Assert.False(engine.AppsOnlyVpn);

            // The router exists: an observed name under a local rule gets its bypass route.
            await QueryAsync(engine.DnsStatus.Port, "direct.example");
            await WaitUntilAsync(() => engine.CapturedDomains.Any(d => d.Domain == "direct.example"), cts.Token);
            await WaitUntilAsync(() => platform.Count($"add-direct {Answer}") == 1, cts.Token);

            // A policy hot reload re-applies for a full-tunnel session.
            var before = CountLog(ReapplyLine);
            policy.Set([new RouteRule("r1", true, RouteMatchKind.Domain, "^direct\\.", RouteActionKind.Local), new RouteRule("r2", true, RouteMatchKind.Domain, "^video\\.", RouteActionKind.Gateway, "gw-video")], target, observeDns: true);
            await WaitUntilAsync(() => CountLog(ReapplyLine) > before, cts.Token);

            // "this device" is accepted live: the router flips to the LOCAL-default base.
            Assert.Null(engine.SelectGateway(Gateway.Local));
            await WaitUntilAsync(() => platform.Count("remove-global") == 1, cts.Token);
            Assert.Null(engine.SelectGateway(null)); // auto-pick stays available

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- #317: "this device" over a block row — the refusal rides the tunnel --------------------------------------------

    [Fact]
    public async Task Live_This_Device_Pick_Is_Refused_While_An_Enabled_Block_Row_Exists()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile());
        engine.ExitRouting = new RoutePolicy([new RouteRule("b1", true, RouteMatchKind.Domain, "^ads\\.", RouteActionKind.Block)], null);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            // Under the local default the block row would be skipped — the pick is refused with the save's wording and
            // nothing is selected: no preference recorded, the router keeps the TUN-default.
            Assert.Equal("a “block” row needs the tunnel as default — the refusal rides it; move the default off “local” or the block row out", engine.SelectGateway(Gateway.Local));
            Assert.Null(engine.PreferredGatewayNodeId);
            Assert.NotEqual(Gateway.Local, engine.ActiveGatewayNodeId); // LocalExitRouter.IsLocalDefault stays false
            Assert.Equal(0, platform.Count("remove-global"));
            Assert.Null(engine.SelectGateway(null)); // auto-pick stays available

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task A_Disabled_Block_Row_Does_Not_Stop_A_Live_This_Device_Pick()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile());
        engine.ExitRouting = new RoutePolicy([new RouteRule("b1", false, RouteMatchKind.Domain, "^ads\\.", RouteActionKind.Block)], null);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected, cts.Token, 15_000);

            Assert.Null(engine.SelectGateway(Gateway.Local));
            await WaitUntilAsync(() => platform.Count("remove-global") == 1 && engine.ActiveGatewayNodeId == Gateway.Local, cts.Token); // the router switched to local-default

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- plan service-start-cleanup-drain #148: the degraded base must be loud and actionable ---------------------

    [Fact]
    public async Task Full_Tunnel_Base_Install_Failure_Degrades_Loudly_And_Names_The_Cleanup_Routing_Remedy()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { SetupFullTunnelThrows = "`ip rule add priority 100 lookup 200` failed: RTNETLINK answers: File exists" };
        var engine = NewEngine(platform, TempFile());
        try
        {
            var before = CountLog("could not enable full-tunnel routing");
            Assert.Null(Connect(engine, fx, ClientDnsMode.System));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected, cts.Token, 15_000); // the degraded (mesh-traffic-only) session still comes up — the guard posture is the leak-safe one, but never a silent one

            Assert.Equal(1, platform.Count("setup-full-tunnel"));
            Assert.Equal(1, platform.Count("teardown-full-tunnel")); // the catch converges the half-installed base
            Assert.Equal(before + 1, CountLog("could not enable full-tunnel routing")); // exactly one loud line
            Assert.Contains(AppLog.Entries(), e => e.Message.StartsWith("could not enable full-tunnel routing", StringComparison.Ordinal)
                && e.Message.Contains("cleanup-routing", StringComparison.Ordinal)); // …and it names the remedy

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- engine: full tunnel, target this device (LOCAL-default) ---------------------------------------------------------

    [Fact]
    public async Task Full_With_Local_Target_Runs_Local_Base_With_Router_Rules_And_Observation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile());
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], Gateway.Local);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            Assert.True(engine.RuleHooksWired);
            Assert.Equal(1, platform.Count("setup-local-exit-base")); // unmatched traffic goes direct…
            Assert.Equal(0, platform.Count("setup-full-tunnel"));
            Assert.Equal(Gateway.Local, engine.ActiveGatewayNodeId);    // …the router runs LOCAL-default…
            Assert.Null(engine.ExitRtt); // …and with "this device" as the exit there is no peer to echo — the exit-ping source stays null (plan exit-node-ping #190)
            Assert.Equal(0, platform.Count("install-global"));          // …and its first apply did not flip back to TUN-default
            Assert.True(engine.DnsStatus!.ObservationActive);

            // An observed name matching a node rule is carved INTO the tunnel per destination.
            await QueryAsync(engine.DnsStatus.Port, "mail.example");
            await WaitUntilAsync(() => platform.Count($"add-tunnel {Answer}") == 1, cts.Token);

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public void Connect_Params_Apply_Rules_In_Every_Full_Tunnel_Session_Only()
    {
        var p = new ConnectParams("t", "h", 1, 1, new byte[32], "k", "n", null);
        Assert.True(p.RulesApply);                  // every desktop connection is full tunnel — it applies the rules…
        Assert.False(p.AppsOnlyVpn);
        Assert.False((p with { ExitNode = true }).RulesApply);  // …an exit node ignores them
    }

    [Fact]
    public void Flow_Gateway_Hook_Is_Handed_Over_Only_For_Rule_Applying_Sessions_On_A_Host_That_Knows_Flow_Apps()
    {
        // Plan traffic-rules-app-groups: the per-flow app gateway rides the rule hooks' gate (RulesApply) and needs a platform that
        // can tell a flow's app; whatever that platform answers reaches the node untouched.
        var p = new ConnectParams("t", "h", 1, 1, new byte[32], "k", "n", null);
        var aware = new AppAwarePlatform();
        var flow = new FlowKey(6, 0x64400002u, 8200, 0x5DB8D822u, 443);

        var hook = Engine.FlowGatewayHookFor(p, aware);
        Assert.NotNull(hook);
        Assert.Equal("gw-app", hook(flow));
        Assert.Equal(flow, Assert.Single(aware.Asked));

        Assert.Null(Engine.FlowGatewayHookFor(p with { ExitNode = true }, aware));
        Assert.Null(Engine.FlowGatewayHookFor(p, new RecordingPlatform())); // no app identity on this host (Windows, macOS, cgroup v1…)
    }

    // ---- platform without per-destination routing (Android-like) ----------------------------------------------------------

    [Fact]
    public async Task Without_Local_Exit_A_Node_Target_Full_Tunnels_And_A_Live_Flip_To_This_Device_Applies_At_The_Next_Connect()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { LocalExitReason = "no per-destination routing here" };
        var engine = NewEngine(platform, TempFile());
        engine.ExitRouting = new RoutePolicy([], null); // auto target: every app in the tunnel
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.System));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected, cts.Token, 15_000);

            Assert.Equal(1, platform.Count("setup-full-tunnel"));
            Assert.Equal(0, platform.Count("setup-local-exit-base"));
            Assert.Equal(Engine.AppliesAtNextConnect, engine.SelectGateway(Gateway.Local)); // the tunnel's shape is baked at connect
            Assert.NotEqual(Gateway.Local, engine.ActiveGatewayNodeId);                       // nothing switched
            Assert.Null(engine.SelectGateway(null));                                          // same side of the boundary: fine

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Without_Local_Exit_This_Device_With_Apps_Runs_A_Per_App_Vpn_Without_The_Fallback_Warning()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var app = new AppFixture(new RecordingPlatform { LocalExitReason = "no per-destination routing here" });
        Assert.Null(app.App.Routing.MergeRules([Row("g1", "app", "org.example.browser", "gateway", "gw-auto")], setDefault: false, defaultRaw: null));
        Assert.Null(app.App.Routing.MergeRules(null, setDefault: true, defaultRaw: Gateway.Local));

        Assert.True(app.App.ConnectAppsOnlyVpn());
        Assert.False(app.App.AppsOnlyVpn); // idle: no session carries the flag yet

        var fallbackBefore = CountLog(FallbackLine);
        var perAppBefore = CountLog(PerAppVpnLine);
        Assert.Null(app.App.RequestConnect(app.AddProfile(fx)));
        await WaitUntilAsync(() => app.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        await WaitUntilAsync(() => CountLog(PerAppVpnLine) > perAppBefore, cts.Token);

        Assert.True(app.App.AppsOnlyVpn);                  // the hosts' allowlist provider reads this
        Assert.True(app.App.Engine.AppsOnlyVpn);
        Assert.Equal(fallbackBefore, CountLog(FallbackLine)); // no "falling back to full tunnel" warning for a per-app tunnel
        Assert.Equal(1, app.Platform.Count("setup-full-tunnel")); // the base stays full tunnel; the tunnel restricts the apps
        Assert.Equal(["org.example.browser"], app.App.SessionAppRoutes().TunnelApps.Keys);
        var membership = AppVpnMembership.For(app.App.AppsOnlyVpn, app.App.SessionAppRoutes()); // what AppHost's provider bakes at Establish
        Assert.Equal(["org.example.browser"], membership.Allowed);
        Assert.Null(membership.Disallowed);

        // "this device" again is the same side; a stored switch to auto + auto-pick crosses the boundary → next connect.
        Assert.Null(app.App.Engine.SelectGateway(Gateway.Local));
        Assert.Null(app.App.Routing.MergeRules(null, setDefault: true, defaultRaw: null));
        Assert.Equal(Engine.AppliesAtNextConnect, app.App.Engine.SelectGateway(null));
        Assert.True(app.App.AppsOnlyVpn); // the live session keeps its shape
        await app.App.Engine.DisconnectAsync();
        Assert.False(app.App.AppsOnlyVpn);
    }

    [Fact]
    public async Task Without_Local_Exit_This_Device_With_An_Empty_List_Falls_Back_To_Full_Tunnel_And_Says_Why()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var app = new AppFixture(new RecordingPlatform { LocalExitReason = "no per-destination routing here" });
        Assert.Null(app.App.Routing.MergeRules(null, setDefault: true, defaultRaw: Gateway.Local)); // no app rows — nothing to honour "this device" per app

        Assert.False(app.App.ConnectAppsOnlyVpn());

        Assert.Null(app.App.RequestConnect(app.AddProfile(fx)));
        await WaitUntilAsync(() => app.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        Assert.False(app.App.AppsOnlyVpn);
        Assert.Contains(FallbackLine, AppLog.Snapshot()); // the loud fallback line names the remedy
        Assert.Equal(1, app.Platform.Count("setup-full-tunnel")); // the full-tunnel base carries the session…
        Assert.Equal(0, app.Platform.Count("setup-local-exit-base")); // …no LOCAL base exists on this platform
        await app.App.Engine.DisconnectAsync();
    }

    [Fact]
    public void Exit_Nodes_And_Platforms_With_Local_Exit_Never_Run_A_Per_App_Vpn()
    {
        using var android = new AppFixture(new RecordingPlatform { LocalExitReason = "no per-destination routing here" });
        Assert.Null(android.App.Routing.MergeRules(null, setDefault: true, defaultRaw: Gateway.Local));
        Assert.Null(android.App.Routing.MergeRules([Row("g1", "app", "org.example.browser", "gateway", "gw-auto")], setDefault: false, defaultRaw: null));
        android.App.ExitNode = true; // an exit node ignores apps/domains exactly as before
        Assert.False(android.App.ConnectAppsOnlyVpn());
        Assert.Null(android.App.Routing.MergeRules([], setDefault: false, defaultRaw: null));
        Assert.False(android.App.ConnectAppsOnlyVpn());

        using var desktop = new AppFixture(new RecordingPlatform()); // per-destination routing: "this device" is the LOCAL base, whatever the list
        Assert.Null(desktop.App.Routing.MergeRules(null, setDefault: true, defaultRaw: Gateway.Local));
        Assert.False(desktop.App.ConnectAppsOnlyVpn());
    }

    [Fact]
    public void Without_Local_Exit_This_Device_Direct_Groups_Alone_Never_Make_A_Per_App_Vpn_But_A_Tunnel_Group_Does()
    {
        // Plan traffic-rules-app-groups: only groups that use the tunnel count — "this device" apps go direct anyway,
        // so a direct-only list keeps the plain full-tunnel fallback; a tunnel app honours the target per app.
        using var android = new AppFixture(new RecordingPlatform { LocalExitReason = "no per-destination routing here" });
        Assert.Null(android.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local")], setDefault: true, defaultRaw: Gateway.Local));
        Assert.False(android.App.ConnectAppsOnlyVpn());

        Assert.Null(android.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local"), Row("v1", "app", "org.example.video", "gateway", "gw-eu")], setDefault: false, defaultRaw: null));
        Assert.True(android.App.ConnectAppsOnlyVpn()); // only the tunnel app enters the tunnel; the "this device" app goes direct with the rest

        using var desktop = new AppFixture(new RecordingPlatform()); // per-destination routing: "this device" is the LOCAL base, whatever the rows
        Assert.Null(desktop.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local")], setDefault: true, defaultRaw: Gateway.Local));
        Assert.False(desktop.App.ConnectAppsOnlyVpn());
        Assert.Null(desktop.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local"), Row("v1", "app", "org.example.video", "gateway", "gw-eu")], setDefault: false, defaultRaw: null));
        Assert.False(desktop.App.ConnectAppsOnlyVpn());
    }

    [Fact]
    public void Switched_Off_App_Sections_Count_As_Absent_For_The_Connect_Time_Decisions()
    {
        // Plan traffic-rules-switches + static-exit-node-groups: an app section on the off-list, or every section while the App rules
        // switch is off, behaves as if there were no assignments — ConnectAppsOnlyVpn / SessionAppRoutes read the ACTIVE view.
        using var android = new AppFixture(new RecordingPlatform { LocalExitReason = "no per-destination routing here" });
        Assert.Null(android.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local"), Row("v1", "app", "org.example.video", "gateway", "gw-eu")], setDefault: true, defaultRaw: Gateway.Local));
        Assert.True(android.App.ConnectAppsOnlyVpn());
        Assert.Equal(["org.example.video"], android.App.SessionAppRoutes().TunnelApps.Keys); // idle: the stored rows answer

        // The tunnel row disabled: only the "this device" row remains — no tunnel row, so no per-app tunnel.
        Assert.Null(android.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local"), Row("v1", "app", "org.example.video", "gateway", "gw-eu", enabled: false)], setDefault: false, defaultRaw: null));
        Assert.False(android.App.ConnectAppsOnlyVpn());
        Assert.Empty(android.App.SessionAppRoutes().TunnelApps);
        Assert.Equal(["org.example.maps"], android.App.SessionAppRoutes().LocalApps.ToList());

        // Both rows off: as if there were no app assignments at all.
        Assert.Null(android.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local", enabled: false), Row("v1", "app", "org.example.video", "gateway", "gw-eu", enabled: false)], setDefault: false, defaultRaw: null));
        Assert.False(android.App.ConnectAppsOnlyVpn());
        Assert.True(android.App.SessionAppRoutes().IsEmpty);
        var membership = AppVpnMembership.For(android.App.AppsOnlyVpn, android.App.SessionAppRoutes());
        Assert.Null(membership.Allowed);    // every app in the tunnel…
        Assert.Null(membership.Disallowed); // …the "this device" row no longer carves its app out
        Assert.Equal(2, android.App.Routing.Rules.Count); // the rows are kept, just off

        Assert.Null(android.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local"), Row("v1", "app", "org.example.video", "gateway", "gw-eu")], setDefault: false, defaultRaw: null)); // re-enabling restores them
        Assert.True(android.App.ConnectAppsOnlyVpn());
    }

    // ---- DesktopApp: the platforms' app routes ------------------------------------------------------------------------------

    [Fact]
    public async Task Session_App_Routes_Land_Live_Inside_The_Session_And_Stay_Stored_While_Idle()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var app = new AppFixture(new RecordingPlatform());
        app.App.Apps = new FakeInventory();
        Assert.Null(app.App.Routing.MergeRules([Row("g1", "app", "org.example.browser", "gateway", "gw-auto")], setDefault: false, defaultRaw: null));
        Assert.Equal(["org.example.browser"], app.App.SessionAppRoutes().TunnelApps.Keys); // idle: the stored groups answer (the pre-session connect note)
        var profile = app.AddProfile(fx);

        // A session: app-group edits land live (the scope watcher re-reads these routes every ≤ 5 s).
        Assert.Null(app.App.RequestConnect(profile));
        await WaitUntilAsync(() => app.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        Assert.Null(app.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local"), Row("w1", "app", "org.example.browser", "gateway", "gw-eu"), Row("w2", "app", "org.example.chat", "gateway", "gw-eu")], setDefault: false, defaultRaw: null));
        var routes = app.App.SessionAppRoutes();
        Assert.Equal(["org.example.browser", "org.example.chat"], routes.TunnelApps.Keys);
        Assert.Equal("gw-eu", routes.TunnelApps["org.example.chat"]);
        Assert.Equal(["org.example.maps"], routes.LocalApps.ToList());
        await app.App.Engine.DisconnectAsync();
        Assert.Equal(routes.TunnelApps.Keys, app.App.SessionAppRoutes().TunnelApps.Keys); // idle: the same stored groups answer
    }

    [Fact]
    public void Session_App_Routes_Pure_Decision_Builds_The_Groups_Routes_Except_For_Exit_Nodes()
    {
        IReadOnlyList<RoutingSettings.RuleRecord> rows =
        [
            Row("d1", "app", "org.example.maps", "local"), // local rows lead — the kernel carves them before the flow rows
            Row("v1", "app", "org.example.video", "gateway", "gw-eu"),
            Row("a1", "app", "org.example.browser", "gateway", "gw-def"), // one row per app id — the table has no groups
            Row("a2", "app", "org.example.chat", "gateway", "gw-def"),
        ];

        // No exit-node session: the tunnel apps with their gateway (file order), the "this device" apps apart.
        var full = DesktopApp.SessionAppRoutes(false, rows);
        Assert.Equal(["org.example.video", "org.example.browser", "org.example.chat"], full.TunnelApps.Keys);
        Assert.Equal("gw-eu", full.TunnelApps["org.example.video"]);
        Assert.Equal("gw-def", full.TunnelApps["org.example.browser"]);
        Assert.Equal("gw-def", full.TunnelApps["org.example.chat"]);
        Assert.Equal(["org.example.maps"], full.LocalApps.ToList());
        Assert.False(full.IsEmpty);

        // An exit-node session ignores apps; with no app rows there are no routes.
        Assert.True(DesktopApp.SessionAppRoutes(true, rows).IsEmpty);
        Assert.True(DesktopApp.SessionAppRoutes(false, []).IsEmpty);
    }

    [Fact]
    public async Task Host_Wiring_Hands_The_Session_App_Routes_And_Logs_The_Connect_Note()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new SplitRecordingPlatform();
        using var app = new AppFixture(platform);
        ClientHost.WireAppSplitTunnel(app.App, platform); // what a Linux cgroup v2 host runs at start-up
        Assert.Same(platform.Inventory, app.App.Apps);
        Assert.Null(app.App.Routing.MergeRules(
        [
            Row("d1", "app", "org.example.maps", "local"), // local first — the ordering law of the one table
            Row("v1", "app", "org.example.video", "gateway", "gw-note"),
            Row("v2", "app", "org.example.tv", "gateway", "gw-note"),
            Row("a1", "app", "org.example.browser", "gateway", "gw-note"),
        ], setDefault: false, defaultRaw: null));
        var profile = app.AddProfile(fx);

        // A full-tunnel session: the note is logged inside the connect, right after the engine's "connect: profile …" line.
        Assert.Null(app.App.RequestConnect(profile));
        Assert.Contains("app routes: 3 apps via node gw-note · 1 app on this device", AppLog.Snapshot()); // plan one-routing-table #283: rows name their gateway directly — the "no node chosen" group shape is gone
        var routes = platform.Routes!(); // the provider ClientHost handed over reads the live session
        Assert.Equal(["org.example.video", "org.example.tv", "org.example.browser"], routes.TunnelApps.Keys);
        Assert.Equal(["org.example.maps"], routes.LocalApps.ToList());
        await WaitUntilAsync(() => app.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        await app.App.Engine.DisconnectAsync();
    }

    // ---- engine: macOS app mode (plan macos-app-groups) ---------------------------------------------------------------------

    private const string AppModeLine = "app mode: direct traffic is reflected through pf (target ";
    private const string AppModeFailedLine = "app mode: could not install the direct-traffic reflection";

    [Theory]
    [InlineData(null, "auto")]                // a target flip to "this device" and back
    [InlineData(Gateway.Local, "this device")] // target "this device": still the TUN base — the node reflects unmatched traffic
    public async Task App_Mode_Runs_The_Tun_Base_Without_Carve_Outs_And_Wires_The_Reflection(string? target, string targetWord)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new ReflectingPlatform();
        var engine = NewEngine(platform, TempFile());
        var rules = new[] { new RouteRule("r1", true, RouteMatchKind.Domain, "^direct\\.", RouteActionKind.Local), new RouteRule("r2", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail") };
        var policy = new RoutePolicy(rules, target);
        engine.ExitRouting = policy;
        var logBefore = CountLog($"{AppModeLine}{targetWord})");
        try
        {
            Assert.False(engine.AppMode); // idle
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding, appMode: true));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            Assert.True(engine.AppMode);
            Assert.True(engine.RuleHooksWired);
            Assert.Equal(1, platform.Count("setup-full-tunnel"));     // the TUN base, even for target "this device"…
            Assert.Equal(0, platform.Count("setup-local-exit-base"));
            Assert.Equal(1, platform.Count("install-app-direct"));    // …with the reflection installed after it…
            Assert.True(engine.LocalEgressWired);                     // …and wired as the node's sink
            Assert.Equal(logBefore + 1, CountLog($"{AppModeLine}{targetWord})"));
            Assert.Equal(target == Gateway.Local, engine.ActiveGatewayNodeId == Gateway.Local); // the router still tracks the effective default
            Assert.True(engine.DnsStatus!.ObservationActive);          // DNS observation still feeds the policy

            // Observed names under a local rule and a node rule: no per-destination carve-out either way — the node decides per flow.
            await QueryAsync(engine.DnsStatus.Port, "direct.example");
            await QueryAsync(engine.DnsStatus.Port, "mail.example");
            await WaitUntilAsync(() => engine.CapturedDomains.Any(d => d.Domain == "direct.example") && engine.CapturedDomains.Any(d => d.Domain == "mail.example"), cts.Token);
            await Task.Delay(300, cts.Token); // the router applies on the map's Changed event — give a wrong add the chance to happen
            Assert.Equal(0, platform.Count("add-direct"));
            Assert.Equal(0, platform.Count("add-tunnel"));

            // A live target flip only changes the default verdict: no global-default toggling, no routes.
            if (target is null)
            {
                Assert.Null(engine.SelectGateway(Gateway.Local));
                await WaitUntilAsync(() => engine.ActiveGatewayNodeId == Gateway.Local, cts.Token);
                Assert.Null(engine.SelectGateway(null));
                await WaitUntilAsync(() => engine.ActiveGatewayNodeId != Gateway.Local, cts.Token);
            }
            else
            {
                policy.Set(rules, null, observeDns: true); // a hot reload of the default to auto
                await WaitUntilAsync(() => engine.ActiveGatewayNodeId != Gateway.Local, cts.Token);
                Assert.Null(engine.SelectGateway(Gateway.Local));
                await WaitUntilAsync(() => engine.ActiveGatewayNodeId == Gateway.Local, cts.Token);
            }

            Assert.Equal(0, platform.Count("install-global"));
            Assert.Equal(0, platform.Count("remove-global"));
            Assert.Equal(0, platform.Count("add-direct"));
            Assert.True(engine.LocalEgressWired);
            Assert.Equal(0, platform.Count("remove-app-direct"));

            await engine.DisconnectAsync();
            Assert.Equal(1, platform.Count("remove-app-direct")); // teardown removes the reflection
            Assert.False(engine.AppMode);
            Assert.False(engine.LocalEgressWired);
        }
        finally { engine.Shutdown(); }
    }

    public enum NoAppModeCase { NoAppRoutes, AppLocalUnsupported, NoReflection }

    [Theory]
    [InlineData(NoAppModeCase.NoAppRoutes)]         // DesktopApp passes AppMode false: the app groups route no app
    [InlineData(NoAppModeCase.AppLocalUnsupported)] // the platform refuses "this device" for app groups: the engine ignores the request
    [InlineData(NoAppModeCase.NoReflection)]        // Linux / Windows: no IAppLocalEgress — the engine ignores the request
    public async Task Without_App_Mode_The_Session_Keeps_Todays_Base_And_Carve_Outs(NoAppModeCase which)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        RecordingPlatform platform = which switch
        {
            NoAppModeCase.NoAppRoutes => new ReflectingPlatform(),
            NoAppModeCase.AppLocalUnsupported => new ReflectingPlatform { AppLocalReason = "not yet" },
            _ => new RecordingPlatform(),
        };
        var engine = NewEngine(platform, TempFile());
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], Gateway.Local);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding, appMode: which != NoAppModeCase.NoAppRoutes));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            Assert.False(engine.AppMode);
            Assert.Equal(1, platform.Count("setup-local-exit-base")); // target "this device": the LOCAL base as today
            Assert.Equal(0, platform.Count("setup-full-tunnel"));
            Assert.Equal(0, platform.Count("install-app-direct"));
            Assert.False(engine.LocalEgressWired);

            await QueryAsync(engine.DnsStatus!.Port, "mail.example");
            await WaitUntilAsync(() => platform.Count($"add-tunnel {Answer}") == 1, cts.Token); // the carve-in as today

            await engine.DisconnectAsync();
            Assert.Equal(0, platform.Count("remove-app-direct"));
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task App_Mode_Survives_A_Failed_Reflection_Install_Without_Wiring_The_Sink()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new ReflectingPlatform { InstallFails = true };
        var engine = NewEngine(platform, TempFile());
        engine.ExitRouting = new RoutePolicy([], Gateway.Local);
        var failedBefore = CountLog(AppModeFailedLine);
        var reflectedBefore = CountLog(AppModeLine);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.System, appMode: true));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected, cts.Token, 15_000);

            Assert.True(engine.AppMode);
            Assert.Equal(1, platform.Count("setup-full-tunnel"));
            Assert.Equal(1, platform.Count("install-app-direct"));
            Assert.Equal(1, platform.Count("remove-app-direct"));     // the half-installed plumbing is rolled back…
            Assert.False(engine.LocalEgressWired);                    // …local verdicts fall through to the tunnel's pick
            Assert.Equal(failedBefore + 1, CountLog(AppModeFailedLine));
            Assert.Equal(reflectedBefore, CountLog(AppModeLine));
            Assert.Equal(0, platform.Count("teardown-full-tunnel"));  // the base stays: the session is not taken down
            Assert.Equal(TunnelState.Connected, engine.State);

            var removesBeforeDisconnect = platform.Count("remove-app-direct"); // read here, not assumed: under a loaded suite the control link may re-establish the session in between, and every session start rolls back its failed install once more
            await engine.DisconnectAsync();
            Assert.True(platform.Count("remove-app-direct") > removesBeforeDisconnect, "teardown still removes (best effort)");
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Desktop_App_Asks_For_App_Mode_Only_With_App_Routes_On_A_Reflecting_Platform()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var mac = new AppFixture(new ReflectingPlatform());
        Assert.False(mac.App.ConnectAppMode()); // no app rows: today's session
        Assert.Null(mac.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local")], setDefault: false, defaultRaw: null));
        Assert.True(mac.App.ConnectAppMode());
        mac.App.ExitNode = true;
        Assert.False(mac.App.ConnectAppMode()); // so does an exit node
        mac.App.ExitNode = false;

        // The connect carries it: the live session runs app mode.
        Assert.Null(mac.App.RequestConnect(mac.AddProfile(fx)));
        await WaitUntilAsync(() => mac.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        Assert.True(mac.App.Engine.AppMode);
        Assert.Equal(1, mac.Platform.Count("install-app-direct"));
        await mac.App.Engine.DisconnectAsync();

        using var refused = new AppFixture(new ReflectingPlatform { AppLocalReason = "not yet" });
        Assert.Null(refused.App.Routing.MergeRules([Row("v1", "app", "org.example.video", "gateway", "gw-eu")], setDefault: false, defaultRaw: null));
        Assert.False(refused.App.ConnectAppMode());

        using var linux = new AppFixture(new RecordingPlatform());
        Assert.Null(linux.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local"), Row("v1", "app", "org.example.video", "gateway", "gw-eu")], setDefault: false, defaultRaw: null));
        Assert.False(linux.App.ConnectAppMode());
    }

    [Fact]
    public void App_Mode_Ignores_Switched_Off_App_Sections()
    {
        // Plan traffic-rules-switches + static-exit-node-groups: ConnectAppMode reads the ACTIVE sections — an off gateway or an off section routes no app.
        using var mac = new AppFixture(new ReflectingPlatform());
        Assert.Null(mac.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local")], setDefault: false, defaultRaw: null));
        Assert.True(mac.App.ConnectAppMode());

        Assert.Null(mac.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local", enabled: false)], setDefault: false, defaultRaw: null)); // the row goes off
        Assert.False(mac.App.ConnectAppMode());
        Assert.True(mac.App.SessionAppRoutes().IsEmpty);

        Assert.Null(mac.App.Routing.MergeRules([Row("d1", "app", "org.example.maps", "local")], setDefault: false, defaultRaw: null)); // back on → app mode again
        Assert.True(mac.App.ConnectAppMode());
    }

    [Fact]
    public void A_Lone_Block_Row_Needs_No_App_Mode()
    {
        // Plan one-routing-table #283: app mode is a MEMBERSHIP question — routed and "this device" rows. A block row
        // only NAMES its app (an identity for the refusal); the app of a lone `app → block` row meets the refusal on the
        // ordinary tunnel-base session — no relay to install, nothing to reflect.
        using var mac = new AppFixture(new ReflectingPlatform());
        Assert.Null(mac.App.Routing.MergeRules([Row("b1", "app", "org.example.blocked", "block")], setDefault: false, defaultRaw: null));
        Assert.False(mac.App.ConnectAppMode()); // named, but neither routed nor "this device": no app mode

        Assert.Null(mac.App.Routing.MergeRules(
        [
            Row("b1", "app", "org.example.blocked", "block"),
            Row("g1", "app", "org.example.video", "gateway", "gw-eu"), // one real membership row and the relay is wanted
        ], setDefault: false, defaultRaw: null));
        Assert.True(mac.App.ConnectAppMode());
    }

    /// <summary>A recording platform that can reflect direct verdicts (plan macos-app-groups — what <c>MacPlatform</c> implements);
    /// <see cref="InstallFails"/> makes <see cref="InstallAppDirect"/> throw.</summary>
    private sealed class ReflectingPlatform : RecordingPlatform, IAppLocalEgress
    {
        public bool InstallFails { get; init; }

        public void InstallAppDirect(TunnelRouting routing)
        {
            Log("install-app-direct");
            if (InstallFails)
            {
                throw new InvalidOperationException("pfctl: no such anchor");
            }
        }

        public void RemoveAppDirect() => Log("remove-app-direct");
        public void Reflect(ReadOnlySpan<byte> packet) => Log("reflect");
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------------

    private static Engine NewEngine(RecordingPlatform platform, string localExitState) => new(platform)
    {
        CapturedDomainsPath = TempFile(),
        DnsBindPort = TakeFreeUdpPort(),
        DohProviderRoutesStatePath = TempFile(),
        LocalExitStatePath = localExitState, // never the real client state dir
        SocketMarkEscapes = true,            // no DoH provider host routes: every add-direct/add-tunnel below is the router's
        ProviderHostResolver = _ => [IPAddress.Parse("203.0.113.53")],
        DohClientFactory = (url, pins, diag) => new DohClient(url, TimeSpan.FromSeconds(2), 0, false, diag, new FakeProvider(), pinnedAddresses: pins),
    };

    private static string? Connect(Engine engine, MeshServerFixture fx, ClientDnsMode dns, bool appMode = false)
    {
        var (cfg, _) = fx.Mint();
        return engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, null,
            DnsMode: dns, DohProviders: ["cloudflare"], AppMode: appMode));
    }

    private static int CountLog(string prefix) => AppLog.Entries().Count(e => e.Message.StartsWith(prefix, StringComparison.Ordinal));

    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"idnet-fulltunnel-{Guid.NewGuid():N}.json");

    private static int TakeFreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!)!.Port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20, ct);
        }
    }

    private static async Task<(int Rcode, List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> Answers)> QueryAsync(int port, string name)
    {
        using var udp = new UdpClient();
        var id = (ushort)(Environment.TickCount & 0xFFFF);
        await udp.SendAsync(DnsWire.BuildQuery(id, name, DnsWire.TypeA), new IPEndPoint(IPAddress.Loopback, port));
        var recv = await udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(DnsWire.TryParseResponse(recv.Buffer, out _, out var rcode, out _, out var answers));
        return (rcode, answers);
    }

    /// <summary>A DesktopApp over temp files and a recording platform (the DesiredConnectionStateTests discipline: every
    /// engine-side state file and the resolver port stay out of the real client config).</summary>
    private sealed class AppFixture : IDisposable
    {
        public readonly string Dir;
        public readonly DesktopApp App;
        public readonly RecordingPlatform Platform;

        public AppFixture(RecordingPlatform platform)
        {
            Platform = platform;
            Dir = Directory.CreateTempSubdirectory("idnet-fulltunnel-").FullName;
            App = new DesktopApp(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "rules.json"), Path.Combine(Dir, "port-forwards.json"), Path.Combine(Dir, "routing.json"), platform,
                Path.Combine(Dir, "update-settings.json"), Path.Combine(Dir, "connection-state.json"));
            App.Engine.CapturedDomainsPath = Path.Combine(Dir, "captured-domains.json");
            App.Engine.DohProviderRoutesStatePath = Path.Combine(Dir, "doh-routes.json");
            App.Engine.LocalExitStatePath = Path.Combine(Dir, "local-exit.json");
            App.Engine.DnsBindPort = TakeFreeUdpPort();
            App.Engine.ProviderHostResolver = _ => [];
        }

        public Profile AddProfile(MeshServerFixture fx)
        {
            var (cfg, _) = fx.Mint();
            return App.AddProfile(new Profile
            {
                Name = "full-tunnel",
                Host = "127.0.0.1",
                TcpPort = fx.Server.TcpPort,
                UdpPort = fx.Server.UdpPort,
                ServerPubHex = cfg.ServerPubHex,
                NodeKeyHex = cfg.NodeKeyHex,
                Network = cfg.Network,
            });
        }

        public void Dispose()
        {
            App.Engine.Shutdown();
            App.Dispose();
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    private sealed class FakeInventory : IAppInventory
    {
        public IReadOnlyList<LaunchableApp> ListApps() => [new LaunchableApp("Browser", "org.example.browser")];
    }

    /// <summary>Answers every DoH POST with NOERROR/A <see cref="Answer"/>.</summary>
    private sealed class FakeProvider : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            Assert.True(DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out var rd));
            var answer = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 60, Answer);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(answer) };
        }
    }

    /// <summary>A recording platform that can split by app (plan traffic-rules-app-groups) — what <see cref="ClientHost.WireAppSplitTunnel"/>
    /// wires on a Linux cgroup v2 host; it keeps the app-routes provider it is handed.</summary>
    private sealed class SplitRecordingPlatform : RecordingPlatform, IAppSplitTunnel
    {
        public Func<AppRoutes>? Routes { get; private set; }
        public string? AppSplitUnsupported => null;
        public IAppInventory Inventory { get; } = new FakeInventory();
        public Func<AppRoutes>? AppRoutesProvider { set => Routes = value; }
    }

    /// <summary>A recording platform that can tell a flow's app (plan traffic-rules-app-groups): pins every flow to "gw-app".</summary>
    private sealed class AppAwarePlatform : RecordingPlatform, IAppFlowGateways
    {
        public List<FlowKey> Asked { get; } = [];

        public string? GatewayFor(FlowKey flow)
        {
            Asked.Add(flow);
            return "gw-app";
        }
    }

    /// <summary>Records every kernel-facing call; <see cref="LocalExitReason"/> makes it a
    /// platform without per-destination routing.</summary>
    private class RecordingPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];

        public string? LocalExitReason { get; init; }

        /// <summary>Plan service-start-cleanup-drain #148: when non-null the TUN base install throws with this text after being
        /// recorded (the engine's degraded-base posture must then be loud and actionable).</summary>
        public string? SetupFullTunnelThrows { get; init; }

        /// <summary>Plan macos-app-groups: why "this device" is refused for app groups (<see cref="IClientPlatform.AppLocalUnsupported"/>);
        /// null = allowed, the interface default.</summary>
        public string? AppLocalReason { get; init; }

        /// <summary>The routing of the last base setup (plan traffic-rules-app-groups: it carries the live advertised-LAN reader).</summary>
        public TunnelRouting? LastRouting
        {
            get { lock (_gate) { return _lastRouting; } }
            private set { lock (_gate) { _lastRouting = value; } }
        }

        private TunnelRouting? _lastRouting;

        public string Name => "recording";
        public ITun CreateTun() { Log("create-tun"); return LoopbackTun.CreatePair().A; }
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => Log($"configure-interface {ip}");
        public void SetupFullTunnel(TunnelRouting r)
        {
            LastRouting = r;
            Log("setup-full-tunnel");
            if (SetupFullTunnelThrows is { } boom)
            {
                throw new Exception(boom);
            }
        }
        public void TeardownFullTunnel(TunnelRouting r) => Log("teardown-full-tunnel");
        public string? ExitNodeUnsupported => "not needed in this test";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => Log($"dns-redirect :{localPort}");
        public void TeardownDnsRedirect() => Log("teardown-dns-redirect");
        public string? LocalExitUnsupported => LocalExitReason;
        public string? AppLocalUnsupported => AppLocalReason;
        public void SetupLocalExitBase(TunnelRouting r) { LastRouting = r; Log("setup-local-exit-base"); }
        public void InstallGlobalTunnelDefault() => Log("install-global");
        public void RemoveGlobalTunnelDefault() => Log("remove-global");
        public void AddDirectRoute(IPAddress d) => Log($"add-direct {d}");
        public void AddTunnelRoute(IPAddress d) => Log($"add-tunnel {d}");
        public void RemoveDirectRoute(IPAddress d) => Log($"remove-direct {d}");
        public void RemoveTunnelRoute(IPAddress d) => Log($"remove-tunnel {d}");
        public void CleanupRouting() => Log("cleanup-routing");
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);

        protected void Log(string what)
        {
            lock (_gate)
            {
                _calls.Add(what);
            }
        }

        public int Count(string prefix)
        {
            lock (_gate)
            {
                return _calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal));
            }
        }
    }
}
