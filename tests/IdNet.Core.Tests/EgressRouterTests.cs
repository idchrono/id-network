using System.Net;
using IdNet.Core.Mesh;

namespace IdNet.Tests;

/// <summary>The EgressRouter collaborator's verdicts (#294 slice 5, spec AC: local / block / fragment affinity), driven
/// socket-free through the option hooks: the ONE table answers a full-tunnel packet with a peer, a "leave through this
/// device" reflection or a refusal — and a refusal the flow's APP row gave is remembered under the datagram's reassembly
/// key so its later fragments drop with the first (issue #286). The route decision itself is pure: the active refusal is
/// the caller's separate <c>RefuseFiltered</c> step, counted exactly once per refused packet.</summary>
public sealed class EgressRouterTests
{
    private static MeshNodeContext MakeCtx(MeshNode.Options opt) => new() { Opt = opt };

    private static EgressRouter MakeRouter(MeshNode.Options opt) =>
        new(MakeCtx(opt), new PeerDirectory(MakeCtx(opt), () => ("100.64.0.2", "100.64.0.0/16"), null, null, () => TimeSpan.FromSeconds(60)));

    /// <summary>A minimal IPv4 packet: version/IHL, the reassembly fields (id, MF, offset), protocol and destination —
    /// checksums are irrelevant on these paths (nothing verifies them before the pick).</summary>
    private static byte[] Packet(ushort id, bool moreFragments, ushort offset, byte protocol, string dst, byte[]? transportHeader = null)
    {
        var pkt = new byte[20 + (transportHeader?.Length ?? 0)];
        pkt[0] = 0x45;                                                                                   // IPv4, IHL 5
        pkt[4] = (byte)(id >> 8);                                                                        // pkt[4..5]   identification
        pkt[5] = (byte)id;
        pkt[6] = (byte)((moreFragments ? 0x20 : 0) | (offset >> 8));                                     // pkt[6..7]   flags + fragment offset
        pkt[7] = (byte)offset;
        pkt[9] = protocol;                                                                                // 17 = UDP
        Array.Copy(IPAddress.Parse("100.64.0.5").GetAddressBytes(), 0, pkt, 12, 4);                      // src: our overlay IP
        Array.Copy(IPAddress.Parse(dst).GetAddressBytes(), 0, pkt, 16, 4);                               // dst
        transportHeader?.CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    private static byte[] UdpHeader(ushort src, ushort dst) => [(byte)(src >> 8), (byte)src, (byte)(dst >> 8), (byte)dst, 0, 8, 0, 0];

    /// <summary>A minimal IPv6 packet (spec #639): the fixed 40-byte header — version nibble 6, the protocol in the
    /// fixed header's next-header slot, the destination at <c>IpV6.Destination</c>'s offset 24. The pick reads the
    /// destination the caller already demuxed (MeshNode.OnTunPacketAsync), so the header carries nothing else.</summary>
    private static byte[] Packet6(string dst)
    {
        var pkt = new byte[40];
        pkt[0] = 0x60;                        // version 6
        pkt[6] = 17;                         // next header: UDP
        Array.Copy(IPAddress.Parse(dst).GetAddressBytes(), 0, pkt, 24, 16); // dst
        return pkt;
    }

    private static readonly byte[] WholeDatagram = Packet(1, moreFragments: false, 0, 17, "203.0.113.7", UdpHeader(41000, 443));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Route_DefaultLocal_With_A_Sink_Is_A_Reflection_Verdict_Not_A_Peer()
    {
        var reflected = new List<byte[]>();
        var refusals = 0;
        var router = MakeRouter(new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2),
            RouteDefault: () => new RouteDecision(RouteActionKind.Local, null, null),
            LocalEgress: pkt => reflected.Add(pkt.ToArray()),
            RouteRefuse: _ => refusals++));

        // Plan local-exit-node under plan macos-app-groups: Default = local while the reflection sink is wired — the packet
        // leaves through THIS device: a verdict (no peer), counted by the caller as reflected, never a refusal.
        var pkt = WholeDatagram;
        var peer = router.Route(pkt, IPAddress.Parse("203.0.113.7"), dns: false, out var reflect, out var refused);

        Assert.Null(peer);
        Assert.True(reflect);
        Assert.False(refused);
        router.Reflect(pkt);
        var delivered = Assert.Single(reflected);
        Assert.Equal(pkt, delivered);
        Assert.Equal(0, refusals);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Route_BlockRow_Refuses_And_RefuseFiltered_Actively_Refuses_Exactly_Once()
    {
        var refusals = 0;
        byte[]? refusedPacket = null;
        var router = MakeRouter(new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2),
            RouteFor: _ => [new RouteDecision(RouteActionKind.Block, null, 0)],
            RouteRefuse: pkt => { refusals++; refusedPacket = pkt.ToArray(); }));

        // Plan one-routing-table #283: a block row answers refused = true and no peer — the ROUTE itself is pure; the
        // orchestrator's RefuseFiltered (like OnTunPacketAsync does) is what synthesizes the active refusal.
        var peer = router.Route(WholeDatagram, IPAddress.Parse("203.0.113.7"), dns: false, out var reflect, out var refused);

        Assert.Null(peer);
        Assert.False(reflect);
        Assert.True(refused);
        Assert.Equal(0, refusals); // routing alone refuses nothing actively

        router.RefuseFiltered(WholeDatagram);
        Assert.Equal(1, refusals); // the counted active refusal: RST / ICMP synthesized once, the packet never leaves
        Assert.Equal(WholeDatagram, refusedPacket);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Route_AppRowRefused_FirstFragment_Drops_The_Later_Fragments_Silently()
    {
        var refusals = 0;
        var router = MakeRouter(new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2),
            PacketAppFor: _ => "com.example.app", // the host names every flow's app — the app row below answers only for named flows
            RouteFor: q => q.App is null ? [] : [new RouteDecision(RouteActionKind.Block, null, 0)],
            LocalEgress: _ => { },
            RouteRefuse: _ => refusals++));

        // Issue #286: the datagram's FIRST fragment carries the ports, the app row refuses it — the refusal is remembered
        // under the datagram's reassembly key, not just answered.
        var firstFragment = Packet(42, moreFragments: true, 0, 17, "203.0.113.7", UdpHeader(41000, 443));
        var peer = router.Route(firstFragment, IPAddress.Parse("203.0.113.7"), dns: false, out var reflect, out var refused);
        Assert.Null(peer);
        Assert.False(reflect);
        Assert.True(refused);
        router.RefuseFiltered(firstFragment); // the first fragment got its RST / ICMP admin-prohibited…
        Assert.Equal(1, refusals);
        Assert.Equal(1, router.FragmentAffinityCount); // …and the verdict pins the datagram

        // A LATER fragment names the same datagram but carries no ports: it follows the remembered refusal — no peer, no
        // reflection, no refusal of its own (the first already answered), and no second active refusal.
        var laterFragment = Packet(42, moreFragments: false, 1, 17, "203.0.113.7");
        peer = router.Route(laterFragment, IPAddress.Parse("203.0.113.7"), dns: false, out reflect, out refused);
        Assert.Null(peer);
        Assert.False(reflect);
        Assert.False(refused); // silent drop — the block row cannot be re-consulted without the flow
        Assert.Equal(1, refusals); // and no RefuseFiltered call for it: the count stays at the first fragment's one refusal
    }

    // ---- spec #639: the family-aware IsOverlayDestination — the v6 cells mirroring the v4 pattern above ----------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Route_V6_Overlay_Destination_Is_Not_Refused_By_A_Block_Row()
    {
        var refusals = 0;
        var router = MakeRouter(new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2),
            RouteFor: _ => [new RouteDecision(RouteActionKind.Block, null, 0)],
            RouteRefuse: _ => refusals++));

        // The mesh's v6 space (a member's /128 inside the network's /48, itself inside fc00::/7) keeps its no-peer
        // mesh path against a block row — never a refusal (the v4 twin is Route_BlockRow_Refuses_…).
        const string MeshV6 = "fd6a:f42c:9107::9";
        var peer = router.Route(Packet6(MeshV6), IPAddress.Parse(MeshV6), dns: false, out var reflect, out var refused);
        Assert.Null(peer);
        Assert.False(reflect);
        Assert.False(refused); // the block row may not apply to mesh v6 space
        Assert.Equal(0, refusals);

        // …while a v6 GLOBAL destination is ordinary internet traffic: the same row refuses it — the guard is
        // family-aware, not "v6 is never refused".
        const string GlobalV6 = "2001:db8::1";
        peer = router.Route(Packet6(GlobalV6), IPAddress.Parse(GlobalV6), dns: false, out reflect, out refused);
        Assert.Null(peer);
        Assert.True(refused);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Route_V6_Overlay_Destination_Is_Not_Refused_By_A_Block_Default()
    {
        var router = MakeRouter(new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2),
            RouteDefault: () => new RouteDecision(RouteActionKind.Block, null, null)));

        // The tail's block default (Default=block) carries the same family-aware guard: mesh v6 space keeps its
        // excepted no-peer path, a v6 global destination is refused — the v4 default's e2e twin is
        // InternetFilterPickTests.A_Block_Default_Refuses_At_The_Tail_….
        const string MeshV6 = "fd6a:f42c:9107::9";
        var peer = router.Route(Packet6(MeshV6), IPAddress.Parse(MeshV6), dns: false, out var reflect, out var refused);
        Assert.Null(peer);
        Assert.False(reflect);
        Assert.False(refused); // the block default may not apply to mesh v6 space

        const string GlobalV6 = "2001:db8::1";
        peer = router.Route(Packet6(GlobalV6), IPAddress.Parse(GlobalV6), dns: false, out reflect, out refused);
        Assert.Null(peer);
        Assert.True(refused); // a v6 global destination is ordinary internet traffic — the default refuses it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Route_V6_Overlay_Destination_Is_Never_Reflected_Even_With_A_Sink_Wired()
    {
        var reflected = new List<byte[]>();
        var refusals = 0;
        var router = MakeRouter(new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2),
            RouteDefault: () => new RouteDecision(RouteActionKind.Local, null, null),
            LocalEgress: pkt => reflected.Add(pkt.ToArray()),
            RouteRefuse: _ => refusals++));

        // The local-egress walk's overlay guard is family-aware: a mesh v6 destination takes the plain walk (exit
        // selection — its dead-peer drop is the mesh path's own), never the "leave through this device" reflection
        // the v4 internet destination takes (Route_DefaultLocal_With_A_Sink_… pins the v4 verdict).
        const string MeshV6 = "fd6a:f42c:9107::9";
        var pkt = Packet6(MeshV6);
        var peer = router.Route(pkt, IPAddress.Parse(MeshV6), dns: false, out var reflect, out var refused);
        Assert.Null(peer);
        Assert.False(reflect); // mesh v6 space is never a reflection target
        Assert.False(refused);
        Assert.Equal(0, refusals);
        Assert.Empty(reflected); // the pick handed nothing to the sink — the caller reflects only on a reflect verdict
    }
}
