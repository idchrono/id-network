using System.Collections.Concurrent;
using System.Net;
using System.Text;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan macos-app-groups under plan one-routing-table #283: <see cref="MeshNode.Options.LocalEgress"/>. With the sink
/// wired, a full tunnel's non-DNS packet that is not for a mesh member and not in the overlay space gets its <c>local</c>
/// verdict from the ONE table — the row its app names (the identity hook says WHO, the row says WHAT), a domain or ip row, or
/// the policy default — and is handed to the sink instead of a peer, counted as <c>reflected</c>. Which of an app row and a
/// domain row speaks is table order, nothing else: the local app's row above the node rule reflects, the node app's row above
/// the local rule sends. A local first fragment is remembered under the datagram's reassembly key; a domain-named local verdict
/// re-reads identically on every fragment. Without the sink the very same packets follow the tail — a local answer falls
/// through. End to end at the mesh level, the <see cref="AppFlowGatewayPickTests"/> harness.</summary>
public sealed class MeshNodeLocalEgressTests
{

    private const int AppPort = 41001;      // the hook pins this source port's app to gwApp
    private const int LocalAppPort = 41002; // …this one's to "this device"
    private const int OtherPort = 41003;    // …and has no opinion about this one

    private static readonly IPAddress RuDst = IPAddress.Parse("93.184.216.34");      // example.ru → a node rule (gwRule)
    private static readonly IPAddress DirectDst = IPAddress.Parse("198.51.100.20");  // direct.test → a "local" rule
    private static readonly IPAddress Unmapped = IPAddress.Parse("203.0.113.9");     // no rule → the selection / the default
    private static readonly IPAddress Resolver = IPAddress.Parse("9.9.9.9");         // in Options.DnsServers → a DNS packet
    private static readonly IPAddress StrayOverlay = IPAddress.Parse("100.64.99.99"); // overlay space, no such member
    private const string DeadId = "0000000000000000deadbeef00000000";                // a rule node that never registers

    /// <summary>Where a packet must leave: a gateway's TUN, or this device (the LocalEgress sink).</summary>
    private enum Via { Selection, RuleAndLan, App, Local }

    private sealed record Scenario(string Marker, byte Protocol, int SrcPort, IPAddress? Dst, Via WithEgress, Via WithoutEgress);

    // Dst null = the selection gateway's own overlay IP (a mesh member), resolved once the client knows it.
    private static readonly Scenario[] Scenarios =
    [
        new("local-app-over-node-rule", 6, LocalAppPort, RuDst, Via.Local, Via.RuleAndLan),        // the app comes first…
        new("local-app-unmapped", 17, LocalAppPort, Unmapped, Via.Local, Via.Selection),            // …over the selection too
        new("node-app-over-local-rule", 6, AppPort, DirectDst, Via.App, Via.App),                   // a node app beats a local rule
        new("local-rule-non-app", 6, OtherPort, DirectDst, Via.Local, Via.Selection),               // a local rule for a non-app flow
        new("local-rule-icmp", 1, 0, DirectDst, Via.Local, Via.Selection),                          // …and for a packet without ports
        new("plain-node-rule", 6, OtherPort, RuDst, Via.RuleAndLan, Via.RuleAndLan),                // node rules / the selection: as today
        new("plain-unmapped", 17, OtherPort, Unmapped, Via.Selection, Via.Selection),
        new("local-app-dns", 17, LocalAppPort, Resolver, Via.Selection, Via.Selection),             // DNS is never reflected
        new("local-app-to-mesh", 6, LocalAppPort, null, Via.Selection, Via.Selection),              // a mesh member is never reflected
        new("local-app-overlay", 6, LocalAppPort, StrayOverlay, Via.Selection, Via.Selection),      // nor is the overlay space
    ];

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Local_Verdicts_Are_Reflected_Only_While_The_Sink_Is_Wired(bool withEgress)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var collectors = NewCollectors();
        await using var gwSel = await StartGatewayAsync(fx, collectors[Via.Selection], cts.Token);
        await using var gwRule = await StartGatewayAsync(fx, collectors[Via.RuleAndLan], cts.Token);
        await using var gwApp = await StartGatewayAsync(fx, collectors[Via.App], cts.Token);

        using var domains = new IpDomainMap();
        domains.Record("example.ru", [RuDst], 60);
        domains.Record("direct.test", [DirectDst], 60);
        var policy = new RoutePolicy(
        [
            new RouteRule("a-node", true, RouteMatchKind.App, "node-app", RouteActionKind.Gateway, gwApp.NodeIdHex),
            new RouteRule("a-local", true, RouteMatchKind.App, "local-app", RouteActionKind.Local),
            new RouteRule("r-ru", true, RouteMatchKind.Domain, "example\\.ru$", RouteActionKind.Gateway, gwRule.NodeIdHex),
            new RouteRule("r-direct", true, RouteMatchKind.Domain, "direct\\.test$", RouteActionKind.Local),
        ], @default: gwSel.NodeIdHex);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            DnsServers = [Resolver],
            RouteFor = policy.Matches, // the Engine's closure shapes — the ONE hook
            RouteDefault = policy.DefaultAsDecision,
            DomainsFor = ip => domains.DomainsFor(ip),
            PacketAppFor = flow => flow.SrcPort switch { AppPort => "node-app", LocalAppPort => "local-app", _ => null },
            LocalEgress = withEgress ? collectors[Via.Local].Record : null,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 3, 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwSel, gwRule, gwApp);

        foreach (var s in Scenarios)
        {
            var via = withEgress ? s.WithEgress : s.WithoutEgress;
            var packet = Packet(s.Marker, s.Protocol, s.SrcPort, s.Dst ?? gwSel.OverlayIp!, client.OverlayIp!);
            Assert.True(
                await MeshEgressTestSupport.WriteUntilAsync(obsC, [packet], () => collectors[via].Has(s.Marker)),
                $"{s.Marker} did not leave through {via}");
        }

        AssertOneExitEach(collectors, Scenarios.Select(s => (s.Marker, withEgress ? s.WithEgress : s.WithoutEgress)));
        var reflected = withEgress ? Scenarios.Count(s => s.WithEgress == Via.Local) : 0;
        Assert.Contains($", reflected={reflected}", client.FormatStatsHeartbeat(tcp: false)); // counted apart, never as a drop
        Assert.Contains("no-peer=0 no-exit=0", client.FormatStatsHeartbeat(tcp: false));
    }

    /// <summary>The default step: "this device" as the effective default reflects an unmatched packet; a real default node
    /// replaces it; a dead default node falls through to the first gateway. #347: the preference is no longer switched live —
    /// the scenarios ride the same tail slot through the policy's default (the closure reads it per packet; the engine freezes
    /// it at connect). Switched live on one client — the closures read the policy per packet.</summary>
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Local_Default_Reflects_Unmatched_Traffic(bool withEgress)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var collectors = NewCollectors();
        await using var gwSel = await StartGatewayAsync(fx, collectors[Via.Selection], cts.Token);

        using var domains = new IpDomainMap();
        domains.Record("dead.test", [RuDst], 60);
        var policy = new RoutePolicy([new RouteRule("r-dead", true, RouteMatchKind.Domain, "dead\\.test$", RouteActionKind.Gateway, DeadId)], @default: "local");

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            RouteFor = policy.Matches,
            RouteDefault = policy.DefaultAsDecision,
            DomainsFor = ip => domains.DomainsFor(ip),
            LocalEgress = withEgress ? collectors[Via.Local].Record : null,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwSel);

        var expected = new List<(string Marker, Via Via)>();
        async Task SendAsync(string marker, IPAddress dst, Via via)
        {
            var packet = Packet(marker, 6, OtherPort, dst, client.OverlayIp!);
            Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsC, [packet], () => collectors[via].Has(marker)), $"{marker} did not leave through {via}");
            expected.Add((marker, via));
        }

        // Auto target, policy default "this device": reflected — without the sink, today's fall-through to the only gateway.
        await SendAsync("default-local", Unmapped, withEgress ? Via.Local : Via.Selection);
        await SendAsync("dead-rule-then-local-default", RuDst, withEgress ? Via.Local : Via.Selection);

        // A real default node replaces the local one (#347 — the frozen slot): never reflected.
        policy.Set([new RouteRule("r-dead", true, RouteMatchKind.Domain, "dead\\.test$", RouteActionKind.Gateway, DeadId)], gwSel.NodeIdHex);
        await SendAsync("node-default-over-local-default", Unmapped, Via.Selection);

        // …even when that node is offline: the local default stays replaced, the pick falls to the first gateway as today.
        policy.Set([new RouteRule("r-dead", true, RouteMatchKind.Domain, "dead\\.test$", RouteActionKind.Gateway, DeadId)], DeadId);
        await SendAsync("dead-node-default-over-local", Unmapped, Via.Selection);

        // "This device" as the frozen default reflects again — even with a rule row naming a node.
        policy.Set([new RouteRule("r-dead", true, RouteMatchKind.Domain, "dead\\.test$", RouteActionKind.Gateway, DeadId)], Gateway.Local);
        await SendAsync("frozen-local-default", Unmapped, withEgress ? Via.Local : Via.Selection);

        AssertOneExitEach(collectors, expected);
        Assert.Contains($", reflected={(withEgress ? 3 : 0)}", client.FormatStatsHeartbeat(tcp: false));
    }

    /// <summary>Only the first fragment carries the ports the hook reads: when it gets a local verdict (its app's, or a local rule's),
    /// the later fragments of that datagram are reflected too; a datagram with another verdict, and later fragments whose first
    /// fragment never came by, take the usual order.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fragments_Follow_A_Local_First_Fragment()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var collectors = NewCollectors();
        await using var gwSel = await StartGatewayAsync(fx, collectors[Via.Selection], cts.Token);

        using var domains = new IpDomainMap();
        domains.Record("direct.test", [DirectDst], 60);
        var policy = new RoutePolicy(
        [
            new RouteRule("a-local", true, RouteMatchKind.App, "browser", RouteActionKind.Local),
            new RouteRule("r-direct", true, RouteMatchKind.Domain, "direct\\.test$", RouteActionKind.Local),
        ], @default: null);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            RouteFor = policy.Matches,
            RouteDefault = policy.DefaultAsDecision,
            DomainsFor = ip => domains.DomainsFor(ip),
            PacketAppFor = flow => flow.SrcPort == LocalAppPort ? "browser" : null,
            LocalEgress = collectors[Via.Local].Record,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwSel);
        Assert.Equal(0, client.FragmentAffinityCount);

        var expected = new List<(string Marker, Via Via)>();
        async Task SendAsync(IEnumerable<byte[]> fragments, IEnumerable<string> parts, Via via)
        {
            var packets = fragments.ToList();
            var partsList = parts.ToList();
            Assert.True(
                await MeshEgressTestSupport.WriteUntilAsync(obsC, packets, () => partsList.All(collectors[via].Has)),
                $"{string.Join(", ", partsList.Where(p => !collectors[via].Has(p)))} did not leave through {via}");
            expected.AddRange(partsList.Select(part => (part, via)));
        }

        await SendAsync(Datagram(client.OverlayIp!, Unmapped, 0x2001, LocalAppPort, "app"), Parts("app"), Via.Local);       // the app's verdict
        await SendAsync(Datagram(client.OverlayIp!, DirectDst, 0x2002, OtherPort, "rule"), Parts("rule"), Via.Local);       // a local rule's
        await SendAsync(Datagram(client.OverlayIp!, Unmapped, 0x2003, OtherPort, "other"), Parts("other"), Via.Selection);  // no local verdict
        await SendAsync(Datagram(client.OverlayIp!, Unmapped, 0x2004, LocalAppPort, "orphan").Skip(1), ["orphan-mid", "orphan-last"], Via.Selection);

        AssertOneExitEach(collectors, expected);
        Assert.Equal(1, client.FragmentAffinityCount); // the app's local first fragment; a domain-named local verdict needs no pin (every fragment re-reads the same row), a selection pick never remembers
        Assert.Contains(", reflected=6", client.FormatStatsHeartbeat(tcp: false));
    }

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
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var collectors = NewCollectors();
        await using var gwSel = await StartGatewayAsync(fx, collectors[Via.Selection], cts.Token);

        var policy = new RoutePolicy([], @default: "local");
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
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
        await SendAsync("wired", Via.Local);
        client.LocalEgress = null;
        await SendAsync("cleared", Via.Selection);

        AssertOneExitEach(collectors, [("before-wiring", Via.Selection), ("wired", Via.Local), ("cleared", Via.Selection)]);
        Assert.Contains(", reflected=1", client.FormatStatsHeartbeat(tcp: false));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Local_Sentinel_Is_The_Clients_Gateway_Local()
    {
        Assert.Equal(Gateway.Local, MeshNode.LocalGatewayId); // the hooks hand over the client's value; the node compares to its own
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
        var node = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });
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

    private static string[] Parts(string marker) => [$"{marker}-first", $"{marker}-mid", $"{marker}-last"];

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
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    /// <summary>Every packet one exit saw (a gateway's TUN, or the LocalEgress sink), kept as Latin-1 text so an ASCII marker is found
    /// wherever the headers put it. <see cref="Record"/> copies the span: the sink's span is only valid during the call.</summary>
    private sealed class EgressCollector
    {
        private readonly ConcurrentQueue<string> _packets = new();

        public void Record(ReadOnlySpan<byte> pkt) => _packets.Enqueue(Encoding.Latin1.GetString(pkt));

        public bool Has(string marker) => _packets.Any(p => p.Contains(marker, StringComparison.Ordinal));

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
