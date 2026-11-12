using System.Collections.Concurrent;
using System.Net;
using System.Text;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan internet-filter #161, the pick half: <see cref="MeshNode.Options.FilterVerdictFor"/> is consulted AFTER the
/// app-assignment step and BEFORE the rule gateways — an app's gateway bypasses the block, the filter beats a matched rule —
/// and never for a DNS packet, an overlay-space destination or an address a live advertised LAN subnet claims. A blocked
/// packet never reaches a peer: it goes to <see cref="MeshNode.Options.FilterRefuse"/> and counts as
/// <see cref="TrafficStats.RefusedFilterBlocked"/>. End to end at the mesh level (the AppFlowGatewayPickTests style), run
/// once with the hooks wired and once without — the second run pins the pick byte-identical to the pre-filter order.</summary>
public sealed class InternetFilterPickTests
{
    private const int AppPort = 42001;   // the app hook pins this flow to gwApp — whose gateway must BYPASS the filter
    private const int OtherPort = 42003; // no app opinion

    private static readonly IPAddress RuDst = IPAddress.Parse("93.184.216.34");     // observed as example.ru → the rule's gateway — the filter must beat the rule
    private static readonly IPAddress Unmapped = IPAddress.Parse("203.0.113.9");    // no rule → the selection
    private static readonly IPAddress LanHost = IPAddress.Parse("192.168.50.7");    // inside the rule gateway's advertised LAN
    private static readonly IPAddress Resolver = IPAddress.Parse("9.9.9.9");        // in Options.DnsServers → a DNS packet
    private static readonly IPAddress PingTarget = IPAddress.Parse("203.0.113.10"); // ICMP — no ports, no flow
    private static readonly IPAddress OverlayMiss = IPAddress.Parse("100.99.99.99"); // overlay space with no known peer — the filter never speaks for mesh space

    private enum Outcome { Selection, RuleAndLan, App, Refused }

    private sealed record Scenario(string Marker, byte Protocol, int SrcPort, IPAddress Dst, int DstPort, Outcome WithFilter, Outcome WithoutFilter);

    private static readonly Scenario[] Scenarios =
    [
        new("f-tcp", 6, OtherPort, Unmapped, 443, Outcome.Refused, Outcome.Selection),        // the internet-bound pick refuses…
        new("f-udp", 17, OtherPort, Unmapped, 5353, Outcome.Refused, Outcome.Selection),      // …TCP and UDP alike
        new("f-icmp", 1, 0, PingTarget, 0, Outcome.Refused, Outcome.Selection),               // …and the no-ports path too
        new("f-rule", 6, OtherPort, RuDst, 443, Outcome.Refused, Outcome.RuleAndLan),         // the filter speaks BEFORE the rule gateway
        new("f-app", 6, AppPort, Unmapped, 443, Outcome.App, Outcome.App),                    // the app's gateway bypasses the block
        new("f-lan", 6, OtherPort, LanHost, 445, Outcome.RuleAndLan, Outcome.RuleAndLan),     // an advertised LAN stays with its advertiser
        new("f-dns", 17, OtherPort, Resolver, 53, Outcome.Selection, Outcome.Selection),      // DNS never reaches the filter
        new("f-overlay", 6, OtherPort, OverlayMiss, 443, Outcome.Selection, Outcome.Selection), // overlay space is never the filter's word — it leaves exactly as today
    ];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Filter_Comes_After_The_App_And_Before_The_Rules(bool withFilter)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        var collectors = new Dictionary<Outcome, EgressCollector> { [Outcome.Selection] = new(), [Outcome.RuleAndLan] = new(), [Outcome.App] = new() };
        await using var gwSel = await StartGatewayAsync(fx, [], collectors[Outcome.Selection], cts.Token);
        await using var gwRule = await StartGatewayAsync(fx, ["192.168.50.0/24"], collectors[Outcome.RuleAndLan], cts.Token);
        await using var gwApp = await StartGatewayAsync(fx, [], collectors[Outcome.App], cts.Token);

        using var domains = new IpDomainMap();
        domains.Record("example.ru", [RuDst], 60);
        var policy = new ExitRoutingPolicy(gwSel.NodeIdHex, [new ExitNodeRule("r-ru", "example\\.ru$", gwRule.NodeIdHex)]);

        string? AppHook(FlowKey flow) => flow.SrcPort == AppPort ? gwApp.NodeIdHex : null;

        var asked = new ConcurrentQueue<uint>();
        var refusedPackets = new ConcurrentQueue<byte[]>();
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            DnsServers = [Resolver],
            GatewayCandidatesFor = ip => policy.Candidates(ip is null ? null : domains.DomainsFor(ip)), // the Engine's closure shapes
            RuleGatewaysFor = ip => ip is null ? [] : policy.MatchingRuleGateways(domains.DomainsFor(ip)),
            FlowGatewayFor = AppHook,
            FilterVerdictFor = withFilter ? ip => { asked.Enqueue(LanCidr.ToUInt32(ip)); return true; }
            : null, // "mode all": every internet destination blocks
            FilterRefuse = withFilter ? pkt => refusedPackets.Enqueue(pkt.ToArray()) : null,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 3
            && (client.GetPeers().First(p => p.NodeIdHex == gwRule.NodeIdHex).LanSubnets ?? []).Contains("192.168.50.0/24"), 10_000);

        foreach (var s in Scenarios)
        {
            obsC.Write(Packet(s, client.OverlayIp!));
        }

        var expectedRefused = Scenarios.Count(s => (withFilter ? s.WithFilter : s.WithoutFilter) == Outcome.Refused);
        await WaitUntilAsync(() => client.GetTrafficStats().RefusedFilterBlocked >= expectedRefused
            || refusedPackets.Count >= expectedRefused, 10_000);

        foreach (var s in Scenarios)
        {
            var via = withFilter ? s.WithFilter : s.WithoutFilter;
            switch (via)
            {
                case Outcome.Refused:
                    Assert.True(await WaitForAsync(() => refusedPackets.Any(p => Has(p, s.Marker))), $"{s.Marker} was not handed to the refusal sink");
                    Assert.DoesNotContain(collectors, c => c.Value.Has(s.Marker)); // and it never left through any gateway
                    break;
                default:
                    Assert.True(await collectors[via].WaitForAsync(s.Marker), $"{s.Marker} did not leave through {via}");
                    Assert.DoesNotContain(refusedPackets, p => Has(p, s.Marker));
                    break;
            }
        }

        Assert.Equal(expectedRefused, client.GetTrafficStats().RefusedFilterBlocked);

        if (!withFilter)
        {
            Assert.Empty(asked); // no hook wired: not one consultation, the pick byte-identical to today
            return;
        }

        // The hook judged the internet-bound destinations only — never DNS, never an advertised-LAN address, never overlay space.
        Assert.Contains(LanCidr.ToUInt32(Unmapped), asked);
        Assert.Contains(LanCidr.ToUInt32(RuDst), asked);
        Assert.Contains(LanCidr.ToUInt32(PingTarget), asked);
        Assert.DoesNotContain(LanCidr.ToUInt32(LanHost), asked);
        Assert.DoesNotContain(LanCidr.ToUInt32(Resolver), asked);
        Assert.DoesNotContain(LanCidr.ToUInt32(OverlayMiss), asked);
    }

    [Fact]
    public async Task Filter_Refuses_In_The_LocalEgress_Path_Too_And_A_Local_App_Bypasses()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var collectors = new Dictionary<string, EgressCollector> { ["sel"] = new() };
        await using var gwSel = await StartGatewayAsync(fx, [], collectors["sel"], cts.Token);

        var reflected = new ConcurrentQueue<byte[]>(); // the macOS-style app-mode sink: "local" verdicts land here
        var refusedPackets = new ConcurrentQueue<byte[]>();
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            FlowGatewayFor = flow => flow.SrcPort == AppPort ? "local" : null, // the pinned app leaves through THIS device
            LocalEgress = pkt => reflected.Enqueue(pkt.ToArray()),
            FilterVerdictFor = _ => true, // "mode all"
            FilterRefuse = pkt => refusedPackets.Enqueue(pkt.ToArray()),
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Any(p => p.Gateway), 10_000);

        obsC.Write(Packet(new Scenario("e-local", 6, AppPort, Unmapped, 443, Outcome.App, Outcome.App), client.OverlayIp!));   // the local app BYPASSES the block
        obsC.Write(Packet(new Scenario("e-blocked", 6, OtherPort, Unmapped, 443, Outcome.Refused, Outcome.Selection), client.OverlayIp!));

        Assert.True(await WaitForAsync(() => reflected.Any(p => Has(p, "e-local"))), "the local app's packet was not reflected");
        Assert.True(await WaitForAsync(() => refusedPackets.Any(p => Has(p, "e-blocked"))), "the internet-bound packet was not refused");
        Assert.Equal(1, client.GetTrafficStats().RefusedFilterBlocked);
        Assert.DoesNotContain(reflected, p => Has(p, "e-blocked")); // a refusal never reaches the local-egress sink
        Assert.False(collectors["sel"].Has("e-blocked")); // and neither of the two ever left through the gateway
        Assert.False(collectors["sel"].Has("e-local"));   // the local verdict is a reflection, not an exit
    }

    // ---- helpers (the AppFlowGatewayPickTests harness) --------------------------------------------------------------------

    private static async Task<MeshNode> StartGatewayAsync(MeshServerFixture fx, IReadOnlyList<string> lans, EgressCollector col, CancellationToken ct)
    {
        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        _ = obsGw.RunAsync((pkt, len, _) => { col.Record(pkt.AsSpan(0, len)); return ValueTask.CompletedTask; }, ct);
        var node = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true, LanSubnets = lans });
        await node.StartAsync(ct);
        return node;
    }

    /// <summary>An IPv4 packet from <paramref name="src"/> shaped by the scenario: a TCP (20-byte) / UDP (8-byte) header carrying
    /// both ports, or an ICMP echo header, then the ASCII marker the gateway's collector looks for.</summary>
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
        if (s.Protocol is 6 or 17)
        {
            pkt[20] = (byte)(s.SrcPort >> 8); pkt[21] = (byte)s.SrcPort;
            pkt[22] = (byte)(s.DstPort >> 8); pkt[23] = (byte)s.DstPort;
        }
        else
        {
            pkt[20] = 8;                                                  // ICMP echo request
        }

        marker.CopyTo(pkt, 20 + transport);
        return pkt;
    }

    private static bool Has(byte[] pkt, string marker) => Encoding.ASCII.GetString(pkt).Contains(marker); // Latin-1 style round-trip of an ASCII marker

    private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            await Task.Delay(20);
        }

        return true;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        if (!await WaitForAsync(condition, timeoutMs))
        {
            throw new TimeoutException("condition not met in time");
        }
    }

    /// <summary>Every packet one gateway's TUN saw, kept as Latin-1 text so an ASCII marker is found wherever the headers put it.</summary>
    private sealed class EgressCollector
    {
        private readonly ConcurrentQueue<string> _seen = new();

        public void Record(ReadOnlySpan<byte> pkt) => _seen.Enqueue(Encoding.ASCII.GetString(pkt.ToArray()));

        public bool Has(string marker) => _seen.Any(p => p.Contains(marker));

        public async Task<bool> WaitForAsync(string marker) => await WaitForAsync(() => Has(marker));

        private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs = 10_000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    return false;
                }

                await Task.Delay(20);
            }

            return true;
        }
    }
}
