using System.Collections.Concurrent;
using System.Net;
using System.Text;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan traffic-rules-app-groups, the engine half: <see cref="MeshNode.Options.FlowGatewayFor"/> is asked FIRST in the exit
/// pick for a full tunnel's non-DNS IPv4 TCP/UDP packets. End to end at the mesh level (the IntegrationTests / LanSubnetAccessTests
/// style): three advertised gateways — the Connection-page selection, a domain rule's gateway that also advertises a LAN, and the
/// node an app is pinned to — and a full-tunnel client whose hook answers by source port (what Linux reads back from its SNAT
/// slots). The very same packets run once without the hook and must follow today's order.</summary>
public sealed class AppFlowGatewayPickTests
{
    private static readonly byte[] Psk = Encoding.UTF8.GetBytes("app-flow-psk-0123456789abcdef");

    private const string DeadId = "0000000000000000deadbeef00000000"; // an app gateway that never registers — must fall through
    private const int AppPort = 41001;   // the hook pins this source port's app to gwApp
    private const int DeadPort = 41002;  // …this one's to an offline node
    private const int OtherPort = 41003; // …and has no opinion about this one

    private static readonly IPAddress RuDst = IPAddress.Parse("93.184.216.34");     // observed as example.ru → the rule's gateway
    private static readonly IPAddress Unmapped = IPAddress.Parse("203.0.113.9");    // no rule → the selection
    private static readonly IPAddress LanHost = IPAddress.Parse("192.168.50.7");    // inside the rule gateway's advertised LAN
    private static readonly IPAddress Resolver = IPAddress.Parse("9.9.9.9");        // in Options.DnsServers → a DNS packet
    private static readonly IPAddress PingTarget = IPAddress.Parse("203.0.113.10"); // ICMP — no ports, no flow

    /// <summary>Which gateway a packet must leave through.</summary>
    private enum Gw { Selection, RuleAndLan, App }

    private sealed record Scenario(string Marker, byte Protocol, int SrcPort, IPAddress Dst, int DstPort, Gw WithHook, Gw WithoutHook);

    private static readonly Scenario[] Scenarios =
    [
        new("app-over-rule", 6, AppPort, RuDst, 443, Gw.App, Gw.RuleAndLan),                  // the app's node beats a matching domain rule…
        new("app-over-selection", 17, AppPort, Unmapped, 443, Gw.App, Gw.Selection),          // …and the Connection-page selection
        new("dead-app-rule", 6, DeadPort, RuDst, 443, Gw.RuleAndLan, Gw.RuleAndLan),          // an offline app node: the rule decides…
        new("dead-app-unmapped", 17, DeadPort, Unmapped, 443, Gw.Selection, Gw.Selection),    // …or the selection, exactly as today
        new("no-opinion-rule", 6, OtherPort, RuDst, 443, Gw.RuleAndLan, Gw.RuleAndLan),       // no answer from the host: today's order
        new("no-opinion-unmapped", 6, OtherPort, Unmapped, 443, Gw.Selection, Gw.Selection),
        new("app-to-lan", 6, AppPort, LanHost, 445, Gw.RuleAndLan, Gw.RuleAndLan),            // an advertised LAN stays with its advertiser
        new("app-dns", 17, AppPort, Resolver, 53, Gw.Selection, Gw.Selection),                // DNS never asks the host…
        new("app-icmp", 1, 0, PingTarget, 0, Gw.Selection, Gw.Selection),                     // …nor does a packet without ports
    ];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task App_Gateway_Comes_First_And_Without_A_Hook_The_Pick_Order_Is_Unchanged(bool withHook)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create(Psk);

        var collectors = new Dictionary<Gw, EgressCollector> { [Gw.Selection] = new(), [Gw.RuleAndLan] = new(), [Gw.App] = new() };
        await using var gwSel = await StartGatewayAsync(fx, [], collectors[Gw.Selection], cts.Token);
        await using var gwRule = await StartGatewayAsync(fx, ["192.168.50.0/24"], collectors[Gw.RuleAndLan], cts.Token);
        await using var gwApp = await StartGatewayAsync(fx, [], collectors[Gw.App], cts.Token);

        using var domains = new IpDomainMap();
        domains.Record("example.ru", [RuDst], 60);
        var policy = new ExitRoutingPolicy(gwSel.NodeIdHex, [new ExitNodeRule("r-ru", "example\\.ru$", gwRule.NodeIdHex)]);

        var asked = new ConcurrentQueue<FlowKey>();
        string? Hook(FlowKey flow)
        {
            asked.Enqueue(flow);
            return flow.SrcPort switch { AppPort => gwApp.NodeIdHex, DeadPort => DeadId, _ => null };
        }

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            DnsServers = [Resolver],
            GatewayCandidatesFor = ip => policy.Candidates(ip is null ? null : domains.DomainsFor(ip)), // the Engine's closure shapes
            RuleGatewaysFor = ip => ip is null ? [] : policy.MatchingRuleGateways(domains.DomainsFor(ip)),
            FlowGatewayFor = withHook ? Hook : null,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 3
            && (client.GetPeers().First(p => p.NodeIdHex == gwRule.NodeIdHex).LanSubnets ?? []).Contains("192.168.50.0/24"), 10_000);
        Assert.Equal(gwSel.NodeIdHex, client.ActiveGatewayNodeId); // the state read carries no flow: still the selection

        foreach (var s in Scenarios)
        {
            obsC.Write(Packet(s, client.OverlayIp!));
            var via = withHook ? s.WithHook : s.WithoutHook;
            Assert.True(await collectors[via].WaitForAsync(s.Marker), $"{s.Marker} did not leave through {via}");
        }

        foreach (var s in Scenarios) // one packet, one exit: nothing reached a second gateway
        {
            var via = withHook ? s.WithHook : s.WithoutHook;
            foreach (var (gw, col) in collectors)
            {
                if (gw != via)
                {
                    Assert.False(col.Has(s.Marker), $"{s.Marker} also left through {gw}");
                }
            }
        }

        if (!withHook)
        {
            Assert.Empty(asked);
            return;
        }

        // The host saw the real 5-tuple of the flows it was asked about, and never a DNS or an ICMP packet.
        var self = LanCidr.ToUInt32(client.OverlayIp!);
        Assert.Contains(new FlowKey(6, self, AppPort, LanCidr.ToUInt32(RuDst), 443), asked);
        Assert.Contains(new FlowKey(17, self, DeadPort, LanCidr.ToUInt32(Unmapped), 443), asked);
        Assert.Contains(new FlowKey(6, self, OtherPort, LanCidr.ToUInt32(Unmapped), 443), asked);
        Assert.DoesNotContain(asked, f => f.DstIp == LanCidr.ToUInt32(Resolver));
        Assert.DoesNotContain(asked, f => f.DstIp == LanCidr.ToUInt32(PingTarget));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------------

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

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20);
        }
    }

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
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (Has(marker))
                {
                    return true;
                }

                await Task.Delay(50);
            }

            return false;
        }
    }
}
