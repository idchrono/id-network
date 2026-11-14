using System.Net;
using System.Text;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Issue #180, AC5: the exit pick with the advertised-subnet longest-prefix step gone — the order is exactly
/// app-pin → (matched domain rule) → preferred selection → domain-rule candidates → anchor → first. End to end at the
/// mesh level (the AppFlowGatewayPickTests harness): three gateway nodes, a full-tunnel client with a hook, and a
/// destination that used to sit inside a dead advertiser's LAN — now an ordinary address that follows the same order
/// (nothing an advertiser could influence remains on the wire or in the pick).</summary>
public sealed class ExitPickOrderTests
{
    private const string DeadId = "0000000000000000deadbeef00000000"; // a rule gateway that never registers — must fall through
    private const int AppPort = 43001;   // the hook pins this source port's app to gwApp
    private const int OtherPort = 43003; // …and has no opinion about this one

    private static readonly IPAddress RuDst = IPAddress.Parse("93.184.216.34");   // observed as example.ru → the rule's gateway
    private static readonly IPAddress Unmapped = IPAddress.Parse("203.0.113.9");  // no rule → the preferred selection
    private static readonly IPAddress LanHost = IPAddress.Parse("192.168.50.7");  // the former advertised-LAN address: an ordinary destination now
    private static readonly IPAddress DeadDst = IPAddress.Parse("203.0.113.77");  // observed as dead.ru → a rule whose gateway is offline
    private static readonly IPAddress Resolver = IPAddress.Parse("9.9.9.9");      // in Options.DnsServers → a DNS packet (never sent)

    /// <summary>Which gateway a packet must leave through.</summary>
    private enum Gw { Preferred, Rule, App }

    private sealed record Scenario(string Marker, byte Protocol, int SrcPort, IPAddress Dst, int DstPort, Gw WithHook, Gw WithoutHook);

    private static readonly Scenario[] Scenarios =
    [
        new("pin-over-rule", 6, AppPort, RuDst, 443, Gw.App, Gw.Rule),                                // the app pin outranks the matched rule…
        new("pin-over-preferred", 17, AppPort, LanHost, 445, Gw.App, Gw.Preferred),                   // …and the selection — a former LAN address is a plain destination: no advertiser claims it anymore
        new("rule-over-preferred", 6, OtherPort, RuDst, 443, Gw.Rule, Gw.Rule),                       // a matched rule beats the selection
        new("unmapped-to-preferred", 17, OtherPort, Unmapped, 443, Gw.Preferred, Gw.Preferred),       // no rule → the preferred selection
        new("dead-rule-to-preferred", 6, OtherPort, DeadDst, 443, Gw.Preferred, Gw.Preferred),        // a rule whose gateway is gone falls through — nothing else intercepts
    ];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_Pick_Order_Is_App_Pin_Then_Rules_Then_The_Preferred_Selection(bool withHook)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        var collectors = new Dictionary<Gw, EgressCollector> { [Gw.Preferred] = new(), [Gw.Rule] = new(), [Gw.App] = new() };
        await using var gwSel = await StartGatewayAsync(fx, collectors[Gw.Preferred], cts.Token);
        await using var gwRule = await StartGatewayAsync(fx, collectors[Gw.Rule], cts.Token);
        await using var gwApp = await StartGatewayAsync(fx, collectors[Gw.App], cts.Token);

        using var domains = new IpDomainMap();
        domains.Record("example.ru", [RuDst], 60);
        domains.Record("dead.ru", [DeadDst], 60);
        var policy = new ExitRoutingPolicy(gwSel.NodeIdHex,
        [
            new ExitNodeRule("r-ru", "example\\.ru$", gwRule.NodeIdHex),
            new ExitNodeRule("r-dead", "dead\\.ru$", DeadId), // its gateway never registers — the pick must fall through
        ]);

        string? Hook(FlowKey flow) => flow.SrcPort == AppPort ? gwApp.NodeIdHex : null;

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
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 3, 10_000);
        Assert.Equal(gwSel.NodeIdHex, client.ActiveGatewayNodeId); // the state read carries no flow: still the selection

        foreach (var s in Scenarios)
        {
            obsC.Write(Packet(s, client.OverlayIp!));
            var via = withHook ? s.WithHook : s.WithoutHook;
            Assert.True(await collectors[via].WaitForAsync(s.Marker), $"{s.Marker} did not leave through {via}");
        }

        foreach (var s in Scenarios) // one packet, one exit: nothing reached a second gateway — no hidden step diverted it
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
    }

    [Fact]
    public async Task Without_A_Preferred_Selection_The_Candidates_Decide_And_A_Former_Advertised_Address_Is_Ordinary()
    {
        // No preference: the candidates step answers for BOTH an unmapped address and the address that once sat inside an
        // advertised LAN — identical destinations, identical gateway. A "dead advertiser" cannot even be expressed anymore.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var collectors = new Dictionary<string, EgressCollector> { ["cand"] = new(), ["other"] = new() };
        await using var gwCand = await StartGatewayAsync(fx, collectors["cand"], cts.Token);
        await using var gwOther = await StartGatewayAsync(fx, collectors["other"], cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            DnsServers = [Resolver],
            GatewayCandidatesFor = ip => ip is not null && (ip.Equals(Unmapped) || ip.Equals(LanHost)) ? [gwCand.NodeIdHex] : null,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, 10_000);

        foreach (var (marker, dst) in new[] { ("cand-unmapped", Unmapped), ("cand-former-lan", LanHost) })
        {
            obsC.Write(Packet(new Scenario(marker, 6, OtherPort, dst, 443, Gw.App, Gw.App), client.OverlayIp!));
            Assert.True(await collectors["cand"].WaitForAsync(marker), $"{marker} did not leave through the candidate gateway");
            Assert.False(collectors["other"].Has(marker), $"{marker} also left through the other gateway");
        }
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
