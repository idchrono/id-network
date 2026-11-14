using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan exit-node-role honesty (#181, AC 7): the session relay starts BEFORE the exit/full-tunnel branching
/// ("every session carries forwards", Engine) — pinned as an engine integration: an EXIT-ROLE session with a configured
/// port-forward creates its session relay and applies the store's rules on the just-configured overlay IP. If someone ever
/// moves the relay behind the !ExitNode branch, this test goes red.
/// What this host cannot prove (no root, ip_nonlocal_bind=0): binding the 100.64/10 overlay address is refused here, so the
/// relay logs its rule as inactive — the SAME apply evidence either way ("listening on" vs "inactive — …"), which is what this
/// test asserts. The bytes-actually-relay data path stays pinned by PortForwardTests (loopback family) and is listed as the
/// run's deployment-time manual check for a real exit host.</summary>
[Collection("engine-session")] // real Engine + process-wide AppLog windowing — serialized with the other engine classes
public sealed class ExitNodePortForwardTests
{
    [Fact]
    public async Task An_Exit_Role_Session_Still_Applies_Its_Port_Forwards()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();
        var dir = Directory.CreateTempSubdirectory("idnet-exit-fwd-").FullName;

        var store = new PortForwardStore(Path.Combine(dir, "port-forwards.json"));
        var rule = store.Add(FreeTcpPort(), "192.168.1.50", FreeTcpPort()); // a LAN-shaped target (the store refuses loopback); nothing is ever dialed — only the APPLY is under test
        Assert.NotNull(rule);

        var engine = new Engine(new NoOpPlatform())
        {
            CapturedDomainsPath = Path.Combine(dir, "captured-domains.json"),
            DohProviderRoutesStatePath = Path.Combine(dir, "doh-routes.json"),
            LocalExitStatePath = Path.Combine(dir, "local-exit.json"),
            DnsBindPort = FreeUdpPort(),
            ProviderHostResolver = _ => [],
            Forwards = store,
        };
        try
        {
            var (cfg, _) = fx.Mint();
            Assert.Null(engine.Connect(new ConnectParams("exit-fwd", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort,
                Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, null, ExitNode: true)));
            await ControlClient.WaitUntilAsync(() => engine.State == TunnelState.Connected, cts.Token, 20_000);

            // The session-owned relay met the store: the rule's line was written (bind succeeded → "listening on",
            // bind refused on this host → "inactive — …"); EITHER is the forwarding the exit role did not skip.
            await ControlClient.WaitUntilAsync(
                () => AppLog.Entries().Any(e => e.Message.Contains($"port-forward: rule {rule.Id}", StringComparison.Ordinal)),
                cts.Token, 10_000);
        }
        finally
        {
            await engine.DisconnectAsync();
            engine.Shutdown();
            store.Dispose();
            try { Directory.Delete(dir, true); } catch { /* temp cleanup */ }
        }
    }

    private static int FreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static int FreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    /// <summary>Loopback-TUN engine platform (the DesktopAlwaysSealedTests shape), role supported, NAT a no-op.</summary>
    private sealed class NoOpPlatform : IClientPlatform
    {
        public string Name => "exit-fwd-fake";
        public ITun CreateTun() => LoopbackTun.CreatePair().A;
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => null;
        public void SetupExitNodeNat() { }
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
