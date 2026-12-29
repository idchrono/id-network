using System.Net;
using System.Reflection;
using System.Text;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #300 (route trace), the observation half: <see cref="MeshNode.ArmFlowTap"/> records the engine's real
/// verdict for the route trace's own probe flow — <c>no-route</c> while no exit exists, <c>peer</c> + the exit's node id,
/// <c>refused</c> for a block row, <c>reflected</c> when the local-egress sink takes it — and counts that flow's packets
/// each way and nobody else's. One tap at a time; it disarms on Dispose and on its TTL. Disarmed, the packet path pays one
/// volatile read and allocates nothing.</summary>
public sealed class FlowTapTests
{
    private const ushort ProbePort = 443;
    private static readonly IPAddress Exit = IPAddress.Parse("203.0.113.99");       // no row → the tail (the one gateway)
    private static readonly IPAddress BlockDst = IPAddress.Parse("198.51.100.66");  // ip → block
    private static readonly IPAddress LocalDst = IPAddress.Parse("198.51.100.10");  // ip → local

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Tap_Reports_The_Engines_Verdict_For_Its_Own_Flow_Only()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var policy = new RoutePolicy(
        [
            new RouteRule("ip-local", true, RouteMatchKind.Ip, "198.51.100.10/32", RouteActionKind.Local),
            new RouteRule("ip-block", true, RouteMatchKind.Ip, "198.51.100.66/32", RouteActionKind.Block),
        ], @default: null);
        var (tunC, obsC) = LoopbackTun.CreatePair();
        var delivered = new Collector(); // what the client's engine wrote back into its TUN
        _ = obsC.RunAsync((pkt, len, _) => { delivered.Record(pkt.AsSpan(0, len)); return ValueTask.CompletedTask; }, cts.Token);
        var reflected = new Collector();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            RouteFor = policy.Matches,
            RouteDefault = policy.DefaultAsDecision,
        });
        await client.StartAsync(cts.Token);
        var me = client.OverlayIp!;

        // No exit node yet: the engine has nowhere to send it.
        using (var tap = client.ArmFlowTap(Exit, ProbePort, TimeSpan.FromSeconds(30)))
        {
            tap.BindSourcePort(50000);
            obsC.Write(Packet("no-route", Exit, ProbePort, me, 50000));
            Assert.True(await WaitFor(() => tap.Result is not null), "the engine never saw the probe flow");
            Assert.Equal(new FlowTapResult("no-route", null, 1, 0), tap.Result);
        }

        var egress = new Collector();
        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        _ = obsGw.RunAsync((pkt, len, _) => { egress.Record(pkt.AsSpan(0, len)); return ValueTask.CompletedTask; }, cts.Token);
        await using var gw = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });
        await gw.StartAsync(cts.Token);
        Assert.True(await WaitFor(() => client.GetPeers().Any(p => p.Gateway)), "the client never saw the exit node");
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gw);

        // A gateway-routed flow: the verdict names the exit, the counters see only this flow — not a sibling source
        // port, not another destination port, not an answer to a different local port.
        using (var tap = client.ArmFlowTap(Exit, ProbePort, TimeSpan.FromSeconds(30)))
        {
            Assert.Throws<InvalidOperationException>(() => client.ArmFlowTap(Exit, ProbePort, TimeSpan.FromSeconds(30))); // one tap at a time

            tap.BindSourcePort(50001);
            obsC.Write(Packet("other-src", Exit, ProbePort, me, 50002));
            obsC.Write(Packet("other-dport", Exit, 80, me, 50001));
            obsC.Write(Packet("probe-1", Exit, ProbePort, me, 50001));
            obsC.Write(Packet("probe-2", Exit, ProbePort, me, 50001));
            Assert.True(await WaitFor(() => egress.Has("probe-2") && egress.Has("other-src") && egress.Has("other-dport")), "the flow did not leave through the exit");

            obsGw.Write(Packet("reply-probe", me, 50001, Exit, ProbePort));         // the destination answers the probe…
            obsGw.Write(Packet("reply-sibling", me, 50002, Exit, ProbePort));   // …and the sibling flow
            Assert.True(await WaitFor(() => delivered.Has("reply-probe") && delivered.Has("reply-sibling")), "the answers never reached the client's TUN");

            Assert.Equal(new FlowTapResult("peer", gw.NodeIdHex, 2, 1), tap.Result);
        }

        // A block row: the engine refuses the flow itself.
        using (var tap = client.ArmFlowTap(BlockDst, ProbePort, TimeSpan.FromSeconds(30)))
        {
            tap.BindSourcePort(50003);
            obsC.Write(Packet("blocked", BlockDst, ProbePort, me, 50003));
            Assert.True(await WaitFor(() => tap.Result is not null));
            Assert.Equal(new FlowTapResult("refused", null, 1, 0), tap.Result);
        }

        // A local row with the reflection sink wired (macOS app mode): it leaves through this device.
        client.LocalEgress = pkt => reflected.Record(pkt);
        using (var tap = client.ArmFlowTap(LocalDst, ProbePort, TimeSpan.FromSeconds(30)))
        {
            tap.BindSourcePort(50004);
            obsC.Write(Packet("reflected", LocalDst, ProbePort, me, 50004));
            // The engine records the verdict before it hands the packet to the sink (same pump thread, in that order), so
            // the test waits for the delivery it asserts, not for the verdict alone.
            Assert.True(await reflected.WaitForAsync("reflected"), "the sink never received the reflected packet");
            Assert.Equal(new FlowTapResult("reflected", null, 1, 0), tap.Result);
        }

        // Dispose disarmed it: the slot is free, and a packet of the old flow is no longer observed by the disposed tap.
        var disposed = client.ArmFlowTap(Exit, ProbePort, TimeSpan.FromSeconds(30));
        disposed.BindSourcePort(50005);
        disposed.Dispose();
        using (var next = client.ArmFlowTap(Exit, ProbePort, TimeSpan.FromSeconds(30)))
        {
            next.BindSourcePort(50006);
            obsC.Write(Packet("after-dispose", Exit, ProbePort, me, 50005));
            obsC.Write(Packet("marker-dispose", Exit, ProbePort, me, 50006));
            Assert.True(await WaitFor(() => egress.Has("after-dispose") && next.Result is not null));
            Assert.Null(disposed.Result);
        }

        // The TTL disarms it on its own: the slot frees up, and the flow's packets after it are not observed.
        var expiring = client.ArmFlowTap(Exit, ProbePort, TimeSpan.FromMilliseconds(200));
        expiring.BindSourcePort(50007);
        Assert.True(await WaitFor(() =>
        {
            try
            {
                client.ArmFlowTap(Exit, ProbePort, TimeSpan.FromSeconds(30)).Dispose();
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }), "the TTL never disarmed the tap");
        obsC.Write(Packet("after-ttl", Exit, ProbePort, me, 50007));
        Assert.True(await egress.WaitForAsync("after-ttl"));
        Assert.Null(expiring.Result);
        expiring.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Disarmed_Tap_Costs_The_Packet_Path_No_Allocation()
    {
        var kp = KeyPair.Generate();
        var serverKey = KeyPair.Generate();
        await using var node = new MeshNode(kp, serverKey.Public, LoopbackTun.CreatePair().A, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2), NetworkId: "n", FullTunnel: true));
        var outbound = Packet("x", Exit, ProbePort, IPAddress.Parse("100.64.0.2"), 50000);
        var inbound = Packet("x", IPAddress.Parse("100.64.0.2"), 50000, Exit, ProbePort);

        Assert.Equal(0, AllocatedBy(() => { Assert.Null(node.TapOutbound(outbound)); node.TapInbound(inbound); }));

        // Armed for some other flow, every packet of this one still costs nothing.
        using var tap = node.ArmFlowTap(Exit, ProbePort, TimeSpan.FromSeconds(30));
        tap.BindSourcePort(50001);
        Assert.Equal(0, AllocatedBy(() => { Assert.Null(node.TapOutbound(outbound)); node.TapInbound(inbound); }));
        Assert.Null(tap.Result);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Disarmed_Tap_Adds_No_Allocation_To_The_Tun_Packet_Path()
    {
        // The real TUN-packet entry (the pump's handler), driven synchronously: a full-tunnel packet with no exit node is
        // counted as a no-route drop and completes without awaiting. That path allocates for its own reasons (the parsed
        // destination address), so the tap hook's cost is the difference between tap states — which must be none.
        var kp = KeyPair.Generate();
        var serverKey = KeyPair.Generate();
        await using var node = new MeshNode(kp, serverKey.Public, LoopbackTun.CreatePair().A, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2), NetworkId: "n", FullTunnel: true));
        var onTunPacket = typeof(MeshNode).GetMethod("OnTunPacketAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Func<byte[], int, CancellationToken, ValueTask>>(node);
        var pkt = Packet("x", Exit, ProbePort, IPAddress.Parse("100.64.0.2"), 50000);
        void Send()
        {
            var pending = onTunPacket(pkt, pkt.Length, CancellationToken.None);
            Assert.True(pending.IsCompletedSuccessfully);
        }

        var neverArmed = AllocatedBy(Send);

        // Armed for some other flow (a sibling source port), the packet is not this tap's: no extra allocation.
        var tap = node.ArmFlowTap(Exit, ProbePort, TimeSpan.FromSeconds(30));
        tap.BindSourcePort(50001);
        var armedElsewhere = AllocatedBy(Send);
        Assert.Null(tap.Result);

        // Disposed, the slot is empty again: the path costs exactly what it did before any tap.
        tap.Dispose();
        var afterDispose = AllocatedBy(Send);

        Assert.Equal(neverArmed, armedElsewhere);
        Assert.Equal(neverArmed, afterDispose);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static long AllocatedBy(Action packet)
    {
        for (var i = 0; i < 100; i++)
        {
            packet(); // warm-up
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            packet();
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>An IPv4/TCP packet carrying <paramref name="marker"/> as payload.</summary>
    private static byte[] Packet(string marker, IPAddress dst, int dstPort, IPAddress src, int srcPort)
    {
        var bytes = Encoding.ASCII.GetBytes(marker);
        var pkt = new byte[40 + bytes.Length];
        pkt[0] = 0x45;
        pkt[2] = (byte)(pkt.Length >> 8); pkt[3] = (byte)pkt.Length;
        pkt[8] = 64;
        pkt[9] = 6;
        src.GetAddressBytes().CopyTo(pkt, 12);
        dst.GetAddressBytes().CopyTo(pkt, 16);
        pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
        pkt[22] = (byte)(dstPort >> 8); pkt[23] = (byte)dstPort;
        pkt[32] = 0x50; // data offset: 5 words
        bytes.CopyTo(pkt, 40);
        return pkt;
    }

    private static async Task<bool> WaitFor(Func<bool> condition)
    {
        try
        {
            await Wait.UntilAsync(condition, TimingBudget.Beat(500)); // the old 10 s deadline as a ratio of the 20 ms sampling beat
            return true;
        }
        catch (TimeoutException)
        {
            return false; // the caller's assertions report what was missing
        }
    }

    private sealed class Collector
    {
        private readonly object _gate = new();
        private readonly List<string> _packets = [];

        public void Record(ReadOnlySpan<byte> pkt)
        {
            var text = Encoding.Latin1.GetString(pkt);
            lock (_gate)
            {
                _packets.Add(text);
            }
        }

        public bool Has(string marker)
        {
            lock (_gate)
            {
                return _packets.Any(p => p.Contains(marker, StringComparison.Ordinal));
            }
        }

        public async Task<bool> WaitForAsync(string marker) => await WaitFor(() => Has(marker));
    }
}
