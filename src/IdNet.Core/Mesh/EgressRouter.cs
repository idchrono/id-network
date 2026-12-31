using System.Net;
using IdNet.Core.Protocol;

namespace IdNet.Core.Mesh;

/// <summary>The egress decision cluster (plan one-routing-table #283, with plans traffic-rules-app-groups and
/// macos-app-groups on top): the ONE routing walk that turns an internet-bound packet into a verdict — an advertised
/// gateway, a "leave through this device" reflection, a block refusal — plus the verdict's runtime state: the
/// app-steered first fragments' reassembly-key affinity and the live local-egress sink. It consults the ONE table
/// through the option hooks and the node facts through <see cref="PeerDirectory"/>; it never touches sessions, sockets
/// or the control plane. The MeshNode façade keeps the packet path: the stats counting around the verdict and the
/// actual send.</summary>
internal sealed class EgressRouter
{
    private readonly MeshNodeContext _ctx;
    private readonly PeerDirectory _dir; // the node facts the walk reads: advertised gateways, the anchor and the preferred selection

    /// <summary>The remembered verdict of a first fragment whose app row refused (<see cref="FragmentAffinity"/>, plan
    /// one-routing-table #283's follow-up issue #286): the later fragments of that datagram are silently dropped — no peer,
    /// no reflection, no refusal answer of their own (the first fragment already got the RST / ICMP admin-prohibited).
    /// Like <see cref="MeshNode.LocalGatewayId"/> this is a verdict, not a node — never confused, node ids are hex.</summary>
    internal const string RefusedVerdictId = "refused";

    internal EgressRouter(MeshNodeContext ctx, PeerDirectory dir)
    {
        _ctx = ctx; _dir = dir;
        _fragmentAffinity = ctx.Opt.PacketAppFor is null && ctx.Opt.KernelRouteFor is null && ctx.Opt.LocalEgress is null ? null : new FragmentAffinity(); // plan traffic-rules-app-groups under plan one-routing-table #283: only a flow-hooked or reflecting node routes a fragment by app
        _localEgress = ctx.Opt.LocalEgress;
    }

    /// <summary>The first fragments the flow hook routed, remembered for their datagram's later fragments (plan traffic-rules-app-groups);
    /// null without a hook — such a node never allocates it.</summary>
    private FragmentAffinity? _fragmentAffinity; // plan macos-app-groups: also allocated by the first non-null LocalEgress set after construction

    /// <summary>The live <see cref="MeshNode.Options.LocalEgress"/> sink (plan macos-app-groups): seeded from the options, replaced by
    /// <see cref="LocalEgress"/>. Read once per full-tunnel packet.</summary>
    private Action<ReadOnlySpan<byte>>? _localEgress;

    /// <summary>Test hook — datagrams the fragment affinity remembers right now; null when the node has no flow hook (no table at all).</summary>
    internal int? FragmentAffinityCount => _fragmentAffinity?.Count;

    /// <summary>The "leave through this device" sink, live (plan macos-app-groups): starts as <see cref="MeshNode.Options.LocalEgress"/> and may be
    /// wired or cleared at any time — the macOS app mode wires it only once its pf reflection block is installed, which needs the overlay
    /// IP the node learns at registration, long after the options were fixed. Same contract as the option: null = a <c>local</c> verdict
    /// falls through to today's pick order; non-null = such a packet is handed to the sink. Wiring a sink on a node built without a flow
    /// hook allocates its fragment table on the spot.</summary>
    internal Action<ReadOnlySpan<byte>>? LocalEgress
    {
        get => Volatile.Read(ref _localEgress);
        set
        {
            if (value is not null && Volatile.Read(ref _fragmentAffinity) is null)
            {
                Interlocked.CompareExchange(ref _fragmentAffinity, new FragmentAffinity(), null);
            }

            Volatile.Write(ref _localEgress, value);
        }
    }

    /// <summary>The full-tunnel pick the packet path takes (plan #294): the dispatch <c>OnTunPacketAsync</c> performed — while a
    /// <see cref="LocalEgress"/> sink is wired a non-DNS packet takes the egress pick, whose <paramref name="reflect"/> verdict
    /// the caller counts and hands to <see cref="Reflect"/> along with the <paramref name="egress"/> sink captured here; else a
    /// flow-hooked node walks with the packet's flow, a plain node without one. A <paramref name="refused"/> answer the caller
    /// refuses actively (the one table's block rows; DNS never refuses). Null with both flags false is the walk's own no-route
    /// answer, counted by the caller.</summary>
    internal Peer? Route(ReadOnlySpan<byte> pkt, IPAddress ip, bool dns, out bool reflect, out bool refused) =>
        Route(pkt, ip, dns, out reflect, out refused, out _);

    /// <summary><see cref="Route(ReadOnlySpan{byte}, IPAddress, bool, out bool, out bool)"/> with the sink captured: the live
    /// <see cref="LocalEgress"/> is read <b>once</b> here — the same delegate both produced the verdict and must deliver a
    /// reflected packet through <see cref="Reflect"/>, as HEAD's packet path did — and handed out as <paramref name="egress"/>.</summary>
    internal Peer? Route(ReadOnlySpan<byte> pkt, IPAddress ip, bool dns, out bool reflect, out bool refused, out Action<ReadOnlySpan<byte>>? egress)
    {
        egress = Volatile.Read(ref _localEgress);
        if (egress is not null && !dns)
        {
            return PickEgressPeer(pkt, ip, out reflect, out refused);
        }

        reflect = false;
        return (_ctx.Opt.PacketAppFor is not null || _ctx.Opt.KernelRouteFor is not null) && !dns
            ? PickFlowExitPeer(pkt, ip, out refused)
            : PickExitPeer(ip, null, dns, out refused); // the ONE table's rows for this destination (plan one-routing-table #283), when any exist
    }

    /// <summary>Hand a packet whose verdict was <c>local</c> to the reflection sink (the caller counts it in stats).
    /// Only meaningful directly after a <see cref="Route"/> that answered <c>reflect</c>; pass that call's captured
    /// <paramref name="egress"/> so verdict and delivery ride the same delegate. Without a capture this reads the live
    /// sink — null only if it was concurrently cleared after the verdict, then the packet drops, as a sink wired out means it always did.</summary>
    internal void Reflect(ReadOnlySpan<byte> pkt, Action<ReadOnlySpan<byte>>? egress = null) => (egress ?? Volatile.Read(ref _localEgress))?.Invoke(pkt);

    /// <summary>The pick with the unchanged order — for callers a refusal cannot apply to (state reads) or that simply
    /// delegate a refused packet onward; the packet path in <c>OnTunPacketAsync</c> takes the out-refused overload.</summary>
    internal Peer? PickExitPeer(IPAddress? destinationIp = null, FlowKey? flow = null) => PickExitPeer(destinationIp, flow, false, out _);

    /// <summary>The ONE routing walk for internet-bound traffic (plan one-routing-table #283): where the kernel already decided
    /// this flow (<see cref="MeshNode.Options.KernelRouteFor"/> — Linux read back from the app session's SNAT slot, the table applied
    /// upstream), that live node leads. Then the rows (<see cref="MeshNode.Options.RouteFor"/> asked with this packet's destination, its
    /// flow's app where the host names one, and the session's observed domains, in table order): first live <c>gateway</c> wins;
    /// a <c>block</c> answers <paramref name="refused"/> = true and no peer (DNS packets never refuse, and an overlay-space
    /// destination is the mesh path's own decision — its dead peer is a no-peer drop, not a refusal); a <c>local</c> row falls
    /// through here — where it leaves is decided below the tunnel (the kernel carve, the router), not by this pick. Then the tail
    /// (<see cref="TailPeer"/>). A dead row gateway falls through to the next row, then to the tail — a departed node never
    /// blackholes its domains. Without a table hook the answer is exactly the tail, byte-identical to the pre-table node.
    /// <paramref name="recorder"/> (spec #300, route trace) observes the walk step by step — null on the packet path, where
    /// no step is described and nothing is allocated; <see cref="Explain"/> passes one.</summary>
    internal Peer? PickExitPeer(IPAddress? destinationIp, FlowKey? flow, bool dns, out bool refused, IRouteWalkRecorder? recorder = null)
    {
        refused = false;
        if (flow is { } kf && KernelPeer(kf) is { } kernel)
        {
            recorder?.Tail(RouteExplanation.SourceKernel, kernel.NodeIdHex, RouteWalkOutcome.Chosen(kernel.NodeIdHex));
            return kernel; // the kernel applied the table to this flow already — its node leads the walk
        }

        foreach (var d in RowsFor(destinationIp, dns ? null : flow))
        {
            if (d.Kind == RouteActionKind.Gateway && TryGetAdvertisedGateway(d.NodeId!, out var p))
            {
                recorder?.Row(d, RouteWalkOutcome.Chosen(p!.NodeIdHex));
                return p;
            }

            if (d.Kind == RouteActionKind.Block && !dns && !IsOverlayDestination(destinationIp))
            {
                recorder?.Row(d, RouteWalkOutcome.Refused);
                refused = true;
                return null;
            }

            recorder?.Row(d, d.Kind switch // a row this walk passes over: a dead gateway, a block it may not apply, a local row (the kernel's / the router's business)
            {
                RouteActionKind.Gateway => RouteWalkOutcome.SkippedOffline,
                RouteActionKind.Block => RouteWalkOutcome.BlockNotApplied,
                RouteActionKind.Local => RouteWalkOutcome.BelowTunnel,
                _ => RouteWalkOutcome.AutoFallsThrough,
            });
        }

        return TailPeer(destinationIp, dns, sinkWired: false, out refused, out _, recorder);
    }

    /// <summary>The prediction for a data packet to <paramref name="ip"/> that no app names (spec #300, route trace): the
    /// dispatch <see cref="Route(ReadOnlySpan{byte}, IPAddress, bool, out bool, out bool)"/> takes for such a packet — the
    /// local-egress walk while a sink is wired (non-DNS, outside the overlay space), the plain walk otherwise — run with
    /// <paramref name="recorder"/>. Side-effect free: no stats, no fragment affinity, no refusal sent.</summary>
    internal RouteExplanation Explain(IPAddress ip, bool dns, RouteTraceRecorder recorder)
    {
        if (!dns && !IpV4.IsOverlaySpace(ip) && Volatile.Read(ref _localEgress) is not null)
        {
            var egressPeer = RowEgress(ip, flow: null, out var local, out var egressRefused, recorder);
            return recorder.Explain(egressPeer, local, egressRefused);
        }

        var peer = PickExitPeer(ip, null, dns, out var refused, recorder);
        return recorder.Explain(peer, reflect: false, refused);
    }

    /// <summary>The one policy consultation (plan one-routing-table #283): the rows matching this packet, in table order —
    /// destination, the flow's app where the host names one (<see cref="MeshNode.Options.PacketAppFor"/>), the session's observed
    /// domains (<see cref="MeshNode.Options.DomainsFor"/>). Null hook or null destination (the state read) = no rows consulted.</summary>
    private IReadOnlyList<RouteDecision> RowsFor(IPAddress? ip, FlowKey? flow)
    {
        if (_ctx.Opt.RouteFor is not { } route || ip is null)
        {
            return [];
        }

        var app = flow is { } f && _ctx.Opt.PacketAppFor is { } appOf ? appOf(f) : null;
        return route(RouteQuery.ForPacket(ip, app, _ctx.Opt.DomainsFor is { } domains ? domains(ip) : null));
    }

    /// <summary>The node the kernel already gave this flow (plan one-routing-table #283), or null when there is no such hook,
    /// the flow rides no slot, or its node stopped advertising.</summary>
    private Peer? KernelPeer(FlowKey flow) =>
        _ctx.Opt.KernelRouteFor is { } kernel && kernel(flow) is { } id && TryGetAdvertisedGateway(id, out var p) ? p : null;

    private static bool IsOverlayDestination(IPAddress? ip) =>
        ip is not null && (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? IpV6.IsOverlaySpace(ip) // spec #639: the network's /48 lives inside fc00::/7 — mesh v6 is never a block/reflection target
            : IpV4.IsOverlaySpace(ip));

    /// <summary>Destinations a block <c>Default</c> must not refuse (plan one-routing-table #283, AC6): the host names its own
    /// DNS egress through <see cref="MeshNode.Options.RouteDefaultExempt"/> — the same addresses its rows closure already exempts from
    /// block rows — so a machine sealed by the default still resolves its own names. Null hook or null destination = no
    /// exemption (the pre-exemption node, byte-identical).</summary>
    private bool RouteDefaultExempts(IPAddress? ip) =>
        ip is { } dest && _ctx.Opt.RouteDefaultExempt is { } exempt && exempt(dest);

    /// <summary>The tail of the pick — everything the rows do not decide (plan one-routing-table #283): the runtime preference
    /// (<c>local</c> = the "this device" target: a verdict where a reflection sink can take it, no opinion otherwise — as the
    /// old pick treated the sentinel) → the policy default (<see cref="MeshNode.Options.RouteDefault"/>: a node id wins while advertising;
    /// <c>block</c> refuses — the default picker's "refuse everything else" — DNS packets, overlay-space destinations and the
    /// host's exempt DNS egress (<see cref="MeshNode.Options.RouteDefaultExempt"/>) excepted;
    /// <c>local</c> is a verdict only while no runtime preference replaced it) → the anchored gateway → first available → null.</summary>
    private Peer? TailPeer(IPAddress? ip, bool dns, bool sinkWired, out bool refused, out bool local, IRouteWalkRecorder? recorder = null)
    {
        refused = false;
        local = false;
        var preferred = _dir.PreferredGatewayNodeId;
        if (preferred == MeshNode.LocalGatewayId && sinkWired)
        {
            recorder?.Tail(RouteExplanation.SourcePreferred, null, RouteWalkOutcome.Reflected);
            local = true; // the "this device" target with a reflection sink: a verdict, not a peer (plan macos-app-groups)
            return null;
        }

        if (preferred is not null && TryGetAdvertisedGateway(preferred, out var pref))
        {
            recorder?.Tail(RouteExplanation.SourcePreferred, pref!.NodeIdHex, RouteWalkOutcome.Chosen(pref.NodeIdHex));
            return pref;
        }

        if (recorder is not null && preferred is not null)
        {
            // "this device" without a reflection sink: the host's own routing sends it out this device (plan local-exit-node)
            recorder.Tail(RouteExplanation.SourcePreferred, preferred, preferred == MeshNode.LocalGatewayId ? RouteWalkOutcome.BelowTunnel : RouteWalkOutcome.SkippedOffline);
        }

        if (_ctx.Opt.RouteDefault is { } def)
        {
            var d = def();
            if (d.Kind == RouteActionKind.Gateway && TryGetAdvertisedGateway(d.NodeId!, out var p))
            {
                recorder?.Tail(RouteExplanation.SourceDefault, p!.NodeIdHex, RouteWalkOutcome.Chosen(p.NodeIdHex));
                return p;
            }

            if (d.Kind == RouteActionKind.Block && !dns && !IsOverlayDestination(ip) && !RouteDefaultExempts(ip))
            {
                recorder?.Tail(RouteExplanation.SourceDefault, null, RouteWalkOutcome.Refused);
                refused = true;
                return null;
            }

            if (d.Kind == RouteActionKind.Local && sinkWired && preferred is null)
            {
                recorder?.Tail(RouteExplanation.SourceDefault, null, RouteWalkOutcome.Reflected);
                local = true; // the policy default is "this device" while no runtime preference is set (plan local-exit-node)
                return null;
            }

            recorder?.Tail(RouteExplanation.SourceDefault, d.NodeId, d.Kind switch // the default this walk passes over
            {
                RouteActionKind.Gateway => RouteWalkOutcome.SkippedOffline,
                RouteActionKind.Block => RouteWalkOutcome.BlockNotApplied,
                RouteActionKind.Local => sinkWired ? RouteWalkOutcome.LocalOverridden : RouteWalkOutcome.BelowTunnel,
                _ => RouteWalkOutcome.AutoFallsThrough,
            });
        }

        if (_dir.GatewayNodeId is not null && TryGetAdvertisedGateway(_dir.GatewayNodeId, out var anchor))
        {
            recorder?.Tail(RouteExplanation.SourceAnchor, anchor!.NodeIdHex, RouteWalkOutcome.Chosen(anchor.NodeIdHex));
            return anchor;
        }

        if (recorder is not null && _dir.GatewayNodeId is { } staleAnchor)
        {
            recorder.Tail(RouteExplanation.SourceAnchor, staleAnchor, RouteWalkOutcome.SkippedOffline);
        }

        foreach (var p in _dir.Gateways.Values)
        {
            recorder?.Tail(RouteExplanation.SourceFirstAvailable, p.NodeIdHex, RouteWalkOutcome.Chosen(p.NodeIdHex));
            return p;
        }

        recorder?.Tail(RouteExplanation.SourceNone, null, RouteWalkOutcome.NoGateway);
        return null;
    }

    /// <summary>The pick for a full tunnel's non-DNS packet while a flow hook is wired (plan traffic-rules-app-groups, table
    /// order by plan one-routing-table #283). A whole datagram takes the ONE walk with its flow. A FIRST fragment carries the
    /// ports too, but the fragments after it do not: when the walk steered one by its app, its verdict is remembered under
    /// the datagram's reassembly key (<see cref="FragmentAffinity"/>) and the later fragments follow it — every first-fragment
    /// verdict the app-steered walk answers (a chosen peer while it still advertises, the local reflection, a refusal) is
    /// remembered and followed, so a datagram never leaves through two exits and a refused one never leaks past its block row
    /// (issue #286): a remembered refusal drops the later fragments silently — the first already got the RST / ICMP
    /// admin-prohibited. Everything else (other protocols, a fragment no app steered) takes the flow-less walk, whose rows
    /// answer identically for every fragment while they are destination-only (ip/domain rows, the Default).</summary>
    private Peer? PickFlowExitPeer(ReadOnlySpan<byte> pkt, IPAddress ip) => PickFlowExitPeer(pkt, ip, out _);

    private Peer? PickFlowExitPeer(ReadOnlySpan<byte> pkt, IPAddress ip, out bool refused)
    {
        refused = false;
        if (IpV4.TryFlow(pkt, out var flow))
        {
            if (!IpV4.TryFragment(pkt, out var key, out _))
            {
                return PickExitPeer(ip, flow, false, out refused); // a whole datagram — the walk with its flow
            }

            if (KernelPeer(flow) is { } kernel)
            {
                _fragmentAffinity?.Remember(key, kernel.NodeIdHex, Environment.TickCount64);
                return kernel;
            }

            var steeredByApp = _ctx.Opt.PacketAppFor is { } appOf && appOf(flow) is not null;
            var peer = PickExitPeer(ip, steeredByApp ? flow : null, false, out refused);
            if (steeredByApp && peer is not null)
            {
                _fragmentAffinity?.Remember(key, peer.NodeIdHex, Environment.TickCount64); // a later fragment follows the app's node
            }
            else if (steeredByApp && refused && RefusedByAppRow(ip))
            {
                _fragmentAffinity?.Remember(key, RefusedVerdictId, Environment.TickCount64); // the app row refused the first fragment: the later fragments drop with it
            }

            return peer;
        }

        if (IpV4.TryFragment(pkt, out var tail, out var first) && !first
            && _fragmentAffinity?.Lookup(tail, Environment.TickCount64) is { } nodeId)
        {
            if (nodeId == RefusedVerdictId)
            {
                return null; // this datagram's first fragment was refused by its app row: a later fragment drops with it — no peer, no refusal answer (the first already got the RST / ICMP)
            }

            if (TryGetAdvertisedGateway(nodeId, out var pinned))
            {
                return pinned;
            }
        }

        return PickExitPeer(ip, null, false, out refused);
    }

    /// <summary>Whether a refused first fragment was refused by its flow's APP row — the only refusal worth remembering under
    /// the datagram's key: the flow-less walk (the answer the later fragments take) does not refuse this destination without
    /// the flow. A refusal that survives without it is destination-only — an ip/domain row or the Default, which already
    /// answer every fragment identically — so nothing needs to be remembered for it (issue #286).</summary>
    private bool RefusedByAppRow(IPAddress ip)
    {
        PickExitPeer(ip, null, false, out var destinationOnly);
        return !destinationOnly;
    }

    /// <summary>The pick for a full tunnel's non-DNS packet while <see cref="MeshNode.Options.LocalEgress"/> is wired (plan
    /// macos-app-groups): a peer, or <paramref name="local"/> = true (the packet leaves through this device; the result is then
    /// null). A destination in the overlay space is never local — it takes the plain walk. Otherwise the ONE table answers in
    /// table order (plan one-routing-table #283): the kernel echo leads; then the rows — first live <c>gateway</c>, a
    /// <c>local</c> row reflected, a <c>block</c> row refused — then the tail with its local verdicts. An app the host names
    /// rides the same rows: table order decides whether its own gateway row or a domain block above it speaks first. A first
    /// fragment's app-steered verdict — node, <see cref="MeshNode.LocalGatewayId"/> or refusal — is remembered in
    /// <see cref="FragmentAffinity"/> so the later fragments of the datagram follow it; a remembered refusal drops them
    /// silently (issue #286).</summary>
    private Peer? PickEgressPeer(ReadOnlySpan<byte> pkt, IPAddress ip, out bool local, out bool refused)
    {
        local = false;
        refused = false;
        if (IsOverlayDestination(ip))
        {
            return _ctx.Opt.PacketAppFor is not null || _ctx.Opt.KernelRouteFor is not null
                ? PickFlowExitPeer(pkt, ip, out refused)
                : PickExitPeer(ip, null, false, out refused); // mesh space: never reflected — rows never speak for it either (the walk's own guard)
        }

        if (!IpV4.TryFlow(pkt, out var flow))
        {
            // No ports: another protocol, or a later fragment — which follows its first fragment's verdict while one is remembered.
            if (IpV4.TryFragment(pkt, out var tail, out var first) && !first && _fragmentAffinity?.Lookup(tail, Environment.TickCount64) is { } pinned)
            {
                if (pinned == MeshNode.LocalGatewayId)
                {
                    local = true;
                    return null;
                }

                if (pinned == RefusedVerdictId)
                {
                    return null; // this datagram's first fragment was refused by its app row: a later fragment drops with it — no reflection, no refusal answer (the first already got the RST / ICMP)
                }

                if (TryGetAdvertisedGateway(pinned, out var node))
                {
                    return node;
                }
            }

            return RowEgress(ip, flow: null, out local, out refused);
        }

        if (KernelPeer(flow) is { } kernel)
        {
            if (IpV4.TryFragment(pkt, out var kk, out _))
            {
                _fragmentAffinity?.Remember(kk, kernel.NodeIdHex, Environment.TickCount64);
            }

            return kernel; // the kernel applied the table to this flow already
        }

        var steeredByApp = _ctx.Opt.PacketAppFor is { } appOf && appOf(flow) is not null;
        var peer = RowEgress(ip, steeredByApp ? flow : null, out local, out refused);
        if (steeredByApp && IpV4.TryFragment(pkt, out var key, out _) && (local || peer is not null)) // a FIRST fragment steered by its app: the datagram follows the verdict
        {
            _fragmentAffinity?.Remember(key, local ? MeshNode.LocalGatewayId : peer!.NodeIdHex, Environment.TickCount64);
        }
        else if (steeredByApp && refused && IpV4.TryFragment(pkt, out var refusedKey, out _) && RefusedByAppRow(ip))
        {
            _fragmentAffinity?.Remember(refusedKey, RefusedVerdictId, Environment.TickCount64); // the app row refused the first fragment: the later fragments drop with it
        }

        return peer;
    }

    /// <summary>The ONE walk with local verdicts (plan macos-app-groups under plan one-routing-table #283): the rows in table
    /// order — first live <c>gateway</c> wins, a <c>local</c> row reflects this packet out this device, a <c>block</c> row
    /// refuses — then the tail, whose <c>local</c> answers are verdicts here. Only called for non-DNS, non-overlay packets.</summary>
    private Peer? RowEgress(IPAddress ip, FlowKey? flow, out bool local, out bool refused, IRouteWalkRecorder? recorder = null)
    {
        refused = false;
        foreach (var d in RowsFor(ip, flow))
        {
            if (d.Kind == RouteActionKind.Gateway && TryGetAdvertisedGateway(d.NodeId!, out var p))
            {
                recorder?.Row(d, RouteWalkOutcome.Chosen(p!.NodeIdHex));
                local = false;
                return p;
            }

            if (d.Kind == RouteActionKind.Local)
            {
                recorder?.Row(d, RouteWalkOutcome.Reflected);
                local = true;
                return null;
            }

            if (d.Kind == RouteActionKind.Block)
            {
                recorder?.Row(d, RouteWalkOutcome.Refused);
                local = false;
                refused = true;
                return null;
            }

            recorder?.Row(d, d.Kind == RouteActionKind.Gateway ? RouteWalkOutcome.SkippedOffline : RouteWalkOutcome.AutoFallsThrough);
        }

        return TailPeer(ip, dns: false, sinkWired: true, out refused, out local, recorder);
    }

    /// <summary>A destination a block row refused (plan internet-filter #161, table rows by plan one-routing-table #283): counted, then handed to the host's
    /// refusal sink, which synthesizes the active refusal (TCP RST / ICMP admin-prohibited) into the session TUN — the
    /// packet is NEVER sent to a peer. With no sink wired this is the counted silent drop the <c>Options</c> doc promises
    /// (tests). No per-packet log line — a retrying client would flood it; the minute heartbeat shows the counter.</summary>
    internal void RefuseFiltered(ReadOnlySpan<byte> pkt)
    {
        _ctx.Stats.RefusedFilterBlocked(); // visible in /api/stats and the minute `stats:` heartbeat
        _ctx.Opt.RouteRefuse?.Invoke(pkt); // the sink owns synthesis + delivery and must not throw (Options doc)
    }

    /// <summary>True when the node is a CURRENTLY advertised exit gateway — directory membership plus the live flag, so a
    /// left or demoted peer stops being picked on its very next packet.</summary>
    private bool TryGetAdvertisedGateway(string nodeIdHex, out Peer? peer) => _dir.TryGetAdvertisedGateway(nodeIdHex, out peer);
}
