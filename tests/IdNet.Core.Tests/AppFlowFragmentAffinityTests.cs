using System.Net;
using System.Text;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan traffic-rules-app-groups, found by the engine task: only the FIRST fragment of a fragmented IPv4 datagram carries the
/// ports the flow hook reads. When the hook routes a first fragment to its app's node, the node is remembered under the datagram's
/// reassembly key and the later fragments follow it — without that, they would take the unchanged order and the datagram, split
/// across two exits, would be lost. End to end at the mesh level (the <see cref="AppFlowGatewayPickTests"/> style: a selection
/// gateway, the app's node, a full-tunnel client whose hook answers by source port); the node's table bound judged on the node's side
/// (a 1 074-datagram burst over loopback UDP may lose a run of frames under load — delivery is not what that test claims); the table
/// and the header parser on their own.</summary>
public sealed class AppFlowFragmentAffinityTests
{

    private const int AppPort = 41001;   // the hook pins this source port's app to gwApp
    private const int OtherPort = 41003; // …and has no opinion about this one

    private static readonly IPAddress Unmapped = IPAddress.Parse("203.0.113.9"); // no rule: the selection, unless the app says otherwise

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_Fragment_Of_A_Hooked_Datagram_Leaves_Through_The_Apps_Node(bool withHook)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var selection = new EgressCollector();
        var appNode = new EgressCollector();
        await using var gwSel = await StartGatewayAsync(fx, selection, cts.Token);
        await using var gwApp = await StartGatewayAsync(fx, appNode, cts.Token);

        string? AppHook(FlowKey flow) => flow.SrcPort == AppPort ? "messenger" : null; // the host names the flow's app
        var policy = new RoutePolicy([new RouteRule("a-app", true, RouteMatchKind.App, "messenger", RouteActionKind.Gateway, gwApp.NodeIdHex)], @default: null);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            PacketAppFor = withHook ? AppHook : null,
            RouteFor = withHook ? policy.Matches : null,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwSel, gwApp);
        Assert.Equal(withHook ? 0 : (int?)null, client.FragmentAffinityCount); // a node without a hook never even allocates the table

        // A UDP datagram of the app, in three fragments: only the first carries the UDP header (the app's source port).
        var via = withHook ? appNode : selection;
        var other = withHook ? selection : appNode;
        var appParts = Parts("app");
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, Datagram(client.OverlayIp!, id: 0x1234, srcPort: AppPort, marker: "app"), () => appParts.All(via.Has)),
            $"{string.Join(", ", appParts.Where(p => !via.Has(p)))} did not leave through the {(withHook ? "app's node" : "selection")}");

        // A datagram the hook has no opinion about stays with the unchanged order — and nothing is remembered for it.
        var otherParts = Parts("other");
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, Datagram(client.OverlayIp!, id: 0x1235, srcPort: OtherPort, marker: "other"), () => otherParts.All(selection.Has)),
            $"{string.Join(", ", otherParts.Where(p => !selection.Has(p)))} did not leave through the selection");

        // Later fragments whose first fragment never came by (another datagram id) follow the unchanged order too.
        var orphans = Datagram(client.OverlayIp!, id: 0x1236, srcPort: AppPort, marker: "orphan").Skip(1).ToList();
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, orphans, () => selection.Has("orphan-last") && selection.Has("orphan-mid")),
            "the orphan later fragments did not leave through the selection");

        foreach (var part in Parts("app").Concat(Parts("other")).Concat(["orphan-mid", "orphan-last"]))
        {
            Assert.False((part.StartsWith("app", StringComparison.Ordinal) ? other : appNode).Has(part), $"{part} also left through a second exit");
        }

        Assert.Equal(withHook ? 1 : (int?)null, client.FragmentAffinityCount); // only the hooked first fragment was remembered
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Later_Fragments_Of_A_Refused_Datagram_Drop_With_Its_First()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var selection = new EgressCollector();
        var refused = new EgressCollector(); // the RouteRefuse sink: every packet the host answered with an RST / ICMP
        await using var gwSel = await StartGatewayAsync(fx, selection, cts.Token);

        string? AppHook(FlowKey flow) => flow.SrcPort == AppPort ? "messenger" : null; // the host names the flow's app
        var policy = new RoutePolicy([new RouteRule("a-block", true, RouteMatchKind.App, "messenger", RouteActionKind.Block)], @default: null);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex, // a permissive Default: but for the block row every fragment would ride the selection
            PacketAppFor = AppHook,
            RouteFor = policy.Matches,
            RouteRefuse = refused.Record,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), 10_000);

        foreach (var pkt in Datagram(client.OverlayIp!, id: 0x1240, srcPort: AppPort, marker: "refused"))
        {
            obsC.Write(pkt);
        }

        // One refusal answer — the first fragment's — then the two later fragments are silent drops (issue #286); the pump
        // takes packets in order, so the settled counters mean all three were judged.
        await WaitUntilAsync(() =>
        {
            var s = client.GetTrafficStats();
            return s.RefusedFilterBlocked == 1 && s.DropNoExit == 2;
        }, 10_000);
        Assert.True(refused.Has("refused-first")); // the first fragment still gets its answer
        Assert.False(refused.Has("refused-mid")); // a later fragment is dropped in silence — no answer a lone fragment cannot carry
        Assert.False(refused.Has("refused-last"));
        Assert.False(selection.Has("refused-first")); // none of the datagram reaches the exit: the leak #286 closed
        Assert.False(selection.Has("refused-mid"));
        Assert.False(selection.Has("refused-last"));
        Assert.Equal(1, client.FragmentAffinityCount); // the refusal rides the affinity table like a chosen peer
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Destination_Only_Block_Row_Answers_Every_Fragment_Alike()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var selection = new EgressCollector();
        var refused = new EgressCollector();
        await using var gwSel = await StartGatewayAsync(fx, selection, cts.Token);

        string? AppHook(FlowKey flow) => flow.SrcPort == AppPort ? "messenger" : null; // the app is named… yet names no row —
        var policy = new RoutePolicy([new RouteRule("i-block", true, RouteMatchKind.Ip, "203.0.113.9/32", RouteActionKind.Block)], @default: null); // …the ip row speaks for the destination

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            PacketAppFor = AppHook,
            RouteFor = policy.Matches,
            RouteRefuse = refused.Record,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), 10_000);

        // An app-steered datagram refused by the DESTINATION-only row keeps the pre-#286 behaviour exactly: every fragment
        // meets its own refusal answer, and nothing is pinned — a refusal the flow-less walk answers too needs no memory.
        foreach (var pkt in Datagram(client.OverlayIp!, id: 0x1241, srcPort: AppPort, marker: "ipblock"))
        {
            obsC.Write(pkt);
        }

        await WaitUntilAsync(() => client.GetTrafficStats().RefusedFilterBlocked == 3, 10_000);
        Assert.True(refused.Has("ipblock-first"));
        Assert.True(refused.Has("ipblock-mid"));
        Assert.True(refused.Has("ipblock-last"));
        Assert.Equal(0, client.FragmentAffinityCount); // destination-only refusals never enter the table
        Assert.False(selection.Has("ipblock-first"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Nodes_Affinity_Table_Stays_Bounded()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        await using var gwApp = await StartGatewayAsync(fx, new EgressCollector(), cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PacketAppFor = _ => "any",
            RouteFor = q => [new RouteDecision(RouteActionKind.Gateway, gwApp.NodeIdHex, 0)],
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), 10_000); // the hook's node must be an advertised gateway to be picked

        // Judged on the node's side only. Delivery is not part of the claim: the frames of one 1 074-datagram burst are relayed over
        // loopback UDP, and under load a socket receive buffer overflows and drops a run of them — the last ones included.
        const int datagrams = FragmentAffinity.Capacity + 50;
        var before = client.GetTrafficStats().TunTxPackets;
        for (var id = 1; id <= datagrams; id++)
        {
            obsC.Write(Datagram(client.OverlayIp!, (ushort)id, AppPort, "bulk")[0]); // first fragments only: each a new datagram the hook routes
        }

        var largest = 0;
        await WaitUntilAsync(() =>
        {
            largest = Math.Max(largest, client.FragmentAffinityCount ?? 0);
            return client.GetTrafficStats().TunTxPackets - before == datagrams && client.FragmentAffinityCount == FragmentAffinity.Capacity;
        }, 30_000); // the pump picks every packet written to the TUN, in order, whatever the wire then loses
        Assert.Equal(FragmentAffinity.Capacity, client.FragmentAffinityCount); // 50 more datagrams than it holds: the oldest went
        Assert.True(largest <= FragmentAffinity.Capacity, $"the table grew to {largest} entries");
    }

    // ---- the table and the parser on their own -------------------------------------------------------------------------

    private static FragmentKey Key(int i) => new(0x64400007, 0xCB007109, 17, (ushort)i);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Table_Is_Bounded_And_Evicts_The_Oldest_Datagram_First()
    {
        var table = new FragmentAffinity();

        for (var i = 0; i < FragmentAffinity.Capacity + 100; i++)
        {
            table.Remember(Key(i), $"gw-{i}", nowMs: 0);
        }

        Assert.Equal(FragmentAffinity.Capacity, table.Count);
        Assert.Null(table.Lookup(Key(0), 1));
        Assert.Null(table.Lookup(Key(99), 1));
        Assert.Equal("gw-100", table.Lookup(Key(100), 1));
        Assert.Equal($"gw-{FragmentAffinity.Capacity + 99}", table.Lookup(Key(FragmentAffinity.Capacity + 99), 1));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Datagram_Is_Answered_For_A_Few_Seconds_And_A_Reused_Identification_Is_Remembered_Anew()
    {
        var table = new FragmentAffinity();

        table.Remember(Key(1), "gw-a", nowMs: 1_000);
        Assert.Equal("gw-a", table.Lookup(Key(1), 1_000 + FragmentAffinity.LifetimeMs - 1));
        Assert.Null(table.Lookup(Key(1), 1_000 + FragmentAffinity.LifetimeMs));
        Assert.Null(table.Lookup(Key(2), 1_000)); // never remembered

        table.Remember(Key(1), "gw-b", nowMs: 9_000); // the identification wrapped: the newest datagram wins
        Assert.Equal("gw-b", table.Lookup(Key(1), 9_001));
        Assert.Equal(1, table.Count);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remembering_A_Datagram_Again_Makes_It_The_Newest()
    {
        var table = new FragmentAffinity();
        for (var i = 0; i < FragmentAffinity.Capacity; i++)
        {
            table.Remember(Key(i), "gw", nowMs: 0);
        }

        table.Remember(Key(0), "gw-again", nowMs: 0);              // the oldest becomes the newest…
        table.Remember(Key(FragmentAffinity.Capacity), "gw", 0);   // …so the next eviction takes key 1

        Assert.Equal("gw-again", table.Lookup(Key(0), 1));
        Assert.Null(table.Lookup(Key(1), 1));
        Assert.Equal(FragmentAffinity.Capacity, table.Count);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Fragment_Keys_Name_A_Datagram_And_Tell_Its_First_Fragment()
    {
        var src = IPAddress.Parse("100.64.0.7");
        var dst = IPAddress.Parse("203.0.113.9");
        var parts = Datagram(src, id: 0xBEEF, srcPort: AppPort, marker: "k");

        Assert.True(IpV4.TryFragment(parts[0], out var first, out var isFirst));
        Assert.True(isFirst);
        Assert.Equal(new FragmentKey(Ipv4Cidr.ToUInt32(src), Ipv4Cidr.ToUInt32(dst), 17, 0xBEEF), first);
        Assert.True(IpV4.TryFlow(parts[0], out var flow)); // the first fragment still carries its ports
        Assert.Equal(AppPort, flow.SrcPort);

        foreach (var later in parts.Skip(1))
        {
            Assert.True(IpV4.TryFragment(later, out var key, out var laterFirst));
            Assert.False(laterFirst);
            Assert.Equal(first, key);                // the same datagram
            Assert.False(IpV4.TryFlow(later, out _)); // no ports in a later fragment
        }

        var whole = (byte[])parts[0].Clone();
        whole[6] = 0x40; // DF, offset 0: an unfragmented datagram
        whole[7] = 0;
        Assert.False(IpV4.TryFragment(whole, out _, out _));
        Assert.False(IpV4.TryFragment(new byte[19], out _, out _));                // too short
        var v6 = (byte[])parts[0].Clone();
        v6[0] = 0x60;
        Assert.False(IpV4.TryFragment(v6, out _, out _));                          // IPv6
        var badIhl = (byte[])parts[1].Clone();
        badIhl[0] = 0x44;
        Assert.False(IpV4.TryFragment(badIhl, out _, out _));                      // IHL below 5
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static async Task<MeshNode> StartGatewayAsync(MeshServerFixture fx, EgressCollector col, CancellationToken ct)
    {
        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        _ = obsGw.RunAsync((pkt, len, _) => { col.Record(pkt.AsSpan(0, len)); return ValueTask.CompletedTask; }, ct);
        var node = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });
        await node.StartAsync(ct);
        return node;
    }

    private static string[] Parts(string marker) => [$"{marker}-first", $"{marker}-mid", $"{marker}-last"];

    /// <summary>One UDP datagram to <see cref="Unmapped"/> as three IPv4 fragments of 32 payload bytes each (offsets 0, 4, 8 in
    /// 8-byte units): the first carries the UDP header (<paramref name="srcPort"/> → 443) then "&lt;marker&gt;-first", the later ones
    /// "&lt;marker&gt;-mid" / "&lt;marker&gt;-last" — the markers the gateways' collectors look for.</summary>
    private static List<byte[]> Datagram(IPAddress src, ushort id, int srcPort, string marker)
    {
        var udp = new byte[32];
        udp[0] = (byte)(srcPort >> 8); udp[1] = (byte)srcPort;
        udp[2] = 443 >> 8; udp[3] = 443 & 0xFF;
        udp[4] = 0; udp[5] = 8 + 24 + 32 + 32;  // the whole datagram's UDP length
        Encoding.ASCII.GetBytes($"{marker}-first".PadRight(24, '.')).CopyTo(udp, 8);
        return
        [
            Fragment(src, id, offsetUnits: 0, more: true, udp),
            Fragment(src, id, offsetUnits: 4, more: true, Encoding.ASCII.GetBytes($"{marker}-mid".PadRight(32, '.'))),
            Fragment(src, id, offsetUnits: 8, more: false, Encoding.ASCII.GetBytes($"{marker}-last".PadRight(32, '.'))),
        ];
    }

    private static byte[] Fragment(IPAddress src, ushort id, int offsetUnits, bool more, byte[] payload)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;                                                    // version 4, IHL 5
        pkt[2] = (byte)(pkt.Length >> 8); pkt[3] = (byte)pkt.Length;      // total length
        pkt[4] = (byte)(id >> 8); pkt[5] = (byte)id;                      // identification
        var flags = (more ? 0x2000 : 0) | offsetUnits;                    // MF + fragment offset
        pkt[6] = (byte)(flags >> 8); pkt[7] = (byte)flags;
        pkt[8] = 64;                                                      // TTL
        pkt[9] = 17;                                                      // UDP
        src.GetAddressBytes().CopyTo(pkt, 12);                            // the client's own overlay IP (InboundSourcePolicy)
        Unmapped.GetAddressBytes().CopyTo(pkt, 16);
        payload.CopyTo(pkt, 20);
        return pkt;
    }

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    /// <summary>Every packet one gateway's TUN saw, kept as Latin-1 text so an ASCII marker is found wherever the headers put it.</summary>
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

        public async Task<bool> WaitForAsync(string marker)
        {
            try
            {
                await Wait.UntilAsync(() => Has(marker), TimingBudget.Beat(500)); // the old 10 s deadline as a ratio of the 20 ms sampling beat
                return true;
            }
            catch (TimeoutException)
            {
                return false; // the caller's assertions report what was missing
            }
        }
    }
}
