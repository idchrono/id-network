using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan full-tunnel-app-domain-rules (on top of plan route-mode-selector): two route modes. Every non-exit-node
/// <see cref="RouteMode.Full"/> session applies the rules — it hands the rule hooks to the MeshNode, observes DNS, creates the
/// local-exit router and accepts <c>SelectGateway("local")</c>; the unmatched-traffic target decides the base (missing = auto
/// and a node → TUN-default, <c>local</c> → LOCAL-default). On a platform without per-destination routing (Android-like)
/// a <c>local</c> target turns into a per-app VPN when apps are selected (no fallback warning) and into a mesh-only connect when
/// none are. Mesh-only itself stays covered by <see cref="MeshOnlyModeTests"/>. End-to-end against a real CoordinationServer
/// behind a recording platform, in the <c>MeshOnlyModeTests</c> style.</summary>
[Collection("engine-session")] // a real Engine logging to the process-wide AppLog — and these tests count AppLog lines
public sealed class RouteModeEngineTests
{
    /// <summary>What the fake DoH provider answers for every name — the address observation would record.</summary>
    private static readonly IPAddress Answer = IPAddress.Parse("198.51.100.7");

    private const string ReapplyLine = "exit routing: settings changed mid-session";
    private const string FallbackLine = "local exit node not supported on recording";
    private const string PerAppVpnLine = "local exit: unmatched traffic of non-selected apps goes direct (per-app VPN)";
    private const string EmptyListMeshLine = "route mode: unmatched traffic goes direct and no apps are selected — this session runs mesh only (only the mesh is reachable, internet goes direct)";

    // ---- engine: full tunnel, target auto / node (TUN-default) ------------------------------------------------------------

    [Theory]
    [InlineData(null)]     // a missing default is auto — no longer "this device"
    [InlineData("gw-eu")]  // a node target keeps the RU/EU steering: TUN-default, "local" rules carve their domains OUT
    public async Task Full_With_Auto_Or_Node_Target_Runs_Tun_Base_With_Router_Rule_Hooks_And_Observation(string? target)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile());
        var policy = new ExitRoutingPolicy(target, [new ExitNodeRule("r1", "^direct\\.", Gateway.Local)]);
        engine.ExitRouting = policy;
        try
        {
            Assert.Null(Connect(engine, fx, RouteMode.Full, ClientDnsMode.DirectDoh));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            Assert.Equal(RouteMode.Full, engine.RouteMode);
            Assert.True(engine.RuleHooksWired);                    // GatewayCandidatesFor / RuleGatewaysFor on the node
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
            policy.Set(target, [new ExitNodeRule("r1", "^direct\\.", Gateway.Local), new ExitNodeRule("r2", "^video\\.", "gw-video")], wantsObservation: true);
            await WaitUntilAsync(() => CountLog(ReapplyLine) > before, cts.Token);

            // "this device" is accepted live: the router flips to the LOCAL-default base.
            Assert.Null(engine.SelectGateway(Gateway.Local));
            await WaitUntilAsync(() => platform.Count("remove-global") == 1, cts.Token);
            Assert.Null(engine.SelectGateway(null)); // auto-pick stays available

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
        engine.ExitRouting = new ExitRoutingPolicy(Gateway.Local, [new ExitNodeRule("r1", "^mail\\.", "gw-mail")]);
        try
        {
            Assert.Null(Connect(engine, fx, RouteMode.Full, ClientDnsMode.DirectDoh));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            Assert.True(engine.RuleHooksWired);
            Assert.Equal(1, platform.Count("setup-local-exit-base")); // unmatched traffic goes direct…
            Assert.Equal(0, platform.Count("setup-full-tunnel"));
            Assert.Equal(Gateway.Local, engine.ActiveGatewayNodeId);    // …the router runs LOCAL-default…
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
        Assert.Equal(RouteMode.Full, p.RouteMode);  // old call sites / tests: full tunnel…
        Assert.True(p.RulesApply);                  // …which now applies the rules
        Assert.False(p.AppsOnlyVpn);
        Assert.False((p with { RouteMode = RouteMode.Mesh }).RulesApply);
        Assert.False((p with { MeshOnly = true }).RulesApply);  // mesh-only ignores rules
        Assert.False((p with { ExitNode = true }).RulesApply);  // so does an exit node
    }

    [Fact]
    public async Task Mesh_Only_Session_Refuses_This_Device_And_Applies_Nothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile());
        engine.ExitRouting = new ExitRoutingPolicy(Gateway.Local, [new ExitNodeRule("r1", "^mail\\.", "gw-mail")]);
        try
        {
            Assert.Null(Connect(engine, fx, RouteMode.Mesh, ClientDnsMode.System, meshOnly: true));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected, cts.Token, 15_000);

            Assert.Equal(RouteMode.Mesh, engine.RouteMode);
            Assert.False(engine.RuleHooksWired);
            Assert.Equal(0, platform.Count("setup-full-tunnel"));
            Assert.Equal(0, platform.Count("setup-local-exit-base"));
            Assert.Equal("'this device' is only available in Full tunnel", engine.SelectGateway(Gateway.Local));

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- platform without per-destination routing (Android-like) ----------------------------------------------------------

    [Fact]
    public async Task Without_Local_Exit_A_Node_Target_Full_Tunnels_And_A_Live_Flip_To_This_Device_Applies_At_The_Next_Connect()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { LocalExitReason = "no per-destination routing here" };
        var engine = NewEngine(platform, TempFile());
        engine.ExitRouting = new ExitRoutingPolicy(null, []); // auto target: every app in the VPN
        try
        {
            Assert.Null(Connect(engine, fx, RouteMode.Full, ClientDnsMode.System));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected, cts.Token, 15_000);

            Assert.Equal(1, platform.Count("setup-full-tunnel"));
            Assert.Equal(0, platform.Count("setup-local-exit-base"));
            Assert.Equal(Engine.AppliesAtNextConnect, engine.SelectGateway(Gateway.Local)); // the VPN's shape is baked at connect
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
        Assert.Null(app.App.Routing.SetAllowedApps(["org.example.browser"]));
        Assert.Null(app.App.Routing.SetExitNodes(Gateway.Local, []));

        Assert.Equal((RouteMode.Full, false), app.App.ConnectRouteMode());
        Assert.True(app.App.ConnectAppsOnlyVpn());
        Assert.False(app.App.AppsOnlyVpn); // idle: no session carries the flag yet
        Assert.Null(StateRouteMode(app.App));

        var fallbackBefore = CountLog(FallbackLine);
        var perAppBefore = CountLog(PerAppVpnLine);
        Assert.Null(app.App.RequestConnect(app.AddProfile(fx)));
        await WaitUntilAsync(() => app.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        await WaitUntilAsync(() => CountLog(PerAppVpnLine) > perAppBefore, cts.Token);

        Assert.True(app.App.AppsOnlyVpn);                  // the hosts' allowlist provider reads this
        Assert.True(app.App.Engine.AppsOnlyVpn);
        Assert.Equal(fallbackBefore, CountLog(FallbackLine)); // no "falling back to full tunnel" warning for a per-app VPN
        Assert.Equal(RouteMode.Full, app.App.Engine.RouteMode);
        Assert.Equal("full", StateRouteMode(app.App));     // /api/state: the live effective mode
        Assert.Equal(1, app.Platform.Count("setup-full-tunnel")); // the base stays full tunnel; the VPN restricts the apps
        Assert.Equal(["org.example.browser"], app.App.SessionAllowedApps());

        // "this device" again is the same side; a stored switch to auto + auto-pick crosses the boundary → next connect.
        Assert.Null(app.App.Engine.SelectGateway(Gateway.Local));
        Assert.Null(app.App.Routing.SetExitNodes(null, []));
        Assert.Equal(Engine.AppliesAtNextConnect, app.App.Engine.SelectGateway(null));
        Assert.True(app.App.AppsOnlyVpn); // the live session keeps its shape
        await app.App.Engine.DisconnectAsync();
        Assert.False(app.App.AppsOnlyVpn);
    }

    [Fact]
    public async Task Without_Local_Exit_This_Device_With_An_Empty_List_Runs_Mesh_Only_And_Says_Why()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var app = new AppFixture(new RecordingPlatform { LocalExitReason = "no per-destination routing here" });
        Assert.Null(app.App.Routing.SetExitNodes(Gateway.Local, [])); // no apps selected

        Assert.Equal((RouteMode.Mesh, true), app.App.ConnectRouteMode());
        Assert.Contains(EmptyListMeshLine, AppLog.Snapshot());
        Assert.False(app.App.ConnectAppsOnlyVpn());

        Assert.Null(app.App.RequestConnect(app.AddProfile(fx)));
        await WaitUntilAsync(() => app.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        Assert.True(app.App.Engine.MeshOnly);
        Assert.Equal(RouteMode.Mesh, app.App.Engine.RouteMode);
        Assert.Equal("mesh", StateRouteMode(app.App)); // /api/state: the live effective mode, next to meshOnly
        Assert.False(app.App.AppsOnlyVpn);
        Assert.Equal(0, app.Platform.Count("setup-full-tunnel"));
        Assert.Equal(0, app.Platform.Count("setup-local-exit-base"));
        Assert.Equal(RouteMode.Full, app.App.Routing.RouteMode); // the stored mode is untouched
        await app.App.Engine.DisconnectAsync();
    }

    [Fact]
    public void Exit_Nodes_And_Platforms_With_Local_Exit_Never_Fall_Back_To_Mesh_Only()
    {
        using var android = new AppFixture(new RecordingPlatform { LocalExitReason = "no per-destination routing here" });
        Assert.Null(android.App.Routing.SetExitNodes(Gateway.Local, []));
        Assert.Null(android.App.Routing.SetAllowedApps(["org.example.browser"]));
        android.App.ExitNode = true; // an exit node ignores apps/domains exactly as before
        Assert.Equal((RouteMode.Full, false), android.App.ConnectRouteMode());
        Assert.False(android.App.ConnectAppsOnlyVpn());
        Assert.Null(android.App.Routing.SetAllowedApps([]));
        Assert.Equal((RouteMode.Full, false), android.App.ConnectRouteMode()); // an empty list must not turn it into a refused mesh-only connect

        using var desktop = new AppFixture(new RecordingPlatform()); // per-destination routing: "this device" is the LOCAL base, whatever the list
        Assert.Null(desktop.App.Routing.SetExitNodes(Gateway.Local, []));
        Assert.Equal((RouteMode.Full, false), desktop.App.ConnectRouteMode());
        Assert.False(desktop.App.ConnectAppsOnlyVpn());
    }

    // ---- DesktopApp: the platforms' allowlist provider ---------------------------------------------------------------------

    [Fact]
    public async Task Session_Allowlist_Follows_The_Live_Session_Mode_Not_A_Mid_Session_Stored_Switch()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var app = new AppFixture(new RecordingPlatform());
        app.App.Apps = new FakeInventory();
        Assert.Null(app.App.Routing.SetAllowedApps(["org.example.browser"]));
        Assert.Equal(["org.example.browser"], app.App.SessionAllowedApps()); // idle: the stored mode answers (the pre-session connect note)
        var profile = app.AddProfile(fx);

        // A full-tunnel session: a stored switch to Mesh mid-session does not flip it, list edits still land live.
        Assert.Null(app.App.RequestConnect(profile));
        await WaitUntilAsync(() => app.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        Assert.Equal(RouteMode.Full, app.App.Engine.RouteMode);
        Assert.Null(app.App.Routing.SetRouteMode(RouteMode.Mesh));
        Assert.Equal(["org.example.browser"], app.App.SessionAllowedApps());
        Assert.Null(app.App.Routing.SetAllowedApps(["org.example.browser", "org.example.chat"]));
        Assert.Equal(["org.example.browser", "org.example.chat"], app.App.SessionAllowedApps());
        await app.App.Engine.DisconnectAsync();
        Assert.Empty(app.App.SessionAllowedApps()); // idle again: the stored Mesh answers

        // A mesh-only session: a stored switch to Full mid-session does not turn the allowlist on.
        Assert.Null(app.App.RequestConnect(profile));
        await WaitUntilAsync(() => app.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        Assert.Equal(RouteMode.Mesh, app.App.Engine.RouteMode);
        Assert.Null(app.App.Routing.SetRouteMode(RouteMode.Full));
        Assert.Empty(app.App.SessionAllowedApps());
        await app.App.Engine.DisconnectAsync();
    }

    [Fact]
    public void Session_Allowlist_Pure_Decision_Reads_The_Stored_Mode_Only_While_Idle()
    {
        IReadOnlyList<string> list = ["firefox"];
        var storedReads = 0;
        RouteMode Stored(RouteMode m) { storedReads++; return m; }

        Assert.Equal(list, DesktopApp.SessionAllowedApps(RouteMode.Full, () => Stored(RouteMode.Mesh), list));
        Assert.Empty(DesktopApp.SessionAllowedApps(RouteMode.Mesh, () => Stored(RouteMode.Full), list)); // incl. the empty-list mesh fallback
        Assert.Equal(0, storedReads); // a live session never consults the store
        Assert.Equal(list, DesktopApp.SessionAllowedApps(null, () => Stored(RouteMode.Full), list));
        Assert.Empty(DesktopApp.SessionAllowedApps(null, () => Stored(RouteMode.Mesh), list));
        Assert.Equal(2, storedReads);
    }

    [Theory]
    [InlineData(RouteMode.Full, false)]
    [InlineData(RouteMode.Mesh, true)]
    public void Stored_Modes_Pass_Through_On_A_Platform_With_Local_Exit(RouteMode mode, bool meshOnly)
    {
        using var app = new AppFixture(new RecordingPlatform());
        Assert.Null(app.App.Routing.SetExitNodes(Gateway.Local, [])); // "this device" + no apps: only Android-like platforms fall back
        Assert.Null(app.App.Routing.SetRouteMode(mode));
        Assert.Equal((mode, meshOnly), app.App.ConnectRouteMode());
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

    private static string? Connect(Engine engine, MeshServerFixture fx, RouteMode mode, ClientDnsMode dns, bool meshOnly = false)
    {
        var (cfg, _) = fx.Mint();
        return engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.PskHex), cfg.NodeKeyHex, cfg.Network, null,
            DnsMode: dns, DohProvider: "cloudflare", RouteMode: mode, MeshOnly: meshOnly));
    }

    /// <summary>The <c>/api/state</c> <c>routeMode</c> slot (null while idle — the web serializer then omits it).</summary>
    private static string? StateRouteMode(DesktopApp app) => System.Text.Json.JsonSerializer.SerializeToElement(app.GetState()).GetProperty("routeMode").GetString();

    private static int CountLog(string prefix) => AppLog.Entries().Count(e => e.Message.StartsWith(prefix, StringComparison.Ordinal));

    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"idnet-routemode-{Guid.NewGuid():N}.json");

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
            Dir = Directory.CreateTempSubdirectory("idnet-routemode-").FullName;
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
            return App.UpsertProfile(new Profile
            {
                Name = "route-mode",
                Host = "127.0.0.1",
                TcpPort = fx.Server.TcpPort,
                UdpPort = fx.Server.UdpPort,
                PskHex = cfg.PskHex,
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

    /// <summary>Records every kernel-facing call (the MeshOnlyModeTests platform); <see cref="LocalExitReason"/> makes it a
    /// platform without per-destination routing.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];

        public string? LocalExitReason { get; init; }

        public string Name => "recording";
        public ITun CreateTun() { Log("create-tun"); return LoopbackTun.CreatePair().A; }
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => Log($"configure-interface {ip}");
        public void SetupFullTunnel(TunnelRouting r) => Log("setup-full-tunnel");
        public void TeardownFullTunnel(TunnelRouting r) => Log("teardown-full-tunnel");
        public string? ExitNodeUnsupported => "not needed in this test";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => Log($"dns-redirect :{localPort}");
        public void TeardownDnsRedirect() => Log("teardown-dns-redirect");
        public string? LocalExitUnsupported => LocalExitReason;
        public void SetupLocalExitBase(TunnelRouting r) => Log("setup-local-exit-base");
        public void InstallGlobalTunnelDefault() => Log("install-global");
        public void RemoveGlobalTunnelDefault() => Log("remove-global");
        public void AddDirectRoute(IPAddress d) => Log($"add-direct {d}");
        public void AddTunnelRoute(IPAddress d) => Log($"add-tunnel {d}");
        public void AddTunnelSubnet(string cidr) => Log($"add-subnet {cidr}");
        public void RemoveDirectRoute(IPAddress d) => Log($"remove-direct {d}");
        public void RemoveTunnelRoute(IPAddress d) => Log($"remove-tunnel {d}");
        public void RemoveTunnelSubnet(string cidr) => Log($"remove-subnet {cidr}");
        public void CleanupRouting() => Log("cleanup-routing");
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);

        private void Log(string what)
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
