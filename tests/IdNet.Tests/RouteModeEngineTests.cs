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

/// <summary>Plan route-mode-selector (task 02): the engine applies exactly the machinery of the session's route mode. Only
/// <see cref="RouteMode.Domains"/> hands the rule hooks to the MeshNode, observes DNS, may run the LOCAL-default base (a missing
/// default there means "this device") and creates the local-exit router; Full and Apps always full-tunnel and ignore stored
/// rules, defaults and observation wishes; <c>SelectGateway("local")</c> is refused outside domain routing. The DesktopApp half
/// covers the connect-time degrade (a mode the platform cannot do → full + warning) and App split with an empty list → mesh
/// only. Mesh-only itself stays covered, unchanged, by <see cref="MeshOnlyModeTests"/>. End-to-end against a real
/// CoordinationServer behind a recording platform, in the <c>MeshOnlyModeTests</c> style.</summary>
[Collection("engine-session")] // a real Engine logging to the process-wide AppLog — and these tests count AppLog lines
public sealed class RouteModeEngineTests
{
    /// <summary>What the fake DoH provider answers for every name — the address observation would record.</summary>
    private static readonly IPAddress Answer = IPAddress.Parse("198.51.100.7");

    private const string ReapplyLine = "exit routing: settings changed mid-session";

    // ---- engine: full / apps ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(RouteMode.Full)]
    [InlineData(RouteMode.Apps)] // the allowlist is a platform concern — at engine level App split is exactly a full tunnel
    public async Task Full_And_Apps_Full_Tunnel_And_Ignore_Rules_Default_And_Observation(RouteMode mode)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var localExitState = TempFile();
        var engine = NewEngine(platform, localExitState);
        // Everything a domain session would act on: a LOCAL default (would pick the local-exit base) and a rule (rule hooks +
        // the observation wish) — all of it must be ignored here.
        var policy = new ExitRoutingPolicy(Gateway.Local, [new ExitNodeRule("r1", "^mail\\.", "gw-mail")]); // ≥1 rule ⇒ observation wished
        engine.ExitRouting = policy;
        try
        {
            Assert.Null(Connect(engine, fx, mode, ClientDnsMode.DirectDoh));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            Assert.Equal(mode, engine.RouteMode);
            Assert.False(engine.MeshOnly);
            Assert.False(engine.RuleHooksWired);                     // no GatewayCandidatesFor / RuleGatewaysFor on the node
            Assert.Equal(1, platform.Count("setup-full-tunnel"));    // full tunnel even though the stored default is "local"…
            Assert.Equal(0, platform.Count("setup-local-exit-base"));
            Assert.NotEqual(Gateway.Local, engine.ActiveGatewayNodeId);
            Assert.False(File.Exists(localExitState));               // …and no local-exit router was ever created (it mirrors its state on first apply)
            Assert.Equal(0, platform.Count("install-global"));
            Assert.Equal(0, platform.Count("remove-global"));

            // The DoH resolver answers (DNS mode is independent of the route mode) but records NOTHING for the rules.
            var (rcode, _) = await QueryAsync(engine.DnsStatus!.Port, "mail.example");
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            await Task.Delay(200, cts.Token);
            Assert.Empty(engine.CapturedDomains);
            Assert.Equal(0, platform.Count("add-tunnel"));
            Assert.Equal(0, platform.Count("add-direct"));
            Assert.False(engine.DnsStatus!.ObservationActive);
            Assert.Null(engine.DnsStatus.ObservationInertReason);

            // A policy hot reload is a no-op for this session — nothing to re-apply.
            var before = CountLog(ReapplyLine);
            policy.Set("gw-other", [new ExitNodeRule("r2", "^video\\.", "gw-video")], wantsObservation: true);
            await Task.Delay(200, cts.Token);
            Assert.Equal(before, CountLog(ReapplyLine));

            // "this device" is a domain-routing-only target.
            Assert.Equal("'this device' is only available in Domain routing", engine.SelectGateway(Gateway.Local));
            Assert.Null(engine.SelectGateway(null)); // auto-pick stays available

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public void Default_Connect_Params_Mean_Full_Tunnel()
    {
        var p = new ConnectParams("t", "h", 1, 1, new byte[32], "k", "n", null);
        Assert.Equal(RouteMode.Full, p.RouteMode);  // old call sites / tests keep today's meaning
        Assert.False(p.RulesApply);
        Assert.True((p with { RouteMode = RouteMode.Domains }).RulesApply);
        Assert.False((p with { RouteMode = RouteMode.Domains, MeshOnly = true }).RulesApply); // mesh-only ignores rules
        Assert.False((p with { RouteMode = RouteMode.Domains, ExitNode = true }).RulesApply); // so does an exit node
    }

    // ---- engine: domains ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Domains_With_Default_Unset_Runs_Local_Base_With_Router_Rules_And_Observation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile());
        var policy = new ExitRoutingPolicy(null, [new ExitNodeRule("r1", "^mail\\.", "gw-mail")]); // NO default: domain routing reads it as "local"
        engine.ExitRouting = policy;
        try
        {
            Assert.Null(Connect(engine, fx, RouteMode.Domains, ClientDnsMode.DirectDoh));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            Assert.Equal(RouteMode.Domains, engine.RouteMode);
            Assert.True(engine.RuleHooksWired);
            Assert.Equal(1, platform.Count("setup-local-exit-base")); // unmatched traffic goes direct…
            Assert.Equal(0, platform.Count("setup-full-tunnel"));
            Assert.Equal(Gateway.Local, engine.ActiveGatewayNodeId);    // …the router runs LOCAL-default…
            Assert.Equal(0, platform.Count("install-global"));          // …and its first apply did not flip back to TUN-default
            Assert.True(engine.DnsStatus!.ObservationActive);

            // An observed name matching a node rule is carved INTO the tunnel per destination.
            await QueryAsync(engine.DnsStatus.Port, "mail.example");
            await WaitUntilAsync(() => engine.CapturedDomains.Any(d => d.Domain == "mail.example"), cts.Token);
            await WaitUntilAsync(() => platform.Count($"add-tunnel {Answer}") == 1, cts.Token);

            // Hot reload re-applies for a domain session (the positive control of the full/apps no-op).
            var before = CountLog(ReapplyLine);
            policy.Set(null, [new ExitNodeRule("r1", "^mail\\.", "gw-mail"), new ExitNodeRule("r2", "^video\\.", "gw-video")], wantsObservation: true);
            await WaitUntilAsync(() => CountLog(ReapplyLine) > before, cts.Token);

            Assert.Null(engine.SelectGateway(Gateway.Local)); // "this device" is accepted here

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Domains_With_Node_Default_Full_Tunnels_With_Router_And_Rule_Hooks()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile());
        // A node default keeps today's RU/EU steering: TUN-default base, a "local" rule carves its domains OUT.
        engine.ExitRouting = new ExitRoutingPolicy("gw-eu", [new ExitNodeRule("r1", "^direct\\.", Gateway.Local)]);
        try
        {
            Assert.Null(Connect(engine, fx, RouteMode.Domains, ClientDnsMode.DirectDoh));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            Assert.True(engine.RuleHooksWired);
            Assert.Equal(1, platform.Count("setup-full-tunnel"));
            Assert.Equal(0, platform.Count("setup-local-exit-base"));
            Assert.NotEqual(Gateway.Local, engine.ActiveGatewayNodeId);

            // The router exists: an observed name under a local rule gets its bypass route.
            await QueryAsync(engine.DnsStatus!.Port, "direct.example");
            await WaitUntilAsync(() => platform.Count($"add-direct {Answer}") == 1, cts.Token);

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- DesktopApp: capability degrade + empty app list -------------------------------------------------------------------

    [Fact]
    public async Task Domains_On_A_Platform_Without_Local_Exit_Degrades_To_Full_With_A_Warning()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var app = new AppFixture(new RecordingPlatform { LocalExitReason = "no per-destination routing here" });
        Assert.Null(app.App.Routing.SetRouteMode(RouteMode.Domains));

        Assert.Equal((RouteMode.Full, false), app.App.ConnectRouteMode());
        Assert.Contains("route mode: domain routing is not supported on recording (no per-destination routing here) — this session runs as full tunnel", AppLog.Snapshot());
        Assert.Null(StateRouteMode(app.App)); // idle: no live session, no effective mode

        Assert.Null(app.App.RequestConnect(app.AddProfile(fx)));
        await WaitUntilAsync(() => app.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        Assert.Equal(RouteMode.Full, app.App.Engine.RouteMode); // the EFFECTIVE mode reached the engine…
        Assert.Equal("full", StateRouteMode(app.App));            // …and /api/state reports it…
        Assert.Equal(RouteMode.Domains, app.App.Routing.RouteMode); // …while the stored choice is kept
        Assert.Equal(1, app.Platform.Count("setup-full-tunnel"));
        Assert.Equal(0, app.Platform.Count("setup-local-exit-base"));
        await app.App.Engine.DisconnectAsync();
    }

    [Fact]
    public void Apps_Without_An_App_Inventory_Degrades_To_Full_With_A_Warning()
    {
        using var app = new AppFixture(new RecordingPlatform());
        Assert.Null(app.App.Routing.SetAllowedApps(["org.example.browser"]));
        Assert.Null(app.App.Routing.SetRouteMode(RouteMode.Apps));
        Assert.Null(app.App.Apps); // no per-app capability registered on this host

        Assert.Equal((RouteMode.Full, false), app.App.ConnectRouteMode());
        Assert.Contains("route mode: app split is not supported on recording", AppLog.Snapshot());
    }

    [Fact]
    public async Task Apps_With_An_Empty_List_Runs_Mesh_Only_And_Says_Why()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var app = new AppFixture(new RecordingPlatform());
        app.App.Apps = new FakeInventory();
        Assert.Null(app.App.Routing.SetRouteMode(RouteMode.Apps)); // no apps selected

        Assert.Equal((RouteMode.Mesh, true), app.App.ConnectRouteMode());
        Assert.Contains("route mode: app split with no apps selected — this session runs mesh only", AppLog.Snapshot());

        Assert.Null(app.App.RequestConnect(app.AddProfile(fx)));
        await WaitUntilAsync(() => app.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        Assert.True(app.App.Engine.MeshOnly);
        Assert.Equal(RouteMode.Mesh, app.App.Engine.RouteMode);
        Assert.Equal("mesh", StateRouteMode(app.App)); // /api/state: the live effective mode, next to meshOnly
        Assert.Equal(0, app.Platform.Count("setup-full-tunnel"));
        Assert.Equal(0, app.Platform.Count("setup-local-exit-base"));
        Assert.Equal(RouteMode.Apps, app.App.Routing.RouteMode); // the stored mode is untouched
        await app.App.Engine.DisconnectAsync();
    }

    [Fact]
    public void Apps_With_A_List_Stays_Apps_And_Exit_Nodes_Never_Fall_Back_To_Mesh_Only()
    {
        using var app = new AppFixture(new RecordingPlatform());
        app.App.Apps = new FakeInventory();
        Assert.Null(app.App.Routing.SetRouteMode(RouteMode.Apps));
        Assert.Null(app.App.Routing.SetAllowedApps(["org.example.browser"]));
        Assert.Equal((RouteMode.Apps, false), app.App.ConnectRouteMode());

        // An exit node ignores apps/domains exactly as before — an empty list must not turn it into a refused mesh-only connect.
        Assert.Null(app.App.Routing.SetAllowedApps([]));
        app.App.ExitNode = true;
        Assert.Equal((RouteMode.Apps, false), app.App.ConnectRouteMode());
    }

    // ---- DesktopApp: the platforms' allowlist provider (task 03) -------------------------------------------------------------

    [Fact]
    public async Task Session_Allowlist_Follows_The_Live_Session_Mode_Not_A_Mid_Session_Stored_Switch()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var app = new AppFixture(new RecordingPlatform());
        app.App.Apps = new FakeInventory();
        Assert.Null(app.App.Routing.SetAllowedApps(["org.example.browser"]));
        Assert.Null(app.App.Routing.SetRouteMode(RouteMode.Apps));
        Assert.Equal(["org.example.browser"], app.App.SessionAllowedApps()); // idle: the stored mode answers (the pre-session connect note)
        var profile = app.AddProfile(fx);

        // An App split session: a stored switch to Full mid-session does not flip it, list edits still land live.
        Assert.Null(app.App.RequestConnect(profile));
        await WaitUntilAsync(() => app.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        Assert.Equal(RouteMode.Apps, app.App.Engine.RouteMode);
        Assert.Null(app.App.Routing.SetRouteMode(RouteMode.Full));
        Assert.Equal(["org.example.browser"], app.App.SessionAllowedApps());
        Assert.Null(app.App.Routing.SetAllowedApps(["org.example.browser", "org.example.chat"]));
        Assert.Equal(["org.example.browser", "org.example.chat"], app.App.SessionAllowedApps());
        await app.App.Engine.DisconnectAsync();
        Assert.Empty(app.App.SessionAllowedApps()); // idle again: the stored Full answers

        // A Full session: a stored switch to App split mid-session does not turn the allowlist on.
        Assert.Null(app.App.RequestConnect(profile));
        await WaitUntilAsync(() => app.App.Engine.State == TunnelState.Connected, cts.Token, 15_000);
        Assert.Equal(RouteMode.Full, app.App.Engine.RouteMode);
        Assert.Null(app.App.Routing.SetRouteMode(RouteMode.Apps));
        Assert.Empty(app.App.SessionAllowedApps());
        await app.App.Engine.DisconnectAsync();
    }

    [Fact]
    public void Session_Allowlist_Pure_Decision_Reads_The_Stored_Mode_Only_While_Idle()
    {
        IReadOnlyList<string> list = ["firefox"];
        var storedReads = 0;
        RouteMode Stored(RouteMode m) { storedReads++; return m; }

        Assert.Equal(list, DesktopApp.SessionAllowedApps(RouteMode.Apps, () => Stored(RouteMode.Full), list));
        Assert.Empty(DesktopApp.SessionAllowedApps(RouteMode.Full, () => Stored(RouteMode.Apps), list));
        Assert.Empty(DesktopApp.SessionAllowedApps(RouteMode.Mesh, () => Stored(RouteMode.Apps), list)); // apps + empty list ran mesh-only
        Assert.Empty(DesktopApp.SessionAllowedApps(RouteMode.Domains, () => Stored(RouteMode.Apps), list));
        Assert.Equal(0, storedReads); // a live session never consults the store
        Assert.Equal(list, DesktopApp.SessionAllowedApps(null, () => Stored(RouteMode.Apps), list));
        Assert.Empty(DesktopApp.SessionAllowedApps(null, () => Stored(RouteMode.Full), list));
        Assert.Equal(2, storedReads);
    }

    [Theory]
    [InlineData(RouteMode.Full)]
    [InlineData(RouteMode.Domains)]
    public void Supported_Modes_Pass_Through_Unchanged(RouteMode mode)
    {
        using var app = new AppFixture(new RecordingPlatform());
        Assert.Null(app.App.Routing.SetRouteMode(mode));
        Assert.Equal((mode, false), app.App.ConnectRouteMode());
    }

    [Fact]
    public void Mesh_Mode_Is_Mesh_Only()
    {
        using var app = new AppFixture(new RecordingPlatform());
        Assert.Null(app.App.Routing.SetRouteMode(RouteMode.Mesh));
        Assert.Equal((RouteMode.Mesh, true), app.App.ConnectRouteMode());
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

    private static string? Connect(Engine engine, MeshServerFixture fx, RouteMode mode, ClientDnsMode dns)
    {
        var (cfg, _) = fx.Mint();
        return engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.PskHex), cfg.NodeKeyHex, cfg.Network, null,
            DnsMode: dns, DohProvider: "cloudflare", RouteMode: mode));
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
