using System.Net;
using System.Text;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan one-routing-table #283, AC45: the ONE ordered walk at the mesh level — rows answer in file order and the
/// table's own order decides whether an app row or a domain row speaks for traffic both of them name; a dead row gateway
/// falls through to the next row and then to the tail (preferred selection → anchor → first available); the state read
/// consults no rows. End to end: three gateway nodes, a full-tunnel client, real packets, collected egress.</summary>
public sealed class ExitPickOrderTests
{
    private const string DeadId = "0000000000000000deadbeef00000000"; // a row gateway that never registers — must fall through
    private const int AppPort = 43001;   // the identity hook names this source port's app "messenger"
    private const int OtherPort = 43003; // …and has no opinion about this one

    private static readonly IPAddress RuDst = IPAddress.Parse("93.184.216.34");  // observed as example.ru → the domain row
    private static readonly IPAddress Unmapped = IPAddress.Parse("203.0.113.9"); // no row matches → the tail
    private static readonly IPAddress DeadDst = IPAddress.Parse("203.0.113.77"); // observed as dead.ru → a row whose gateway is offline
    private static readonly IPAddress Resolver = IPAddress.Parse("9.9.9.9");     // in Options.DnsServers → a DNS packet (never sent)

    /// <summary>Which gateway a packet must leave through.</summary>
    private enum Gw { Preferred, Domain, App }

    private sealed record Scenario(string Marker, byte Protocol, int SrcPort, IPAddress Dst, int DstPort, Gw AppFirst, Gw DomainFirst);

    private static readonly Scenario[] Scenarios =
    [
        new("app-and-domain", 6, AppPort, RuDst, 443, Gw.App, Gw.Domain),          // both name this packet — TABLE ORDER decides, and only table order
        new("app-only", 17, AppPort, Unmapped, 443, Gw.App, Gw.App),               // no domain row hits → the app row, both orders
        new("domain-only", 6, OtherPort, RuDst, 443, Gw.Domain, Gw.Domain),        // no app identity → the domain row
        new("unmapped-to-tail", 17, OtherPort, Unmapped, 443, Gw.Preferred, Gw.Preferred), // no row at all → the preferred selection
        new("dead-row-to-tail", 6, OtherPort, DeadDst, 443, Gw.Preferred, Gw.Preferred),   // a row whose gateway is gone falls through
    ];

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(true)]  // the app row above the domain row
    [InlineData(false)] // …and below it — the pick follows, there is no hidden precedence
    public async Task The_Walk_Answers_In_Table_Order_Then_Tails(bool appFirst)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        var collectors = new Dictionary<Gw, EgressCollector> { [Gw.Preferred] = new(), [Gw.Domain] = new(), [Gw.App] = new() };
        await using var gwSel = await StartGatewayAsync(fx, collectors[Gw.Preferred], cts.Token);
        await using var gwDom = await StartGatewayAsync(fx, collectors[Gw.Domain], cts.Token);
        await using var gwApp = await StartGatewayAsync(fx, collectors[Gw.App], cts.Token);

        var appRow = new RouteRule("a-app", true, RouteMatchKind.App, "messenger", RouteActionKind.Gateway, gwApp.NodeIdHex);
        var domainRow = new RouteRule("d-ru", true, RouteMatchKind.Domain, @"example\.ru$", RouteActionKind.Gateway, gwDom.NodeIdHex);
        var deadRow = new RouteRule("d-dead", true, RouteMatchKind.Domain, @"dead\.ru$", RouteActionKind.Gateway, DeadId);
        var policy = new RoutePolicy(appFirst ? [appRow, domainRow, deadRow] : [domainRow, deadRow, appRow], @default: null);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            DnsServers = [Resolver],
            RouteFor = policy.Matches,                    // the Engine's one hook, verbatim
            RouteDefault = policy.DefaultAsDecision,
            DomainsFor = ip => ip.Equals(RuDst) ? ["example.ru"] : ip.Equals(DeadDst) ? ["dead.ru"] : null,
            PacketAppFor = flow => flow.SrcPort == AppPort ? "messenger" : null,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 3, 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwSel, gwDom, gwApp);
        Assert.Equal(gwSel.NodeIdHex, client.ActiveGatewayNodeId); // the state read consults no rows: the tail answers

        foreach (var s in Scenarios)
        {
            var via = appFirst ? s.AppFirst : s.DomainFirst;
            Assert.True(
                await MeshEgressTestSupport.WriteUntilAsync(obsC, [Packet(s, client.OverlayIp!)], () => collectors[via].Has(s.Marker)),
                $"{s.Marker} did not leave through {via}");
        }

        foreach (var s in Scenarios) // one packet, one exit: nothing reached a second gateway — no hidden step diverted it
        {
            var via = appFirst ? s.AppFirst : s.DomainFirst;
            foreach (var (gw, col) in collectors)
            {
                if (gw != via)
                {
                    Assert.False(col.Has(s.Marker), $"{s.Marker} also left through {gw}");
                }
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Disabled_Row_Never_Speaks_And_A_Local_Row_Falls_Through_The_Tail()
    {
        // The disabled app row is silent (traffic reaches the tail); the local row — with no reflection sink on a plain
        // full-tunnel node — is no verdict either: the tail carries the packet, never the kernel router of another plan.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var tail = new EgressCollector();
        var quiet = new EgressCollector();
        await using var gwTail = await StartGatewayAsync(fx, tail, cts.Token);
        await using var gwQuiet = await StartGatewayAsync(fx, quiet, cts.Token);

        var policy = new RoutePolicy(
        [
            new RouteRule("a-off", false, RouteMatchKind.App, "messenger", RouteActionKind.Gateway, gwQuiet.NodeIdHex),
            new RouteRule("a-local", true, RouteMatchKind.App, "browser", RouteActionKind.Local),
        ], @default: null);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwTail.NodeIdHex,
            DnsServers = [Resolver],
            RouteFor = policy.Matches,
            RouteDefault = policy.DefaultAsDecision,
            PacketAppFor = flow => flow.SrcPort switch { 43011 => "messenger", 43012 => "browser", _ => null },
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwTail, gwQuiet);

        foreach (var (marker, port) in new[] { ("off-row", 43011), ("local-row", 43012) })
        {
            var packet = Packet(new Scenario(marker, 6, port, Unmapped, 443, Gw.Preferred, Gw.Preferred), client.OverlayIp!);
            Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsC, [packet], () => tail.Has(marker)), $"{marker} did not leave through the tail gateway");
            Assert.False(quiet.Has(marker), $"{marker} also left through the quiet gateway");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Policy_Default_Blocks_Nothing_Matches_And_The_Tail_Still_Rules_While_It_Is_Auto()
    {
        // No rows: the default projection rides the tail. "auto" keeps the old pick order untouched — the preferred
        // selection leads — exactly as an absent policy would.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var sel = new EgressCollector();
        var anchor = new EgressCollector();
        await using var gwAnchor = await StartGatewayAsync(fx, anchor, cts.Token); // the FIRST advertised gateway takes the default-route anchor
        await using var gwSel = await StartGatewayAsync(fx, sel, cts.Token);

        var policy = new RoutePolicy([], @default: null); // auto
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true, // no PreferredGatewayNodeId: the tail's anchor is the first advertiser
            DnsServers = [Resolver],
            RouteFor = policy.Matches,
            RouteDefault = policy.DefaultAsDecision,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwAnchor, gwSel);

        // No preference set: the anchored gateway answers; the auto default never outranks it.
        var p = new Scenario("auto-anchor", 6, 43021, Unmapped, 443, Gw.Preferred, Gw.Preferred);
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [Packet(p, client.OverlayIp!)], () => anchor.Has("auto-anchor")),
            "the auto default diverted traffic from the anchored gateway");
        Assert.False(sel.Has("auto-anchor"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Ip_Row_Gateway_Rides_Its_Node_And_A_Dead_One_Falls_To_The_Tail()
    {
        // Issue #622, TUN base end-to-end (Default auto): table [ip 203.0.113.0/24 → gateway X] — a packet to
        // 203.0.113.5 rides X; a destination outside every CIDR takes the tail; and a DEAD ip row's gateway falls
        // through to the tail (parity with domain rows — a departed node never blackholes its CIDR).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        var collectors = new Dictionary<string, EgressCollector> { ["ip"] = new(), ["tail"] = new() };
        await using var gwIp = await StartGatewayAsync(fx, collectors["ip"], cts.Token);
        await using var gwTail = await StartGatewayAsync(fx, collectors["tail"], cts.Token);

        var policy = new RoutePolicy(
        [
            new RouteRule("i-live", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, gwIp.NodeIdHex),
            new RouteRule("i-dead", true, RouteMatchKind.Ip, "198.51.100.0/24", RouteActionKind.Gateway, DeadId),
        ], @default: null);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwTail.NodeIdHex,
            DnsServers = [Resolver],
            RouteFor = policy.Matches,                    // the Engine's one hook, verbatim
            RouteDefault = policy.DefaultAsDecision,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwIp, gwTail);

        // The live ip row's CIDR rides its node — the packet path applies the gateway row by destination…
        var inside = new Scenario("ip-row-live", 6, 43031, IPAddress.Parse("203.0.113.5"), 443, Gw.Preferred, Gw.Preferred);
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [Packet(inside, client.OverlayIp!)], () => collectors["ip"].Has("ip-row-live")),
            "the ip row's packet did not leave through the row's gateway");
        Assert.False(collectors["tail"].Has("ip-row-live"));

        // …a destination outside every CIDR takes the tail…
        var outside = new Scenario("ip-row-outside", 6, 43032, IPAddress.Parse("93.184.216.99"), 443, Gw.Preferred, Gw.Preferred);
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [Packet(outside, client.OverlayIp!)], () => collectors["tail"].Has("ip-row-outside")),
            "the outside-CIDR packet did not take the tail");
        Assert.False(collectors["ip"].Has("ip-row-outside"));

        // …and a DEAD ip row's gateway falls through to the tail — never a blackhole.
        var dead = new Scenario("ip-row-dead", 6, 43033, IPAddress.Parse("198.51.100.7"), 443, Gw.Preferred, Gw.Preferred);
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [Packet(dead, client.OverlayIp!)], () => collectors["tail"].Has("ip-row-dead")),
            "the dead ip row's packet did not fall through to the tail");
        Assert.False(collectors["ip"].Has("ip-row-dead"));
    }

    // ---- helpers (the AppFlowGatewayPickTests harness) ------------------------------------------------------------------------

    private static async Task<MeshNode> StartGatewayAsync(MeshServerFixture fx, EgressCollector col, CancellationToken ct)
    {
        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        _ = obsGw.RunAsync((pkt, len, _) => { col.Record(pkt.AsSpan(0, len)); return ValueTask.CompletedTask; }, ct);
        var node = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });
        await node.StartAsync(ct);
        return node;
    }

    /// <summary>An IPv4 packet from <paramref name="src"/> shaped by the scenario: a TCP (20-byte) / UDP (8-byte) header carrying
    /// both ports, then the ASCII marker the gateway's collector looks for.</summary>
    private static byte[] Packet(Scenario s, IPAddress src)
    {
        var transport = s.Protocol == 6 ? 20 : 8;
        var marker = Encoding.ASCII.GetBytes(s.Marker);
        var pkt = new byte[20 + transport + marker.Length];
        pkt[0] = 0x45;                                                    // version 4, IHL 5
        pkt[2] = (byte)(pkt.Length >> 8); pkt[3] = (byte)pkt.Length;      // total length
        pkt[8] = 64;                                                      // TTL
        pkt[9] = s.Protocol;
        src.GetAddressBytes().CopyTo(pkt, 12);                            // the client's own overlay IP (InboundSourcePolicy)
        s.Dst.GetAddressBytes().CopyTo(pkt, 16);
        pkt[20] = (byte)(s.SrcPort >> 8); pkt[21] = (byte)s.SrcPort;
        pkt[22] = (byte)(s.DstPort >> 8); pkt[23] = (byte)s.DstPort;
        marker.CopyTo(pkt, 20 + transport);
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
