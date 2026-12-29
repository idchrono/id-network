using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan tcp-badge #186, task 03: the node declares its own data transport at registration, carries the peer's
/// declared one through the directory, and computes <see cref="MeshPeer.DirectEligible"/> — the direct copy is UDP-only,
/// so either side on tcp makes a direct path impossible by design. Full <see cref="MeshNode"/>s on loopback TUNs plus
/// raw declarants against the in-process server: registration declaration and directory echo ship with the server
/// (LanEndpointDirectoryTests), the computation runs on the node's own view.</summary>
public class TransportEligibilityTests
{
    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 15_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Declared_Tcp_Peer_Is_Not_Direct_Eligible_And_Old_Peers_Are()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        await using var observer = fx.Node(LoopbackTun.CreatePair().A); // udp (default) on its own side
        await observer.StartAsync(cts.Token);

        var (cfgT, kpT) = fx.Mint();
        var nodeIdT = Identity.Display(kpT.Id);
        var (connT, regT, _) = await ControlClient.RawRegisterAsync(fx.Server, kpT, Convert.FromHexString(cfgT.ServerPubHex), cfgT.Network, "tcp-member", cts.Token, transport: "tcp");
        Assert.NotNull(regT);

        var (cfgU, kpU) = fx.Mint();
        var nodeIdU = Identity.Display(kpU.Id);
        var (connU, regU, _) = await ControlClient.RawRegisterAsync(fx.Server, kpU, Convert.FromHexString(cfgU.ServerPubHex), cfgU.Network, "old-member", cts.Token); // pre-#186 shape: no transport key = udp
        Assert.NotNull(regU);

        try
        {
            await WaitUntilAsync(() =>
            {
                var peers = observer.GetPeers();
                return peers.Any(p => p.NodeIdHex == nodeIdT) && peers.Any(p => p.NodeIdHex == nodeIdU);
            });

            Assert.False(observer.GetPeers().First(p => p.NodeIdHex == nodeIdT).DirectEligible); // peer-side tcp: a direct path is impossible by design
            Assert.True(observer.GetPeers().First(p => p.NodeIdHex == nodeIdU).DirectEligible);  // absent = udp = eligible — an old member is unaffected
        }
        finally
        {
            connT.Dispose();
            connU.Dispose();
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Own_Tcp_Transport_Clears_Direct_Eligibility()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        await using var tcpNode = fx.Node(LoopbackTun.CreatePair().A, with: o => o with { Transport = DataTransport.Tcp });
        await tcpNode.StartAsync(cts.Token);

        var (cfgU, kpU) = fx.Mint();
        var nodeIdU = Identity.Display(kpU.Id);
        var (connU, regU, _) = await ControlClient.RawRegisterAsync(fx.Server, kpU, Convert.FromHexString(cfgU.ServerPubHex), cfgU.Network, "udp-member", cts.Token);
        Assert.NotNull(regU);

        try
        {
            await WaitUntilAsync(() => tcpNode.GetPeers().Any(p => p.NodeIdHex == nodeIdU));
            Assert.False(tcpNode.GetPeers().First(p => p.NodeIdHex == nodeIdU).DirectEligible); // own side tcp: the direct copy never leaves this node, however the peer registered
        }
        finally
        {
            connU.Dispose();
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Nodes_Declare_Their_Active_Transport_At_Registration()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var (cfgW, kpW) = fx.Mint();
        var (connW, regW, _) = await ControlClient.RawRegisterAsync(fx.Server, kpW, Convert.FromHexString(cfgW.ServerPubHex), cfgW.Network, "watcher", cts.Token);
        Assert.NotNull(regW);

        async Task<string?> NextDeclaredTransportAsync() // the watcher's stream also carries pongs — only PeerJoined declares anything
        {
            while (true)
            {
                cts.Token.ThrowIfCancellationRequested();
                if (await ControlFraming.ReadAsync(connW.GetStream(), cts.Token) is PeerJoined j)
                {
                    return j.Peer.Transport;
                }
            }
        }

        try
        {
            await using var udpNode = fx.Node(LoopbackTun.CreatePair().A);
            await udpNode.StartAsync(cts.Token);
            var udpDeclared = await NextDeclaredTransportAsync();

            await using var tcpNode = fx.Node(LoopbackTun.CreatePair().A, with: o => o with { Transport = DataTransport.Tcp });
            await tcpNode.StartAsync(cts.Token);
            var tcpDeclared = await NextDeclaredTransportAsync();

            Assert.Null(udpDeclared);         // the default transport says nothing: the register keeps its pre-#186 bytes
            Assert.Equal("tcp", tcpDeclared); // the tcp node declares itself — peers grey their LAN badge on this
        }
        finally
        {
            connW.Dispose();
        }
    }
}
