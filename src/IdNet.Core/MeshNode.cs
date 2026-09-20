using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace IdNet.Core;

/// <summary>Monotonic traffic + locally-observed-loss counters since a MeshNode started (a fresh node per
/// session, so these ARE the session totals). Read with Interlocked — the hot paths add, the host app samples.
/// TUN boundary = IP traffic the user actually moved; UDP wire = bytes on the socket (encryption/relay/keepalive
/// overhead). Loss is only what the client can OBSERVE: end-to-end UDP loss has no ACK in the protocol, so it is
/// not measured here — the counters are the local drops by reason plus the decrypt failures.</summary>
public sealed record TrafficStats(
    long TunTxBytes, long TunRxBytes, long TunTxPackets, long TunRxPackets,
    long UdpTxBytes, long UdpRxBytes,
    long DropNoPeer, long DropNoExit, long DropUnroutable, long DropQueueOverflow, long RxAuthFailed, long StaleSessions);

/// <summary>The control link to the coordination server dropped. <see cref="Reason"/> is a stable code
/// (link-dead / no-reply / read-error / server-closed), <see cref="Detail"/> the human text. The supervisor
/// ALWAYS follows with a reconnect; <see cref="ControlLinkRestored"/> reports how long it took. Control thread — marshal.</summary>
public sealed record ControlLinkLost(DateTime At, string Reason, string Detail, TimeSpan LinkUptime, int ReconnectAttempt);

/// <summary>A <see cref="ControlLinkLost"/> reconnect succeeded (re-registration done) — <see cref="Downtime"/> is the gap.</summary>
public sealed record ControlLinkRestored(DateTime At, TimeSpan Downtime);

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
    public sealed record Options(IPEndPoint ServerControlTcp, IPEndPoint ServerUdp, bool ForceRelay = false,
        bool AdvertiseGateway = false, bool FullTunnel = false, Func<Socket, bool>? ProtectSocket = null, bool Stealth = false,
        Action<string>? Diag = null, IReadOnlyList<IPAddress>? DnsServers = null, string? NetworkId = null, string? Name = null, TimeSpan? KeepaliveInterval = null,
        RoutingPolicy? Routing = null); // DnsServers: resolvers that must be reached THROUGH the tunnel (via the gateway) even in split mode; NetworkId: which hosted network to join — REQUIRED (a node without a record + network is the removed legacy client); Name: device name to register (from the config/invite — becomes the DNS label in the network), falling back to the OS hostname; KeepaliveInterval: idle-peer probe cadence (also scales stale-session detection to 3x); Routing: initial exit-routing policy (tests / offline) — the server's Registered/RoutingUpdated takes over once connected

    private readonly KeyPair _kp;
    private readonly byte[] _psk;
    private readonly ITun _tun;
    private readonly Options _opt;
    private readonly UdpClient _udp = new(AddressFamily.InterNetwork); // bound to an ephemeral port in the ctor
    private TcpClient? _control;   // control-plane TCP connection (owned here so Dispose closes it -> server sees us leave)
    private Stream? _controlStream;                        // current control stream, swapped by the supervisor on reconnect
    private long _lastControlActivityUtcTicks = DateTime.UtcNow.Ticks; // refreshed by every received frame incl. Pong

    // The supervisor's pings and a host-initiated UpdateRequest are both writers on _controlStream; interleaved
    // length-prefixed frames would corrupt the stream, so every write takes this gate (the server side mirrors it
    // with Member.SendGate).
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    // One in-flight update download at a time: the supervisor's frame loop feeds it, the host awaits it.
    // Swapped with Interlocked (the memory barrier is what matters); plain reference reads are atomic.
    private DownloadState? _activeDownload;

    // Diagnostics: optional sink + cheap counters so the host app can see what the data plane is actually doing.
    // EVENT-BASED ONLY (handshakes, reconnects, throttled routing decisions, the minute stats heartbeat) — never
    // per-packet lines: on a busy mesh they flood the log and load the system. Traffic volume stays visible via
    // the stats heartbeat's tx/rx counters.
    private Action<string>? Diag => _opt.Diag;
    private long _udpTx, _udpRx;                       // tun-facing UDP frames sent/received (since start)
    private long _udpTxBytes, _udpRxBytes;             // wire datagram bytes incl. envelope/stealth padding (overhead visible)
    private long _tunTxBytes, _tunRxBytes;             // IP packets at the TUN boundary — the user-visible traffic
    private long _tunTxPackets, _tunRxPackets;
    private long _dropNoPeer, _dropNoExit;             // packets with nowhere to go (stale overlay IP / no exit node)
    private long _dropUnroutable, _dropQueueOverflow;  // split-mode foreign destination / OutQueue full (drop-oldest)
    private long _rxAuthFailed, _staleSessions;        // received but failed AEAD/replay / session torn down as stale
    private int _reconnects;                           // supervisor reconnect count for log lines
    private DateTime _linkUpAtUtc = DateTime.UtcNow;   // last (re)registration — the clock for link-uptime on drop
    private DateTime? _linkLostAtUtc;                  // pending downtime for the next LinkRestored

    public TrafficStats GetTrafficStats() => new(
        Interlocked.Read(ref _tunTxBytes), Interlocked.Read(ref _tunRxBytes),
        Interlocked.Read(ref _tunTxPackets), Interlocked.Read(ref _tunRxPackets),
        Interlocked.Read(ref _udpTxBytes), Interlocked.Read(ref _udpRxBytes),
        Interlocked.Read(ref _dropNoPeer), Interlocked.Read(ref _dropNoExit),
        Interlocked.Read(ref _dropUnroutable), Interlocked.Read(ref _dropQueueOverflow),
        Interlocked.Read(ref _rxAuthFailed), Interlocked.Read(ref _staleSessions));

    /// <summary>Raised from the control thread when the control link drops — the host surfaces it as a drop stat.</summary>
    public event Action<ControlLinkLost>? LinkLost;

    /// <summary>Raised from the control thread when the post-drop reconnect re-registered successfully.</summary>
    public event Action<ControlLinkRestored>? LinkRestored;

    private void NoteLinkLost(string reason, string detail)
    {
        var now = DateTime.UtcNow;
        _linkLostAtUtc = now;
        LinkLost?.Invoke(new ControlLinkLost(now, reason, detail, now - _linkUpAtUtc, _reconnects + 1));
    }

    /// <summary>Heartbeat cadence: ping this often to refresh NAT state; if nothing arrives (not even a Pong) for
    /// DeadLinkTimeout the control channel is treated as half-open and reconnected.</summary>
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DeadLinkTimeout = TimeSpan.FromSeconds(60); // ~3 missed pings + margin

    /// <summary>A handshake with no reply for this long is abandoned and re-initiated on the next packet — a lost
    /// HsInit/HsReply datagram must not wedge the peer in Pending forever (its OutQueue would grow drop-oldest).</summary>
    private static readonly TimeSpan HandshakeRetryAfter = TimeSpan.FromSeconds(8);

    /// <summary>IP packets buffered per peer while its handshake is in flight; oldest are dropped when full.</summary>
    private const int MaxQueuedPackets = 256;

    // Data-plane keepalive cadence (overridable via Options for tests/battery tuning). A session with no authenticated
    // reply for 3x this interval while we keep sending is declared stale and torn down, forcing a fresh handshake.
    private readonly TimeSpan _keepaliveInterval = TimeSpan.FromSeconds(20);
    private readonly TimeSpan _staleSessionAfter = TimeSpan.FromSeconds(60);

    /// <summary>Zero-length payload marker: an encrypted Data frame with no IP packet inside is a session-level
    /// keepalive probe — the receiver answers in kind instead of writing to its TUN. Proves BOTH path and keys.</summary>
    private static readonly byte[] KeepaliveProbe = [];

    public string NodeIdHex { get; }
    public IPAddress? OverlayIp { get; private set; }   // assigned by the server on registration
    public string OverlaySubnet { get; private set; } = "100.64.0.0/16"; // the joined network's overlay CIDR (the default network's range until the server says otherwise)

    /// <summary>The coordination server's build stamp, learned from its Registered reply (null until registered).
    /// Lets clients log/report version parity with the server — a support requirement across phone/CLI builds.</summary>
    public string? ServerVersion { get; private set; }

    /// <summary>A newer client build for this platform is on the server (learned from the Registered reply;
    /// re-offered on every (re)registration until the client catches up). Null = up to date or the server has
    /// no update service / this client didn't report a platform.</summary>
    public UpdateOffer? PendingUpdate { get; private set; }

    /// <summary>Raised on the control thread when a Registered reply carries an offer newer than this build.
    /// The host app decides the UX (button, notification); the download is <see cref="DownloadUpdateAsync"/>.</summary>
    public event Action<UpdateOffer>? UpdateAvailable;

    /// <summary>Raised when a peer's presence changes as seen through the directory: first sight = joined(true);
    /// PeerLeft from the server = left(false). Endpoint-only refreshes do NOT fire this. Carries the device hostname for display.</summary>
    public event Action<MeshPresence>? PeerPresenceChanged;

    private readonly ConcurrentDictionary<string, Peer> _peers = new();          // nodeIdHex -> peer
    private readonly ConcurrentDictionary<IPAddress, string> _ipToNode = new();  // overlay IP -> nodeIdHex
    private volatile string? _gatewayNodeId;   // first advertised exit node (legacy default-route anchor; the policy's default exit may name another one)
    private readonly ConcurrentDictionary<string, Peer> _gateways = new();       // nodeIdHex -> peer for every peer currently advertising exit
    private readonly DomainRouter _dnsRouter;   // observed DNS -> IP/domain map for exit routing (full tunnel)
    private volatile RoutingPolicy? _routing;   // the network's exit-routing policy (server-delivered; null = legacy single exit)
    private readonly ConcurrentDictionary<string, DateTime> _routingLogGate = new(); // per-message rate limit: routing decisions happen per packet

    private readonly ConcurrentDictionary<string, ExitTraffic> _exitTraffic = new();

    // DNS tunnel forwarding: pending queries keyed by (srcPort, dstIp) so the TUN reader can match replies back to
    // the awaiting DnsServer. Each entry is a one-shot TCS that the receive loop completes when a matching UDP
    // reply arrives from the gateway's TUN side. Expired entries are swept by the keepalive sweep.
    private readonly ConcurrentDictionary<DnsQueryKey, TaskCompletionSource<byte[]>> _pendingDnsQueries = new();
    private sealed record DnsQueryKey(IPAddress DstIp, int SrcPort);

    public sealed record ExitTraffic(long TxBytes, long RxBytes);

    public IReadOnlyDictionary<string, ExitTraffic> GetExitTraffic() => new Dictionary<string, ExitTraffic>(_exitTraffic);

    /// <summary>The routing policy in effect for this node (server-delivered; null = legacy first-advertised-exit routing).</summary>
    public RoutingPolicy? Routing => _routing;

    /// <summary>Snapshot of the advertised exit nodes for client UIs: display name, overlay IP, whether it is the
    /// current routing default, and whether its session is live right now.</summary>
    public IReadOnlyList<MeshExit> GetExits()
    {
        var def = DefaultGatewayPeer();
        return _gateways.Values
            .Select(p => new MeshExit(p.Hostname.Length > 0 ? p.Hostname : p.NodeIdHex[..Math.Min(8, p.NodeIdHex.Length)],
                p.OverlayIp?.ToString(), ReferenceEquals(def, p), p.SessionReady, ExitUsable(p)))
            .OrderByDescending(e => e.IsDefault)
            .ThenByDescending(e => e.Usable)
            .ThenBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
    }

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
            throw new ArgumentException("Options.NetworkId is required: import a per-client config from the server's web ui (legacy default-network joins without a record are no longer supported)");
        _kp = kp; _psk = psk; _tun = tun; _opt = opt;
        _routing = opt.Routing;
        _dnsRouter = new DomainRouter(diag: m => _opt.Diag?.Invoke(m));
        if (opt.KeepaliveInterval is { } ka) { _keepaliveInterval = ka; _staleSessionAfter = TimeSpan.FromTicks(ka.Ticks * 3); } // tests shrink both together; production keeps the calm default
        NodeIdHex = Identity.Display(kp.Id);
        _udpBox = new StealthBox(StealthBox.DeriveKey(psk, "idnet-stealth-udp-v1")); // parse always; sealing is gated by Options.Stealth
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0)); // reserve a local UDP port so receives work and WhoAmI reports it
        if (_opt.FullTunnel && OperatingSystem.IsLinux()) TryMark(_udp.Client); // SO_MARK loop-avoidance (needs CAP_NET_ADMIN; ignored otherwise)
        _opt.ProtectSocket?.Invoke(_udp.Client);            // Android: VpnService.protect keeps our traffic out of the TUN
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

        // Endpoints are read on the TUN/UDP hot paths while the control loop adds to them: copy-on-write behind a
        // volatile reference, so readers always see an immutable snapshot and concurrent writers never tear the list.
        private volatile IReadOnlyList<IPEndPoint> _endpoints = [];
        public IReadOnlyList<IPEndPoint> Endpoints => _endpoints;
        public void AddEndpoint(IPEndPoint ep)
        {
            lock (this)
            {
                var current = _endpoints;
                if (Contains(current, ep)) return;
                var next = new List<IPEndPoint>(current.Count + 1);
                foreach (var e in current) next.Add(e);
                next.Add(ep);
                _endpoints = next;
            }
        }
        private static bool Contains(IReadOnlyList<IPEndPoint> list, IPEndPoint ep)
        {
            for (int i = 0; i < list.Count; i++) if (list[i].Equals(ep)) return true;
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
        public DateTime LastEncryptedRxUtc = DateTime.UtcNow;  // last frame that AUTHENTICATED from this peer — the staleness clock
        public DateTime LastDataTxUtc;                // last Data frame we sent it ("we're talking, they answer nothing" detector)

        /// <summary>True when a session exists but authenticated replies stopped while we keep sending: the peer most
        /// likely restarted (its replay window/keys reset), so every frame we send fails its AEAD silently forever.</summary>
        public bool SessionLooksStale(TimeSpan staleAfter) =>
            Send is not null && Recv is not null
            && LastDataTxUtc > LastEncryptedRxUtc
            && DateTime.UtcNow - LastEncryptedRxUtc >= staleAfter;

        public bool SessionReady => Send is not null && Recv is not null;
    }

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

        // Drive the data plane in the background so StartAsync returns once we're registered.
        // A single bad packet (e.g. a queued ICMP-refused SocketException from a dead endpoint) must not
        // kill the reader loop — the control plane staying up would hide a silent data-plane death.
        _ = Task.Run(() => _tun.RunAsync(async (pkt, len, c) =>
        {
            try { await OnTunPacketAsync(pkt, len, c).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Diag?.Invoke($"tun: packet handler failed: {e.Message} — data plane continues"); }
        }, ct), CancellationToken.None);
    }

    private void ApplyRegistration(Registered reg)
    {
        OverlayIp = IPAddress.Parse(reg.AssignedIp);
        if (!string.IsNullOrEmpty(reg.Subnet)) OverlaySubnet = reg.Subnet; // a pre-multi-network server build omits it: stay on the default network's /16
        ServerVersion = reg.ServerVersion; // may be null when talking to an older server build
        // A policy delivered by the server wins (old servers omit the field; an unset policy arrives as null —
        // the local Options seed, if any, then stands until a live RoutingUpdated says otherwise).
        if (reg.Routing is not null) SetRouting(reg.Routing);
        foreach (var p in reg.Peers) UpsertPeer(p.NodeIdHex, Convert.FromHexString(p.PubKeyHex), p.OverlayIp, p.Hostname, p.Endpoints, p.Gateway, p.ClientVersion);

        // The server already compared versions before offering, but re-check locally: a stale offer (e.g. from a
        // server holding an older build than us) must never light up an "update" button that downgrades us.
        if (reg.LatestUpdate is { } offer && AppVersion.Compare(offer.Version, AppVersion.Current) > 0)
        {
            PendingUpdate = offer;
            Diag?.Invoke($"update: server offers v{offer.Version} (this build is v{AppVersion.Current}) — {offer.Size} B, sha256 {offer.Sha256[..Math.Min(12, offer.Sha256.Length)]}…");
            UpdateAvailable?.Invoke(offer);
        }
    }

    private void UpsertPeer(string nodeIdHex, byte[] pub, string? overlayIpStr, string? hostname, IReadOnlyList<string> endpoints, bool gateway = false, string? clientVersion = null)
    {
        var peer = _peers.GetOrAdd(nodeIdHex, id => new Peer(pub) { NodeIdHex = id });
        // A placeholder created by a racing TUN-path lookup (empty pubkey — handshake impossible) must adopt the real
        // static key once known; otherwise that peer could never be handshaked and every packet to it would blackhole.
        if (pub.Length == Crypto.KeyLen && peer.PubKey.Length != Crypto.KeyLen)
            lock (peer) if (peer.PubKey.Length != Crypto.KeyLen) peer.PubKey = pub;
        if (!string.IsNullOrEmpty(hostname)) peer.Hostname = hostname; // device name is authoritative once known
        if (gateway)
        {
            var wasGateway = peer.IsGateway;
            peer.IsGateway = true;
            _gatewayNodeId ??= nodeIdHex; // remember an exit node for full-tunnel default routing
            _gateways[nodeIdHex] = peer;
            if (!wasGateway && WantsExitRouting()) ProactiveGatewayHandshake(peer); // exit routing must know this node's reachability WITHOUT waiting for the first packet — open the session now
        }
        else if (peer.IsGateway)
        {
            // The server's directory is authoritative: a (re)registration without the flag stops the exit service.
            peer.IsGateway = false;
            _gateways.TryRemove(nodeIdHex, out _);
        }
        if (!string.IsNullOrEmpty(clientVersion)) peer.ClientVersion = clientVersion;
        if (overlayIpStr is not null && IPAddress.TryParse(overlayIpStr, out var ip))
        {
            peer.OverlayIp = ip;
            _ipToNode[ip] = nodeIdHex;
        }
        foreach (var e in endpoints) peer.AddEndpoint(ParseEp(e)); // dedup + snapshot swap inside AddEndpoint
    }

    /// <summary>Snapshot of currently-known peers for display: device name + overlay IP (+ gateway flag).</summary>
    public IReadOnlyList<MeshPeer> GetPeers() => _peers.Values.Select(p => new MeshPeer(p.NodeIdHex, p.Hostname ?? "", p.OverlayIp?.ToString(), p.IsGateway, p.ClientVersion ?? "")).ToList();

    /// <summary>True once at least one peer has advertised itself as an internet exit node (full-tunnel target).</summary>
    public bool HasGateway => !_gateways.IsEmpty;

    // ---- TUN -> encrypted UDP --------------------------------------------------------

    private async ValueTask OnTunPacketAsync(byte[] pkt, int len, CancellationToken ct)
    {
        Interlocked.Add(ref _tunTxBytes, len);
        Interlocked.Increment(ref _tunTxPackets);
        var span = pkt.AsSpan(0, len);
        var ip = ExtractDestination(span);
        if (ip is null) return;

        // A mesh member's overlay IP -> that peer. Otherwise, in full-tunnel mode (or for a configured resolver),
        // route it through an exit node — the policy's rule for the destination's domain when one is set.
        Peer? peer;
        if (_ipToNode.TryGetValue(ip, out var nodeIdHex))
            peer = _peers.GetOrAdd(nodeIdHex, id => new Peer(Array.Empty<byte>()) { NodeIdHex = id });
        else if (_opt.FullTunnel || _opt.DnsServers?.Contains(ip) == true)
        {
            var pol = _routing;
            if (_opt.FullTunnel && (pol is null || !pol.RelayViaPrimary))
                _dnsRouter.Observe(span);
            peer = PickExitPeer(ip);
            if (peer is null)
            {
                var b = ip.GetAddressBytes();
                if (b[0] == 100 && (b[1] & 0xC0) == 64)
                {
                    Interlocked.Increment(ref _dropNoPeer);
                    Diag?.Invoke($"tun: drop {ip} — no such peer in directory (stale overlay IP or member left)");
                }
                else
                {
                    Interlocked.Increment(ref _dropNoExit);
                    LogRoutingThrottled($"tun: drop {ip} — no exit nodes in the mesh (internet stays down until one joins)");
                }
                return;
            }
        }
        else
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 100 && (b[1] & 0xC0) == 64)
            {
                Interlocked.Increment(ref _dropNoPeer);
                Diag?.Invoke($"tun: drop {ip} — no such peer in directory (stale overlay IP or member left)");
            }
            else Interlocked.Increment(ref _dropUnroutable); // split mode, foreign destination — not tunneled by design
            return; // 100.64.0.0/16
        }

        await SendIpPacketAsync(peer, span.ToArray(), ct).ConfigureAwait(false);
    }

    private void AccountExitTx(Peer peer, int bytes)
    {
        if (!peer.IsGateway) return;
        var t = _exitTraffic.GetOrAdd(peer.NodeIdHex, _ => new ExitTraffic(0, 0));
        _exitTraffic[peer.NodeIdHex] = t with { TxBytes = t.TxBytes + bytes };
    }

    private void AccountExitRx(Peer peer, int bytes)
    {
        if (!peer.IsGateway) return;
        var t = _exitTraffic.GetOrAdd(peer.NodeIdHex, _ => new ExitTraffic(0, 0));
        _exitTraffic[peer.NodeIdHex] = t with { RxBytes = t.RxBytes + bytes };
    }

    /// <summary>Pick the exit peer for an internet-bound destination. Decision chain (the user-facing contract):
    /// a routing-policy rule for the destination's LEARNED domain names an exit node -> that exit; a down or absent
    /// named exit -> the policy's DEFAULT exit (first advertised one when the policy names none); a down default ->
    /// any usable exit; nothing usable -> the primary candidate anyway (its session may still be establishing —
    /// packets queue until the handshake lands, the legacy behavior). Null only when the mesh has no exit at all.</summary>
    private Peer? PickExitPeer(IPAddress ip)
    {
        var pol = _routing;

        if (pol is { RelayViaPrimary: true })
        {
            var primary = DefaultGatewayPeer();
            if (primary is not null) return primary;
            if (FirstUsableGateway() is { } fallbackRelay) return fallbackRelay;
            LogRoutingThrottled("routing: relay-via-primary active but no exit nodes in the mesh");
            return null;
        }

        Peer? wanted = null;
        string? why = null;
        if (pol is not null && _dnsRouter.ExitFor(ip, pol) is { Length: > 0 } exitName)
        {
            wanted = GatewayByName(exitName);
            if (wanted is null) why = $"exit '{exitName}' is not in the directory";
            else if (!ExitUsable(wanted)) why = $"exit '{ExitLabel(wanted)}' unavailable (no live session)";
        }

        if (wanted is null || !ExitUsable(wanted))
        {
            var fallback = DefaultGatewayPeer();
            if (fallback is not null && !ReferenceEquals(fallback, wanted))
            {
                wanted = fallback;
                why = why is null ? why : $"{why} — failing over to default exit '{ExitLabel(fallback)}'";
            }
        }
        if ((wanted is null || !ExitUsable(wanted)) && FirstUsableGateway() is { } any && !ReferenceEquals(any, wanted))
        {
            why = $"{(why is null ? (wanted is null ? "no exit has a live session yet" : $"exit '{ExitLabel(wanted)}' unavailable") : why)} — using exit '{ExitLabel(any)}'";
            wanted = any;
        }
        if (why is not null) LogRoutingThrottled($"routing: {why}");
        return wanted;
    }

    private static string ExitLabel(Peer p) => p.Hostname.Length > 0 ? p.Hostname : p.NodeIdHex[..Math.Min(8, p.NodeIdHex.Length)];

    /// <summary>An exit is usable when a session is live AND not stale (authenticated replies flowing). A
    /// not-yet-handshaked exit is NOT usable — failover must not wait for the first blackholed packet; the
    /// proactive gateway handshake makes healthy exits usable within one sweep of appearing.</summary>
    private bool ExitUsable(Peer p) => p.SessionReady && !p.SessionLooksStale(_staleSessionAfter);

    /// <summary>The exit for traffic no rule claims: the policy's NAMED default when that node is in the mesh,
    /// else the first advertised exit (the legacy single-exit anchor).</summary>
    private Peer? DefaultGatewayPeer()
    {
        var pol = _routing;
        if (pol is { DefaultExit: not null and not "" })
        {
            var named = GatewayByName(pol.DefaultExit!);
            if (named is not null) return named;
            LogRoutingThrottled($"routing: default exit '{pol.DefaultExit}' is not in the directory — using the first advertised exit");
        }
        return _gatewayNodeId is not null && _peers.TryGetValue(_gatewayNodeId, out var anchor) && anchor.IsGateway ? anchor : null;
    }

    /// <summary>An advertised exit by its directory name (case-insensitive, normalization-tolerant — the policy is
    /// written against the UI's labels, the peer holds whatever raw hostname it registered with).</summary>
    private Peer? GatewayByName(string name)
    {
        var want = RoutingPolicy.NormalizeExitName(name);
        if (want.Length == 0) return null;
        foreach (var p in _gateways.Values)
            if (string.Equals(RoutingPolicy.NormalizeExitName(p.Hostname), want, StringComparison.Ordinal)) return p;
        return null;
    }

    private Peer? FirstUsableGateway()
    {
        foreach (var p in _gateways.Values)
            if (ExitUsable(p)) return p;
        return null;
    }

    /// <summary>Does this node need egress through gateways at all (full tunnel, a routing policy, or resolvers
    /// over the tunnel)? Gates the proactive gateway handshakes so plain mesh-only clients stay quiet.</summary>
    private bool WantsExitRouting() => _opt.FullTunnel || _routing is not null || (_opt.DnsServers?.Count ?? 0) > 0;

    /// <summary>Open a session toward an exit node as soon as it is advertised, so routing/failover decisions rest
    /// on real reachability instead of the first data packet's handshake. Fire-and-forget; the keepalive sweep
    /// retries until the session is ready.</summary>
    private void ProactiveGatewayHandshake(Peer peer)
    {
        if (peer.NodeIdHex == NodeIdHex) return; // a self-directed directory entry must never turn us into our own exit
        _ = Task.Run(async () =>
        {
            try { await StartHandshakeAsync(peer, CancellationToken.None).ConfigureAwait(false); }
            catch { /* transient — the sweep retries on the next pass */ }
        });
    }

    /// <summary>Applies a (possibly new) exit-routing policy — from the server's Registered reply or a live
    /// RoutingUpdated broadcast. Null clears back to legacy first-advertised-exit routing.</summary>
    public void SetRouting(RoutingPolicy? policy)
    {
        _routing = policy;
        if (policy is null) Diag?.Invoke("routing: policy cleared — single default-exit routing (first advertised)");
        else
        {
            var rules = policy.Rules is { Count: > 0 }
                ? string.Join("; ", policy.Rules.Select(r => $"{r.Kind} '{r.Match}' -> {r.Exit}"))
                : "(no rules)";
            Diag?.Invoke($"routing: policy active — default exit '{policy.DefaultExit ?? "(first advertised)"}'; rules: {rules}" +
                (policy.RelayViaPrimary ? " [relay-via-primary]" : ""));

            if (policy.RelayViaPrimary && _opt.AdvertiseGateway)
            {
                foreach (var gw in _gateways.Values)
                    if (!gw.SessionReady && gw.PubKey.Length == Crypto.KeyLen) ProactiveGatewayHandshake(gw);
            }
        }
    }

    /// <summary>Rate-limited per-message diagnostics: exit routing decides PER PACKET, so a failing exit must log
    /// its failover once in a while, not on every byte.</summary>
    private void LogRoutingThrottled(string msg)
    {
        var now = DateTime.UtcNow;
        if (!_routingLogGate.TryGetValue(msg, out var prev) || now - prev >= TimeSpan.FromSeconds(30))
        {
            _routingLogGate[msg] = now;
            Diag?.Invoke(msg);
        }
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
                    Interlocked.Increment(ref _dropQueueOverflow); // the oldest queued packet is what actually dies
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
        if (peer.PubKey.Length != Crypto.KeyLen) return; // identity still unknown to the directory — nothing to authenticate against

        Handshake.PendingInitiator pending; byte[] m1; bool retrying;
        lock (peer)
        {
            if (peer.SessionReady) return;
            if (peer.Pending is not null && DateTime.UtcNow - peer.LastHandshakeAttemptUtc < HandshakeRetryAfter) return; // in flight, still fresh

            // Either no attempt yet or the previous one went unanswered (lost datagram / dead path): replace it and retry.
            (pending, m1) = Handshake.Initiate(_kp.Private, peer.PubKey);
            retrying = peer.Pending is not null;
            peer.Pending = pending;
            peer.LastHandshakeAttemptUtc = DateTime.UtcNow;
        }
        if (retrying) Diag?.Invoke($"udp: handshake to {peer.NodeIdHex} went unanswered — re-initiating");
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
        var datagram = Wire.Encode(type, _kp.Id, Identity.FromDisplay(dstNodeIdHex), body);
        // Seal unless the peer has shown it sends plain: unknown peer (first frame) -> seal, that is what a stealth
        // member asked for, and every PSK-holding peer can open it (stealth-off members dual-parse too); once a peer
        // has shown plain, mirror it so its wire stays as the operator configured it.
        if (_opt.Stealth && (peer?.LastRxSealed ?? true)) datagram = _udpBox.Seal(datagram, 32); // cap padding so envelope+body stays under the MTU

        if (type == UdpType.Data && peer is not null) peer.LastDataTxUtc = DateTime.UtcNow; // feeds the stale-session detector

        if (!_opt.ForceRelay && peer?.DirectEp is not null)
        {
            await _udp.SendAsync(datagram, peer.DirectEp, ct).ConfigureAwait(false);
        }
        else if (!_opt.ForceRelay && peer is not null && !peer.LastRxViaRelay && FirstRoutableEndpoint(peer) is { } ep)
        {
            await _udp.SendAsync(datagram, ep, ct).ConfigureAwait(false); // try first known candidate directly
        }
        else
        {
            await _udp.SendAsync(datagram, _opt.ServerUdp, ct).ConfigureAwait(false); // relay through the server
        }
        Interlocked.Increment(ref _udpTx);
        Interlocked.Add(ref _udpTxBytes, datagram.Length); // post-seal length: the bytes that actually went out
    }

    /// <summary>Candidate endpoint for a direct send: the MOST RECENTLY learned non-loopback address. Endpoints are only
    /// appended, so after a peer restarts its fresh address (last) wins over stale entries that would blackhole frames.</summary>
    private static IPEndPoint? FirstRoutableEndpoint(Peer? peer)
    {
        var eps = peer?.Endpoints; // volatile snapshot: safe to walk without locking
        if (eps is null) return null;
        for (int i = eps.Count - 1; i >= 0; i--) if (!IPAddress.IsLoopback(eps[i].Address)) return eps[i];
        return null;
    }

    // ---- UDP receive -> TUN ------------------------------------------------------------

    private async Task UdpReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }

            if (!Wire.TryParseAny(r.Buffer, _udpBox, out var env)) continue; // not our protocol / foreign traffic
            Interlocked.Increment(ref _udpRx);
            Interlocked.Add(ref _udpRxBytes, r.Buffer.Length);
            // Reply-path hint: remember how this peer reached us (relay vs direct) so our next frame to it follows
            // the same path until a direct one is confirmed — see SendFrameAsync.
            if (env.SrcId.Length == 16 && _peers.TryGetValue(Identity.Display(env.SrcId), out var known))
            {
                known.LastRxViaRelay = r.RemoteEndPoint.Equals(_opt.ServerUdp);
                known.LastRxSealed = env.Sealed;
            }

            try // a single malformed or forged packet must never kill the receive loop
            {
                switch (env.Type)
                {
                    case UdpType.HsInit: await OnHandshakeInit(env.SrcId, env.Body.ToArray(), r.RemoteEndPoint, env.Sealed).ConfigureAwait(false); break;
                    case UdpType.HsReply: await OnHandshakeReply(env.SrcId, env.Body.ToArray()).ConfigureAwait(false); break;
                    case UdpType.Data: await OnData(env.SrcId, env.Body.ToArray(), r.RemoteEndPoint).ConfigureAwait(false); break;
                    case UdpType.Relay: await OnRelay(env.SrcId, env.Body.ToArray(), r.RemoteEndPoint).ConfigureAwait(false); break;
                    case UdpType.Ping: await OnPing(env.SrcId, r.RemoteEndPoint).ConfigureAwait(false); break;
                    case UdpType.Pong: OnPong(env.SrcId, r.RemoteEndPoint); break;
                }
            }
            catch (CryptographicFailure) { /* forged handshake/data -> drop */ }
        }
    }

    private async Task OnHandshakeInit(byte[] srcId, byte[] m1, IPEndPoint from, bool sealedRx)
    {
        if (srcId.AsSpan().SequenceEqual(_kp.Id)) return; // our own id (self-directed entry, relay loop) — never a session with ourselves
        var (done, msg2) = Handshake.Respond(m1.ToArray(), _kp.Private); // throws if forged -> ignore silently upstream? guard:
        var peer = GetOrCreatePeer(srcId, done.PeerStaticPub);

        lock (peer)
        {
            if (peer.Pending is not null)
            {
                var cmp = _kp.Public.AsSpan().SequenceCompareTo(peer.PubKey.AsSpan());
                if (cmp > 0) return;
                peer.Pending = null;
            }
            peer.Send = new CipherState(done.SendKey!);
            peer.Recv = new CipherState(done.RecvKey!);
            peer.LastEncryptedRxUtc = DateTime.UtcNow; // a fresh handshake is proof of life — restarts the staleness clock
            peer.LastRxSealed = sealedRx; // mirror the initiator's mode in our HsReply (a stealth-off initiator can't open a sealed one)
            if (!from.Equals(_opt.ServerUdp)) peer.DirectEp = from; // came directly -> that endpoint works
        }

        await SendFrameAsync(UdpType.HsReply, Identity.Display(srcId), msg2, peer, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task OnHandshakeReply(byte[] srcId, byte[] m2)
    {
        var nodeIdHex = Identity.Display(srcId);
        if (!_peers.TryGetValue(nodeIdHex, out var peer) || peer.Pending is null) return;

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

    private async Task OnData(byte[] srcId, byte[] frame, IPEndPoint from)
    {
        var nodeIdHex = Identity.Display(srcId);
        if (!_peers.TryGetValue(nodeIdHex, out var peer)) return;

        byte[]? ipPacket;
        lock (peer) ipPacket = peer.Recv?.Open(frame); // null on auth failure / replay -> drop
        if (ipPacket is null)
        {
            Interlocked.Increment(ref _rxAuthFailed);
            Diag?.Invoke($"udp: data from {nodeIdHex} failed auth/replay (recv={(peer.Recv is null ? "null" : "set")}) — dropped");
            return;
        }

        peer.LastEncryptedRxUtc = DateTime.UtcNow; // the frame authenticated: this peer's session keys are live
        if (!from.Equals(_opt.ServerUdp)) { var wasRelayOnly = peer.DirectEp is null; peer.DirectEp ??= from; if (wasRelayOnly) Diag?.Invoke($"udp: direct path to {nodeIdHex} via {from} (hole punched — no more relay)"); }

        if (ipPacket.Length == 0)
        {
            // A keepalive probe from the peer's sweep: it already refreshed the liveness clock above, and our own
            // sweep probes this peer on its own cadence. Deliberately NOT answered with a probe — an echo is itself
            // a probe, so two answering nodes would bounce empty frames at line rate forever.
            return;
        }

        AccountExitRx(peer, ipPacket.Length);

        if (_opt.AdvertiseGateway && TryCompleteDnsReply(ipPacket.AsSpan())) return;

        if (_opt.AdvertiseGateway && _routing is { RelayViaPrimary: true })
        {
            _dnsRouter.Observe(ipPacket.AsSpan());
            var dest = ExtractDestination(ipPacket.AsSpan());
            if (dest is not null)
            {
                var exitName = _dnsRouter.ExitFor(dest, _routing);
                if (!string.IsNullOrEmpty(exitName))
                {
                    var target = GatewayByName(exitName);
                    if (target is not null && !ReferenceEquals(target, peer) && !string.Equals(target.NodeIdHex, NodeIdHex, StringComparison.Ordinal) && ExitUsable(target))
                    {
                        await RelayToSecondaryAsync(target, peer, ipPacket, CancellationToken.None).ConfigureAwait(false);
                        return; // relayed onward — never reaches our TUN, so not counted below
                    }
                }
            }
            if (!ReferenceEquals(peer, DefaultGatewayPeer()))
            {
                Interlocked.Add(ref _tunRxBytes, ipPacket.Length);
                Interlocked.Increment(ref _tunRxPackets);
                _tun.Write(ipPacket);
                return;
            }
        }

        Interlocked.Add(ref _tunRxBytes, ipPacket.Length);
        Interlocked.Increment(ref _tunRxPackets);
        _tun.Write(ipPacket);
    }

    private async Task RelayToSecondaryAsync(Peer secondary, Peer originClient, byte[] ipPacket, CancellationToken ct)
    {
        if (!secondary.SessionReady) return;
        var frame = secondary.Send!.Seal(ipPacket);
        await SendFrameAsync(UdpType.Relay, secondary.NodeIdHex, frame, secondary, ct).ConfigureAwait(false);
        Diag?.Invoke($"relay: forwarded {ipPacket.Length}B to exit '{RoutingPolicy.NormalizeExitName(secondary.Hostname)}'");
    }

    private async Task OnRelay(byte[] srcId, byte[] frame, IPEndPoint from)
    {
        if (!_opt.AdvertiseGateway) return;
        var nodeIdHex = Identity.Display(srcId);
        if (!_peers.TryGetValue(nodeIdHex, out var peer)) return;

        byte[]? ipPacket;
        lock (peer) ipPacket = peer.Recv?.Open(frame);
        if (ipPacket is null || ipPacket.Length == 0)
        {
            Diag?.Invoke($"relay: decrypt failed from {nodeIdHex[..Math.Min(8, nodeIdHex.Length)]} (recv={(peer.Recv is null ? "null" : "set")}, frameLen={frame.Length})");
            return;
        }

        peer.LastEncryptedRxUtc = DateTime.UtcNow;
        if (!from.Equals(_opt.ServerUdp)) peer.DirectEp ??= from;

        Diag?.Invoke($"relay: received {ipPacket.Length}B from {nodeIdHex[..Math.Min(8, nodeIdHex.Length)]} -> TUN");
        Interlocked.Add(ref _tunRxBytes, ipPacket.Length);
        Interlocked.Increment(ref _tunRxPackets);
        if (TryCompleteDnsReply(ipPacket.AsSpan())) return;
        _tun.Write(ipPacket);
        AccountExitRx(peer, ipPacket.Length);
        await Task.CompletedTask;
    }

    /// <summary>Plaintext liveness probe from a known member: answer with Pong so it can confirm this path (and keep NAT
    /// bindings warm) without any IP traffic. Unknown senders are ignored — an unauthenticated stranger must not be able
    /// to use us as a ping-pong reflector.</summary>
    private async Task OnPing(byte[] srcId, IPEndPoint from)
    {
        var nodeIdHex = Identity.Display(srcId);
        if (!_peers.TryGetValue(nodeIdHex, out var peer)) return; // not in our directory -> drop (no reflection for non-members)

        await SendFrameAsync(UdpType.Pong, nodeIdHex, [], peer, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>A Pong that arrived directly proves a working UDP path to the sender even without IP traffic flowing;
    /// it says nothing about session keys (plaintext), so it deliberately does NOT touch the staleness clock.</summary>
    private void OnPong(byte[] srcId, IPEndPoint from)
    {
        if (!_peers.TryGetValue(Identity.Display(srcId), out var peer)) return;
        if (!from.Equals(_opt.ServerUdp)) peer.DirectEp ??= from; // direct Pong -> hole punched / path confirmed
    }

    /// <summary>Periodic data-plane sweep: tear down sessions that stopped answering with authenticated frames (the peer
    /// restarted — its counters/keys reset, so our traffic now fails AEAD silently forever) and probe idle peers.
    /// Session-ready peers get an encrypted empty-Data keepalive; not-yet-sessioned ones a plaintext Ping.</summary>
    private async Task KeepaliveSweepAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(_keepaliveInterval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }

            _dnsRouter.ExpireSweep(); // DNS-derived IP/domain entries age out on their TTL

            foreach (var peer in _peers.Values)
            {
                if (peer.SessionLooksStale(_staleSessionAfter))
                {
                    // Drop only the dead session and its confirmed-direct shortcut — the directory's endpoint list stays:
                    // a restarted peer usually re-appears there with a fresh address, and relay covers us meanwhile.
                    lock (peer) { peer.Send = null; peer.Recv = null; peer.Pending = null; }
                    peer.DirectEp = null;
                    Interlocked.Increment(ref _staleSessions); // keepalives went unanswered — a coarse link-quality signal
                    Diag?.Invoke($"udp: session to {peer.NodeIdHex} went stale (no authenticated reply for {(int)_staleSessionAfter.TotalSeconds}s) — torn down, re-handshaking on next packet");
                    continue; // let the directory repopulate endpoints before probing
                }

                if (!peer.SessionReady && peer.PubKey.Length != Crypto.KeyLen) continue; // placeholder without an identity: nothing we can do yet

                // Exit nodes get a session proactively (retrying each sweep until ready): routing and failover
                // must decide on real reachability, and the first data packet must not pay the handshake delay.
                if (peer.IsGateway && peer.NodeIdHex != NodeIdHex && WantsExitRouting() && !peer.SessionReady)
                {
                    try { await StartHandshakeAsync(peer, ct).ConfigureAwait(false); }
                    catch (Exception e) when (e is not OperationCanceledException) { /* transient — next sweep retries */ }
                    if (ct.IsCancellationRequested) return;
                }

                try
                {
                    if (peer.SessionReady)
                    {
                        var send = peer.Send; // only probe when the link is idle — recent traffic already keeps NAT bindings warm
                        var lastActivity = peer.LastEncryptedRxUtc > peer.LastDataTxUtc ? peer.LastEncryptedRxUtc : peer.LastDataTxUtc;
                        if (send is not null && DateTime.UtcNow - lastActivity >= _keepaliveInterval)
                            await SendFrameAsync(UdpType.Data, peer.NodeIdHex, send.Seal(KeepaliveProbe), peer, ct).ConfigureAwait(false);
                    }
                    else if (peer.Pending is not null && DateTime.UtcNow - peer.LastHandshakeAttemptUtc < HandshakeRetryAfter * 2)
                    {
                        // A handshake is in flight: keep the path warm so its packets hole-punch alongside it.
                        await SendFrameAsync(UdpType.Ping, peer.NodeIdHex, [], peer, ct).ConfigureAwait(false);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException) { /* transient socket error; next sweep retries */ }

                if (ct.IsCancellationRequested) return;
            }
        }
    }

    private async Task FlushQueueAsync(Peer peer)
    {
        while (true)
        {
            byte[]? pkt = null;
            lock (peer.OutQueue) if (peer.OutQueue.Count > 0 && peer.SessionReady) pkt = peer.OutQueue.Dequeue(); else break;
            var frame = peer.Send!.Seal(pkt!);
            await SendFrameAsync(UdpType.Data, peer.NodeIdHex, frame, peer, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // ---- control plane (heartbeat, directory updates, auto-reconnect) -----------------

    /// <summary>Opens the control channel and registers; returns once the server's assignment + snapshot arrived.
    /// Throws on failure — callers decide whether that is fatal (first connect) or retryable (reconnect).</summary>
    private async Task<(TcpClient Client, Stream Stream)> ConnectAndRegisterAsync(CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew(); // one clock for the whole dial+register so failures show where time went
        Diag?.Invoke($"tcp: dialing {_opt.ServerControlTcp}…");
        var control = new TcpClient(AddressFamily.InterNetwork); // create the socket up front so we can mark it before connect
        if (_opt.FullTunnel && OperatingSystem.IsLinux()) TryMark(control.Client); // route our own control traffic out the real gateway, not into the TUN
        _opt.ProtectSocket?.Invoke(control.Client);            // Android: protect BEFORE connecting — a connected socket already inside the tunnel can't be moved out
        await control.ConnectAsync(_opt.ServerControlTcp, ct).ConfigureAwait(false);
        Diag?.Invoke($"tcp: connected to {_opt.ServerControlTcp} in {sw.ElapsedMilliseconds} ms");
        control.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); // OS-level backstop; app pings are what actually survive aggressive NATs

        var stream = (Stream)new ControlCryptoStream(control.GetStream(), _psk, _opt.Stealth, diag: Diag); // seals every control frame when stealth is on; plain passthrough otherwise
        // The network-bound MAC mixes the target network id into the proof — the only form the server accepts.
        var mac = Membership.ComputeMacForNetwork(_psk, _opt.NetworkId!, NodeIdHex, _kp.Public.ToHex()).ToHex();
        // Platform + version let the server offer a newer build for this exact client in the Registered reply.
        await ControlFraming.WriteAsync(stream, new Register { NodeIdHex = NodeIdHex, PubKeyHex = _kp.Public.ToHex(), Hostname = string.IsNullOrWhiteSpace(_opt.Name) ? Dns.GetHostName() : _opt.Name!.Trim(), Gateway = _opt.AdvertiseGateway, ClientVersion = AppVersion.Current, Platform = PlatformName(), Network = _opt.NetworkId, AuthMac = mac }, ct).ConfigureAwait(false);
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
                    if (await Task.WhenAny(pendingRead, Task.Delay(PingInterval)).ConfigureAwait(false) != pendingRead)
                    {
                        // Idle interval elapsed: heartbeat out, and check whether replies have stopped coming back.
                        bool pingFailed = false;
                        try { await ControlWriteAsync(new ControlPing(), CancellationToken.None).ConfigureAwait(false); }
                        catch (Exception e) when (e is IOException or ObjectDisposedException) { pingFailed = true; }

                        if (pingFailed) { NoteLinkLost("link-dead", "ping write failed — the socket is gone"); Diag?.Invoke("control: ping write failed — link is dead, reconnecting"); break; } // dead link -> reconnect below
                        if (DateTime.UtcNow.Ticks - Volatile.Read(ref _lastControlActivityUtcTicks) >= DeadLinkTimeout.Ticks) { NoteLinkLost("no-reply", $"no control reply for {(int)DeadLinkTimeout.TotalSeconds}s (half-open link)"); Diag?.Invoke($"control: no reply for {(int)DeadLinkTimeout.TotalSeconds}s — treating as half-open, reconnecting"); break; }
                        continue; // pendingRead stays in flight across the ping
                    }

                    ControlMessage? msg;
                    try { msg = await pendingRead.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // shutting down, not a link problem
                    catch (Exception e) { NoteLinkLost("read-error", $"{e.GetType().Name}: {e.Message}"); Diag?.Invoke($"control: read error — {e.GetType().Name}: {e.Message}"); break; } // link dropped -> reconnect below
                    if (msg is null) { NoteLinkLost("server-closed", "server closed the control connection (clean EOF)"); Diag?.Invoke("control: server closed the connection (clean EOF), reconnecting"); break; }

                    Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);
                    switch (msg)
                    {
                        case PeerJoined j:
                            bool isNew = !_peers.ContainsKey(j.Peer.NodeIdHex);
                            UpsertPeer(j.Peer.NodeIdHex, Convert.FromHexString(j.Peer.PubKeyHex), j.Peer.OverlayIp, j.Peer.Hostname, j.Peer.Endpoints, j.Peer.Gateway, j.Peer.ClientVersion);
                            if (isNew) PeerPresenceChanged?.Invoke(new MeshPresence(j.Peer.NodeIdHex, j.Peer.Hostname ?? "", j.Peer.OverlayIp, true, j.Peer.ClientVersion ?? "")); // first sight = join; later ones are endpoint refreshes
                            break;

                        case PeerLeft left when _peers.TryRemove(left.NodeIdHex, out var gone):
                            if (gone.OverlayIp is not null) _ipToNode.TryRemove(gone.OverlayIp, out _);
                            _gateways.TryRemove(left.NodeIdHex, out _); // it no longer exits — routing fails over from the next packet
                            PeerPresenceChanged?.Invoke(new MeshPresence(left.NodeIdHex, gone.Hostname ?? "", gone.OverlayIp?.ToString(), false));
                            break;

                        case RoutingUpdated ru:
                            SetRouting(ru.Routing); // live policy change (null = cleared) — no re-registration needed
                            break;

                        case ControlUnknown uk:
                            Diag?.Invoke($"control: skipping unknown message type '{uk.Type}' (newer server?)");
                            break;

                        case PunchHint h when _peers.TryGetValue(h.FromNodeIdHex, out var peer):
                            foreach (var e in h.Endpoints) peer.AddEndpoint(ParseEp(e));
                            await StartHandshakeAsync(peer, ct).ConfigureAwait(false); // opportunistically open a direct path
                            break;

                        case UpdateData d when _activeDownload is { } dl:
                            dl.OnChunk(Convert.FromBase64String(d.Data));
                            break;

                        case UpdateEnd e when _activeDownload is { } dl2:
                            dl2.OnEnd(e.Size, e.Sha256);
                            break;

                        case UpdateError u when _activeDownload is { } dl3:
                            dl3.OnError(u.Reason);
                            break;

                        case ControlPong: break; // liveness clock already refreshed above
                    }

                    pendingRead = StartPendingRead(liveStream, ct); // next frame only after consuming this one
                }

                if (ct.IsCancellationRequested) return;

                // A dead link kills any in-flight update download: fail it (partial file deleted, the host's await
                // throws) so nobody waits on a TCS whose frames will never arrive. The re-register below re-offers
                // the same update, so the user can simply retry.
                var deadDl = Interlocked.Exchange(ref _activeDownload, null);
                deadDl?.OnLinkLost();
            }

            try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2)); // server may be briefly down or restarting

            var dead = Interlocked.Exchange(ref _control, null); // close the broken socket so the server observes our departure...
            try { dead?.Dispose(); } catch { /* already gone */ }
            _controlStream = null; // no live channel until the dial below lands — the read phase above must not touch it
            Diag?.Invoke($"tcp: reconnect attempt #{++_reconnects} to {_opt.ServerControlTcp}…");
            try
            {
                var (client, stream) = await ConnectAndRegisterAsync(ct).ConfigureAwait(false); // ...only after the new session is live
                _control = client;
                Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);
                _controlStream = stream;
                backoff = TimeSpan.FromSeconds(1);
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

    /// <summary>Periodically ask the server for our observed public endpoint so peers can reach us directly.</summary>
    private async Task WhoAmILoopAsync(CancellationToken ct)
    {
        var probe = Wire.Encode(UdpType.WhoAmI, _kp.Id, Array.Empty<byte>(), ReadOnlySpan<byte>.Empty);
        if (_opt.Stealth) probe = _udpBox.Seal(probe, 32);
        for (var tick = 0; !ct.IsCancellationRequested; tick++)
        {
            try { await _udp.SendAsync(probe, _opt.ServerUdp, ct).ConfigureAwait(false); } catch { /* transient */ }
            if (_opt.Diag is not null && tick % 6 == 5) // ~every minute: a heartbeat of the data plane so "connected but silent" is visible in logs
                Diag?.Invoke($"stats: udp tx={Interlocked.Read(ref _udpTx)} rx={Interlocked.Read(ref _udpRx)}, peers={_peers.Count}, control={(Volatile.Read(ref _control) is not null ? "up" : "down")}");
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    // ---- update download (in-band, over the control channel) ----------------------------

    /// <summary>The platform label this client reports in Register, for the server's update offers — the same
    /// vocabulary the server's UpdateStore validates. Computed here so every client build (phone, desktop, CLI)
    /// reports it without per-app code.</summary>
    public static string PlatformName() =>
        OperatingSystem.IsAndroid() ? "android" :
        OperatingSystem.IsMacOS() ? "darwin" :
        OperatingSystem.IsLinux() ? "linux" :
        OperatingSystem.IsWindows() ? "windows" : "unknown";

    /// <summary>Downloads the offered artifact over the control channel (UpdateRequest, then UpdateData chunks,
    /// then UpdateEnd), streaming to <paramref name="destPath"/> and verifying the offer's SHA-256 over the whole
    /// file. Exactly one download at a time. A server with no update service answers nothing — the call fails with
    /// TimeoutException after ~10 s instead of hanging. A dead control link aborts the download (the supervisor
    /// re-registers and re-offers on its own). Throws on hash/size mismatch, deleting the partial file.
    /// <paramref name="progress"/> gets an integer 0..100 as chunks land (control thread — marshal it).</summary>
    public async Task<string> DownloadUpdateAsync(UpdateOffer offer, string destPath, Action<int>? progress = null, CancellationToken ct = default)
    {
        if (_controlStream is null) throw new InvalidOperationException("not registered — no control channel");
        if (_activeDownload is not null) throw new InvalidOperationException("an update download is already in progress");

        var dl = new DownloadState(offer, destPath, progress);
        Interlocked.Exchange(ref _activeDownload, dl);
        try
        {
            await ControlWriteAsync(new UpdateRequest { UpdateId = offer.UpdateId }, CancellationToken.None).ConfigureAwait(false);
            await dl.WaitForEndAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return destPath;
        }
        finally
        {
            // On any exit path make sure the state is torn down and the partial file gone: the supervisor loop
            // only feeds a download while this reference is set (the CAS clears it only if it is still ours —
            // a supervisor-side link-loss abort may have swapped it already).
            Interlocked.CompareExchange(ref _activeDownload, null, dl);
            dl.EnsureTornDown();
        }
    }

    /// <summary>One in-flight update download. Fed ONLY by the control supervisor's frame loop (sequential reads —
    /// no concurrency inside), set up by <see cref="DownloadUpdateAsync"/> on the host thread before the request
    /// goes out, so a lock around the mutations is all the synchronization needed. A verified file is marked
    /// torn-down BEFORE completion so the host's cleanup never deletes the good artifact.</summary>
    private sealed class DownloadState
    {
        private readonly object _gate = new();
        private readonly UpdateOffer _offer;
        private readonly string _dest;
        private readonly Action<int>? _progress;
        private readonly FileStream _file;
        private readonly SHA256 _hash = SHA256.Create();
        private TaskCompletionSource<bool> _end = null!;
        private CancellationTokenRegistration _ctReg;
        private bool _started, _tornDown;

        public DownloadState(UpdateOffer offer, string destPath, Action<int>? progress)
        {
            _offer = offer; _dest = destPath; _progress = progress;
            _file = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
            _end = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>The host's awaitable: completes when UpdateEnd verifies, faults on UpdateError / first-chunk
        /// timeout / link loss, cancels on the caller's token. Call it exactly once, right after the request goes out.</summary>
        public Task WaitForEndAsync(TimeSpan firstChunkTimeout, CancellationToken ct)
        {
            // A server that never answers the request (old build without the update frames) must not hang us.
            _ = Task.Delay(firstChunkTimeout, ct).ContinueWith(static (t, st) =>
            {
                var self = (DownloadState)st!;
                if (t.IsCanceled) return;
                lock (self._gate)
                    if (!self._started && !self._tornDown)
                        self.FailLocked(new TimeoutException("server did not start the update (old server version?)"));
            }, this, TaskContinuationOptions.ExecuteSynchronously);
            // Teardown of the whole node cancels the download too (the link is going away anyway).
            _ctReg = ct.Register(static st => ((DownloadState)st!).EnsureTornDown(), this);
            return _end.Task;
        }

        internal void OnChunk(byte[] data)
        {
            lock (_gate)
            {
                if (_tornDown) return;
                _started = true;
                _file.Write(data, 0, data.Length);
                _hash.TransformBlock(data, 0, data.Length, null!, 0);
                long received = _file.Position;
                _progress?.Invoke(_offer.Size > 0 ? (int)(received * 100 / _offer.Size) : 100);
            }
        }

        internal void OnEnd(long size, string sha256)
        {
            lock (_gate)
            {
                if (_tornDown) return;
                long received = _file.Position;
                _file.Flush();
                _file.Dispose();
                _hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                var actual = Convert.ToHexString(_hash.Hash!).ToLowerInvariant();
                if (received != size || !string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(actual, _offer.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    FailLocked(new InvalidDataException($"update failed integrity check (received {received} B, sha256 {actual[..Math.Min(12, actual.Length)]}…) — file deleted"));
                    return;
                }
                _tornDown = true; // file is final and verified; cleanup must NOT delete it
                _ctReg.Dispose();
                _end.TrySetResult(true);
            }
        }

        internal void OnError(string reason)
        {
            lock (_gate)
            {
                if (_tornDown) return;
                FailLocked(new IOException("server refused the update: " + reason));
            }
        }

        internal void OnLinkLost()
        {
            lock (_gate)
            {
                if (_tornDown) return;
                FailLocked(new IOException("control link lost during update download"));
            }
        }

        /// <summary>Idempotent cleanup (host's finally, or the caller's token): close the file, delete whatever
        /// partial landed, cancel the waiters. A verified file is already _tornDown and survives.</summary>
        internal void EnsureTornDown()
        {
            lock (_gate)
            {
                if (_tornDown) return;
                _tornDown = true;
                _ctReg.Dispose();
                try { _file.Dispose(); } catch { /* already gone */ }
                try { if (File.Exists(_dest)) File.Delete(_dest); } catch { /* best effort */ }
                _end.TrySetCanceled();
            }
        }

        private void FailLocked(Exception ex)
        {
            if (_tornDown) return;
            _tornDown = true;
            _ctReg.Dispose();
            try { _file.Dispose(); } catch { /* already gone */ }
            try { File.Delete(_dest); } catch { /* best effort */ }
            _end.TrySetException(ex);
        }
    }

    // ---- helpers ---------------------------------------------------------------------

    /// <summary>Serializes our control-channel writes (pings, update requests) — see <see cref="_sendGate"/>.</summary>
    private async Task ControlWriteAsync(ControlMessage msg, CancellationToken ct)
    {
        var stream = _controlStream;
        if (stream is null) throw new InvalidOperationException("no control channel");
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try { await ControlFraming.WriteAsync(stream, msg, ct).ConfigureAwait(false); }
        finally { _sendGate.Release(); }
    }

    /// <summary>Reachable UDP endpoints learned for a peer (empty until the server broadcasts them). Test hook.</summary>
    public IReadOnlyList<IPEndPoint> GetEndpointsFor(string nodeIdHex) => _peers.TryGetValue(nodeIdHex, out var p) ? p.Endpoints : [];
    private Peer GetOrCreatePeer(byte[] srcId, byte[] pubKey) => _peers.GetOrAdd(Identity.Display(srcId), id => new Peer(pubKey) { NodeIdHex = id });

    /// <summary>Destination IPv4 from a raw IP packet. The dst address sits at fixed offset 16 of the base header
    /// (options follow it), but IHL must still be sane — below 5 is a malformed packet we must not route.</summary>
    private static IPAddress? ExtractDestination(ReadOnlySpan<byte> pkt)
    {
        if (pkt.Length < 20 || (pkt[0] >> 4) != 4) return null; // IPv4 only in this MVP
        if ((pkt[0] & 0x0F) < 5) return null;                    // IHL below the minimum header size -> garbage, drop
        return new IPAddress(pkt.Slice(16, 4));
    }

    /// <summary>Stamps SO_MARK on a socket so an ip rule can route idnet's own traffic around the TUN (full-tunnel
    /// loop avoidance). Needs CAP_NET_ADMIN — best-effort, ignored otherwise (see <see cref="SocketMarking"/>).</summary>
    private static void TryMark(Socket s) => SocketMarking.TryMark(s, SocketMark);

    private static IPEndPoint ParseEp(string s) { var p = s.Split(':'); return new IPEndPoint(IPAddress.Parse(p[0]), int.Parse(p[1])); }

    /// <summary>Forward a raw DNS query through the mesh's exit gateway: build a UDP/IP packet, inject it into the
    /// TUN (the gateway's NAT + forwarding sends it out), then wait for the matching reply to arrive back on the
    /// TUN reader. The caller owns timeout policy — this method returns null when no reply arrives within
    /// <paramref name="timeout"/> or when no usable gateway exists.</summary>
    public async Task<byte[]?> ForwardDnsViaTunnelAsync(byte[] dnsQuery, IPAddress upstreamIp, TimeSpan timeout)
    {
        if (!_opt.AdvertiseGateway) return null;

        var gwPeer = DefaultGatewayPeer();
        if (gwPeer is null || !ExitUsable(gwPeer)) return null;
        if (OverlayIp is null) return null;

        var srcPort = Random.Shared.Next(1024, 65535);
        var key = new DnsQueryKey(upstreamIp, srcPort);
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDnsQueries[key] = tcs;

        try
        {
            var pkt = BuildUdpOverIpv4(OverlayIp, upstreamIp, srcPort, 53, dnsQuery);
            _tun.Write(pkt);
            Diag?.Invoke($"dns-tunnel: sent {dnsQuery.Length}B query to {upstreamIp}:53 via gateway");

            using var cts = new CancellationTokenSource(timeout);
            try { return await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { Diag?.Invoke($"dns-tunnel: query to {upstreamIp} timed out after {(int)timeout.TotalSeconds}s"); return null; }
        }
        finally
        {
            _pendingDnsQueries.TryRemove(key, out _);
        }
    }

    /// <summary>Check whether an IP packet arriving on the TUN is a DNS reply matching a pending tunnel-forwarded
    /// query. If so, complete the awaiting TCS and return true (the packet should NOT be written to the OS stack).</summary>
    private bool TryCompleteDnsReply(ReadOnlySpan<byte> ipPacket)
    {
        if (ipPacket.Length < 28) return false;
        if ((ipPacket[0] >> 4) != 4) return false;
        var ihl = (ipPacket[0] & 0x0F) * 4;
        if (ihl < 20 || ipPacket.Length < ihl + 8) return false;
        if (ipPacket[9] != 17) return false; // UDP only

        var srcIp = new IPAddress(ipPacket.Slice(12, 4));
        var udpOff = ihl;
        var srcPort = (ipPacket[udpOff] << 8) | ipPacket[udpOff + 1];
        var dstPort = (ipPacket[udpOff + 2] << 8) | ipPacket[udpOff + 3];
        var udpLen = (ipPacket[udpOff + 4] << 8) | ipPacket[udpOff + 5];

        if (dstPort < 1024 || udpLen < 12) return false;
        var payloadOff = udpOff + 8;
        if (payloadOff > ipPacket.Length) return false;
        var payload = ipPacket.Slice(payloadOff, Math.Min(udpLen - 8, ipPacket.Length - payloadOff));

        var key = new DnsQueryKey(srcIp, dstPort);
        if (_pendingDnsQueries.TryRemove(key, out var tcs))
        {
            Diag?.Invoke($"dns-tunnel: reply from {srcIp}:{srcPort} ({payload.Length}B)");
            tcs.TrySetResult(payload.ToArray());
            return true;
        }
        return false;
    }

    /// <summary>Build a minimal IPv4/UDP packet carrying the given payload. No options, DF set, TTL 64.</summary>
    private static byte[] BuildUdpOverIpv4(IPAddress src, IPAddress dst, int srcPort, int dstPort, byte[] payload)
    {
        const int IpHdrLen = 20, UdpHdrLen = 8;
        var totalLen = IpHdrLen + UdpHdrLen + payload.Length;
        var pkt = new byte[totalLen];

        pkt[0] = 0x45; // version=4, IHL=5
        pkt[1] = 0x00; // DSCP/ECN
        pkt[2] = (byte)(totalLen >> 8); pkt[3] = (byte)(totalLen & 0xFF); // total length
        pkt[4] = 0x00; pkt[5] = 0x01; // identification
        pkt[6] = 0x40; pkt[7] = 0x00; // flags=DF, fragment offset=0
        pkt[8] = 64;   // TTL
        pkt[9] = 17;   // protocol=UDP
        // header checksum at [10..11] — computed below
        src.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));

        // IP header checksum
        uint sum = 0;
        for (int i = 0; i < IpHdrLen; i += 2) sum += (uint)((pkt[i] << 8) | pkt[i + 1]);
        while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        var cksum = (ushort)~sum;
        pkt[10] = (byte)(cksum >> 8); pkt[11] = (byte)(cksum & 0xFF);

        // UDP header
        pkt[IpHdrLen] = (byte)(srcPort >> 8); pkt[IpHdrLen + 1] = (byte)(srcPort & 0xFF);
        pkt[IpHdrLen + 2] = (byte)(dstPort >> 8); pkt[IpHdrLen + 3] = (byte)(dstPort & 0xFF);
        var udpLen = UdpHdrLen + payload.Length;
        pkt[IpHdrLen + 4] = (byte)(udpLen >> 8); pkt[IpHdrLen + 5] = (byte)(udpLen & 0xFF);
        pkt[IpHdrLen + 6] = 0x00; pkt[IpHdrLen + 7] = 0x00; // UDP checksum = 0 (optional for IPv4)

        payload.CopyTo(pkt.AsSpan(IpHdrLen + UdpHdrLen));
        return pkt;
    }

    public async ValueTask DisposeAsync()
    {
        _udp.Dispose();
        _control?.Dispose(); // closing the control socket makes the server observe our departure and broadcast PeerLeft
        _udpBox.Dispose();
        foreach (var tcs in _pendingDnsQueries.Values) tcs.TrySetCanceled();
        _pendingDnsQueries.Clear();
        await Task.CompletedTask;
    }
}
