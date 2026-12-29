using System.Net;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>The domain-rules egress half of the end-to-end IntegrationTests (plan exit-node-domain-rules + one-routing-table
/// #283 + rules-override-gateway-pick), moved to IdNet.Client.Core.Tests by spec #621: these two tests close over an
/// <c>IpDomainMap</c> (IdNet.Client.Core) in the full-tunnel client's routing hooks, and this project carries no server
/// stack — the relay-side integration tests stay in IdNet.Server.Tests. The mesh fixture, loopback TUN and egress support
/// are Core-only (tests/Testing), so the harness rides along unchanged.</summary>
public class IntegrationTests
{
    /// <summary>A minimal IPv4 header (enough for MeshNode to read the destination) carrying a payload.</summary>
    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5 (no options)
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    /// <summary>Collects the FakeIpv4 payload markers a gateway's TUN sees — per-gateway egress accounting for the
    /// exit-routing tests (plan exit-node-domain-rules).</summary>
    private sealed class EgressCollector
    {
        private readonly object _gate = new();
        private readonly List<string> _markers = [];

        public void Record(string marker)
        {
            lock (_gate)
            {
                _markers.Add(marker);
            }
        }
        public bool Has(string marker)
        {
            lock (_gate)
            {
                return _markers.Contains(marker);
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Per_Domain_Rules_Steer_Full_Tunnel_Egress_To_Matching_Gateways()
    {
        // Plan exit-node-domain-rules under plan one-routing-table #283, end to end at the mesh level: two advertised
        // gateways + a full-tunnel client whose ONE hook closes over a RoutePolicy and a pre-populated IP→domain map (what
        // the local forwarding resolver feeds in production). Mapped traffic must leave through the row's gateway; unmapped
        // and dead-row-gateway traffic falls through the tail to the default.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        static async Task<(MeshNode Node, ITun Obs, EgressCollector Col)> StartGatewayAsync(MeshServerFixture f, CancellationToken ct)
        {
            var (tunGw, obsGw) = LoopbackTun.CreatePair();
            var col = new EgressCollector();
            _ = obsGw.RunAsync((pkt, len, _) => { col.Record(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, Math.Max(0, len - 20)))); return ValueTask.CompletedTask; }, ct); // the FakeIpv4 payload marker
            var node = f.Node(tunGw, with: o => o with { AdvertiseGateway = true });
            await node.StartAsync(ct);
            return (node, obsGw, col);
        }

        var (gw1, _, col1) = await StartGatewayAsync(fx, cts.Token); // the default exit
        var (gw2, _, col2) = await StartGatewayAsync(fx, cts.Token); // where *.ru should leave

        const string DeadId = "0000000000000000deadbeef00000000"; // a rule gateway that never registers — must fall through
        var domains = new IdNet.Client.Tunnel.IpDomainMap();
        domains.Record("example.ru", [IPAddress.Parse("93.184.216.34")], 60);   // mapped to the RU domain...
        domains.Record("dead.example", [IPAddress.Parse("93.184.216.35")], 60); // ...and one whose rule names a dead gateway

        var policy = new IdNet.Core.Mesh.RoutePolicy(
            [new IdNet.Core.Mesh.RouteRule("r-dead", true, IdNet.Core.Mesh.RouteMatchKind.Domain, "dead\\.example$", IdNet.Core.Mesh.RouteActionKind.Gateway, DeadId),   // first in table order — but its gateway is gone
             new IdNet.Core.Mesh.RouteRule("r-ru", true, IdNet.Core.Mesh.RouteMatchKind.Domain, "example\\.ru$", IdNet.Core.Mesh.RouteActionKind.Gateway, gw2.NodeIdHex)],
            @default: gw1.NodeIdHex);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            RouteFor = policy.Matches, // the Engine's closure shape — the ONE hook
            RouteDefault = policy.DefaultAsDecision,
            DomainsFor = ip => domains.DomainsFor(ip),
        });

        await client.StartAsync(cts.Token);
        // Both gateways must be in the client's directory before any pick can resolve them, and the relay must know every
        // endpoint before a packet can ride it; each packet is then rewritten until its marker lands (MeshEgressTestSupport:
        // a lost handshake or datagram under CI load is a delivery hiccup, not a routing verdict).
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, timeoutMs: 20_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gw1, gw2);

        Assert.True( // rule r-ru -> gw2, NOT the default
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [FakeIpv4(IPAddress.Parse("93.184.216.34"), "mapped-ru", src: client.OverlayIp)], () => col2.Has("mapped-ru")),
            "mapped-ru did not leave through the r-ru gateway");

        Assert.True( // r-dead's gateway is gone -> falls through to the default gw1
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [FakeIpv4(IPAddress.Parse("93.184.216.35"), "dead-rule", src: client.OverlayIp)], () => col1.Has("dead-rule")),
            "dead-rule did not fall through to the default gateway");

        Assert.True( // no rule matches at all -> the default gw1
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [FakeIpv4(IPAddress.Parse("203.0.113.9"), "unmapped", src: client.OverlayIp)], () => col1.Has("unmapped")),
            "unmapped did not fall through to the default gateway");

        // And none of it leaked to the wrong gateway:
        Assert.False(col2.Has("dead-rule"));
        Assert.False(col2.Has("unmapped"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Matched_Rules_Outrank_The_Selected_Gateway_And_Unmatched_Traffic_Follows_It()
    {
        // Plan rules-override-gateway-pick: with a real node selected (gw1), a mapped destination whose rule names gw2 still
        // leaves through gw2; a dead rule gateway and unmapped traffic fall to the selection — never to the policy default gw3.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();

        static async Task<(MeshNode Node, EgressCollector Col)> StartGatewayAsync(MeshServerFixture f, CancellationToken ct)
        {
            var (tunGw, obsGw) = LoopbackTun.CreatePair();
            var col = new EgressCollector();
            _ = obsGw.RunAsync((pkt, len, _) => { col.Record(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, Math.Max(0, len - 20)))); return ValueTask.CompletedTask; }, ct);
            var node = f.Node(tunGw, with: o => o with { AdvertiseGateway = true });
            await node.StartAsync(ct);
            return (node, col);
        }

        var (gw1, col1) = await StartGatewayAsync(fx, cts.Token); // the Connection-page selection
        var (gw2, col2) = await StartGatewayAsync(fx, cts.Token); // the .ru rule's gateway
        var (gw3, col3) = await StartGatewayAsync(fx, cts.Token); // the persisted default — outranked by the selection

        const string DeadId = "0000000000000000deadbeef00000000";
        var domains = new IdNet.Client.Tunnel.IpDomainMap();
        domains.Record("example.ru", [IPAddress.Parse("93.184.216.34")], 60);
        domains.Record("dead.example", [IPAddress.Parse("93.184.216.35")], 60);
        domains.Record("local.example", [IPAddress.Parse("93.184.216.36")], 60);

        var policy = new IdNet.Core.Mesh.RoutePolicy(
            [new IdNet.Core.Mesh.RouteRule("r-dead", true, IdNet.Core.Mesh.RouteMatchKind.Domain, "dead\\.example$", IdNet.Core.Mesh.RouteActionKind.Gateway, DeadId),
             new IdNet.Core.Mesh.RouteRule("r-ru", true, IdNet.Core.Mesh.RouteMatchKind.Domain, "example\\.ru$", IdNet.Core.Mesh.RouteActionKind.Gateway, gw2.NodeIdHex),
             new IdNet.Core.Mesh.RouteRule("r-local", true, IdNet.Core.Mesh.RouteMatchKind.Domain, "local\\.example$", IdNet.Core.Mesh.RouteActionKind.Local)],
            @default: gw3.NodeIdHex);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gw1.NodeIdHex,
            RouteFor = policy.Matches, // the Engine's closure shape — the ONE hook
            RouteDefault = policy.DefaultAsDecision,
            DomainsFor = ip => domains.DomainsFor(ip),
        });

        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 3, timeoutMs: 20_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gw1, gw2, gw3); // then every packet below is rewritten until its marker lands
        Assert.Equal(gw1.NodeIdHex, client.ActiveGatewayNodeId); // the state read (no destination) still reports the selection

        Task<bool> LeavesThroughAsync(EgressCollector col, IPAddress dst, string marker) =>
            MeshEgressTestSupport.WriteUntilAsync(obsC, [FakeIpv4(dst, marker, src: client.OverlayIp)], () => col.Has(marker));

        Assert.True(await LeavesThroughAsync(col2, IPAddress.Parse("93.184.216.34"), "mapped-ru"), "mapped-ru: the rule's gw2 must beat the selection");
        Assert.True(await LeavesThroughAsync(col1, IPAddress.Parse("93.184.216.35"), "dead-rule"), "dead-rule: a dead rule gateway falls to the selection");
        Assert.True(await LeavesThroughAsync(col1, IPAddress.Parse("93.184.216.36"), "stray-local"), "stray-local: \"local\" never advertises (stray packet) — the selection carries it");
        Assert.True(await LeavesThroughAsync(col1, IPAddress.Parse("203.0.113.9"), "unmapped"), "unmapped: no rule at all — the selection carries it");

        Assert.False(col1.Has("mapped-ru"));
        foreach (var m in new[] { "mapped-ru", "dead-rule", "stray-local", "unmapped" })
        {
            Assert.False(col3.Has(m)); // the default never wins over a live selection
        }
    }
}
