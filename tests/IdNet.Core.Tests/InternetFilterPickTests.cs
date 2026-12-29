using System.Collections.Concurrent;
using System.Net;
using System.Text;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan one-routing-table #283, the block half of the pick: an enabled <c>block</c> row refuses — TCP, UDP and the
/// no-ports path alike — through <see cref="MeshNode.Options.RouteRefuse"/> without ever reaching a peer; a DNS packet and an
/// overlay-space destination are never refused; the table's own order decides whether an app row above outranks the block. The
/// same walk runs in the local-egress (app-mode) path: a block row refuses there too, a <c>local</c> row is reflected, and
/// mesh space is never reflected. Run once with the block rows in the table and once without — the second pins the plain pick.</summary>
public sealed class InternetFilterPickTests
{
    private const int AppPort = 42001;   // the app identity this table's top row sends to gwApp — it outranks the block below
    private const int BrowserPort = 42004; // the app the local row reflects out this device

    private static readonly IPAddress RuDst = IPAddress.Parse("93.184.216.34");      // observed as example.ru
    private static readonly IPAddress Unmapped = IPAddress.Parse("203.0.113.9");     // inside the blocked /24, outside any domain
    private static readonly IPAddress Resolver = IPAddress.Parse("9.9.9.9");         // in Options.DnsServers → a DNS packet — never refused
    private static readonly IPAddress PingTarget = IPAddress.Parse("203.0.113.10");  // ICMP — no ports, no flow
    private static readonly IPAddress OverlayMiss = IPAddress.Parse("100.99.99.99"); // overlay space with no known peer — rows never speak for mesh space

    private enum Outcome { Selection, Rule, App, Local, Refused }

    private sealed record Scenario(string Marker, byte Protocol, int SrcPort, IPAddress Dst, int DstPort, Outcome WithBlock, Outcome WithoutBlock);

    private static readonly Scenario[] Scenarios =
    [
        new("f-tcp", 6, OtherPortDefault, Unmapped, 443, Outcome.Refused, Outcome.Selection),   // the ip row refuses…
        new("f-udp", 17, OtherPortDefault, Unmapped, 5353, Outcome.Refused, Outcome.Selection), // …TCP and UDP alike
        new("f-icmp", 1, 0, PingTarget, 0, Outcome.Refused, Outcome.Selection),                 // …and the no-ports path too
        new("f-rule", 6, OtherPortDefault, RuDst, 443, Outcome.Refused, Outcome.Rule),          // the block row above the gateway row wins — table order
        new("f-app", 6, AppPort, Unmapped, 443, Outcome.App, Outcome.App),                      // the app row ABOVE the block outranks it
        new("f-dns", 17, OtherPortDefault, Resolver, 53, Outcome.Selection, Outcome.Selection), // DNS is never refused
        new("f-overlay", 6, OtherPortDefault, OverlayMiss, 443, Outcome.Selection, Outcome.Selection), // overlay space keeps its own no-peer path
    ];

    private const int OtherPortDefault = 42003; // no app opinion

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Block_Rows_Refuse_In_Table_Order_Dns_And_Overlay_Space_Excepted(bool withBlock)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        var collectors = new Dictionary<Outcome, EgressCollector> { [Outcome.Selection] = new(), [Outcome.Rule] = new(), [Outcome.App] = new() };
        await using var gwSel = await StartGatewayAsync(fx, collectors[Outcome.Selection], cts.Token);
        await using var gwRule = await StartGatewayAsync(fx, collectors[Outcome.Rule], cts.Token);
        await using var gwApp = await StartGatewayAsync(fx, collectors[Outcome.App], cts.Token);

        var appRow = new RouteRule("a-app", true, RouteMatchKind.App, "messenger", RouteActionKind.Gateway, gwApp.NodeIdHex);
        var policy = new RoutePolicy(
            withBlock
                ? [appRow,
                   new RouteRule("b-ru", true, RouteMatchKind.Domain, @"example\.ru$", RouteActionKind.Block),
                   new RouteRule("b-net", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Block),
                   new RouteRule("b-dns", true, RouteMatchKind.Ip, "9.9.9.9/32", RouteActionKind.Block)]
                : [appRow, new RouteRule("g-ru", true, RouteMatchKind.Domain, @"example\.ru$", RouteActionKind.Gateway, gwRule.NodeIdHex)],
            @default: null);

        var refusedPackets = new ConcurrentQueue<byte[]>();
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            DnsServers = [Resolver],
            RouteFor = policy.Matches,
            RouteDefault = policy.DefaultAsDecision,
            DomainsFor = ip => ip.Equals(RuDst) ? ["example.ru"] : null,
            PacketAppFor = flow => flow.SrcPort == AppPort ? "messenger" : null,
            RouteRefuse = withBlock ? pkt => refusedPackets.Enqueue(pkt.ToArray()) : null,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 3, 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwSel, gwRule, gwApp);

        var expectedRefused = 0;
        foreach (var s in Scenarios)
        {
            var packet = Packet(s, client.OverlayIp!);
            var via = withBlock ? s.WithBlock : s.WithoutBlock;
            if (via == Outcome.Refused)
            {
                expectedRefused++;
                obsC.Write(packet);
                Assert.True(await WaitFor(() => refusedPackets.Count == expectedRefused), $"{s.Marker} was not refused");
                continue;
            }

            Assert.True(
                await MeshEgressTestSupport.WriteUntilAsync(obsC, [packet], () => collectors[via].Has(s.Marker)),
                $"{s.Marker} did not leave through {via}");
        }

        foreach (var s in Scenarios) // a refused packet reaches NO gateway; an accepted one reaches exactly one
        {
            var via = withBlock ? s.WithBlock : s.WithoutBlock;
            if (via == Outcome.Refused)
            {
                foreach (var col in collectors.Values)
                {
                    Assert.False(col.Has(s.Marker), $"{s.Marker} refused yet also left through a gateway");
                }

                continue;
            }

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
    public async Task Block_Rows_Refuse_In_The_LocalEgress_Path_Too_And_A_Local_Row_Is_Reflected()
    {
        // App-mode node (LocalEgress wired): the browser's local row reflects it out this device, the block row below refuses
        // its domain's traffic through the refusal sink, overlay space stays on the mesh path — never reflected.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var selection = new EgressCollector();
        await using var gwSel = await StartGatewayAsync(fx, selection, cts.Token);

        var policy = new RoutePolicy(
        [
            new RouteRule("a-local", true, RouteMatchKind.App, "browser", RouteActionKind.Local),
            new RouteRule("b-block", true, RouteMatchKind.Domain, @"evil\.ru$", RouteActionKind.Block),
        ], @default: null);

        var reflected = new ConcurrentQueue<byte[]>();
        var refusedPackets = new ConcurrentQueue<byte[]>();
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            DnsServers = [Resolver],
            RouteFor = policy.Matches,
            RouteDefault = policy.DefaultAsDecision,
            DomainsFor = ip => ip.Equals(RuDst) ? ["evil.ru"] : null,
            PacketAppFor = flow => flow.SrcPort == BrowserPort ? "browser" : null,
            LocalEgress = pkt => reflected.Enqueue(pkt.ToArray()),
            RouteRefuse = pkt => refusedPackets.Enqueue(pkt.ToArray()),
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 1, 10_000);

        obsC.Write(Packet(new Scenario("l-local", 6, BrowserPort, Unmapped, 443, Outcome.Local, Outcome.Local), client.OverlayIp!));
        Assert.True(await WaitFor(() => !reflected.IsEmpty), "the local row was not reflected");
        Assert.False(selection.Has("l-local"), "the local verdict left through a gateway anyway");

        obsC.Write(Packet(new Scenario("l-block", 6, OtherPortDefault, RuDst, 443, Outcome.Refused, Outcome.Refused), client.OverlayIp!));
        Assert.True(await WaitFor(() => !refusedPackets.IsEmpty), "the block row did not refuse in the local-egress path");
        Assert.False(selection.Has("l-block"));

        obsC.Write(Packet(new Scenario("l-overlay", 6, OtherPortDefault, OverlayMiss, 443, Outcome.Selection, Outcome.Selection), client.OverlayIp!));
        await Task.Delay(250); // margin beat — the overlay-space packet has nowhere to go — prove only that it neither reflected nor refused
        Assert.DoesNotContain("l-overlay", reflected.Select(p => Encoding.Latin1.GetString(p)));
        Assert.DoesNotContain("l-overlay", refusedPackets.Select(p => Encoding.Latin1.GetString(p)));
    }

    /// <summary>A policy whose only verdict is a block <b>default</b> (no rows): the tail refuses — TCP/UDP alike — while DNS
    /// and overlay space keep their excepted paths, and a node configured as the preferred gateway AT CONNECT (#347: the
    /// runtime setter is gone — the preference is a connect-time option now) still leads while its node advertises.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Block_Default_Refuses_At_The_Tail_While_A_Configured_Preferred_Node_Leads()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var selection = new EgressCollector();
        await using var gwSel = await StartGatewayAsync(fx, selection, cts.Token);

        var blocked = new RoutePolicy([], @default: "block");
        var refusedPackets = new ConcurrentQueue<byte[]>();
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            DnsServers = [Resolver], // no preference: the default speaks
            RouteFor = blocked.Matches,
            RouteDefault = blocked.DefaultAsDecision,
            RouteRefuse = pkt => refusedPackets.Enqueue(pkt.ToArray()),
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 1, 10_000);

        obsC.Write(Packet(new Scenario("d-block", 6, OtherPortDefault, Unmapped, 443, Outcome.Refused, Outcome.Refused), client.OverlayIp!));
        Assert.True(await WaitFor(() => !refusedPackets.IsEmpty), "the block default did not refuse");
        Assert.False(selection.Has("d-block"));

        // A gateway configured at connect outranks the default — AC: "Default=block" refuses only what no selection answers.
        // #347: the preference freezes at connect (Options.PreferredGatewayNodeId), so the scenario is a second session.
        var (tunP, obsP) = LoopbackTun.CreatePair();
        await using var preferred = fx.Node(tunP, with: o => o with
        {
            FullTunnel = true,
            DnsServers = [Resolver],
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            RouteFor = blocked.Matches,
            RouteDefault = blocked.DefaultAsDecision,
        });
        await preferred.StartAsync(cts.Token);
        await WaitUntilAsync(() => preferred.GetPeers().Count(p => p.Gateway) == 1, 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, preferred, gwSel);

        var prefPacket = Packet(new Scenario("d-pref", 6, OtherPortDefault, Unmapped, 443, Outcome.Selection, Outcome.Selection), preferred.OverlayIp!);
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsP, [prefPacket], () => selection.Has("d-pref")),
            "the preferred node did not outrank the block default");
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

    private static byte[] Packet(Scenario s, IPAddress src)
    {
        var transport = s.Protocol == 6 ? 20 : 8;
        var marker = Encoding.ASCII.GetBytes(s.Marker);
        var pkt = new byte[20 + transport + marker.Length];
        pkt[0] = 0x45;
        pkt[2] = (byte)(pkt.Length >> 8); pkt[3] = (byte)pkt.Length;
        pkt[8] = 64;
        pkt[9] = s.Protocol;
        src.GetAddressBytes().CopyTo(pkt, 12);
        s.Dst.GetAddressBytes().CopyTo(pkt, 16);
        pkt[20] = (byte)(s.SrcPort >> 8); pkt[21] = (byte)s.SrcPort;
        pkt[22] = (byte)(s.DstPort >> 8); pkt[23] = (byte)s.DstPort;
        marker.CopyTo(pkt, 20 + transport);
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

        public async Task<bool> WaitForAsync(string marker) => await WaitFor(() => Has(marker));
    }
}
