using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Client.Web.Api;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan exit-node-role honesty (#181), the /api/state projection: <c>exitNode</c> reports the PROCESS role (the
/// --exit-node launch flag) so an idle exit process is visible, and <c>exitNat { ok, reason? }</c> records the LAST session's
/// platform NAT outcome — success, or a throwing <c>SetupExitNodeNat()</c> degraded into a reason while the session keeps its
/// role and its gateway advertisement. Null (omitted by the WhenWritingNull wire convention) while no session has run or the
/// last one was full tunnel; cleared when the next session starts. These run the real DesktopApp/Engine over the mesh fixture
/// with a fake platform (the DesktopAlwaysSealedTests pattern) — GetState() serialized with the API's own options IS the
/// GET /api/state body (TunnelApi renders the identical projection).</summary>
[Collection("engine-session")] // real Engines against a live CoordinationServer — serialized with the other engine classes
public sealed class ExitRoleStateTests
{
    [Fact]
    public void State_Reports_The_Process_Role_Also_While_Idle()
    {
        var (app, dir) = CreateApp(out _);
        try
        {
            var off = Serialize(app);
            Assert.False(off.GetProperty("exitNode").GetBoolean()); // unchanged default: no role, no session
            Assert.False(off.TryGetProperty("exitNat", out _)); // nothing has run

            app.ExitNode = true; // what ClientHost stamps at start-up from --exit-node / IDNET_EXIT_NODE
            var on = Serialize(app);
            Assert.True(on.GetProperty("exitNode").GetBoolean()); // AC 1: idle exit process — true before any session bakes it
            Assert.False(on.TryGetProperty("exitNat", out _)); // still no session, no NAT story
        }
        finally { DisposeApp(app, dir); }
    }

    [Fact]
    public async Task Exit_Role_Session_Records_Nat_Success_Keeps_The_Role_Across_Disconnect_And_Advertises_The_Gateway()
    {
        await using var fx = MeshServerFixture.Create();
        var (app, dir) = CreateApp(out var platform, fx, "exit-role-ok");
        try
        {
            app.ExitNode = true;
            Assert.Null(app.RequestConnect());
            await WaitConnected(app);

            var st = await WaitStateAsync(app, s => s.TryGetProperty("exitNat", out var n) && n.GetProperty("ok").GetBoolean());
            Assert.True(st.GetProperty("exitNode").GetBoolean());
            Assert.False(st.GetProperty("exitNat").TryGetProperty("reason", out _)); // success carries no reason (null omitted)
            Assert.Equal(1, platform.NatSetups); // the NAT seam fired for the exit session

            // The mesh was told: the server directory row for THIS node carries the gateway advertisement (AC 6's wire, settled
            // fully in the integration test — here it is the "keeps advertising" half of the AC-2 contract).
            var row = Assert.Single(fx.Server.GetDevices().Where(d => d.Online && d.NodeIdHex == app.Engine.NodeIdHex));
            Assert.True(row.Gateway, "the exit-role registration must advertise the gateway role");

            await app.Engine.DisconnectAsync();
            var idle = Serialize(app);
            Assert.True(idle.GetProperty("exitNode").GetBoolean()); // AC 1: keeps reporting across disconnect
            Assert.True(idle.GetProperty("exitNat").GetProperty("ok").GetBoolean()); // last session's outcome survives the session
        }
        finally { DisposeApp(app, dir); }
    }

    [Fact]
    public async Task A_Throwing_SetupExitNodeNat_Is_Recorded_As_A_Reason_While_The_Session_Keeps_Its_Role()
    {
        await using var fx = MeshServerFixture.Create();
        var (app, dir) = CreateApp(out var platform, fx, "exit-role-degraded",
            natThrows: "iptables v1.8.9: can't initialize iptables table 'nat': Permission denied (you must be root)");
        try
        {
            app.ExitNode = true;
            Assert.Null(app.RequestConnect());
            await WaitConnected(app); // AC 2: the session stays connected — a degraded NAT is not a connect failure

            var st = await WaitStateAsync(app, s => s.TryGetProperty("exitNat", out var n) && !n.GetProperty("ok").GetBoolean());
            Assert.Contains("Permission denied", st.GetProperty("exitNat").GetProperty("reason").GetString());
            Assert.Equal("connected", st.GetProperty("state").GetString());
            Assert.True(st.GetProperty("exitNode").GetBoolean());
            Assert.Equal(1, platform.NatSetups);

            var row = Assert.Single(fx.Server.GetDevices().Where(d => d.Online && d.NodeIdHex == app.Engine.NodeIdHex));
            Assert.True(row.Gateway, "a NAT-degraded exit keeps advertising the gateway (accepted by decision; banner/doctor name the truth)");
        }
        finally { DisposeApp(app, dir); }
    }

    [Fact]
    public async Task The_Next_Full_Tunnel_Session_Clears_The_Last_ExitNat()
    {
        await using var fx = MeshServerFixture.Create();
        var (app, dir) = CreateApp(out var platform, fx, "exit-role-flip");
        try
        {
            app.ExitNode = true;
            Assert.Null(app.RequestConnect());
            await WaitConnected(app);
            await WaitStateAsync(app, s => s.TryGetProperty("exitNat", out _));
            await app.Engine.DisconnectAsync();
            Assert.True(Serialize(app).TryGetProperty("exitNat", out _)); // survives the disconnect…

            app.ExitNode = false; // role flip = new launch line; here: the next connect bakes the other role
            Assert.Null(app.RequestConnect());
            await WaitConnected(app);
            var st = Serialize(app);
            Assert.False(st.GetProperty("exitNode").GetBoolean());
            Assert.False(st.TryGetProperty("exitNat", out _)); // …and clears when the next session starts (full tunnel has none)
            Assert.Equal(1, platform.NatSetups); // the full-tunnel session ran no NAT setup
        }
        finally { DisposeApp(app, dir); }
    }

    // ---- harness -------------------------------------------------------------------------------

    private static JsonElement Serialize(DesktopApp app) => JsonSerializer.SerializeToElement(app.GetState(), ApiJson.Options);

    private static async Task WaitConnected(DesktopApp app)
        => await ControlClient.WaitUntilAsync(() => app.Engine.State == TunnelState.Connected, CancellationToken.None, 20_000);

    private static async Task<JsonElement> WaitStateAsync(DesktopApp app, Func<JsonElement, bool> condition)
    {
        await ControlClient.WaitUntilAsync(() => condition(Serialize(app)), CancellationToken.None, 10_000);
        return Serialize(app);
    }

    private static void DisposeApp(DesktopApp app, string dir)
    {
        try { app.Engine.Shutdown(); } catch { }
        app.Dispose();
        try { Directory.Delete(dir, true); } catch { /* temp cleanup */ }
    }

    /// <summary>Real DesktopApp over a profile minted from the fixture (the DesktopAlwaysSealedTests template); <paramref name="fx"/>
    /// omitted means "no server to dial" — fine for the idle-role test. Engine state paths stay inside the temp dir.</summary>
    private static (DesktopApp App, string Dir) CreateApp(out ExitRolePlatform platform, MeshServerFixture? fx = null, string name = "exit-role", string? natThrows = null)
    {
        var dir = Directory.CreateTempSubdirectory("idnet-exit-role-").FullName;
        var profilesPath = Path.Combine(dir, "profiles.json");
        if (fx is not null)
        {
            var (cfg, _) = fx.Mint(name: name);
            fx.Clients.SetApprovedGateway(cfg.ClientId!, true); // plan #213: this is the gateway-ROLE test — carry the record approval (the gate itself is GatewayApprovalDirectoryTests' subject)
            File.WriteAllText(profilesPath,
                $$"""{"Profiles":[{"Id":"p1","Name":"{{name}}","Host":"127.0.0.1","TcpPort":{{fx.Server.TcpPort}},"UdpPort":{{fx.Server.UdpPort}},"ServerPubHex":"{{cfg.ServerPubHex}}","NodeKeyHex":"{{cfg.NodeKeyHex}}","ClientId":"{{cfg.ClientId}}","Network":"{{cfg.Network}}","DeviceName":""}],"Active":"p1"}""");
        }
        else
        {
            File.WriteAllText(profilesPath, """{"Profiles":[],"Active":null}""");
        }

        platform = new ExitRolePlatform { NatThrows = natThrows };
        var app = new DesktopApp(profilesPath, Path.Combine(dir, "stats.json"),
            Path.Combine(dir, "rules.json"), Path.Combine(dir, "port-forwards.json"), Path.Combine(dir, "routing.json"), platform, Path.Combine(dir, "update-settings.json"));
        app.Engine.CapturedDomainsPath = Path.Combine(dir, "captured-domains.json");
        app.Engine.DohProviderRoutesStatePath = Path.Combine(dir, "doh-routes.json");
        app.Engine.LocalExitStatePath = Path.Combine(dir, "local-exit.json");
        app.Engine.ProviderHostResolver = _ => [];
        app.Engine.DnsBindPort = FreeLoopbackPort();
        return (app, dir);
    }

    private static int FreeLoopbackPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    /// <summary>Recording platform (the supervisor-fixture shape) with the two seams #181 needs: a call counter for the NAT
    /// setup and an optional throw (the FullTunnelEngineTests SetupFullTunnelThrows precedent) to exercise the degradation.</summary>
    private sealed class ExitRolePlatform : IClientPlatform
    {
        public string? NatThrows { get; init; }
        public int NatSetups;

        public string Name => "exit-role-fake";
        public ITun CreateTun() => LoopbackTun.CreatePair().A;
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => null; // the role is supported here — the gate (Engine.ConnectCore) must let it through
        public void SetupExitNodeNat()
        {
            NatSetups++;
            if (NatThrows is { } err)
            {
                throw new InvalidOperationException(err);
            }
        }
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) { }
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) { }
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) { }
        public void AddTunnelRoute(IPAddress d) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
