using System.Collections.Concurrent;
using System.Net;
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

/// <summary>Round-trip to the coordination server measured on the control heartbeat pongs (plan client-web-ui-server-ping).
/// <see cref="LastMs"/> is the most recent sample; <see cref="AvgMs"/> is the ring mean and <see cref="JitterMs"/> its mean
/// absolute deviation over the last 12 samples — both null until at least 2 samples exist; <see cref="AtUtc"/> is when the
/// last sample was taken. The whole snapshot is null until the first sample.</summary>
public sealed record ControlRttSample(double? LastMs, double? AvgMs, double? JitterMs, DateTime? AtUtc);

/// <summary>The mesh agent. Wires a TUN device to an encrypted UDP data plane, discovering peers through the
/// coordination server and falling back to server relay when a direct path cannot be established.</summary>
public sealed class MeshNode : IAsyncDisposable
{
    /// <summary>Socket firewall mark stamped on this node's own sockets in full-tunnel mode, so the kernel can route
    /// idnet's control/data-plane traffic out the real gateway (via an ip rule) instead of back into the TUN.</summary>
    public const int SocketMark = 0x4944; // "ID"

    /// <param name="ProtectSocket">Platform hook to exempt our own sockets from the TUN (called on both the UDP data-plane
    /// and TCP control sockets before use). Android passes VpnService.Protect — without it a full-tunnel VPN loops its own
    /// traffic back into the tunnel. Linux relies on SO_MARK policy routing instead, so here this can stay null.</param>
    /// <param name="Access">Optional per-peer access rules (plan mesh-inter-device-access): consulted for every packet whose
    /// destination resolves to a known peer; blocked packets are dropped silently and counted in DropAccessBlocked. Null = allow all.</param>
    /// <param name="GatewayCandidatesFor">Optional per-destination exit-node candidates (plan exit-node-domain-rules): the host's
    /// closure maps the destination IP to its observed domains and returns matching policy gateways in priority order — first
    /// consulted after a runtime preference, before the anchored/first-available tail. Called with null when no destination is
    /// known (the "which gateway is active" state read). Null delegate or empty result = no opinion: behavior stays byte-identical
    /// to before this feature.</param>
    /// <param name="RuleGatewaysFor">Optional per-destination RULE gateways (plan rules-override-gateway-pick): only the
    /// gateways of rules matching the destination's observed domains, file order, never the default. Consulted FIRST in
    /// the pick — above the runtime preference — so a matched domain follows its rule whatever node is selected; empty
    /// (unmapped / no match) or a null delegate leaves the legacy order untouched.</param>
    /// <param name="LanSubnets">Optional LAN CIDRs this device can reach on its physical interfaces (plan exit-node-lan-access):
    /// sent in Register — sanitized, and only while <see cref="AdvertiseGateway"/> is active — so peers route per-subnet to us.
    /// Null/empty = advertise nothing; the pick path of OTHER nodes consumes what we send through their directory.</param>
    /// <param name="Transport">Data-plane transport (plan tcp-data-transport). <see cref="DataTransport.Tcp"/> carries every
    /// frame over a TCP data-link to the server (relay-only, no UDP datagrams) — when the server offers one
    /// (<c>Registered.DataToken</c>); otherwise the node silently runs on UDP. See <see cref="ActiveTransport"/>.</param>
    /// <param name="PingInterval">Optional shrink of the control-heartbeat cadence (plan client-web-ui-server-ping) for tests
    /// that force heartbeats quickly — the heartbeat-pong RTT snapshot rides those pings. Null = the unchanged 15 s default;
    /// production behaviour stays byte-identical.</param>
    /// <param name="Stealth">Anti-DPI sealing of control TCP frames and UDP datagrams. Defaults to TRUE: always true for real
    /// clients since plan control-channel-stealth-always-on; false only for the embedded exit's loopback link and mixed-mode tests.</param>
    /// <param name="FlowGatewayFor">Optional per-flow app gateway (plan traffic-rules-app-groups): the host's answer to "which exit
    /// node is THIS flow's app pinned to" — a node id, or null for no opinion. Consulted FIRST in the pick — above
    /// <see cref="RuleGatewaysFor"/> and the runtime preference — for non-DNS IPv4 TCP/UDP packets of a full tunnel only; an
    /// offline / unknown id, or a destination inside a live advertised LAN subnet, leaves the unchanged order in charge. Runs on
    /// the packet path: it must be cheap. Null (the server's embedded exit node, exit-node sessions, Mesh only, hosts without app
    /// identity) = one null check per packet, nothing parsed.</param>
    /// <param name="LocalEgress">Optional "leave through this device" sink for a full tunnel's packets (plan macos-app-groups — the macOS
    /// app mode, where a direct verdict goes to the local relay: TCP is written back into the utun for pf to <c>route-to</c> over
    /// <c>lo0</c> to the relay's listener, UDP and ICMP echo leave on the relay's own sockets — all out the physical interface). When wired,
    /// a non-DNS packet that is not addressed to a mesh member, not in the overlay space and not inside a live advertised LAN subnet gets a
    /// <see cref="LocalGatewayId"/> verdict from the flow's app (<see cref="FlowGatewayFor"/>), else from its first live matching rule,
    /// else from the effective default (the runtime preference, else the policy default) — and is handed here instead of to a peer
    /// (counted as <c>reflected</c> in the minute <c>stats:</c> line, never as a drop). An <see cref="Action{T}"/> over the packet span
    /// because the outbound path holds the packet as a span of the TUN pump's pooled buffer: the span is valid only during the call, so
    /// the sink must consume it synchronously (hand it to the relay / write it to the TUN) and must not throw. Null (every host but macOS app mode) = today's
    /// pick order — a <c>local</c> answer falls through — at the cost of one null check per full-tunnel packet.</param>
    public sealed record Options(IPEndPoint ServerControlTcp, IPEndPoint ServerUdp, bool ForceRelay = false,
        bool AdvertiseGateway = false, bool FullTunnel = false, Func<Socket, bool>? ProtectSocket = null, bool Stealth = true,
        Action<string>? Diag = null, IReadOnlyList<IPAddress>? DnsServers = null, string? NetworkId = null, string? Name = null, TimeSpan? KeepaliveInterval = null,
        string? PreferredGatewayNodeId = null, PeerAccessPolicy? Access = null, Func<IPAddress?, IReadOnlyList<string>?>? GatewayCandidatesFor = null,
        Func<IPAddress?, IReadOnlyList<string>>? RuleGatewaysFor = null, IReadOnlyList<string>? LanSubnets = null, DataTransport Transport = DataTransport.Udp,
        TimeSpan? PingInterval = null, Func<FlowKey, string?>? FlowGatewayFor = null, Action<ReadOnlySpan<byte>>? LocalEgress = null)
    {
        /// <summary>Test seam: which path <see cref="SendFrameAsync"/> took for each non-Data frame (handshakes, pings…) — the
        /// structured replacement for the per-frame route diag lines, which are no longer logged. Null in production.</summary>
        internal Action<UdpType, string, SendRoute, IPEndPoint?>? SendRouteTrace { get; init; }
    }

    /// <summary>The "this device" gateway sentinel as the hooks hand it over — the same value as the client's
    /// <c>IdNet.Client.Tunnel.Gateway.Local</c> (plan local-exit-node). Never an advertised node id: without
    /// <see cref="Options.LocalEgress"/> it falls through the pick like an offline node; with it, it is a <b>local</b> verdict (plan
    /// macos-app-groups).</summary>
    public const string LocalGatewayId = "local";

    /// <summary>The path a frame left by (<see cref="Options.SendRouteTrace"/>).</summary>
    internal enum SendRoute
    {
        ConfirmedEndpoint, // raw UDP to the peer's confirmed direct endpoint
        CandidateEndpoint, // raw UDP to the newest known candidate endpoint
        DataLink,          // tcp transport: over the data-link, relayed by the server
        ServerRelay,       // UDP to the server's relay port
    }

    private readonly KeyPair _kp;
    private readonly byte[] _psk;
    private readonly ITun _tun;
    private readonly Options _opt;
    private volatile IReadOnlyList<IPAddress>? _dnsServers;
    private readonly UdpClient _udp = new(AddressFamily.InterNetwork); // bound to an ephemeral port in the ctor

    /// <summary>Full-tunnel loop-avoidance for raw P2P sends: true when this socket's traffic provably bypasses our own
    /// tunnel — Linux SO_MARK applied, or Android VpnService.protect. Otherwise (macOS full tunnel has no per-socket routing
    /// exclusion) a "direct" datagram to an internet endpoint matches the /1 default routes and re-enters utun: it gets
    /// encapsulated by whatever gateway is active at that moment, so switching the preferred gateway to that very peer
    /// blackholes all traffic to it (self-referential encapsulation). When false, SendFrameAsync relays every P2P frame.</summary>
    private readonly bool _directSendsBypassTunnel;

    /// <summary>Whether raw "direct" sends from the data socket bypass our own tunnel (see field above). Test hook — also
    /// what makes full-tunnel nodes on unmarked platforms relay-only instead of self-encapsulating.</summary>
    public bool DirectSendsBypassTunnel => _directSendsBypassTunnel;

    /// <summary>Whether a frame may go out raw to a peer endpoint (confirmed or candidate) instead of via the server:
    /// the socket exemption holds, relay is not forced, and the data plane runs on UDP — tcp transport is relay-only.</summary>
    private bool DirectSendsAllowed => _directSendsBypassTunnel && !_opt.ForceRelay && ActiveTransport == DataTransport.Udp;

    // ---- TCP data-link state (plan tcp-data-transport) ----
    private volatile int _activeTransport;           // (int)DataTransport — Tcp only while the server advertised a DataToken
    private volatile string? _dataToken;             // the latest registration's Registered.DataToken (null = server offers no data-link)
    private bool _noDataLinkLogged;                  // the "server has no tcp data-link" fallback line is logged once per node
    private volatile DataLinkConn? _link;            // the live data-link (null while down)
    private CancellationTokenSource? _linkCts;       // the current link supervisor's lifetime — cancelled on control loss / re-registration / dispose
    private readonly object _linkGate = new();
    private volatile bool _disposed;

    /// <summary>The effective data-plane transport: <see cref="DataTransport.Tcp"/> only while <see cref="Options.Transport"/>
    /// asks for it AND the server advertised a data-link at the last registration; else <see cref="DataTransport.Udp"/>
    /// (also before the first registration).</summary>
    public DataTransport ActiveTransport => (DataTransport)_activeTransport;

    /// <summary>Test hook — whether the TCP data-link is currently connected and accepted.</summary>
    internal bool DataLinkUp => _link is not null;

    /// <summary>Test hook — UDP data-plane frames this node sent (tcp transport must keep this at zero).</summary>
    internal long UdpFramesSent => _stats.UdpFramesSent;

    /// <summary>Test hook — frames this node sent over its TCP data-link.</summary>
    internal long LinkFramesSent => _stats.LinkFramesSent;

    /// <summary>The first fragments the flow hook routed, remembered for their datagram's later fragments (plan traffic-rules-app-groups);
    /// null without a hook — such a node never allocates it.</summary>
    private FragmentAffinity? _fragmentAffinity; // plan macos-app-groups: also allocated by the first non-null LocalEgress set after construction

    /// <summary>The live <see cref="Options.LocalEgress"/> sink (plan macos-app-groups): seeded from the options, replaced by
    /// <see cref="LocalEgress"/>. Read once per full-tunnel packet.</summary>
    private Action<ReadOnlySpan<byte>>? _localEgress;

    /// <summary>Test hook — datagrams the fragment affinity remembers right now; null when the node has no flow hook (no table at all).</summary>
    internal int? FragmentAffinityCount => _fragmentAffinity?.Count;

    private TcpClient? _control;  // control-plane TCP connection (owned here so Dispose closes it -> server sees us leave)
    private Stream? _controlStream;                        // current control stream, swapped by the supervisor on reconnect
    private long _lastControlActivityUtcTicks = DateTime.UtcNow.Ticks; // refreshed by every received frame incl. Pong

    // The supervisor's pings are writers on _controlStream; interleaved
    // length-prefixed frames would corrupt the stream, so every write takes this gate (the server side mirrors it
    // with Member.SendGate).
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    // Diagnostics: optional sink + cheap counters so the host app can see what the data plane is actually doing.
    // EVENT-BASED ONLY (handshakes, reconnects, the minute stats heartbeat) — never
    // per-packet lines: on a busy mesh they flood the log and load the system. Traffic volume stays visible via
    // the stats heartbeat's tx/rx counters.
    private Action<string>? Diag => _opt.Diag;

    // Traffic accounting lives in its own type (TrafficCounters) — the hot paths increment, hosts sample a snapshot.
    private readonly TrafficCounters _stats = new();
    private readonly DiagThrottle _diagThrottle = new(); // repeatable failure lines: 1 per 30 s per kind, `(+N suppressed)`
    private int _reconnects;                           // supervisor reconnect count for log lines
    private DateTime _linkUpAtUtc = DateTime.UtcNow;   // last (re)registration — the clock for link-uptime on drop
    private DateTime? _linkLostAtUtc;                  // pending downtime for the next LinkRestored

    public TrafficStats GetTrafficStats() => _stats.Snapshot();

    /// <summary>Raised from the control thread when the control link drops — the host surfaces it as a drop stat.</summary>
    public event Action<ControlLinkLost>? LinkLost;

    /// <summary>Raised from the control thread when the post-drop reconnect re-registered successfully.</summary>
    public event Action<ControlLinkRestored>? LinkRestored;

    private void NoteLinkLost(string reason, string detail)
    {
        Volatile.Write(ref _pingSentTicks, 0); // an outstanding stamp belongs to the dying link — it must never attribute to (or outlive) a reconnect
        var now = DateTime.UtcNow;
        _linkLostAtUtc = now;
        LinkLost?.Invoke(new ControlLinkLost(now, reason, detail, now - _linkUpAtUtc, _reconnects + 1));
    }

    /// <summary>Heartbeat cadence: ping this often to refresh NAT state; if nothing arrives (not even a Pong) for
    /// DeadLinkTimeout the control channel is treated as half-open and reconnected.</summary>
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DeadLinkTimeout = TimeSpan.FromSeconds(60); // ~3 missed pings + margin

    /// <summary>Budget for one heartbeat WRITE. A stalled TCP send (buffer full, peer not ACKing, no RST arriving)
    /// would otherwise block the supervisor inside ControlWriteAsync forever — and with it BOTH the heartbeat AND the
    /// DeadLinkTimeout check that runs after it on this same task: pings stop reaching the server (which then reaps us
    /// as "silent") while we never notice, until something hard-fails the socket. Bounding the write keeps the
    /// liveness check running no matter how wedged the send path is.</summary>
    private static readonly TimeSpan PingWriteTimeout = TimeSpan.FromSeconds(10);

    // ---- Heartbeat RTT measurement (plan client-web-ui-server-ping): purely additive observation points on the
    // ping/pong paths below — the stamp is taken after a successful heartbeat write, the Pong arm turns its age into
    // the round trip, and link loss clears the stamp so a stale timestamp can never produce a bogus sample after a
    // reconnect. Intervals, backoff and the dead-link check stay untouched.
    private long _pingSentTicks;                    // UtcNow ticks of the last successful ControlPing write; 0 = none outstanding
    private readonly object _rttGate = new();       // protects the sample ring and the last-sample state below
    private readonly List<double> _rttSamples = []; // last 12 heartbeat RTTs in ms, oldest first
    private DateTime? _rttLastAtUtc;
    private TimeSpan _pingInterval = PingInterval;  // the const above; Options.PingInterval (test knob) may shrink it

    /// <summary>Snapshot of the control-link RTT measured on the heartbeat pongs — null until the first sample.
    /// Thread-safe read for hosts and the UI; aggregates see the ring whole under its lock.</summary>
    public ControlRttSample? ControlRtt
    {
        get
        {
            lock (_rttGate)
            {
                if (_rttSamples.Count == 0)
                {
                    return null;
                }

                var mean = _rttSamples.Average();
                int n = _rttSamples.Count;
                return new(
                    LastMs: _rttSamples[^1],
                    AvgMs: n >= 2 ? mean : null,
                    JitterMs: n >= 2 ? _rttSamples.Sum(s => Math.Abs(s - mean)) / n : null,
                    AtUtc: _rttLastAtUtc);
            }
        }
    }

    /// <summary>Folds one heartbeat round trip into the ring. Control thread only (the supervisor's Pong arm).</summary>
    private void RecordHeartbeatRtt(long sentTicks, DateTime now)
    {
        var ms = (now.Ticks - sentTicks) / 10_000.0;
        if (ms < 0)
        {
            return; // a backward system-clock step must not poison the ring with a negative sample
        }

        lock (_rttGate)
        {
            _rttSamples.Add(ms);
            if (_rttSamples.Count > 12)
            {
                _rttSamples.RemoveAt(0); // drop-oldest: the aggregates stay on the last 12 heartbeats (~3 min at the default cadence)
            }

            _rttLastAtUtc = now;
        }
    }

    /// <summary>A handshake with no reply for this long is abandoned and re-initiated on the next packet — a lost
    /// HsInit/HsReply datagram must not wedge the peer in Pending forever (its OutQueue would grow drop-oldest).
    /// Instance state so tests can shrink it via <see cref="HandshakeRetryWindow"/>; default unchanged at 8 s.</summary>
    private TimeSpan _handshakeRetryAfter = TimeSpan.FromSeconds(8);

    /// <summary>Test hook — this node's handshake retry window (default: the 8 s above). Shrinking it lets a test drive
    /// re-initiations and the dual-copy fallback without waiting real seconds; set before StartAsync.</summary>
    internal TimeSpan HandshakeRetryWindow { get => _handshakeRetryAfter; set => _handshakeRetryAfter = value; }

    /// <summary>Consecutive unanswered handshake attempts after which a re-initiated HsInit goes out twice — raw as usual
    /// plus an explicit relay copy to the server (stale-endpoint recovery, plan stale-endpoint-handshake-deadlock).</summary>
    private const int HandshakeDualCopyAfterFailures = 2;

    /// <summary>IP packets buffered per peer while its handshake is in flight; oldest are dropped when full.</summary>
    private const int MaxQueuedPackets = 256;

    // Data-plane keepalive cadence (overridable via Options for tests/battery tuning). A session with no authenticated
    // reply for 3x this interval while we keep sending is declared stale and torn down, forcing a fresh handshake.
    private readonly TimeSpan _keepaliveInterval = TimeSpan.FromSeconds(20);
    private readonly TimeSpan _staleSessionAfter = TimeSpan.FromSeconds(60);

    /// <summary>Zero-length payload marker: an encrypted Data frame with no IP packet inside is a session-level
    /// keepalive probe — the receiver answers in kind instead of writing to its TUN. Proves BOTH path and keys.</summary>
    private static readonly byte[] KeepaliveProbe = [];

    /// <summary>At most one Diag line per peer per this window for inbound source-policy drops — a spoofing (or
    /// misconfigured) peer must not turn every packet into a log line; the DropSpoofedSource counter still sees them all.</summary>
    private static readonly TimeSpan SpoofDiagThrottle = TimeSpan.FromSeconds(30);

    public string NodeIdHex { get; }

    /// <summary>The device hostname this node registers under (plan resolver-self-name-nxdomain): one source of truth for both the Register frame and self-resolution — a client's local zone answers its own <c>&lt;name&gt;.idnet</c> from this plus <see cref="OverlayIp"/>. <see cref="Options.Name"/> when set and non-blank, else the OS hostname.</summary>
    public string RegisteredName { get; }

    public IPAddress? OverlayIp { get; private set; }   // assigned by the server on registration
    public string OverlaySubnet { get; private set; } = "100.64.0.0/16"; // the joined network's overlay CIDR (the default network's range until the server says otherwise)

    /// <summary>The coordination server's build stamp, learned from its Registered reply (null until registered).
    /// Lets clients log/report version parity with the server — a support requirement across phone/CLI builds.</summary>
    public string? ServerVersion { get; private set; }

    /// <summary>Raised when a peer's presence changes as seen through the directory: first sight = joined(true);
    /// PeerLeft from the server = left(false). Endpoint-only refreshes do NOT fire this. Carries the device hostname for display.</summary>
    public event Action<MeshPresence>? PeerPresenceChanged;

    /// <summary>The client-artifact announcement published by the coordination server (plan client-auto-update): seeded from
    /// <c>Registered.Update</c> at every (re)registration. Null = the server publishes no artifacts (downloads disabled or none
    /// uploaded — old servers omit the field). Read any time; the host app feeds it to its update service.</summary>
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

    private readonly ConcurrentDictionary<string, Peer> _peers = new();          // nodeIdHex -> peer
    private readonly ConcurrentDictionary<IPAddress, string> _ipToNode = new();  // overlay IP -> nodeIdHex
    private volatile string? _gatewayNodeId;   // first advertised exit node (legacy default-route anchor)
    private readonly ConcurrentDictionary<string, Peer> _gateways = new();       // nodeIdHex -> peer for every peer currently advertising exit
    private volatile string? _preferredGatewayNodeId; // user-selected preferred gateway (null = auto-pick)

    /// <summary>Advertised LAN subnet routes (plan exit-node-lan-access): every live gateway's CIDRs as (parsed CIDR, advertiser),
    /// sorted by prefix length DESCENDING so the first match in <see cref="PickExitPeer"/> is the longest one; exact ties break on node id for determinism. Rebuilt on directory changes and swapped atomically behind a volatile reference — readers never lock.</summary>
    private volatile IReadOnlyList<(LanCidr.Parsed Cidr, string NodeIdHex)> _subnetRoutes = [];

    /// <summary>Raised from the control thread when the set of advertised LAN subnets actually CHANGED (a gateway joined/left/was demoted or its list moved). Endpoint-only refreshes are silent. Subscribers must marshal — the client layer uses it to re-apply LOCAL-default into-tunnel rules.</summary>
    public event Action? AdvertisedSubnetRoutesChanged;

    /// <summary>The currently advertised LAN subnet routes: (CIDR, advertising node id) in longest-prefix order — for UI/CLI display and the local-exit router. A snapshot copy, safe to iterate off-thread.</summary>
    public IReadOnlyList<(string Cidr, string NodeIdHex)> AdvertisedSubnetRoutes => _subnetRoutes.Select(r => (r.Cidr.Cidr, r.NodeIdHex)).ToList();

    /// <summary>Recomputes the advertised-subnet snapshot from the directory and swaps it in atomically; fires
    /// <see cref="AdvertisedSubnetRoutesChanged"/> only when the content actually changed. Control thread.</summary>
    private void RebuildSubnetRoutes()
    {
        var list = new List<(LanCidr.Parsed Cidr, string NodeIdHex)>();
        foreach (var p in _peers.Values)
        {
            if (!p.IsGateway)
            {
                continue; // only CURRENTLY advertised gateways can reach a LAN — demoted/left peers fall out here and at pick time alike
            }
            else
            {
                foreach (var cidr in p.LanSubnets)
                {
                    // Defense in depth: the server already sanitizes, but a hand-crafted frame must not pollute routing.
                    if (LanCidr.TryParse(cidr, out var parsed) && LanCidr.ValidatePolicy(parsed) is null)
                    {
                        list.Add((parsed, p.NodeIdHex));
                    }
                }
            }
        }

        // Longest prefix first — the pick walks this order and returns the first live hit; exact ties by node id for determinism.
        list.Sort(static (a, b) => a.Cidr.PrefixLen != b.Cidr.PrefixLen ? b.Cidr.PrefixLen.CompareTo(a.Cidr.PrefixLen) : string.CompareOrdinal(a.NodeIdHex, b.NodeIdHex));

        var next = list.ToArray();
        if (!SameSubnetRoutes(_subnetRoutes, next))
        {
            _subnetRoutes = next; // volatile swap: readers see either the old or the new snapshot whole
            AdvertisedSubnetRoutesChanged?.Invoke();
        }
    }

    private static bool SameSubnetRoutes(IReadOnlyList<(LanCidr.Parsed Cidr, string NodeIdHex)> a, (LanCidr.Parsed Cidr, string NodeIdHex)[] b)
    {
        if (a.Count != b.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
            {
                return false; // ValueTuple equality — the CIDR record and node id compare by value
            }
        }

        return true;
    }

    /// <summary>Raised when the set of available gateways changes or the active gateway switches. Carries the current
    /// list of gateway peers and the node id of the one currently selected for routing (null when none available).</summary>
    public event Action<IReadOnlyList<MeshPeer>, string?>? GatewaySelectionChanged;

    private readonly ConcurrentDictionary<string, ExitTraffic> _exitTraffic = new();

    public sealed record ExitTraffic(long TxBytes, long RxBytes);

    /// <summary>Anti-DPI obfuscation box for the UDP plane: seals outgoing datagrams when Options.Stealth is on, and ALWAYS
    /// opens sealed ones. Every member holds the network PSK, so a stealth-off node must still parse boxes — without it a
    /// sealed HsInit from a stealth member is silently dropped and the pair dead-ends ("unreachable" exit). Mixed
    /// stealth/plain meshes must interoperate; verbatim relay needs the same dual-parse.</summary>
    private readonly StealthBox _udpBox;

    public MeshNode(KeyPair kp, byte[] psk, ITun tun, Options opt)
    {
        // A node joins a NAMED network with its web-UI-minted identity; the legacy form (no network, local keypair)
        // is gone, so fail here instead of at the server with an opaque refusal.
        if (string.IsNullOrEmpty(opt.NetworkId))
        {
            throw new ArgumentException("Options.NetworkId is required: import a per-client config from the server's web ui (legacy default-network joins without a record are no longer supported)");
        }

        _kp = kp; _psk = psk; _tun = tun; _opt = opt;
        RegisteredName = string.IsNullOrWhiteSpace(opt.Name) ? System.Net.Dns.GetHostName() : opt.Name!.Trim(); // the hostname we register under — also what our own local zone answers for us (plan resolver-self-name-nxdomain)
        _dnsServers = opt.DnsServers;
        _preferredGatewayNodeId = opt.PreferredGatewayNodeId;
        _fragmentAffinity = opt.FlowGatewayFor is null && opt.LocalEgress is null ? null : new FragmentAffinity(); // plan traffic-rules-app-groups: only a hooked node can route a fragment by app (plan macos-app-groups: or reflect one)
        _localEgress = opt.LocalEgress;
        if (opt.KeepaliveInterval is { } ka) { _keepaliveInterval = ka; _staleSessionAfter = TimeSpan.FromTicks(ka.Ticks * 3); } // tests shrink both together; production keeps the calm default
        if (opt.PingInterval is { } pi) { _pingInterval = pi; } // test knob (same pattern as KeepaliveInterval) — tests force heartbeats quickly; production keeps the 15 s default
        NodeIdHex = Identity.Display(kp.Id);
        _udpBox = new StealthBox(StealthBox.DeriveKey(psk, "idnet-stealth-udp-v1")); // parse always; sealing is gated by Options.Stealth
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0)); // reserve a local UDP port so receives work and WhoAmI reports it
        // Windows reports an ICMP port-unreachable for an earlier send as WSAECONNRESET on the NEXT receive — on a socket
        // that talks to many peers that is noise, not a failure. SIO_UDP_CONNRESET off makes it behave like Linux/macOS.
        if (OperatingSystem.IsWindows())
        {
            _udp.Client.IOControl(unchecked((int)0x9800000C) /* SIO_UDP_CONNRESET */, [0, 0, 0, 0], null);
        }

        var marked = _opt.FullTunnel && OperatingSystem.IsLinux() && TryMark(_udp.Client); // SO_MARK loop-avoidance (needs CAP_NET_ADMIN)
        var protectedFromTun = _opt.ProtectSocket?.Invoke(_udp.Client) ?? false;           // Android: VpnService.protect keeps our traffic out of the TUN
        _directSendsBypassTunnel = !_opt.FullTunnel || marked || protectedFromTun;
        if (_opt.FullTunnel && !_directSendsBypassTunnel)
        {
            Diag?.Invoke("full tunnel without socket exemption (no SO_MARK/protect on this platform): P2P frames relay via the server — direct sends would re-enter our own tunnel");
        }
    }

    /// <summary>Per-peer link state: identity, reachable endpoints, and the established session (if any).</summary>
    private sealed class Peer(byte[] pubKey)
    {
        public required string NodeIdHex { get; init; }
        public byte[] PubKey = pubKey;
        public IPAddress? OverlayIp;
        public string Hostname = "";                      // device name from the directory (display label)
        public bool IsGateway;                            // peer advertises internet exit (full-tunnel target)
        public string? ClientVersion;                     // peer's app build stamp from the directory (diagnostics only)
        public DateTime LastSpoofDiagUtc;                 // last inbound source-policy drop logged for this peer (Diag throttle)

        // LAN subnets this gateway advertises reaching (plan exit-node-lan-access): same copy-on-write pattern as Endpoints —
        // written whole on a directory update, read off-thread by GetPeers and the subnet-route rebuild. Empty for non-gateways.
        private volatile IReadOnlyList<string> _lanSubnets = [];
        public IReadOnlyList<string> LanSubnets { get => _lanSubnets; set => _lanSubnets = value ?? []; } // whole-snapshot swap — readers never see a torn list

        // Endpoints are read on the TUN/UDP hot paths while the control loop adds to them: copy-on-write behind a
        // volatile reference, so readers always see an immutable snapshot and concurrent writers never tear the list.
        private volatile IReadOnlyList<IPEndPoint> _endpoints = [];
        public IReadOnlyList<IPEndPoint> Endpoints => _endpoints;
        public void AddEndpoint(IPEndPoint ep)
        {
            lock (this)
            {
                var current = _endpoints;
                if (Contains(current, ep))
                {
                    return;
                }

                var next = new List<IPEndPoint>(current.Count + 1);
                foreach (var e in current)
                {
                    next.Add(e);
                }

                next.Add(ep);
                _endpoints = next;
                HandshakeRetryFailures = 0; // fresh endpoint knowledge supersedes stale-retry accounting — the dual-copy fallback counts from zero again (plan stale-endpoint-handshake-deadlock)
            }
        }
        private static bool Contains(IReadOnlyList<IPEndPoint> list, IPEndPoint ep)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Equals(ep))
                {
                    return true;
                }
            }

            return false;
        }

        // Session (populated once the handshake completes on either side).
        public CipherState? Send, Recv;
        public Handshake.PendingInitiator? Pending;   // set while we wait for HsReply
        public readonly Queue<byte[]> OutQueue = new();  // IP packets buffered until the session is ready (bounded: drop-oldest)

        public IPEndPoint? DirectEp;                  // endpoint confirmed directly reachable (via Pong/Data)
        public volatile bool LastRxViaRelay;          // the last frame FROM this peer arrived via server relay — until a direct frame is seen, our replies must ride the relay too (the peer's NAT pinhole, if any, points at the relay server, not at us)
        public bool? LastRxSealed;                    // null = never heard from this peer; true/false = how its last frame arrived. Replies mirror the peer's mode: a stealth-off peer holds no box and could never open a sealed frame
        public DateTime LastHandshakeAttemptUtc;      // gates re-initiation of a stalled handshake
        public int HandshakeRetryFailures;            // consecutive unanswered re-initiations (StartHandshakeAsync); at MeshNode.HandshakeDualCopyAfterFailures the retry dual-sends candidate+relay. Reset on any authenticated frame from this peer, when DirectEp moves to a working endpoint, or when Endpoints grows
        public DateTime LastEncryptedRxUtc = DateTime.UtcNow;  // last frame that AUTHENTICATED from this peer — the staleness clock
        public DateTime LastDataTxUtc;                // last Data frame we sent it ("we're talking, they answer nothing" detector)
        public DateTime LastKeepaliveTxUtc;           // last keepalive probe we sent (throttle replies to avoid ping-pong)

        /// <summary>True when a session exists but authenticated replies stopped while we keep sending: the peer most
        /// likely restarted (its replay window/keys reset), so every frame we send fails its AEAD silently forever.</summary>
        public bool SessionLooksStale(TimeSpan staleAfter) =>
            Send is not null && Recv is not null
            && LastDataTxUtc > LastEncryptedRxUtc
            && DateTime.UtcNow - LastEncryptedRxUtc >= staleAfter;

        public bool SessionReady => Send is not null && Recv is not null;
    }

    /// <summary>The TUN data-plane pump task, assigned by <see cref="StartAsync"/> once registration completes (null before).
    /// Completes in any form when the tunnel's read loop exits — a completion while this node's cancellation token has NOT been
    /// requested is the dead-tunnel signal hosts use to re-establish the session (plan auto-reconnect): on Android that is the
    /// system tearing the VPN fd away, on desktop the TUN device going away. Cancellation-driven shutdowns complete it too, so a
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
        var (control, stream) = await ConnectAndRegisterAsync(ct).ConfigureAwait(false); // first failure must surface to the caller
        _control = control;

        Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);
        _controlStream = stream;
        _ = Task.Run(() => ControlSupervisorAsync(ct), CancellationToken.None);           // reads updates, pings, reconnects across drops
        _ = Task.Run(() => UdpReceiveLoopAsync(ct), CancellationToken.None);
        _ = Task.Run(() => WhoAmILoopAsync(ct), CancellationToken.None);                  // keep our observed addr fresh on server
        _ = Task.Run(() => KeepaliveSweepAsync(ct), CancellationToken.None);              // idle-peer probes + stale-session teardown

        // Tcp transport: bring the data-link up before the TUN pump starts, so the first packets don't hit a down link.
        // Bounded — a slow/unreachable link keeps retrying in the background and StartAsync still returns.
        if (RestartDataLink(ct) is { } firstLinkAttempt)
        {
            try { await firstLinkAttempt.WaitAsync(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false); }
            catch (TimeoutException) { /* still connecting — the link supervisor carries on */ }
        }

        // Drive the data plane in the background so StartAsync returns once we're registered.
        // A single bad packet (e.g. a queued ICMP-refused SocketException from a dead endpoint) must not
        // kill the reader loop — the control plane staying up would hide a silent data-plane death.
        TunPump = Task.Run(() => _tun.RunAsync(async (pkt, len, c) =>
        {
            try { await OnTunPacketAsync(pkt, len, c).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { _diagThrottle.Log(Diag, "tun-packet-handler", $"tun: packet handler failed: {e.Message} — data plane continues"); }
        }, ct), CancellationToken.None);
    }

    private void ApplyRegistration(Registered reg)
    {
        // Transport first: OverlayIp is the "registered" signal hosts poll for (WaitForOverlayIpAsync), so ActiveTransport
        // must already be settled when it appears — the desktop engine logs the effective transport right after.
        ApplyTransport(reg.DataToken);
        OverlayIp = IPAddress.Parse(reg.AssignedIp);
        if (!string.IsNullOrEmpty(reg.Subnet))
        {
            OverlaySubnet = reg.Subnet; // a pre-multi-network server build omits it: stay on the default network's /16
        }

        ServerVersion = reg.ServerVersion; // may be null when talking to an older server build
        SetUpdate(reg.Update); // plan client-auto-update: seed the artifact announcement (an old / downloads-off server omits it -> null)
        foreach (var p in reg.Peers)
        {
            UpsertPeer(p.NodeIdHex, Convert.FromHexString(p.PubKeyHex), p.OverlayIp, p.Hostname, p.Endpoints, p.Gateway, p.ClientVersion, p.LanSubnets); // plan exit-node-lan-access: the directory's advertised LANs
        }
    }

    /// <summary>Plan tcp-data-transport: records the registration's data-link token and derives the effective transport.
    /// A tcp-configured node against a server without data-links (no token) runs on UDP and says so once.</summary>
    private void ApplyTransport(string? dataToken)
    {
        _dataToken = string.IsNullOrEmpty(dataToken) ? null : dataToken;
        var tcp = _opt.Transport == DataTransport.Tcp && _dataToken is not null;
        if (_opt.Transport == DataTransport.Tcp && !tcp && !_noDataLinkLogged)
        {
            _noDataLinkLogged = true;
            Diag?.Invoke("transport: server has no tcp data-link — using udp");
        }

        _activeTransport = (int)(tcp ? DataTransport.Tcp : DataTransport.Udp);
    }

    private void UpsertPeer(string nodeIdHex, byte[] pub, string? overlayIpStr, string? hostname, IReadOnlyList<string> endpoints, bool gateway = false, string? clientVersion = null, IReadOnlyList<string>? lanSubnets = null)
    {
        var peer = _peers.GetOrAdd(nodeIdHex, id => new Peer(pub) { NodeIdHex = id });
        // A placeholder created by a racing TUN-path lookup (empty pubkey — handshake impossible) must adopt the real
        // static key once known; otherwise that peer could never be handshaked and every packet to it would blackhole.
        if (pub.Length == Crypto.KeyLen && peer.PubKey.Length != Crypto.KeyLen)
        {
            lock (peer)
            {
                if (peer.PubKey.Length != Crypto.KeyLen)
                {
                    peer.PubKey = pub;
                }
            }
        }

        if (!string.IsNullOrEmpty(hostname))
        {
            peer.Hostname = hostname; // device name is authoritative once known
        }

        if (gateway)
        {
            var wasGateway = peer.IsGateway;
            peer.IsGateway = true;
            _gatewayNodeId ??= nodeIdHex; // remember an exit node for full-tunnel default routing
            _gateways[nodeIdHex] = peer;
        }
        else if (peer.IsGateway)
        {
            // The server's directory is authoritative: a (re)registration without the flag stops the exit service.
            peer.IsGateway = false;
            _gateways.TryRemove(nodeIdHex, out _);
        }
        peer.LanSubnets = gateway && lanSubnets is not null ? [.. lanSubnets] : []; // plan exit-node-lan-access: same authority as IsGateway — a demoted or old peer advertises nothing from this moment on
        if (!string.IsNullOrEmpty(clientVersion))
        {
            peer.ClientVersion = clientVersion;
        }

        if (overlayIpStr is not null && IPAddress.TryParse(overlayIpStr, out var ip))
        {
            peer.OverlayIp = ip;
            _ipToNode[ip] = nodeIdHex;
        }
        foreach (var e in endpoints)
        {
            peer.AddEndpoint(ParseEp(e)); // dedup + snapshot swap inside AddEndpoint
        }

        RebuildSubnetRoutes(); // the advertisement set may have moved — cheap no-op when nothing changed
    }

    /// <summary>Snapshot of currently-known peers for display: device name + overlay IP (+ gateway flag), plus the
    /// peer-panel extras (plan mesh-inter-device-access): last-seen time, liveness, and the DNS name it answers under —
    /// and the LAN subnets its exit node advertises reaching (plan exit-node-lan-access).</summary>
    public IReadOnlyList<MeshPeer> GetPeers() => _peers.Values.Select(p => new MeshPeer(
        p.NodeIdHex, p.Hostname ?? "", p.OverlayIp?.ToString(), p.IsGateway, p.ClientVersion ?? "",
        LastSeenUtc: p.LastEncryptedRxUtc, Online: PeerOnline(p), DnsName: DnsNameFor(p), LanSubnets: p.LanSubnets)).ToList();

    /// <summary>Display liveness for the peer panels: a live session, or authenticated traffic within the stale-session
    /// window. A directory entry alone is not proof of life (the server may not have noticed a dead member yet).</summary>
    private bool PeerOnline(Peer p) => p.SessionReady || DateTime.UtcNow - p.LastEncryptedRxUtc < _staleSessionAfter;

    /// <summary>The DNS name this peer answers under — <c>&lt;device&gt;.&lt;network&gt;.idnet</c>, exactly what the local
    /// resolver (DnsServer + MeshDeviceDirectory) matches: normalized device label, lowercased network id. Null until
    /// both are known or the name normalizes to nothing.</summary>
    private string? DnsNameFor(Peer p)
    {
        if (string.IsNullOrEmpty(p.Hostname) || _opt.NetworkId is not { Length: > 0 } net)
        {
            return null;
        }

        var label = DnsServer.NormalizeName(p.Hostname);
        return label.Length == 0 ? null : $"{label}.{net.ToLowerInvariant()}.idnet";
    }

    /// <summary>True once at least one peer has advertised itself as an internet exit node (full-tunnel target).</summary>
    public bool HasGateway => !_gateways.IsEmpty;

    // ---- TUN -> encrypted UDP --------------------------------------------------------

    private async ValueTask OnTunPacketAsync(byte[] pkt, int len, CancellationToken ct)
    {
        _stats.TunPacketSent(len);
        var span = pkt.AsSpan(0, len);
        var ip = IpV4.Destination(span);
        if (ip is null)
        {
            return;
        }

        // A mesh member's overlay IP -> that peer. Otherwise, in full-tunnel mode (or for a configured resolver),
        // route it through an exit node — the policy's rule for the destination's domain when one is set.
        Peer? peer;
        var directPeerHit = false; // addressed to a specific mesh member (vs routed via an exit gateway)
        var isDns = _dnsServers?.Contains(ip) == true;
        if (!isDns && _ipToNode.TryGetValue(ip, out var nodeIdHex))
        {
            peer = _peers.GetOrAdd(nodeIdHex, id => new Peer(Array.Empty<byte>()) { NodeIdHex = id });
            directPeerHit = true;
        }
        else if (_opt.FullTunnel || isDns)
        {
            // Plan traffic-rules-app-groups: a full-tunnel (non-DNS) TCP/UDP packet hands its flow to the pick so the host can name
            // the exit node its app is pinned to, and the fragments of a datagram whose first fragment it routed follow that one — only
            // while a hook is wired; without one this is a single null check, nothing parsed.
            // Plan macos-app-groups: with a LocalEgress sink wired, a "local" verdict (app, rule or default) leaves through this device
            // instead of a peer; not wired = one more null check, then today's order.
            if (Volatile.Read(ref _localEgress) is { } localEgress && !isDns)
            {
                peer = PickEgressPeer(span, ip, out var reflect);
                if (reflect)
                {
                    _stats.Reflected(); // not a drop: the minute `stats:` heartbeat counts it separately
                    localEgress(span);
                    return;
                }
            }
            else
            {
                peer = _opt.FlowGatewayFor is not null && !isDns
                    ? PickFlowExitPeer(span, ip)
                    : PickExitPeer(ip); // the policy's rule for this destination (plan exit-node-domain-rules), when one exists
            }

            if (peer is null)
            {
                if (IpV4.IsOverlaySpace(ip))
                {
                    _stats.DropNoPeer(); // counted, not logged per packet — the minute `stats:` heartbeat shows it
                }
                else
                {
                    _stats.DropNoExit();
                }
                return;
            }
        }
        else
        {
            if (IpV4.IsOverlaySpace(ip))
            {
                _stats.DropNoPeer();
            }
            else
            {
                _stats.DropUnroutable(); // split mode, foreign destination — not tunneled by design
            }

            return; // 100.64.0.0/16
        }

        // Per-peer access control (plan mesh-inter-device-access): only traffic addressed to a specific member is
        // rule-checked — exit-gateway routing (full tunnel / DNS) is not peer-addressed and stays untouched. The drop
        // is SILENT by design: no ICMP unreachable back, so a blocked peer learns nothing about our rules or topology.
        if (directPeerHit && _opt.Access is { } access && !access.IsAllowed(peer.NodeIdHex, IpV4.DstPort(span)))
        {
            _stats.DropAccessBlocked(); // visible in /api/stats; no per-packet log line (a retrying client would flood it)
            return;
        }

        await SendIpPacketAsync(peer, span.ToArray(), ct).ConfigureAwait(false);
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

    /// <summary>Pick the exit peer for internet-bound traffic: the exit node the flow's app is pinned to (<see cref="Options.FlowGatewayFor"/>,
    /// plan traffic-rules-app-groups — only with a <paramref name="flow"/>, only while that node advertises, and never for a
    /// destination inside a live advertised LAN subnet) → first advertised gateway among the destination's matching
    /// rules (<see cref="Options.RuleGatewaysFor"/>, plan rules-override-gateway-pick — explicit user intent outranks the selection) →
    /// the advertiser of a LAN subnet containing the destination (plan exit-node-lan-access, longest prefix wins — it is the only gateway that can reach that address) →
    /// preferred gateway (if set and still advertising) → first policy candidate that is currently an advertised exit node (<see cref="Options.GatewayCandidatesFor"/>, plan
    /// exit-node-domain-rules — null when no destination IP is known, e.g. the "which gateway is active" state read) →
    /// anchored gateway → first available → null. The preferred gateway is set via <see cref="SetPreferredGateway"/> or
    /// <see cref="Options.PreferredGatewayNodeId"/>. Without a flow (no hook, DNS, non-TCP/UDP, the state read) the first step
    /// is skipped and the order below is exactly the pre-app-groups one.</summary>
    private Peer? PickExitPeer(IPAddress? destinationIp = null, FlowKey? flow = null)
    {
        // Plan traffic-rules-app-groups: the app's own exit node outranks the rules and the selection below.
        if (flow is { } f && AppFlowPeer(f) is { } app)
        {
            return app;
        }

        // A matched rule beats the selection; its dead (or "local" sentinel) gateway falls through to the next rule, then to the subnet check below.
        if (destinationIp is not null && _opt.RuleGatewaysFor is { } ruleGateways)
        {
            foreach (var id in ruleGateways(destinationIp))
            {
                if (TryGetAdvertisedGateway(id, out var r))
                {
                    return r;
                }
            }
        }

        // An advertised LAN subnet beats the selection (plan exit-node-lan-access): only its advertiser can reach that address. The snapshot is longest-prefix-first — a dead/demoted advertiser falls through to the next match, then to today's order below. Overlay space never matches: no advertisement may claim it (LanCidr policy).
        if (destinationIp is not null && !IpV4.IsOverlaySpace(destinationIp))
        {
            foreach (var route in _subnetRoutes)
            {
                if (LanCidr.Contains(route.Cidr, LanCidr.ToUInt32(destinationIp)) && TryGetAdvertisedGateway(route.NodeIdHex, out var s))
                {
                    return s;
                }
            }
        }

        var preferred = _preferredGatewayNodeId;
        if (preferred is not null && TryGetAdvertisedGateway(preferred, out var pref))
        {
            return pref;
        }

        // A dead candidate falls through to the next one — a rule whose gateway left must not blackhole its domains.
        if (_opt.GatewayCandidatesFor is { } candidates && candidates(destinationIp) is { } ids)
        {
            foreach (var id in ids)
            {
                if (TryGetAdvertisedGateway(id, out var p))
                {
                    return p;
                }
            }
        }

        if (_gatewayNodeId is not null && TryGetAdvertisedGateway(_gatewayNodeId, out var anchor))
        {
            return anchor;
        }

        foreach (var p in _gateways.Values)
        {
            return p;
        }

        return null;
    }

    /// <summary>The first step of <see cref="PickExitPeer"/> on its own (plan traffic-rules-app-groups): the advertised exit node the
    /// flow's app is pinned to (<see cref="Options.FlowGatewayFor"/>), or null for no opinion. A destination a live advertised LAN subnet
    /// claims stays with the unchanged order (only its advertiser can reach it — the host is not even asked); an offline / unknown /
    /// non-node ("local") answer is no opinion too.</summary>
    private Peer? AppFlowPeer(FlowKey f) =>
        _opt.FlowGatewayFor is { } flowGateway && !InAdvertisedSubnet(f.DstIp) && flowGateway(f) is { } id && TryGetAdvertisedGateway(id, out var app)
            ? app
            : null;

    /// <summary>The pick for a full tunnel's non-DNS packet while a flow hook is wired (plan traffic-rules-app-groups). A whole
    /// TCP/UDP datagram takes <see cref="PickExitPeer"/> with its flow, the app step first. A FIRST fragment carries the ports too, but
    /// the fragments after it do not: when the hook routes the first one, its node is remembered under the datagram's reassembly key
    /// (<see cref="FragmentAffinity"/>) and a later fragment follows it while that node still advertises — otherwise the datagram would
    /// leave through two exits and be lost. Everything else (other protocols, a fragment the hook did not route) takes the unchanged
    /// order.</summary>
    private Peer? PickFlowExitPeer(ReadOnlySpan<byte> pkt, IPAddress ip)
    {
        if (IpV4.TryFlow(pkt, out var flow))
        {
            if (!IpV4.TryFragment(pkt, out var key, out _))
            {
                return PickExitPeer(ip, flow); // a whole datagram
            }

            if (AppFlowPeer(flow) is { } app)
            {
                _fragmentAffinity?.Remember(key, app.NodeIdHex, Environment.TickCount64);
                return app;
            }

            return PickExitPeer(ip); // a first fragment without an app opinion: what PickExitPeer(ip, flow) answers, without asking the host twice
        }

        return IpV4.TryFragment(pkt, out var tail, out var first) && !first
            && _fragmentAffinity?.Lookup(tail, Environment.TickCount64) is { } nodeId && TryGetAdvertisedGateway(nodeId, out var pinned)
            ? pinned
            : PickExitPeer(ip);
    }

    /// <summary>The pick for a full tunnel's non-DNS packet while <see cref="Options.LocalEgress"/> is wired (plan macos-app-groups):
    /// a peer, or <paramref name="local"/> = true (the packet leaves through this device; the result is then null). A destination in the
    /// overlay space or inside a live advertised LAN subnet is never local — it takes exactly today's pick. Otherwise: the flow's app
    /// answer (<see cref="Options.FlowGatewayFor"/>) — a live node, or <see cref="LocalGatewayId"/> → local, so a local app beats a node
    /// rule and a node app beats a local rule — then <see cref="RuleOrDefaultEgress"/>. A first fragment's local verdict, and its
    /// app's node, are remembered in <see cref="FragmentAffinity"/> (local as <see cref="LocalGatewayId"/>) so the later fragments of
    /// the datagram follow it; a later fragment without a remembered verdict takes the rule / default order.</summary>
    private Peer? PickEgressPeer(ReadOnlySpan<byte> pkt, IPAddress ip, out bool local)
    {
        local = false;
        if (IpV4.IsOverlaySpace(ip) || InAdvertisedSubnet(LanCidr.ToUInt32(ip)))
        {
            return _opt.FlowGatewayFor is not null ? PickFlowExitPeer(pkt, ip) : PickExitPeer(ip); // mesh space / an advertised LAN: never reflected
        }

        if (!IpV4.TryFlow(pkt, out var flow))
        {
            // No ports: another protocol, or a later fragment — which follows its first fragment's verdict while one is remembered.
            if (IpV4.TryFragment(pkt, out var tail, out var first) && !first && _fragmentAffinity?.Lookup(tail, Environment.TickCount64) is { } pinned)
            {
                if (pinned == LocalGatewayId)
                {
                    local = true;
                    return null;
                }

                if (TryGetAdvertisedGateway(pinned, out var node))
                {
                    return node;
                }
            }

            return RuleOrDefaultEgress(ip, out local);
        }

        Peer? app = null;
        var answer = _opt.FlowGatewayFor?.Invoke(flow);
        local = answer == LocalGatewayId;
        if (!local && answer is not null)
        {
            TryGetAdvertisedGateway(answer, out app); // an offline / unknown node: no opinion
        }

        var peer = local || app is not null ? app : RuleOrDefaultEgress(ip, out local);
        if ((local || app is not null) && IpV4.TryFragment(pkt, out var key, out _)) // a FIRST fragment (it carries ports): remember the verdict
        {
            _fragmentAffinity?.Remember(key, local ? LocalGatewayId : app!.NodeIdHex, Environment.TickCount64);
        }

        return peer;
    }

    /// <summary>The rule / selection / default part of <see cref="PickExitPeer"/> with local verdicts (plan macos-app-groups), for a
    /// destination outside the overlay space and every live advertised LAN subnet (so <see cref="PickExitPeer"/>'s subnet step cannot
    /// match and is skipped): the first matching rule that is live or <see cref="LocalGatewayId"/> (a dead rule node falls through to the
    /// next, as today) → the preferred gateway (<see cref="LocalGatewayId"/> → local; a live node → it) → the policy candidates, whose
    /// <see cref="LocalGatewayId"/> is the policy default and counts only while no runtime preference is set (a real pick replaces the
    /// default, exactly as <c>LocalExitRouter</c> reads the effective default) → anchored gateway → first available → null.</summary>
    private Peer? RuleOrDefaultEgress(IPAddress ip, out bool local)
    {
        local = false;
        if (_opt.RuleGatewaysFor is { } ruleGateways)
        {
            foreach (var id in ruleGateways(ip))
            {
                if (id == LocalGatewayId)
                {
                    local = true;
                    return null;
                }

                if (TryGetAdvertisedGateway(id, out var r))
                {
                    return r;
                }
            }
        }

        var preferred = _preferredGatewayNodeId;
        if (preferred == LocalGatewayId)
        {
            local = true; // target "this device"
            return null;
        }

        if (preferred is not null && TryGetAdvertisedGateway(preferred, out var pref))
        {
            return pref;
        }

        if (_opt.GatewayCandidatesFor is { } candidates && candidates(ip) is { } ids)
        {
            foreach (var id in ids)
            {
                if (id == LocalGatewayId)
                {
                    if (preferred is null)
                    {
                        local = true; // the policy default is "this device"
                        return null;
                    }

                    continue;
                }

                if (TryGetAdvertisedGateway(id, out var p))
                {
                    return p;
                }
            }
        }

        // The tail of PickExitPeer, unchanged.
        if (_gatewayNodeId is not null && TryGetAdvertisedGateway(_gatewayNodeId, out var anchor))
        {
            return anchor;
        }

        foreach (var p in _gateways.Values)
        {
            return p;
        }

        return null;
    }

    /// <summary>True when a CURRENTLY advertised gateway's LAN subnet contains the destination — exactly when the advertised-subnet
    /// step of <see cref="PickExitPeer"/> answers, so an app gateway must not pre-empt it (plan traffic-rules-app-groups). Takes the
    /// flow's raw big-endian address (<see cref="FlowKey"/>, the form <see cref="LanCidr.Contains"/> matches) and walks one snapshot
    /// with an index loop: no allocation on the packet path.</summary>
    private bool InAdvertisedSubnet(uint destination)
    {
        var routes = _subnetRoutes; // one volatile read — the walk sees a single snapshot
        for (var i = 0; i < routes.Count; i++)
        {
            if (LanCidr.Contains(routes[i].Cidr, destination) && TryGetAdvertisedGateway(routes[i].NodeIdHex, out _))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the node is a CURRENTLY advertised exit gateway — directory membership plus the live flag, so a
    /// left or demoted peer stops being picked on its very next packet.</summary>
    private bool TryGetAdvertisedGateway(string nodeIdHex, out Peer? peer)
    {
        var hit = _peers.TryGetValue(nodeIdHex, out var p);
        peer = hit && p!.IsGateway ? p : null;
        return peer is not null;
    }

    /// <summary>The "leave through this device" sink, live (plan macos-app-groups): starts as <see cref="Options.LocalEgress"/> and may be
    /// wired or cleared at any time — the macOS app mode wires it only once its pf reflection block is installed, which needs the overlay
    /// IP the node learns at registration, long after the options were fixed. Same contract as the option: null = a <c>local</c> verdict
    /// falls through to today's pick order; non-null = such a packet is handed to the sink. Wiring a sink on a node built without a flow
    /// hook allocates its fragment table on the spot.</summary>
    public Action<ReadOnlySpan<byte>>? LocalEgress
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

    /// <summary>The currently configured preferred gateway id (null = auto-pick). May be a non-node sentinel the client layer
    /// interprets itself (plan local-exit-node's "local") — such values are never advertised gateways, so <see cref="PickExitPeer"/>
    /// falls through to rules/default for them.</summary>
    public string? PreferredGatewayNodeId => _preferredGatewayNodeId;

    /// <summary>Sets the preferred exit-node at runtime without reconnecting. Pass null to clear the preference
    /// (auto-pick). Triggers immediate re-evaluation of routing and fires <see cref="GatewaySelectionChanged"/>.
    /// Also sends a <see cref="SelectGateway"/> control message to the server so it can update per-client DNS — unless
    /// <paramref name="notifyServer"/> is false, for client-local sentinels (plan local-exit-node's "local") that are not
    /// nodes and must not reach the server.</summary>
    public void SetPreferredGateway(string? nodeIdHex, bool notifyServer = true)
    {
        _preferredGatewayNodeId = nodeIdHex;
        Diag?.Invoke(nodeIdHex is null ? "gateway: preference cleared (auto-pick)" : $"gateway: preferred set to {nodeIdHex}");
        FireGatewaySelectionChanged();
        if (!notifyServer)
        {
            return; // a client-local sentinel has no server-side meaning — the kernel routing does all the work
        }

        _ = Task.Run(async () =>
        {
            try { await ControlWriteAsync(new SelectGateway { NodeIdHex = nodeIdHex }, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception e) { Diag?.Invoke($"gateway: failed to send select-gateway to server: {e.Message}"); }
        });
    }

    /// <summary>Snapshot of currently-known gateways for UI consumption — including the LAN subnets each advertises reaching (plan exit-node-lan-access).</summary>
    public IReadOnlyList<MeshPeer> GetAvailableGateways() =>
        _gateways.Values.Select(p => new MeshPeer(p.NodeIdHex, p.Hostname ?? "", p.OverlayIp?.ToString(), true, p.ClientVersion ?? "", LanSubnets: p.LanSubnets)).ToList();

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
                    _stats.DropQueueOverflow(); // the oldest queued packet is what actually dies
                }
                peer.OutQueue.Enqueue(ipPacket);
            }
            await StartHandshakeAsync(peer, ct).ConfigureAwait(false);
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
            (pending, m1) = Handshake.Initiate(_kp.Private, peer.PubKey);
            retrying = peer.Pending is not null;
            if (retrying)
            {
                peer.HandshakeRetryFailures++; // this attempt replaces an expired one — the candidate we keep hitting may be stale
            }

            peer.Pending = pending;
            peer.LastHandshakeAttemptUtc = DateTime.UtcNow;
        }
        if (retrying)
        {
            Diag?.Invoke($"udp: handshake to {peer.NodeIdHex} went unanswered — re-initiating");
        }

        var eps = peer.Endpoints;
        if (eps is not null && eps.Count > 0)
        {
            Diag?.Invoke($"udp: endpoints for {peer.NodeIdHex}: [{string.Join(", ", eps.Select(e => e.ToString()))}] direct={(object?)peer.DirectEp ?? "none"} viaRelayLastRx={peer.LastRxViaRelay}");
        }

        // Stale-endpoint recovery (plan stale-endpoint-handshake-deadlock): after enough consecutive unanswered attempts, the candidate we keep hitting may be a dead one — peer restarted with a new port while our directory copy stayed append-only. Send this re-initiation twice: raw as usual PLUS an explicit relay copy to the server, which forwards from its fresh view of the peer's socket (WhoAmI probes / any packet it sees). FM4 rule holds via RawSendTarget == null below — no raw send exists in that mode, so there is nothing to dual-copy and no duplicate second copy when the primary already goes through the server.
        var failures = peer.HandshakeRetryFailures;
        if (failures >= HandshakeDualCopyAfterFailures && RawSendTarget(peer) is { } rawEp)
        {
            var datagram = SealDatagram(UdpType.HsInit, peer.NodeIdHex, m1, peer); // one encode/seal — both copies byte-identical to what SendFrameAsync would have sent
            Diag?.Invoke($"udp: HsInit -> {peer.NodeIdHex}: dual-send (candidate + relay) after {failures} failures");
            await _udp.SendAsync(datagram, rawEp, ct).ConfigureAwait(false); // the normal candidate/confirmed send ...
            _stats.UdpFrameSent(datagram.Length);
            await _udp.SendAsync(datagram, _opt.ServerUdp, ct).ConfigureAwait(false); // ... plus the relay copy that survives a stale endpoint
            _stats.UdpFrameSent(datagram.Length);
            return;
        }

        await SendFrameAsync(UdpType.HsInit, peer.NodeIdHex, m1, peer, ct).ConfigureAwait(false);
    }

    /// <summary>Send a data-plane frame to a peer: directly if we have a confirmed endpoint (and not forced relay),
    /// otherwise via the server which forwards it verbatim. Loopback endpoints are never direct targets — they belong
    /// to members living on the server host itself (e.g. an embedded exit gateway) and would blackhole remote senders;
    /// relaying through the server reaches them fine.
    /// Reply-path rule: when the peer last reached us VIA RELAY (LastRxViaRelay) and we hold no confirmed direct
    /// endpoint, the candidate-send is skipped — the peer's NAT pinhole (symmetric NAT) points at the relay server,
    /// not at us, so a direct send would be silently dropped and e.g. an HsReply could never arrive. The relay copy
    /// comes back from the server socket the peer already talks to, so it gets through; once any frame arrives
    /// directly from the peer (Pong/Data) the path upgrades to direct/candidate as before.</summary>
    private async Task SendFrameAsync(UdpType type, string dstNodeIdHex, byte[] body, Peer? peer, CancellationToken ct)
    {
        var datagram = SealDatagram(type, dstNodeIdHex, body, peer); // build+seal shared with the dual-copy HsInit retry path

        if (type == UdpType.Data && peer is not null && body.Length > 0)
        {
            peer.LastDataTxUtc = DateTime.UtcNow; // feeds the stale-session detector (keepalive probes excluded — they don't expect a reply)
        }

        // _directSendsBypassTunnel: on full-tunnel platforms without socket exemption (macOS), a raw send to an internet
        // endpoint would be routed back into our own utun and re-encapsulated by the active gateway — relay instead.
        // DirectSendsAllowed also folds in ForceRelay and the tcp transport (relay-only over the data-link).
        if (DirectSendsAllowed && peer?.DirectEp is not null)
        {
            TraceRoute(type, dstNodeIdHex, SendRoute.ConfirmedEndpoint, peer.DirectEp);
            await _udp.SendAsync(datagram, peer.DirectEp, ct).ConfigureAwait(false);
        }
        else if (DirectSendsAllowed && peer is not null && !peer.LastRxViaRelay && FirstRoutableEndpoint(peer) is { } ep)
        {
            TraceRoute(type, dstNodeIdHex, SendRoute.CandidateEndpoint, ep);
            await _udp.SendAsync(datagram, ep, ct).ConfigureAwait(false);
        }
        else if (ActiveTransport == DataTransport.Tcp)
        {
            // Tcp transport (plan tcp-data-transport): the same datagram rides the data-link; the server relays it as
            // if it had arrived on UDP. A down link drops it (counted) — handshake retries and keepalives heal that.
            TraceRoute(type, dstNodeIdHex, SendRoute.DataLink, null);
            if (_link is { } link && link.TryEnqueue(datagram))
            {
                _stats.LinkFrameSent(datagram.Length);
            }
            else
            {
                _stats.DropDataLink();
            }

            return;
        }
        else
        {
            TraceRoute(type, dstNodeIdHex, SendRoute.ServerRelay, _opt.ServerUdp);
            await _udp.SendAsync(datagram, _opt.ServerUdp, ct).ConfigureAwait(false);
        }
        _stats.UdpFrameSent(datagram.Length); // post-seal length: the bytes that actually went out
    }

    /// <summary>Reports a non-Data frame's route to the <see cref="Options.SendRouteTrace"/> test seam (never logged: per-frame).</summary>
    private void TraceRoute(UdpType type, string dstNodeIdHex, SendRoute route, IPEndPoint? ep)
    {
        if (type != UdpType.Data)
        {
            _opt.SendRouteTrace?.Invoke(type, dstNodeIdHex, route, ep);
        }
    }

    /// <summary>Candidate endpoint for a direct send: the MOST RECENTLY learned non-loopback address. Endpoints are only
    /// appended, so after a peer restarts its fresh address (last) wins over stale entries that would blackhole frames.</summary>
    private static IPEndPoint? FirstRoutableEndpoint(Peer? peer)
    {
        var eps = peer?.Endpoints; // volatile snapshot: safe to walk without locking
        if (eps is null)
        {
            return null;
        }

        for (int i = eps.Count - 1; i >= 0; i--)
        {
            if (!IPAddress.IsLoopback(eps[i].Address))
            {
                return eps[i];
            }
        }

        return null;
    }

    /// <summary>Encode a data-plane frame into its wire datagram and apply the stealth envelope when required. Shared by
    /// SendFrameAsync and the dual-copy HsInit retry so both copies are byte-identical.</summary>
    private byte[] SealDatagram(UdpType type, string dstNodeIdHex, byte[] body, Peer? peer)
    {
        var datagram = Wire.Encode(type, _kp.Id, Identity.FromDisplay(dstNodeIdHex), body);
        // Seal unless the peer has shown it sends plain: unknown peer (first frame) -> seal, that is what a stealth
        // member asked for, and every PSK-holding peer can open it (stealth-off members dual-parse too); once a peer
        // has shown plain, mirror it so its wire stays as the operator configured it.
        if (_opt.Stealth && (peer?.LastRxSealed ?? true))
        {
            datagram = _udpBox.Seal(datagram, 32); // cap padding so envelope+body stays under the MTU
        }

        return datagram;
    }

    /// <summary>The endpoint a raw (non-relayed) send to this peer would target — mirrors SendFrameAsync's direct branches
    /// exactly: FM4 gate (<c>_directSendsBypassTunnel == false</c> or ForceRelay => relay only, null), then the confirmed
    /// DirectEp, else the most-recently-learned non-loopback candidate while our replies are not pinned to the reply path
    /// (LastRxViaRelay). Null = must go via server (always so on the tcp transport). Keep in sync with SendFrameAsync.</summary>
    private IPEndPoint? RawSendTarget(Peer? peer) =>
        DirectSendsAllowed
            ? peer?.DirectEp ?? (peer is not null && !peer.LastRxViaRelay ? FirstRoutableEndpoint(peer) : null)
            : null;

    // ---- UDP receive -> TUN ------------------------------------------------------------

    private async Task UdpReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException e) when (!ct.IsCancellationRequested)
            {
                // This loop runs fire-and-forget: letting a socket error escape would end ALL receives silently (the
                // symptom: every handshake "went unanswered"). Log it, back off briefly so a persistent error can't spin, go on.
                _diagThrottle.Log(Diag, "udp-receive", $"udp: receive failed ({e.SocketErrorCode}: {e.Message}) — loop continues");
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            try // a single malformed or foreign packet must never kill the receive loop — log and keep going
            {
                await HandleDatagramAsync(r.Buffer, r.RemoteEndPoint).ConfigureAwait(false);
            }
            catch (CryptographicFailure) { /* forged handshake/data -> drop */ }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; } // teardown in flight — end the loop cleanly
            catch (ObjectDisposedException) when (ct.IsCancellationRequested) { break; } // tun/udp disposed by a racing teardown
            catch (Exception e) { _diagThrottle.Log(Diag, "udp-receive-handler", $"udp: receive handler faulted ({e.GetType().Name}: {e.Message}) — frame dropped, loop continues"); }
        }
    }

    /// <summary>Parses one received data-plane datagram and dispatches it — shared by the UDP receive loop and the TCP
    /// data-link reader (plan tcp-data-transport). The link reader passes <see cref="Options.ServerUdp"/> as
    /// <paramref name="from"/>, so every relay rule (LastRxViaRelay, no DirectEp learning from relayed frames,
    /// LastRxSealed) applies to link frames unchanged; <paramref name="viaLink"/> only picks the traffic counter.
    /// Throws on handler faults — the caller's loop logs and continues.</summary>
    private async Task HandleDatagramAsync(byte[] buffer, IPEndPoint from, bool viaLink = false)
    {
        if (!Wire.TryParseAny(buffer, _udpBox, out var env))
        {
            return; // not our protocol / foreign traffic
        }

        if (viaLink)
        {
            _stats.LinkFrameReceived(buffer.Length);
        }
        else
        {
            _stats.UdpFrameReceived(buffer.Length);
        }

        // Reply-path hint: remember how this peer reached us (relay vs direct) so our next frame to it follows
        // the same path until a direct one is confirmed — see SendFrameAsync.
        if (env.SrcId.Length == 16 && _peers.TryGetValue(Identity.Display(env.SrcId), out var known))
        {
            known.LastRxViaRelay = from.Equals(_opt.ServerUdp);
            known.LastRxSealed = env.Sealed;
        }

        switch (env.Type)
        {
            case UdpType.HsInit: await OnHandshakeInit(env.SrcId, env.Body.ToArray(), from, env.Sealed).ConfigureAwait(false); break;
            case UdpType.HsReply: await OnHandshakeReply(env.SrcId, env.Body.ToArray()).ConfigureAwait(false); break;
            case UdpType.Data: await OnData(env.SrcId, env.Body.ToArray(), from).ConfigureAwait(false); break;
            case UdpType.Ping: await OnPing(env.SrcId, from).ConfigureAwait(false); break;
            case UdpType.Pong: OnPong(env.SrcId, from); break;
        }
    }

    private async Task OnHandshakeInit(byte[] srcId, byte[] m1, IPEndPoint from, bool sealedRx)
    {
        if (srcId.AsSpan().SequenceEqual(_kp.Id))
        {
            return; // our own id (self-directed entry, relay loop) — never a session with ourselves
        }

        var (done, msg2) = Handshake.Respond(m1.ToArray(), _kp.Private); // throws if forged -> ignore silently upstream? guard:
        var peer = GetOrCreatePeer(srcId, done.PeerStaticPub);

        lock (peer)
        {
            if (peer.Pending is not null)
            {
                var cmp = _kp.Public.AsSpan().SequenceCompareTo(peer.PubKey.AsSpan());
                if (cmp > 0)
                {
                    return;
                }

                peer.Pending = null;
            }
            peer.Send = new CipherState(done.SendKey!);
            peer.Recv = new CipherState(done.RecvKey!);
            peer.LastEncryptedRxUtc = DateTime.UtcNow; // a fresh handshake is proof of life — restarts the staleness clock
            peer.LastRxSealed = sealedRx; // mirror the initiator's mode in our HsReply (a stealth-off initiator can't open a sealed one)
            if (!from.Equals(_opt.ServerUdp))
            {
                peer.DirectEp = from; // came directly -> that endpoint works
                peer.HandshakeRetryFailures = 0; // a frame arriving DIRECTLY proves the path — stale-retry accounting restarts (plan stale-endpoint-handshake-deadlock)
            }
        }

        await SendFrameAsync(UdpType.HsReply, Identity.Display(srcId), msg2, peer, CancellationToken.None).ConfigureAwait(false);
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

        lock (peer)
        {
            peer.Send = new CipherState(done.SendKey!);
            peer.Recv = new CipherState(done.RecvKey!);
            peer.Pending = null;
            peer.LastEncryptedRxUtc = DateTime.UtcNow; // authenticated reply -> the link is alive, reset the staleness clock
            peer.HandshakeRetryFailures = 0; // the handshake answered — unanswered-retry (dual-copy) accounting is over
        }
        Diag?.Invoke($"udp: secure channel to {nodeIdHex} established");
        await FlushQueueAsync(peer).ConfigureAwait(false); // deliver IP packets buffered during the handshake
    }

    private async Task OnData(byte[] srcId, byte[] frame, IPEndPoint from)
    {
        var nodeIdHex = Identity.Display(srcId);
        if (!_peers.TryGetValue(nodeIdHex, out var peer))
        {
            return;
        }

        byte[]? ipPacket;
        lock (peer)
        {
            ipPacket = peer.Recv?.Open(frame); // null on auth failure / replay -> drop
        }

        if (ipPacket is null)
        {
            _stats.RxAuthFailed(); // counted, not logged per frame — the minute `stats:` heartbeat shows it
            return;
        }

        peer.LastEncryptedRxUtc = DateTime.UtcNow; // the frame authenticated: this peer's session keys are live
        peer.HandshakeRetryFailures = 0; // any authenticated frame from this peer clears its unanswered-retry count (plan stale-endpoint-handshake-deadlock)
        if (!from.Equals(_opt.ServerUdp))
        {
            var wasRelayOnly = peer.DirectEp is null; peer.DirectEp ??= from; if (wasRelayOnly)
            {
                Diag?.Invoke($"udp: direct path to {nodeIdHex} via {from} (hole punched — no more relay)");
            }
        }

        if (ipPacket.Length == 0)
        {
            // A keepalive probe from the peer's sweep: it already refreshed the liveness clock above.
            // Answer with our own keepalive so the sender knows we're alive (otherwise their stale-session
            // detector fires after 60s of one-way probes). Throttle: only reply if we haven't sent a
            // keepalive ourselves in the last interval — this prevents runaway ping-pong while still
            // confirming the session is live.
            if (peer.SessionReady && peer.Send is not null && DateTime.UtcNow - peer.LastKeepaliveTxUtc >= _keepaliveInterval)
            {
                _ = SendFrameAsync(UdpType.Data, nodeIdHex, peer.Send.Seal(KeepaliveProbe), peer, CancellationToken.None);
                peer.LastKeepaliveTxUtc = DateTime.UtcNow;
            }
            return;
        }

        // Anti-spoofing (plan server-socks5-proxy): AEAD proved which peer sent this, not that the inner source is theirs.
        var verdict = InboundSourcePolicy.Evaluate(ipPacket, peer.OverlayIp, peer.IsGateway);
        if (verdict != InboundSourceVerdict.Allow)
        {
            _stats.DropSpoofedSource();
            var now = DateTime.UtcNow;
            if (now - peer.LastSpoofDiagUtc >= SpoofDiagThrottle) // counted every time, logged at most once per peer per window
            {
                peer.LastSpoofDiagUtc = now;
                Diag?.Invoke($"udp: dropped packet from {nodeIdHex} — {verdict} src={InboundSourcePolicy.DescribeSource(ipPacket)}");
            }
            return;
        }

        AccountExitRx(peer, ipPacket.Length);

        _stats.TunPacketReceived(ipPacket.Length);
        _tun.Write(ipPacket);
    }

    /// <summary>Plaintext liveness probe from a known member: answer with Pong so it can confirm this path (and keep NAT
    /// bindings warm) without any IP traffic. Unknown senders are ignored — an unauthenticated stranger must not be able
    /// to use us as a ping-pong reflector.</summary>
    private async Task OnPing(byte[] srcId, IPEndPoint from)
    {
        var nodeIdHex = Identity.Display(srcId);
        if (!_peers.TryGetValue(nodeIdHex, out var peer))
        {
            return; // not in our directory -> drop (no reflection for non-members)
        }

        await SendFrameAsync(UdpType.Pong, nodeIdHex, [], peer, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>A Pong that arrived directly proves a working UDP path to the sender even without IP traffic flowing;
    /// it says nothing about session keys (plaintext), so it deliberately does NOT touch the staleness clock.</summary>
    private void OnPong(byte[] srcId, IPEndPoint from)
    {
        if (!_peers.TryGetValue(Identity.Display(srcId), out var peer))
        {
            return;
        }

        if (!from.Equals(_opt.ServerUdp))
        {
            var wasUnconfirmed = peer.DirectEp is null;
            peer.DirectEp ??= from; // direct Pong -> hole punched / path confirmed
            if (wasUnconfirmed)
            {
                peer.HandshakeRetryFailures = 0; // DirectEp just moved to a working endpoint — stale-retry accounting restarts
            }
        }
    }

    /// <summary>Periodic data-plane sweep: tear down sessions that stopped answering with authenticated frames (the peer
    /// restarted — its counters/keys reset, so our traffic now fails AEAD silently forever) and probe idle peers.
    /// Session-ready peers get an encrypted empty-Data keepalive; not-yet-sessioned ones a plaintext Ping.</summary>
    private async Task KeepaliveSweepAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(_keepaliveInterval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }

            foreach (var peer in _peers.Values)
            {
                if (peer.SessionLooksStale(_staleSessionAfter))
                {
                    // Drop only the dead session and its confirmed-direct shortcut — the directory's endpoint list stays:
                    // a restarted peer usually re-appears there with a fresh address, and relay covers us meanwhile.
                    lock (peer) { peer.Send = null; peer.Recv = null; peer.Pending = null; }
                    peer.DirectEp = null;
                    _stats.NoteStaleSession();
                    Diag?.Invoke($"udp: session to {peer.NodeIdHex} went stale (no authenticated reply for {(int)_staleSessionAfter.TotalSeconds}s) — torn down, re-handshaking on next packet");
                    continue; // let the directory repopulate endpoints before probing
                }

                if (!peer.SessionReady && peer.PubKey.Length != Crypto.KeyLen)
                {
                    continue; // placeholder without an identity: nothing we can do yet
                }

                try
                {
                    if (peer.SessionReady)
                    {
                        var send = peer.Send; // only probe when the link is idle — recent traffic already keeps NAT bindings warm
                        var lastActivity = peer.LastEncryptedRxUtc > peer.LastDataTxUtc ? peer.LastEncryptedRxUtc : peer.LastDataTxUtc;
                        if (send is not null && DateTime.UtcNow - lastActivity >= _keepaliveInterval)
                        {
                            await SendFrameAsync(UdpType.Data, peer.NodeIdHex, send.Seal(KeepaliveProbe), peer, ct).ConfigureAwait(false);
                            peer.LastKeepaliveTxUtc = DateTime.UtcNow;
                        }
                    }
                    else if (peer.Pending is not null && DateTime.UtcNow - peer.LastHandshakeAttemptUtc < _handshakeRetryAfter * 2)
                    {
                        // A handshake is in flight: keep the path warm so its packets hole-punch alongside it.
                        await SendFrameAsync(UdpType.Ping, peer.NodeIdHex, [], peer, ct).ConfigureAwait(false);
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

    /// <summary>Plan exit-node-lan-access: what this node advertises in Register — the configured LAN CIDRs sanitized to their canonical form and policy-checked (<see cref="LanCidr"/>), sent ONLY while the exit role is active. Null when there is nothing to advertise (non-exit nodes never do, even with a saved list).</summary>
    private List<string>? OwnLanSubnetsForRegistration()
    {
        if (!_opt.AdvertiseGateway || _opt.LanSubnets is not { Count: > 0 } list)
        {
            return null;
        }

        var clean = new List<string>(list.Count);
        foreach (var raw in list.Select(s => s.Trim()).Where(s => s.Length > 0))
        {
            if (LanCidr.TryParse(raw, out var parsed) && LanCidr.ValidatePolicy(parsed) is null && !clean.Contains(parsed.Cidr))
            {
                clean.Add(parsed.Cidr); // canonical: host bits masked off — "192.168.50.7/24" and ".0/24" are one subnet
            }
        }

        return clean.Count > 0 ? clean : null;
    }

    /// <summary>Opens the control channel and registers; returns once the server's assignment + snapshot arrived.
    /// Throws on failure — callers decide whether that is fatal (first connect) or retryable (reconnect).</summary>
    private async Task<(TcpClient Client, Stream Stream)> ConnectAndRegisterAsync(CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew(); // one clock for the whole dial+register so failures show where time went
        Diag?.Invoke($"tcp: dialing {_opt.ServerControlTcp}…");
        var control = new TcpClient(AddressFamily.InterNetwork); // create the socket up front so we can mark it before connect
        if (_opt.FullTunnel && OperatingSystem.IsLinux())
        {
            TryMark(control.Client); // route our own control traffic out the real gateway, not into the TUN
        }

        _opt.ProtectSocket?.Invoke(control.Client);            // Android: protect BEFORE connecting — a connected socket already inside the tunnel can't be moved out
        await control.ConnectAsync(_opt.ServerControlTcp, ct).ConfigureAwait(false);
        Diag?.Invoke($"tcp: connected to {_opt.ServerControlTcp} in {sw.ElapsedMilliseconds} ms");
        control.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); // OS-level backstop; app pings are what actually survive aggressive NATs

        var stream = (Stream)new ControlCryptoStream(control.GetStream(), _psk, _opt.Stealth, diag: Diag); // seals every control frame when stealth is on; plain passthrough otherwise
        // The network-bound MAC mixes the target network id into the proof — the only form the server accepts. LanSubnets is deliberately NOT in its input: an advertisement is a claim at the same trust level as the Gateway flag, not part of the membership identity (plan exit-node-lan-access).
        var mac = Membership.ComputeMacForNetwork(_psk, _opt.NetworkId!, NodeIdHex, _kp.Public.ToHex()).ToHex();
        await ControlFraming.WriteAsync(stream, new Register { NodeIdHex = NodeIdHex, PubKeyHex = _kp.Public.ToHex(), Hostname = RegisteredName, Gateway = _opt.AdvertiseGateway, LanSubnets = OwnLanSubnetsForRegistration(), ClientVersion = AppVersion.Current, Network = _opt.NetworkId, AuthMac = mac }, ct).ConfigureAwait(false);
        Diag?.Invoke($"tcp: register sent (stealth={_opt.Stealth}), waiting for answer…");

        // A silent server (old build that never answers a rejected register, or a middlebox eating the reply) must not hang us.
        using var responseTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        responseTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            switch (await ControlFraming.ReadAsync(stream, responseTimeout.Token).ConfigureAwait(false))
            {
                case Registered reg: ApplyRegistration(reg); Diag?.Invoke($"tcp: registered ok in {sw.ElapsedMilliseconds} ms — ip={reg.AssignedIp} peers={reg.Peers.Count}"); break;
                case RegisterRejected rej: Diag?.Invoke($"tcp: REJECTED after {sw.ElapsedMilliseconds} ms: {rej.Reason}"); throw new InvalidOperationException($"registration rejected by server: {rej.Reason}");
                default: Diag?.Invoke($"tcp: unexpected reply after {sw.ElapsedMilliseconds} ms (expected Registered)"); throw new InvalidOperationException("expected Registered response from server");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("coordination server accepted the TCP connection but never answered our register (old server version?)");
        }
        return (control, stream);
    }

    /// <summary>Starts the next control read. The fault-observation continuation matters because a dead link is detected
    /// by timeout while this read is still in flight; when we abandon it, its eventual exception must not go unobserved.</summary>
    private Task<ControlMessage?> StartPendingRead(Stream stream, CancellationToken ct)
    {
        var t = ControlFraming.ReadAsync(stream, ct);
        _ = t.ContinueWith(static f => _ = f.Exception, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted | System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously);
        return t;
    }

    /// <summary>Owns the control channel for our lifetime: reads directory updates until the link dies, then reconnects
    /// with capped exponential backoff. Between frames it pings to refresh NAT state and watches for silence — a
    /// half-open TCP (blackholed by NAT) never errors on its own; only missed Pong replies reveal that it is gone.</summary>
    /// <summary>Drops the current control connection so the supervisor reconnects immediately — used when the platform
    /// reports a network change (Wi-Fi -> LTE) instead of waiting out the dead-link deadline on the old path.</summary>
    public void ForceReconnect() { Diag?.Invoke("network change reported — dropping control socket for immediate reconnect"); try { _control?.Dispose(); } catch { /* already gone; supervisor will notice */ } }

    private async Task ControlSupervisorAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            // The read phase only runs with a live channel. After a failed reconnect _controlStream is null and its
            // stream disposed — a read there would just fabricate a bogus link-loss event on every backoff round.
            if (_controlStream is { } liveStream)
            {
                Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);
                _linkUpAtUtc = DateTime.UtcNow; // top of the outer loop = (re)registered: the link-uptime clock starts

                // Exactly one read is ever in flight per stream: starting a second would corrupt the length-prefixed framing.
                var pendingRead = StartPendingRead(liveStream, ct);
                while (!ct.IsCancellationRequested)
                {
                    if (await Task.WhenAny(pendingRead, Task.Delay(_pingInterval)).ConfigureAwait(false) != pendingRead)
                    {
                        // Idle interval elapsed: heartbeat out, and check whether replies have stopped coming back.
                        bool pingFailed = false;
                        using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        pingCts.CancelAfter(PingWriteTimeout); // a stalled write must not starve the liveness check below — see PingWriteTimeout
                        try { await ControlWriteAsync(new ControlPing(), pingCts.Token).ConfigureAwait(false); Volatile.Write(ref _pingSentTicks, DateTime.UtcNow.Ticks); } // stamp only after the write succeeded — a failed heartbeat must not start the clock
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // shutting down, not a link problem
                        catch (Exception e) { pingFailed = true; Diag?.Invoke($"control: ping write failed ({e.GetType().Name}: {e.Message})"); }

                        if (pingFailed) { NoteLinkLost("link-dead", "ping write failed — the socket is gone or stalled"); Diag?.Invoke("control: ping write failed — link is dead, reconnecting"); break; } // dead link -> reconnect below
                        if (DateTime.UtcNow.Ticks - Volatile.Read(ref _lastControlActivityUtcTicks) >= DeadLinkTimeout.Ticks) { NoteLinkLost("no-reply", $"no control reply for {(int)DeadLinkTimeout.TotalSeconds}s (half-open link)"); Diag?.Invoke($"control: no reply for {(int)DeadLinkTimeout.TotalSeconds}s — treating as half-open, reconnecting"); break; }
                        continue; // pendingRead stays in flight across the ping
                    }

                    ControlMessage? msg;
                    try { msg = await pendingRead.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // shutting down, not a link problem
                    catch (Exception e) { NoteLinkLost("read-error", $"{e.GetType().Name}: {e.Message}"); Diag?.Invoke($"control: read error — {e.GetType().Name}: {e.Message}"); break; } // link dropped -> reconnect below
                    if (msg is null) { NoteLinkLost("server-closed", "server closed the control connection (clean EOF)"); Diag?.Invoke("control: server closed the connection (clean EOF), reconnecting"); break; }

                    Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);
                    try // this task is fire-and-forget: an unhandled fault here would kill ALL of control-plane liveness silently — no more pings, so the server reaps us as "silent" and nothing ever reconnects. A bad frame or a throwing handler must cost one clean reconnect, never the loop itself.
                    {
                        switch (msg)
                        {
                            case PeerJoined j:
                                bool isNew = !_peers.ContainsKey(j.Peer.NodeIdHex);
                                UpsertPeer(j.Peer.NodeIdHex, Convert.FromHexString(j.Peer.PubKeyHex), j.Peer.OverlayIp, j.Peer.Hostname, j.Peer.Endpoints, j.Peer.Gateway, j.Peer.ClientVersion, j.Peer.LanSubnets); // plan exit-node-lan-access: the directory's advertised LANs
                                if (isNew)
                                {
                                    PeerPresenceChanged?.Invoke(new MeshPresence(j.Peer.NodeIdHex, j.Peer.Hostname ?? "", j.Peer.OverlayIp, true, j.Peer.ClientVersion ?? "")); // first sight = join; later ones are endpoint refreshes
                                }

                                if (j.Peer.Gateway)
                                {
                                    FireGatewaySelectionChanged();
                                }

                                break;

                            case PeerLeft left when _peers.TryRemove(left.NodeIdHex, out var gone):
                                if (gone.OverlayIp is not null)
                                {
                                    _ipToNode.TryRemove(gone.OverlayIp, out _);
                                }

                                _gateways.TryRemove(left.NodeIdHex, out _);
                                RebuildSubnetRoutes(); // its advertised subnets leave the pick set — LOCAL-default rules for them go away on this same change (plan exit-node-lan-access)
                                if (_gatewayNodeId == left.NodeIdHex)
                                {
                                    _gatewayNodeId = null;
                                    foreach (var gw in _gateways.Values) { _gatewayNodeId = gw.NodeIdHex; break; }
                                }
                                if (_preferredGatewayNodeId == left.NodeIdHex)
                                {
                                    _preferredGatewayNodeId = null;
                                    Diag?.Invoke($"gateway: preferred exit-node {left.NodeIdHex} left — preference cleared");
                                }
                                PeerPresenceChanged?.Invoke(new MeshPresence(left.NodeIdHex, gone.Hostname ?? "", gone.OverlayIp?.ToString(), false));
                                if (gone.IsGateway)
                                {
                                    FireGatewaySelectionChanged();
                                }

                                break;

                            case UpdateNotify un: // plan update-push-on-publish: runtime announcement push — dedup and event semantics live in SetUpdate (same as the registration seed)
                                SetUpdate(un.Announcement);
                                break;


                            case ControlUnknown uk:
                                Diag?.Invoke($"control: skipping unknown message type '{uk.Type}' (newer server?)");
                                break;

                            case PunchHint h when _peers.TryGetValue(h.FromNodeIdHex, out var peer):
                                foreach (var e in h.Endpoints)
                                {
                                    peer.AddEndpoint(ParseEp(e));
                                }

                                await StartHandshakeAsync(peer, ct).ConfigureAwait(false); // opportunistically open a direct path
                                break;

                            case ControlPong: // liveness clock already refreshed above — heartbeat RTT observation, purely additive
                                var pingSent = Volatile.Read(ref _pingSentTicks);
                                if (pingSent != 0)
                                {
                                    Volatile.Write(ref _pingSentTicks, 0); // one pong consumes one stamp — it must never attribute to the next heartbeat
                                    RecordHeartbeatRtt(pingSent, DateTime.UtcNow);
                                }

                                break;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // shutting down mid-handling — not a link problem
                    catch (Exception e) { NoteLinkLost("bad-frame", $"{e.GetType().Name}: {e.Message}"); Diag?.Invoke($"control: frame handling failed ({e.GetType().Name}: {e.Message}) — reconnecting for a clean directory snapshot"); break; }

                    pendingRead = StartPendingRead(liveStream, ct); // next frame only after consuming this one
                }

                if (ct.IsCancellationRequested)
                {
                    return;
                }
            }

            try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2)); // server may be briefly down or restarting

            var dead = Interlocked.Exchange(ref _control, null); // close the broken socket so the server observes our departure...
            try { dead?.Dispose(); } catch { /* already gone */ }
            _controlStream = null; // no live channel until the dial below lands — the read phase above must not touch it
            StopDataLink(); // the data-link belongs to the dead registration — re-opened with the next registration's token
            Diag?.Invoke($"tcp: reconnect attempt #{++_reconnects} to {_opt.ServerControlTcp}…");
            try
            {
                var (client, stream) = await ConnectAndRegisterAsync(ct).ConfigureAwait(false); // ...only after the new session is live
                _control = client;
                Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);
                _controlStream = stream;
                Volatile.Write(ref _pingSentTicks, 0); // fresh link — a stamp that somehow survived must not attribute to it (mirrors the NoteLinkLost clear)
                backoff = TimeSpan.FromSeconds(1);
                _ = RestartDataLink(ct); // tcp transport: a fresh link bound to this registration's token (no-op on udp)
                if (_linkLostAtUtc is { } lostAt) // the first loop pass is a fresh start, not a restore
                {
                    var now = DateTime.UtcNow;
                    LinkRestored?.Invoke(new ControlLinkRestored(now, now - lostAt));
                    _linkLostAtUtc = null;
                }
            }
            catch (OperationCanceledException) { return; } // shutting down mid-reconnect
            catch (Exception e) when (!ct.IsCancellationRequested) { Diag?.Invoke($"tcp: reconnect attempt #{_reconnects} failed — {e.Message}; retrying with backoff"); /* unreachable server / bad PSK */ }
        }
    }

    /// <summary>Periodically ask the server for our observed public endpoint so peers can reach us directly. On the tcp
    /// transport no probe is sent (the node has no UDP presence) — the loop only keeps the stats heartbeat; it resumes
    /// probing if a later registration falls back to UDP.</summary>
    private async Task WhoAmILoopAsync(CancellationToken ct)
    {
        var probe = Wire.Encode(UdpType.WhoAmI, _kp.Id, Array.Empty<byte>(), ReadOnlySpan<byte>.Empty);
        if (_opt.Stealth)
        {
            probe = _udpBox.Seal(probe, 32);
        }

        for (var tick = 0; !ct.IsCancellationRequested; tick++)
        {
            var tcp = ActiveTransport == DataTransport.Tcp;
            if (!tcp)
            {
                try { await _udp.SendAsync(probe, _opt.ServerUdp, ct).ConfigureAwait(false); } catch { /* transient */ }
            }

            if (_opt.Diag is not null && tick % 6 == 5) // ~every minute: a heartbeat of the data plane so "connected but silent" is visible in logs
            {
                Diag?.Invoke(FormatStatsHeartbeat(tcp));
            }

            try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>The minute data-plane heartbeat line (<see cref="WhoAmILoopAsync"/>): frame counters, the data-link state on the tcp
    /// transport, the local drop counters that replaced the per-packet drop lines (no-peer, no-exit, auth-failed, spoofed,
    /// data-link), and the packets handed to <see cref="Options.LocalEgress"/> (reflected, plan macos-app-groups).</summary>
    internal string FormatStatsHeartbeat(bool tcp)
    {
        var linkPart = tcp ? $", link tx={_stats.LinkFramesSent} rx={_stats.LinkFramesReceived} {(_link is not null ? "up" : "down")}" : "";
        var t = _stats.Snapshot();
        return $"stats: udp tx={_stats.UdpFramesSent} rx={_stats.UdpFramesReceived}{linkPart}, peers={_peers.Count}, control={(Volatile.Read(ref _control) is not null ? "up" : "down")}, transport={(tcp ? "tcp" : "udp")}"
            + $", drops no-peer={t.DropNoPeer} no-exit={t.DropNoExit} auth-failed={t.RxAuthFailed} spoofed={t.DropSpoofedSource} data-link={_stats.DataLinkDrops}"
            + $", reflected={_stats.ReflectedPackets}"; // plan macos-app-groups: LocalEgress deliveries (always 0 unless wired)
    }

    // ---- TCP data-link (plan tcp-data-transport) -----------------------------------------

    /// <summary>Budget for dial + DataLinkHello + DataLinkAccepted on one link attempt.</summary>
    private static readonly TimeSpan DataLinkOpenTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The server closed a data-link right after our hello (stale/unknown token) — retrying with the same token
    /// is pointless; the next registration brings a fresh one.</summary>
    private sealed class DataLinkRefusedException() : Exception("the server refused the data-link hello");

    /// <summary>One accepted data-link: the socket, its raw stream (binary <see cref="DataLinkFraming"/> after the
    /// accept) and a bounded drop-oldest send queue drained by a single writer — producers (TUN pump, receive handlers,
    /// keepalive sweep) never block on a slow TCP send.</summary>
    private sealed class DataLinkConn
    {
        private const int QueueCapacity = 1024;
        private readonly TcpClient _client;
        private readonly Channel<byte[]> _queue;
        private int _closed;

        public Stream Raw { get; }

        public DataLinkConn(TcpClient client, Stream raw, Action onDropped)
        {
            _client = client;
            Raw = raw;
            _queue = Channel.CreateBounded<byte[]>(
                new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
                _ => onDropped());
        }

        /// <summary>Never blocks: a full queue evicts its oldest frame. False once the link is closed.</summary>
        public bool TryEnqueue(byte[] datagram) => Volatile.Read(ref _closed) == 0 && _queue.Writer.TryWrite(datagram);

        /// <summary>The single writer: drains the queue onto the socket until the link closes or a write fails.</summary>
        public async Task WriterAsync()
        {
            try
            {
                await foreach (var d in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    await DataLinkFraming.WriteAsync(Raw, d, CancellationToken.None).ConfigureAwait(false); // a stalled write is unblocked by Close disposing the socket
                }
            }
            catch { /* socket gone — the reader observes it too */ }
            finally { Close(); }
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            _queue.Writer.TryComplete();
            try { _client.Dispose(); } catch { /* already gone */ }
        }
    }

    /// <summary>Tears down the current data-link (and its supervisor) and — when the tcp transport is active and the
    /// last registration carried a token — starts a fresh supervisor for it. Returns a task that completes after the
    /// new supervisor's FIRST open attempt (success or not), or null when no link is wanted. Called after every
    /// successful (re)registration.</summary>
    private Task? RestartDataLink(CancellationToken nodeCt)
    {
        var token = _dataToken;
        CancellationTokenSource? old, next = null;
        lock (_linkGate)
        {
            old = _linkCts;
            _linkCts = null;
            if (!_disposed && ActiveTransport == DataTransport.Tcp && token is not null)
            {
                next = CancellationTokenSource.CreateLinkedTokenSource(nodeCt);
                _linkCts = next;
            }
        }

        CancelQuietly(old);
        if (next is null)
        {
            return null;
        }

        var firstAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => DataLinkSupervisorAsync(token!, next, firstAttempt), CancellationToken.None);
        return firstAttempt.Task;
    }

    /// <summary>Stops the data-link supervisor and closes its link (control loss, dispose). Idempotent.</summary>
    private void StopDataLink()
    {
        CancellationTokenSource? old;
        lock (_linkGate)
        {
            old = _linkCts;
            _linkCts = null;
        }

        CancelQuietly(old);
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); } catch (ObjectDisposedException) { /* its supervisor already ended */ }
    }

    /// <summary>Owns one registration's data-link: opens it, runs it until it drops, and reconnects with capped backoff
    /// (1→2→4…30 s) using the same token. A refusal ends the supervisor — the next registration starts a new one.</summary>
    private async Task DataLinkSupervisorAsync(string token, CancellationTokenSource cts, TaskCompletionSource firstAttempt)
    {
        var ct = cts.Token;
        var backoff = TimeSpan.FromSeconds(1);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                DataLinkConn? link = null;
                string? failure = null;
                try { link = await OpenDataLinkAsync(token, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (DataLinkRefusedException) { Diag?.Invoke("transport: data-link refused by the server — waiting for the next registration"); return; }
                catch (Exception e) { failure = $"{e.GetType().Name}: {e.Message}"; }

                if (link is not null)
                {
                    _link = link;
                    firstAttempt.TrySetResult();
                    Diag?.Invoke($"transport: tcp data-link up to {_opt.ServerControlTcp}");
                    backoff = TimeSpan.FromSeconds(1);
                    var reason = await RunDataLinkAsync(link, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested)
                    {
                        Diag?.Invoke("transport: tcp data-link closed");
                        return;
                    }

                    Diag?.Invoke($"transport: tcp data-link down ({reason}) — reconnecting in {(int)backoff.TotalSeconds}s");
                }
                else
                {
                    firstAttempt.TrySetResult();
                    Diag?.Invoke($"transport: tcp data-link failed ({failure}) — retrying in {(int)backoff.TotalSeconds}s");
                }

                try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2));
            }
        }
        finally
        {
            firstAttempt.TrySetResult();
            cts.Dispose();
        }
    }

    /// <summary>Dials the server's control port with a fresh socket (marked/protected like the control socket), sends
    /// <see cref="DataLinkHello"/> through <see cref="ControlCryptoStream"/> (sealed when stealth is on) and waits for
    /// <see cref="DataLinkAccepted"/>. Throws <see cref="DataLinkRefusedException"/> when the server closes instead.</summary>
    private async Task<DataLinkConn> OpenDataLinkAsync(string token, CancellationToken ct)
    {
        var client = new TcpClient(AddressFamily.InterNetwork); // created up front so it can be marked/protected before connect
        try
        {
            if (_opt.FullTunnel && OperatingSystem.IsLinux())
            {
                TryMark(client.Client); // route the data-link out the real gateway, not into the TUN
            }

            _opt.ProtectSocket?.Invoke(client.Client); // Android: protect BEFORE connecting
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(DataLinkOpenTimeout);
            try
            {
                await client.ConnectAsync(_opt.ServerControlTcp, timeout.Token).ConfigureAwait(false);
                client.NoDelay = true; // small frames (handshakes, keepalives, interactive traffic) must not wait for Nagle
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                var raw = client.GetStream();
                using var hello = new ControlCryptoStream(raw, _psk, _opt.Stealth); // only the hello/accept exchange; disposing it leaves the socket open
                await ControlFraming.WriteAsync(hello, new DataLinkHello { NodeIdHex = NodeIdHex, Token = token }, timeout.Token).ConfigureAwait(false);
                if (await ControlFraming.ReadAsync(hello, timeout.Token).ConfigureAwait(false) is not DataLinkAccepted)
                {
                    throw new DataLinkRefusedException();
                }

                return new DataLinkConn(client, raw, _stats.DropDataLink);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"no data-link answer within {(int)DataLinkOpenTimeout.TotalSeconds}s");
            }
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Runs an accepted link until it drops or <paramref name="ct"/> fires: the writer drains the send queue,
    /// this method reads frames and dispatches them as relayed datagrams (from = ServerUdp). Returns the drop reason.</summary>
    private async Task<string> RunDataLinkAsync(DataLinkConn link, CancellationToken ct)
    {
        var writer = link.WriterAsync();
        var reason = "closed";
        try
        {
            using var stop = ct.Register(link.Close);
            while (true)
            {
                var frame = await DataLinkFraming.ReadAsync(link.Raw, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    reason = "server closed the link";
                    break;
                }

                try { await HandleDatagramAsync(frame, _opt.ServerUdp, viaLink: true).ConfigureAwait(false); }
                catch (CryptographicFailure) { /* forged handshake/data -> drop */ }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested) { break; }
                catch (Exception e) { _diagThrottle.Log(Diag, "link-receive-handler", $"tcp: data-link receive handler faulted ({e.GetType().Name}: {e.Message}) — frame dropped, link continues"); }
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { reason = $"{e.GetType().Name}: {e.Message}"; }
        catch (Exception) { /* cancelled: torn down on purpose */ }
        finally
        {
            Interlocked.CompareExchange(ref _link, null, link); // only the CURRENT link unbinds
            link.Close();
        }

        await writer.ConfigureAwait(false); // never throws — it ends once Close completed the queue
        return reason;
    }

    // ---- helpers ---------------------------------------------------------------------

    /// <summary>Serializes our control-channel writes (pings) — see <see cref="_sendGate"/>.</summary>
    private async Task ControlWriteAsync(ControlMessage msg, CancellationToken ct)
    {
        var stream = _controlStream;
        if (stream is null)
        {
            throw new InvalidOperationException("no control channel");
        }

        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try { await ControlFraming.WriteAsync(stream, msg, ct).ConfigureAwait(false); }
        finally { _sendGate.Release(); }
    }

    /// <summary>Reachable UDP endpoints learned for a peer (empty until the server broadcasts them). Test hook.</summary>
    public IReadOnlyList<IPEndPoint> GetEndpointsFor(string nodeIdHex) => _peers.TryGetValue(nodeIdHex, out var p) ? p.Endpoints : [];

    /// <summary>One peer's UDP data-plane path state as a read-only snapshot: candidate endpoints from the directory, the
    /// confirmed-direct endpoint (null = none), and whether the last frame arrived via relay — exactly the fields behind the
    /// debug line <c>udp: endpoints for &lt;peer&gt;: [...] direct=… viaRelayLastRx=…</c> (plan diagnostics-doctor-page #6).</summary>
    public sealed record PeerPath(string NodeIdHex, IReadOnlyList<IPEndPoint> Endpoints, IPEndPoint? DirectEp, bool LastRxViaRelay);

    /// <summary>Read-only per-peer path snapshot for every known peer (doctor's peer-path check): volatile copy-on-write reads
    /// only, never mutates link state — safe to call while the TUN/UDP loops run. Best-effort: concurrent updates may or may not
    /// be included.</summary>
    public IReadOnlyList<PeerPath> GetPeerPaths() =>
        _peers.Select(kv => new PeerPath(kv.Key, kv.Value.Endpoints, kv.Value.DirectEp, kv.Value.LastRxViaRelay)).ToList();

    /// <summary>Test hook — appends an arbitrary candidate endpoint to a known peer's list as if the directory had learned it
    /// (no-op for unknown peers): lets tests stage stale/blackhole candidates and exercise the dual-copy fallback.</summary>
    internal void AddTestEndpoint(string nodeIdHex, IPEndPoint ep)
    {
        if (_peers.TryGetValue(nodeIdHex, out var p))
        {
            p.AddEndpoint(ep);
        }
    }
    private Peer GetOrCreatePeer(byte[] srcId, byte[] pubKey) => _peers.GetOrAdd(Identity.Display(srcId), id => new Peer(pubKey) { NodeIdHex = id });

    /// <summary>Stamps SO_MARK on a socket so an ip rule can route idnet's own traffic around the TUN (full-tunnel
    /// loop avoidance). Needs CAP_NET_ADMIN — best-effort, ignored otherwise (see <see cref="SocketMarking"/>).</summary>
    private static bool TryMark(Socket s) => SocketMarking.TryMark(s, SocketMark);

    private static IPEndPoint ParseEp(string s) { var p = s.Split(':'); return new IPEndPoint(IPAddress.Parse(p[0]), int.Parse(p[1])); }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        StopDataLink(); // closes the data-link socket — the server unbinds it
        _udp.Dispose();
        _control?.Dispose(); // closing the control socket makes the server observe our departure and broadcast PeerLeft
        _udpBox.Dispose();
        await Task.CompletedTask;
    }
}
