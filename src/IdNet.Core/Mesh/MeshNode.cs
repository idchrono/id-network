using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using IdNet.Core;
using IdNet.Core.Crypto;
using IdNet.Core.Dns;
using IdNet.Core.Net;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using IdNet.Core.Logging;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace IdNet.Core.Mesh;

using Crypto = IdNet.Core.Crypto.Crypto; // the class — from within IdNet.Core.* a bare `Crypto` would bind to namespace IdNet.Core.Crypto (enclosing-namespace lookup) instead

/// <summary>The control link to the coordination server dropped. <see cref="Reason"/> is a stable code
/// (link-dead / no-reply / read-error / server-closed), <see cref="Detail"/> the human text. The supervisor
/// ALWAYS follows with a reconnect; <see cref="ControlLinkRestored"/> reports how long it took. Control thread — marshal.</summary>
public sealed record ControlLinkLost(DateTime At, string Reason, string Detail, TimeSpan LinkUptime, int ReconnectAttempt);

/// <summary>A <see cref="ControlLinkLost"/> reconnect succeeded (re-registration done) — <see cref="Downtime"/> is the gap.</summary>
public sealed record ControlLinkRestored(DateTime At, TimeSpan Downtime);

/// <summary>The coordination server closed the control connection right after our handshake's m1, before any m2 — its
/// silent refusal (plan per-client-keys): the device is unknown or revoked, the m1 was replayed, or the config carries an
/// outdated server key. The server never says which, so the message names every cause and the one fix. Only a refused
/// INITIAL handshake raises this; a dropped rekey m1 is an ordinary link loss that reconnects with a full handshake.</summary>
public sealed class HandshakeRejectedException(Exception? inner = null) : Exception(MeshNode.HandshakeRefusedMessage, inner);

/// <summary>Round-trip to the coordination server measured on the control heartbeat pongs (plan client-web-ui-server-ping).
/// <see cref="LastMs"/> is the most recent sample; <see cref="AvgMs"/> is the ring mean and <see cref="JitterMs"/> its mean
/// absolute deviation over the last 12 samples — both null until at least 2 samples exist; <see cref="AtUtc"/> is when the
/// last sample was taken. The whole snapshot is null until the first sample.</summary>
public sealed record ControlRttSample(double? LastMs, double? AvgMs, double? JitterMs, DateTime? AtUtc);

/// <summary>Round-trip to the effective exit node measured by active ICMP probes (plan #190). Same ring semantics as
/// <see cref="ControlRttSample"/> — <see cref="LastMs"/> most recent, <see cref="AvgMs"/>/<see cref="JitterMs"/> over the
/// last 12 samples (null until ≥2 exist), <see cref="AtUtc"/> when the last sample landed — plus
/// <see cref="NodeIdHex"/>, the exit node the ring belongs to; the ring retargets (and the snapshot goes null) on a change.
public sealed record ExitRttSample(double? LastMs, double? AvgMs, double? JitterMs, DateTime? AtUtc, string? NodeIdHex);

/// <summary>The mesh agent. Wires a TUN device to an encrypted UDP data plane, discovering peers through the
/// coordination server and relaying every data-plane frame through it.</summary>
public sealed class MeshNode : IAsyncDisposable
{
    /// <summary>Socket firewall mark stamped on this node's own sockets in full-tunnel mode, so the kernel can route
    /// idnet's control/data-plane traffic out the real gateway (via an ip rule) instead of back into the TUN.</summary>
    public const int SocketMark = 0x4944; // "ID"

    /// <param name="ProtectSocket">Platform hook to exempt our own sockets from the TUN (called on both the UDP data-plane
    /// and TCP control sockets before use). Android passes VpnService.Protect — without it a full-tunnel session loops its own
    /// traffic back into the tunnel. Linux relies on SO_MARK policy routing instead, so here this can stay null.</param>
    /// <param name="RouteFor">The ONE routing hook (plan one-routing-table #283): the host's compiled ordered table asked with
    /// this packet's <see cref="RouteQuery"/> (destination, the flow's app where the host can name one, the session's observed
    /// domains), answering the matching rows in table order. The node owns the walk: first live <c>gateway</c> wins, a
    /// <c>block</c> refuses through <paramref name="RouteRefuse"/>, a <c>local</c> row is the kernel's / the router's business
    /// (or the reflection sink's in app mode) and falls through here; then the tail (<see cref="RouteDefault"/> first).
    /// Null = no table: the pick is the plain tail order, byte-identical to the pre-table node.</param>
    /// <param name="RouteDefault">The policy default as a decision (plan one-routing-table #283) — consulted in the tail after
    /// the runtime preference: a node id wins while advertising, <c>block</c> refuses unmatched internet traffic (the default
    /// picker's "refuse everything else") except the destinations <paramref name="RouteDefaultExempt"/> names, <c>local</c> is
    /// a verdict only for a session with a <paramref name="LocalEgress"/>
    /// sink. Null = auto: the tail is the anchored/first-available pick.</param>
    /// <param name="DomainsFor">The session's observed IP→domains lookup feeding <see cref="RouteQuery"/>s (plan
    /// one-routing-table #283) — the host's capture registry; null for a session that observes nothing.</param>
    /// <param name="Transport">Data-plane transport (plan tcp-data-transport). <see cref="DataTransport.Tcp"/> carries every
    /// frame over a TCP data-link to the server (relay-only, no UDP datagrams), opened with the registration's
    /// <c>Registered.DataToken</c>. See <see cref="ActiveTransport"/>.</param>
    /// <param name="PingInterval">Optional shrink of the control-heartbeat cadence (plan client-web-ui-server-ping) for tests
    /// that force heartbeats quickly — the heartbeat-pong RTT snapshot rides those pings. Null = the unchanged 15 s default;
    /// production behaviour stays byte-identical.</param>
    /// <param name="RekeyInterval">Session rekey cadence (plan per-client-keys): a fresh IK handshake inside the control channel
    /// this long after every registration and every completed rekey. Null = 5 minutes; tests shrink it.</param>
    /// <param name="RekeyTimeout">How long a rekey may wait for the server's <c>rekey-ok</c> before the node tears the control
    /// link down and reconnects with a full handshake. Null = 30 s; tests shrink it.</param>
    /// <param name="RekeyGrace">How long the previous udp / link receive keys keep opening datagrams after a rekey. Null = 10 s.</param>
    /// <param name="PeerRekeyInterval">Peer-session rekey cadence (spec #636): a fresh peer handshake (fresh
    /// ephemerals) to every ESTABLISHED peer this long after its session completed and after every completed
    /// rekey, with per-peer jitter so many peers do not rekey on one tick. Null = 5 minutes (mirrors the
    /// control-plane <see cref="RekeyInterval"/> seam); tests shrink it; <see cref="TimeSpan.Zero"/> turns the
    /// rekey OFF — one key set for the session's lifetime. Production keeps the default.</param>
    /// <param name="PacketAppFor">The flow's app id where the host can name one (plan one-routing-table #283: Android's
    /// per-flow owner uid, macOS's socket owner) — it rides the <see cref="RouteQuery"/>, so the table's own app rows decide
    /// what that app's traffic does, IN TABLE ORDER with the domain/IP rows (an app row no longer beats a block row written
    /// above it). Consulted for non-DNS IPv4 TCP/UDP packets of a full tunnel only; runs on the packet path: it must be cheap.
    /// Null (hosts without flow identity — Linux routes apps in the kernel and answers <paramref name="KernelRouteFor"/>
    /// instead) = one null check per packet, nothing parsed.</param>
    /// <param name="KernelRouteFor">The node the KERNEL already routed this flow to (plan linux-per-app-split-tunnel under plan
    /// one-routing-table #283): Linux marks each app's cgroup from the table's gateway rows and SNATs its flows into that
    /// node's port slot, so the flow's decision was made upstream — this hook echoes it and it LEADS the walk (the kernel
    /// cannot echo a dead node's fate: one stopped advertising, the packet takes the flow-less walk). Null = nothing was
    /// decided below the tunnel.</param>
    /// <param name="LocalEgress">Optional "leave through this device" sink for a full tunnel's packets (plan macos-app-groups — the macOS
    /// app mode, where a direct verdict goes to the local relay: TCP is written back into the utun for pf to <c>route-to</c> over
    /// <c>lo0</c> to the relay's listener, UDP and ICMP echo leave on the relay's own sockets — all out the physical interface). When wired,
    /// a non-DNS packet that is not addressed to a mesh member and not in the overlay space gets a
    /// <see cref="LocalGatewayId"/> verdict from the ONE table (plan one-routing-table #283: a <c>local</c> row — its own app, domain
    /// or IP row — or the policy default; the kernel echo leads) — and is handed here instead of to a peer
    /// (counted as <c>reflected</c> in the minute <c>stats:</c> line, never as a drop). An <see cref="Action{T}"/> over the packet span
    /// because the outbound path holds the packet as a span of the TUN pump's pooled buffer: the span is valid only during the call, so
    /// the sink must consume it synchronously (hand it to the relay / write it to the TUN) and must not throw. Null (every host but macOS app mode) = today's
    /// pick order — a <c>local</c> answer falls through — at the cost of one null check per full-tunnel packet.</param>
    /// <param name="RouteRefuse">Sink for a packet the walk refused (plan one-routing-table #283, the refusal channel plan
    /// internet-filter #161 opened): handed the offending packet to synthesize and inject the ACTIVE refusal (TCP RST / ICMP
    /// admin-prohibited — the host's <c>EgressRefusal</c>) back into the session TUN. Called on the packet path once per
    /// blocked packet after the <c>RefusedFilterBlocked</c> count; like <see cref="LocalEgress"/> the span is valid only
    /// during the call and the sink must not throw. Null with rows that block = counted silent drop (tests).</param>
    /// <param name="OnBeforeControlReconnect">Best-effort repair step at the top of every control-plane RE-DIAL (plan #177):
    /// the supervisor awaits it after backoff, immediately before <c>ConnectAndRegisterAsync</c>, so a host can carve the
    /// control path out of its own routes first (the desktop full-tunnel escape: after a network handover the stale escape
    /// made the dial itself unreachable — FM2, the tunnel swallowing its own control traffic, forever). Exceptions are
    /// reported via <see cref="Diag"/> and never abort the attempt; cancellation still abandons it. Never called before the
    /// FIRST dial (routes do not exist yet there). Null = nothing to repair (every non-desktop host).</param>
    /// <param name="ExitPingInterval">Optional shrink of the exit-peer RTT probe cadence (plan #190) for tests that force
    /// probes quickly — production keeps the 5 s default; the probe itself and the RTT ring are unaffected either way.</param>
    /// <param name="RouteDefaultExempt">Destinations a block <paramref name="RouteDefault"/> must not refuse (plan
    /// one-routing-table #283, AC6): the host's own DNS egress — the same addresses its <see cref="RouteFor"/> closure
    /// already exempts from block rows — so a machine sealed by the default still resolves its own names. Consulted for a
    /// block default only; null = nothing exempt beyond DNS packets and overlay space (the pre-exemption node).</param>
    /// <param name="ControlDialTimeout">How long the control TCP CONNECT may take before the attempt fails with a
    /// descriptive timeout naming the endpoint (#379): a black-holed endpoint (SYN silently dropped) used to hang every
    /// dial on kernel retries for ~2 min, logged at debug only — a dead server read as a frozen client. Null = 10 s;
    /// tests shrink it. The redial ladder and the handshake's own response timeout are untouched.</param>
    public sealed record Options(IPEndPoint ServerControlTcp, IPEndPoint ServerUdp,
        bool AdvertiseGateway = false, bool FullTunnel = false, Func<Socket, bool>? ProtectSocket = null,
        Action<string>? Diag = null, IReadOnlyList<IPAddress>? DnsServers = null, string? NetworkId = null, string? Name = null, TimeSpan? KeepaliveInterval = null,
        string? PreferredGatewayNodeId = null, Func<RouteQuery, IReadOnlyList<RouteDecision>>? RouteFor = null,
        Func<RouteDecision>? RouteDefault = null, Func<IPAddress, IReadOnlyCollection<string>?>? DomainsFor = null, DataTransport Transport = DataTransport.Udp,
        TimeSpan? PingInterval = null, Func<FlowKey, string?>? PacketAppFor = null, Func<FlowKey, string?>? KernelRouteFor = null, Action<ReadOnlySpan<byte>>? LocalEgress = null,
        TimeSpan? RekeyInterval = null, TimeSpan? RekeyTimeout = null, TimeSpan? RekeyGrace = null, TimeSpan? PeerRekeyInterval = null,
        Action<ReadOnlySpan<byte>>? RouteRefuse = null,
        bool Direct = true, Func<IReadOnlyList<string>>? LocalSubnetsProvider = null, string? DirectoryCachePath = null, int DirectHsPerSourcePerMinute = 5, int DirectHsGlobalPerMinute = 10, Action<string, IReadOnlyList<System.Net.IPAddress>>? DirectEndpointsChanged = null,
        Func<CancellationToken, Task>? OnBeforeControlReconnect = null, TimeSpan? ExitPingInterval = null,
        Func<IPAddress, bool>? RouteDefaultExempt = null, TimeSpan? ControlDialTimeout = null);

    /// <summary>The "this device" gateway sentinel as the hooks hand it over — the same value as the client's
    /// <c>IdNet.Client.Tunnel.Gateway.Local</c> (plan local-exit-node). Never an advertised node id: without
    /// <see cref="Options.LocalEgress"/> it falls through the pick like an offline node; with it, it is a <b>local</b> verdict (plan
    /// macos-app-groups).</summary>
    public const string LocalGatewayId = "local";

    /// <summary>The remembered verdict of a first fragment whose app row refused (<see cref="FragmentAffinity"/>, plan
    /// one-routing-table #283's follow-up issue #286): the later fragments of that datagram are silently dropped — no peer,
    /// no reflection, no refusal answer of their own (the first fragment already got the RST / ICMP admin-prohibited).
    /// Like <see cref="LocalGatewayId"/> this is a verdict, not a node — never confused, node ids are hex.
    /// #294: the string itself lives with <see cref="EgressRouter"/>, the collaborator that writes it into the affinity.</summary>
    internal const string RefusedVerdictId = EgressRouter.RefusedVerdictId;

    private readonly MeshNodeContext _ctx = new(); // #294: the shared state — formerly these node fields; the context rename is plumbing only, memory semantics unchanged
    private volatile IReadOnlyList<IPAddress>? _dnsServers;

    // ---- LAN direct plane (plan lan-direct #178) -------------------------------------------------------------

    /// <summary>True when <paramref name="ip"/> falls in the prefix <paramref name="net"/>/<paramref name="len"/> — the pure
    /// predicate behind the on-link gate (tested directly). #294: the body moved with the prefix cache to <see cref="PeerDirectory"/>;
    /// this forwarder stays because LanDirectPathTests tests the predicate directly.</summary>
    internal static bool IpInPrefix(uint ip, uint net, int len) => PeerDirectory.IpInPrefix(ip, net, len);

    /// <summary>Spec #639: the family-aware overlay-space check the packet path's drop counting uses — the v4 CGNAT
    /// block for a v4 destination, the UULA <c>fc00::/7</c> for a v6 one (every network's random /48 lives inside it).</summary>
    private static bool IsOverlaySpace(IPAddress ip) =>
        ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? IpV6.IsOverlaySpace(ip)
            : IpV4.IsOverlaySpace(ip);

    /// <summary>True when an address belongs to one of this host's live local subnets — the gate every LAN candidate
    /// must pass before a frame is ever aimed at it (the announced list alone never authorizes a send).</summary>
    private bool IsOnLink(IPAddress ip) => _dir.IsOnLink(ip); // #294: the prefix cache behind the gate is owned by PeerDirectory

    private readonly LanHandshakeBudget _hsBudget; // plan lan-direct #178: raw-LAN handshakes are answered only during a control outage, on a budget

    // ---- TCP data-link state (plan tcp-data-transport) ---- #294 slice 6: the state moved to DataLinkPump (_pump).

    /// <summary>The effective data-plane transport: <see cref="DataTransport.Tcp"/> once registered when <see cref="Options.Transport"/>
    /// asks for it; else <see cref="DataTransport.Udp"/> (also before the first registration).</summary>
    public DataTransport ActiveTransport => (DataTransport)_ctx.ActiveTransport;

    /// <summary>Test hook — whether the TCP data-link is currently connected and accepted.</summary>
    internal bool DataLinkUp => _pump.IsUp;

    /// <summary>Test hook — UDP data-plane frames this node sent (tcp transport must keep this at zero).</summary>
    internal long UdpFramesSent => _ctx.Stats.UdpFramesSent;

    /// <summary>Test hook — LAN-direct frames this node sent (plan lan-direct #178).</summary>
    internal long DirectFramesSent => _ctx.Stats.DirectFramesSent;

    /// <summary>Test hook — LAN-direct frames this node received (plan lan-direct #178).</summary>
    internal long DirectFramesReceived => _ctx.Stats.DirectFramesReceived;

    /// <summary>Test hook — this node's bound UDP data port: the address a loopback LAN candidate must name (plan lan-direct #178).</summary>
    internal int TestUdpPort => ((IPEndPoint)_ctx.Udp.Client.LocalEndPoint!).Port;

    /// <summary>Test hook — replace a peer's LAN candidates directly, bypassing the server sanitizer so a single host
    /// can inject 127.0.0.1 candidates (production path: UpsertPeer → <see cref="ApplyLanCandidates"/>).</summary>
    internal void TestInjectLanCandidates(string nodeIdHex, IReadOnlyList<string> endpoints)
    {
        if (_peers.TryGetValue(nodeIdHex, out var p))
        {
            ApplyLanCandidates(p, endpoints);
        }
    }

    /// <summary>Test hook — the endpoint pinned for <paramref name="nodeIdHex"/> (an authenticated direct frame's source), null when unpinned.</summary>
    internal IPEndPoint? TestPeerDirectEp(string nodeIdHex) => _peers.TryGetValue(nodeIdHex, out var p) ? p.DirectEp : null;

    // #681 test hooks — drive the tightened responder's two receive paths directly, the way the relay dispatch does,
    // so the regression tests can use a source the directory does NOT carry (a registered source would land in the
    // directory via PeerJoined and keep today's install-on-m1 path). IdNet.Core.Tests carries the InternalsVisibleTo
    // grant, so these stay internal — no public test-support seam needed.

    /// <summary>Test hook — delivers an m1 to <see cref="OnHandshakeInit"/>, exactly as the relay dispatch calls it:
    /// the responder answers (or, for a source the directory does not carry, holds the keys pending) without the
    /// outer session seal the server would have applied. <paramref name="srcId"/> is the claimed source's node id.</summary>
    internal Task TestReceiveHandshakeInitAsync(byte[] srcId, byte[] m1) => OnHandshakeInit(srcId, m1);

    /// <summary>Test hook — seeds a pending responder handshake with a known <paramref name="done"/> (a test builds
    /// one through the fixed-ephemeral <see cref="Handshake.Respond"/> seam so it holds the session keys), standing
    /// in for the m1 the responder would have answered. Lets the materialisation test drive <see cref="OnData"/> with
    /// a Data frame sealed under keys the test controls.</summary>
    internal void TestSeedPendingResponderHandshake(string nodeIdHex, Handshake done) => StorePendingResponderHandshake(nodeIdHex, done);

    /// <summary>Test hook — delivers a peer-session-sealed Data frame body to <see cref="OnData"/>, exactly as the
    /// receive loop calls it after the outer session seal is stripped.</summary>
    internal Task TestReceiveDataAsync(byte[] srcId, byte[] frame) => OnData(srcId, frame);

    /// <summary>Test hook — how many pending responder handshakes the node holds right now (#681): the regression
    /// tests assert the incomplete-handshake pending is created and then expired by the retry window.</summary>
    internal int TestPendingResponderCount => _pendingResponders.Count;

    /// <summary>Test hook — frames this node sent over its TCP data-link.</summary>
    internal long LinkFramesSent => _ctx.Stats.LinkFramesSent;

    /// <summary>Test hook — datagrams the fragment affinity remembers right now; null when the node has no flow hook (no table at all).
    /// #294: the table itself is owned by <see cref="EgressRouter"/>.</summary>
    internal int? FragmentAffinityCount => _router.FragmentAffinityCount;

    // ---- Control plane (#294 slice 7): the dial+register with the #250 plane rollback, the supervisor (heartbeat pings,
    // dead-link detection, reconnect with capped backoff), session rekey and the heartbeat RTT ring live in
    // ControlPlaneLink.cs. MeshNode keeps the façade: the ctor wiring (registration, directory frames, data-link and
    // exit-probe edges, the datagram planes), the event forwarding below, and the status surfaces.
    private readonly ControlPlaneLink _control; // wired in the ctor

    // Diagnostics: optional sink + cheap counters so the host app can see what the data plane is actually doing.
    // EVENT-BASED ONLY (handshakes, reconnects, the minute stats heartbeat) — never
    // per-packet lines: on a busy mesh they flood the log and load the system. Traffic volume stays visible via
    // the stats heartbeat's tx/rx counters.
    private Action<string>? Diag => _ctx.Opt.Diag;

    public TrafficStats GetTrafficStats() => _ctx.Stats.Snapshot();

    /// <summary>Raised from the control thread when the control link drops — the host surfaces it as a drop stat.
    /// #294: the control link raises it (SafeInvoke contract), the façade forwards to the public surface.</summary>
    public event Action<ControlLinkLost>? LinkLost
    {
        add { _control.LinkLost += value; }
        remove { _control.LinkLost -= value; }
    }

    /// <summary>Raised from the control thread when the post-drop reconnect re-registered successfully.</summary>
    public event Action<ControlLinkRestored>? LinkRestored
    {
        add { _control.LinkRestored += value; }
        remove { _control.LinkRestored -= value; }
    }

    /// <summary>#339: the control-link supervisor started another redial while the link stayed down — carries its attempt number
    /// (1, 2, 3… since the last registration). Forwarded straight from <see cref="ControlPlaneLink.ReconnectAttempt"/>, the same
    /// seam shape as <see cref="LinkLost"/>/<see cref="LinkRestored"/>: the node only announces a fact its loop already logs.</summary>
    public event Action<int>? ControlLinkReconnectAttempt
    {
        add { _control.ReconnectAttempt += value; }
        remove { _control.ReconnectAttempt -= value; }
    }

    /// <summary>#379: a redial attempt FAILED — carried as (attempt number, reason, the wait armed for the next attempt).
    /// Forwarded straight from <see cref="ControlPlaneLink.ReconnectFailed"/>, the same seam shape as
    /// <see cref="ControlLinkReconnectAttempt"/>: the node only announces a fact its loop already logs. The host turns it
    /// into the journal's Info line — the loss is Warn and the restore is Info, but the failures were debug-only, so a
    /// journal-only reader saw the sandwich with a hole where the story is.</summary>
    public event Action<int, string, TimeSpan>? ControlLinkReconnectFailed
    {
        add { _control.ReconnectFailed += value; }
        remove { _control.ReconnectFailed -= value; }
    }

    /// <summary>Test hook — rekeys completed since start.</summary>
    internal long RekeyCount => _control.RekeyCount;

    /// <summary>Test hook — peer-session rekeys completed since start (spec #636): a completed re-handshake
    /// that replaced a live session's key pair, counted per node per rekey it participates in.</summary>
    internal long PeerRekeyCount => Interlocked.Read(ref _peerRekeys);

    /// <summary>Snapshot of the control-link RTT measured on the heartbeat pongs — null until the first sample.
    /// Thread-safe read for hosts and the UI; aggregates see the ring whole under its lock (#294: the ring lives on the
    /// control link).</summary>
    public ControlRttSample? ControlRtt => _control.Rtt;

    // ---- Exit-peer RTT probing (plan #190) lives in the ExitProber collaborator (#294 slice 3) — see ExitProber.cs.
    // MeshNode keeps the target walk (the same gate + PickExitPeer), the ExitRtt façade forwarder, and the two edges:
    // the RecordReply call in OnData and the stamp clear in NoteLinkLost.
    private readonly ExitProber _prober; // wired in the ctor

    /// <summary>The exit probe's target: our overlay IP plus the effective exit peer, or null when nothing is measurable —
    /// an exit-role/forwarding node has no exit to measure (it IS one) and a non-tunnel session has no gateway target.</summary>
    private ExitProbeTarget? ResolveExitProbeTarget()
    {
        if (OverlayIp is not { } ourIp || _ctx.Opt.AdvertiseGateway || !_ctx.Opt.FullTunnel || PickExitPeer() is not { } peer || peer.OverlayIp is not { } peerIp)
        {
            return null;
        }

        return new ExitProbeTarget(ourIp, peer, peerIp);
    }

    /// <summary>Snapshot of the RTT to the effective exit node measured by the active ICMP probes — null while nothing is
    /// measurable (idle, exit role, no advertising gateway, no full tunnel) or before the first reply. Shape mirrors
    /// <see cref="ControlRtt"/> plus <see cref="ExitRttSample.NodeIdHex"/> naming the measured node; a target change
    /// clears the ring, so a snapshot never mixes samples from two exits.</summary>
    public ExitRttSample? ExitRtt => _prober.Snapshot();

    /// <summary>A handshake with no reply for this long is abandoned and re-initiated on the next packet — a lost
    /// HsInit/HsReply datagram must not wedge the peer in Pending forever (its OutQueue would grow drop-oldest).
    /// Instance state so tests can shrink it via <see cref="HandshakeRetryWindow"/>; default unchanged at 8 s.</summary>
    private TimeSpan _handshakeRetryAfter = TimeSpan.FromSeconds(8);

    /// <summary>Test hook — this node's handshake retry window (default: the 8 s above). Shrinking it lets a test drive
    /// re-initiations without waiting real seconds; set before StartAsync.</summary>
    internal TimeSpan HandshakeRetryWindow { get => _handshakeRetryAfter; set => _handshakeRetryAfter = value; }

    /// <summary>Test hook (spec #318) — the control link's clock: wall time (event stamps, heartbeat RTT) reads its
    /// <see cref="TimeProvider.GetUtcNow"/>, the ping deadline and the dead-link check its monotonic timestamps. A test
    /// swaps in a provider whose wall clock it can step; set before StartAsync.</summary>
    internal TimeProvider Clock { get => _ctx.Clock; set => _ctx.Clock = value; }

    /// <summary>Test hook (#379) — the control link's dial override, see <see cref="ControlPlaneLink.ConnectOverride"/>:
    /// replaces the attempt's TCP connect so a test can make a dial never complete (an unprivileged sandbox cannot
    /// black-hole SYNs — a full accept queue still completes the client side). Null = the real connect, as in
    /// production; set before StartAsync.</summary>
    internal Func<TcpClient, IPEndPoint, CancellationToken, Task>? ControlDialOverride
    {
        get => _control.ConnectOverride;
        set => _control.ConnectOverride = value;
    }

    /// <summary>IP packets buffered per peer while its handshake is in flight; oldest are dropped when full.</summary>
    private const int MaxQueuedPackets = 256;

    // Data-plane keepalive cadence (overridable via Options for tests/battery tuning). A session with no authenticated
    // reply for 3x this interval while we keep sending is declared stale and torn down, forcing a fresh handshake.
    private readonly TimeSpan _keepaliveInterval = TimeSpan.FromSeconds(20);
    private readonly TimeSpan _staleSessionAfter = TimeSpan.FromSeconds(60);

    // ---- Peer-session rekey (spec #636) --------------------------------------------------------------------
    // A peer session keeps one key set from handshake until teardown; the control plane already rekeys every
    // 5 minutes, so peer sessions do too: a fresh XK handshake (fresh ephemerals — fresh `ee`) to each established
    // peer on a per-peer jittered deadline, the fresh pair installed wholesale on completion with the replaced
    // receive generation retained for a grace (#631's pattern, on DatagramPlane). The wire shape is untouched —
    // a re-handshake is the existing HsInit/HsReply exchange. MEDIUM risk (session lifecycle, no wire-shape change).

    /// <summary>The peer-rekey cadence: null option = the 5-minute default; Zero = off (one key set for the
    /// session's lifetime — no deadline is ever armed and no loop runs); tests shrink it.</summary>
    private readonly TimeSpan _peerRekeyInterval;

    /// <summary>How long a replaced receive generation keeps opening frames after a rekey — the control plane's
    /// <see cref="Options.RekeyGrace"/> default: the same window for the same reason (frames sealed under the
    /// old send key, still in flight when the peer switched, must not be lost).</summary>
    private static readonly TimeSpan _peerRekeyGrace = TimeSpan.FromSeconds(10);

    /// <summary>Wakes the rekey loop when a session arms (or re-arms) its deadline — one slot, wakes merge:
    /// the loop's scan re-reads every deadline, so a merged wake never misses an arm.</summary>
    private readonly SemaphoreSlim _peerRekeyWake = new(0, 1);

    private long _peerRekeys; // completed peer-session rekeys — a re-handshake that replaced a live session's keys

    /// <summary>Test hook (spec #636) — fire a peer rekey now, bypassing the deadline: the same initiate the
    /// loop runs, so a test can put two peers' rekeys in flight in the same window (the simultaneous-rekey
    /// tie). No-op when the peer has no live session or a fresh handshake is already in flight.</summary>
    internal void TestFirePeerRekey(string nodeIdHex)
    {
        if (_peers.TryGetValue(nodeIdHex, out var peer))
        {
            _ = InitiatePeerRekeyAsync(peer, CancellationToken.None); // fire-and-forget, like the keepalive reply in OnData — the completion rides the reply path
        }
    }

    /// <summary>Zero-length payload marker: an encrypted Data frame with no IP packet inside is a session-level
    /// keepalive probe — the receiver answers in kind instead of writing to its TUN. Proves BOTH path and keys.</summary>
    private static readonly byte[] KeepaliveProbe = [];

    /// <summary>At most one Diag line per peer per this window for inbound source-policy drops — a spoofing (or
    /// misconfigured) peer must not turn every packet into a log line; the DropSpoofedSource counter still sees them all.</summary>
    private static readonly TimeSpan SpoofDiagThrottle = TimeSpan.FromSeconds(30);

    public string NodeIdHex => _ctx.NodeIdHex;

    /// <summary>The device hostname this node registers under (plan resolver-self-name-nxdomain): one source of truth for both the Register frame and self-resolution — a client's local zone answers its own <c>&lt;name&gt;.idnet</c> from this plus <see cref="OverlayIp"/>. <see cref="Options.Name"/> when set and non-blank, else the OS hostname.</summary>
    public string RegisteredName { get; }

    public IPAddress? OverlayIp { get; private set; }   // assigned by the server on registration
    public string OverlaySubnet { get; private set; } = "100.64.0.0/16"; // the joined network's overlay CIDR (the default network's range until the server says otherwise)
    public IPAddress? OverlayIpv6 { get; private set; } // spec #639: the /128 overlay IPv6 assigned alongside OverlayIp — null against an old (v4-only) server
    public string? OverlaySubnetIpv6 { get; private set; } // spec #639: the joined network's IPv6 overlay CIDR (the random UULA /48) — null against an old server; the platforms route it through the TUN

    /// <summary>The coordination server's build stamp, learned from its Registered reply (null until registered).
    /// Lets clients log/report version parity with the server — a support requirement across phone/CLI builds.</summary>
    public string? ServerVersion { get; private set; }

    /// <summary>Raised when a peer's presence changes as seen through the directory: first sight = joined(true);
    /// PeerLeft from the server = left(false). A known peer's re-registration does NOT fire this. Carries the device hostname for display.</summary>
    public event Action<MeshPresence>? PeerPresenceChanged;

    /// <summary>The client-artifact announcement published by the coordination server (plan client-auto-update): seeded from
    /// <c>Registered.Update</c> at every (re)registration. Null = the server publishes no artifacts (downloads disabled or none
    /// uploaded). Read any time; the host app feeds it to its update service.</summary>
    public UpdateAnnouncement? Update { get; private set; }

    /// <summary>Raised from the control thread when the announcement changes (a new version published, or downloads switched off).
    /// Fires only on an actual value change — a (re)registration repeating the same announcement is silent. Subscribers must marshal.</summary>
    public event Action<UpdateAnnouncement?>? UpdateChanged;

    /// <summary>Applies the registration's update announcement: stores it and fires <see cref="UpdateChanged"/> when the value actually changed. Control thread.</summary>
    private void SetUpdate(UpdateAnnouncement? announcement)
    {
        if (SameAnnouncement(Update, announcement))
        {
            return; // (re)registrations repeat the announcement most of the time — no event for a no-op
        }

        Update = announcement;
        Diag?.Invoke(announcement is null ? "update: the server publishes no client artifacts" : $"update: the server offers v{announcement.Version}");
        UpdateChanged?.Invoke(announcement);
    }

    /// <summary>Content equality for announcements. The record's synthesized Equals would NOT do — its Artifacts property is a Dictionary, which compares by reference, and every (re)registration deserializes fresh instances; without this check the "changed" event would fire on every reconnect.</summary>
    private static bool SameAnnouncement(UpdateAnnouncement? a, UpdateAnnouncement? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null
            && a.Version == b.Version
            && a.BaseUrl == b.BaseUrl
            && a.Artifacts.Count == b.Artifacts.Count
            && b.Artifacts.All(kv => a.Artifacts.TryGetValue(kv.Key, out var v) && v == kv.Value));

    // #294: the directory state moved to PeerDirectory; these one-line forwarders keep the transport/routing cluster on the
    // façade compiling unchanged (the spec's "MeshNode stays the façade" — call sites were not rewritten).
    private readonly PeerDirectory _dir; // owns _peers/_ipToNode/_gateways, the gateway anchor + preferred state, and the local-prefix cache
    private readonly EgressRouter _router; // owns the ONE routing walk, the fragment-affinity table and the local-egress sink (#294)
    private readonly DataLinkPump _pump; // owns the live TCP data-link and its supervisor — wired in the ctor (#294 slice 6)
    private ConcurrentDictionary<string, Peer> _peers => _dir.Peers; // nodeIdHex -> peer
    private ConcurrentDictionary<IPAddress, string> _ipToNode => _dir.IpToNode; // overlay IP -> nodeIdHex
    private ConcurrentDictionary<string, Peer> _gateways => _dir.Gateways; // nodeIdHex -> peer for every peer currently advertising exit

    // #681: the tightened responder's transient state — a pending responder handshake per source whose HsInit the
    // directory does NOT already carry. The m1's keys are held here instead of creating a peer entry / installing
    // them; the entry materialises when the first Data frame from that source opens under the pending receive key
    // (the only observable completion evidence in the two-message exchange), and the pending expires after the
    // handshake retry window if no authenticated frame arrives — so an incomplete handshake leaves no directory
    // peer entry behind. Keyed by nodeIdHex; touched from the receive path (single-threaded per node) and pruned
    // by the keepalive sweep.
    private readonly ConcurrentDictionary<string, PendingResponderHandshake> _pendingResponders = new();
    private string? _gatewayNodeId { get => _dir.GatewayNodeId; set => _dir.GatewayNodeId = value; } // first advertised exit node (default-route anchor)
    private string? _preferredGatewayNodeId { get => _dir.PreferredGatewayNodeId; set => _dir.PreferredGatewayNodeId = value; } // user-selected preferred gateway (null = auto-pick)

    /// <summary>Raised when the set of available gateways changes or the active gateway switches. Carries the current
    /// list of gateway peers and the node id of the one currently selected for routing (null when none available).</summary>
    public event Action<IReadOnlyList<MeshPeer>, string?>? GatewaySelectionChanged;

    private readonly ConcurrentDictionary<string, ExitTraffic> _exitTraffic = new();

    public sealed record ExitTraffic(long TxBytes, long RxBytes);

    // The datagram planes of the current control session (plan per-client-keys): the send cipher seals every datagram we send
    // to the server, the receive cipher opens every one it relays to us — [nonce 12][AEAD(seq ‖ padLen ‖ Wire datagram ‖
    // pad 0..32)] with a 64-entry replay window. Built from the session's udp keys for UDP (udp-c2s / udp-s2c) and from its
    // link keys for the TCP data-link (link-c2s / link-s2c, which also seal its hello / accept). Replaced whole on every
    // (re)registration and rekeyed in place by a session rekey (DatagramPlane: the previous receive key keeps opening for the
    // grace period); null before the first registration. Plain datagrams are neither sent nor accepted.
    // NOTE (#294 slice 2): the spec lists these two with the shared context state, but they stay on the façade verbatim —
    // MeshNodeConnectLeakTests reflects them by name (PlaneField) to prove the #250 rollback, and no test file may change.
    private volatile DatagramPlane? _udpPlane;
    private volatile DatagramPlane? _linkPlane; // the data-link plane of the same session — a link opened for this registration carries it (DataLinkConn.Plane)

    /// <param name="kp">The node's static key (the web-UI-minted node key): its identity and the initiator static of every control session.</param>
    /// <param name="serverPub">The server's 32-byte static X25519 public key (config <c>serverPubHex</c>).</param>
    public MeshNode(KeyPair kp, byte[] serverPub, ITun tun, Options opt)
    {
        ArgumentException.ThrowIfNullOrEmpty(opt.NetworkId); // a node joins a NAMED network with its web-UI-minted identity
        ArgumentNullException.ThrowIfNull(serverPub);
        if (serverPub.Length != 32)
        {
            throw new ArgumentException("the server public key must be 32 bytes (X25519)", nameof(serverPub));
        }

        _ctx.Keys = kp; _ctx.Tun = tun; _ctx.Opt = opt; // #294: serverPub is cloned by the control link the ctor wires below
        RegisteredName = string.IsNullOrWhiteSpace(opt.Name) ? System.Net.Dns.GetHostName() : opt.Name!.Trim(); // the hostname we register under — also what our own local zone answers for us (plan resolver-self-name-nxdomain)
        _dnsServers = opt.DnsServers;
        _dir = new PeerDirectory(_ctx, () => (OverlayIp?.ToString(), OverlaySubnet), p => PeerPresenceChanged?.Invoke(p), FireGatewaySelectionChanged, () => _staleSessionAfter); // #294: the directory collaborator — presence and gateway-selection edges re-fire on the façade, the outage cache reads our own assignment lazily
        _preferredGatewayNodeId = opt.PreferredGatewayNodeId;
        _router = new EgressRouter(_ctx, _dir); // #294: the router collaborator — the affinity-allocation rule and the sink seed read the fixed options inside it
        _pump = new DataLinkPump(_ctx, (frame, link) => HandleDatagramAsync(frame, link)); // #294: the pump owns the TCP link's lifecycle; an incoming frame is decrypted by the transport machinery that stays on the façade
        if (opt.KeepaliveInterval is { } ka) { _keepaliveInterval = ka; _staleSessionAfter = TimeSpan.FromTicks(ka.Ticks * 3); } // tests shrink both together; production keeps the calm default
        _peerRekeyInterval = opt.PeerRekeyInterval ?? TimeSpan.FromMinutes(5); // spec #636: test knob — production keeps 5 min, mirroring the control-plane rekey cadence
        _ctx.NodeIdHex = Identity.Display(kp.Id);
        _prober = new ExitProber(_ctx, ResolveExitProbeTarget, SendIpPacketAsync); // exit-peer RTT probes (plan #190) — the collaborator owns the ring, the cadence (ExitPingInterval test knob included) and the loop
        _control = new ControlPlaneLink(
            _ctx, serverPub, RegisteredName,
            onRegistered: ApplyRegistration, // the assignment + snapshot still apply on the façade (its state: overlay IP, directory seed, data token)
            capturePlanes: () => (_udpPlane, _linkPlane), // #250 capture / rollback / swap — the planes stay MeshNode fields (the leak test reflects them by name)
            writePlanes: (udpPlane, linkPlane) => { _udpPlane = udpPlane; _linkPlane = linkPlane; },
            rekeyPlanes: (udpKeys, linkKeys, grace) => { _udpPlane?.Rekey(udpKeys, grace); _linkPlane?.Rekey(linkKeys, grace); },
            onLinkLost: _prober.ClearProbeStamp, // an outstanding exit probe's replies die with the link (plan #190)
            onDirectoryMessage: HandleControlFrame, // the presence upsert / removal / update-push arms stay on the façade
            onDataLink: restartCt => _pump.Restart(restartCt, _linkPlane), // the data-link belongs to the live registration's token
            onStopDataLink: _pump.Stop); // #294 slice 7: the supervisor, rekey and the RTT ring live in ControlPlaneLink.cs
        _hsBudget = new LanHandshakeBudget(opt.DirectHsPerSourcePerMinute, opt.DirectHsGlobalPerMinute);
        _ctx.Udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0)); // reserve a local UDP port so receives work and WhoAmI reports it
        // Windows reports an ICMP port-unreachable for an earlier send as WSAECONNRESET on the NEXT receive — on a socket
        // that talks to many peers that is noise, not a failure. SIO_UDP_CONNRESET off makes it behave like Linux/macOS.
        if (OperatingSystem.IsWindows())
        {
            _ctx.Udp.Client.IOControl(unchecked((int)0x9800000C) /* SIO_UDP_CONNRESET */, [0, 0, 0, 0], null);
        }

        // Socket exemption: every data-plane frame goes to the server from this socket, so under a full tunnel it must bypass our own TUN.
        if (_ctx.Opt.FullTunnel && OperatingSystem.IsLinux())
        {
            TryMark(_ctx.Udp.Client); // SO_MARK loop-avoidance (needs CAP_NET_ADMIN)
        }

        _ctx.Opt.ProtectSocket?.Invoke(_ctx.Udp.Client); // Android: VpnService.protect keeps our traffic out of the TUN
    }

    /// <summary>The TUN data-plane pump task, assigned by <see cref="StartAsync"/> once registration completes (null before).
    /// Completes in any form when the tunnel's read loop exits — a completion while this node's cancellation token has NOT been
    /// requested is the dead-tunnel signal hosts use to re-establish the session (plan auto-reconnect): on Android that is the
    /// system tearing the tunnel fd away, on desktop the TUN device going away. Cancellation-driven shutdowns complete it too, so a
    /// host must check its own CTS before treating an exit as death.</summary>
    public Task? TunPump { get; private set; }

    /// <summary>Bounded session re-establishment budget shared by all clients (plan auto-reconnect): after this many failed
    /// attempts in a row the loop stops and surfaces "reconnect failed — press Connect". With the backoff below that is ~3 minutes.</summary>
    public const int MaxReconnectAttempts = 10;

    /// <summary>Backoff before re-establishment attempt N (1-based): 1s, 2s, 4s, 8s, 16s, then capped at 30s. Lives here so the
    /// Android and desktop supervisors retry on exactly the same schedule.</summary>
    public static TimeSpan ReconnectBackoff(int attempt) => TimeSpan.FromSeconds(Math.Min(30d, Math.Pow(2, attempt - 1)));

    /// <summary>Connect to the server, register, and start all loops. Returns once registration completes.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        RestoreFromCache(); // plan lan-direct #178: seed the directory from the outage cache BEFORE dialing — a node that starts (or restarts) while the server is unreachable still knows whom it can reach on the LAN; the first registration seeds from it and every registration then reconciles the directory against the snapshot (spec #251) — not a wholesale replace: a live-sessioned entry the snapshot lacks survives until session teardown

        await _control.ConnectAndRegisterAsync(ct).ConfigureAwait(false); // first failure must surface to the caller (#294: the link installs its own socket + stream on the success exit)
        _ = Task.Run(() => _control.RunAsync(ct), CancellationToken.None);           // reads updates, pings, reconnects across drops
        _ = Task.Run(() => UdpReceiveLoopAsync(ct), CancellationToken.None);
        _ = Task.Run(() => WhoAmILoopAsync(ct), CancellationToken.None);                  // keep our observed addr fresh on server
        _ = Task.Run(() => KeepaliveSweepAsync(ct), CancellationToken.None);              // idle-peer probes + stale-session teardown
        if (_peerRekeyInterval > TimeSpan.Zero)
        {
            _ = Task.Run(() => PeerRekeyLoopAsync(ct), CancellationToken.None);           // peer-session rekey deadlines (spec #636) — off (Zero) = no loop, one key set per session
        }
        _ = Task.Run(() => _prober.RunAsync(ct), CancellationToken.None);                 // active exit-peer RTT probes (plan #190) — self-gating, silent when nothing is measurable

        // Tcp transport: bring the data-link up before the TUN pump starts, so the first packets don't hit a down link.
        // Bounded — a slow/unreachable link keeps retrying in the background and StartAsync still returns.
        if (_pump.Restart(ct, _linkPlane) is { } firstLinkAttempt)
        {
            try { await firstLinkAttempt.WaitAsync(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false); }
            catch (TimeoutException) { /* still connecting — the link supervisor carries on */ }
        }

        // Drive the data plane in the background so StartAsync returns once we're registered.
        // A single bad packet (e.g. a queued ICMP-refused SocketException from a dead endpoint) must not
        // kill the reader loop — the control plane staying up would hide a silent data-plane death.
        TunPump = Task.Run(() => _ctx.Tun.RunAsync(async (pkt, len, c) =>
        {
            try { await OnTunPacketAsync(pkt, len, c).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { _ctx.DiagThrottle.Log(Diag, "tun-packet-handler", $"tun: packet handler failed: {e.Message} — data plane continues"); }
        }, ct), CancellationToken.None);
    }

    /// <summary>True while a control session object is installed. The supervisor nulls it the moment a reconnect cycle
    /// begins (<c>Interlocked.Exchange</c> before the dial), so "not up" means: the link dropped or never came up — the
    /// outage window the LAN handshake responder listens in (plan lan-direct #178). Internal for the spec #318 wake tests.</summary>
    internal bool ControlUp => _control.IsUp;

    // #294 slice 3: the directory cluster moved to PeerDirectory — WriteCache lives there (directory-internal now);
    // these one-line forwarders keep the transport/routing cluster and the test hooks on the façade compiling unchanged.
    /// <summary>Seed members from the outage cache (plan lan-direct #178). Only the LOCAL node's view of the world is
    /// restored — identity, overlay address, LAN claims — sessions are never cached (the point of the outage handshake
    /// is to build a fresh one). Entries are placeholders the directory will re-confirm or replace.</summary>
    internal void RestoreFromCache() => _dir.RestoreFromCache();

    private void ApplyRegistration(Registered reg)
    {
        // Transport first: OverlayIp is the "registered" signal hosts poll for (WaitForOverlayIpAsync), so ActiveTransport
        // must already be settled when it appears — the desktop engine logs the effective transport right after.
        ApplyTransport(reg.DataToken);
        OverlayIp = IPAddress.Parse(reg.AssignedIp);
        OverlaySubnet = reg.Subnet ?? throw new InvalidDataException("Registered carries no Subnet");
        OverlayIpv6 = reg.AssignedIpv6 is not null ? IPAddress.Parse(reg.AssignedIpv6) : null; // spec #639: additive — an old server assigns no v6 and the node stays v4-only
        OverlaySubnetIpv6 = reg.SubnetIpv6; // spec #639: the network's /48, null against an old server — the platforms skip their v6 half on null
        ServerVersion = reg.ServerVersion; // spec #461: reg.UpdateSignPublicHex (an old server's update-signing key) is parsed and ignored — updates verify against the built-in release key only
        SetUpdate(reg.Update); // plan client-auto-update: seed the artifact announcement (a downloads-off server omits it -> null); spec #461: kept for old servers' frames, no client consumer acts on it
        GatewayApproved = reg.GatewayApproved; // plan server-admission-hardening #213: the server's verdict on OUR gateway claim (null = no claim / pre-#213 server)
        // plan lan-direct #178 + spec #251: upsert the registration snapshot into the directory and reconcile against it
        // (session-guarded prune of outage-cache zombies), then refresh the outage cache — all inside PeerDirectory.
        _dir.ApplySnapshot(reg.Peers);
    }

    /// <summary>Plan tcp-data-transport: records the registration's data-link token and derives the effective transport.</summary>
    private void ApplyTransport(string dataToken)
    {
        _ctx.DataToken = dataToken;
        _ctx.ActiveTransport = (int)_ctx.Opt.Transport;
    }

    private void UpsertPeer(string nodeIdHex, byte[] pub, string? overlayIpStr, string? hostname, bool gateway = false, string? clientVersion = null, IReadOnlyList<string>? lanAddresses = null, string? transport = null, string? overlayIpv6Str = null)
        => _dir.UpsertPeer(nodeIdHex, pub, overlayIpStr, hostname, gateway, clientVersion, lanAddresses, transport, overlayIpv6Str);

    /// <summary>Departure bookkeeping for a peer already removed from <see cref="_peers"/>: overlay/gateway indexes, the
    /// outage cache, its direct escape routes, the gateway anchors, and the presence event. ONE path serves both departures
    /// the directory can see — the live <c>PeerLeft</c> broadcast and the registration-snapshot reconcile (spec #251: a
    /// member that left while this node was offline vanishes with exactly the bookkeeping the live broadcast would have done).</summary>
    private void RemoveDepartedPeer(string nodeIdHex, Peer gone) => _dir.RemoveDepartedPeer(nodeIdHex, gone);

    private void ApplyLanCandidates(Peer peer, IReadOnlyList<string> claims) => _dir.ApplyLanCandidates(peer, claims);

    /// <summary>Snapshot of currently-known peers for display: device name + overlay IP (+ gateway flag), plus the
    /// peer-panel extras (plan mesh-inter-device-access): last-seen time, liveness, and the DNS name it answers under.</summary>
    public IReadOnlyList<MeshPeer> GetPeers() => _peers.Values.Select(p => new MeshPeer(
        p.NodeIdHex, p.Hostname ?? "", p.OverlayIp?.ToString(), p.IsGateway, p.ClientVersion ?? "",
        LastSeenUtc: p.LastEncryptedRxUtc, Online: PeerOnline(p), DnsName: DnsNameFor(p),
        SameSubnet: p.DirectEp is not null || p.LanCandidates.Any(c => IsOnLink(c.Address)), DirectActive: p.DirectEp is not null,
        DirectEligible: ActiveTransport != DataTransport.Tcp && p.Transport != "tcp",
        OverlayIpv6: p.OverlayIpv6?.ToString())).ToList(); // spec #639: the /128 overlay IPv6 — what the local resolver's AAAA answers from (plan lan-direct #178: pinned OR at least one announced endpoint on a live local subnet — a display hint, computed even with direct=off (the pin itself reports direct traffic); plan tcp-badge #186: DirectEligible — the direct copy is UDP-only, so a direct path is possible only when this node's effective transport AND the peer's declared one are UDP

    /// <summary>Display liveness for the peer panels: a live session, or authenticated traffic within the stale-session
    /// window. A directory entry alone is not proof of life (the server may not have noticed a dead member yet).</summary>
    private bool PeerOnline(Peer p) => _dir.PeerOnline(p);

    /// <summary>The DNS name this peer answers under — <c>&lt;device&gt;.&lt;network&gt;.idnet</c>, exactly what the local
    /// resolver (DnsServer + MeshDeviceDirectory) matches: normalized device label, lowercased network id. Null until
    /// both are known or the name normalizes to nothing.</summary>
    private string? DnsNameFor(Peer p) => _dir.DnsNameFor(p);

    /// <summary>True once at least one peer has advertised itself as an internet exit node (full-tunnel target).</summary>
    /// <summary>The server's verdict on this session's gateway claim (plan server-admission-hardening #213):
    /// true = role effective (claim && approval), false = the claim is waiting for the device's approval in the server
    /// web UI, null = this registration claimed nothing or the server predates the echo. Set from every
    /// <see cref="Registered"/> (additive wire field); refreshed on each re-registration.</summary>
    public bool? GatewayApproved { get; private set; }

    public bool HasGateway => !_gateways.IsEmpty;

    // ---- TUN -> encrypted UDP --------------------------------------------------------

    private async ValueTask OnTunPacketAsync(byte[] pkt, int len, CancellationToken ct)
    {
        _ctx.Stats.TunPacketSent(len);
        var span = pkt.AsSpan(0, len);
        // Spec #639: demux by the IP version nibble — the envelope and session layers are family-agnostic (no wire
        // change), so a v6 packet rides the same relay path; only the destination lookup reads a different offset.
        var ip = (span.Length > 0 ? span[0] >> 4 : (byte)0) switch
        {
            4 => IpV4.Destination(span),
            6 => IpV6.Destination(span),
            _ => null,
        };
        if (ip is null)
        {
            return;
        }

        var tapped = TapOutbound(span); // spec #300: the armed flow tap's flow (null — one volatile read — while disarmed)

        // A mesh member's overlay IP -> that peer. Otherwise, in full-tunnel mode (or for a configured resolver),
        // route it through an exit node — the policy's rule for the destination's domain when one is set.
        Peer? peer;
        var isDns = _dnsServers?.Contains(ip) == true;
        if (!isDns && _ipToNode.TryGetValue(ip, out var nodeIdHex))
        {
            peer = _peers.GetOrAdd(nodeIdHex, id => new Peer(Array.Empty<byte>()) { NodeIdHex = id });
        }
        else if (_ctx.Opt.FullTunnel || isDns)
        {
            // Plan traffic-rules-app-groups: a full-tunnel (non-DNS) TCP/UDP packet hands its flow to the pick so the host can name
            // the exit node its app is pinned to, and the fragments of a datagram whose first fragment it routed follow that one — only
            // while a hook is wired; without one this is a single null check, nothing parsed.
            // Plan macos-app-groups: with a LocalEgress sink wired, a "local" verdict (app, rule or default) leaves through this device
            // instead of a peer; not wired = one more null check, then today's order. #294: that dispatch is the router's Route,
            // and egress is the sink it captured once for this packet — the same delegate Reflect below delivers through.
            peer = _router.Route(span, ip, dns: isDns, out var reflect, out var refused, out var egress);
            if (refused)
            {
                tapped?.Record(FlowTapResult.VerdictRefused, null);
                _router.RefuseFiltered(span); // plan one-routing-table #283: a block row refused it — active refusal, counted, neither a delivery nor a silent drop (the refusal channel of plan internet-filter #161)
                return;
            }

            if (reflect)
            {
                tapped?.Record(FlowTapResult.VerdictReflected, null);
                _ctx.Stats.Reflected(); // not a drop: the minute `stats:` heartbeat counts it separately
                _router.Reflect(span, egress);
                return;
            }

            if (peer is null)
            {
                tapped?.Record(FlowTapResult.VerdictNoRoute, null);
                if (IsOverlaySpace(ip))
                {
                    _ctx.Stats.DropNoPeer(); // counted, not logged per packet — the minute `stats:` heartbeat shows it
                }
                else
                {
                    _ctx.Stats.DropNoExit();
                }
                return;
            }
        }
        else
        {
            tapped?.Record(FlowTapResult.VerdictNoRoute, null);
            if (IsOverlaySpace(ip))
            {
                _ctx.Stats.DropNoPeer();
            }
            else
            {
                _ctx.Stats.DropUnroutable(); // split mode, foreign destination — not tunneled by design
            }

            return; // 100.64.0.0/16
        }

        tapped?.Record(FlowTapResult.VerdictPeer, peer.NodeIdHex);
        await SendIpPacketAsync(peer, span.ToArray(), ct).ConfigureAwait(false);
    }

    // ---- Route trace (spec #300): the prediction from the walk itself, and the one-shot flow tap ----------------------

    /// <summary>The single flow-tap slot (spec #300): null while disarmed — the packet path's whole cost is one volatile read.</summary>
    private FlowTap? _flowTap;

    /// <summary>The outbound packet path's tap check (spec #300): the armed tap when <paramref name="pkt"/> belongs to its
    /// flow (counted there), else null. Disarmed it is one volatile read of a null field — no parse, no allocation.</summary>
    internal FlowTap? TapOutbound(ReadOnlySpan<byte> pkt) => Volatile.Read(ref _flowTap) is { } tap && tap.MatchOutbound(pkt) ? tap : null;

    /// <summary>The inbound delivery path's tap check (spec #300), right before the TUN write: counts an answer of the
    /// tapped flow. Disarmed it is one volatile read of a null field.</summary>
    internal void TapInbound(ReadOnlySpan<byte> pkt) => Volatile.Read(ref _flowTap)?.ObserveInbound(pkt);

    /// <summary>Where a data packet to <paramref name="dest"/> would go, explained (spec #300, route trace) — the packet path's
    /// own dispatch and walk (<see cref="EgressRouter"/>) run with a recorder, for a packet that no app names (app rows are not
    /// evaluated; the kernel's per-app slot is not consulted) and with the session's observed domains for the destination
    /// (<see cref="Options.DomainsFor"/>). No side effects: no stats, no fragment affinity, no refusal sent.
    /// A mesh member's address — or any overlay-space address on a session that does not tunnel the internet — is the mesh
    /// path: <see cref="RouteExplanation.ActionMesh"/> with source <see cref="RouteExplanation.SourceOverlay"/> and the owning
    /// member as the node; an overlay-space address no member owns on a full tunnel is reported the same way, naming the node
    /// the walk hands it to. A configured DNS resolver takes the DNS walk (rows never refuse it). A foreign destination on a
    /// split tunnel is not routed into the tunnel: <see cref="RouteExplanation.ActionLocal"/> with source
    /// <see cref="RouteExplanation.SourceNone"/>. A non-IPv4 destination answers <see cref="RouteExplanation.ActionNone"/>.</summary>
    public RouteExplanation ExplainRoute(IPAddress dest)
    {
        ArgumentNullException.ThrowIfNull(dest);
        var rec = new RouteTraceRecorder();
        if (dest.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            rec.Session("destination", "not IPv4 — the data plane is IPv4");
            return rec.NotIpv4();
        }

        var isDns = _dnsServers?.Contains(dest) == true;
        if (!isDns && _ipToNode.TryGetValue(dest, out var member))
        {
            rec.Session($"mesh member {member}", "the mesh path — sent to the member directly");
            return rec.Mesh(member);
        }

        var overlay = IpV4.IsOverlaySpace(dest);
        if (!_ctx.Opt.FullTunnel && !isDns)
        {
            rec.Session("destination", overlay ? "no mesh member owns this overlay address — dropped" : "split tunnel — not routed into the tunnel");
            return overlay ? rec.Mesh(null) : rec.NotTunneled();
        }

        if (isDns)
        {
            rec.Session("destination", "a configured DNS resolver — rows never refuse a DNS packet");
        }
        else if (overlay)
        {
            rec.Session("destination", "no mesh member owns this overlay address — the walk decides");
        }

        var explained = _router.Explain(dest, isDns, rec);
        return overlay && !isDns ? rec.Mesh(explained.NodeId) : explained;
    }

    /// <summary>Arms the one-shot flow tap (spec #300, route trace) for the flow to <paramref name="dest"/>:<paramref name="destPort"/>
    /// from the source port the caller binds with <see cref="IFlowTap.BindSourcePort"/>: the outbound TUN-packet path records
    /// the engine's FIRST verdict for a packet of that flow and counts its outbound packets; the inbound delivery path counts
    /// its answers. ONE tap at a time: arming while one is live throws <see cref="InvalidOperationException"/> — dispose the
    /// live one first. The tap disarms on Dispose or after <paramref name="ttl"/>, whichever comes first.</summary>
    /// <exception cref="ArgumentException"><paramref name="dest"/> is not IPv4.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="ttl"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">A tap is already armed.</exception>
    public IFlowTap ArmFlowTap(IPAddress dest, ushort destPort, TimeSpan ttl)
    {
        ArgumentNullException.ThrowIfNull(dest);
        if (dest.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            throw new ArgumentException("the data plane is IPv4 — a flow tap needs an IPv4 destination", nameof(dest));
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        var tap = new FlowTap(dest, destPort, t => Interlocked.CompareExchange(ref _flowTap, null, t));
        if (Interlocked.CompareExchange(ref _flowTap, tap, null) is not null)
        {
            throw new InvalidOperationException("a flow tap is already armed — dispose it first");
        }

        tap.StartTtl(ttl);
        return tap;
    }

    private void AccountExitTx(Peer peer, int bytes)
    {
        if (!peer.IsGateway)
        {
            return;
        }

        var t = _exitTraffic.GetOrAdd(peer.NodeIdHex, _ => new ExitTraffic(0, 0));
        _exitTraffic[peer.NodeIdHex] = t with { TxBytes = t.TxBytes + bytes };
    }

    private void AccountExitRx(Peer peer, int bytes)
    {
        if (!peer.IsGateway)
        {
            return;
        }

        var t = _exitTraffic.GetOrAdd(peer.NodeIdHex, _ => new ExitTraffic(0, 0));
        _exitTraffic[peer.NodeIdHex] = t with { RxBytes = t.RxBytes + bytes };
    }

    /// <summary>The pick with the unchanged order — for callers a refusal cannot apply to (state reads) or that simply
    /// delegate a refused packet onward; the packet path in <c>OnTunPacketAsync</c> takes the out-refused overload.
    /// #294: the walk itself is owned by <see cref="EgressRouter"/>.</summary>
    private Peer? PickExitPeer(IPAddress? destinationIp = null, FlowKey? flow = null) => _router.PickExitPeer(destinationIp, flow);

    /// <summary>True when the node is a CURRENTLY advertised exit gateway — directory membership plus the live flag, so a
    /// left or demoted peer stops being picked on its very next packet.</summary>
    private bool TryGetAdvertisedGateway(string nodeIdHex, out Peer? peer) => _dir.TryGetAdvertisedGateway(nodeIdHex, out peer);

    /// <summary>The "leave through this device" sink, live (plan macos-app-groups): starts as <see cref="Options.LocalEgress"/> and may be
    /// wired or cleared at any time — the macOS app mode wires it only once its pf reflection block is installed, which needs the overlay
    /// IP the node learns at registration, long after the options were fixed. Same contract as the option: null = a <c>local</c> verdict
    /// falls through to today's pick order; non-null = such a packet is handed to the sink. Wiring a sink on a node built without a flow
    /// hook allocates its fragment table on the spot.</summary>
    public Action<ReadOnlySpan<byte>>? LocalEgress
    {
        get => _router.LocalEgress;
        set => _router.LocalEgress = value;
    }

    /// <summary>The currently configured preferred gateway id (null = auto-pick). May be a non-node sentinel the client layer
    /// interprets itself (plan local-exit-node's "local") — such values are never advertised gateways, so <see cref="PickExitPeer"/>
    /// falls through to rules/default for them.</summary>
    public string? PreferredGatewayNodeId => _preferredGatewayNodeId;

    /// <summary>Snapshot of currently-known gateways for UI consumption.</summary>
    public IReadOnlyList<MeshPeer> GetAvailableGateways() =>
        _gateways.Values.Select(p => new MeshPeer(p.NodeIdHex, p.Hostname ?? "", p.OverlayIp?.ToString(), true, p.ClientVersion ?? "", OverlayIpv6: p.OverlayIpv6?.ToString())).ToList();

    /// <summary>The node id of the currently selected gateway — preferred if set and still advertising, then the policy's
    /// default (plan exit-node-domain-rules), else anchored/first available — or null when none. No destination IP is known
    /// here, so per-domain rules do not apply: this reports what UNMAPPED traffic leaves through.</summary>
    public string? ActiveGatewayNodeId => PickExitPeer()?.NodeIdHex;

    private void FireGatewaySelectionChanged()
    {
        var gateways = GetAvailableGateways();
        var active = ActiveGatewayNodeId;
        GatewaySelectionChanged?.Invoke(gateways, active);
    }

    private async Task SendIpPacketAsync(Peer peer, byte[] ipPacket, CancellationToken ct)
    {
        if (!peer.SessionReady)
        {
            lock (peer.OutQueue)
            {
                if (peer.OutQueue.Count >= MaxQueuedPackets)
                {
                    peer.OutQueue.Dequeue();
                    _ctx.Stats.DropQueueOverflow(); // the oldest queued packet is what actually dies
                }
                peer.OutQueue.Enqueue(ipPacket);
            }
            await StartHandshakeAsync(peer, ct).ConfigureAwait(false);
            if (peer.SessionReady)
            {
                // #431: the handshake may have completed between the SessionReady read above and the enqueue — a
                // racing reply or a responder drain installed the keys first, and StartHandshakeAsync just returned
                // without sending anything. Drain now so the packet never waits for the next flush; this also
                // delivers packets queued while the peer's key was still unknown, once a session exists.
                await FlushQueueAsync(peer).ConfigureAwait(false);
            }
            return;
        }

        var frame = peer.Send!.Seal(ipPacket);
        AccountExitTx(peer, ipPacket.Length);
        await SendFrameAsync(UdpType.Data, peer.NodeIdHex, frame, peer, ct).ConfigureAwait(false);
    }

    private async Task StartHandshakeAsync(Peer peer, CancellationToken ct)
    {
        if (peer.PubKey.Length != Crypto.KeyLen)
        {
            return; // identity still unknown to the directory — nothing to authenticate against
        }

        Handshake.PendingInitiator pending; byte[] m1; bool retrying;
        lock (peer)
        {
            if (peer.SessionReady)
            {
                return;
            }

            if (peer.Pending is not null && DateTime.UtcNow - peer.LastHandshakeAttemptUtc < _handshakeRetryAfter)
            {
                return; // in flight, still fresh
            }

            // Either no attempt yet or the previous one went unanswered (lost datagram / dead path): replace it and retry.
            (pending, m1) = Handshake.Initiate(_ctx.Keys.Private, peer.PubKey);
            retrying = peer.Pending is not null;
            peer.Pending = pending;
            peer.LastHandshakeAttemptUtc = DateTime.UtcNow;
        }
        if (retrying)
        {
            Diag?.Invoke($"udp: handshake to {peer.NodeIdHex} went unanswered — re-initiating");
        }

        await SendFrameAsync(UdpType.HsInit, peer.NodeIdHex, m1, peer, ct).ConfigureAwait(false);

        // Outage mode (plan lan-direct #178, spec step 4): while the control link is down the relayed HsInit goes into
        // the void — additionally bare-send it to the peer's on-link LAN candidates, where the other side (also in the
        // dark) is allowed to answer frames arriving at an endpoint the directory knew. While control is alive the
        // server stays the sole handshake carrier and this line never fires.
        if (_ctx.Opt.Direct && !ControlUp && ActiveTransport == DataTransport.Udp && peer.LanCandidates.Count > 0)
        {
            var m1Envelope = Wire.Encode(UdpType.HsInit, _ctx.Keys.Id, Identity.FromDisplay(peer.NodeIdHex), m1);
            foreach (var cand in peer.LanCandidates)
            {
                if (IsOnLink(cand.Address))
                {
                    await TrySendDirectAsync(m1Envelope, cand, peer, ct).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>Send a data-plane frame (handshake, Data, keepalive) to a peer — always through the server, which forwards
    /// it verbatim: over the data-link when the tcp transport is active, else as UDP to the server's relay port. A frame never
    /// goes straight to a peer's own address.</summary>
    private async Task SendFrameAsync(UdpType type, string dstNodeIdHex, byte[] body, Peer? peer, CancellationToken ct)
    {
        if (_udpPlane is null)
        {
            return; // no session yet: nothing the server could open
        }

        var envelope = Wire.Encode(type, _ctx.Keys.Id, Identity.FromDisplay(dstNodeIdHex), body);
        if (type == UdpType.Data && peer is not null && body.Length > 0)
        {
            peer.LastDataTxUtc = DateTime.UtcNow; // feeds the stale-session detector: every Data frame, keepalive probes included (a sealed probe is never empty), counts as sent — so unanswered probes stale an idle session to a vanished peer
        }

        if (ActiveTransport == DataTransport.Tcp)
        {
            // Tcp transport (plan tcp-data-transport): the envelope rides the data-link sealed under its session's link-c2s
            // key; the server relays it as if it had arrived on UDP. A down link drops it (counted) — handshake retries and
            // keepalives heal that.
            if (_pump.Current is { } link && link.Plane.Tx.Seal(envelope) is var sealedFrame && link.TryEnqueue(sealedFrame))
            {
                _ctx.Stats.LinkFrameSent(sealedFrame.Length);
            }
            else
            {
                _ctx.Stats.DropDataLink();
            }

            return;
        }

        if (SealDatagram(envelope) is not { } datagram)
        {
            return;
        }

        // plan lan-direct #178: the UDP plane may additionally speak straight to a same-subnet peer, and a PINNED peer is
        // served direct-only (the pin was earned by an authenticated frame; the relay copy stops). An unpinned peer with
        // on-link candidates gets a DUAL COPY — the relay send plus one bare envelope per candidate until one
        // authenticates. Handshakes never go direct while the control link is alive (task 04 gates the outage responder),
        // and the TCP data-link transport has no LAN plane — everything else stays byte-identical to today's relay path.
        var directData = _ctx.Opt.Direct && type == UdpType.Data && peer is not null && ActiveTransport == DataTransport.Udp;
        var pin = directData ? peer!.DirectEp : null;

        if (pin is null)
        {
            await _ctx.Udp.SendAsync(datagram, _ctx.Opt.ServerUdp, ct).ConfigureAwait(false);
            _ctx.Stats.UdpFrameSent(datagram.Length); // post-seal length: the bytes that actually went out
        }

        if (directData)
        {
            if (pin is { } ep)
            {
                if (!await TrySendDirectAsync(envelope, ep, peer!, ct).ConfigureAwait(false) && SealDatagram(envelope) is { } rescue)
                {
                    await _ctx.Udp.SendAsync(rescue, _ctx.Opt.ServerUdp, ct).ConfigureAwait(false); // the pinned interface died mid-session: this packet rides the relay, the next re-dual-copies
                    _ctx.Stats.UdpFrameSent(rescue.Length);
                }
            }
            else
            {
                foreach (var cand in peer!.LanCandidates)
                {
                    if (IsOnLink(cand.Address)) // the announced list is a hint, never authority: only our own subnets may be dialed
                    {
                        await TrySendDirectAsync(envelope, cand, peer!, ct).ConfigureAwait(false);
                    }
                }
            }
        }
    }

    /// <summary>One bare <see cref="Wire"/> envelope (no outer session seal — the peer-session AEAD inside is the whole
    /// authentication) to a peer's LAN endpoint. LAN candidates are speculative: a failure never throws (the relay copy
    /// covers it); a failed send TO THE PIN drops the pin — the caller's fallback re-covers the packet and the next send
    /// re-dual-copies — and reports the failure to the caller. Returns true when the datagram left.</summary>
    private async Task<bool> TrySendDirectAsync(byte[] envelope, IPEndPoint ep, Peer peer, CancellationToken ct)
    {
        try
        {
            await _ctx.Udp.SendAsync(envelope, ep, ct).ConfigureAwait(false);
            _ctx.Stats.DirectFrameSent(envelope.Length);
            return true;
        }
        catch (SocketException e)
        {
            if (peer.DirectEp is { } pin && pin.Equals(ep))
            {
                peer.DirectEp = null;
            }

            _ctx.DiagThrottle.Log(Diag, "lan-direct", $"lan: direct send to {peer.NodeIdHex}@{ep} failed ({e.SocketErrorCode}) — relay path continues");
            return false;
        }
    }

    /// <summary>Seal one <see cref="Wire"/> envelope under the current session's udp-c2s key (next seq, padding 0..32 so
    /// envelope + body stays under the MTU); null before the first registration.</summary>
    private byte[]? SealDatagram(byte[] envelope) => _udpPlane?.Tx.Seal(envelope);

    // ---- UDP receive -> TUN ------------------------------------------------------------

    private async Task UdpReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _ctx.Udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException e) when (!ct.IsCancellationRequested)
            {
                // This loop runs fire-and-forget: letting a socket error escape would end ALL receives silently (the
                // symptom: every handshake "went unanswered"). Log it, back off briefly so a persistent error can't spin, go on.
                _ctx.DiagThrottle.Log(Diag, "udp-receive", $"udp: receive failed ({e.SocketErrorCode}: {e.Message}) — loop continues");
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            try // a single malformed or foreign packet must never kill the receive loop — log and keep going
            {
                await HandleDatagramAsync(r.Buffer, remote: r.RemoteEndPoint as IPEndPoint).ConfigureAwait(false);
            }
            catch (CryptographicFailure) { /* forged handshake/data -> drop */ }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; } // teardown in flight — end the loop cleanly
            catch (ObjectDisposedException) when (ct.IsCancellationRequested) { break; } // tun/udp disposed by a racing teardown
            catch (Exception e) { _ctx.DiagThrottle.Log(Diag, "udp-receive-handler", $"udp: receive handler faulted ({e.GetType().Name}: {e.Message}) — frame dropped, loop continues"); }
        }
    }

    /// <summary>Parses one received data-plane datagram and dispatches it — shared by the UDP receive loop and the TCP
    /// data-link reader (plan tcp-data-transport). Every frame arrives via the server relay, so link frames follow the
    /// same rules as UDP ones; <paramref name="link"/> (the link it was read from, null for UDP) picks the plane that opens
    /// it — the link's session link-s2c key, else the session's udp-s2c key — and the traffic counter.
    /// Throws on handler faults — the caller's loop logs and continues.</summary>
    private async Task HandleDatagramAsync(byte[] buffer, DataLinkConn? link = null, IPEndPoint? remote = null)
    {
        var plane = link is null ? _udpPlane : link.Plane;
        if (plane is null || !plane.TryOpen(buffer, out var envelope) || !Wire.TryParse(envelope, out var env))
        {
            // Not sealed under our session (foreign traffic, stale keys after a reconnect) or a replay — dropped silently…
            // …on the data-link that silence ends (#631): the frame ARRIVED and is accounted — the receive/drain drop
            // stage (a stale rekey generation, a replay or foreign bytes), counted and narrated on a throttled line so
            // a storm run's diag tail can name it. UDP keeps the silent drop: foreign noise there is expected, and the
            // server counts its own relay drops.
            if (link is not null)
            {
                _ctx.Stats.LinkRxDrop();
                _ctx.DiagThrottle.Log(Diag, "link-rx", "tcp: data-link frame not openable under any live session key — dropped (stale rekey generation, replay or foreign)");
            }

            // …unless it is a LAN-direct peer frame: the bare envelope carrying its peer-session AEAD, from a non-server
            // source. Only what authenticates survives; everything else dies without a reply (plan lan-direct #178).
            if (_ctx.Opt.Direct && link is null && remote is not null && !remote.Equals(_ctx.Opt.ServerUdp))
            {
                await HandleDirectFrameAsync(buffer, remote).ConfigureAwait(false);
            }

            return;
        }

        if (link is not null)
        {
            _ctx.Stats.LinkFrameReceived(buffer.Length);
        }
        else
        {
            _ctx.Stats.UdpFrameReceived(buffer.Length);
        }

        switch (env.Type)
        {
            case UdpType.HsInit: await OnHandshakeInit(env.SrcId, env.Body.ToArray()).ConfigureAwait(false); break;
            case UdpType.HsReply: await OnHandshakeReply(env.SrcId, env.Body.ToArray()).ConfigureAwait(false); break;
            case UdpType.Data: await OnData(env.SrcId, env.Body.ToArray()).ConfigureAwait(false); break;
        }
    }

    /// <summary>A datagram that failed the outer session open and arrived from a non-server source (plan lan-direct #178):
    /// parse it as a bare envelope. Only <see cref="UdpType.Data"/> frames are handled, and only under the sender's
    /// peer-session AEAD — a bad AEAD, an unknown sender or our own id draws a silent drop and zero replies. Raw
    /// HsInit/HsReply on the direct line stay unhandled while the control link is alive: the server is the sole
    /// rendezvous, and answering handshakes on an unauthenticated line is the outage responder's gated job (task 04).</summary>
    private async Task HandleDirectFrameAsync(byte[] buffer, IPEndPoint from)
    {
        if (!Wire.TryParse(buffer, out var env) || !env.DstId.AsSpan().SequenceEqual(_ctx.Keys.Id) || env.SrcId.AsSpan().SequenceEqual(_ctx.Keys.Id))
        {
            return; // junk, not addressed to us, or our own packet reflected by a weird LAN
        }

        if (!_peers.TryGetValue(Identity.Display(env.SrcId), out var srcPeer))
        {
            return; // unknown source on the direct line: never handshake off it while control is up — silent
        }

        if (env.Type == UdpType.Data)
        {
            _ctx.Stats.DirectFrameReceived(buffer.Length); // socket-level receive, counted before the AEAD decision (mirrors the relay line)
            await OnData(env.SrcId, env.Body.ToArray(), directFrom: from).ConfigureAwait(false);
            return;
        }

        // Outage handshake responder (plan lan-direct #178, spec step 4). While the control link is alive the server is
        // the sole handshake carrier and this stays silent (the task-03 contract). During the outage a bare HsInit/HsReply
        // is served ONLY when it arrives from an endpoint the directory already recorded for the member it claims to be
        // from (the announced list is the whole allow-list) and the token bucket has room — everything else: silence.
        if (_ctx.Opt.Direct && (env.Type == UdpType.HsInit || env.Type == UdpType.HsReply) && !ControlUp
            && srcPeer.LanCandidates.Any(c => c.Address.Equals(from.Address)) && IsOnLink(from.Address))
        {
            _ctx.Stats.DirectFrameReceived(buffer.Length);
            if (env.Type == UdpType.HsInit)
            {
                if (!_hsBudget.TryAllow(from.Address.ToString(), DateTime.UtcNow))
                {
                    _ctx.DiagThrottle.Log(Diag, "lan-outage", $"lan: outage handshake budget spent for {from} — frame dropped");
                    return;
                }

                await OnDirectHandshakeInit(env.SrcId, env.Body.ToArray(), from).ConfigureAwait(false);
            }
            else if (srcPeer.Pending is not null)
            {
                await OnHandshakeReply(env.SrcId, env.Body.ToArray()).ConfigureAwait(false); // completes the in-flight initiator side, flushes the queue
            }
        }
    }

    /// <summary>Answer an HsInit that arrived bare on the LAN line during an outage (plan lan-direct #178) — the responder
    /// core mirrors <see cref="OnHandshakeInit"/> (including the simultaneous-open tie), but the HsReply goes straight
    /// back to the source socket instead of riding the (gone) server.</summary>
    private async Task OnDirectHandshakeInit(byte[] srcId, byte[] m1, IPEndPoint from)
    {
        Handshake done; byte[] msg2;
        try
        {
            (done, msg2) = Handshake.Respond(m1, _ctx.Keys.Private); // forged or stale m1 -> silent, exactly like the relay path
        }
        catch (CryptographicFailure)
        {
            return;
        }

        if (!Identity.Fingerprint(done.PeerStaticPub).AsSpan().SequenceEqual(srcId))
        {
            throw new CryptographicFailure("outage handshake claims a static key whose fingerprint is not the source id"); // #212: the caller drops it silently — never bind, never poison the peer entry
        }

        var peer = _peers.TryGetValue(Identity.Display(srcId), out var known) ? known : GetOrCreatePeer(srcId, done.PeerStaticPub);
        bool rekeyed;
        lock (peer)
        {
            if (peer.Pending is not null)
            {
                var cmp = _ctx.Keys.Public.AsSpan().SequenceCompareTo(peer.PubKey.AsSpan());
                if (cmp > 0)
                {
                    return; // simultaneous open: the higher static key keeps its initiator side and lets its own HsInit complete
                }

                peer.Pending = null;
            }

            rekeyed = peer.InstallSessionKeys(done.SendKey!, done.RecvKey!, _peerRekeyGrace); // spec #636: the replaced receive generation keeps opening for the grace
            peer.LastEncryptedRxUtc = DateTime.UtcNow;
            ArmPeerRekeyDeadline(peer); // armed at session completion — initial and rekey alike
        }

        if (rekeyed)
        {
            NotePeerRekeyCompleted(peer.NodeIdHex); // a re-handshake over a live session: one Debug line
        }

        await TrySendDirectAsync(Wire.Encode(UdpType.HsReply, _ctx.Keys.Id, srcId, msg2), from, peer, CancellationToken.None).ConfigureAwait(false);
        await FlushQueueAsync(peer).ConfigureAwait(false); // #431: the outage responder drains the packets queued for it — reply first, then the queue, exactly like the relay path
        _ctx.DiagThrottle.Log(Diag, "lan-outage", $"lan: answered an outage handshake from {peer.NodeIdHex}@{from}");
    }

    private async Task OnHandshakeInit(byte[] srcId, byte[] m1)
    {
        if (srcId.AsSpan().SequenceEqual(_ctx.Keys.Id))
        {
            return; // our own id (self-directed entry, relay loop) — never a session with ourselves
        }

        var (done, msg2) = Handshake.Respond(m1.ToArray(), _ctx.Keys.Private); // forged m1 -> CryptographicFailure, dropped silently by the caller's receive loop (#212)

        if (!Identity.Fingerprint(done.PeerStaticPub).AsSpan().SequenceEqual(srcId))
        {
            throw new CryptographicFailure("handshake claims a static key whose fingerprint is not the source id"); // #212: m1 does not prove the static — accepting a mismatch would poison the victim's peer entry forever (the directory only backfills EMPTY keys)
        }

        var nodeIdHex = Identity.Display(srcId);

        // #681: the tightened responder — handshake-driven peer-entry creation is gated on completion. A source the
        // directory does NOT already carry gets no entry and no keys on m1: the responder keys are held in the
        // transient pending structure and m2 goes out exactly as today. The entry materialises when the first Data
        // frame from that source opens under the pending keys (OnData) — the only observable end-to-end completion
        // evidence in the two-message exchange — and the pending expires after the handshake retry window if none
        // does, so an incomplete handshake (version-mismatched or not) leaves no directory peer entry behind. A
        // source the directory DOES carry keeps today's path verbatim: its entry is directory-driven, not
        // handshake-driven, so the gate does not apply — keys install on m1, the simultaneous-open tie-break runs,
        // and the queued-packet drain (#431) is unchanged.
        if (!_peers.TryGetValue(nodeIdHex, out var peer))
        {
            StorePendingResponderHandshake(nodeIdHex, done);
            await SendFrameAsync(UdpType.HsReply, nodeIdHex, msg2, peer: null, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        bool rekeyed;
        lock (peer)
        {
            if (peer.Pending is not null)
            {
                var cmp = _ctx.Keys.Public.AsSpan().SequenceCompareTo(peer.PubKey.AsSpan());
                if (cmp > 0)
                {
                    return; // simultaneous open: the higher static key keeps its initiator side and lets its own HsInit complete
                }

                peer.Pending = null;
            }

            rekeyed = peer.InstallSessionKeys(done.SendKey!, done.RecvKey!, _peerRekeyGrace); // spec #636: the replaced receive generation keeps opening for the grace
            peer.LastEncryptedRxUtc = DateTime.UtcNow; // a fresh handshake is proof of life — restarts the staleness clock
            ArmPeerRekeyDeadline(peer); // armed at session completion — initial and rekey alike
        }

        if (rekeyed)
        {
            NotePeerRekeyCompleted(nodeIdHex); // a re-handshake over a live session: one Debug line, not the "established" one
        }

        await SendFrameAsync(UdpType.HsReply, nodeIdHex, msg2, peer, CancellationToken.None).ConfigureAwait(false);
        await FlushQueueAsync(peer).ConfigureAwait(false); // #431: the responder drains the packets queued for it — the reply goes first, so the initiator holds the keys when the first Data frame arrives
    }

    private async Task OnHandshakeReply(byte[] srcId, byte[] m2)
    {
        var nodeIdHex = Identity.Display(srcId);
        if (!_peers.TryGetValue(nodeIdHex, out var peer) || peer.Pending is null)
        {
            return;
        }

        Handshake done;
        try { done = peer.Pending.Complete(m2); }
        catch (CryptographicFailure) { Diag?.Invoke($"udp: handshake reply from {nodeIdHex} failed verification — dropped"); return; } // forged/mismatched reply -> drop

        bool rekeyed;
        lock (peer)
        {
            rekeyed = peer.InstallSessionKeys(done.SendKey!, done.RecvKey!, _peerRekeyGrace); // spec #636: the replaced receive generation keeps opening for the grace
            peer.Pending = null;
            peer.LastEncryptedRxUtc = DateTime.UtcNow; // authenticated reply -> the link is alive, reset the staleness clock
            ArmPeerRekeyDeadline(peer); // armed at session completion — initial and rekey alike
        }

        if (rekeyed)
        {
            NotePeerRekeyCompleted(nodeIdHex); // a re-handshake over a live session: one Debug line, not the "established" one
        }
        else
        {
            Diag?.Invoke($"udp: secure channel to {nodeIdHex} established");
        }

        await FlushQueueAsync(peer).ConfigureAwait(false); // deliver IP packets buffered during the handshake
    }

    private async Task OnData(byte[] srcId, byte[] frame, IPEndPoint? directFrom = null)
    {
        var nodeIdHex = Identity.Display(srcId);
        Peer peer;
        byte[]? ipPacket;

        if (_peers.TryGetValue(nodeIdHex, out var known))
        {
            peer = known;
            lock (peer)
            {
                ipPacket = peer.OpenInbound(frame); // the current receive cipher, then any retained old generation still inside its grace (spec #636); null on auth failure / replay -> drop
            }

            if (ipPacket is null)
            {
                // #701: fall through to the pending table. An m1 that reached the responder before the
                // source's own PeerJoined left the responder keys pending (#681), and the PeerJoined has
                // since created a sessionless directory entry — so the completing Data frame lands here
                // with no receive key installed to open it. Offer the frame to the pending for the same
                // source: if it opens under the pending receive key, the entry's session keys materialise
                // from the pending (the very cipher that opened the frame, handed over as-is — its replay
                // window already carries this completing frame) and the frame is processed as inbound.
                // No pending — or a frame that does not open under one — draws today's silent drop.
                if (!_pendingResponders.TryGetValue(nodeIdHex, out var pending))
                {
                    _ctx.Stats.RxAuthFailed(); // counted, not logged per frame — the minute `stats:` heartbeat shows it
                    return;
                }

                lock (pending.Gate) // the same order as the unknown-source materialisation path below: Gate → peer — the only order over both
                {
                    if (pending.Recv.Open(frame) is not byte[] opened)
                    {
                        _ctx.Stats.RxAuthFailed(); // a known-pending source whose frame does not open — counted, not logged per frame; the pending stays, expiring on the retry window
                        return;
                    }

                    ipPacket = opened;
                    lock (peer)
                    {
                        peer.InstallSessionKeys(pending.Done.SendKey!, pending.Recv, _peerRekeyGrace); // the pending receive cipher is installed as-is — its replay window already accepted this completing frame
                        ArmPeerRekeyDeadline(peer);
                    }

                    _pendingResponders.TryRemove(nodeIdHex, out _);
                }
            }
        }
        else
        {
            // #681: no directory entry — only a pending responder handshake can materialise one. The first Data
            // frame from the source that opens under the pending receive key IS the completion evidence: materialise
            // the peer entry, install the keys (handing over the very cipher that opened the frame, so its replay
            // window carries the completing frame), and process the frame like any inbound. A frame that does not
            // open — or no pending at all — from a source the directory does not carry draws the same silent drop
            // as before (#212 posture: unknown sources never bind, never poison).
            if (!_pendingResponders.TryGetValue(nodeIdHex, out var pending))
            {
                return;
            }

            lock (pending.Gate)
            {
                if (pending.Recv.Open(frame) is not byte[] opened)
                {
                    _ctx.Stats.RxAuthFailed(); // a known-pending source whose frame does not open — counted, not logged per frame
                    return;
                }

                ipPacket = opened;
                peer = GetOrCreatePeer(srcId, pending.Done.PeerStaticPub);
                lock (peer)
                {
                    peer.InstallSessionKeys(pending.Done.SendKey!, pending.Recv, _peerRekeyGrace); // the pending receive cipher is installed as-is — its replay window already accepted this completing frame
                    ArmPeerRekeyDeadline(peer);
                }

                _pendingResponders.TryRemove(nodeIdHex, out _);
            }
        }

        peer.LastEncryptedRxUtc = DateTime.UtcNow; // the frame authenticated: this peer's session keys are live

        if (directFrom is not null)
        {
            peer.DirectEp = directFrom; // an AUTHENTICATED direct frame: the endpoint is proven reachable — pin it (the announced list never pins; plan lan-direct #178)
        }

        if (ipPacket.Length == 0)
        {
            // A keepalive probe from the peer's sweep: it already refreshed the liveness clock above.
            // Answer with our own keepalive so the sender knows we're alive (otherwise their stale-session
            // detector fires after 60s of one-way probes). Throttle: only reply if we haven't sent a
            // keepalive ourselves in the last half interval — this prevents runaway ping-pong (the prober's own
            // stamp is only an RTT old when our reply lands, so it never answers the answer) while still
            // answering every sweep probe: out-of-phase sweeps can deliver probes slightly less than one
            // interval apart, and a full-interval throttle would swallow every other reply (spec #318).
            if (peer.SessionReady && peer.Send is not null && DateTime.UtcNow - peer.LastKeepaliveTxUtc >= TimeSpan.FromTicks(_keepaliveInterval.Ticks / 2))
            {
                _ = SendFrameAsync(UdpType.Data, nodeIdHex, peer.Send.Seal(KeepaliveProbe), peer, CancellationToken.None);
                peer.LastKeepaliveTxUtc = DateTime.UtcNow;
            }
            return;
        }

        // The answer to our exit RTT probe (plan #190): an RTT sample for the ring, never traffic — it is swallowed here,
        // before the anti-spoof verdict and the TUN write, so the host's stack never sees an echo it did not send.
        if (IcmpProbe.IsPeerEchoReply(ipPacket))
        {
            _prober.RecordReply(nodeIdHex, peer.OverlayIp, ipPacket);
            return;
        }

        // Anti-spoofing: AEAD proved which peer sent this, not that the inner source is theirs.
        var verdict = InboundSourcePolicy.Evaluate(ipPacket, peer.OverlayIp, peer.IsGateway, peer.OverlayIpv6); // spec #639: the peer's /128 overlay IPv6 — the v6 branch's "src == sender's" comparison
        if (verdict != InboundSourceVerdict.Allow)
        {
            _ctx.Stats.DropSpoofedSource();
            var now = DateTime.UtcNow;
            if (now - peer.LastSpoofDiagUtc >= SpoofDiagThrottle) // counted every time, logged at most once per peer per window
            {
                peer.LastSpoofDiagUtc = now;
                Diag?.Invoke($"udp: dropped packet from {nodeIdHex} — {verdict} src={InboundSourcePolicy.DescribeSource(ipPacket)}");
            }
            return;
        }

        AccountExitRx(peer, ipPacket.Length);

        _ctx.Stats.TunPacketReceived(ipPacket.Length);
        TapInbound(ipPacket); // spec #300: an answer of the tapped flow (one volatile read while disarmed)
        _ctx.Tun.Write(ipPacket);
    }

    /// <summary>Periodic data-plane sweep: tear down sessions that stopped answering with authenticated frames (the peer
    /// restarted — its counters/keys reset, so our traffic now fails AEAD silently forever) and probe every peer we have not
    /// heard from for ¾ of a keepalive interval.
    /// Session-ready peers get an encrypted empty-Data keepalive; not-yet-sessioned ones are left to the handshake.</summary>
    private async Task KeepaliveSweepAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(_keepaliveInterval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }

            ExpirePendingResponderHandshakes(); // #681: an incomplete handshake leaves nothing behind — drop pending responder keys older than the retry window

            foreach (var peer in _peers.Values)
            {
                if (peer.SessionLooksStale(_staleSessionAfter))
                {
                    // Drop only the dead session: the relay follows the restarted peer's fresh ObservedUdp on its own.
                    // The direct pin goes with it — after a restart the peer may sit behind a different interface (plan lan-direct #178).
                    // The retained rekey receive generations go with the keys (spec #636): a fresh session starts a fresh lineage.
                    lock (peer) { peer.TearDownSession(); }
                    peer.DirectEp = null;
                    _ctx.Stats.NoteStaleSession();
                    Diag?.Invoke($"udp: session to {peer.NodeIdHex} went stale (no authenticated reply for {(int)_staleSessionAfter.TotalSeconds}s) — torn down, re-handshaking on next packet");
                    continue; // re-handshake on the next packet before probing
                }

                if (!peer.SessionReady && peer.PubKey.Length != Crypto.KeyLen)
                {
                    continue; // placeholder without an identity: nothing we can do yet
                }

                try
                {
                    if (peer.SessionReady)
                    {
                        // Probe on RX silence, whatever we send (spec #318): a steady one-way flow keeps our tx busy while the
                        // peer answers nothing, so only a probe it answers (OnData) keeps SessionLooksStale from firing. Two-way
                        // traffic refreshes the rx clock and needs no probe; one sweep sends at most one probe per peer. The
                        // threshold is ¾ of the interval, not the full interval: the sweep itself runs once per interval, so a
                        // full-interval threshold lets a peer that went quiet just after one sweep wait two sweeps for its probe
                        // (rx age up to 2×interval + reply RTT); at ¾ the next sweep always catches it.
                        var send = peer.Send;
                        if (send is not null && DateTime.UtcNow - peer.LastEncryptedRxUtc >= TimeSpan.FromTicks(_keepaliveInterval.Ticks * 3 / 4))
                        {
                            await SendFrameAsync(UdpType.Data, peer.NodeIdHex, send.Seal(KeepaliveProbe), peer, ct).ConfigureAwait(false);
                            peer.LastKeepaliveTxUtc = DateTime.UtcNow;
                        }
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException) { /* transient socket error; next sweep retries */ }

                if (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    // ---- Peer-session rekey loop (spec #636) ----------------------------------------------------------------

    /// <summary>Peer-session rekey loop: sleeps until the nearest armed deadline — or until an install wakes
    /// it early (a new session or a completed rekey armed one) — then rekeys every established peer whose
    /// deadline has come. The handshake itself completes on the existing reply path (<see cref="OnHandshakeReply"/>),
    /// which installs the fresh pair and re-arms the deadline; the loop never blocks on it. A rekey left
    /// unanswered past the handshake retry window is re-initiated on a later pass — the session keeps working
    /// on the old keys meanwhile ("tolerated or retried", spec #636). Ends when <paramref name="ct"/> ends.</summary>
    private async Task PeerRekeyLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var next = DateTime.MaxValue; // the nearest armed deadline; MaxValue = none armed (sleep on the wake)
            foreach (var peer in _peers.Values)
            {
                if (peer.SessionReady && peer.NextRekeyUtc > DateTime.MinValue && peer.NextRekeyUtc < next)
                {
                    next = peer.NextRekeyUtc;
                }
            }

            if (next == DateTime.MaxValue)
            {
                try { await _peerRekeyWake.WaitAsync(ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; } // shutting down
                continue; // a wake implies an install armed a deadline — recompute and sleep until it
            }

            var wait = next - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadlineCts.CancelAfter(wait);
                try { await _peerRekeyWake.WaitAsync(deadlineCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* the deadline elapsed — scan below */ }
                catch (OperationCanceledException) { return; } // shutting down
            }

            var now = DateTime.UtcNow;
            foreach (var peer in _peers.Values)
            {
                if (!peer.SessionReady || peer.NextRekeyUtc <= DateTime.MinValue || peer.NextRekeyUtc > now)
                {
                    continue; // no session, not armed, or not due yet
                }

                try { await InitiatePeerRekeyAsync(peer, ct).ConfigureAwait(false); }
                catch (Exception e) when (e is not OperationCanceledException) { /* transient socket error; the retry horizon re-initiates */ }
            }
        }
    }

    /// <summary>Start one peer rekey: a fresh XK handshake — fresh ephemerals, so fresh `ee` — to an
    /// ESTABLISHED peer through the same relayed HsInit path the initial handshake rides; the directory entry
    /// supplies the responder's static. The session keeps working on its old keys until the reply completes
    /// the rekey and the fresh pair is installed (<see cref="OnHandshakeReply"/>). Sets <c>peer.Pending</c> so
    /// the simultaneous-open tie-break and the reply path treat the rekey exactly like an in-flight initial
    /// handshake; the deadline moves to the retry horizon, so a completed rekey re-arms at install and a stuck
    /// one is replaced here on a later pass.</summary>
    private async Task InitiatePeerRekeyAsync(Peer peer, CancellationToken ct)
    {
        if (peer.PubKey.Length != Crypto.KeyLen)
        {
            return; // identity still unknown to the directory — nothing to authenticate against (same gate as StartHandshakeAsync)
        }

        Handshake.PendingInitiator pending; byte[] m1;
        lock (peer)
        {
            if (!peer.SessionReady)
            {
                return; // the session went away between the scan and here — nothing to rekey
            }

            if (peer.Pending is not null && DateTime.UtcNow - peer.LastHandshakeAttemptUtc < _handshakeRetryAfter)
            {
                return; // a rekey is in flight and still fresh
            }

            (pending, m1) = Handshake.Initiate(_ctx.Keys.Private, peer.PubKey);
            peer.Pending = pending;
            peer.LastHandshakeAttemptUtc = DateTime.UtcNow;
            peer.NextRekeyUtc = DateTime.UtcNow + _handshakeRetryAfter; // in flight: look again at the retry horizon — install re-arms on completion
        }

        await SendFrameAsync(UdpType.HsInit, peer.NodeIdHex, m1, peer, ct).ConfigureAwait(false);
    }

    /// <summary>Arm (or re-arm) the peer's rekey deadline at session completion (spec #636): the interval plus
    /// per-peer jitter, so the rekeys of many peers do not synchronize onto one tick. Off (the seam at Zero) =
    /// never armed — one key set for the session's lifetime. Caller holds <c>lock (peer)</c>.</summary>
    private void ArmPeerRekeyDeadline(Peer peer)
    {
        if (_peerRekeyInterval <= TimeSpan.Zero)
        {
            return; // off: no rekey ever fires
        }

        peer.NextRekeyUtc = DateTime.UtcNow + JitteredPeerRekeyInterval(_peerRekeyInterval);
        try { _peerRekeyWake.Release(); } catch (SemaphoreFullException) { /* a wake is already pending — the scan re-reads every deadline */ }
    }

    /// <summary>±20% per-peer jitter of the rekey interval: N peers × 5-min rekeys would otherwise land on one
    /// tick every 5 minutes (the spec's churn mitigation — the handshake costs ≈1–5 ms, and the control plane
    /// already carries the same cadence per client).</summary>
    private static TimeSpan JitteredPeerRekeyInterval(TimeSpan interval) =>
        TimeSpan.FromTicks((long)(interval.Ticks * (0.8 + 0.4 * Random.Shared.NextDouble()))); // [0.8, 1.2) × interval

    /// <summary>One Debug line per completed peer rekey (event-based, never per-packet — the Diag discipline
    /// above) plus the counter the tests and hosts read.</summary>
    private void NotePeerRekeyCompleted(string nodeIdHex)
    {
        Interlocked.Increment(ref _peerRekeys);
        Diag?.Invoke($"udp: session to {nodeIdHex} rekeyed — fresh keys, the replaced receive generation kept for the grace");
    }

    private async Task FlushQueueAsync(Peer peer)
    {
        while (true)
        {
            byte[]? pkt = null;
            lock (peer.OutQueue)
            {
                if (peer.OutQueue.Count > 0 && peer.SessionReady)
                {
                    pkt = peer.OutQueue.Dequeue();
                }
                else
                {
                    break;
                }
            }

            var frame = peer.Send!.Seal(pkt!);
            await SendFrameAsync(UdpType.Data, peer.NodeIdHex, frame, peer, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // ---- control plane (heartbeat, directory updates, auto-reconnect) -----------------

    /// <summary>What a silently refused handshake surfaces as (the server closed right after m1 — it never says why): the text of
    /// every <see cref="HandshakeRejectedException"/>, carried verbatim into the client's status line and connect-failure event.</summary>
    public const string HandshakeRefusedMessage = "the server did not accept the connection — the device may be revoked, or the config is outdated / the server key changed; import a new config";

    /// <summary>#294: the directory arms of the supervisor's frame switch (moved here verbatim — the presence upsert /
    /// removal / update-push); the control link calls this for every <see cref="PeerJoined"/> / <see cref="PeerLeft"/> /
    /// <see cref="UpdateNotify"/> control frame.</summary>
    private void HandleControlFrame(ControlMessage msg)
    {
        switch (msg)
        {
            case PeerJoined j:
                bool isNew = !_peers.ContainsKey(j.Peer.NodeIdHex);
                UpsertPeer(j.Peer.NodeIdHex, Convert.FromHexString(j.Peer.PubKeyHex), j.Peer.OverlayIp, j.Peer.Hostname, j.Peer.Gateway, j.Peer.ClientVersion, lanAddresses: j.Peer.LanAddresses ?? [], transport: j.Peer.Transport, overlayIpv6Str: j.Peer.OverlayIpv6); // plan lan-direct #178: the directory's LAN endpoint claims (empty = none); plan tcp-badge #186: the declared transport (null = udp); spec #639: the member's /128 overlay IPv6 (null = v4-only member)
                if (isNew)
                {
                    PeerPresenceChanged?.Invoke(new MeshPresence(j.Peer.NodeIdHex, j.Peer.Hostname ?? "", j.Peer.OverlayIp, true, j.Peer.ClientVersion ?? "")); // first sight = join; later ones are re-registrations
                }

                if (j.Peer.Gateway)
                {
                    FireGatewaySelectionChanged();
                }

                break;

            case PeerLeft left when _peers.TryRemove(left.NodeIdHex, out var gone):
                RemoveDepartedPeer(left.NodeIdHex, gone);
                break;

            case UpdateNotify un: // plan update-push-on-publish: runtime announcement push — dedup and event semantics live in SetUpdate (same as the registration seed)
                SetUpdate(un.Announcement);
                break;
        }
    }

    /// <summary>Drops the current control connection so the supervisor reconnects immediately — used when the platform
    /// reports a network change (Wi-Fi -> LTE) instead of waiting out the dead-link deadline on the old path.
    /// #294: the control link disposes its own socket.</summary>
    public void ForceReconnect() => _control.ForceReconnect();

    /// <summary>Skips the reconnect backoff while the control link is down so the supervisor redials now — used when the
    /// platform reports a new network (Android OnAvailable). No-op on a healthy link, unlike <see cref="ForceReconnect"/>
    /// (spec #318).</summary>
    public void WakeReconnect() => _control.WakeReconnect();

    /// <summary>Periodically ask the server for our observed public endpoint, keeping its relay target and our NAT binding fresh. On the tcp
    /// transport no probe is sent (the node has no UDP presence) — the loop only keeps the stats heartbeat; it resumes
    /// probing if a later registration falls back to UDP.</summary>
    private async Task WhoAmILoopAsync(CancellationToken ct)
    {
        var envelope = Wire.Encode(UdpType.WhoAmI, _ctx.Keys.Id, Array.Empty<byte>(), ReadOnlySpan<byte>.Empty);
        for (var tick = 0; !ct.IsCancellationRequested; tick++)
        {
            var tcp = ActiveTransport == DataTransport.Tcp;
            if (!tcp && SealDatagram(envelope) is { } probe) // sealed per probe: every datagram needs its own seq (a repeat is a replay), under the CURRENT session
            {
                try { await _ctx.Udp.SendAsync(probe, _ctx.Opt.ServerUdp, ct).ConfigureAwait(false); } catch { /* transient */ }
            }

            if (_ctx.Opt.Diag is not null && tick % 6 == 5) // ~every minute: a heartbeat of the data plane so "connected but silent" is visible in logs
            {
                Diag?.Invoke(FormatStatsHeartbeat(tcp));
            }

            try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>The minute data-plane heartbeat line (<see cref="WhoAmILoopAsync"/>): frame counters, the data-link state and
    /// send-queue depth on the tcp transport, the local drop counters that replaced the per-packet drop lines (no-peer,
    /// no-exit, auth-failed, spoofed, data-link — plus #631's split stages link-queue and link-rx), and the packets handed
    /// to <see cref="Options.LocalEgress"/> (reflected, plan macos-app-groups).</summary>
    internal string FormatStatsHeartbeat(bool tcp)
    {
        // #631: the data-link part carries the send-queue DEPTH (q=) next to the up/down state — the stall/backpressure
        // evidence between "the queue overflow dropped it" and "the kernel stalled it" (a deep q with no drops is a stall).
        var linkPart = tcp ? $", link tx={_ctx.Stats.LinkFramesSent} rx={_ctx.Stats.LinkFramesReceived} q={_pump.LinkQueuedFrames} {(_pump.IsUp ? "up" : "down")}" : "";
        var t = _ctx.Stats.Snapshot();
        return $"stats: udp tx={_ctx.Stats.UdpFramesSent} rx={_ctx.Stats.UdpFramesReceived}{linkPart}, peers={_peers.Count}, control={(_control.IsUp ? "up" : "down")}, transport={(tcp ? "tcp" : "udp")}"
            + $", drops no-peer={t.DropNoPeer} no-exit={t.DropNoExit} auth-failed={t.RxAuthFailed} spoofed={t.DropSpoofedSource} data-link={_ctx.Stats.DataLinkDrops}"
            + $" link-queue={_ctx.Stats.DataLinkQueueDrops} link-rx={_ctx.Stats.LinkRxDrops}" // #631 per-stage drop attribution: send-queue evictions and receive/drain open failures, split out of the two counters above
            + $", reflected={_ctx.Stats.ReflectedPackets}" // plan macos-app-groups: LocalEgress deliveries (always 0 unless wired)
            + $", refused-filter={t.RefusedFilterBlocked}" // plan internet-filter #161: refusals (always 0 unless the filter is armed)
            + (_ctx.Opt.Direct ? $", direct tx={_ctx.Stats.DirectFramesSent} rx={_ctx.Stats.DirectFramesReceived}" : ""); // plan lan-direct #178: the LAN line (relay tx already counts a dual-copy's relay half; pinned peers move off the relay line entirely)
    }

    // ---- helpers ---------------------------------------------------------------------

    private Peer GetOrCreatePeer(byte[] srcId, byte[] pubKey) => _peers.GetOrAdd(Identity.Display(srcId), id => new Peer(pubKey) { NodeIdHex = id });

    /// <summary>#681: a transient responder-side pending handshake — the keys an HsInit produced for a source the
    /// directory does NOT already carry, held instead of creating a peer entry or installing keys. <see cref="Recv"/>
    /// is the receive cipher built from the handshake's recv key at m1 time: it admits the completing Data frame and
    /// its replay window carries that frame, so materialising hands the very cipher over (the frame is not replayable
    /// through the fresh-entry boundary). <see cref="CreatedUtc"/> drives the expiry (the handshake retry window).
    /// <see cref="Gate"/> serialises one pending's completion open + materialisation — <see cref="CipherState.Open"/>'s
    /// check-and-mark is not atomic, and the receive loop's single-threaded dispatch is the norm but not a guarantee
    /// across a transport switch.</summary>
    private sealed class PendingResponderHandshake(Handshake done)
    {
        public readonly Handshake Done = done;
        public readonly CipherState Recv = new(done.RecvKey!);
        public readonly DateTime CreatedUtc = DateTime.UtcNow;
        public readonly object Gate = new();
    }

    /// <summary>#681: hold an m1's responder keys for a source the directory does not carry — no peer entry, no
    /// installed keys, until the completing Data frame materialises them (or the retry window expires them). A fresh
    /// m1 for the same source replaces any earlier pending (its ephemerals are the freshest).</summary>
    private void StorePendingResponderHandshake(string nodeIdHex, Handshake done)
        => _pendingResponders[nodeIdHex] = new PendingResponderHandshake(done);

    /// <summary>#681: drop pending responder handshakes older than the handshake retry window — an incomplete
    /// handshake leaves nothing behind. Runs on the keepalive sweep; the pending table is otherwise bounded by the
    /// sources that knock, and an expired pending only costs the next m1 a fresh one (the initiator re-initiates).</summary>
    private void ExpirePendingResponderHandshakes()
    {
        if (_pendingResponders.IsEmpty)
        {
            return;
        }

        var horizon = DateTime.UtcNow - _handshakeRetryAfter;
        foreach (var (nodeIdHex, pending) in _pendingResponders)
        {
            if (pending.CreatedUtc <= horizon)
            {
                _pendingResponders.TryRemove(nodeIdHex, out _);
            }
        }
    }

    /// <summary>Stamps SO_MARK on a socket so an ip rule can route idnet's own traffic around the TUN (full-tunnel
    /// loop avoidance). Needs CAP_NET_ADMIN — best-effort, ignored otherwise (see <see cref="SocketMarking"/>).</summary>
    internal static bool TryMark(Socket s) => SocketMarking.TryMark(s, SocketMark); // internal for DataLinkPump (#294) — same marking rule for every socket we dial


    public async ValueTask DisposeAsync()
    {
        _ctx.Disposed = true;
        _pump.Stop(); // closes the data-link socket — the server unbinds it
        _ctx.Udp.Dispose();
        _control.Close(); // closing the control socket makes the server observe our departure and broadcast PeerLeft
        await Task.CompletedTask;
    }
}
