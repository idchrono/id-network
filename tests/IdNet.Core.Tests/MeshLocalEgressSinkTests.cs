using System.Collections.Concurrent;
using System.Net;
using System.Text;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan macos-app-groups under plan one-routing-table #283: the <see cref="MeshNode.Options.LocalEgress"/> sink's
/// fragment/refusal bookkeeping — an app row's REFUSAL of a first fragment is remembered like a local verdict (the later
/// fragments of that datagram drop with it), and the live sink can be wired and cleared at any time (wiring allocates the
/// fragment table on the spot). End to end at the mesh level, the <see cref="AppFlowGatewayPickTests"/> harness. Spec #624:
/// the subject is <c>IdNet.Core</c>'s <see cref="MeshNode"/> and these two cases need no Client.Core fixture, so they moved
/// here from MeshNodeLocalEgressTests (ownership by where the code lives) — the cases steering through the Engine-shaped
/// <c>IpDomainMap</c>/<c>Gateway</c> fixtures stay there.</summary>
public sealed class MeshLocalEgressSinkTests
{
    private const int AppPort = 41001;      // the hook pins this source port's app to gwApp
    private const int OtherPort = 41003;    // …and has no opinion about this one

    private static readonly IPAddress Unmapped = IPAddress.Parse("203.0.113.9"); // no rule → the selection / the default

    /// <summary>Where a packet must leave: a gateway's TUN, or this device (the LocalEgress sink).</summary>
    private enum Via { Selection, RuleAndLan, App, Local }

    /// <summary>Issue #286: an app row's REFUSAL of a first fragment is remembered like a peer or the local verdict — the later
    /// fragments of that datagram drop with it: never reflected, never riding the tail, and with no refusal answer of their own
    /// (the first fragment already got the host's RST / ICMP).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fragments_Of_A_Refused_Datagram_Drop_With_Its_First()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var collectors = NewCollectors();
        var refused = new ConcurrentQueue<string>(); // the RouteRefuse sink: the host's refusal answers
        await using var gwSel = await StartGatewayAsync(fx, collectors[Via.Selection], cts.Token);

        var policy = new RoutePolicy([new RouteRule("a-block", true, RouteMatchKind.App, "node-app", RouteActionKind.Block)], @default: null);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            ControlDialTimeout = TimeSpan.FromSeconds(30), // Issue #628: same storm-stalled accept pipeline as the gateway's dial — widen this client's control dial too
            PreferredGatewayNodeId = gwSel.NodeIdHex, // a permissive Default: but for the block row every fragment would ride the selection
            RouteFor = policy.Matches,
            RouteDefault = policy.DefaultAsDecision,
            PacketAppFor = flow => flow.SrcPort == AppPort ? "node-app" : null,
            LocalEgress = collectors[Via.Local].Record,
            RouteRefuse = pkt => refused.Enqueue(Encoding.Latin1.GetString(pkt)),
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), 10_000);

        foreach (var pkt in Datagram(client.OverlayIp!, Unmapped, 0x2005, AppPort, "refused"))
        {
            obsC.Write(pkt);
        }

        // One refusal answer — the first fragment's — then the two later fragments are silent drops; the pump takes packets
        // in order, so the settled counters mean all three were judged.
        await WaitUntilAsync(() =>
        {
            var s = client.GetTrafficStats();
            return s.RefusedFilterBlocked == 1 && s.DropNoExit == 2;
        }, 10_000);
        Assert.Contains(refused, p => p.Contains("refused-first", StringComparison.Ordinal)); // the first fragment still gets its answer
        Assert.DoesNotContain(refused, p => p.Contains("refused-mid", StringComparison.Ordinal));
        Assert.DoesNotContain(refused, p => p.Contains("refused-last", StringComparison.Ordinal));
        Assert.Equal(1, client.FragmentAffinityCount); // the refusal rides the affinity table like the local verdict does

        Assert.False(collectors[Via.Local].Has("refused-first")); // never reflected…
        Assert.False(collectors[Via.Selection].Has("refused-mid")); // …and never riding the tail
        Assert.Contains(", reflected=0", client.FormatStatsHeartbeat(tcp: false));
        Assert.Contains("no-peer=0 no-exit=2", client.FormatStatsHeartbeat(tcp: false));
    }

    /// <summary>The live sink (plan macos-app-groups task 06): the engine wires <see cref="MeshNode.LocalEgress"/> only once its
    /// reflection block is installed — long after the options were fixed — and clears it on teardown. Unwired → a local verdict falls
    /// through to the pick; wired live → reflected; cleared → falls through again. A node built without any hook gets its fragment table
    /// when the sink is wired.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Sink_Can_Be_Wired_And_Cleared_Live()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // #628: headroom for the two 30 s control-dial ceilings + the 27 s single-reflection wait below
        await using var fx = MeshServerFixture.Create();

        var collectors = NewCollectors();
        await using var gwSel = await StartGatewayAsync(fx, collectors[Via.Selection], cts.Token);

        var policy = new RoutePolicy([], @default: "local");
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            ControlDialTimeout = TimeSpan.FromSeconds(30), // Issue #628: the storm-stalled accept pipeline can outlast the product's 10 s control-dial default (same knob as the Fragments test's nodes)
            RouteFor = policy.Matches,
            RouteDefault = policy.DefaultAsDecision,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwSel);
        Assert.Null(client.LocalEgress);
        Assert.Null(client.FragmentAffinityCount); // no hook: no table

        async Task SendAsync(string marker, Via via)
        {
            var packet = Packet(marker, 6, OtherPort, Unmapped, client.OverlayIp!);
            Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsC, [packet], () => collectors[via].Has(marker)), $"{marker} did not leave through {via}");
        }

        await SendAsync("before-wiring", Via.Selection);
        client.LocalEgress = collectors[Via.Local].Record;
        Assert.Equal(0, client.FragmentAffinityCount); // wiring allocated the table
        // Issue #628: "wired" is sent EXACTLY ONCE. SendAsync's WriteUntilAsync rewrites the packet until the collector
        // sees it, and under a storm each rewrite is reflected again — driving `reflected=` past the 1 this test claims
        // (exactly one reflected packet in the whole run). Write once, then wait for that single reflection to land in
        // BOTH the collector and the stats counter; the LoopbackTun pair is in-process (no kernel drop), so one write is
        // enough and the reflected=1 claim is preserved, not weakened.
        obsC.Write(Packet("wired", 6, OtherPort, Unmapped, client.OverlayIp!));
        await WaitUntilAsync(() =>
            collectors[Via.Local].Has("wired") && client.FormatStatsHeartbeat(tcp: false).Contains(", reflected=1", StringComparison.Ordinal), 25_000);
        client.LocalEgress = null;
        await SendAsync("cleared", Via.Selection);

        AssertOneExitEach(collectors, [("before-wiring", Via.Selection), ("wired", Via.Local), ("cleared", Via.Selection)]);
        Assert.Contains(", reflected=1", client.FormatStatsHeartbeat(tcp: false));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------------

    private static Dictionary<Via, EgressCollector> NewCollectors() =>
        new() { [Via.Selection] = new(), [Via.RuleAndLan] = new(), [Via.App] = new(), [Via.Local] = new() };

    /// <summary>One packet, one exit: no marker reached a second collector.</summary>
    private static void AssertOneExitEach(Dictionary<Via, EgressCollector> collectors, IEnumerable<(string Marker, Via Via)> expected)
    {
        foreach (var (marker, via) in expected)
        {
            foreach (var (other, col) in collectors)
            {
                if (other != via)
                {
                    Assert.False(col.Has(marker), $"{marker} also left through {other}");
                }
            }
        }
    }

    private static async Task<MeshNode> StartGatewayAsync(MeshServerFixture fx, EgressCollector col, CancellationToken ct)
    {
        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        _ = obsGw.RunAsync((pkt, len, _) => { col.Record(pkt.AsSpan(0, len)); return ValueTask.CompletedTask; }, ct);
        // Issue #628: ControlDialTimeout 30 s — the in-process server's accept/handshake pipeline stalls past the
        // product's 10 s default under a full-suite storm (observed: the gateway's control dial timed out and the test
        // died in StartAsync); the knob only widens how long the dial waits, the gateway claim is unchanged.
        var node = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true, ControlDialTimeout = TimeSpan.FromSeconds(30) });
        await node.StartAsync(ct);
        return node;
    }

    /// <summary>An IPv4 packet from <paramref name="src"/>: a TCP (20-byte) / UDP (8-byte) header carrying both ports (destination 443),
    /// or an ICMP echo header, then the ASCII marker the collectors look for.</summary>
    private static byte[] Packet(string marker, byte protocol, int srcPort, IPAddress dst, IPAddress src)
    {
        var transport = protocol == 6 ? 20 : 8;
        var text = Encoding.ASCII.GetBytes(marker);
        var pkt = new byte[20 + transport + text.Length];
        pkt[0] = 0x45;                                                    // version 4, IHL 5
        pkt[2] = (byte)(pkt.Length >> 8); pkt[3] = (byte)pkt.Length;      // total length
        pkt[8] = 64;                                                      // TTL
        pkt[9] = protocol;
        src.GetAddressBytes().CopyTo(pkt, 12);                            // the client's own overlay IP (InboundSourcePolicy)
        dst.GetAddressBytes().CopyTo(pkt, 16);
        if (protocol is 6 or 17)
        {
            pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
            pkt[22] = 443 >> 8; pkt[23] = 443 & 0xFF;
        }
        else
        {
            pkt[20] = 8;                                                  // ICMP echo request
        }

        text.CopyTo(pkt, 20 + transport);
        return pkt;
    }

    /// <summary>One UDP datagram to <paramref name="dst"/> as three IPv4 fragments (the <see cref="AppFlowFragmentAffinityTests"/>
    /// shape): only the first carries the UDP header; the markers are "&lt;marker&gt;-first" / "-mid" / "-last".</summary>
    private static List<byte[]> Datagram(IPAddress src, IPAddress dst, ushort id, int srcPort, string marker)
    {
        var udp = new byte[32];
        udp[0] = (byte)(srcPort >> 8); udp[1] = (byte)srcPort;
        udp[2] = 443 >> 8; udp[3] = 443 & 0xFF;
        udp[4] = 0; udp[5] = 8 + 24 + 32 + 32;  // the whole datagram's UDP length
        Encoding.ASCII.GetBytes($"{marker}-first".PadRight(24, '.')).CopyTo(udp, 8);
        return
        [
            Fragment(src, dst, id, offsetUnits: 0, more: true, udp),
            Fragment(src, dst, id, offsetUnits: 4, more: true, Encoding.ASCII.GetBytes($"{marker}-mid".PadRight(32, '.'))),
            Fragment(src, dst, id, offsetUnits: 8, more: false, Encoding.ASCII.GetBytes($"{marker}-last".PadRight(32, '.'))),
        ];
    }

    private static byte[] Fragment(IPAddress src, IPAddress dst, ushort id, int offsetUnits, bool more, byte[] payload)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;                                                    // version 4, IHL 5
        pkt[2] = (byte)(pkt.Length >> 8); pkt[3] = (byte)pkt.Length;      // total length
        pkt[4] = (byte)(id >> 8); pkt[5] = (byte)id;                      // identification
        var flags = (more ? 0x2000 : 0) | offsetUnits;                    // MF + fragment offset
        pkt[6] = (byte)(flags >> 8); pkt[7] = (byte)flags;
        pkt[8] = 64;                                                      // TTL
        pkt[9] = 17;                                                      // UDP
        src.GetAddressBytes().CopyTo(pkt, 12);
        dst.GetAddressBytes().CopyTo(pkt, 16);
        payload.CopyTo(pkt, 20);
        return pkt;
    }

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat.</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    /// <summary>Every packet one exit saw (a gateway's TUN, or the LocalEgress sink), kept as Latin-1 text so an ASCII marker is found
    /// wherever the headers put it. <see cref="Record"/> copies the span: the sink's span is only valid during the call.</summary>
    private sealed class EgressCollector
    {
        private readonly ConcurrentQueue<string> _packets = new();

        public void Record(ReadOnlySpan<byte> pkt) => _packets.Enqueue(Encoding.Latin1.GetString(pkt));

        public bool Has(string marker) => _packets.Any(p => p.Contains(marker, StringComparison.Ordinal));
    }
}
