using System.Net;
using System.Text;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #300 (route trace), the prediction half: <see cref="MeshNode.ExplainRoute"/> is the packet path's own walk
/// run with a recorder, so for every way the walk can answer — a row gateway, the runtime preference, the policy default,
/// the anchor, the first available gateway, a row gateway that is offline and falls through, a block row, a <c>local</c>
/// row — it names the same node the packet path picks, plus the source that answered and the steps it took; and it does
/// so without touching the packet path's state. With no recorder the walk allocates nothing.</summary>
public sealed class RouteExplainTests
{
    private const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"; // the anchor: the first gateway the directory learns
    private const string B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"; // the domain row's gateway
    private const string C = "cccccccccccccccccccccccccccccccc";
    private const string Dead = "0000000000000000deadbeef00000000"; // a row gateway that never advertises

    private static readonly IPAddress LocalDst = IPAddress.Parse("198.51.100.10");  // row 0: ip → local
    private static readonly IPAddress RowDst = IPAddress.Parse("203.0.113.10");     // row 1: row.test → gateway B
    private static readonly IPAddress DeadDst = IPAddress.Parse("203.0.113.20");    // row 2: dead.test → gateway Dead
    private static readonly IPAddress BlockDst = IPAddress.Parse("198.51.100.66");  // row 3: ip → block
    private static readonly IPAddress Unmapped = IPAddress.Parse("203.0.113.99");   // no row → the tail

    private static readonly Dictionary<IPAddress, IReadOnlyCollection<string>> Observed = new()
    {
        [RowDst] = ["www.row.test"],
        [DeadDst] = ["www.dead.test"],
    };

    private static RouteRule[] Rows(string rowGateway, string deadGateway) =>
    [
        new("ip-local", true, RouteMatchKind.Ip, "198.51.100.10/32", RouteActionKind.Local),
        new("d-row", true, RouteMatchKind.Domain, @"row\.test$", RouteActionKind.Gateway, rowGateway),
        new("d-dead", true, RouteMatchKind.Domain, @"dead\.test$", RouteActionKind.Gateway, deadGateway),
        new("ip-block", true, RouteMatchKind.Ip, "198.51.100.66/32", RouteActionKind.Block),
    ];

    public enum Dst { Row, Dead, Block, Local, Unmapped }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    //          destination   preferred default  anchor-off sink   action      source             row   node
    [InlineData(Dst.Row, null, null, false, false, "gateway", "row", 1, B)]
    [InlineData(Dst.Unmapped, C, null, false, false, "gateway", "preferred", null, C)]
    [InlineData(Dst.Unmapped, null, B, false, false, "gateway", "default", null, B)]
    [InlineData(Dst.Unmapped, null, null, false, false, "gateway", "anchor", null, A)]
    [InlineData(Dst.Unmapped, null, null, true, false, "gateway", "first-available", null, null)] // B or C — whichever the packet path takes
    [InlineData(Dst.Dead, C, null, false, false, "gateway", "preferred", null, C)]                 // the offline row falls through to the tail
    [InlineData(Dst.Dead, Dead, null, false, false, "gateway", "anchor", null, A)]                 // …and an offline preference too
    [InlineData(Dst.Block, C, null, false, false, "block", "row", 3, null)]
    [InlineData(Dst.Unmapped, null, "block", false, false, "block", "default", null, null)]
    [InlineData(Dst.Local, C, null, false, false, "local", "row", 0, null)]                        // decided below the tunnel
    [InlineData(Dst.Local, C, null, false, true, "local", "row", 0, null)]                         // reflected by the sink (macOS app mode)
    [InlineData(Dst.Row, null, "local", false, true, "gateway", "row", 1, B)]                      // the sink's walk still lets a live row win
    [InlineData(Dst.Unmapped, null, "local", false, true, "local", "default", null, null)]
    public void The_Explanation_Names_What_The_Packet_Path_Picks(
        Dst dst, string? preferred, string? @default, bool anchorOffline, bool sink,
        string action, string source, int? row, string? node)
    {
        var (router, dir) = Build(@default, sink);
        dir.PreferredGatewayNodeId = preferred;
        if (anchorOffline)
        {
            dir.UpsertPeer(A, new byte[32], "100.64.0.11", "a", gateway: false); // demoted: the anchor id stays, the advertisement is gone
        }

        var ip = Ip(dst);
        var explained = router.Explain(ip, dns: false, new RouteTraceRecorder());
        var picked = router.Route(Udp(ip, 41000, 443), ip, dns: false, out var reflect, out var refused);

        Assert.Equal(action, explained.Action);
        Assert.Equal(source, explained.Source);
        Assert.Equal(row, explained.RowIndex);
        switch (action)
        {
            case "gateway":
                Assert.NotNull(picked);
                Assert.Equal(picked.NodeIdHex, explained.NodeId); // parity: the node the packet path sends to
                Assert.Equal(node ?? picked.NodeIdHex, explained.NodeId);
                break;
            case "block":
                Assert.True(refused);
                Assert.Null(explained.NodeId);
                break;
            case "local" when sink:
                Assert.True(reflect);
                Assert.Null(explained.NodeId);
                break;
            case "local":
                // The kernel carve / local router takes it before the tunnel; the walk itself falls through past the row.
                Assert.Contains(explained.Steps, s => s.Row == 0 && s.Outcome == "local — decided below the tunnel");
                Assert.Null(explained.NodeId);
                break;
        }

        // The deciding step comes last, and a skipped offline row is named as such.
        if (dst == Dst.Dead)
        {
            Assert.Contains(explained.Steps, s => s.Row == 2 && s.Outcome.StartsWith("skipped — node offline", StringComparison.Ordinal));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Without_Any_Gateway_The_Explanation_Is_None_Like_The_Packet_Path()
    {
        var opt = Options(new RoutePolicy([], @default: null), sink: false);
        var router = new EgressRouter(new MeshNodeContext { Opt = opt }, NewDirectory(opt));

        var explained = router.Explain(Unmapped, dns: false, new RouteTraceRecorder());

        Assert.Null(router.Route(Udp(Unmapped, 41000, 443), Unmapped, dns: false, out var reflect, out var refused));
        Assert.False(reflect || refused);
        Assert.Equal(("none", "none"), (explained.Action, explained.Source));
        Assert.Equal("no gateway available — dropped", explained.Steps[^1].Outcome);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Walk_Without_A_Recorder_Allocates_Nothing()
    {
        // The packet path's walk with every tail step exercised (an offline preference, an offline default, the anchor):
        // the recorder parameter is null there, so no outcome string is ever built.
        var opt = new MeshNode.Options(new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2),
            FullTunnel: true, RouteDefault: () => new RouteDecision(RouteActionKind.Gateway, Dead, null));
        var dir = NewDirectory(opt);
        dir.UpsertPeer(A, new byte[32], "100.64.0.11", "a", gateway: true);
        dir.PreferredGatewayNodeId = Dead;
        var router = new EgressRouter(new MeshNodeContext { Opt = opt }, dir);
        var pkt = Udp(Unmapped, 41000, 443);

        for (var i = 0; i < 100; i++)
        {
            router.Route(pkt, Unmapped, dns: false, out _, out _); // warm-up: tiering and first-call costs
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            Assert.NotNull(router.Route(pkt, Unmapped, dns: false, out _, out _));
            Assert.NotNull(router.PickExitPeer(Unmapped, null, false, out _));
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ExplainRoute_On_A_Live_Session_Matches_Real_Packets_And_Changes_Nothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var rowEgress = new EgressCollector();
        var selEgress = new EgressCollector();
        await using var gwRow = await StartGatewayAsync(fx, rowEgress, cts.Token);
        await using var gwSel = await StartGatewayAsync(fx, selEgress, cts.Token);

        var policy = new RoutePolicy(Rows(gwRow.NodeIdHex, Dead), @default: null);
        var refusals = 0;
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            RouteFor = policy.Matches,
            RouteDefault = policy.DefaultAsDecision,
            DomainsFor = ip => Observed.TryGetValue(ip, out var d) ? d : null,
            PacketAppFor = _ => null, // a flow-hooked node: it owns a fragment-affinity table ExplainRoute must not touch
            RouteRefuse = _ => Interlocked.Increment(ref refusals),
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwRow, gwSel);

        // The packet path's counters (the wire counters move on their own with the control-plane chatter).
        static object PacketCounters(TrafficStats t) =>
            (t.TunTxPackets, t.DropNoPeer, t.DropNoExit, t.DropUnroutable, t.RefusedFilterBlocked); // #361: DropAccessBlocked left with the per-peer access rules

        var statsBefore = PacketCounters(client.GetTrafficStats());
        var affinityBefore = client.FragmentAffinityCount;
        var row = client.ExplainRoute(RowDst);
        var dead = client.ExplainRoute(DeadDst);
        var block = client.ExplainRoute(BlockDst);
        var member = client.ExplainRoute(IPAddress.Parse(client.GetPeers().First(p => p.NodeIdHex == gwSel.NodeIdHex).OverlayIp!));

        Assert.Equal(statsBefore, PacketCounters(client.GetTrafficStats())); // no stats: the block row's refusal was not counted, nothing was sent
        Assert.Equal(affinityBefore, client.FragmentAffinityCount);
        Assert.Equal(0, Volatile.Read(ref refusals));       // …and no refusal was synthesized

        Assert.Equal(("gateway", "row", 1, gwRow.NodeIdHex), (row.Action, row.Source, row.RowIndex, row.NodeId));
        Assert.Equal(("gateway", "preferred", gwSel.NodeIdHex), (dead.Action, dead.Source, dead.NodeId));
        Assert.Contains(dead.Steps, s => s.Row == 2 && s.Outcome.StartsWith("skipped — node offline", StringComparison.Ordinal));
        Assert.Equal(("block", "row", 3), (block.Action, block.Source, block.RowIndex));
        Assert.Equal(("mesh", "overlay", gwSel.NodeIdHex), (member.Action, member.Source, member.NodeId));

        // The real packets take exactly the predicted paths.
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [Packet("to-row", RowDst, client.OverlayIp!)], () => rowEgress.Has("to-row")),
            "the row destination did not leave through the row's gateway");
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [Packet("to-dead", DeadDst, client.OverlayIp!)], () => selEgress.Has("to-dead")),
            "the offline row's destination did not fall through to the preference");
        obsC.Write(Packet("to-block", BlockDst, client.OverlayIp!));
        Assert.True(await WaitFor(() => Volatile.Read(ref refusals) == 1), "the block row's packet was not refused");
        Assert.False(rowEgress.Has("to-block") || selEgress.Has("to-block"));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static IPAddress Ip(Dst dst) => dst switch
    {
        Dst.Row => RowDst,
        Dst.Dead => DeadDst,
        Dst.Block => BlockDst,
        Dst.Local => LocalDst,
        _ => Unmapped,
    };

    private static MeshNode.Options Options(RoutePolicy policy, bool sink) =>
        new(new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2),
            FullTunnel: true,
            RouteFor: policy.Matches,
            RouteDefault: policy.DefaultAsDecision,
            DomainsFor: ip => Observed.TryGetValue(ip, out var d) ? d : null,
            LocalEgress: sink ? _ => { }
    : null);

    private static PeerDirectory NewDirectory(MeshNode.Options opt) =>
        new(new MeshNodeContext { Opt = opt }, () => ("100.64.0.2", "100.64.0.0/16"), null, null, () => TimeSpan.FromSeconds(60));

    /// <summary>A router over the fixture table with gateways A (learned first: the anchor), B and C advertising.</summary>
    private static (EgressRouter Router, PeerDirectory Dir) Build(string? @default, bool sink)
    {
        var opt = Options(new RoutePolicy(Rows(B, Dead), @default), sink);
        var dir = NewDirectory(opt);
        dir.UpsertPeer(A, new byte[32], "100.64.0.11", "a", gateway: true);
        dir.UpsertPeer(B, new byte[32], "100.64.0.12", "b", gateway: true);
        dir.UpsertPeer(C, new byte[32], "100.64.0.13", "c", gateway: true);
        return (new EgressRouter(new MeshNodeContext { Opt = opt }, dir), dir);
    }

    /// <summary>A minimal IPv4/UDP packet from our overlay address.</summary>
    private static byte[] Udp(IPAddress dst, int srcPort, int dstPort)
    {
        var pkt = new byte[28];
        pkt[0] = 0x45;
        pkt[3] = 28;
        pkt[8] = 64;
        pkt[9] = 17;
        IPAddress.Parse("100.64.0.2").GetAddressBytes().CopyTo(pkt, 12);
        dst.GetAddressBytes().CopyTo(pkt, 16);
        pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
        pkt[22] = (byte)(dstPort >> 8); pkt[23] = (byte)dstPort;
        return pkt;
    }

    private static byte[] Packet(string marker, IPAddress dst, IPAddress src)
    {
        var bytes = Encoding.ASCII.GetBytes(marker);
        var pkt = new byte[40 + bytes.Length];
        pkt[0] = 0x45;
        pkt[2] = (byte)(pkt.Length >> 8); pkt[3] = (byte)pkt.Length;
        pkt[8] = 64;
        pkt[9] = 6;
        src.GetAddressBytes().CopyTo(pkt, 12);
        dst.GetAddressBytes().CopyTo(pkt, 16);
        pkt[20] = 0xa0; pkt[21] = 0x01; // 41 001
        pkt[22] = 0x01; pkt[23] = 0xbb; // 443
        bytes.CopyTo(pkt, 40);
        return pkt;
    }

    private static async Task<MeshNode> StartGatewayAsync(MeshServerFixture fx, EgressCollector col, CancellationToken ct)
    {
        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        _ = obsGw.RunAsync((pkt, len, _) => { col.Record(pkt.AsSpan(0, len)); return ValueTask.CompletedTask; }, ct);
        var node = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });
        await node.StartAsync(ct);
        return node;
    }

    /// <summary>Spec #617: rides the shared <see cref="Wait"/> helper — the old 10 s deadline becomes a
    /// <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat; a miss still returns false so the
    /// caller's assert reports what was missing.</summary>
    private static async Task<bool> WaitFor(Func<bool> condition)
    {
        try
        {
            await Wait.UntilAsync(condition, TimingBudget.Beat(500));
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Spec #617: rides the shared <see cref="Wait"/> helper — the old 10 s deadline becomes a
    /// <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat.</summary>
    private static Task WaitUntilAsync(Func<bool> condition)
        => Wait.UntilAsync(condition, TimingBudget.Beat(500));

    private sealed class EgressCollector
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
