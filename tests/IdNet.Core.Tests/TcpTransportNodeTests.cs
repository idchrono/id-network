using System.Net;
using System.Threading.Channels;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan tcp-data-transport, task 03 — the NODE side of TCP data-links: full <see cref="MeshNode"/>s over loopback
/// TUNs against an in-process server. Covers tcp↔tcp and tcp↔udp traffic (no UDP datagram from a tcp node),
/// the silent fallback to UDP against a server without data-links, link re-establishment after a
/// server restart / control reconnect, and full-tunnel exit through a tcp gateway. Server-only checks live in
/// <see cref="TcpTransportTests"/>.</summary>
public class TcpTransportNodeTests
{

    private static MeshNode.Options Tcp(MeshNode.Options o) => o with { Transport = DataTransport.Tcp };

    /// <summary>A minimal IPv4 header (enough for MeshNode to read the destination) carrying a payload.</summary>
    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    /// <summary>The far end of a node's loopback TUN: inject packets into the node, collect what it writes out.</summary>
    private sealed class Wire
    {
        private readonly Channel<string> _arrived = Channel.CreateUnbounded<string>();

        public LoopbackTun NodeSide { get; }
        public LoopbackTun Observer { get; }

        public Wire(CancellationToken ct)
        {
            (NodeSide, Observer) = LoopbackTun.CreatePair();
            _ = Observer.RunAsync((pkt, len, _) => { _arrived.Writer.TryWrite(System.Text.Encoding.UTF8.GetString(pkt, 20, len - 20)); return ValueTask.CompletedTask; }, ct);
        }

        /// <summary>The node on this wire — injected packets carry its overlay IP as their source, like a real app's.</summary>
        public MeshNode? Node { get; set; }

        public void Inject(IPAddress dst, string payload) => Observer.Write(FakeIpv4(dst, payload, Node?.OverlayIp));

        /// <summary>True once <paramref name="marker"/> surfaced on this TUN within <paramref name="timeout"/>.</summary>
        public async Task<bool> SawAsync(string marker, TimeSpan timeout)
        {
            using var t = new CancellationTokenSource(timeout);
            try
            {
                while (true)
                {
                    if (await _arrived.Reader.ReadAsync(t.Token) == marker)
                    {
                        return true;
                    }
                }
            }
            catch (OperationCanceledException) { return false; }
        }

        /// <summary>True once ANY marker carrying <paramref name="baseMarker"/>'s attempt prefix
        /// (<c>baseMarker-*</c>) surfaced on this TUN within <paramref name="timeout"/>. Issue #672: a marker
        /// surfacing IS the claim, so ANY attempt counts — under storm a marker's delivery can outlast the 500 ms
        /// window and surface during a later attempt's read, where an exact-index check discarded it as "not mine"
        /// (the #628 shape, hardened the same way in MeshSourceSpoofingTests' DeliverAsync).</summary>
        public async Task<bool> SawAnyAsync(string baseMarker, TimeSpan timeout)
        {
            var prefix = baseMarker + "-";
            using var t = new CancellationTokenSource(timeout);
            try
            {
                while (true)
                {
                    if ((await _arrived.Reader.ReadAsync(t.Token)).StartsWith(prefix, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            catch (OperationCanceledException) { return false; }
        }
    }

    /// <summary>Sends <paramref name="marker"/> from one node to another's overlay IP, repeating (bounded) until it
    /// arrives — the first packet may be queued behind a handshake or hit a link that is still coming up. Issue
    /// #672: ANY attempt's marker counts (surfacing IS the claim), so a storm-stalled delivery that surfaces during
    /// a later attempt's window is not discarded as "not the current index".</summary>
    private static async Task DeliverAsync(Wire from, MeshNode to, Wire toWire, string marker, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        for (int i = 0; DateTime.UtcNow < deadline; i++)
        {
            from.Inject(to.OverlayIp!, $"{marker}-{i}");
            if (await toWire.SawAnyAsync(marker, TimeSpan.FromMilliseconds(500)))
            {
                return;
            }
        }

        Assert.Fail($"'{marker}' never reached {to.NodeIdHex}");
    }

    private static string? TransportOf(MeshServerFixture fx, MeshNode n) =>
        fx.Server.SnapshotMembers().FirstOrDefault(x => x.NodeIdHex == n.NodeIdHex)?.Transport;

    private static string? ObservedUdpOf(MeshServerFixture fx, MeshNode n) =>
        fx.Server.SnapshotMembers().FirstOrDefault(x => x.NodeIdHex == n.NodeIdHex)?.ObservedUdp;

    /// <summary>Starts A then B with the given option tweaks, waits until B sees A in its directory, then sends A→B
    /// (A initiates the handshake) and B→A — or the reverse order when <paramref name="bInitiates"/>.</summary>
    private static async Task RunPairAsync(MeshServerFixture fx, Func<MeshNode.Options, MeshNode.Options> withA, Func<MeshNode.Options, MeshNode.Options> withB,
        bool bInitiates, CancellationToken ct, Action<MeshNode, MeshNode>? verify = null)
    {
        var wa = new Wire(ct);
        var wb = new Wire(ct);
        await using var a = fx.Node(wa.NodeSide, with: withA);
        wa.Node = a;
        await using var b = fx.Node(wb.NodeSide, with: withB);
        wb.Node = b;
        await a.StartAsync(ct);
        await b.StartAsync(ct);
        // The directory propagation across both nodes can exceed the helper's 5 s default under full-suite parallel load — let it use a generous slice of each test's own ct instead.
        await ControlClient.WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == b.NodeIdHex) && b.GetPeers().Any(p => p.NodeIdHex == a.NodeIdHex), ct, 25_000);

        if (bInitiates)
        {
            await DeliverAsync(wb, a, wa, "b-to-a");
            await DeliverAsync(wa, b, wb, "a-to-b");
        }
        else
        {
            await DeliverAsync(wa, b, wb, "a-to-b");
            await DeliverAsync(wb, a, wa, "b-to-a");
        }

        verify?.Invoke(a, b);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Tcp_To_Tcp_Traffic_Flows_And_Neither_Node_Sends_A_Udp_Datagram()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        await RunPairAsync(fx, Tcp, Tcp, bInitiates: false, cts.Token, verify: (a, b) =>
        {
            Assert.Equal(DataTransport.Tcp, a.ActiveTransport);
            Assert.Equal(DataTransport.Tcp, b.ActiveTransport);
            Assert.True(a.DataLinkUp && b.DataLinkUp);
            Assert.Equal("tcp", TransportOf(fx, a));
            Assert.Equal("tcp", TransportOf(fx, b));
            Assert.Equal(0, a.UdpFramesSent);   // no UDP datagram at all...
            Assert.Equal(0, b.UdpFramesSent);
            Assert.Null(ObservedUdpOf(fx, a));  // ...and not even a WhoAmI: the server never saw a UDP packet from them
            Assert.Null(ObservedUdpOf(fx, b));
            Assert.True(a.LinkFramesSent > 0 && b.LinkFramesSent > 0);
        });
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(false)] // the tcp node initiates
    [InlineData(true)]  // the udp node initiates
    public async Task Tcp_And_Udp_Nodes_Interoperate_In_Both_Directions(bool udpInitiates)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        await RunPairAsync(fx, Tcp, o => o, bInitiates: udpInitiates, cts.Token, verify: (a, b) =>
        {
            Assert.Equal(DataTransport.Tcp, a.ActiveTransport);
            Assert.Equal(DataTransport.Udp, b.ActiveTransport);
            Assert.Equal("tcp", TransportOf(fx, a));
            Assert.Equal("udp", TransportOf(fx, b));
            Assert.Equal(0, a.UdpFramesSent);
            Assert.True(b.UdpFramesSent > 0);
        });
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(true)]   // tcp <-> tcp
    [InlineData(false)]  // tcp <-> udp: the server re-seals each frame under the other member's session across transports
    public async Task Session_Sealed_Datagrams_Work_Over_The_Data_Link(bool bTcp)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for the widened directory-propagation wait under full-suite load (condition waits return early — assertions unchanged)
        await using var fx = MeshServerFixture.Create();

        await RunPairAsync(fx,
            o => o with { Transport = DataTransport.Tcp },
            o => o with { Transport = bTcp ? DataTransport.Tcp : DataTransport.Udp },
            bInitiates: false, cts.Token, verify: (a, b) =>
            {
                Assert.Equal("tcp", TransportOf(fx, a)); // the sealed hello was accepted
                Assert.Equal(0, a.UdpFramesSent);
            });
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Data_Link_Is_Reestablished_After_A_Server_Restart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(100)); // #698: the waits below sum to a 90 s worst case (readiness 25 s + first marker 10 s + re-registration 35 s + two post-restart markers 10 s each) — the cts must outlast their sum on a loaded run, inside the 120 s TestTimeouts ceiling
        var networks = new NetworkStore(null);
        var serverKey = KeyPair.Generate(); // the server static key whose public half the store stamps into configs (production: server-key.json)
        var clients = new ClientStore(null, serverKey.Public);
        var fx1 = MeshServerFixture.Create(networks, clients, serverKey);
        int tcpPort = fx1.Server.TcpPort, udpPort = fx1.Server.UdpPort;

        var wa = new Wire(cts.Token);
        var wb = new Wire(cts.Token);
        await using var a = fx1.Node(wa.NodeSide, with: Tcp); // nodes dial fixed ports, so they survive the restart
        wa.Node = a;
        await using var b = fx1.Node(wb.NodeSide, with: Tcp);
        wb.Node = b;
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        // #698: readiness handshake before the marker phase — the same shape #672 gave the reconnect test: the
        // first before-restart marker races cold data-link establishment and directory propagation, and a loaded
        // run's stall class (16-26 s) can hold that chain past the marker wait's budget. Wait until both links
        // are up and both directories know each other, so the marker wait measures delivery only; the budget
        // only bounds how long a real defect takes to surface.
        await ControlClient.WaitUntilAsync(() => a.DataLinkUp && b.DataLinkUp && a.GetPeers().Any(p => p.NodeIdHex == b.NodeIdHex) && b.GetPeers().Any(p => p.NodeIdHex == a.NodeIdHex), cts.Token, 25_000);
        await DeliverAsync(wa, b, wb, "before-restart");

        await fx1.DisposeAsync(); // control AND data-links drop
        await using var fx2 = MeshServerFixture.Create(networks, clients, serverKey, tcpPort: tcpPort, udpPort: udpPort);

        // Re-registration hands out new tokens; both nodes must re-open their links with them, with no user action.
        // Issue #628: 35 s (37 s ceiling, inside the 100 s cts) — the chain below (control re-dial ladder → fresh
        // token → data-link open, which itself carries the product's 10 s timeout) rides the runner's thread pool
        // end to end, and a full-suite run's contention can stretch it past the old 20 s (22 s) ceiling once; the
        // budget only bounds how long a real defect takes to surface.
        await ControlClient.WaitUntilAsync(() => TransportOf(fx2, a) == "tcp" && TransportOf(fx2, b) == "tcp" && a.DataLinkUp && b.DataLinkUp, cts.Token, 35_000);
        await DeliverAsync(wa, b, wb, "after-restart-a-to-b");
        await DeliverAsync(wb, a, wa, "after-restart-b-to-a");
        Assert.Equal(0, a.UdpFramesSent);
        Assert.Equal(0, b.UdpFramesSent);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Control_Reconnect_Reopens_The_Data_Link_And_Traffic_Resumes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90)); // #672: the waits below sum to a 70 s worst case (readiness 25 s + reconnect 15 s + three DeliverAsync 10 s each) — the cts must outlast their sum on a loaded run, inside the 120 s TestTimeouts ceiling
        await using var fx = MeshServerFixture.Create();
        var ups = 0;
        var wa = new Wire(cts.Token);
        var wb = new Wire(cts.Token);
        await using var a = fx.Node(wa.NodeSide, with: o => o with { Transport = DataTransport.Tcp, Diag = m => { if (m.Contains("tcp data-link up")) { Interlocked.Increment(ref ups); } } });
        wa.Node = a;
        await using var b = fx.Node(wb.NodeSide, with: Tcp);
        wb.Node = b;
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        // #672: readiness handshake before the marker phase — the first marker races the cold data-link
        // establishment and the directory propagation, and a loaded run's stall class (16-26 s) can hold that chain
        // past the marker wait's budget (the observed flake: 'before-reconnect' never reached). Wait until both
        // links are up and both directories know each other, so the marker wait measures delivery only; the budget
        // only bounds how long a real defect takes to surface.
        await ControlClient.WaitUntilAsync(() => a.DataLinkUp && b.DataLinkUp && a.GetPeers().Any(p => p.NodeIdHex == b.NodeIdHex) && b.GetPeers().Any(p => p.NodeIdHex == a.NodeIdHex), cts.Token, 25_000);
        await DeliverAsync(wa, b, wb, "before-reconnect");
        Assert.Equal(1, Volatile.Read(ref ups));

        a.ForceReconnect(); // control drop -> re-register -> new token -> the link is torn down and re-opened
        await ControlClient.WaitUntilAsync(() => Volatile.Read(ref ups) >= 2 && a.DataLinkUp && TransportOf(fx, a) == "tcp", cts.Token, 15_000);
        // A's control drop made the server broadcast PeerLeft, so B forgot A's session (exactly as on UDP): B initiates the
        // fresh handshake — over the RE-OPENED link on A's side — and then A's traffic flows again too.
        await DeliverAsync(wb, a, wa, "after-reconnect-b-to-a");
        await DeliverAsync(wa, b, wb, "after-reconnect-a-to-b");
        Assert.Equal(0, a.UdpFramesSent);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Full_Tunnel_Exit_Through_A_Tcp_Gateway_With_A_Tcp_Client()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var wg = new Wire(cts.Token);
        await using var gateway = fx.Node(wg.NodeSide, with: o => o with { AdvertiseGateway = true, Transport = DataTransport.Tcp });
        wg.Node = gateway;
        await gateway.StartAsync(cts.Token);

        var wc = new Wire(cts.Token);
        await using var client = fx.Node(wc.NodeSide, with: o => o with { FullTunnel = true, Transport = DataTransport.Tcp });
        wc.Node = client;
        await client.StartAsync(cts.Token);
        Assert.True(client.HasGateway);

        // An internet destination: encrypted toward the gateway over the client's link, relayed onto the gateway's link,
        // surfacing on the gateway's TUN for NAT egress.
        var seen = false;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        for (int i = 0; !seen && DateTime.UtcNow < deadline; i++)
        {
            wc.Inject(IPAddress.Parse("8.8.8.8"), $"egress-{i}");
            seen = await wg.SawAsync($"egress-{i}", TimeSpan.FromMilliseconds(500));
        }

        Assert.True(seen);
        Assert.Equal(0, client.UdpFramesSent);
        Assert.Equal(0, gateway.UdpFramesSent);
        Assert.Equal("tcp", TransportOf(fx, gateway));
        Assert.Equal("tcp", TransportOf(fx, client));
    }
}
