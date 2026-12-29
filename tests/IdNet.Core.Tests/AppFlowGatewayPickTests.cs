using System.Net;
using System.Text;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan traffic-rules-app-groups under plan one-routing-table #283, the pick half: the host names the flow's APP and
/// the table's app rows decide — a live row gateway carries the app's traffic, a dead one falls through to the tail like every
/// other row gateway, and with no identity hook on the host the app rows are simply silent (the pick is byte-identical to the
/// app-less order). Table order versus domain rows is pinned by the ExitPickOrderTests; this suite pins the identity seam.</summary>
public sealed class AppFlowGatewayPickTests
{
    private const string DeadId = "0000000000000000deadbeef00000000";
    private const int AppPort = 44001;   // named "messenger" by the identity hook while the hook is wired
    private const int OtherPort = 44003;

    private static readonly IPAddress Dst = IPAddress.Parse("203.0.113.9");
    private static readonly IPAddress Resolver = IPAddress.Parse("9.9.9.9");

    public enum Gw { Preferred, App }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(true, Gw.App)]       // the hook names the app — its row's live gateway takes it
    [InlineData(false, Gw.Preferred)] // no identity on this host — the app row is silent, the tail decides
    public async Task An_App_Row_Routes_Its_Flows_And_Nothing_Else(bool withHook, Gw appTrafficTo)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var collectors = new Dictionary<Gw, EgressCollector> { [Gw.Preferred] = new(), [Gw.App] = new() };
        await using var gwSel = await StartGatewayAsync(fx, collectors[Gw.Preferred], cts.Token);
        await using var gwApp = await StartGatewayAsync(fx, collectors[Gw.App], cts.Token);

        var policy = new RoutePolicy(
        [
            new RouteRule("a-app", true, RouteMatchKind.App, "messenger", RouteActionKind.Gateway, gwApp.NodeIdHex),
            new RouteRule("a-dead", true, RouteMatchKind.App, "ghostly", RouteActionKind.Gateway, DeadId),
        ], @default: null);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            DnsServers = [Resolver],
            RouteFor = policy.Matches,
            RouteDefault = policy.DefaultAsDecision,
            PacketAppFor = withHook ? flow => flow.SrcPort == AppPort ? "messenger" : flow.SrcPort == 44002 ? "ghostly" : null : null,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwSel, gwApp);

        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [Packet("p-app", 6, AppPort, Dst, client.OverlayIp!)], () => collectors[appTrafficTo].Has("p-app")),
            $"the app's packet did not leave through {appTrafficTo}");
        collectors[appTrafficTo == Gw.App ? Gw.Preferred : Gw.App].AssertNo("p-app");

        // A row whose gateway never registered falls through — to the very tail an unmatched packet takes.
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [Packet("p-ghost", 6, 44002, Dst, client.OverlayIp!)], () => collectors[Gw.Preferred].Has("p-ghost")),
            "the dead app row's packet did not fall through to the tail");

        // An un-named flow never reaches an app row either way.
        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [Packet("p-other", 17, OtherPort, Dst, client.OverlayIp!)], () => collectors[Gw.Preferred].Has("p-other")),
            "the plain flow did not take the tail");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task When_The_App_Row_Gateway_Goes_Away_The_Next_Packet_Follows_The_Tail()
    {
        // Liveness is checked per packet: the app's row gateway departing must blackhole nothing.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var collectors = new Dictionary<Gw, EgressCollector> { [Gw.Preferred] = new(), [Gw.App] = new() };
        await using var gwApp = await StartGatewayAsync(fx, collectors[Gw.App], cts.Token);
        await using var gwSel = await StartGatewayAsync(fx, collectors[Gw.Preferred], cts.Token);

        var policy = new RoutePolicy(
            [new RouteRule("a-app", true, RouteMatchKind.App, "messenger", RouteActionKind.Gateway, gwApp.NodeIdHex)],
            @default: null);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            PreferredGatewayNodeId = gwSel.NodeIdHex,
            DnsServers = [Resolver],
            RouteFor = policy.Matches,
            RouteDefault = policy.DefaultAsDecision,
            PacketAppFor = flow => flow.SrcPort == AppPort ? "messenger" : null,
        });
        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, 10_000);
        await MeshEgressTestSupport.WaitRelayReadyAsync(fx, client, gwSel, gwApp);

        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [Packet("first", 6, AppPort, Dst, client.OverlayIp!)], () => collectors[Gw.App].Has("first")),
            "the app's packet did not leave through App");

        await gwApp.DisposeAsync(); // the node's own exit — the server drops it and its gateway advertisement follows
        Assert.True(await WaitFor(() => !client.GetPeers().Any(pp => pp.Gateway && pp.NodeIdHex == gwApp.NodeIdHex)), "the departed gateway is still listed");

        Assert.True(
            await MeshEgressTestSupport.WriteUntilAsync(obsC, [Packet("second", 6, AppPort, Dst, client.OverlayIp!)], () => collectors[Gw.Preferred].Has("second")),
            "the app's traffic blackholed with its gateway gone");
    }

    // ---- helpers (the ExitPickOrderTests harness) -----------------------------------------------------------------------------

    private static async Task<MeshNode> StartGatewayAsync(MeshServerFixture fx, EgressCollector col, CancellationToken ct)
    {
        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        _ = obsGw.RunAsync((pkt, len, _) => { col.Record(pkt.AsSpan(0, len)); return ValueTask.CompletedTask; }, ct);
        var node = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });
        await node.StartAsync(ct);
        return node;
    }

    private static byte[] Packet(string marker, byte protocol, int srcPort, IPAddress dst, IPAddress src)
    {
        var transport = protocol == 6 ? 20 : 8;
        var bytes = Encoding.ASCII.GetBytes(marker);
        var pkt = new byte[20 + transport + bytes.Length];
        pkt[0] = 0x45;
        pkt[2] = (byte)(pkt.Length >> 8); pkt[3] = (byte)pkt.Length;
        pkt[8] = 64;
        pkt[9] = protocol;
        src.GetAddressBytes().CopyTo(pkt, 12);
        dst.GetAddressBytes().CopyTo(pkt, 16);
        pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
        pkt[22] = 0x1b; pkt[23] = 0xbb; // 7115 — a fixed destination port, this test never branches on it
        bytes.CopyTo(pkt, 20 + transport);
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

        public void AssertNo(string marker) => Assert.False(Has(marker), $"{marker} also left through this gateway");

        public async Task<bool> WaitForAsync(string marker) => await WaitFor(() => Has(marker));
    }
}
