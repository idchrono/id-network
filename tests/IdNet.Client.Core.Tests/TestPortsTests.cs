using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #545: test client/engine construction requests an OS-assigned ephemeral resolver port (0) by default,
/// while production constructors keep Engine.LocalDnsPort (15353). A live session's actual bound port is read from
/// the live engine (LocalResolverPort / DnsStatus.Port / the platform's recorded redirect port) — never a fixed port.</summary>
[Collection("engine-session")] // runs a real Engine/DesktopApp but shares no process-wide static (spec #617 inventory) — the engine-only lane
public sealed class TestPortsTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Production_Constructors_Still_Request_LocalDnsPort_15353()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-prodports-").FullName;
        var app = TestClientApp.CreateProduction(Path.Combine(dir, "profiles.json"), new RecordingPlatform());
        try
        {
            Assert.Equal(15353, Engine.LocalDnsPort);
            Assert.Equal(Engine.LocalDnsPort, TestClientApp.CreateProductionEngine(new RecordingPlatform()).ResolverBindPort);
            Assert.Equal(Engine.LocalDnsPort, app.Engine.ResolverBindPort);
        }
        finally
        {
            app.Engine.Shutdown();
            app.Dispose();
            try { Directory.Delete(dir, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Two_Live_Sessions_Requesting_Port_Zero_Connect_Concurrently_With_Distinct_Ports()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var dirA = Directory.CreateTempSubdirectory("idnet-ports-a-").FullName;
        var dirB = Directory.CreateTempSubdirectory("idnet-ports-b-").FullName;
        var platformA = new RecordingPlatform();
        var platformB = new RecordingPlatform();
        var appA = CreateConnectedApp(fx, dirA, platformA, "ports-a");
        var appB = CreateConnectedApp(fx, dirB, platformB, "ports-b");
        try
        {
            Assert.Null(appA.RequestConnect());
            Assert.Null(appB.RequestConnect()); // both dial at once — live concurrently

            await ControlClient.WaitUntilAsync(() =>
            {
                var a = appA.Engine.State == TunnelState.Connected;
                var b = appB.Engine.State == TunnelState.Connected;
                return a && b;
            }, cts.Token, 20_000);

            var portA = appA.Engine.LocalResolverPort;
            var portB = appB.Engine.LocalResolverPort;
            Assert.NotNull(portA);
            Assert.NotNull(portB);
            Assert.NotEqual(0, portA.Value);
            Assert.NotEqual(0, portB.Value);
            Assert.NotEqual(portA.Value, portB.Value);
        }
        finally
        {
            await DisposeAppAsync(appA);
            await DisposeAppAsync(appB);
            try { Directory.Delete(dirA, true); } catch { /* temp cleanup */ }
            try { Directory.Delete(dirB, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Live_Session_Resolves_Its_Actual_Port_Consistently_And_Answers_Dns_On_It()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var dir = Directory.CreateTempSubdirectory("idnet-ports-live-").FullName;
        var platform = new RecordingPlatform();
        var app = CreateConnectedApp(fx, dir, platform, "port-check", deviceName: "port-check");
        try
        {
            Assert.Null(app.RequestConnect());
            await ControlClient.WaitUntilAsync(() => app.Engine.State == TunnelState.Connected && app.Engine.DnsStatus is { RedirectInstalled: true }, cts.Token, 20_000);

            var port = app.Engine.LocalResolverPort;
            Assert.NotNull(port);
            Assert.NotEqual(0, port.Value);
            Assert.Equal(port.Value, app.Engine.DnsStatus!.Port);
            Assert.Equal(port.Value, Assert.Single(platform.RedirectPorts));

            var (rcode, answers) = await QueryAsync(port.Value, $"port-check.{NetworkInfo.DefaultNetworkId}.idnet");
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Contains(answers, a => a.A is not null); // the live resolver answered on that actual port
            await app.Engine.DisconnectAsync();
        }
        finally
        {
            await DisposeAppAsync(app);
            try { Directory.Delete(dir, true); } catch { /* temp cleanup */ }
        }
    }

    private static DesktopApp CreateConnectedApp(MeshServerFixture fx, string dir, RecordingPlatform platform, string mintName, string? deviceName = null)
    {
        var (cfg, _) = fx.Mint(name: mintName);
        var profile = ProfileStore.FromClientConfig(cfg with { TcpPort = fx.Server.TcpPort, UdpPort = fx.Server.UdpPort });
        if (deviceName is not null)
        {
            profile = profile with { DeviceName = deviceName };
        }

        ProfileStore.Save([profile], profile.Id, Path.Combine(dir, "profiles.json"));
        var app = TestClientApp.Create(Path.Combine(dir, "profiles.json"), Path.Combine(dir, "stats.json"),
            Path.Combine(dir, "routing.json"), platform,
            Path.Combine(dir, "update-settings.json"), Path.Combine(dir, "connection-state.json"),
            desiredReconnectBackoff: _ => TimeSpan.FromHours(1));
        app.Engine.DohProviderRoutesStatePath = Path.Combine(dir, "doh-routes.json");
        app.Engine.LocalExitStatePath = Path.Combine(dir, "local-exit.json");
        return app;
    }

    private static async Task DisposeAppAsync(DesktopApp app)
    {
        try { await app.Engine.DisconnectAsync(); } catch { /* best effort */ }
        app.Engine.Shutdown();
        app.Dispose();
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

    /// <summary>Minimal loopback platform: records the actual port passed to SetupDnsRedirect and offers one plain
    /// system DNS server so the session's fixed forwarding chain survives expansion and builds the resolver.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<int> _redirectPorts = [];

        public IReadOnlyList<int> RedirectPorts { get { lock (_gate) { return [.. _redirectPorts]; } } }

        public string Name => "test-ports-recording";
        public ITun CreateTun() => LoopbackTun.CreatePair().A;
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => "not needed in this test";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) { lock (_gate) { _redirectPorts.Add(localPort); } }
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => "not needed in this test";
        public void SetupLocalExitBase(TunnelRouting r) => throw new NotSupportedException();
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) { }
        public void AddTunnelRoute(IPAddress d) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void AddTunnelPrefixRoute(string cidr) { }
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
        public IReadOnlyList<SystemDnsServer> DetectSystemDns() => [new SystemDnsServer("192.0.2.1", "test")];
    }
}
