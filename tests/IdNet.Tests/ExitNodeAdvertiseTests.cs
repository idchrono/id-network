using System.Net;
using System.Net.Sockets;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan exit-node-role honesty (#181, AC 6), the mesh half: a client connecting through the ENGINE with the role
/// parameter bakes <c>Register.Gateway=true</c> (<c>AdvertiseGateway: p.ExitNode</c>) and the server broadcasts it — a second
/// member's directory lists this node as an advertised gateway. The raw-node variant (<c>Gateway_Advertisement_Propagates_Through_Server</c>)
/// pins the server mechanism; this one pins the CLIENT path that actually sets the flag from the exit role.</summary>
[Collection("engine-session")] // runs a real Engine against a live CoordinationServer — serialized with the other engine classes
public sealed class ExitNodeAdvertiseTests
{
    [Fact]
    public async Task An_Exit_Role_Engine_Session_Is_Broadcast_As_An_Advertised_Gateway()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var platform = new ExitRolePlatform();
        var engine = new Engine(platform)
        {
            CapturedDomainsPath = Path.Combine(Path.GetTempPath(), $"idnet-exit-adv-{Guid.NewGuid():N}.json"),
            DohProviderRoutesStatePath = Path.Combine(Path.GetTempPath(), $"idnet-exit-adv-doh-{Guid.NewGuid():N}.json"),
            LocalExitStatePath = Path.Combine(Path.GetTempPath(), $"idnet-exit-adv-le-{Guid.NewGuid():N}.json"),
            DnsBindPort = FreeUdpPort(), // the role forces system DNS — no resolver work, but keep off the real client port
            ProviderHostResolver = _ => [],
        };
        try
        {
            var (cfg, _) = fx.Mint();
            fx.Clients.SetApprovedGateway(cfg.ClientId!, true); // plan #213: an advertised exit role needs the record approval — this test is about the BROADCAST carrying it
            Assert.Null(engine.Connect(new ConnectParams("exit-node", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort,
                Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, null, ExitNode: true)));
            await ControlClient.WaitUntilAsync(() => engine.State == TunnelState.Connected, cts.Token, 20_000);
            Assert.Equal(1, platform.NatSetups); // a real exit-role session — this is the registration the role rides

            // A second member joins after the fact: the directory broadcast must carry the flag anyway.
            var (tun, _) = LoopbackTun.CreatePair();
            await using var member = fx.Node(tun);
            await member.StartAsync(cts.Token);
            await ControlClient.WaitUntilAsync(() =>
                member.GetPeers().Any(p => p.NodeIdHex == engine.NodeIdHex && p.Gateway) && member.HasGateway, cts.Token, 8_000);
        }
        finally
        {
            await engine.DisconnectAsync();
            engine.Shutdown();
        }
    }

    private static int FreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    /// <summary>Minimal engine platform (the DesktopAlwaysSealedTests shape): loopback TUN, role supported, NAT counted.</summary>
    private sealed class ExitRolePlatform : IClientPlatform
    {
        public int NatSetups;

        public string Name => "exit-adv-fake";
        public ITun CreateTun() => LoopbackTun.CreatePair().A;
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => null;
        public void SetupExitNodeNat() { NatSetups++; }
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
