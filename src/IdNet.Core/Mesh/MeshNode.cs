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
    /// <param name="Access">Optional per-peer access rules (plan mesh-inter-device-access): consulted for every packet whose
    /// destination resolves to a known peer; blocked packets are dropped silently and counted in DropAccessBlocked. Null = allow all.</param>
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
    public sealed record Options(IPEndPoint ServerControlTcp, IPEndPoint ServerUdp,
        bool AdvertiseGateway = false, bool FullTunnel = false, Func<Socket, bool>? ProtectSocket = null,
        Action<string>? Diag = null, IReadOnlyList<IPAddress>? DnsServers = null, string? NetworkId = null, string? Name = null, TimeSpan? KeepaliveInterval = null,
        string? PreferredGatewayNodeId = null, PeerAccessPolicy? Access = null, Func<RouteQuery, IReadOnlyList<RouteDecision>>? RouteFor = null,
        Func<RouteDecision>? RouteDefault = null, Func<IPAddress, IReadOnlyCollection<string>?>? DomainsFor = null, DataTransport Transport = DataTransport.Udp,
        TimeSpan? PingInterval = null, Func<FlowKey, string?>? PacketAppFor = null, Func<FlowKey, string?>? KernelRouteFor = null, Action<ReadOnlySpan<byte>>? LocalEgress = null,
        TimeSpan? RekeyInterval = null, TimeSpan? RekeyTimeout = null, TimeSpan? RekeyGrace = null,
        Action<ReadOnlySpan<byte>>? RouteRefuse = null,
        bool Direct = true, Func<IReadOnlyList<string>>? LocalSubnetsProvider = null, string? DirectoryCachePath = null, int DirectHsPerSourcePerMinute = 5, int DirectHsGlobalPerMinute = 10, Action<string, IReadOnlyList<System.Net.IPAddress>>? DirectEndpointsChanged = null,
        Func<CancellationToken, Task>? OnBeforeControlReconnect = null, TimeSpan? ExitPingInterval = null,
        Func<IPAddress, bool>? RouteDefaultExempt = null);

    /// <summary>The "this device" gateway sentinel as the hooks hand it over — the same value as the client's
    /// <c>IdNet.Client.Tunnel.Gateway.Local</c> (plan local-exit-node). Never an advertised node id: without
    /// <see cref="Options.LocalEgress"/> it falls through the pick like an offline node; with it, it is a <b>local</b> verdict (plan
    /// macos-app-groups).</summary>
    public const string LocalGatewayId = "local";

    /// <summary>The remembered verdict of a first fragment whose app row refused (<see cref="FragmentAffinity"/>, plan
    /// one-routing-table #283's follow-up issue #286): the later fragments of that datagram are silently dropped — no peer,
    /// no reflection, no refusal answer of their own (the first fragment already got the RST / ICMP admin-prohibited).
    /// Like <see cref="LocalGatewayId"/> this is a verdict, not a node — never confused, node ids are hex.</summary>
    internal const string RefusedVerdictId = "refused";

    private readonly KeyPair _kp;
    private readonly byte[] _serverPub; // the server's static public key (config serverPubHex): the IK responder key the control session authenticates (plan per-client-keys)
    private readonly ITun _tun;
    private readonly Options _opt;
    private volatile IReadOnlyList<IPAddress>? _dnsServers;
    private readonly UdpClient _udp = new(AddressFamily.InterNetwork); // bound to an ephemeral port in the ctor

    // ---- LAN direct plane (plan lan-direct #178) -------------------------------------------------------------

    /// <summary>Cache TTL for the local-prefix enumeration behind the on-link predicate: interfaces come and go
    /// (Wi-Fi ↔ cable), and a directory update forces a refresh too — but not per packet.</summary>
    private static readonly TimeSpan LocalPrefixTtl = TimeSpan.FromSeconds(30);

    private DateTime _localPrefixesAtUtc = DateTime.MinValue;
    private IReadOnlyList<(uint Net, int Len)> _localPrefixes = [];
    private readonly LanHandshakeBudget _hsBudget; // plan lan-direct #178: raw-LAN handshakes are answered only during a control outage, on a budget

    /// <summary>The on-link address set: live non-loopback, non-TUN IPv4 prefixes, or the injected snapshot (tests).
    /// <paramref name="LocalSubnetsProvider"/> (Options) returns CIDR strings; a malformed entry is skipped.</summary>
    private IReadOnlyList<(uint Net, int Len)> LocalPrefixes()
    {
        if (_opt.LocalSubnetsProvider is { } provider)
        {
            return ParsePrefixes(provider());
        }

        if (DateTime.UtcNow - _localPrefixesAtUtc < LocalPrefixTtl)
        {
            return _localPrefixes;
        }

        var list = new List<(uint, int)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up
                    || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue; // loopback never carries a (sanitized) candidate; our own TUN holds only overlay space
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && ua.PrefixLength is >= 0 and <= 32)
                    {
                        list.Add((Ipv4Cidr.ToUInt32(ua.Address), ua.PrefixLength));
                    }
                }
            }
        }
        catch (Exception)
        {
            // Enumeration is best-effort: a failure leaves the previous set (or empty) — no direct sends, relay unaffected.
        }

        _localPrefixes = list;
        _localPrefixesAtUtc = DateTime.UtcNow;
        return _localPrefixes;
    }

    private static IReadOnlyList<(uint Net, int Len)> ParsePrefixes(IReadOnlyList<string> cidrs)
    {
        var list = new List<(uint, int)>(cidrs.Count);
        foreach (var cidr in cidrs)
        {
            if (Ipv4Cidr.TryParse(cidr, out var p))
            {
                list.Add((p.Network, p.PrefixLen));
            }
        }

        return list;
    }

    /// <summary>True when <paramref name="ip"/> falls in the prefix <paramref name="net"/>/<paramref name="len"/> — the pure
    /// predicate behind the on-link gate (tested directly).</summary>
    internal static bool IpInPrefix(uint ip, uint net, int len) => (ip & Netmask(len)) == (net & Netmask(len));

    private static uint Netmask(int len) => len <= 0 ? 0u : len >= 32 ? 0xFFFFFFFFu : ~0u << (32 - len); // C# shifts mod 32 — the /0 and /32 edges need explicit arms

    /// <summary>True when an address belongs to one of this host's live local subnets — the gate every LAN candidate
    /// must pass before a frame is ever aimed at it (the announced list alone never authorizes a send).</summary>
    private bool IsOnLink(IPAddress ip)
    {
        var u = Ipv4Cidr.ToUInt32(ip);
        return LocalPrefixes().Any(p => IpInPrefix(u, p.Net, p.Len));
    }

    /// <summary>Our own LAN endpoint claims for registration: the bound UDP port on each live RFC1918 interface, run
    /// through the same sanitizer the server applies (canonical, deduped, capped). Null when disabled — the field is
    /// then simply absent from the wire.</summary>
    private List<string>? OwnLanAddressesForRegistration()
    {
        if (!_opt.Direct)
        {
            return null; // direct=off: no claim, nothing for a peer to try — byte-identical to the pre-lan-direct register
        }

        var port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        var claims = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up
                    || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && LanEndpoints.IsPrivate(ua.Address))
                    {
                        claims.Add($"{ua.Address}:{port}");
                    }
                }
            }
        }
        catch (Exception)
        {
            // A host that cannot enumerate interfaces simply declares nothing — the relay carries everything, as before.
        }

        return LanEndpoints.Sanitize(claims);
    }

    // ---- TCP data-link state (plan tcp-data-transport) ----
    private volatile int _activeTransport;           // (int)DataTransport — Tcp once registered with Options.Transport = Tcp
    private volatile string? _dataToken;             // the latest registration's Registered.DataToken (null until registered)
    private volatile DataLinkConn? _link;            // the live data-link (null while down)
    private CancellationTokenSource? _linkCts;       // the current link supervisor's lifetime — cancelled on control loss / re-registration / dispose
    private readonly object _linkGate = new();
    private volatile bool _disposed;

    /// <summary>The effective data-plane transport: <see cref="DataTransport.Tcp"/> once registered when <see cref="Options.Transport"/>
    /// asks for it; else <see cref="DataTransport.Udp"/> (also before the first registration).</summary>
    public DataTransport ActiveTransport => (DataTransport)_activeTransport;

    /// <summary>Test hook — whether the TCP data-link is currently connected and accepted.</summary>
    internal bool DataLinkUp => _link is not null;

    /// <summary>Test hook — UDP data-plane frames this node sent (tcp transport must keep this at zero).</summary>
    internal long UdpFramesSent => _stats.UdpFramesSent;

    /// <summary>Test hook — LAN-direct frames this node sent (plan lan-direct #178).</summary>
    internal long DirectFramesSent => _stats.DirectFramesSent;

    /// <summary>Test hook — LAN-direct frames this node received (plan lan-direct #178).</summary>
    internal long DirectFramesReceived => _stats.DirectFramesReceived;

    /// <summary>Test hook — this node's bound UDP data port: the address a loopback LAN candidate must name (plan lan-direct #178).</summary>
    internal int TestUdpPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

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
        Volatile.Write(ref _exitProbeSentTicks, 0); // …same for an outstanding exit probe: its replies died with the link (plan #190)
        var now = DateTime.UtcNow;
        _linkLostAtUtc = now;
        SafeInvoke(() => LinkLost?.Invoke(new ControlLinkLost(now, reason, detail, now - _linkUpAtUtc, _reconnects + 1)), "LinkLost"); // #244: raised from the supervisor's link-loss paths — a throwing host handler must never take the loop with it
    }

    /// <summary>#244: the control supervisor is fire-and-forget and its host callbacks are arbitrary code — a throw escaping
    /// one of them silently kills ALL of control-plane liveness (no pings, so the server reaps us as "silent", and nothing
    /// ever reconnects) while the UI sticks at "Connected" — the FM3 class. A throwing handler costs one narrated line, never
    /// the loop; the narration goes through <see cref="SafeDiag"/> so a throwing diagnostic sink cannot become the new killer.</summary>
    private void SafeInvoke(Action hostCall, string what)
    {
        try { hostCall(); }
        catch (Exception e) { SafeDiag($"control: {what} handler threw ({e.GetType().Name}: {e.Message}) — ignored, the supervisor lives on"); }
    }

    /// <summary>Best-effort supervisor narration for <see cref="SafeInvoke"/>: the host sink itself is host code (#244),
    /// so even the line about a throwing handler is written inside a guard — this never rethrows.</summary>
    private void SafeDiag(string line)
    {
        try { Diag?.Invoke(line); }
        catch { /* the diagnostic sink itself threw — nothing left that could safely report it */ }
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

    // ---- Session rekey (plan per-client-keys): every RekeyInterval the node runs a fresh IK handshake inside the sealed
    // control channel (rekey-init m1 / rekey-ok m2) and switches the tcp keys and its udp / link send keys; the previous
    // udp / link receive keys stay valid for RekeyGrace. No rekey-ok within RekeyTimeout = tear down + full reconnect.
    private readonly TimeSpan _rekeyInterval = TimeSpan.FromMinutes(5);
    private readonly TimeSpan _rekeyTimeout = TimeSpan.FromSeconds(30);
    private readonly TimeSpan _rekeyGrace = TimeSpan.FromSeconds(10);
    private PendingRekey? _pendingRekey; // the rekey-init awaiting its rekey-ok (null when none is in flight)
    private long _rekeys;

    /// <summary>A sent rekey-init: the session it was sent on, the initiator state that completes it, and the signal the rekey
    /// loop waits on.</summary>
    private sealed record PendingRekey(ControlSession Session, ControlSession.RekeyInitiator Initiator, TaskCompletionSource Done);

    /// <summary>Test hook — rekeys completed since start.</summary>
    internal long RekeyCount => Interlocked.Read(ref _rekeys);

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

    // ---- Exit-peer RTT probing (plan #190): the ACTIVE twin of the heartbeat ring above — one ICMP echo per
    // _exitPingInterval to the effective exit peer, sent through the ordinary peer-send path so it rides the same live
    // carrier as user data (relay, LAN-direct lane, TCP data-link) and answered by the remote host's kernel. Purely
    // additive observation: zero wire change, sessions and liveness untouched; the reply is recognized at ingress and
    // swallowed, never handed to the stack. Nothing is probed from an exit-role/forwarding node (it IS an exit), from a
    // node without a full tunnel (no gateway target), or while no gateway advertises — those stay silent and null.
    private static readonly TimeSpan ExitPingInterval = TimeSpan.FromSeconds(5);
    private TimeSpan _exitPingInterval = ExitPingInterval; // Options.ExitPingInterval (test knob) may shrink it
    private readonly object _exitRttGate = new();          // protects the exit sample ring below
    private readonly List<double> _exitRttSamples = [];    // last 12 exit RTTs in ms, oldest first
    private DateTime? _exitRttLastAtUtc;
    private string? _exitRttNodeId;                        // the exit node the ring belongs to (null = nothing measured)
    private long _exitProbeSentTicks;                      // UtcNow ticks of the one outstanding probe; 0 = none
    private volatile string? _exitProbeTarget;             // the node id the outstanding stamp belongs to

    /// <summary>Snapshot of the RTT to the effective exit node measured by the active ICMP probes — null while nothing is
    /// measurable (idle, exit role, no advertising gateway, no full tunnel) or before the first reply. Shape mirrors
    /// <see cref="ControlRtt"/> plus <see cref="ExitRttSample.NodeIdHex"/> naming the measured node; a target change
    /// clears the ring, so a snapshot never mixes samples from two exits.</summary>
    public ExitRttSample? ExitRtt
    {
        get
        {
            lock (_exitRttGate)
            {
                if (_exitRttSamples.Count == 0)
                {
                    return null;
                }

                var mean = _exitRttSamples.Average();
                int n = _exitRttSamples.Count;
                return new(
                    LastMs: _exitRttSamples[^1],
                    AvgMs: n >= 2 ? mean : null,
                    JitterMs: n >= 2 ? _exitRttSamples.Sum(s => Math.Abs(s - mean)) / n : null,
                    AtUtc: _exitRttLastAtUtc,
                    NodeIdHex: _exitRttNodeId);
            }
        }
    }

    /// <summary>Folds one exit-probe round trip into the ring, attributed to the one outstanding stamp only: AEAD proved
    /// which peer answered and <see cref="IcmpProbe.IsPeerEchoReplyFrom"/> that the echo came from the probed address —
    /// a late reply (its stamp already re-armed, cleared by a link loss or retarget) is swallowed with the packet, and a
    /// backward clock or a sample that outlived ten intervals (the probe sat in the pre-handshake queue) never poisons
    /// the ring. Called on the receive path of the probed peer.</summary>
    private void RecordExitRtt(string nodeIdHex, IPAddress? peerIp, ReadOnlySpan<byte> ipPacket)
    {
        var sentTicks = Interlocked.Exchange(ref _exitProbeSentTicks, 0); // one probe, one answer: consume the stamp either way
        if (sentTicks == 0 || _exitProbeTarget != nodeIdHex || peerIp is null || !IcmpProbe.IsPeerEchoReplyFrom(ipPacket, peerIp))
        {
            return;
        }

        var ms = (DateTime.UtcNow.Ticks - sentTicks) / 10_000.0;
        if (ms < 0 || ms > _exitPingInterval.TotalMilliseconds * 10)
        {
            return;
        }

        lock (_exitRttGate)
        {
            _exitRttSamples.Add(ms);
            if (_exitRttSamples.Count > 12)
            {
                _exitRttSamples.RemoveAt(0); // drop-oldest, same as the heartbeat ring
            }

            _exitRttLastAtUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Drops the exit ring and the outstanding stamp — the node simply is not measurable right now (no effective
    /// exit peer, exit role, no tunnel), and a snapshot must never outlive the path it measured.</summary>
    private void ClearExitRtt()
    {
        Volatile.Write(ref _exitProbeSentTicks, 0);
        _exitProbeTarget = null;
        lock (_exitRttGate)
        {
            if (_exitRttSamples.Count == 0 && _exitRttNodeId is null)
            {
                return; // already nothing — keep the lock-free steady state for unmeasurable nodes quiet
            }

            _exitRttSamples.Clear();
            _exitRttLastAtUtc = null;
            _exitRttNodeId = null;
        }
    }

    /// <summary>A handshake with no reply for this long is abandoned and re-initiated on the next packet — a lost
    /// HsInit/HsReply datagram must not wedge the peer in Pending forever (its OutQueue would grow drop-oldest).
    /// Instance state so tests can shrink it via <see cref="HandshakeRetryWindow"/>; default unchanged at 8 s.</summary>
    private TimeSpan _handshakeRetryAfter = TimeSpan.FromSeconds(8);

    /// <summary>Test hook — this node's handshake retry window (default: the 8 s above). Shrinking it lets a test drive
    /// re-initiations without waiting real seconds; set before StartAsync.</summary>
    internal TimeSpan HandshakeRetryWindow { get => _handshakeRetryAfter; set => _handshakeRetryAfter = value; }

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

    /// <summary>Spec #210: hex Ed25519 public half of the server's update-signing key, learned from Registered (null until a
    /// registration carries it — old servers never do). The LAST-LEARNED value: a re-registration that carries the key refreshes
    /// it (the rotation carrier); one that omits it keeps what was known, so a downloads-off answer never un-pins a learned key.</summary>
    public string? UpdateSignPublicHex { get; private set; }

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

    /// <summary>Raised (spec #210) when a (re)registration carried an update-signing key DIFFERENT from the one already learned —
    /// including the first time. Host layers persist it (desktop: the profile pin). Control thread; the property is settled when it fires.</summary>
    public event Action<string>? UpdateKeyLearned;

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
    private volatile string? _gatewayNodeId;   // first advertised exit node (default-route anchor)
    private readonly ConcurrentDictionary<string, Peer> _gateways = new();       // nodeIdHex -> peer for every peer currently advertising exit
    private volatile string? _preferredGatewayNodeId; // user-selected preferred gateway (null = auto-pick)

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

        _kp = kp; _serverPub = (byte[])serverPub.Clone(); _tun = tun; _opt = opt;
        RegisteredName = string.IsNullOrWhiteSpace(opt.Name) ? System.Net.Dns.GetHostName() : opt.Name!.Trim(); // the hostname we register under — also what our own local zone answers for us (plan resolver-self-name-nxdomain)
        _dnsServers = opt.DnsServers;
        _preferredGatewayNodeId = opt.PreferredGatewayNodeId;
        _fragmentAffinity = opt.PacketAppFor is null && opt.KernelRouteFor is null && opt.LocalEgress is null ? null : new FragmentAffinity(); // plan traffic-rules-app-groups under plan one-routing-table #283: only a flow-hooked or reflecting node routes a fragment by app
        _localEgress = opt.LocalEgress;
        if (opt.KeepaliveInterval is { } ka) { _keepaliveInterval = ka; _staleSessionAfter = TimeSpan.FromTicks(ka.Ticks * 3); } // tests shrink both together; production keeps the calm default
        if (opt.PingInterval is { } pi) { _pingInterval = pi; } // test knob (same pattern as KeepaliveInterval) — tests force heartbeats quickly; production keeps the 15 s default
        if (opt.ExitPingInterval is { } xp) { _exitPingInterval = xp; } // test knob (plan #190) — tests force exit probes quickly; production keeps the 5 s cadence
        _rekeyInterval = opt.RekeyInterval ?? _rekeyInterval; // test knobs — production keeps 5 min / 30 s / 10 s
        _rekeyTimeout = opt.RekeyTimeout ?? _rekeyTimeout;
        _rekeyGrace = opt.RekeyGrace ?? _rekeyGrace;
        NodeIdHex = Identity.Display(kp.Id);
        _hsBudget = new LanHandshakeBudget(opt.DirectHsPerSourcePerMinute, opt.DirectHsGlobalPerMinute);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0)); // reserve a local UDP port so receives work and WhoAmI reports it
        // Windows reports an ICMP port-unreachable for an earlier send as WSAECONNRESET on the NEXT receive — on a socket
        // that talks to many peers that is noise, not a failure. SIO_UDP_CONNRESET off makes it behave like Linux/macOS.
        if (OperatingSystem.IsWindows())
        {
            _udp.Client.IOControl(unchecked((int)0x9800000C) /* SIO_UDP_CONNRESET */, [0, 0, 0, 0], null);
        }

        // Socket exemption: every data-plane frame goes to the server from this socket, so under a full tunnel it must bypass our own TUN.
        if (_opt.FullTunnel && OperatingSystem.IsLinux())
        {
            TryMark(_udp.Client); // SO_MARK loop-avoidance (needs CAP_NET_ADMIN)
        }

        _opt.ProtectSocket?.Invoke(_udp.Client); // Android: VpnService.protect keeps our traffic out of the TUN
    }

    /// <summary>Per-peer link state: identity, directory attributes, and the established session (if any).</summary>
    private sealed class Peer(byte[] pubKey)
    {
        public required string NodeIdHex { get; init; }
        public byte[] PubKey = pubKey;
        public IPAddress? OverlayIp;
        public string Hostname = "";                      // device name from the directory (display label)
        public bool IsGateway;                            // peer advertises internet exit (full-tunnel target)
        public string? ClientVersion;                     // peer's app build stamp from the directory (diagnostics only)
        public string? Transport;                         // plan tcp-badge #186: the transport the peer declared ("tcp" only; null = udp) — with the local ActiveTransport it decides GetPeers' DirectEligible
        public DateTime LastSpoofDiagUtc;                 // last inbound source-policy drop logged for this peer (Diag throttle)

        // LAN-direct plane (plan lan-direct #178): the peer's announced endpoints (whole-snapshot swap —
        // endpoints the on-link gate lets through are aimed at on the dual-copy path), and the one endpoint an
        // AUTHENTICATED direct frame came from — the pin. The announced list alone never pins, never replies.
        private volatile IReadOnlyList<IPEndPoint> _lanCandidates = [];
        public IReadOnlyList<IPEndPoint> LanCandidates { get => _lanCandidates; set => _lanCandidates = value; }
        public volatile IPEndPoint? DirectEp;

        // Session (populated once the handshake completes on either side).
        public CipherState? Send, Recv;
        public Handshake.PendingInitiator? Pending;   // set while we wait for HsReply
        public readonly Queue<byte[]> OutQueue = new();  // IP packets buffered until the session is ready (bounded: drop-oldest)

        public DateTime LastHandshakeAttemptUtc;      // gates re-initiation of a stalled handshake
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

        var (control, stream) = await ConnectAndRegisterAsync(ct).ConfigureAwait(false); // first failure must surface to the caller
        _control = control;

        Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);
        _controlStream = stream;
        _ = Task.Run(() => ControlSupervisorAsync(ct), CancellationToken.None);           // reads updates, pings, reconnects across drops
        _ = Task.Run(() => UdpReceiveLoopAsync(ct), CancellationToken.None);
        _ = Task.Run(() => WhoAmILoopAsync(ct), CancellationToken.None);                  // keep our observed addr fresh on server
        _ = Task.Run(() => KeepaliveSweepAsync(ct), CancellationToken.None);              // idle-peer probes + stale-session teardown
        _ = Task.Run(() => ExitPingLoopAsync(ct), CancellationToken.None);                // active exit-peer RTT probes (plan #190) — self-gating, silent when nothing is measurable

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

    /// <summary>True while a control session object is installed. The supervisor nulls it the moment a reconnect cycle
    /// begins (<c>Interlocked.Exchange</c> before the dial), so "not up" means: the link dropped or never came up — the
    /// outage window the LAN handshake responder listens in (plan lan-direct #178).</summary>
    private bool ControlUp => Volatile.Read(ref _control) is not null;

    /// <summary>Plan lan-direct #178, spec step 4: persist the directory (own assignment + members with their LAN claims)
    /// so a later session can open peer sessions from the LAN while the server is unreachable. Fire-and-forget durable:
    /// any I/O failure only costs the outage feature, never the live data plane. Disabled without a path or with direct=off.</summary>
    private void WriteCache()
    {
        if (!_opt.Direct || _opt.DirectoryCachePath is not { Length: > 0 } path)
        {
            return;
        }

        try
        {
            var peers = _peers.Values
                .Where(p => p.PubKey.Length == Crypto.KeyLen) // an identity we cannot authenticate a handshake against is not worth an outage entry
                .Select(p => new CachedPeer(p.NodeIdHex, Convert.ToHexString(p.PubKey), p.OverlayIp?.ToString(), p.Hostname, p.LanCandidates.Count > 0 ? [.. p.LanCandidates.Select(c => c.ToString()!)] : null))
                .ToArray();
            MeshDirectoryCache.Save(path, new CachedDirectory(OverlayIp?.ToString(), OverlaySubnet?.ToString(), peers));
        }
        catch (Exception e)
        {
            _diagThrottle.Log(Diag, "lan-cache", $"lan: directory cache write failed ({e.Message}) — outage mode will start empty");
        }
    }

    /// <summary>Seed members from the outage cache (plan lan-direct #178). Only the LOCAL node's view of the world is
    /// restored — identity, overlay address, LAN claims — sessions are never cached (the point of the outage handshake
    /// is to build a fresh one). Entries are placeholders the directory will re-confirm or replace.</summary>
    internal void RestoreFromCache()
    {
        if (!_opt.Direct || _opt.DirectoryCachePath is not { Length: > 0 } path)
        {
            return;
        }

        var cached = MeshDirectoryCache.Load(path);
        if (cached is null)
        {
            return;
        }

        foreach (var p in cached.Peers)
        {
            if (p.NodeIdHex == NodeIdHex || !p.PubKeyHex.All(c => Uri.IsHexDigit(c)) || p.PubKeyHex.Length != Crypto.KeyLen * 2)
            {
                continue; // a cache we wrote ourselves should not contain these — a hand-edited one is treated as junk
            }

            UpsertPeer(p.NodeIdHex, Convert.FromHexString(p.PubKeyHex), p.OverlayIp, p.Hostname, lanAddresses: p.LanAddresses ?? []);
        }

        Diag?.Invoke($"lan: outage cache restored — {cached.Peers.Length} member(s) from {path}");
    }

    private void ApplyRegistration(Registered reg)
    {
        // Transport first: OverlayIp is the "registered" signal hosts poll for (WaitForOverlayIpAsync), so ActiveTransport
        // must already be settled when it appears — the desktop engine logs the effective transport right after.
        ApplyTransport(reg.DataToken);
        OverlayIp = IPAddress.Parse(reg.AssignedIp);
        OverlaySubnet = reg.Subnet ?? throw new InvalidDataException("Registered carries no Subnet");
        ServerVersion = reg.ServerVersion;
        if (reg.UpdateSignPublicHex is { } signKey)
        {
            if (!string.Equals(signKey, UpdateSignPublicHex, StringComparison.Ordinal))
            {
                UpdateSignPublicHex = signKey; // spec #210: learn/refresh the pinned update key (an omitted field keeps the last-learned key — never un-pin from the wire)
                UpdateKeyLearned?.Invoke(signKey);
            }
        }

        SetUpdate(reg.Update); // plan client-auto-update: seed the artifact announcement (a downloads-off server omits it -> null)
        GatewayApproved = reg.GatewayApproved; // plan server-admission-hardening #213: the server's verdict on OUR gateway claim (null = no claim / pre-#213 server)
        foreach (var p in reg.Peers)
        {
            UpsertPeer(p.NodeIdHex, Convert.FromHexString(p.PubKeyHex), p.OverlayIp, p.Hostname, p.Gateway, p.ClientVersion, lanAddresses: p.LanAddresses ?? [], transport: p.Transport); // plan lan-direct #178: the directory's LAN endpoint claims (empty = none); plan tcp-badge #186: the declared transport (null = udp)
        }

        // Spec #251: the registration snapshot is authoritative about MEMBERSHIP — reconcile the directory against it. A member
        // that left while this node was offline never received its PeerLeft, so without this prune the outage-cache seed keeps
        // the zombie in _peers/_ipToNode forever, re-persists it, and holds its direct/exit slot. Prune AFTER the upsert
        // (never clear-then-add): peers the snapshot carries keep their sessions, pins and directory state untouched.
        // Session guard: only entries that never authenticated a session (the cache-restored placeholders — the issue's zombie)
        // are removable here. An absent peer WITH an established session is a mid-reconnect race the other way: after a server
        // restart the first re-registering node sees everyone else absent, but their end-to-end sessions outlive the server —
        // pruning one blackholes the direction of the node that kept its side (its stale-session detector needs ~60 s) until
        // the peer's PeerJoined re-add. Such an entry self-heals: a live peer re-announces (PeerJoined); a departed one is
        // cleared at session teardown and pruned by the reconcile of a LATER registration. A departure tears no session down
        // by itself — SessionLooksStale wants a DATA frame sent AFTER the last authenticated receive and the keepalive probes
        // are excluded from that counter, so an idle session never looks stale and the guarded entry can outlive the peer
        // until the handshake path tears the session down (or PeerJoined re-adds the peer). The residual zombie class is
        // narrower than before #251, not eliminated.
        // The mirror race INSIDE the guard: a member that registered after this snapshot was built, whose PeerJoined has not
        // been processed yet and whose entry only the data plane created, is sessionless and snapshot-absent — it is pruned
        // with a spurious presence-left and a torn handshake, then re-added by that PeerJoined. The window is snapshot build
        // → prune (milliseconds); closing it would mean touching the handshake path, which is wider than this fix.
        var snapshotIds = new HashSet<string>(reg.Peers.Select(p => p.NodeIdHex), StringComparer.Ordinal);
        foreach (var stale in _peers.ToArray())
        {
            if (stale.Key != NodeIdHex && !stale.Value.SessionReady && !snapshotIds.Contains(stale.Key) && _peers.TryRemove(stale.Key, out var gone))
            {
                RemoveDepartedPeer(stale.Key, gone);
            }
        }

        WriteCache(); // the outage cache follows the reconciled directory — the snapshot plus any guarded live-sessioned entry it does not carry yet (plan lan-direct #178, spec #251)
    }

    /// <summary>Plan tcp-data-transport: records the registration's data-link token and derives the effective transport.</summary>
    private void ApplyTransport(string dataToken)
    {
        _dataToken = dataToken;
        _activeTransport = (int)_opt.Transport;
    }

    private void UpsertPeer(string nodeIdHex, byte[] pub, string? overlayIpStr, string? hostname, bool gateway = false, string? clientVersion = null, IReadOnlyList<string>? lanAddresses = null, string? transport = null)
    {
        var peer = _peers.GetOrAdd(nodeIdHex, id => new Peer(pub) { NodeIdHex = id });
        if (lanAddresses is not null)
        {
            ApplyLanCandidates(peer, lanAddresses); // plan lan-direct #178: the directory is authoritative — an EMPTY list (claims withdrawn on re-register) clears candidates and pin too
        }
        peer.Transport = transport; // plan tcp-badge #186: the directory is authoritative here too — every caller carries the current declaration (null = absent = udp); a member switching transports converges on its re-registration broadcast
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
        if (!string.IsNullOrEmpty(clientVersion))
        {
            peer.ClientVersion = clientVersion;
        }

        if (overlayIpStr is not null && IPAddress.TryParse(overlayIpStr, out var ip))
        {
            peer.OverlayIp = ip;
            _ipToNode[ip] = nodeIdHex;
        }
        WriteCache(); // join / address / LAN-claim change: keep the outage cache current (plan lan-direct #178)
    }

    /// <summary>Departure bookkeeping for a peer already removed from <see cref="_peers"/>: overlay/gateway indexes, the
    /// outage cache, its direct escape routes, the gateway anchors, and the presence event. ONE path serves both departures
    /// the directory can see — the live <c>PeerLeft</c> broadcast and the registration-snapshot reconcile (spec #251: a
    /// member that left while this node was offline vanishes with exactly the bookkeeping the live broadcast would have done).</summary>
    private void RemoveDepartedPeer(string nodeIdHex, Peer gone)
    {
        if (gone.OverlayIp is not null)
        {
            // Value-checked: the reconcile prunes AFTER the snapshot upsert and an overlay IP can be reassigned (a server
            // restart hands the same address to another member), so the map may already name the NEW owner — dropping that
            // entry blackholes the live member until its own re-registration. Only the departed peer's own mapping goes.
            _ipToNode.TryRemove(new KeyValuePair<IPAddress, string>(gone.OverlayIp, nodeIdHex));
        }

        _gateways.TryRemove(nodeIdHex, out _);
        WriteCache(); // the outage cache must not resurrect a departed member for a direct handshake (plan lan-direct #178)
        _opt.DirectEndpointsChanged?.Invoke(nodeIdHex, []); // and its escape routes go with it (plan lan-direct #178)
        if (_gatewayNodeId == nodeIdHex)
        {
            _gatewayNodeId = null;
            foreach (var gw in _gateways.Values) { _gatewayNodeId = gw.NodeIdHex; break; }
        }
        if (_preferredGatewayNodeId == nodeIdHex)
        {
            _preferredGatewayNodeId = null;
            Diag?.Invoke($"gateway: preferred exit-node {nodeIdHex} left — preference cleared");
        }
        PeerPresenceChanged?.Invoke(new MeshPresence(nodeIdHex, gone.Hostname ?? "", gone.OverlayIp?.ToString(), false));
        if (gone.IsGateway)
        {
            FireGatewaySelectionChanged();
        }
    }

    /// <summary>Plan lan-direct #178: swap in a peer's announced LAN endpoints — strict parse (the server already policy-checked;
    /// this only shields against a hand-built or older directory). A CHANGED claim resets the pin: the old endpoint may be a
    /// stale lease and the new ones must earn it again with an authenticated frame; the local-prefix cache is invalidated too
    /// (an interface change is exactly the moment both sides move).</summary>
    private void ApplyLanCandidates(Peer peer, IReadOnlyList<string> claims)
    {
        var list = new List<IPEndPoint>(claims.Count);
        var seen = new HashSet<string>();
        foreach (var claim in claims)
        {
            if (LanEndpoints.TryParse(claim, out var p) && seen.Add(p.Endpoint))
            {
                list.Add(new IPEndPoint(p.Address, p.Port));
            }
        }

        var same = list.Count == peer.LanCandidates.Count;
        if (same)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (!list[i].Equals(peer.LanCandidates[i]))
                {
                    same = false;
                    break;
                }
            }
        }

        if (!same)
        {
            peer.LanCandidates = list;
            peer.DirectEp = null;
            _localPrefixesAtUtc = DateTime.MinValue;
            _opt.DirectEndpointsChanged?.Invoke(peer.NodeIdHex, ActiveDirectEndpoints(peer)); // plan lan-direct #178: the platform escape routes track the ACTIVE set (the owner is a no-op where the marked socket already escapes)
        }
    }

    /// <summary>The peer's direct endpoints that frames can actually use right now: the pin plus every candidate on a live
    /// local subnet (plan lan-direct #178) — what a platform without a per-socket escape must route around its tunnel.</summary>
    private List<System.Net.IPAddress> ActiveDirectEndpoints(Peer p)
    {
        var set = new List<System.Net.IPAddress>();
        if (p.DirectEp is { } pin)
        {
            set.Add(pin.Address);
        }

        foreach (var c in p.LanCandidates)
        {
            if (IsOnLink(c.Address) && !set.Contains(c.Address))
            {
                set.Add(c.Address);
            }
        }

        return set;
    }

    /// <summary>Snapshot of currently-known peers for display: device name + overlay IP (+ gateway flag), plus the
    /// peer-panel extras (plan mesh-inter-device-access): last-seen time, liveness, and the DNS name it answers under.</summary>
    public IReadOnlyList<MeshPeer> GetPeers() => _peers.Values.Select(p => new MeshPeer(
        p.NodeIdHex, p.Hostname ?? "", p.OverlayIp?.ToString(), p.IsGateway, p.ClientVersion ?? "",
        LastSeenUtc: p.LastEncryptedRxUtc, Online: PeerOnline(p), DnsName: DnsNameFor(p),
        SameSubnet: p.DirectEp is not null || p.LanCandidates.Any(c => IsOnLink(c.Address)), DirectActive: p.DirectEp is not null,
        DirectEligible: ActiveTransport != DataTransport.Tcp && p.Transport != "tcp")).ToList(); // plan lan-direct #178: pinned OR at least one announced endpoint on a live local subnet — a display hint, computed even with direct=off (the pin itself reports direct traffic); plan tcp-badge #186: DirectEligible — the direct copy is UDP-only, so a direct path is possible only when this node's effective transport AND the peer's declared one are UDP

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
    /// <summary>The server's verdict on this session's gateway claim (plan server-admission-hardening #213):
    /// true = role effective (claim && approval), false = the claim is waiting for the device's approval in the server
    /// web UI, null = this registration claimed nothing or the server predates the echo. Set from every
    /// <see cref="Registered"/> (additive wire field); refreshed on each re-registration.</summary>
    public bool? GatewayApproved { get; private set; }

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
                peer = PickEgressPeer(span, ip, out var reflect, out var refused);
                if (refused)
                {
                    RefuseFiltered(span); // plan one-routing-table #283: a block row refused it — active refusal, counted, neither a delivery nor a silent drop
                    return;
                }

                if (reflect)
                {
                    _stats.Reflected(); // not a drop: the minute `stats:` heartbeat counts it separately
                    localEgress(span);
                    return;
                }
            }
            else
            {
                var refused = false;
                peer = (_opt.PacketAppFor is not null || _opt.KernelRouteFor is not null) && !isDns
                    ? PickFlowExitPeer(span, ip, out refused)
                    : PickExitPeer(ip, null, isDns, out refused); // the ONE table's rows for this destination (plan one-routing-table #283), when any exist
                if (refused)
                {
                    RefuseFiltered(span); // plan one-routing-table #283: a block row refused it (the refusal channel of plan internet-filter #161)
                    return;
                }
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

    /// <summary>The pick with the unchanged order — for callers a refusal cannot apply to (state reads) or that simply
    /// delegate a refused packet onward; the packet path in <c>OnTunPacketAsync</c> takes the out-refused overload.</summary>
    private Peer? PickExitPeer(IPAddress? destinationIp = null, FlowKey? flow = null) => PickExitPeer(destinationIp, flow, false, out _);

    /// <summary>The ONE routing walk for internet-bound traffic (plan one-routing-table #283): where the kernel already decided
    /// this flow (<see cref="Options.KernelRouteFor"/> — Linux read back from the app session's SNAT slot, the table applied
    /// upstream), that live node leads. Then the rows (<see cref="Options.RouteFor"/> asked with this packet's destination, its
    /// flow's app where the host names one, and the session's observed domains, in table order): first live <c>gateway</c> wins;
    /// a <c>block</c> answers <paramref name="refused"/> = true and no peer (DNS packets never refuse, and an overlay-space
    /// destination is the mesh path's own decision — its dead peer is a no-peer drop, not a refusal); a <c>local</c> row falls
    /// through here — where it leaves is decided below the tunnel (the kernel carve, the router), not by this pick. Then the tail
    /// (<see cref="TailPeer"/>). A dead row gateway falls through to the next row, then to the tail — a departed node never
    /// blackholes its domains. Without a table hook the answer is exactly the tail, byte-identical to the pre-table node.</summary>
    private Peer? PickExitPeer(IPAddress? destinationIp, FlowKey? flow, bool dns, out bool refused)
    {
        refused = false;
        if (flow is { } kf && KernelPeer(kf) is { } kernel)
        {
            return kernel; // the kernel applied the table to this flow already — its node leads the walk
        }

        foreach (var d in RowsFor(destinationIp, dns ? null : flow))
        {
            if (d.Kind == RouteActionKind.Gateway && TryGetAdvertisedGateway(d.NodeId!, out var p))
            {
                return p;
            }

            if (d.Kind == RouteActionKind.Block && !dns && !IsOverlayDestination(destinationIp))
            {
                refused = true;
                return null;
            }
        }

        return TailPeer(destinationIp, dns, sinkWired: false, out refused, out _);
    }

    /// <summary>The one policy consultation (plan one-routing-table #283): the rows matching this packet, in table order —
    /// destination, the flow's app where the host names one (<see cref="Options.PacketAppFor"/>), the session's observed
    /// domains (<see cref="Options.DomainsFor"/>). Null hook or null destination (the state read) = no rows consulted.</summary>
    private IReadOnlyList<RouteDecision> RowsFor(IPAddress? ip, FlowKey? flow)
    {
        if (_opt.RouteFor is not { } route || ip is null)
        {
            return [];
        }

        var app = flow is { } f && _opt.PacketAppFor is { } appOf ? appOf(f) : null;
        return route(RouteQuery.ForPacket(ip, app, _opt.DomainsFor is { } domains ? domains(ip) : null));
    }

    /// <summary>The node the kernel already gave this flow (plan one-routing-table #283), or null when there is no such hook,
    /// the flow rides no slot, or its node stopped advertising.</summary>
    private Peer? KernelPeer(FlowKey flow) =>
        _opt.KernelRouteFor is { } kernel && kernel(flow) is { } id && TryGetAdvertisedGateway(id, out var p) ? p : null;

    private static bool IsOverlayDestination(IPAddress? ip) => ip is not null && IpV4.IsOverlaySpace(ip);

    /// <summary>Destinations a block <c>Default</c> must not refuse (plan one-routing-table #283, AC6): the host names its own
    /// DNS egress through <see cref="Options.RouteDefaultExempt"/> — the same addresses its rows closure already exempts from
    /// block rows — so a machine sealed by the default still resolves its own names. Null hook or null destination = no
    /// exemption (the pre-exemption node, byte-identical).</summary>
    private bool RouteDefaultExempts(IPAddress? ip) =>
        ip is { } dest && _opt.RouteDefaultExempt is { } exempt && exempt(dest);

    /// <summary>The tail of the pick — everything the rows do not decide (plan one-routing-table #283): the runtime preference
    /// (<c>local</c> = the "this device" target: a verdict where a reflection sink can take it, no opinion otherwise — as the
    /// old pick treated the sentinel) → the policy default (<see cref="Options.RouteDefault"/>: a node id wins while advertising;
    /// <c>block</c> refuses — the default picker's "refuse everything else" — DNS packets, overlay-space destinations and the
    /// host's exempt DNS egress (<see cref="Options.RouteDefaultExempt"/>) excepted;
    /// <c>local</c> is a verdict only while no runtime preference replaced it) → the anchored gateway → first available → null.</summary>
    private Peer? TailPeer(IPAddress? ip, bool dns, bool sinkWired, out bool refused, out bool local)
    {
        refused = false;
        local = false;
        var preferred = _preferredGatewayNodeId;
        if (preferred == LocalGatewayId && sinkWired)
        {
            local = true; // the "this device" target with a reflection sink: a verdict, not a peer (plan macos-app-groups)
            return null;
        }

        if (preferred is not null && TryGetAdvertisedGateway(preferred, out var pref))
        {
            return pref;
        }

        if (_opt.RouteDefault is { } def)
        {
            var d = def();
            if (d.Kind == RouteActionKind.Gateway && TryGetAdvertisedGateway(d.NodeId!, out var p))
            {
                return p;
            }

            if (d.Kind == RouteActionKind.Block && !dns && !IsOverlayDestination(ip) && !RouteDefaultExempts(ip))
            {
                refused = true;
                return null;
            }

            if (d.Kind == RouteActionKind.Local && sinkWired && preferred is null)
            {
                local = true; // the policy default is "this device" while no runtime preference is set (plan local-exit-node)
                return null;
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

            var steeredByApp = _opt.PacketAppFor is { } appOf && appOf(flow) is not null;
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

    /// <summary>The pick for a full tunnel's non-DNS packet while <see cref="Options.LocalEgress"/> is wired (plan
    /// macos-app-groups): a peer, or <paramref name="local"/> = true (the packet leaves through this device; the result is then
    /// null). A destination in the overlay space is never local — it takes the plain walk. Otherwise the ONE table answers in
    /// table order (plan one-routing-table #283): the kernel echo leads; then the rows — first live <c>gateway</c>, a
    /// <c>local</c> row reflected, a <c>block</c> row refused — then the tail with its local verdicts. An app the host names
    /// rides the same rows: table order decides whether its own gateway row or a domain block above it speaks first. A first
    /// fragment's app-steered verdict — node, <see cref="LocalGatewayId"/> or refusal — is remembered in
    /// <see cref="FragmentAffinity"/> so the later fragments of the datagram follow it; a remembered refusal drops them
    /// silently (issue #286).</summary>
    private Peer? PickEgressPeer(ReadOnlySpan<byte> pkt, IPAddress ip, out bool local, out bool refused)
    {
        local = false;
        refused = false;
        if (IpV4.IsOverlaySpace(ip))
        {
            return _opt.PacketAppFor is not null || _opt.KernelRouteFor is not null
                ? PickFlowExitPeer(pkt, ip, out refused)
                : PickExitPeer(ip, null, false, out refused); // mesh space: never reflected — rows never speak for it either (the walk's own guard)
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

        var steeredByApp = _opt.PacketAppFor is { } appOf && appOf(flow) is not null;
        var peer = RowEgress(ip, steeredByApp ? flow : null, out local, out refused);
        if (steeredByApp && IpV4.TryFragment(pkt, out var key, out _) && (local || peer is not null)) // a FIRST fragment steered by its app: the datagram follows the verdict
        {
            _fragmentAffinity?.Remember(key, local ? LocalGatewayId : peer!.NodeIdHex, Environment.TickCount64);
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
    private Peer? RowEgress(IPAddress ip, FlowKey? flow, out bool local, out bool refused)
    {
        refused = false;
        foreach (var d in RowsFor(ip, flow))
        {
            if (d.Kind == RouteActionKind.Gateway && TryGetAdvertisedGateway(d.NodeId!, out var p))
            {
                local = false;
                return p;
            }

            if (d.Kind == RouteActionKind.Local)
            {
                local = true;
                return null;
            }

            if (d.Kind == RouteActionKind.Block)
            {
                local = false;
                refused = true;
                return null;
            }
        }

        return TailPeer(ip, dns: false, sinkWired: true, out refused, out local);
    }

    /// <summary>A destination a block row refused (plan internet-filter #161, table rows by plan one-routing-table #283): counted, then handed to the host's
    /// refusal sink, which synthesizes the active refusal (TCP RST / ICMP admin-prohibited) into the session TUN — the
    /// packet is NEVER sent to a peer. With no sink wired this is the counted silent drop the <c>Options</c> doc promises
    /// (tests). No per-packet log line — a retrying client would flood it; the minute heartbeat shows the counter.</summary>
    private void RefuseFiltered(ReadOnlySpan<byte> pkt)
    {
        _stats.RefusedFilterBlocked(); // visible in /api/stats and the minute `stats:` heartbeat
        _opt.RouteRefuse?.Invoke(pkt); // the sink owns synthesis + delivery and must not throw (Options doc)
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

    /// <summary>Snapshot of currently-known gateways for UI consumption.</summary>
    public IReadOnlyList<MeshPeer> GetAvailableGateways() =>
        _gateways.Values.Select(p => new MeshPeer(p.NodeIdHex, p.Hostname ?? "", p.OverlayIp?.ToString(), true, p.ClientVersion ?? "")).ToList();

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
        if (_opt.Direct && !ControlUp && ActiveTransport == DataTransport.Udp && peer.LanCandidates.Count > 0)
        {
            var m1Envelope = Wire.Encode(UdpType.HsInit, _kp.Id, Identity.FromDisplay(peer.NodeIdHex), m1);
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

        var envelope = Wire.Encode(type, _kp.Id, Identity.FromDisplay(dstNodeIdHex), body);
        if (type == UdpType.Data && peer is not null && body.Length > 0)
        {
            peer.LastDataTxUtc = DateTime.UtcNow; // feeds the stale-session detector (keepalive probes excluded — they don't expect a reply)
        }

        if (ActiveTransport == DataTransport.Tcp)
        {
            // Tcp transport (plan tcp-data-transport): the envelope rides the data-link sealed under its session's link-c2s
            // key; the server relays it as if it had arrived on UDP. A down link drops it (counted) — handshake retries and
            // keepalives heal that.
            if (_link is { } link && link.Plane.Tx.Seal(envelope) is var sealedFrame && link.TryEnqueue(sealedFrame))
            {
                _stats.LinkFrameSent(sealedFrame.Length);
            }
            else
            {
                _stats.DropDataLink();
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
        var directData = _opt.Direct && type == UdpType.Data && peer is not null && ActiveTransport == DataTransport.Udp;
        var pin = directData ? peer!.DirectEp : null;

        if (pin is null)
        {
            await _udp.SendAsync(datagram, _opt.ServerUdp, ct).ConfigureAwait(false);
            _stats.UdpFrameSent(datagram.Length); // post-seal length: the bytes that actually went out
        }

        if (directData)
        {
            if (pin is { } ep)
            {
                if (!await TrySendDirectAsync(envelope, ep, peer!, ct).ConfigureAwait(false) && SealDatagram(envelope) is { } rescue)
                {
                    await _udp.SendAsync(rescue, _opt.ServerUdp, ct).ConfigureAwait(false); // the pinned interface died mid-session: this packet rides the relay, the next re-dual-copies
                    _stats.UdpFrameSent(rescue.Length);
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
            await _udp.SendAsync(envelope, ep, ct).ConfigureAwait(false);
            _stats.DirectFrameSent(envelope.Length);
            return true;
        }
        catch (SocketException e)
        {
            if (peer.DirectEp is { } pin && pin.Equals(ep))
            {
                peer.DirectEp = null;
            }

            _diagThrottle.Log(Diag, "lan-direct", $"lan: direct send to {peer.NodeIdHex}@{ep} failed ({e.SocketErrorCode}) — relay path continues");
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
                await HandleDatagramAsync(r.Buffer, remote: r.RemoteEndPoint as IPEndPoint).ConfigureAwait(false);
            }
            catch (CryptographicFailure) { /* forged handshake/data -> drop */ }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; } // teardown in flight — end the loop cleanly
            catch (ObjectDisposedException) when (ct.IsCancellationRequested) { break; } // tun/udp disposed by a racing teardown
            catch (Exception e) { _diagThrottle.Log(Diag, "udp-receive-handler", $"udp: receive handler faulted ({e.GetType().Name}: {e.Message}) — frame dropped, loop continues"); }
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
            // …unless it is a LAN-direct peer frame: the bare envelope carrying its peer-session AEAD, from a non-server
            // source. Only what authenticates survives; everything else dies without a reply (plan lan-direct #178).
            if (_opt.Direct && link is null && remote is not null && !remote.Equals(_opt.ServerUdp))
            {
                await HandleDirectFrameAsync(buffer, remote).ConfigureAwait(false);
            }

            return;
        }

        if (link is not null)
        {
            _stats.LinkFrameReceived(buffer.Length);
        }
        else
        {
            _stats.UdpFrameReceived(buffer.Length);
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
        if (!Wire.TryParse(buffer, out var env) || !env.DstId.AsSpan().SequenceEqual(_kp.Id) || env.SrcId.AsSpan().SequenceEqual(_kp.Id))
        {
            return; // junk, not addressed to us, or our own packet reflected by a weird LAN
        }

        if (!_peers.TryGetValue(Identity.Display(env.SrcId), out var srcPeer))
        {
            return; // unknown source on the direct line: never handshake off it while control is up — silent
        }

        if (env.Type == UdpType.Data)
        {
            _stats.DirectFrameReceived(buffer.Length); // socket-level receive, counted before the AEAD decision (mirrors the relay line)
            await OnData(env.SrcId, env.Body.ToArray(), directFrom: from).ConfigureAwait(false);
            return;
        }

        // Outage handshake responder (plan lan-direct #178, spec step 4). While the control link is alive the server is
        // the sole handshake carrier and this stays silent (the task-03 contract). During the outage a bare HsInit/HsReply
        // is served ONLY when it arrives from an endpoint the directory already recorded for the member it claims to be
        // from (the announced list is the whole allow-list) and the token bucket has room — everything else: silence.
        if (_opt.Direct && (env.Type == UdpType.HsInit || env.Type == UdpType.HsReply) && !ControlUp
            && srcPeer.LanCandidates.Any(c => c.Address.Equals(from.Address)) && IsOnLink(from.Address))
        {
            _stats.DirectFrameReceived(buffer.Length);
            if (env.Type == UdpType.HsInit)
            {
                if (!_hsBudget.TryAllow(from.Address.ToString(), DateTime.UtcNow))
                {
                    _diagThrottle.Log(Diag, "lan-outage", $"lan: outage handshake budget spent for {from} — frame dropped");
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
            (done, msg2) = Handshake.Respond(m1, _kp.Private); // forged or stale m1 -> silent, exactly like the relay path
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
        lock (peer)
        {
            if (peer.Pending is not null)
            {
                var cmp = _kp.Public.AsSpan().SequenceCompareTo(peer.PubKey.AsSpan());
                if (cmp > 0)
                {
                    return; // simultaneous open: the higher static key keeps its initiator side and lets its own HsInit complete
                }

                peer.Pending = null;
            }

            peer.Send = new CipherState(done.SendKey!);
            peer.Recv = new CipherState(done.RecvKey!);
            peer.LastEncryptedRxUtc = DateTime.UtcNow;
        }

        await TrySendDirectAsync(Wire.Encode(UdpType.HsReply, _kp.Id, srcId, msg2), from, peer, CancellationToken.None).ConfigureAwait(false);
        _diagThrottle.Log(Diag, "lan-outage", $"lan: answered an outage handshake from {peer.NodeIdHex}@{from}");
    }

    private async Task OnHandshakeInit(byte[] srcId, byte[] m1)
    {
        if (srcId.AsSpan().SequenceEqual(_kp.Id))
        {
            return; // our own id (self-directed entry, relay loop) — never a session with ourselves
        }

        var (done, msg2) = Handshake.Respond(m1.ToArray(), _kp.Private); // forged m1 -> CryptographicFailure, dropped silently by the caller's receive loop (#212)

        if (!Identity.Fingerprint(done.PeerStaticPub).AsSpan().SequenceEqual(srcId))
        {
            throw new CryptographicFailure("handshake claims a static key whose fingerprint is not the source id"); // #212: m1 does not prove the static — accepting a mismatch would poison the victim's peer entry forever (the directory only backfills EMPTY keys)
        }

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
        }
        Diag?.Invoke($"udp: secure channel to {nodeIdHex} established");
        await FlushQueueAsync(peer).ConfigureAwait(false); // deliver IP packets buffered during the handshake
    }

    private async Task OnData(byte[] srcId, byte[] frame, IPEndPoint? directFrom = null)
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

        if (directFrom is not null)
        {
            peer.DirectEp = directFrom; // an AUTHENTICATED direct frame: the endpoint is proven reachable — pin it (the announced list never pins; plan lan-direct #178)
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

        // The answer to our exit RTT probe (plan #190): an RTT sample for the ring, never traffic — it is swallowed here,
        // before the anti-spoof verdict and the TUN write, so the host's stack never sees an echo it did not send.
        if (IcmpProbe.IsPeerEchoReply(ipPacket))
        {
            RecordExitRtt(nodeIdHex, peer.OverlayIp, ipPacket);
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

    /// <summary>One exit-probe round: resolve the effective exit peer (the same walk <see cref="ActiveGatewayNodeId"/>
    /// reports), re-target the ring when the node changed (samples of two exits never mix), then echo the probe through
    /// <see cref="SendIpPacketAsync"/> — queued while the peer's handshake is still in flight, exactly like any packet.
    /// Nothing measurable → nothing sent, ring cleared.</summary>
    private async Task ProbeExitPeerAsync(CancellationToken ct)
    {
        // An exit-role/forwarding node has no exit to measure (it IS one) and a non-tunnel session has no gateway target.
        if (OverlayIp is not { } ourIp || _opt.AdvertiseGateway || !_opt.FullTunnel || PickExitPeer() is not { } peer || peer.OverlayIp is not { } peerIp)
        {
            ClearExitRtt();
            return;
        }

        var target = peer.NodeIdHex;
        var retargeted = false;
        lock (_exitRttGate)
        {
            if (_exitRttNodeId != target)
            {
                _exitRttSamples.Clear();
                _exitRttLastAtUtc = null;
                _exitRttNodeId = target;
                retargeted = true;
            }
        }

        _exitProbeTarget = target;
        if (retargeted)
        {
            Volatile.Write(ref _exitProbeSentTicks, 0); // a stamp of the old path must not attribute to the new one
        }

        await SendIpPacketAsync(peer, IcmpProbe.BuildPeerEchoRequest(ourIp, peerIp), ct).ConfigureAwait(false);
        Volatile.Write(ref _exitProbeSentTicks, DateTime.UtcNow.Ticks); // the clock starts only on a delivered send — a failed one never begins it
    }

    /// <summary>The exit probe's metronome: unlike the control heartbeat, this ping must buy its own packet, so it asks
    /// once per interval and stays silent (and clears its ring) whenever there is nothing to measure. A failing round is
    /// counted nowhere and only ever diagnosed throttled — the measurement simply tries again next tick.</summary>
    private async Task ExitPingLoopAsync(CancellationToken ct)
    {
        while (true)
        {
            try { await Task.Delay(_exitPingInterval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            try
            {
                await ProbeExitPeerAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                _diagThrottle.Log(Diag, "exit-probe", $"exit-probe: round failed ({e.GetType().Name}: {e.Message}) — next tick carries on");
            }
        }
    }

    /// <summary>Periodic data-plane sweep: tear down sessions that stopped answering with authenticated frames (the peer
    /// restarted — its counters/keys reset, so our traffic now fails AEAD silently forever) and probe idle peers.
    /// Session-ready peers get an encrypted empty-Data keepalive; not-yet-sessioned ones are left to the handshake.</summary>
    private async Task KeepaliveSweepAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(_keepaliveInterval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }

            foreach (var peer in _peers.Values)
            {
                if (peer.SessionLooksStale(_staleSessionAfter))
                {
                    // Drop only the dead session: the relay follows the restarted peer's fresh ObservedUdp on its own.
                    // The direct pin goes with it — after a restart the peer may sit behind a different interface (plan lan-direct #178).
                    lock (peer) { peer.Send = null; peer.Recv = null; peer.Pending = null; }
                    peer.DirectEp = null;
                    _stats.NoteStaleSession();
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
                        var send = peer.Send; // only probe when the link is idle — recent traffic already keeps NAT bindings warm
                        var lastActivity = peer.LastEncryptedRxUtc > peer.LastDataTxUtc ? peer.LastEncryptedRxUtc : peer.LastDataTxUtc;
                        if (send is not null && DateTime.UtcNow - lastActivity >= _keepaliveInterval)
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

    /// <summary>Opens the control channel and registers; returns once the server's assignment + snapshot arrived.
    /// Throws on failure — callers decide whether that is fatal (first connect) or retryable (reconnect).</summary>
    private async Task<(TcpClient Client, Stream Stream)> ConnectAndRegisterAsync(CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew(); // one clock for the whole dial+register so failures show where time went
        Diag?.Invoke($"tcp: dialing {_opt.ServerControlTcp}…");
        var control = new TcpClient(AddressFamily.InterNetwork); // create the socket up front so we can mark it before connect
        var prevUdpPlane = _udpPlane; // #250: a failed attempt must leave the planes exactly as it found them — captured before anything can throw
        var prevLinkPlane = _linkPlane;
        try
        {
            if (_opt.FullTunnel && OperatingSystem.IsLinux())
            {
                TryMark(control.Client); // route our own control traffic out the real gateway, not into the TUN
            }

            _opt.ProtectSocket?.Invoke(control.Client);            // Android: protect BEFORE connecting — a connected socket already inside the tunnel can't be moved out
            await control.ConnectAsync(_opt.ServerControlTcp, ct).ConfigureAwait(false);
            Diag?.Invoke($"tcp: connected to {_opt.ServerControlTcp} in {sw.ElapsedMilliseconds} ms");
            control.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); // OS-level backstop; app pings are what actually survive aggressive NATs

            // Plan per-client-keys: a Noise IK handshake against the server's static key. The Register rides inside m1 (the
            // handshake proves our node key, so it carries no MAC) and the Registered comes back inside m2; every later control
            // frame is sealed under the session's tcp keys.
            var register = new Register { NodeIdHex = NodeIdHex, PubKeyHex = _kp.Public.ToHex(), Hostname = RegisteredName, Gateway = _opt.AdvertiseGateway, LanAddresses = OwnLanAddressesForRegistration(), Transport = _opt.Transport == DataTransport.Tcp ? "tcp" : null, ClientVersion = AppVersion.Current, Network = _opt.NetworkId! }; // plan lan-direct #178: RFC1918 interfaces × our UDP port, sanitized — absent when direct=off; plan tcp-badge #186: "tcp" declared for the tcp transport, absent for udp — the value this node connects with (Options.Transport), peers grey their LAN badge on it
            Diag?.Invoke("tcp: session handshake (m1 carries the register), waiting for m2…");

            // A silent server (one that never answers m1, or a middlebox eating the reply) must not hang us.
            using var responseTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            responseTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            ControlSession session;
            try
            {
                (session, var reply) = await ControlSession.ConnectAsync(control.GetStream(), _kp.Private, _serverPub, ControlFraming.Serialize(register), responseTimeout.Token).ConfigureAwait(false);
                _udpPlane = new DatagramPlane(session.LocalKeys.Udp); // every datagram from now on rides this session's keys (the server bound them before m2)
                _linkPlane = new DatagramPlane(session.LocalKeys.Link);
                if (ControlFraming.Deserialize(reply) is not Registered reg)
                {
                    Diag?.Invoke($"tcp: unexpected m2 payload after {sw.ElapsedMilliseconds} ms (expected Registered)");
                    throw new InvalidOperationException("expected Registered response from server");
                }

                ApplyRegistration(reg);
                Diag?.Invoke($"tcp: registered ok in {sw.ElapsedMilliseconds} ms — ip={reg.AssignedIp} peers={reg.Peers.Count}");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("coordination server accepted the TCP connection but never answered our register");
            }
            catch (EndOfStreamException e) // the server read m1 and closed without m2: its silent refusal (unknown / revoked key, replay, wrong server key) — the explicit-rejection class
            {
                Diag?.Invoke($"tcp: server closed the connection after m1 ({sw.ElapsedMilliseconds} ms) — handshake refused");
                throw new HandshakeRejectedException(e);
            }

            return (control, session); // the attempt's only success exit: ownership of the socket moves to the caller with the tuple
        }
        catch (Exception)
        {
            // #250: every throw that escaped the attempt above used to strand the TcpClient — the reconnect loop re-dials
            // every ≤30 s, so a persistent failure (revoked device, rotated server key) leaked one socket per round — and
            // left the planes swapped onto the keys of a registration the caller sees as FAILED (half-swapped while the
            // old session is gone). Ownership transfers only with the tuple, so undo the plane swap to the exact
            // pre-attempt state and close the socket before rethrowing.
            _udpPlane = prevUdpPlane;
            _linkPlane = prevLinkPlane;
            try { control.Dispose(); } catch { /* the failed socket may already be dead — closing is best effort */ }
            throw;
        }
    }

    /// <summary>Starts the next control read. The fault-observation continuation matters because a dead link is detected
    /// by timeout while this read is still in flight; when we abandon it, its eventual exception must not go unobserved.</summary>
    private Task<ControlMessage?> StartPendingRead(Stream stream, CancellationToken ct)
    {
        // #249's throttled skip notice for undecodable known-type frames names its sender: the control server we read from.
        Action<string>? skipDiag = Diag is null ? null : text => Diag?.Invoke($"{_opt.ServerControlTcp}: {text}");
        var t = ControlFraming.ReadAsync(stream, ct, skipDiag);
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

                // Session rekey (plan per-client-keys): a timer per live session; its failure (no rekey-ok in time) ends this read phase.
                using var rekeyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var rekeyFailed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var liveSession = liveStream as ControlSession;
                if (liveSession is not null)
                {
                    _ = Task.Run(() => RekeyLoopAsync(liveSession, rekeyFailed, rekeyCts.Token), CancellationToken.None);
                }

                // Exactly one read is ever in flight per stream: starting a second would corrupt the length-prefixed framing.
                var pendingRead = StartPendingRead(liveStream, ct);
                while (!ct.IsCancellationRequested)
                {
                    var woke = await Task.WhenAny(pendingRead, Task.Delay(_pingInterval), rekeyFailed.Task).ConfigureAwait(false);
                    if (woke == rekeyFailed.Task)
                    {
                        var why = rekeyFailed.Task.Result;
                        NoteLinkLost("rekey-timeout", why);
                        SafeDiag($"control: {why} — reconnecting with a full handshake");
                        break;
                    }

                    if (woke != pendingRead)
                    {
                        // Idle interval elapsed: heartbeat out, and check whether replies have stopped coming back.
                        bool pingFailed = false;
                        using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        pingCts.CancelAfter(PingWriteTimeout); // a stalled write must not starve the liveness check below — see PingWriteTimeout
                        try { await ControlWriteAsync(new ControlPing(), pingCts.Token).ConfigureAwait(false); Volatile.Write(ref _pingSentTicks, DateTime.UtcNow.Ticks); } // stamp only after the write succeeded — a failed heartbeat must not start the clock
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // shutting down, not a link problem
                        catch (Exception e) { pingFailed = true; SafeDiag($"control: ping write failed ({e.GetType().Name}: {e.Message})"); }

                        if (pingFailed) { NoteLinkLost("link-dead", "ping write failed — the socket is gone or stalled"); SafeDiag("control: ping write failed — link is dead, reconnecting"); break; } // dead link -> reconnect below
                        if (DateTime.UtcNow.Ticks - Volatile.Read(ref _lastControlActivityUtcTicks) >= DeadLinkTimeout.Ticks) { NoteLinkLost("no-reply", $"no control reply for {(int)DeadLinkTimeout.TotalSeconds}s (half-open link)"); SafeDiag($"control: no reply for {(int)DeadLinkTimeout.TotalSeconds}s — treating as half-open, reconnecting"); break; }
                        continue; // pendingRead stays in flight across the ping
                    }

                    ControlMessage? msg;
                    try { msg = await pendingRead.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // shutting down, not a link problem
                    catch (Exception e) { NoteLinkLost("read-error", $"{e.GetType().Name}: {e.Message}"); SafeDiag($"control: read error — {e.GetType().Name}: {e.Message}"); break; } // link dropped -> reconnect below
                    if (msg is null) { NoteLinkLost("server-closed", "server closed the control connection (clean EOF)"); SafeDiag("control: server closed the connection (clean EOF), reconnecting"); break; }

                    Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);
                    try // this task is fire-and-forget: an unhandled fault here would kill ALL of control-plane liveness silently — no more pings, so the server reaps us as "silent" and nothing ever reconnects. A bad frame or a throwing handler must cost one clean reconnect, never the loop itself.
                    {
                        switch (msg)
                        {
                            case PeerJoined j:
                                bool isNew = !_peers.ContainsKey(j.Peer.NodeIdHex);
                                UpsertPeer(j.Peer.NodeIdHex, Convert.FromHexString(j.Peer.PubKeyHex), j.Peer.OverlayIp, j.Peer.Hostname, j.Peer.Gateway, j.Peer.ClientVersion, lanAddresses: j.Peer.LanAddresses ?? [], transport: j.Peer.Transport); // plan lan-direct #178: the directory's LAN endpoint claims (empty = none); plan tcp-badge #186: the declared transport (null = udp)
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


                            case ControlUnknown uk:
                                if (!uk.Undecodable)
                                {
                                    Diag?.Invoke($"control: skipping unknown message type '{uk.Type}' (newer server?)"); // #249: a known type that failed to decode stays OFF this line — it is reported by the throttled skipDiag notice instead
                                }

                                break;

                            case RekeyOk rekeyOk when liveSession is not null:
                                await CompleteRekeyAsync(liveSession, rekeyOk, ct).ConfigureAwait(false);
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
                    catch (Exception e) { NoteLinkLost("bad-frame", $"{e.GetType().Name}: {e.Message}"); SafeDiag($"control: frame handling failed ({e.GetType().Name}: {e.Message}) — reconnecting for a clean directory snapshot"); break; }

                    pendingRead = StartPendingRead(liveStream, ct); // next frame only after consuming this one
                }

                rekeyCts.Cancel(); // this session is over: its rekey timer stops (a reconnect starts a fresh one)
                Interlocked.Exchange(ref _pendingRekey, null);
                if (ct.IsCancellationRequested)
                {
                    return;
                }
            }

            try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            if (_disposed)
            {
                return; // a disposed node never re-registers: its session would displace a live incarnation of the same identity (plan per-client-keys: the newest registration owns the node's datagram keys)
            }
            backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2)); // server may be briefly down or restarting

            var dead = Interlocked.Exchange(ref _control, null); // close the broken socket so the server observes our departure...
            try { dead?.Dispose(); } catch { /* already gone */ }
            _controlStream = null; // no live channel until the dial below lands — the read phase above must not touch it
            StopDataLink(); // the data-link belongs to the dead registration — re-opened with the next registration's token
            if (_opt.OnBeforeControlReconnect is { } repair)
            {
                // #177: give the host one route-repair step BEFORE the dial — on a desktop full tunnel a post-handover
                // stale escape turns the dial itself into the FM2 self-loop, and nothing else ever repairs it while the
                // session lives. Best effort by contract: a throw only narrates, the attempt dials anyway.
                try { await repair(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // shutting down mid-repair
                catch (Exception e) { SafeDiag($"tcp: control-path repair before reconnect failed ({e.GetType().Name}: {e.Message}) — dialling anyway"); }
            }

            SafeDiag($"tcp: reconnect attempt #{++_reconnects} to {_opt.ServerControlTcp}…");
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
                    SafeInvoke(() => LinkRestored?.Invoke(new ControlLinkRestored(now, now - lostAt)), "LinkRestored"); // #244: same contract as LinkLost — the loop is already past the reconnect, it must not die on the victory lap
                    _linkLostAtUtc = null;
                }
            }
            catch (OperationCanceledException) { return; } // shutting down mid-reconnect
            catch (Exception e) when (!ct.IsCancellationRequested) { SafeDiag($"tcp: reconnect attempt #{_reconnects} failed — {e.Message}; retrying with backoff"); /* unreachable server / dropped handshake */ }
        }
    }

    /// <summary>Rekey timer of one live control session (plan per-client-keys): every <see cref="Options.RekeyInterval"/> it
    /// sends a <see cref="RekeyInit"/> carrying a fresh IK m1 and waits for the read loop to complete it
    /// (<see cref="CompleteRekeyAsync"/>). No <see cref="RekeyOk"/> within <see cref="Options.RekeyTimeout"/> — or a failed
    /// write — completes <paramref name="failed"/> with the reason, and the supervisor tears the link down and reconnects
    /// with a full handshake. Ends when <paramref name="ct"/> (this session's lifetime) is cancelled.</summary>
    private async Task RekeyLoopAsync(ControlSession session, TaskCompletionSource<string> failed, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_rekeyInterval, ct).ConfigureAwait(false);
                var pending = new PendingRekey(session, ControlSession.BeginRekey(_kp.Private, _serverPub), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                Volatile.Write(ref _pendingRekey, pending); // before the write: the rekey-ok may race back before WriteAsync returns
                using (var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    writeCts.CancelAfter(PingWriteTimeout); // a stalled write must not hold the timer past its own deadline
                    await _sendGate.WaitAsync(writeCts.Token).ConfigureAwait(false);
                    try { await ControlFraming.WriteAsync(session, new RekeyInit { M1 = Convert.ToBase64String(pending.Initiator.Message1) }, writeCts.Token).ConfigureAwait(false); }
                    finally { _sendGate.Release(); }
                }

                try { await pending.Done.Task.WaitAsync(_rekeyTimeout, ct).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    Interlocked.CompareExchange(ref _pendingRekey, null, pending);
                    failed.TrySetResult($"no rekey-ok within {_rekeyTimeout.TotalSeconds:0.#}s");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* the session ended */ }
        catch (Exception e) { failed.TrySetResult($"rekey-init failed ({e.GetType().Name}: {e.Message})"); }
    }

    /// <summary>Completes the in-flight rekey on its <see cref="RekeyOk"/> (control read loop, between frames). The server
    /// switched its tcp send key right after that frame, so the receive key switches first; then the udp / link planes get
    /// the new keys (send switched now, the old receive keys open for <see cref="Options.RekeyGrace"/> more), then the tcp
    /// send key. The ping that follows is the first frame under the new tcp key — it tells the server we hold the new keys,
    /// which is when it switches its own udp / link send keys. Throws on an unsolicited or invalid m2 (the caller reconnects).</summary>
    private async Task CompleteRekeyAsync(ControlSession session, RekeyOk ok, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _pendingRekey, null) is not { } pending || !ReferenceEquals(pending.Session, session))
        {
            throw new InvalidDataException("rekey-ok without a rekey in flight");
        }

        var keys = pending.Initiator.Complete(Convert.FromBase64String(ok.M2)).ForInitiator();
        session.SwitchReceiveKey(keys.Tcp.Recv);
        _udpPlane?.Rekey(keys.Udp, _rekeyGrace);
        _linkPlane?.Rekey(keys.Link, _rekeyGrace);
        await session.SwitchSendKeyAsync(keys.Tcp.Send, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _rekeys);
        pending.Done.TrySetResult();
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeCts.CancelAfter(PingWriteTimeout);
        await ControlWriteAsync(new ControlPing(), writeCts.Token).ConfigureAwait(false);
        Diag?.Invoke("control: session rekeyed");
    }

    /// <summary>Periodically ask the server for our observed public endpoint, keeping its relay target and our NAT binding fresh. On the tcp
    /// transport no probe is sent (the node has no UDP presence) — the loop only keeps the stats heartbeat; it resumes
    /// probing if a later registration falls back to UDP.</summary>
    private async Task WhoAmILoopAsync(CancellationToken ct)
    {
        var envelope = Wire.Encode(UdpType.WhoAmI, _kp.Id, Array.Empty<byte>(), ReadOnlySpan<byte>.Empty);
        for (var tick = 0; !ct.IsCancellationRequested; tick++)
        {
            var tcp = ActiveTransport == DataTransport.Tcp;
            if (!tcp && SealDatagram(envelope) is { } probe) // sealed per probe: every datagram needs its own seq (a repeat is a replay), under the CURRENT session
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
            + $", reflected={_stats.ReflectedPackets}" // plan macos-app-groups: LocalEgress deliveries (always 0 unless wired)
            + $", refused-filter={t.RefusedFilterBlocked}" // plan internet-filter #161: refusals (always 0 unless the filter is armed)
            + (_opt.Direct ? $", direct tx={_stats.DirectFramesSent} rx={_stats.DirectFramesReceived}" : ""); // plan lan-direct #178: the LAN line (relay tx already counts a dual-copy's relay half; pinned peers move off the relay line entirely)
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

        /// <summary>The link plane of the session this link was opened for (plan per-client-keys): link-c2s seals what we
        /// send on it, link-s2c opens what the server relays to us over it.</summary>
        public DatagramPlane Plane { get; }

        public DataLinkConn(TcpClient client, Stream raw, DatagramPlane plane, Action onDropped)
        {
            _client = client;
            Raw = raw;
            Plane = plane;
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
        var plane = _linkPlane; // the same registration's session as the token: the server checks both against it
        CancellationTokenSource? old, next = null;
        lock (_linkGate)
        {
            old = _linkCts;
            _linkCts = null;
            if (!_disposed && ActiveTransport == DataTransport.Tcp && token is not null && plane is not null)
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
        _ = Task.Run(() => DataLinkSupervisorAsync(token!, plane!, next, firstAttempt), CancellationToken.None);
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
    /// (1→2→4…30 s) using the same token and link plane. A refusal ends the supervisor — the next registration starts a new one.</summary>
    private async Task DataLinkSupervisorAsync(string token, DatagramPlane plane, CancellationTokenSource cts, TaskCompletionSource firstAttempt)
    {
        var ct = cts.Token;
        var backoff = TimeSpan.FromSeconds(1);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                DataLinkConn? link = null;
                string? failure = null;
                try { link = await OpenDataLinkAsync(token, plane, ct).ConfigureAwait(false); }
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
    /// <see cref="DataLinkHello"/> sealed under the session's link-c2s key (<see cref="DataLinkFraming.SealOpening"/>) and
    /// waits for <see cref="DataLinkAccepted"/> sealed under link-s2c. Throws <see cref="DataLinkRefusedException"/> when the
    /// server closes instead (or answers anything that does not open under our link key).</summary>
    private async Task<DataLinkConn> OpenDataLinkAsync(string token, DatagramPlane plane, CancellationToken ct)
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
                await raw.WriteAsync(DataLinkFraming.SealOpening(plane.Tx, new DataLinkHello { NodeIdHex = NodeIdHex, Token = token }), timeout.Token).ConfigureAwait(false);
                if (await DataLinkFraming.ReadOpeningAsync(raw, timeout.Token).ConfigureAwait(false) is not { } reply
                    || DataLinkFraming.OpenOpening(plane.Rx, reply) is not DataLinkAccepted)
                {
                    throw new DataLinkRefusedException();
                }

                return new DataLinkConn(client, raw, plane, _stats.DropDataLink);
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

                try { await HandleDatagramAsync(frame, link).ConfigureAwait(false); }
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

    private Peer GetOrCreatePeer(byte[] srcId, byte[] pubKey) => _peers.GetOrAdd(Identity.Display(srcId), id => new Peer(pubKey) { NodeIdHex = id });

    /// <summary>Stamps SO_MARK on a socket so an ip rule can route idnet's own traffic around the TUN (full-tunnel
    /// loop avoidance). Needs CAP_NET_ADMIN — best-effort, ignored otherwise (see <see cref="SocketMarking"/>).</summary>
    private static bool TryMark(Socket s) => SocketMarking.TryMark(s, SocketMark);


    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        StopDataLink(); // closes the data-link socket — the server unbinds it
        _udp.Dispose();
        _control?.Dispose(); // closing the control socket makes the server observe our departure and broadcast PeerLeft
        await Task.CompletedTask;
    }
}
