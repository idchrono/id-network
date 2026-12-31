using System.Collections.Concurrent;
using System.Net;
using IdNet.Core;
using IdNet.Core.Crypto;
using IdNet.Core.Dns;
using IdNet.Core.Logging;
using IdNet.Core.Protocol;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace IdNet.Core.Coordination;

/// <summary>The coordination server (runs on the VPS). Responsibilities: the member registry, directory
/// broadcasts, whoami/relay on the shared UDP port, and presence reaping — for the ONE hosted network
/// (<see cref="NetworkInfo.DefaultNetworkId"/>). A register naming any other network is refused.</summary>
public sealed class CoordinationServer : IAsyncDisposable, INetworkRegistry, IDeviceDirectory, ITrafficRegistry
{
    // The one hosted network: members + allocator + leases.
    private sealed class Net(HostedNetwork info)
    {
        public readonly OverlaySubnet Subnet = OverlaySubnet.Parse(info.Subnet); // validated at boot: a bad CIDR fails fast, not mid-allocation
        public readonly Ipv6Subnet V6 = Ipv6Subnet.Parse(info.Ipv6Subnet); // spec #639: the network's random UULA /48 — validated at boot like the v4 CIDR
        public readonly Dictionary<string, Member> Members = new();   // nodeIdHex -> member
        public readonly Dictionary<string, (string Ip, string? IpV6, long Ts)> Leases = new(); // short-lived IP leases for quick reconnects — Ts is a monotonic timestamp on the server's TimeProvider (#433): lease age is elapsed time, never a wall-clock subtraction. IpV6 (spec #639) rides the same lease window.
        public uint NextHost; // 1-based counter into the subnet (first joiner gets base+1)
        public uint NextV6Host; // spec #639: the same 1-based counter inside the /48's low-order bits (first joiner gets base+1)
    }

    private readonly Net _net;
    // UDP plane (plan per-client-keys): every datagram is sealed under its sender's session. The hot path finds that
    // session by the datagram's source endpoint (one AEAD open); on a miss — a new NAT mapping, a first datagram — it tries
    // the active sessions, newest first. Both views only ever hold LIVE sessions: a closed one is dropped from them.
    private readonly ConcurrentDictionary<IPEndPoint, UdpSession> _udpByEndpoint = new();
    private UdpSession[] _activeUdp = [];                   // copy-on-write under _gate, newest first — the trial order
    private readonly KeyPair _serverKey;                    // the server's static X25519 key (server-key.json): the Noise IK responder key every control session authenticates against (plan per-client-keys)
    private readonly Dictionary<string, Tai64NReplayFloor> _lastHandshakeTs = new(); // nodeIdHex -> replay table of ACCEPTED m1 stamps (in memory, guarded by _gate): the floor (newest, advances only forward) plus the stamps accepted inside its 5-min past window — an m1 not newer is dropped silently unless its stamp lies inside that window (#269) and was never accepted before (#313). Persisted (#637) through _replayFloor when the host wires one: loaded at construction, marked dirty per admission, flushed on a throttle
    private readonly ReplayFloorStore? _replayFloor; // #637: the replay table on disk (<data>/replay-floor.json) — null in tests and any host that keeps the table in memory only
    private Task? _replayFlushLoop; // #637: the throttle loop's task — DisposeAsync awaits it before the final flush, so the shutdown snapshot is the last word on disk
    private readonly TimeSpan _presenceTimeout; // members silent longer than this are evicted by the reaper
    private readonly TimeProvider _time; // (#433) the clock every elapsed-time decision reads — presence freshness (the reaper), lease age and the management plane's Online flag — on MONOTONIC timestamps; wall-clock values (the Tai64N sanity checks, the displayed LastSeenUtc) through GetUtcNow(). TimeProvider.System in production; a test swaps in a provider whose wall clock it can step — the seam #318 gave the client's control link, so a server clock step can neither mass-evict a pinging fleet nor freeze the reaper.
    private readonly TcpListener _tcp;
    private readonly UdpClient _udp;
    private readonly Action<string>? _diag; // optional VERBOSE sink (sniff decisions, UDP/data-link counters) — connection lifecycle lines moved to the always-on _log channel below; null in most tests
    private readonly Action<LogLevel, string>? _log; // ALWAYS-ON leveled channel for per-connection lifecycle + handler faults: visible even when debug lines are filtered out. The 2026-10-20 incident (register accepted but never answered) left zero forensic trail because every line was verbose-gated — null in tests that don't inject one
    private readonly TimeSpan _firstFrameTimeout; // bound on ONLY the first control-frame read of a connection: a client that accepts TCP and then sends nothing must not hold an open socket forever (same incident). Later reads stay unbounded, non-positive = no bound (opt-out)
    // Per-client registration (plan SPLIT T2, revised): nodeIdHex -> the web-UI-minted record, or null
    // when the node is unknown. Wired by the host to ClientStore.FindByNodeId. Identity is the node key, proven by the
    // control session's IK handshake (plan per-client-keys): nodeId = fingerprint of the authenticated static key.
    private readonly Func<string, ClientEntry?> _clientLookup;
    // Writes back a persisted IP assignment so it survives restarts: called only when a join's address differs from
    // the persisted one, after the member is bound and OUTSIDE the registry lock (#432); a failed write is a throttled
    // Warn and the next join retries it. Wired to ClientStore.SetAssignedIp.
    private readonly Action<string, string>? _persistAssignedIp;
    private readonly Action<IPEndPoint>? _endpointObserved; // every received datagram's source (plan auto-server-address)
    private long _udpRx, _udpDropped, _udpRelayed; // data-plane visibility: is the forwarded port actually delivering?
    private long _linkRx, _linkDropped, _linkRelayed; // the same for TCP data-links (plan tcp-data-transport); _linkDropped is the SUM of the four stage counters below (#631)
    // #631 per-stage attribution of the data-link drops: which stage of the relay path lost the frame. _linkDropped stays
    // the sum (the heartbeat's dropped= and the #213 byte-bound seam keep their meaning); the four stages name it.
    private long _linkOpenFailed, _linkSpoofed, _linkQueueDropped, _linkRelayFailed;
    private readonly TrafficLedger? _traffic; // plan sqlite-storage-and-server-dashboard task 07: additive per-node byte tap over ALL relayed frames (null = disabled — zero added work). Never replaces _exitTraffic below.
    private readonly ConcurrentDictionary<string, ExitTrafficCounters> _exitTraffic = new();
    private readonly object _exitTrafficGate = new(); // serializes the read-modify-write on a counter entry (spec #329 item 2); readers (GetExitTrafficForClient) stay lock-free
    // Plan server-admission-hardening #213: the engineered budget in front of the coordination ports (accept / handshake /
    // rekey / UDP-trial gates) + the per-source throttle for the always-on connection lifecycle lines. Defaults generous for
    // a home lab; unconditional since spec #236 (only a test seam bends them).
    private readonly FloodGuard _flood;
    private CancellationTokenSource _cts = new();

    public sealed record ExitTrafficCounters(long TxBytes, long RxBytes);

    public IReadOnlyDictionary<string, ExitTrafficStats> GetExitTrafficForClient(string nodeIdHex)
    {
        var result = new Dictionary<string, ExitTrafficStats>();
        foreach (var kvp in _exitTraffic)
        {
            var parts = kvp.Key.Split(':');
            if (parts.Length != 2)
            {
                continue;
            }

            var clientId = parts[0];
            var exitId = parts[1];
            if (clientId == nodeIdHex)
            {
                result[exitId] = new ExitTrafficStats(kvp.Value.TxBytes, kvp.Value.RxBytes);
            }
        }
        return result;
    }

    private static readonly TimeSpan LeaseTtl = TimeSpan.FromMinutes(5); // a reconnecting node must get its previous overlay IP back within this window

    // Registry state. Guarded by _gate for mutations that must be atomic w.r.t. broadcasts.
    private readonly object _gate = new();
    private Action<DeviceEvent>? _registryPresence; // INetworkRegistry.PresenceChanged subscribers (explicit interface event)

    public int TcpPort { get; private set; }
    public int UdpPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    /// <summary>Frames relayed over UDP since start — the heartbeat's <c>relayed=</c> counter (tests).</summary>
    internal long UdpRelayedCount => Interlocked.Read(ref _udpRelayed);

    /// <summary>Data-link drops since start — the heartbeat's <c>dropped=</c> counter and the #213 byte-bound seam:
    /// the SUM of the four stage counters below (#631).</summary>
    internal long LinkDroppedCount => Interlocked.Read(ref _linkDropped);

    /// <summary>#631 stage attribution: data-link frames that failed to OPEN under the member's live session keys
    /// (a stale rekey generation, a replay, or a closed session) — the server's receive/drain stage.</summary>
    internal long LinkOpenFailedCount => Interlocked.Read(ref _linkOpenFailed);

    /// <summary>#631 stage attribution: data-link frames dropped by the anti-spoof check (a link speaks only for its bound node).</summary>
    internal long LinkSpoofedCount => Interlocked.Read(ref _linkSpoofed);

    /// <summary>#631 stage attribution: data-link frames evicted from a member's relay send queue (drop-oldest, by
    /// count or by the #213 byte budget) — the server's send-queue stage.</summary>
    internal long LinkQueueDroppedCount => Interlocked.Read(ref _linkQueueDropped);

    /// <summary>#631 stage attribution: data-link frames whose RELAY failed — no route (unknown destination), the
    /// destination's session closed, or the destination member's own data-link down at relay time.</summary>
    internal long LinkRelayFailedCount => Interlocked.Read(ref _linkRelayFailed);

    /// <summary>The data-link send-queue byte budget (#213 AC 5), visible to tests.</summary>
    internal const int LinkQueueByteBudget = DataLink.QueueByteBudget;

    /// <summary>Test seam (plan server-admission-hardening #213 AC 5): payload bytes queued right now on the member's live
    /// data-link; null = no link bound. With <see cref="LinkQueueByteBudget"/> it proves the byte bound bites before the frame cap.</summary>
    internal long? DataLinkQueuedBytes(string nodeIdHex)
    {
        lock (_gate)
        {
            return _net.Members.TryGetValue(nodeIdHex, out var m) ? m.DataLink?.QueuedBytes : null;
        }
    }

    /// <summary>Test seam (spec #329 item 1): the live member's send gate — lets a gate test stand in for the in-flight
    /// write a racing registration must queue behind, and inspect the semaphore after the race. Production never calls it.</summary>
    internal SemaphoreSlim? MemberSendGate(string nodeIdHex)
    {
        lock (_gate)
        {
            return _net.Members.TryGetValue(nodeIdHex, out var m) ? m?.SendGate : null;
        }
    }

    /// <summary>Datagrams dropped on the UDP port since start — the heartbeat's <c>dropped=</c> counter (tests).</summary>
    internal long UdpDroppedCount => Interlocked.Read(ref _udpDropped);

    /// <summary>How long a member's previous udp / link receive keys keep opening datagrams after a rekey (plan
    /// per-client-keys: 10 s). Tests shorten it; set before clients connect.</summary>
    internal TimeSpan RekeyGrace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Test seam: read <see cref="RekeyInit"/> frames but never answer them (a server that "loses" rekeys).</summary>
    internal bool IgnoreRekeys { get; set; }

    /// <summary>Rekeys answered since start (tests).</summary>
    internal long RekeyCount => Interlocked.Read(ref _rekeys);

    /// <summary>Test seam (#637): the replay-floor flush throttle — how often the dirty stamps hit
    /// <c>replay-floor.json</c> while the server runs (30 s in production). Set before <see cref="Start"/>; the
    /// clean-shutdown flush in <see cref="DisposeAsync"/> rides regardless of it.</summary>
    internal TimeSpan ReplayFlushInterval { get; set; } = ReplayFloorStore.DefaultFlushInterval;

    private long _rekeys;

    /// <summary>Flat snapshot of every member for the management plane (web UI, tests).
    /// Names may be empty when a client registered without one.</summary>
    public IReadOnlyList<MemberSnapshot> SnapshotMembers()
    {
        lock (_gate)
        {
            return
            [
                .. _net.Members.Values
                    .Select(m => new MemberSnapshot(
                        m.NodeIdHex, m.Hostname ?? "", m.OverlayIp, m.LastSeenUtc,
                        m.ObservedUdp is null ? null : FromEp(m.ObservedUdp), m.IsGateway, m.ClientVersion ?? "",
                        m.DataLink is null ? "udp" : "tcp", GatewayClaimed: m.GatewayClaimed, OverlayIpv6: m.OverlayIpv6)),
            ];
        }
    }

    /// <summary>Raised when a member's presence changes: first admitted = joined(true); control connection dropped = left(false).
    /// Carries the device hostname (when known) so the CLI can label members by name. Core stays free of console I/O.</summary>
    public event Action<MeshPresence>? PresenceChanged;

    /// <summary>Raised when an authenticated handshake is refused (no record for its key, revoked, replayed m1, foreign
    /// network). The client gets no answer — the connection is closed silently; this event and the log line are the only
    /// trace. Carries the remote address and the network that was targeted, so an operator can spot misconfigured clients.</summary>
    public event Action<RegistrationRefused>? RegistrationRefused;

    /// <summary>Raised whenever the GATEWAY presence changes: registration (incl. re-registration, where the
    /// overlay IP may have moved) or departure. Kept as the extension seam for gateway-lifecycle consumers —
    /// currently no subscriber (plan dns-two-mode-unification removed the DNS-endpoint push).</summary>
    public event Action? GatewayPresenceChanged;

    /// <summary>A connected mesh member.</summary>
    private sealed class Member(string nodeIdHex, string pubKeyHex, string overlayIp, string hostname, bool gateway)
    {
        public string NodeIdHex = nodeIdHex;
        public string PubKeyHex = pubKeyHex;
        public string OverlayIp = overlayIp;
        public string? OverlayIpv6;               // spec #639: the member's /128 overlay IPv6 inside the network's UULA /48 — allocated alongside the v4 address at first registration
        public string Hostname = hostname;      // device name from registration (display label)
        /// <summary>The effective DNS name: the sanitized hostname, or that name plus a short node-id suffix when
        /// a collision needed disambiguation (assigned once at first registration, stable across reconnects like the
        /// IP lease — <see cref="AssignDirectoryNameLocked"/>). What the management UI shows and what
        /// <c><name>.<networkId>.idnet</c> resolves.</summary>
        public string DirectoryName = "";
        public bool GatewayClaimed = gateway;   // what the device DECLARED at registration, verbatim — a claim, not a role (plan server-admission-hardening #213)

        /// <summary>The approval half of the role (plan #213): the device record's ApprovedGateway, read at registration
        /// and flipped live by <see cref="UpdateGatewayApproval"/>.</summary>
        public bool ApprovedGateway;

        /// <summary>The EFFECTIVE gateway role (plan #213): a member is a gateway only when it CLAIMED the role and the
        /// server APPROVED it in the device record. Every directory/accounting consumer reads this conjunction.</summary>
        public bool IsGateway => GatewayClaimed && ApprovedGateway;
        public List<string>? LanAddresses;      // plan lan-direct #178: this member's declared LAN endpoints ("ip:port" of its UDP data socket), sanitized at registration (LanEndpoints.Sanitize) — null when none or an old client never sent them
        public string? Transport;               // plan tcp-badge #186: the data transport declared at registration ("tcp" only; null = udp — old members read as udp); the directory truth for a peer's direct-capability display, refreshed on every re-registration
        public string? ClientVersion;           // app build stamp reported at registration (diagnostics only)
        public TcpClient? ControlConn;
        public Stream? ControlStream; // the member's sealed control stream (its ControlSession) — never write raw to ControlConn.GetStream(): every server->client frame must ride the session
        public ControlSession? Session; // plan per-client-keys: the live session of this registration (node key + derived tcp/udp/link keys from the IK handshake); replaced on every re-registration
        public volatile UdpSession? Udp; // this registration's datagram ciphers (the session's udp + link keys) — null between registrations and after removal, so a UDP lookup or a data-link hello for a removed session misses
        public IPEndPoint? ObservedUdp;   // learned from WhoAmI or any relayed packet's source
        public string? PreferredGatewayNodeId; // per-client preferred exit-node (set via SelectGateway message)
        public byte[]? DataToken;           // plan tcp-data-transport: fresh per registration, proves a DataLinkHello belongs to this registration
        public volatile DataLink? DataLink; // the bound TCP data-link (plan tcp-data-transport); non-null = deliver this member's frames over it instead of UDP

        /// <summary>Liveness stamps, both set by <see cref="CoordinationServer.Touch"/> on every frame received
        /// (incl. pings), at registration and at member creation. The presence reaper evicts members silent for
        /// longer than the timeout on the MONOTONIC stamp (<see cref="LastSeenTs"/>, #433) — authoritative liveness
        /// even when a NAT blackholes the socket, and immune to a wall-clock step: a forward step can no longer make
        /// every member look silent at once, a backward one can no longer freeze the reaper. The wall-clock stamp is
        /// display-only (the management plane's "last seen" column) — no decision reads it.</summary>
        public long LastSeenTs;       // monotonic (TimeProvider.GetTimestamp) — the reaper's and the Online flag's basis (#433)
        public DateTime LastSeenUtc;  // display-only wall stamp (TimeProvider.GetUtcNow) — stamped beside LastSeenTs by Touch

        /// <summary>Serializes writes to this member's control stream: broadcasts, registration replies and pongs
        /// all target it from different threads; interleaved frames would corrupt the length-prefixed JSON.</summary>
        public readonly SemaphoreSlim SendGate = new(1, 1);
    }

    /// <summary>Stamps a member's liveness — the monotonic stamp the reaper and the Online flag read, and the
    /// wall-clock display stamp beside it (#433). The one place both stamps move: member creation, every inbound
    /// control frame, registration and data-link traffic.</summary>
    private void Touch(Member m)
    {
        m.LastSeenTs = _time.GetTimestamp();
        m.LastSeenUtc = _time.GetUtcNow().UtcDateTime;
    }

    /// <summary>The datagram half of one member's session (plan per-client-keys): the udp plane (udp-s2c send cipher for the
    /// relay re-seal and WhoAmIResp, udp-c2s receive cipher) and the link plane of its TCP data-link (link-s2c / link-c2s:
    /// hello, accept and every link datagram) — each receive cipher with its own 64-entry replay window. Both planes are
    /// rekeyed in place (<see cref="DatagramPlane"/>): a rekey installs the new receive keys with the old ones in a grace
    /// period, and switches the send keys once the client proved it holds the new keys. <see cref="SessionCipher"/> is
    /// thread-safe, so the UDP loop, the data-link loops and relays toward this member share one instance per direction.
    /// Closing only marks it dead (no Dispose: a relay may be sealing on another thread); a datagram that still opened under
    /// a closed session is dropped.</summary>
    private sealed class UdpSession(Member member, SessionSideKeys keys)
    {
        public readonly Member Member = member;
        public readonly byte[] NodeId = Identity.FromDisplay(member.NodeIdHex);
        public readonly DatagramPlane Udp = new(keys.Udp);
        public readonly DatagramPlane Link = new(keys.Link);
        private volatile bool _closed;

        /// <summary>The current udp-s2c send cipher.</summary>
        public SessionCipher Tx => Udp.Tx;

        /// <summary>The current link-s2c send cipher.</summary>
        public SessionCipher LinkTx => Link.Tx;

        /// <summary>The current link-c2s receive cipher (data-link hellos are always sealed under the newest keys).</summary>
        public SessionCipher LinkRx => Link.Rx;

        public bool IsClosed => _closed;

        public void Close() => _closed = true;

        /// <summary>Open a datagram sealed under this session and parse its envelope; false when the tag, the replay window
        /// or the envelope rejects it, or when the session was closed meanwhile.</summary>
        public bool TryOpen(ReadOnlySpan<byte> sealedDatagram, out Wire.Parsed env) => TryOpen(Udp, sealedDatagram, out env);

        /// <summary>The same for a datagram read off this session's data-link (link-c2s key, its own replay window).</summary>
        public bool TryOpenLink(ReadOnlySpan<byte> sealedDatagram, out Wire.Parsed env) => TryOpen(Link, sealedDatagram, out env);

        private bool TryOpen(DatagramPlane plane, ReadOnlySpan<byte> sealedDatagram, out Wire.Parsed env)
        {
            env = default;
            return !_closed && plane.TryOpen(sealedDatagram, out var inner) && Wire.TryParse(inner, out env) && !_closed;
        }
    }

    /// <summary>A member's TCP data-link (plan tcp-data-transport): the relay side enqueues datagrams without ever
    /// blocking (bounded, drop-oldest — a stalled consumer only loses its OWN oldest frames), and one writer task drains
    /// the queue onto the raw socket with <see cref="DataLinkFraming"/>. Closing is idempotent and ends the writer.</summary>
    private sealed class DataLink
    {
        private const int QueueCapacity = 1024;

        /// <summary>Plan server-admission-hardening #213 AC 5: the queue bound that MATTERS is BYTES — a stalled consumer may
        /// otherwise pin <see cref="QueueCapacity"/> x ≤64 KiB ≈ 66 MB per member. 8 MiB is generous for a home link and ~8x
        /// below the old worst case even at max frames; the frame cap stays as the second bound.</summary>
        internal const int QueueByteBudget = 8 * 1024 * 1024;
        private readonly TcpClient _conn;
        private readonly Stream _raw;
        private readonly Channel<byte[]> _queue;
        private readonly Action _onDropped;
        private readonly CancellationTokenSource _cts = new();
        private long _queuedBytes;
        private int _closed;

        /// <summary>The session this link is bound to (plan per-client-keys): its link keys seal and open everything on the
        /// link, and closing the session closes the link.</summary>
        public UdpSession Session { get; }

        public DataLink(UdpSession session, TcpClient conn, Stream raw, Action onDropped)
        {
            Session = session;
            _conn = conn;
            _raw = raw;
            _onDropped = onDropped;
            // SingleReader=false (#213): the enqueue path also drains oldest-first when the BYTE budget bites, not only the writer.
            _queue = Channel.CreateBounded<byte[]>(
                new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = false },
                item =>
                {
                    Interlocked.Add(ref _queuedBytes, -item.Length); // the channel's own overflow drop: keep the byte sum exact
                    onDropped();
                });
            _ = WriterAsync();
        }

        /// <summary>Queued payload bytes right now — test/heartbeat seam for the #213 byte bound.</summary>
        internal long QueuedBytes => Interlocked.Read(ref _queuedBytes);

        /// <summary>Never blocks: a full queue drops its oldest frame — by COUNT (channel overflow) and by BYTES
        /// (plan #213 AC 5: enqueue drains oldest until the sum is back inside <see cref="QueueByteBudget"/>; the measured
        /// overshoot is at most one more frame than the budget). False only once the link is closed.</summary>
        public bool TryEnqueue(byte[] datagram)
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return false;
            }

            Interlocked.Add(ref _queuedBytes, datagram.Length);
            if (!_queue.Writer.TryWrite(datagram))
            {
                Interlocked.Add(ref _queuedBytes, -datagram.Length); // completed queue (closed link)
                return false;
            }

            while (Interlocked.Read(ref _queuedBytes) > QueueByteBudget && _queue.Reader.TryRead(out var oldest))
            {
                Interlocked.Add(ref _queuedBytes, -oldest.Length); // a drained item never fires itemDropped — account it here
                _onDropped();
            }

            return true;
        }

        private async Task WriterAsync()
        {
            try
            {
                await foreach (var d in _queue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                {
                    await DataLinkFraming.WriteAsync(_raw, d, _cts.Token).ConfigureAwait(false);
                    Interlocked.Add(ref _queuedBytes, -d.Length); // handed to the socket: no longer pinned memory
                }
            }
            catch { /* socket gone or link closed — the read loop observes it and unbinds */ }
            finally { Close(); }
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            _queue.Writer.TryComplete();
            try { _cts.Cancel(); } catch { /* already disposed */ }
            try { _conn.Dispose(); } catch { /* already gone */ }
        }
    }

    /// <param name="network">The hosted network (from the NetworkStore snapshot): its id and overlay subnet.</param>
    /// <param name="serverKey">The server's static X25519 keypair (server-key.json, plan per-client-keys): every control
    /// connection starts with a Noise IK handshake against it, and its public half is the <c>serverPubHex</c> in every
    /// minted config.</param>
    /// <param name="clientLookup">Per-client records (web-UI "Add device"): nodeIdHex -> record or null.
    /// Every registering node must have a record (not revoked, pubkey = the handshake's authenticated key) — a join without
    /// a record is closed silently.</param>
    /// <param name="persistAssignedIp">Writes back a persisted IP assignment: (nodeIdHex, ip). Called after a new
    /// member is bound — outside the registry lock — only when its address differs from the persisted one, so a
    /// reconnect reusing its address writes nothing (#432); a failed write is logged as a throttled Warn and the
    /// registration proceeds (the address stays leased in memory, retried at the next join). null = no persistence (tests).</param>
    /// <param name="assignedIps">Persisted IP assignments at startup, used to initialize the sequential
    /// allocator past existing assignments so new clients never collide. null = no pre-seeding (tests).</param>
    /// <param name="endpointObserved">Invoked with the source endpoint of EVERY received UDP datagram (before
    /// parsing — plan auto-server-address): a client's datagram source is by definition the public endpoint it
    /// dials, which the server's PublicAddress detector consumes. Cheap by design — filtering and dedupe live in
    /// the consumer. null = no observer (tests, the pre-feature wiring).</param>
    /// <param name="log">(plan startup-connect-self-heal task 03) ALWAYS-ON leveled channel for per-connection lifecycle lines and handler faults: visible even when debug lines are filtered out, unlike <paramref name="diag"/>. An incident where a register got no answer was undiagnosable precisely because every line went through the verbose sink — null = silent (most tests).</param>
    /// <param name="firstFrameTimeout">Bound on ONLY the first control-frame read of each connection: a client that accepts TCP and then sends nothing must not hold an open socket forever. Later reads keep their unbounded behaviour, and DataLinkHello connections are covered too since they also start with a frame. null (default) = 30 s; non-positive = no bound. Nullable because C# parameter defaults must be compile-time constants — same pattern as <paramref name="presenceTimeout"/>.</param>
    /// <param name="traffic">(plan sqlite-storage-and-server-dashboard task 07) Optional per-node byte ledger tapped from both relay paths next to the AccountExitTraffic call sites — its exit subset reconciles with the Devices column while its totals cover all relayed frames. null = tap disabled (every direct-construction test + any host without metrics wiring): one volatile-null check per frame, zero added work.</param>
    /// <param name="floodGuard">(plan server-admission-hardening #213) The admission budget for the coordination ports — new connections, handshakes, rekeys, UDP trial decryptions — plus the per-source throttle for the always-on connection log lines. The gates are unconditional (spec #236 deleted the off switch); null = production defaults (home-lab-generous rates). Read once at construction.</param>
    /// <param name="time">(spec #433) The clock every elapsed-time decision reads — presence freshness (the reaper), lease age and the management plane's Online flag — through its MONOTONIC timestamps (GetTimestamp / GetElapsedTime), with wall-clock values (the Tai64N sanity checks, the displayed LastSeenUtc) through GetUtcNow(). TimeProvider.System in production; a test swaps in a provider whose wall clock it can step (HeartbeatClockTests) — the seam #318 gave the client's control link, so a server clock step can neither mass-evict a pinging fleet nor freeze the reaper.</param>
    /// <param name="replayFloor">(spec #637) The persisted handshake replay floor (<c>&lt;data&gt;/replay-floor.json</c>): loaded here — before the control port accepts — and seeded into the replay tables, so a restart no longer reopens the replay window; admissions mark nodes dirty and a throttled loop (plus the clean-shutdown flush) writes them back. Self-heal: a corrupt file was already quarantined by <see cref="ReplayFloorStore.Open"/> and is Warned once through <paramref name="log"/>. null = the table stays in memory only (every pre-feature test + a host without the wiring).</param>
    public CoordinationServer(HostedNetwork network, KeyPair serverKey, int tcpPort, int udpPort, Func<string, ClientEntry?> clientLookup, Action<string, string>? persistAssignedIp = null, IReadOnlyList<(string NodeIdHex, string Ip)>? assignedIps = null, TimeSpan? presenceTimeout = null, Action<string>? diag = null, Action<IPEndPoint>? endpointObserved = null, Action<LogLevel, string>? log = null, TimeSpan? firstFrameTimeout = null, TrafficLedger? traffic = null, FloodGuardOptions? floodGuard = null, TimeProvider? time = null, ReplayFloorStore? replayFloor = null)
    {
        if (!NetworkInfo.IsSafeLabel(network.Id))
        {
            throw new ArgumentException($"network id '{network.Id}' is not a safe label");
        }

        _diag = diag; // verbose per-connection / UDP diagnostics for the serve console
        _log = log;   // always-on lifecycle/fault channel — see param docs for why it exists separately from _diag
        _firstFrameTimeout = firstFrameTimeout ?? TimeSpan.FromSeconds(30); // null (default) = the 30 s bound; an explicit non-positive value opts out to an unbounded read
        _clientLookup = clientLookup;
        _persistAssignedIp = persistAssignedIp;
        _endpointObserved = endpointObserved;
        _traffic = traffic; // null = per-node byte tap disabled (see ctor param doc)
        _presenceTimeout = presenceTimeout ?? TimeSpan.FromSeconds(45);
        _time = time ?? TimeProvider.System; // (#433) the monotonic-liveness seam — production keeps the system clock
        _flood = new FloodGuard(floodGuard ?? new FloodGuardOptions());
        _net = new Net(network);
        _replayFloor = replayFloor;
        if (_replayFloor is not null)
        {
            _replayFloor.Seed(_lastHandshakeTs); // #637: the persisted tables are the floor the first handshake consults — admission treats them exactly as the in-memory ones
            if (_replayFloor.RecoveredFromCorruptFile)
            {
                Log(LogLevel.Warn, $"replay floor store '{_replayFloor.Path}' was unreadable or corrupt — quarantined to '{_replayFloor.Path}.corrupt', starting with an empty table"); // #637: one Warn naming the class, the self-heal stance — never a startup refusal
            }
        }

        if (assignedIps is not null)
        {
            foreach (var (_, ip) in assignedIps)
            {
                if (_net.Subnet.OffsetOf(ip) is { } off && off > _net.NextHost)
                {
                    _net.NextHost = off;
                }
            }
        }

        ArgumentNullException.ThrowIfNull(serverKey);
        _serverKey = serverKey;

        _tcp = new TcpListener(IPAddress.Any, tcpPort);
        AcceptCall = ct => _tcp.AcceptTcpClientAsync(ct); // the seam's default: the real accept (spec #243)
        _udp = new UdpClient(udpPort); // binds immediately (ephemeral when 0)
        // Windows reports an ICMP port-unreachable for an earlier send as WSAECONNRESET on the NEXT receive, which would end
        // UdpLoopAsync — and with it the relay for every member — the first time a frame is relayed to a client's old port
        // (a restart on a new port, before its next WhoAmI). SIO_UDP_CONNRESET off makes it behave like Linux/macOS (as MeshNode does).
        if (OperatingSystem.IsWindows())
        {
            _udp.Client.IOControl(unchecked((int)0x9800000C) /* SIO_UDP_CONNRESET */, [0, 0, 0, 0], null);
        }
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _tcp.Start();
        TcpPort = ((IPEndPoint)_tcp.LocalEndpoint).Port;
        _ = AcceptLoopAsync(_cts.Token);
        _ = UdpLoopAsync(_cts.Token);
        _ = PresenceReaperAsync(_cts.Token); // evict members whose heartbeat went silent (half-open NAT links never close)
        if (_diag is not null)
        {
            _ = StatsLoopAsync(_cts.Token); // periodic UDP visibility when diagnostics are on
        }

        if (_replayFloor is not null)
        {
            _replayFlushLoop = ReplayFlushLoopAsync(_cts.Token); // #637: the dirty stamps ride to disk on the throttle — never per admission; tracked so DisposeAsync can await it
        }
    }

    /// <summary>#637: the replay-floor flush loop — every <see cref="ReplayFlushInterval"/> (30 s default, a test
    /// seam), one pass over the dirty marks. The write itself is the store's: the whole document from the live
    /// tables, or nothing when no node is dirty.</summary>
    private async Task ReplayFlushLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(ReplayFlushInterval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            FlushReplayFloor();
        }
    }

    /// <summary>One flush pass: serialize the dirty replay tables under the registry gate (they are not
    /// thread-safe), then write the snapshot OUTSIDE it — a slow disk stalls neither admission nor the relay (the
    /// #432 stance). No-op without a store — the in-memory-only posture every pre-feature host and test keeps.</summary>
    private void FlushReplayFloor()
    {
        if (_replayFloor is null)
        {
            return;
        }

        string? snapshot;
        lock (_gate)
        {
            snapshot = _replayFloor.SnapshotIfDirty(_lastHandshakeTs);
        }

        _replayFloor.WriteSnapshot(snapshot);
    }

    private async Task StatsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            int members; lock (_gate)
            {
                members = _net.Members.Count;
            }

            _diag?.Invoke($"udp: rx={Interlocked.Read(ref _udpRx)} relayed={Interlocked.Read(ref _udpRelayed)} dropped={Interlocked.Read(ref _udpDropped)}, members={members}"); // dropped>0 with rx==0 => datagrams no live session opens (stale/foreign keys, replays, noise) or port not really forwarded; rx growing but clients see nothing => forward points elsewhere
            _diag?.Invoke($"data-link: rx={Interlocked.Read(ref _linkRx)} relayed={Interlocked.Read(ref _linkRelayed)} dropped={Interlocked.Read(ref _linkDropped)}"
                + $" (open-failed={Interlocked.Read(ref _linkOpenFailed)} spoofed={Interlocked.Read(ref _linkSpoofed)} queue={Interlocked.Read(ref _linkQueueDropped)} relay-failed={Interlocked.Read(ref _linkRelayFailed)})"); // #631: dropped= is the sum; the four stages name WHERE the relay path lost frames
        }
    }

    // ---- Control plane (TCP) ---------------------------------------------------------

    /// <summary>Test seam (plan #213): the live flood-guard state — refusal counters for the gate tests; rates come from the
    /// <c>floodGuard</c> ctor parameter. The gates are unconditional (spec #236); the server binary runs the default options.</summary>
    internal FloodGuard Flood => _flood;

    /// <summary>Test seam (spec #243): the accept call <see cref="AcceptLoopAsync"/> makes — defaults to the real
    /// <c>_tcp.AcceptTcpClientAsync(ct)</c>; a test replaces it to inject a transient failure exactly where the accept
    /// happens (loop-resilience tests). Same internal-seam style as <see cref="Flood"/>; production never touches it.</summary>
    internal Func<CancellationToken, ValueTask<TcpClient>> AcceptCall { get; set; }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await AcceptCall(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // Spec #243: a transient accept fault (EMFILE / ENOBUFS / a listener blip) used to end control-connection
                // intake forever — a socket error must not kill the loop (the MeshNode.UdpReceiveLoopAsync pattern). Log it,
                // back off briefly so a persistent error can't hot-spin, go on.
                LogThrottled(LogLevel.Warn, "loop|accept", $"tcp: accept failed ({e.GetType().Name}: {e.Message}) — loop continues");
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            // Plan server-admission-hardening #213 AC 1: per-source + global bucket in front of the handler — over budget the
            // connection closes with zero bytes and zero handshake work (the IK responder pass costs real CPU: Elligator2 + DH +
            // AEAD before any refusal is even possible), and no log line is written.
            if (!_flood.TryAdmitNewConnection((client.Client.RemoteEndPoint as IPEndPoint)?.Address))
            {
                try { client.Dispose(); } catch { /* already gone */ }
                continue;
            }

            _ = HandleControlAsync(client, ct); // fire-and-forget per connection
        }
    }

    /// <summary>One TCP connection on the control port. Its first frame — bounded by the first-frame timeout — decides:
    /// a <see cref="DataLinkHello"/> sealed under a live session's link-c2s key turns it into a data-link bound to that session;
    /// anything else must be the m1 of a Noise IK
    /// session handshake (plan per-client-keys) carrying the <see cref="Register"/>. Every failure before an admitted
    /// m1 — EOF, timeout, a bad length, garbage, plain JSON, the wrong server key — and every refused m1 (unknown or
    /// revoked key, replay, foreign network) closes the socket at once without writing a byte; only the server's own log
    /// says why. After m2 every frame in both directions rides the sealed session.</summary>
    private async Task HandleControlAsync(TcpClient client, CancellationToken ct)
    {
        string? nodeIdHex = null;
        Member? self = null; // bound after a successful Register; carries the send gate + liveness clock for this connection
        string? dataLinkNode = null; // set once this connection became a data-link (for the close diag)
        ControlSession? session = null;
        var remoteEp = client.Client.RemoteEndPoint as IPEndPoint;
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        var remoteKey = remoteEp?.Address.ToString() ?? remote; // port-free per-source key for the #213 log throttle
        LogThrottled(LogLevel.Info, $"c|{remoteKey}", $"tcp: connection from {remote}"); // always-on lifecycle line — NOT _diag: it must survive with debug lines filtered out (incident 2026-10-20 left no forensic trail); #213 AC 6: per-source volume is bounded, suppressed lines fold into the next one of the source
        try
        {
            var raw = client.GetStream();
            byte[]? first;
            using (var frameCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                if (_firstFrameTimeout > TimeSpan.Zero)
                {
                    frameCts.CancelAfter(_firstFrameTimeout); // bound ONLY the first frame (m1 or a data-link hello) — a silent client must not hold an open socket forever (incident 2026-10-20); non-positive = no-bound opt-out
                }

                try
                {
                    first = await ReadFirstFrameAsync(raw, frameCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && frameCts.IsCancellationRequested) // the bound fired — not a server shutdown: report and close instead of dying in the silent OCE swallow below. A parent cancellation makes BOTH tokens fire, so ct is checked first to keep shutdowns quiet as before
                {
                    LogThrottled(LogLevel.Info, $"t|{remoteKey}", $"tcp: {remote} no first frame within {_firstFrameTimeout.TotalSeconds:0}s — closing"); // unauthenticated volume bounded per source (#213 AC 6)
                    return; // finally disposes the socket + logs the (never registered) close line
                }
            }

            if (first is null)
            {
                LogThrottled(LogLevel.Info, $"m|{remoteKey}", $"tcp: {remote} closed or sent a malformed first frame — closing silently"); // unauthenticated volume bounded per source (#213 AC 6)
                return;
            }

            if (TryOpenDataLinkHello(first) is { } opened) // plan tcp-data-transport: this connection becomes a data-link (never mixed with a control session)
            {
                var bound = await AcceptDataLinkAsync(opened.Session, opened.Hello, raw, remote, ct).ConfigureAwait(false);
                if (bound is null)
                {
                    return; // refused — finally closes the socket
                }

                dataLinkNode = bound.Member.NodeIdHex;
                await DataLinkLoopAsync(bound, client, remote, ct).ConfigureAwait(false);
                return;
            }

            // Plan server-admission-hardening #213 AC 2: the IK handshake budget, taken BEFORE the expensive work — an
            // over-budget m1 is refused with a close, no Elligator decode, no X25519, no AEAD. The accept gate (per-source
            // ~5 connections/s) caps SETUP; this caps the DH work itself, so pipelining m1s onto kept-open sockets gains nothing.
            if (!_flood.TryAdmitHandshake(remoteEp?.Address))
            {
                LogThrottled(LogLevel.Info, $"b|{remoteKey}", $"tcp: {remote} handshake attempts over budget — closing before the IK work");
                return; // finally closes the socket without a byte written
            }

            ControlSession.Incoming incoming;
            try { incoming = ControlSession.Accept(raw, first, _serverKey.Private); }
            catch (Exception e) when (e is CryptographicFailure or ArgumentException or InvalidDataException) // wrong server key, garbage, plain JSON — nothing authenticated
            {
                LogThrottled(LogLevel.Info, $"h|{remoteKey}", $"tcp: {remote} handshake failed ({e.Message}) — closing silently"); // unauthenticated volume bounded per source (#213 AC 6)
                return;
            }

            var admitted = await OnRegister(incoming, client, remote, ct).ConfigureAwait(false);
            if (admitted is null)
            {
                return; // refused silently (OnRegister logged why); finally closes the socket
            }

            (self, session) = admitted.Value;
            nodeIdHex = self.NodeIdHex;
            // #249's throttled skip notice for undecodable known-type frames names its sender: this connection's remote.
            Action<string>? skipDiag = _diag is null ? null : text => _diag?.Invoke($"{remote}: {text}");
            while (!ct.IsCancellationRequested)
            {
                var msg = await ControlFraming.ReadAsync(session, ct, skipDiag).ConfigureAwait(false);
                if (msg is null)
                {
                    break; // peer closed
                }

                Touch(self); // any frame — including pings — proves the member is alive (#433: Touch stamps the monotonic liveness stamp the reaper reads)

                switch (msg)
                {
                    case ControlPing: // heartbeat reply keeps the node's own liveness clock fresh too
                        await SendOnGateAsync(self, session, new ControlPong(), ct).ConfigureAwait(false);
                        break;

                    case SelectGateway sg:
                        OnSelectGateway(self, sg);
                        break;

                    case RekeyInit rekey: // plan per-client-keys: a fresh IK handshake inside the session, every 5 minutes
                        if (!await OnRekeyAsync(self, session, rekey, remote, ct).ConfigureAwait(false))
                        {
                            return; // refused (logged): close — the client reconnects with a full handshake
                        }

                        break;

                    case DataLinkHello: // a data-link is its own connection, opened BEFORE any session — never mixed into a control session
                        _diag?.Invoke($"data-link: {remote} sent a hello inside its control session — closing");
                        return;


                    case ControlUnknown uk: // a newer client build sending a message type this server predates: skip, never fatal
                        if (!uk.Undecodable)
                        {
                            _diag?.Invoke($"{remote}: skipping unknown control message type '{uk.Type}' (newer client?)"); // #249: a known type that failed to decode stays OFF this line — it is reported by the throttled skipDiag notice instead
                        }

                        break;
                }
            }
        }
        catch (IOException e) { _diag?.Invoke($"tcp: {remote} reset — {e.Message}"); } // connection reset mid-session
        catch (InvalidDataException e) { _diag?.Invoke($"tcp: {remote} bad session frame — {e.Message}"); } // tag / sequence / length failure on the sealed session: the stream is unusable
        catch (ObjectDisposedException) { /* torn down out-of-band by a presence reap, eviction or shutdown; the finally block cleans up */ }
        catch (OperationCanceledException) { /* server shutting down while this read was pending */ }
        catch (Exception e) { Log(LogLevel.Warn, $"tcp: {remote} handler faulted ({e.GetType().Name}: {e.Message}) — closing"); return; } // last-resort net AFTER the specific catches: an unexpected exception must never kill a connection task silently again (incident 2026-10-20)
        finally
        {
            // Only evict if this connection is still the member's live one: a reconnecting node rebinds ControlConn to its
            // new socket first, and a presence-reaped member was already removed — neither should be double-counted as gone.
            bool mine = false;
            lock (_gate)
            {
                mine = nodeIdHex is not null && _net.Members.TryGetValue(nodeIdHex, out var cur) && ReferenceEquals(cur, self) && self!.ControlConn == client;
            }

            if (mine)
            {
                RemoveMember(nodeIdHex!);
            }

            var closeLine = $"tcp: {remote} closed{(dataLinkNode is not null ? $" (data-link node={dataLinkNode[..Math.Min(8, dataLinkNode.Length)]})" : nodeIdHex is null ? " (never registered)" : $" node={nodeIdHex[..Math.Min(8, nodeIdHex.Length)]}")}"; // always-on lifecycle line — the suffixes carry WHY this connection ended
            if (nodeIdHex is null && dataLinkNode is null)
            {
                LogThrottled(LogLevel.Info, $"x|{remoteKey}", closeLine); // unauthenticated volume is bounded per source (#213 AC 6) — authenticated closes keep their per-connection node line intact
            }
            else
            {
                Log(LogLevel.Info, closeLine);
            }

            session?.Dispose();
            client.Dispose();
        }
    }

    /// <summary>Reads the connection's first <c>[4-byte BE len][body]</c> frame: null on EOF or a length outside
    /// 1..<see cref="NoiseIK.MaxMessageLength"/> (the largest m1; a sealed data-link hello is far smaller) — the length is
    /// checked before the body is read, so garbage cannot make us buffer more than that.</summary>
    private static async Task<byte[]?> ReadFirstFrameAsync(Stream raw, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadFullAsync(raw, header, ct).ConfigureAwait(false))
        {
            return null;
        }

        var len = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header);
        if (len is <= 0 or > NoiseIK.MaxMessageLength)
        {
            return null;
        }

        var body = new byte[len];
        return await ReadFullAsync(raw, body, ct).ConfigureAwait(false) ? body : null;
    }

    private static async Task<bool> ReadFullAsync(Stream s, byte[] dst, CancellationToken ct)
    {
        for (var off = 0; off < dst.Length;)
        {
            var n = await s.ReadAsync(dst.AsMemory(off), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return false;
            }

            off += n;
        }

        return true;
    }

    /// <summary>The first frame as a <see cref="DataLinkHello"/> sealed under a live session's link-c2s key
    /// (<see cref="DataLinkFraming.SealOpening"/>), with the session that opened it; null when no session opens it or it is
    /// not a hello. The token is inside the seal, so the session cannot be looked up by it: the frame is tried over the
    /// ACTIVE sessions, newest first (like a UDP miss) — an m1 or garbage opens under none of them and goes on to the
    /// handshake, and a replayed hello fails its session's replay window the same way.</summary>
    private (UdpSession Session, DataLinkHello Hello)? TryOpenDataLinkHello(byte[] first)
    {
        foreach (var candidate in Volatile.Read(ref _activeUdp))
        {
            if (!candidate.IsClosed && DataLinkFraming.OpenOpening(candidate.LinkRx, first) is { } msg)
            {
                return msg is DataLinkHello hello ? (candidate, hello) : null; // sealed by this session's client — but only a hello opens a link
            }
        }

        return null;
    }
    /// <summary>Always-on leveled channel for per-connection lifecycle + faults: unlike _diag it is NOT a debug-level diag line — an incident where a register got no answer was undiagnosable precisely because every line went through the verbose sink. No-op when no host wired one (most tests).</summary>
    private void Log(LogLevel level, string message) => _log?.Invoke(level, message);

    /// <summary>An always-on line whose per-source volume is bounded (plan server-admission-hardening #213 AC 6): at most one
    /// emission per key per window, suppressions folded into the next line of that key as <c>(+N suppressed)</c> — the
    /// <see cref="DiagThrottle"/> shape with a size-bounded per-address key set. The bound is unconditional (spec #236: the
    /// flood guard has no off switch). Throttle state advances even with no sink wired.</summary>
    private void LogThrottled(LogLevel level, string key, string message)
    {
        if (_flood.LogLines.ShouldEmit(key, out var suppressed))
        {
            Log(level, suppressed > 0 ? $"{message} (+{suppressed} suppressed)" : message);
        }
    }

    /// <summary>Admission after an authenticated m1: the Register must name the handshake's own key and the hosted
    /// network, the record must exist, be unrevoked and hold that key, and the m1's TAI64N stamp must be newer than the last
    /// accepted one for this node (replay). Any refusal aborts the handshake — the socket closes without a byte written —
    /// and is logged with its reason. On acceptance the member (re)binds to this connection, an older live connection of
    /// the node is closed, and m2 carries the <see cref="Registered"/>. Null = refused.</summary>
    private async Task<(Member Member, ControlSession Session)?> OnRegister(ControlSession.Incoming incoming, TcpClient client, string remote, CancellationToken ct)
    {
        var pub = incoming.RemoteStaticPub;
        var keyNodeId = Identity.Display(Identity.Fingerprint(pub));
        var keyHex = pub.ToHex();
        var reg = ControlFraming.Deserialize(incoming.Payload) as Register;

        // The per-client record test, evaluated TWICE: once before the gate and once inside it. An identity can stop
        // being current in between — a join-link re-issue (#197) rotates the node key, a revoke flips the record — and
        // the superseded handshake must then be refused exactly like an unknown key instead of binding a member the
        // other identity would have to share an address with.
        string? RecordRefusal() =>
            _clientLookup(keyNodeId) is not { } rec
                ? "unknown client key — add it via the web ui"
                : rec.Revoked
                    ? $"client revoked ({rec.ClientId})"
                    : !string.Equals(rec.PubKeyHex, keyHex, StringComparison.OrdinalIgnoreCase)
                        ? $"key mismatch for client {rec.ClientId}"
                        : null;

        string? refuse;
        if (reg is null)
        {
            refuse = "m1 payload is not a register frame";
        }
        else if (!string.Equals(reg.NodeIdHex, keyNodeId, StringComparison.Ordinal) || !string.Equals(reg.PubKeyHex, keyHex, StringComparison.Ordinal))
        {
            refuse = "register names another identity than the handshake key";
        }
        else if (reg.Network != NetworkInfo.DefaultNetworkId)
        {
            refuse = $"single-network server — network '{reg.Network}' is not hosted";
        }
        else
        {
            refuse = RecordRefusal();
        }

        bool recordApproved = false; // the record's gateway approval, captured in the validation lock below (#213)
        if (refuse is null)
        {
            lock (_gate) // check-and-advance in one step: two copies of one m1 racing each other cannot both pass
            {
                if ((refuse = RecordRefusal()) is not null)
                {
                    // The identity was rotated or revoked while this handshake was in flight — nothing binds.
                }
                else if (!Tai64N.IsSane(incoming.Timestamp, _time.GetUtcNow().UtcDateTime))
                {
                    refuse = "handshake timestamp too far in the future (client clock more than 5 min ahead)"; // #212: refusing keeps the floor honest — a future stamp must never lock the node out of every later handshake; #433: the wall value rides the server's TimeProvider so the seam owns every clock read in this file
                }
                else if (_lastHandshakeTs.TryGetValue(keyNodeId, out var floor) && !floor.TryAdmit(incoming.Timestamp, Tai64N.MaxFutureSkew))
                {
                    refuse = "replayed or stale handshake (timestamp not newer than the last accepted one)";
                }
                else
                {
                    if (floor is null)
                    {
                        _lastHandshakeTs[keyNodeId] = new Tai64NReplayFloor(incoming.Timestamp); // the node's first accepted stamp; TryAdmit advanced an existing table (#269: the floor never rewinds; #313: an accepted stamp is never admitted again)
                    }

                    _replayFloor?.MarkDirty(keyNodeId); // #637: the admission owes the next flush a write — the disk is never touched on the handshake path

                    recordApproved = _clientLookup(keyNodeId)!.ApprovedGateway; // #213: read the approval in the SAME lock that just validated the record
                }
            }
        }


        if (refuse is not null)
        {
            var refused = new RegistrationRefused(RefusedAddr(client), keyNodeId, reg?.Hostname ?? "", refuse, reg?.Network ?? ""); // read the address BEFORE the abort disposes the socket
            incoming.Abort(); // closes without writing a byte — the client learns nothing about why
            Log(LogLevel.Info, $"tcp: {remote} node={keyNodeId[..8]} refused silently — {refuse}");
            RegistrationRefused?.Invoke(refused);
            return null;
        }

        var net = _net;
        List<PeerEntry> snapshot;
        string assignedIp, displayName, dataToken; string? assignedIpv6; bool isNewMember, wasGateway, gated, persist; Member member; TcpClient? replaced;
        persist = false; // a reused member keeps its address — only a fresh AddMemberLocked can ask for a write-back (#432)
        lock (_gate)
        {
            isNewMember = !net.Members.ContainsKey(reg!.NodeIdHex);
            member = net.Members.TryGetValue(reg.NodeIdHex, out var existing) && existing != null
                ? existing : AddMemberLocked(net, reg, out persist);
            if (!string.IsNullOrEmpty(reg.Hostname))
            {
                member.Hostname = reg.Hostname; // refresh display name on (re)register
            }

            if (isNewMember)
            {
                member.DirectoryName = AssignDirectoryNameLocked(net, member); // first appearance decides the DNS name; stable thereafter
            }

            wasGateway = member.IsGateway;                                              // the effective role may change with the claim AND the approval
            member.GatewayClaimed = reg.Gateway;                                        // verbatim claim (spec AC 7: never trusted alone)
            member.ApprovedGateway = recordApproved;                                    // plan server-admission-hardening #213: effective role = claim && approval
            _traffic?.SetMember(reg.NodeIdHex, present: true, gateway: member.IsGateway); // task 07 mirror: registration is the ONLY place members appear / flip their gateway flag — synchronous under this gate so exit classification can never diverge from what AccountExitTraffic sees on the table
            member.LanAddresses = LanEndpoints.Sanitize(reg.LanAddresses);              // plan lan-direct #178: self-declared LAN endpoints, sanitized (RFC1918 only, cap 8) but with NO gateway gate — every member may declare; absent = pre-lan-direct client
            member.Transport = reg.Transport;                                           // plan tcp-badge #186: store the declared transport verbatim (no sanitizing — a non-"tcp" value can only ever mean "not tcp" downstream); re-registration updates it when the member switches transports
            member.ClientVersion = reg.ClientVersion; // newest build wins across reconnects
            member.DataToken = RandomNumberGenerator.GetBytes(32); // plan tcp-data-transport: fresh per registration — a previous registration's token no longer opens links
            replaced = member.ControlConn is { } old && old != client ? old : null; // an older live connection of this node: its session is superseded
            member.ControlConn = client;   // (re)bind the live control connection
            Touch(member); // the registration IS liveness evidence: a reused member (the #242 race winner) must not carry its pre-rebind stale stamp into the next sweep, or the just-won session would be reaped again one tick later (#433: Touch stamps both liveness stamps)
            member.ControlStream = null;   // bound to the new session below, while we hold the send gate
            member.Session = null;
            CloseUdpSessionLocked(member); // the superseded session's datagram keys stop opening anything right now
            gated = member.SendGate.Wait(0); // take the gate from INSIDE the lock: a broadcast issued after this point queues behind m2 and then rides the new session (a fresh member's gate is always free)
            assignedIp = member.OverlayIp;
            assignedIpv6 = member.OverlayIpv6; // spec #639: the /128 allocated (or lease-reused) alongside the v4 address
            displayName = member.Hostname;
            dataToken = Convert.ToHexString(member.DataToken).ToLowerInvariant();

            snapshot = net.Members.Values.Where(m => m.NodeIdHex != reg.NodeIdHex).Select(ToEntry).ToList();
        }

        // #432: the write-back of a changed address runs OUTSIDE the registry lock, after the member is fully bound:
        // a slow or failing disk must not stall the relay (every frame takes _gate) nor half-register the join. A
        // failed write stays a throttled Warn — the address is already leased in memory and the next join retries it.
        if (persist)
        {
            try
            {
                _persistAssignedIp?.Invoke(reg.NodeIdHex, assignedIp);
            }
            catch (Exception e)
            {
                LogThrottled(LogLevel.Warn, "persist|assigned-ip", $"registration: node={reg.NodeIdHex[..Math.Min(8, reg.NodeIdHex.Length)]} overlay IP {assignedIp} not persisted ({e.GetType().Name}: {e.Message}) — kept in memory, retried at the next join");
            }
        }

        try { replaced?.Dispose(); } catch { /* already gone */ } // its handler sees EOF; it no longer owns the member, so it removes nothing

        ControlSession session;
        try
        {
            if (!gated) // gate acquired INSIDE the try (spec #329 item 1): a cancelled WaitAsync must leave the finally with nothing to release
            {
                await member.SendGate.WaitAsync(ct).ConfigureAwait(false); // an in-flight write to the replaced connection — it fails fast now that the socket is closed
                gated = true;
            }

            var registered = new Registered { AssignedIp = assignedIp, AssignedIpv6 = assignedIpv6, Peers = snapshot, ServerVersion = AppVersion.Current, Subnet = net.Subnet.Cidr, SubnetIpv6 = net.V6.Cidr, DataToken = dataToken, GatewayApproved = reg.Gateway ? member.IsGateway : null }; // plan #213: echo the claim -> effective-role verdict exactly when the client claimed the gateway (null omits the field); spec #461: Update / UpdateSignPublicHex are receive-only — this server never stamps them; spec #639: AssignedIpv6 / SubnetIpv6 ride beside their v4 fields (additive — an old client ignores them)
            session = await incoming.CompleteAsync(ControlFraming.Serialize(registered), established: s =>
            {
                lock (_gate)
                {
                    if (member.ControlConn == client) // not superseded by an even newer registration meanwhile
                    {
                        member.Session = s;
                        member.ControlStream = s; // all server->client writes go through it (we still hold the send gate, so nothing overtakes m2)
                        InstallUdpSessionLocked(member, s); // BEFORE m2 is written: the client's first WhoAmI may land the instant it reads m2
                    }
                }
            }, ct).ConfigureAwait(false); // m2
        }
        finally
        {
            if (gated) // release ONLY a gate we actually hold — never one a cancelled WaitAsync left free (spec #329 item 1)
            {
                member.SendGate.Release();
            }
        }

        if (reg.Gateway && !recordApproved)
        {
            Log(LogLevel.Warn, $"tcp: {remote} node={reg.NodeIdHex[..Math.Min(8, reg.NodeIdHex.Length)]} gateway claim without approval — role stays plain member until approved in the web ui"); // migration (a)'s operator-visible signal (#213)
        }

        // Tell everyone else about the newcomer.
        Broadcast(new PeerJoined { Peer = ToEntry(member) }, except: reg.NodeIdHex);
        if (isNewMember)
        {
            var version = member.ClientVersion ?? "";
            PresenceChanged?.Invoke(new MeshPresence(reg.NodeIdHex, displayName, assignedIp, true, version, NetworkInfo.DefaultNetworkId)); // genuine join only, not reconnects
            RaiseRegistryPresence(true, member);
        }
        if (reg.Gateway || wasGateway)
        {
            GatewayPresenceChanged?.Invoke(); // gateway lifecycle extension point (no in-repo subscriber since dns-two-mode-unification)
        }

        return (member, session);
    }
    /// <summary>Answers a <see cref="RekeyInit"/> (plan per-client-keys "Rekey"). The m1 must authenticate under the server
    /// key, prove the session's OWN node key (a rekey cannot switch identity) and carry a TAI64N stamp newer than the last one
    /// accepted for that node (the same table as the connection handshake, so a rekey m1 cannot be replayed either), and the
    /// session must still be the member's current one; otherwise false (logged) and the caller closes the connection.
    /// Key switch, in this order — nothing is lost in either direction:
    /// <list type="number">
    /// <item>the new udp / link receive keys are installed BEFORE <see cref="RekeyOk"/> goes out (the client switches its
    /// send keys the moment it reads it); the old ones keep opening for <see cref="RekeyGrace"/>;</item>
    /// <item>the new tcp receive key is armed: frames keep opening under the old key until the client's first frame under
    /// the new one;</item>
    /// <item><see cref="RekeyOk"/> is written under the old tcp send key and the send key switched in the same gate hold
    /// (no other frame can slip between them);</item>
    /// <item>the udp / link SEND keys switch when the armed tcp key first opens a frame — the client only seals under the
    /// new keys after reading <see cref="RekeyOk"/>, so it already holds the new receive keys by then (it pings right after
    /// switching).</item>
    /// </list></summary>
    private async Task<bool> OnRekeyAsync(Member member, ControlSession session, RekeyInit init, string remote, CancellationToken ct)
    {
        if (IgnoreRekeys)
        {
            return true; // test seam: swallow it — the client must give up and reconnect
        }

        var shortId = member.NodeIdHex[..Math.Min(8, member.NodeIdHex.Length)];
        // Plan server-admission-hardening #213 AC 3: the per-session rekey budget, taken BEFORE the expensive work (a fresh IK
        // responder pass + three new AEAD instances). A member rekeys on a 5-min cadence; the budget is generous (2/min default)
        // so only genuine spam trips it. Over budget → refuse WITHOUT tearing the session down: the server keeps the session on
        // the current keys (return true, no frame written), unlike the integrity refusals below which close the connection. The
        // client is not left there: a MeshNode that hears no rekey-ok within RekeyTimeout (30 s) fails with rekey-timeout and
        // its supervisor reconnects with a full handshake (spec #318).
        if (!_flood.TryAdmitRekey(member.NodeIdHex))
        {
            LogThrottled(LogLevel.Info, $"k|{member.NodeIdHex}", $"tcp: {remote} node={shortId} rekey attempts over budget — ignored, session kept on current keys");
            return true; // the server keeps the session and sends no rekey-ok; a MeshNode client gives up after RekeyTimeout (rekey-timeout) and reconnects with a full handshake
        }

        ControlSession.RekeyResponder? responder = null;
        string? refuse = null;
        try { responder = ControlSession.AcceptRekey(Convert.FromBase64String(init.M1), _serverKey.Private); }
        catch (Exception e) when (e is FormatException or CryptographicFailure or ArgumentException) { refuse = $"rekey m1 invalid ({e.Message})"; }

        if (responder is not null && !responder.RemoteStaticPub.AsSpan().SequenceEqual(session.RemoteStaticPub))
        {
            refuse = "rekey proves another static key than the session's node";
        }

        UdpSession? udp = null;
        if (refuse is null)
        {
            lock (_gate) // check-and-advance in one step, shared with the connection handshake's replay table
            {
                if (!ReferenceEquals(member.Session, session) || member.Udp is not { } current)
                {
                    refuse = "session superseded";
                }
                else if (!Tai64N.IsSane(responder!.Timestamp, _time.GetUtcNow().UtcDateTime))
                {
                    refuse = "rekey timestamp too far in the future (client clock more than 5 min ahead)"; // #212: same bound as the connection handshake; nothing is installed and the floor never advances (#433: the wall value rides the server's TimeProvider)
                }
                else if (_lastHandshakeTs.TryGetValue(member.NodeIdHex, out var floor) && !floor.TryAdmit(responder!.Timestamp, Tai64N.MaxFutureSkew))
                {
                    refuse = "replayed or stale rekey (timestamp not newer than the last accepted one)";
                }
                else
                {
                    if (floor is null)
                    {
                        _lastHandshakeTs[member.NodeIdHex] = new Tai64NReplayFloor(responder!.Timestamp); // the node's first accepted stamp; TryAdmit advanced an existing table (#269: the floor never rewinds; #313: an accepted stamp is never admitted again)
                    }

                    _replayFloor?.MarkDirty(member.NodeIdHex); // #637: the rekey admission owes the next flush a write, exactly like the handshake's

                    udp = current;
                }
            }
        }

        if (refuse is not null)
        {
            Log(LogLevel.Info, $"tcp: {remote} node={shortId} rekey refused — {refuse}; closing");
            return false;
        }

        var (m2, keys) = responder!.Complete();
        var mine = keys.ForResponder();
        udp!.Udp.InstallReceiveKey(mine.Udp.Recv, RekeyGrace);
        udp.Link.InstallReceiveKey(mine.Link.Recv, RekeyGrace);
        session.ArmReceiveKey(mine.Tcp.Recv, switched: () =>
        {
            udp.Udp.SwitchSendKey(mine.Udp.Send);
            udp.Link.SwitchSendKey(mine.Link.Send);
        });

        bool gateHeld = false;
        try
        {
            await member.SendGate.WaitAsync(ct).ConfigureAwait(false); // spec #329 item 1: acquire INSIDE the try…
            gateHeld = true; // …and record it, so the finally releases only a gate this call actually acquired
            await session.WriteThenSwitchSendKeyAsync(ControlFraming.Frame(new RekeyOk { M2 = Convert.ToBase64String(m2) }), mine.Tcp.Send, ct).ConfigureAwait(false);
        }
        finally
        {
            if (gateHeld) // a cancelled WaitAsync must surface as itself, never as a SemaphoreFullException from a stray Release
            {
                member.SendGate.Release();
            }
        }

        Interlocked.Increment(ref _rekeys);
        _diag?.Invoke($"tcp: {remote} node={shortId} session rekeyed");
        return true;
    }

    /// <summary>Creates the registry entry for a first-time join and reports through <paramref name="persist"/>
    /// whether its address differs from the persisted one: the caller carries that out of the bind hold and writes
    /// the address back OUTSIDE the registry lock (#432) — the disk write is no longer part of the bind, and a
    /// reconnect reusing its persisted address writes nothing.</summary>
    private Member AddMemberLocked(Net net, Register reg, out bool persist)
    {
        var persisted = _clientLookup(reg.NodeIdHex)?.AssignedIp;
        string ip;
        string? ipv6;
        if (persisted is not null && net.Subnet.OffsetOf(persisted) is not null)
        {
            ip = persisted;
            ipv6 = null; // a persisted v4 assignment carries no v6 half (a pre-#639 record) — allocated below unless a lease holds one
        }
        else
        {
            var lease = TakeLeaseLocked(net, reg.NodeIdHex);
            ip = lease?.Ip ?? AllocateIp(net);
            ipv6 = lease?.IpV6; // spec #639: the v6 half rides the same lease window as the v4 address
        }

        ipv6 ??= AllocateV6(net); // spec #639: every member gets a /128 alongside its v4 address — a reused or persisted v4 has no v6 half yet
        net.Leases.Remove(reg.NodeIdHex);                               // active again — no longer a candidate for reuse by someone else
        var m = new Member(reg.NodeIdHex, reg.PubKeyHex, ip, reg.Hostname, reg.Gateway) { OverlayIpv6 = ipv6 };
        Touch(m); // the liveness clock starts fresh at creation (#433) — the stamps carry no wall-clock initializer, Touch is their only writer
        net.Members[reg.NodeIdHex] = m;
        persist = !string.Equals(persisted, ip, StringComparison.Ordinal); // #432: only a changed address is worth a write-back
        return m;
    }

    /// <summary>The effective DNS name for a freshly registered member: the sanitized hostname, or a
    /// <c>name-<nodeId[:6]></c> suffix when another live member already holds it. The DNS zone is a flat namespace,
    /// so collisions must stay resolvable — and the name the management UI shows for a device is exactly the label
    /// that resolves (the caller holds the gate and the new member is already in <c>net.Members</c>, so the collision
    /// scan sees every contender).</summary>
    private static string AssignDirectoryNameLocked(Net net, Member m)
    {
        var d = DnsServer.NormalizeName(m.Hostname);
        if (d.Length == 0)
        {
            d = "node-" + m.NodeIdHex[..8]; // an unnamed device still gets a stable, guessable label
        }

        if (net.Members.Values.Any(x => !ReferenceEquals(x, m) && x.DirectoryName == d))
        {
            var base_ = d.Length > 63 - 7 ? d[..(63 - 7)] : d; // keep the whole result within one DNS label
            d = base_ + "-" + m.NodeIdHex[..6];
        }
        return d;
    }

    private (string Ip, string? IpV6, long Ts)? TakeLeaseLocked(Net net, string nodeIdHex)
    {
        if (!net.Leases.TryGetValue(nodeIdHex, out var lease))
        {
            return null;
        }

        net.Leases.Remove(nodeIdHex); // expired or not, it's consumed either way (caller falls back to a fresh allocation when expired)
        return _time.GetElapsedTime(lease.Ts) <= LeaseTtl ? lease : null; // (#433) monotonic age — a wall-clock step can neither expire a fresh lease early nor keep a stale one alive; spec #639: the lease carries the v6 half beside the v4 address
    }

    /// <summary>A client selected a preferred exit-node gateway. Store the preference — exit routing consults it.</summary>
    private void OnSelectGateway(Member member, SelectGateway sg)
    {
        lock (_gate)
        {
            member.PreferredGatewayNodeId = sg.NodeIdHex;
        }

        _diag?.Invoke($"gateway: {member.NodeIdHex[..Math.Min(8, member.NodeIdHex.Length)]} selected preferred exit-node: {sg.NodeIdHex ?? "(auto)"}");
    }

    // ---- Data plane (UDP): whoami + relay -------------------------------------------

    private async Task UdpLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException e) when (!ct.IsCancellationRequested)
            {
                // Spec #243: a transient socket fault (an interface flap, ICMP backpressure) used to end ALL UDP handling —
                // the WhoAmI answers and the relay for every member. Log it, back off briefly so a persistent error can't
                // spin, go on (the MeshNode.UdpReceiveLoopAsync pattern).
                LogThrottled(LogLevel.Warn, "loop|udp-receive", $"udp: receive failed ({e.SocketErrorCode}: {e.Message}) — loop continues");
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            string? senderIdHex = null; // set once the datagram opened a session — names the fault in the body catch below
            try // spec #243: the whole post-receive body — the host's endpointObserved callback, the WhoAmI send and the relay's synchronous _udp.Send can each throw; one bad datagram must never end the loop
            {
                if (FindUdpSession(r.Buffer, r.RemoteEndPoint) is not { } found) { Interlocked.Increment(ref _udpDropped); continue; } // no live session opens it: a replay, stale/foreign keys or noise — dropped silently, never answered
                var (sender, env) = found;
                senderIdHex = sender.Member.NodeIdHex;
                Interlocked.Increment(ref _udpRx);
                if (!env.SrcId.AsSpan().SequenceEqual(sender.NodeId))
                {
                    Interlocked.Increment(ref _udpDropped); // anti-spoof: a session speaks only for its own node
                    continue;
                }

                _endpointObserved?.Invoke(r.RemoteEndPoint); // plan auto-server-address: the source is the client's dial-able endpoint — only an AUTHENTICATED one (#212: an unauthenticated garbage datagram must not pin the WAN address)

                switch (env.Type)
                {
                    case UdpType.WhoAmI:
                        RecordObserved(sender, r.RemoteEndPoint);
                        await _udp.SendAsync(sender.Tx.Seal(Wire.Encode(UdpType.WhoAmIResp, Array.Empty<byte>(), env.SrcId, Wire.EncodeEndpoint(r.RemoteEndPoint))), r.RemoteEndPoint).ConfigureAwait(false);
                        break;

                    default: // relay any peer-directed frame to its destination, re-sealed under the destination's session (membership check below)
                        if (env.DstId.Length == 16)
                        {
                            RecordObserved(sender, r.RemoteEndPoint); // relaying also reveals the sender's address
                            if (RelayTo(env.DstId, Wire.Encode(env.Type, env.SrcId, env.DstId, env.Body.Span)))
                            {
                                Interlocked.Increment(ref _udpRelayed);
                                AccountExitTraffic(env.SrcId, env.DstId, r.Buffer.Length); // the sender's sealed datagram as received — the same bytes as before the session plane
                                _traffic?.Tap(env.SrcId, env.DstId, r.Buffer.Length); // task 07 additive ledger tap — allocation-free (Interlocked/volatile only), runs AFTER RelayTo like the adjacent accounting call, never spanning it
                            }
                            else { Interlocked.Increment(ref _udpDropped); } // counted, not logged per frame — the minute `dropped=` heartbeat shows it
                        }

                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; } // teardown in flight — end the loop cleanly
            catch (ObjectDisposedException) { break; } // the socket was disposed — the receive above exits the same way next iteration
            catch (Exception e)
            {
                // Body faults stay visible through this log line — the _udpDropped-adjacent visibility (spec #243); the drop counters stay as they are.
                // The line claims no drop outcome: a fault after a SUCCESSFUL RelayTo (AccountExitTraffic / the traffic tap) did not drop that frame.
                LogThrottled(LogLevel.Warn, senderIdHex is null ? "loop|udp-body" : $"loop|udp-body|{senderIdHex[..Math.Min(8, senderIdHex.Length)]}", $"udp: datagram handler faulted ({e.GetType().Name}: {e.Message}) — loop continues");
            }
        }
    }

    /// <summary>The live session a received datagram is sealed under, with its opened envelope; null when none opens it.
    /// Hot path: the session last seen at this source endpoint (one AEAD open). Miss (new NAT mapping, first datagram, a
    /// roamed client): trial over the ACTIVE sessions only, newest first, and a hit re-points the endpoint at its session.
    /// A replay fails its session's window here exactly like a wrong key fails the tag.</summary>
    private (UdpSession Session, Wire.Parsed Env)? FindUdpSession(byte[] datagram, IPEndPoint from)
    {
        _udpByEndpoint.TryGetValue(from, out var hot);
        if (hot is not null && hot.TryOpen(datagram, out var env))
        {
            return (hot, env); // the honest data path: one free open on the hot mapping — no bucket consulted (plan #213)
        }

        // Plan server-admission-hardening #213 AC 4 (miss path only): an unmapped source forces up to one AEAD open per active
        // session, and a flooder rotates the source port every packet — so the budget is keyed per SOURCE ADDRESS and taken
        // BEFORE the trial loop. Over budget: drop the datagram, never answer, count it guarded.
        if (!_flood.TryAdmitUdpTrial(from.Address))
        {
            return null;
        }

        foreach (var candidate in Volatile.Read(ref _activeUdp))
        {
            if (!ReferenceEquals(candidate, hot) && candidate.TryOpen(datagram, out env))
            {
                _udpByEndpoint[from] = candidate;
                if (candidate.IsClosed)
                {
                    _udpByEndpoint.TryRemove(new KeyValuePair<IPEndPoint, UdpSession>(from, candidate)); // closed while we mapped it: a removed session's lookups must miss
                }

                return (candidate, env);
            }
        }

        return null;
    }

    /// <summary>Binds a member's new session's datagram ciphers (caller holds <see cref="_gate"/>): any previous one is closed
    /// first, and the new one heads the trial order (newest first).</summary>
    private void InstallUdpSessionLocked(Member member, ControlSession session)
    {
        CloseUdpSessionLocked(member);
        var udp = new UdpSession(member, session.LocalKeys);
        member.Udp = udp;
        _activeUdp = [udp, .. _activeUdp];
    }

    /// <summary>Closes a member's datagram session (caller holds <see cref="_gate"/>): re-registration, control EOF, eviction,
    /// revoke, shutdown. Its endpoint mappings go too, so a datagram under the removed keys misses every lookup, and a data-link
    /// bound to it is unbound and closed (its keys died with the session).</summary>
    private void CloseUdpSessionLocked(Member member)
    {
        if (member.Udp is not { } udp)
        {
            return;
        }

        member.Udp = null;
        udp.Close();
        if (member.DataLink is { } link && ReferenceEquals(link.Session, udp))
        {
            member.DataLink = null;
            link.Close();
        }

        _activeUdp = [.. _activeUdp.Where(x => !ReferenceEquals(x, udp))];
        foreach (var kv in _udpByEndpoint)
        {
            if (ReferenceEquals(kv.Value, udp))
            {
                _udpByEndpoint.TryRemove(kv);
            }
        }
    }

    /// <summary>Relay one envelope to its destination member, re-sealed under the destination's session. Frames for
    /// non-members (or members without a live session or a reachable transport) are dropped, not forwarded: the envelope
    /// names only node ids, so enforcement has to happen here from the membership table. The end-to-end peer payload
    /// inside the envelope is untouched — the server cannot read it.</summary>
    private bool RelayTo(byte[] dstId, byte[] envelope)
    {
        Member? target;
        lock (_gate)
        {
            _net.Members.TryGetValue(Identity.Display(dstId), out target);
        }

        return target is not null && Deliver(target, envelope); // unknown destination -> drop
    }

    /// <summary>Transport-aware delivery (plan tcp-data-transport): hands the envelope to the member's data-link when one is
    /// bound, sealed under its session's link-s2c key (next seq — plan per-client-keys; enqueue never blocks), else sends it
    /// as UDP to its observed endpoint sealed under the session's udp-s2c key, else drops.</summary>
    private bool Deliver(Member target, byte[] envelope)
    {
        if (target.DataLink is { } link && !link.Session.IsClosed && link.TryEnqueue(link.Session.LinkTx.Seal(envelope)))
        {
            return true;
        }

        if (target.Udp is not { } session || target.ObservedUdp is not { } ep)
        {
            return false; // no live session (between registrations / removed) or no known transport -> drop
        }

        _udp.Send(session.Tx.Seal(envelope), ep);
        return true;
    }

    // ---- Data plane (TCP data-links, plan tcp-data-transport) -------------------------

    /// <summary>Validates a <see cref="DataLinkHello"/> that opened under <paramref name="session"/>'s link-c2s key: the
    /// session must still be its member's current one, and the hello must name that member and carry this registration's
    /// <see cref="Registered.DataToken"/> (constant-time) — another node's token, or an older registration's, is refused.
    /// Replies <see cref="DataLinkAccepted"/> sealed under the session's link-s2c key. Null = refused (the caller closes
    /// without writing anything).</summary>
    private async Task<UdpSession?> AcceptDataLinkAsync(UdpSession session, DataLinkHello hello, Stream raw, string remote, CancellationToken ct)
    {
        var member = session.Member;
        var shortId = member.NodeIdHex[..Math.Min(8, member.NodeIdHex.Length)];
        byte[]? expected; bool current;
        lock (_gate)
        {
            current = ReferenceEquals(member.Udp, session) && _net.Members.TryGetValue(member.NodeIdHex, out var cur) && ReferenceEquals(cur, member);
            expected = member.DataToken;
        }

        byte[] provided;
        try { provided = Convert.FromHexString(hello.Token ?? ""); }
        catch (FormatException) { provided = []; }

        if (!current || expected is null || hello.NodeIdHex != member.NodeIdHex || !CryptographicOperations.FixedTimeEquals(expected, provided))
        {
            _diag?.Invoke($"data-link: {remote} node={shortId} refused — {(!current ? "session no longer current" : "token mismatch")}");
            return null;
        }

        await raw.WriteAsync(DataLinkFraming.SealOpening(session.LinkTx, new DataLinkAccepted()), ct).ConfigureAwait(false); // before the link's writer exists: nothing else writes this socket yet
        return session;
    }
    /// <summary>Runs an accepted data-link: binds it to the member and its session (replacing and closing any previous link),
    /// then reads <see cref="DataLinkFraming"/> frames off the RAW socket, opens them under the session's link-c2s key and
    /// relays them exactly like the UDP default branch. Frames that do not open, and frames whose srcId is not the bound node
    /// (anti-spoof), are dropped; WhoAmI is meaningless here and ignored.</summary>
    private async Task DataLinkLoopAsync(UdpSession session, TcpClient client, string remote, CancellationToken ct)
    {
        var member = session.Member;
        var raw = client.GetStream();
        var link = new DataLink(session, client, raw, () => { Interlocked.Increment(ref _linkQueueDropped); Interlocked.Increment(ref _linkDropped); }); // #631: a send-queue eviction is its own stage; the sum keeps dropped= whole
        DataLink? old = null; bool bound = false;
        lock (_gate)
        {
            if (_net.Members.TryGetValue(member.NodeIdHex, out var cur) && ReferenceEquals(cur, member) && ReferenceEquals(member.Udp, session))
            {
                bound = true;
                old = member.DataLink;
                member.DataLink = link;
                member.ObservedUdp = null; // a tcp node is reached over its link — never report a stale UDP endpoint for it
            }
        }
        old?.Close();
        if (!bound)
        {
            link.Close(); // removed or re-registered between hello and bind
            return;
        }

        _diag?.Invoke($"data-link: {remote} bound to node={member.NodeIdHex[..Math.Min(8, member.NodeIdHex.Length)]}{(old is not null ? " (replaced previous link)" : "")}");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await DataLinkFraming.ReadAsync(raw, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    break; // clean EOF
                }

                Touch(member); // link traffic proves liveness like control frames do (#433)
                if (!session.TryOpenLink(frame, out var env)) // the bound session's link key — no trial on a link
                {
                    Interlocked.Increment(ref _linkOpenFailed); // #631: a stale rekey generation, a replay or a closed session — the server's receive/drain stage
                    Interlocked.Increment(ref _linkDropped);
                    continue;
                }

                Interlocked.Increment(ref _linkRx);
                if (Identity.Display(env.SrcId) != member.NodeIdHex)
                {
                    Interlocked.Increment(ref _linkSpoofed); // #631: anti-spoof — a link speaks only for its bound node
                    Interlocked.Increment(ref _linkDropped);
                    continue;
                }

                if (env.Type == UdpType.WhoAmI || env.DstId.Length != 16)
                {
                    continue; // no UDP endpoint to report over a TCP link
                }

                if (RelayTo(env.DstId, Wire.Encode(env.Type, env.SrcId, env.DstId, env.Body.Span)))
                {
                    Interlocked.Increment(ref _linkRelayed);
                    AccountExitTraffic(env.SrcId, env.DstId, frame.Length);
                    _traffic?.Tap(env.SrcId, env.DstId, frame.Length); // task 07 additive ledger tap — same attribution as the UDP path; allocation-free, after RelayTo, never spanning it
                }
                else
                {
                    Interlocked.Increment(ref _linkRelayFailed); // #631: no route / session closed / the destination's own link down at relay time
                    Interlocked.Increment(ref _linkDropped);
                } // counted, not logged per frame — the minute `dropped=` heartbeat shows it
            }
        }
        catch (InvalidDataException e) { _diag?.Invoke($"data-link: {remote} protocol error — {e.Message}"); }
        catch (IOException) { /* reset, or closed by a replacement link / member removal */ }
        catch (ObjectDisposedException) { /* closed out-of-band */ }
        catch (OperationCanceledException) { /* server shutting down */ }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(member.DataLink, link))
                {
                    member.DataLink = null; // only the CURRENT link unbinds — a replacement keeps its binding
                }
            }
            link.Close();
        }
    }

    internal void AccountExitTraffic(byte[] srcId, byte[] dstId, int bytes) // spec #329 item 2: also the seam the concurrent-accounting test drives directly; production calls it from both relay paths
    {
        Member? src, dst;
        lock (_gate)
        {
            _net.Members.TryGetValue(Identity.Display(srcId), out src);
            _net.Members.TryGetValue(Identity.Display(dstId), out dst);
        }
        if (src is null || dst is null)
        {
            return;
        }

        lock (_exitTrafficGate) // GetOrAdd + re-write is a read-modify-write: concurrent relays toward the SAME exit key (the UDP loop vs a member's data-link loop) must not interleave it and lose counts (spec #329 item 2)
        {
            if (dst.IsGateway)
            {
                var key = $"{src.NodeIdHex}:{dst.NodeIdHex}";
                var t = _exitTraffic.GetOrAdd(key, _ => new ExitTrafficCounters(0, 0));
                _exitTraffic[key] = t with { TxBytes = t.TxBytes + bytes };
            }

            if (src.IsGateway)
            {
                var key = $"{dst.NodeIdHex}:{src.NodeIdHex}";
                var t = _exitTraffic.GetOrAdd(key, _ => new ExitTrafficCounters(0, 0));
                _exitTraffic[key] = t with { RxBytes = t.RxBytes + bytes };
            }
        }
    }

    /// <summary>Record a node's observed public UDP endpoint — where the relay delivers frames addressed to it (and what the
    /// dashboard shows). Only an authenticated datagram of the node's CURRENT session moves it (anti-spoof: no other node can
    /// redirect its traffic). Peers never learn it: the data plane is relay-only, so nothing is re-broadcast.</summary>
    private void RecordObserved(UdpSession sender, IPEndPoint ep)
    {
        lock (_gate)
        {
            if (ReferenceEquals(sender.Member.Udp, sender))
            {
                sender.Member.ObservedUdp = ep;
            }
        }
    }

    // ---- helpers ---------------------------------------------------------------------

    private string AllocateIp(Net net)
    {
        if (net.NextHost + 1 >= net.Subnet.Hosts)
        {
            throw new InvalidOperationException($"overlay subnet {net.Subnet.Cidr} is exhausted");
        }

        net.NextHost++;
        return net.Subnet.IpAt(net.NextHost);
    }

    /// <summary>Spec #639: the v6 twin of <see cref="AllocateIp"/> — a /128 from the network's random UULA /48,
    /// sequentially in the subnet's low-order 32 bits (the first joiner gets base+1, exactly like the v4 sequence).</summary>
    private string AllocateV6(Net net)
    {
        if (net.NextV6Host >= uint.MaxValue - 1)
        {
            throw new InvalidOperationException($"overlay IPv6 subnet {net.V6.Cidr} is exhausted");
        }

        net.NextV6Host++;
        return net.V6.IpAt(net.NextV6Host);
    }

    private PeerEntry ToEntry(Member m) => new()
    {
        NodeIdHex = m.NodeIdHex,
        PubKeyHex = m.PubKeyHex,
        OverlayIp = m.OverlayIp,
        OverlayIpv6 = m.OverlayIpv6,                                                        // spec #639: the member's /128 overlay IPv6 rides the directory entry (omitted when the network is v4-only)
        Hostname = m.Hostname ?? "",
        Gateway = m.IsGateway,
        LanAddresses = m.LanAddresses is { Count: > 0 } a ? [.. a] : null,               // plan lan-direct #178: the sanitized LAN endpoint claims ride the directory; omitted when none — presence is the direct-capability marker
        Transport = m.Transport,                                                          // plan tcp-badge #186: the declared transport echoes verbatim (WhenWritingNull keeps absent = udp for old members and udp registrants)
        ClientVersion = m.ClientVersion,
    };

    private static string RefusedAddr(TcpClient c) => c.Client.RemoteEndPoint is IPEndPoint ep ? $"{ep.Address}:{ep.Port}" : "unknown";

    private static string FromEp(IPEndPoint ep) => $"{ep.Address}:{ep.Port}";

    /// <summary>Broadcast one directory message to every connected member (optionally skipping one).</summary>
    private void Broadcast(ControlMessage msg, string? except)
    {
        List<Member> targets;
        lock (_gate)
        {
            targets = _net.Members.Values.Where(m => m.NodeIdHex != except && m.ControlConn is not null).ToList();
        }

        foreach (var t in targets)
        {
            _ = SafeSendAsync(t, msg);
        }
    }

    private static async Task SafeSendAsync(Member target, ControlMessage msg)
    {
        try
        {
            // Gate FIRST, then read the stream: a registration in flight holds the gate until its session is bound, so a
            // broadcast issued meanwhile waits for m2 and then rides the new session instead of being skipped.
            await target.SendGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var stream = target.ControlStream; // may be replaced by a re-registration; the gate keeps frames atomic per member either way
                if (stream is null || target.ControlConn?.Connected != true)
                {
                    return;
                }

                await ControlFraming.WriteAsync(stream, msg, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                target.SendGate.Release();
            }
        }
        catch { /* peer vanished; cleanup happens on its read loop */ }
    }

    /// <summary>Writes one control frame to a member's stream under the member's send gate — broadcasts, registration
    /// replies and pongs run on different threads and would otherwise interleave length-prefixed JSON.</summary>
    private static async Task SendOnGateAsync(Member m, Stream stream, ControlMessage msg, CancellationToken ct)
    {
        bool gateHeld = false;
        try
        {
            await m.SendGate.WaitAsync(ct).ConfigureAwait(false); // spec #329 item 1: acquire inside the try and record the hold…
            gateHeld = true;
            await ControlFraming.WriteAsync(stream, msg, ct).ConfigureAwait(false);
        }
        finally
        {
            if (gateHeld) // …so a cancelled WaitAsync never releases a gate it never took
            {
                m.SendGate.Release();
            }
        }
    }

    /// <summary>Drops members whose control heartbeat went silent (a blackholed NAT never delivers a FIN, so the
    /// read loop would hang forever otherwise). Eviction reuses the normal departure path: directory update + event.
    /// The evicted member's control connection is CLOSED too — without that its HandleControlAsync keeps running with
    /// <c>self</c> still bound and answers pings on a session that no longer exists, so a client whose reverse path
    /// still works never notices the eviction (its liveness clock stays fresh on zombie Pongs) and sits "connected"
    /// but invisible until something hard-fails the socket — in practice only a server restart. Closing turns every
    /// reap into an immediate EOF: the client's supervisor reconnects and re-registers instead.</summary>
    private async Task PresenceReaperAsync(CancellationToken ct)
    {
        var period = TimeSpan.FromMilliseconds(Math.Max(200, _presenceTimeout.TotalMilliseconds / 3)); // tests shrink the timeout; production stays at a calm ~15 s sweep
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(period, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }

            try // spec #243: nothing but cancellation/dispose may end the reaper — a sweep-level fault (the registry walk, anything below) is logged and the next sweep goes on
            {
                List<(string Id, Member Snap, TcpClient? Conn)> stale = [];
                lock (_gate)
                {
                    stale.AddRange(_net.Members.Values.Where(m => _time.GetElapsedTime(m.LastSeenTs) > _presenceTimeout).Select(m => (m.NodeIdHex, m, m.ControlConn))); // (#433) monotonic elapsed time — a wall-clock step neither mass-evicts a pinging fleet (forward) nor freezes the sweep (backward)
                }

                foreach (var (id, snap, conn) in stale)
                {
                    try // spec #243: guard EACH member's eviction — RemoveMember dispatches Broadcast / PresenceChanged / RaiseRegistryPresence synchronously on this thread, and ONE throwing subscriber must not skip the remaining stale members of this sweep nor kill the reaper
                    {
                        // Evict ONLY the very registration captured in the snapshot: one that re-registered after the snapshot
                        // owns a fresh entry and socket the sweep must not touch (#242 — remove-by-id TOCTOU).
                        if (!RemoveMember(id, snap, conn)) // directory update + events — only when this snapshot still owns the entry
                        {
                            // Spec #243: the post-decision _diag lines sit OUTSIDE the guarded decision — a throwing diag host
                            // must not relabel a skipped sweep or a COMPLETED eviction as an "eviction faulted" Warn.
                            try { _diag?.Invoke($"presence: node={id[..Math.Min(8, id.Length)]} sweep skipped — id no longer holds the snapshotted registration (re-registered or already gone)"); } // the fresh session's own re-registration closed the superseded socket
                            catch { /* a diag fault is not an eviction fault */ }
                            continue;
                        }

                        try { conn?.Dispose(); } catch { /* already gone */ } // force the evicted client to observe EOF and re-register — see summary above
                        try { _diag?.Invoke($"presence: node={id[..Math.Min(8, id.Length)]} silent for over {_presenceTimeout.TotalSeconds:0}s — evicted, control connection closed"); }
                        catch { /* a diag fault is not an eviction fault — the eviction already succeeded (spec #243) */ }
                    }
                    catch (Exception e)
                    {
                        LogThrottled(LogLevel.Warn, $"loop|reaper|{id[..Math.Min(8, id.Length)]}", $"presence: node={id[..Math.Min(8, id.Length)]} eviction faulted ({e.GetType().Name}: {e.Message}) — sweep continues");
                    }
                }
            }
            catch (Exception e)
            {
                LogThrottled(LogLevel.Warn, "loop|reaper", $"presence: sweep faulted ({e.GetType().Name}: {e.Message}) — next sweep continues");
            }
        }
    }

    private void RemoveMember(string nodeIdHex) => RemoveMember(nodeIdHex, expected: null, snapshottedConn: null);

    /// <summary>Removes a member and runs its departure path (directory update, PeerLeft broadcast, events) — but only
    /// when the registry still holds THIS registration. A presence-reaper snapshot races a re-registration (#242):
    /// re-registration REUSES the same Member object and rebinds its control connection, so the stale sweep may only
    /// evict when the member under this id is still the snapshotted object AND still carries the snapshotted
    /// connection (mirror of the read-loop finally guard). A sweep that lost the race removes nothing: no directory
    /// update, no events, no socket close — the fresh session keeps its registry entry and its socket.</summary>
    private bool RemoveMember(string nodeIdHex, Member? expected, TcpClient? snapshottedConn)
    {
        string? overlayIp = null; string? overlayIpv6 = null; string hostname = ""; bool removedAny = false; Member? gone = null;
        lock (_gate)
        {
            if ((removedAny = _net.Members.TryGetValue(nodeIdHex, out var m)
                    && (expected is null || (ReferenceEquals(m, expected) && m!.ControlConn == snapshottedConn)) // no expectation: unconditional (leave / revoke paths); with one: this registration only, conn rebound included (#242)
                    && _net.Members.Remove(nodeIdHex, out m)))
            {
                gone = m;
                overlayIp = m!.OverlayIp; overlayIpv6 = m.OverlayIpv6; hostname = m.Hostname ?? "";
                CloseUdpSessionLocked(m); // control EOF / eviction / revoke: UDP lookups for this session miss from now on
                _net.Leases[nodeIdHex] = (overlayIp, overlayIpv6, _time.GetTimestamp()); // lease the address(es) for a quick reconnect (#433: monotonic stamp — TakeLeaseLocked ages it on the same provider; spec #639: the v6 half rides the same lease)
                _traffic?.SetMember(nodeIdHex, present: false, gateway: false); // task 07 mirror: departure clears exit classification under the same gate (pending byte counters survive until TakeDelta)
            }
        }

        if (!removedAny || gone is null)
        {
            return false; // already gone (e.g. a re-registering peer's stale connection closing) or the id now holds a fresher registration (#242)
        }

        CloseDataLink(gone);

        Broadcast(new PeerLeft { NodeIdHex = nodeIdHex }, except: null);
        PresenceChanged?.Invoke(new MeshPresence(nodeIdHex, hostname, overlayIp, false, "", NetworkInfo.DefaultNetworkId));
        RaiseRegistryPresence(false, gone);
        if (gone.IsGateway)
        {
            GatewayPresenceChanged?.Invoke(); // gateway lifecycle extension point (no in-repo subscriber since dns-two-mode-unification)
        }

        return true;
    }

    /// <summary>Unbinds and closes a member's data-link, if any (removal, eviction, shutdown).</summary>
    private void CloseDataLink(Member m)
    {
        DataLink? link;
        lock (_gate)
        {
            link = m.DataLink;
            m.DataLink = null;
        }
        link?.Close();
    }

    /// <summary>Sends one control message to every connected member (optionally skipping one).</summary>
    public void SendToAll(ControlMessage msg, string? except = null) => Broadcast(msg, except);

    /// <summary>Force-remove a live member (client revocation, plan SPLIT T2): the normal departure path (lease,
    /// PeerLeft, presence events) plus an immediate close of the control connection, so the evicted device observes
    /// EOF now instead of at its next send. False when the node id has no live session.</summary>
    public bool EvictMember(string nodeIdHex)
    {
        TcpClient? conn;
        lock (_gate)
        {
            conn = _net.Members.TryGetValue(nodeIdHex, out var m) ? m.ControlConn : null;
        }
        if (conn is null)
        {
            return false;
        }

        RemoveMember(nodeIdHex);
        try { conn.Dispose(); } catch { /* already gone */ }
        return true;
    }

    // ---- INetworkRegistry / IDeviceDirectory (management plane) ---------------------------

    public IReadOnlyList<DeviceStatus> GetDevices()
    {
        lock (_gate)
        {
            return [.. _net.Members.Values.Select(ToStatus)];
        }
    }

    public bool TryResolve(string deviceName, out string? overlayIp)
    {
        var name = DnsServer.NormalizeName(deviceName); // queries may carry raw casing/dots; stored names are already normalized
        lock (_gate)
        {
            foreach (var m in _net.Members.Values)
            {
                if (m.DirectoryName == name)
                { overlayIp = m.OverlayIp; return true; } // only registered members resolve: offline == NXDOMAIN by construction
            }
        }

        overlayIp = null;
        return false;
    }

    /// <summary>Spec #639: the v6 twin of <see cref="TryResolve"/> — the same member walk against the /128 overlay
    /// IPv6. True with a null address when the member exists but carries no v6 half (a v4-only network): the resolver
    /// answers NODATA for the AAAA lookup, never NXDOMAIN for a name that does resolve over v4.</summary>
    public bool TryResolveIpv6(string deviceName, out string? overlayIpv6)
    {
        var name = DnsServer.NormalizeName(deviceName);
        lock (_gate)
        {
            foreach (var m in _net.Members.Values)
            {
                if (m.DirectoryName == name)
                { overlayIpv6 = m.OverlayIpv6; return true; }
            }
        }

        overlayIpv6 = null;
        return false;
    }

    /// <summary>Applies a device-record gateway-approval change to the LIVE session (plan server-admission-hardening
    /// #213, spec "live (directory bump)"): flips the approval half of the effective role, mirrors the traffic ledger,
    /// and re-broadcasts the member's directory entry (the re-registration update shape every member already handles) so
    /// <c>PeerEntry.Gateway</c> — and with it every receiver's <c>InboundSourcePolicy</c> — flips without a reconnect.
    /// GatewayPresenceChanged fires on a real transition. False when the member is not live (offline records pick the
    /// value at their next registration).</summary>
    public bool UpdateGatewayApproval(string nodeIdHex, bool approved)
    {
        Member? member;
        var changed = false;
        lock (_gate)
        {
            if (!_net.Members.TryGetValue(nodeIdHex, out member))
            {
                return false;
            }

            if (member.ApprovedGateway != approved)
            {
                member.ApprovedGateway = approved;
                _traffic?.SetMember(nodeIdHex, present: true, gateway: member.IsGateway); // keep the exit-classification mirror exact
                changed = true;
            }
        }

        if (changed)
        {
            Broadcast(new PeerJoined { Peer = ToEntry(member!) }, except: null); // everyone, self included: the effective role moved for the whole directory
            GatewayPresenceChanged?.Invoke();
        }

        return true;
    }

    private DeviceStatus ToStatus(Member m) => new(
        m.NodeIdHex, m.DirectoryName.Length > 0 ? m.DirectoryName : m.Hostname ?? "", m.OverlayIp,
        Online: _time.GetElapsedTime(m.LastSeenTs) <= _presenceTimeout, // (#433) the same monotonic measurement the reaper uses — the flag and the eviction can never disagree across a clock step
        LastSeenUtc: m.LastSeenUtc, // display-only wall stamp (#433): it may jump with a clock step; no decision reads it
        Gateway: m.IsGateway,
        GatewayClaimed: m.GatewayClaimed, // display-only: the UI must see an unapproved claim to offer the toggle (#213)
        ClientVersion: m.ClientVersion ?? "",
        Transport: m.DataLink is null ? "udp" : "tcp",
        OverlayIpv6: m.OverlayIpv6); // spec #639: the /128 overlay IPv6 beside the v4 address (null on a v4-only network)

    private void RaiseRegistryPresence(bool joined, Member m)
    {
        Action<DeviceEvent>? handlers;
        lock (_gate)
        {
            handlers = _registryPresence;
        }

        handlers?.Invoke(new DeviceEvent(joined, m.NodeIdHex, m.DirectoryName.Length > 0 ? m.DirectoryName : m.Hostname ?? "", m.OverlayIp)); // outside the gate: subscribers may call back into us
    }

    event Action<DeviceEvent>? INetworkRegistry.PresenceChanged
    {
        add
        {
            lock (_gate)
            {
                _registryPresence += value;
            }
        }
        remove
        {
            lock (_gate)
            {
                _registryPresence -= value;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _tcp.Stop();

        // #637: await the throttle loop first — it exits promptly under cancellation (its delay throws, or the pass
        // in flight finishes) — so the shutdown flush below is truly the LAST word on disk: no older tick snapshot
        // can land after it. (Deliberately before the member closes below: flushing after them risks a hang that
        // TimeoutStopSec's SIGKILL would turn into flushing nothing.)
        if (_replayFlushLoop is { } flushLoop)
        {
            try { await flushLoop; } catch (Exception) { /* a flush failure must not strand the rest of the shutdown */ }
        }

        // #637: the clean shutdown flush. Admissions still in flight between this flush and the member closes below
        // mark dirty too late: they ride the documented crash-window residual (lost to a later crash), exactly like
        // an un-flushed tick — the window does not fully close at the exit.
        FlushReplayFloor();

        // Close live control connections so nodes observe EOF immediately and reconnect elsewhere instead of waiting out a dead link.
        List<Member> members;
        lock (_gate)
        {
            members = [.. _net.Members.Values];
            _net.Members.Clear();
            foreach (var m in members)
            {
                CloseUdpSessionLocked(m);
            }
        }
        foreach (var m in members)
        {
            try { m.ControlConn?.Dispose(); } catch { /* already gone */ }
            CloseDataLink(m);
        }

        _udp.Dispose();
    }
}

/// <summary>Flat, serializable projection of one member for the management plane (web UI, tests). A raw server view —
/// the liveness-evaluated form is <see cref="DeviceStatus"/>. <c>Transport</c> (plan
/// tcp-data-transport) is the member's effective data-plane transport: "tcp" while a data-link is bound, else "udp".</summary>
public sealed record MemberSnapshot(string NodeIdHex, string Name, string OverlayIp, DateTime LastSeenUtc, string? ObservedUdp, bool Gateway, string ClientVersion, string Transport = "udp", bool GatewayClaimed = false, string? OverlayIpv6 = null); // GatewayClaimed: the raw registration claim beside the effective flag (plan #213); OverlayIpv6: spec #639 — the member's /128 overlay IPv6, null while the network is v4-only
