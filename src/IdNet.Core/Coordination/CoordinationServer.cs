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
    internal sealed class Net(HostedNetwork info)
    {
        public readonly OverlaySubnet Subnet = OverlaySubnet.Parse(info.Subnet); // validated at boot: a bad CIDR fails fast, not mid-allocation
        public readonly Ipv6Subnet V6 = Ipv6Subnet.Parse(info.Ipv6Subnet); // spec #639: the network's random UULA /48 — validated at boot like the v4 CIDR
        public readonly Dictionary<string, Member> Members = new();   // nodeIdHex -> member
        public readonly Dictionary<string, (string Ip, string? IpV6, long Ts)> Leases = new(); // short-lived IP leases for quick reconnects — Ts is a monotonic timestamp on the server's TimeProvider (#433): lease age is elapsed time, never a wall-clock subtraction. IpV6 (spec #639) rides the same lease window.
        public uint NextHost; // 1-based counter into the subnet (first joiner gets base+1)
        public uint NextV6Host; // spec #639: the same 1-based counter inside the /48's low-order bits (first joiner gets base+1)
    }

    // #641: the shared state — the registry + Gate lock, the UDP-plane session views, the relay counters, the
    // admission/replay state, the clock, the host-wired config and the event-raise seams — lives on the ServerContext
    // (MeshNodeContext pattern); the collaborators reference it plus their ctor collaborators/seams, never the façade
    // back. The scan-pinned clock declarations (_firstFrameTimeout/_presenceTimeout), the TCP listener, the shutdown
    // token, the always-on log sink and the replay-flush loop task stay here.
    private readonly ServerContext _ctx;
    private readonly RegistryGate _registry; // #641: the registry-mutations collaborator — first-join entry creation, directory name, lease/allocator, UDP-session view install/close, gateway selection, directory entry; the façade keeps the departure orchestrator, the reaper and the management plane
    private readonly UdpRelay _udpRelay; // #641: the UDP-relay collaborator — the datagram loop, the session lookup, the relay re-seal, the observed-endpoint record and the exit-byte accounting; the data-link server reaches the relay through it
    private readonly DataLinkServer _dataLinks; // #641: the TCP data-link plane collaborator — the hello validation and the accepted-link read loop, with the DataLink send-queue type; the control handler reaches the plane through it
    private readonly ControlConnectionHandler _control; // #641: the control-plane connection handler — the first-frame read, the data-link hello trial, registration admission, the sealed-session loop and the in-session rekey; the façade keeps the accept loop and the departure orchestrator
    private Task? _replayFlushLoop; // #637: the throttle loop's task — DisposeAsync awaits it before the final flush, so the shutdown snapshot is the last word on disk
    private readonly TimeSpan _presenceTimeout; // members silent longer than this are evicted by the reaper
    private readonly TcpListener _tcp;
    private readonly Action<LogLevel, string>? _log; // ALWAYS-ON leveled channel for per-connection lifecycle + handler faults: visible even when debug lines are filtered out. The 2026-10-20 incident (register accepted but never answered) left zero forensic trail because every line was verbose-gated — null in tests that don't inject one
    private readonly TimeSpan _firstFrameTimeout; // bound on ONLY the first control-frame read of a connection: a client that accepts TCP and then sends nothing must not hold an open socket forever (same incident). Later reads stay unbounded, non-positive = no bound (opt-out)
    private CancellationTokenSource _cts = new();

    public sealed record ExitTrafficCounters(long TxBytes, long RxBytes);

    public IReadOnlyDictionary<string, ExitTrafficStats> GetExitTrafficForClient(string nodeIdHex)
    {
        var result = new Dictionary<string, ExitTrafficStats>();
        foreach (var kvp in _ctx.ExitTraffic)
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

    // Registry state (#641): the Gate lock + the registry-presence handlers moved to the ServerContext (_ctx.Gate /
    // _ctx.RegistryPresence) — the registry mutations' atomicity w.r.t. broadcasts is unchanged, the lock is the same
    // instance, just homed with the state it guards.

    public int TcpPort { get; private set; }
    public int UdpPort => ((IPEndPoint)_ctx.Udp.Client.LocalEndPoint!).Port;

    /// <summary>Frames relayed over UDP since start — the heartbeat's <c>relayed=</c> counter (tests).</summary>
    internal long UdpRelayedCount => Interlocked.Read(ref _ctx.UdpRelayed);

    /// <summary>Data-link drops since start — the heartbeat's <c>dropped=</c> counter and the #213 byte-bound seam:
    /// the SUM of the four stage counters below (#631).</summary>
    internal long LinkDroppedCount => Interlocked.Read(ref _ctx.LinkDropped);

    /// <summary>#631 stage attribution: data-link frames that failed to OPEN under the member's live session keys
    /// (a stale rekey generation, a replay, or a closed session) — the server's receive/drain stage.</summary>
    internal long LinkOpenFailedCount => Interlocked.Read(ref _ctx.LinkOpenFailed);

    /// <summary>#631 stage attribution: data-link frames dropped by the anti-spoof check (a link speaks only for its bound node).</summary>
    internal long LinkSpoofedCount => Interlocked.Read(ref _ctx.LinkSpoofed);

    /// <summary>#631 stage attribution: data-link frames evicted from a member's relay send queue (drop-oldest, by
    /// count or by the #213 byte budget) — the server's send-queue stage.</summary>
    internal long LinkQueueDroppedCount => Interlocked.Read(ref _ctx.LinkQueueDropped);

    /// <summary>#631 stage attribution: data-link frames whose RELAY failed — no route (unknown destination), the
    /// destination's session closed, or the destination member's own data-link down at relay time.</summary>
    internal long LinkRelayFailedCount => Interlocked.Read(ref _ctx.LinkRelayFailed);

    /// <summary>The data-link send-queue byte budget (#213 AC 5), visible to tests.</summary>
    internal const int LinkQueueByteBudget = DataLink.QueueByteBudget;

    /// <summary>Test seam (plan server-admission-hardening #213 AC 5): payload bytes queued right now on the member's live
    /// data-link; null = no link bound. With <see cref="LinkQueueByteBudget"/> it proves the byte bound bites before the frame cap.</summary>
    internal long? DataLinkQueuedBytes(string nodeIdHex)
    {
        lock (_ctx.Gate)
        {
            return _ctx.Net.Members.TryGetValue(nodeIdHex, out var m) ? m.DataLink?.QueuedBytes : null;
        }
    }

    /// <summary>Test seam (spec #329 item 1): the live member's send gate — lets a gate test stand in for the in-flight
    /// write a racing registration must queue behind, and inspect the semaphore after the race. Production never calls it.</summary>
    internal SemaphoreSlim? MemberSendGate(string nodeIdHex)
    {
        lock (_ctx.Gate)
        {
            return _ctx.Net.Members.TryGetValue(nodeIdHex, out var m) ? m?.SendGate : null;
        }
    }

    /// <summary>Datagrams dropped on the UDP port since start — the heartbeat's <c>dropped=</c> counter (tests).</summary>
    internal long UdpDroppedCount => Interlocked.Read(ref _ctx.UdpDropped);

    /// <summary>How long a member's previous udp / link receive keys keep opening datagrams after a rekey (plan
    /// per-client-keys: 10 s). Tests shorten it; set before clients connect. #641: the storage rides the
    /// ServerContext; the rekey responder reads it live.</summary>
    internal TimeSpan RekeyGrace { get => _ctx.RekeyGrace; set => _ctx.RekeyGrace = value; }

    /// <summary>Test seam: read <see cref="RekeyInit"/> frames but never answer them (a server that "loses" rekeys). #641: the storage rides the ServerContext.</summary>
    internal bool IgnoreRekeys { get => _ctx.IgnoreRekeys; set => _ctx.IgnoreRekeys = value; }

    /// <summary>Rekeys answered since start (tests).</summary>
    internal long RekeyCount => Interlocked.Read(ref _ctx.Rekeys);

    /// <summary>Test seam (#637): the replay-floor flush throttle — how often the dirty stamps hit
    /// <c>replay-floor.json</c> while the server runs (30 s in production). Set before <see cref="Start"/>; the
    /// clean-shutdown flush in <see cref="DisposeAsync"/> rides regardless of it.</summary>
    internal TimeSpan ReplayFlushInterval { get; set; } = ReplayFloorStore.DefaultFlushInterval;

    /// <summary>Flat snapshot of every member for the management plane (web UI, tests).
    /// Names may be empty when a client registered without one.</summary>
    public IReadOnlyList<MemberSnapshot> SnapshotMembers()
    {
        lock (_ctx.Gate)
        {
            return
            [
                .. _ctx.Net.Members.Values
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
    internal sealed class Member(string nodeIdHex, string pubKeyHex, string overlayIp, string hostname, bool gateway)
    {
        public string NodeIdHex = nodeIdHex;
        public string PubKeyHex = pubKeyHex;
        public string OverlayIp = overlayIp;
        public string? OverlayIpv6;               // spec #639: the member's /128 overlay IPv6 inside the network's UULA /48 — allocated alongside the v4 address at first registration
        public string Hostname = hostname;      // device name from registration (display label)
        /// <summary>The effective DNS name: the sanitized hostname, or that name plus a short node-id suffix when
        /// a collision needed disambiguation (assigned once at first registration, stable across reconnects like the
        /// IP lease — <see cref="RegistryGate.AssignDirectoryNameLocked"/>). What the management UI shows and what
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

        /// <summary>Liveness stamps, both set by <see cref="ServerContext.Touch"/> on every frame received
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

    // #641: Touch (the liveness stamp) rides the ServerContext — the control handler, the data-link loop and the
    // registry (member creation) all stamp liveness through _ctx.Touch.

    /// <summary>The datagram half of one member's session (plan per-client-keys): the udp plane (udp-s2c send cipher for the
    /// relay re-seal and WhoAmIResp, udp-c2s receive cipher) and the link plane of its TCP data-link (link-s2c / link-c2s:
    /// hello, accept and every link datagram) — each receive cipher with its own 64-entry replay window. Both planes are
    /// rekeyed in place (<see cref="DatagramPlane"/>): a rekey installs the new receive keys with the old ones in a grace
    /// period, and switches the send keys once the client proved it holds the new keys. <see cref="SessionCipher"/> is
    /// thread-safe, so the UDP loop, the data-link loops and relays toward this member share one instance per direction.
    /// Closing only marks it dead (no Dispose: a relay may be sealing on another thread); a datagram that still opened under
    /// a closed session is dropped.</summary>
    internal sealed class UdpSession(Member member, SessionSideKeys keys)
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

        _log = log;   // always-on lifecycle/fault channel — see param docs for why it exists separately from diag
        _firstFrameTimeout = firstFrameTimeout ?? TimeSpan.FromSeconds(30); // null (default) = the 30 s bound; an explicit non-positive value opts out to an unbounded read
        _presenceTimeout = presenceTimeout ?? TimeSpan.FromSeconds(45);
        var flood = new FloodGuard(floodGuard ?? new FloodGuardOptions());
        var net = new Net(network);
        var timeProvider = time ?? TimeProvider.System; // (#433) the monotonic-liveness seam — production keeps the system clock

        if (assignedIps is not null)
        {
            foreach (var (_, ip) in assignedIps)
            {
                if (net.Subnet.OffsetOf(ip) is { } off && off > net.NextHost)
                {
                    net.NextHost = off;
                }
            }
        }

        ArgumentNullException.ThrowIfNull(serverKey);
        var udp = new UdpClient(udpPort); // binds immediately (ephemeral when 0)
        // #641: the shared state rides the ServerContext (MeshNodeContext pattern) — the registry + Gate lock, the
        // UDP-plane views, the counters, the admission/replay state, the clock and the host-wired config. The public
        // events are raised through the context's seams: the same null-conditional invoke the direct
        // `PresenceChanged?.Invoke(...)` sites always were, so the collaborators never reach back into the façade.
        _ctx = new ServerContext(net, serverKey, timeProvider, flood, traffic, replayFloor, diag, udp, endpointObserved, clientLookup, persistAssignedIp);
        _ctx.RaisePresence = p => PresenceChanged?.Invoke(p);
        _ctx.RaiseRegistrationRefused = r => RegistrationRefused?.Invoke(r);
        _ctx.RaiseGatewayPresence = () => GatewayPresenceChanged?.Invoke();
        _registry = new RegistryGate(_ctx); // #641: the registry-mutations collaborator — the Gate lock + registry + clock ride the context; nothing else is needed
        _udpRelay = new UdpRelay(_ctx, LogThrottled); // #641: the UDP-relay collaborator — the socket/views/counters/flood budget ride the context; the throttled always-on log is the one façade seam it cannot own
        _dataLinks = new DataLinkServer(_ctx, _udpRelay); // #641: the data-link plane collaborator — the registry/counters/liveness ride the context, the relay is injected; nothing else is needed
        _control = new ControlConnectionHandler(_ctx, _registry, _dataLinks, _firstFrameTimeout, Log, LogThrottled, Broadcast, RemoveMember); // #641: the control handler — the context/collaborators plus the façade's own sinks, broadcast and departure orchestrator as seams (same names, so the moved bodies stay verbatim); the first-frame bound rides in as a value, its scan-pinned declaration stays here

        if (_ctx.ReplayFloor is not null)
        {
            _ctx.ReplayFloor.Seed(_ctx.LastHandshakeTs); // #637: the persisted tables are the floor the first handshake consults — admission treats them exactly as the in-memory ones
            if (_ctx.ReplayFloor.RecoveredFromCorruptFile)
            {
                Log(LogLevel.Warn, $"replay floor store '{_ctx.ReplayFloor.Path}' was unreadable or corrupt — quarantined to '{_ctx.ReplayFloor.Path}.corrupt', starting with an empty table"); // #637: one Warn naming the class, the self-heal stance — never a startup refusal
            }
        }

        _tcp = new TcpListener(IPAddress.Any, tcpPort);
        AcceptCall = ct => _tcp.AcceptTcpClientAsync(ct); // the seam's default: the real accept (spec #243)
        // Windows reports an ICMP port-unreachable for an earlier send as WSAECONNRESET on the NEXT receive, which would end
        // UdpLoopAsync — and with it the relay for every member — the first time a frame is relayed to a client's old port
        // (a restart on a new port, before its next WhoAmI). SIO_UDP_CONNRESET off makes it behave like Linux/macOS (as MeshNode does).
        if (OperatingSystem.IsWindows())
        {
            _ctx.Udp.Client.IOControl(unchecked((int)0x9800000C) /* SIO_UDP_CONNRESET */, [0, 0, 0, 0], null);
        }
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _tcp.Start();
        TcpPort = ((IPEndPoint)_tcp.LocalEndpoint).Port;
        _ = AcceptLoopAsync(_cts.Token);
        _ = _udpRelay.UdpLoopAsync(_cts.Token);
        _ = PresenceReaperAsync(_cts.Token); // evict members whose heartbeat went silent (half-open NAT links never close)
        if (_ctx.Diag is not null)
        {
            _ = StatsLoopAsync(_cts.Token); // periodic UDP visibility when diagnostics are on
        }

        if (_ctx.ReplayFloor is not null)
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
        if (_ctx.ReplayFloor is null)
        {
            return;
        }

        string? snapshot;
        lock (_ctx.Gate)
        {
            snapshot = _ctx.ReplayFloor.SnapshotIfDirty(_ctx.LastHandshakeTs);
        }

        _ctx.ReplayFloor.WriteSnapshot(snapshot);
    }

    private async Task StatsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            int members; lock (_ctx.Gate)
            {
                members = _ctx.Net.Members.Count;
            }

            _ctx.Diag?.Invoke($"udp: rx={Interlocked.Read(ref _ctx.UdpRx)} relayed={Interlocked.Read(ref _ctx.UdpRelayed)} dropped={Interlocked.Read(ref _ctx.UdpDropped)}, members={members}"); // dropped>0 with rx==0 => datagrams no live session opens (stale/foreign keys, replays, noise) or port not really forwarded; rx growing but clients see nothing => forward points elsewhere
            _ctx.Diag?.Invoke($"data-link: rx={Interlocked.Read(ref _ctx.LinkRx)} relayed={Interlocked.Read(ref _ctx.LinkRelayed)} dropped={Interlocked.Read(ref _ctx.LinkDropped)}"
                + $" (open-failed={Interlocked.Read(ref _ctx.LinkOpenFailed)} spoofed={Interlocked.Read(ref _ctx.LinkSpoofed)} queue={Interlocked.Read(ref _ctx.LinkQueueDropped)} relay-failed={Interlocked.Read(ref _ctx.LinkRelayFailed)})"); // #631: dropped= is the sum; the four stages name WHERE the relay path lost frames
        }
    }

    // ---- Control plane (TCP) ---------------------------------------------------------

    /// <summary>Test seam (plan #213): the live flood-guard state — refusal counters for the gate tests; rates come from the
    /// <c>floodGuard</c> ctor parameter. The gates are unconditional (spec #236); the server binary runs the default options.</summary>
    internal FloodGuard Flood => _ctx.Flood;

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
            if (!_ctx.Flood.TryAdmitNewConnection((client.Client.RemoteEndPoint as IPEndPoint)?.Address))
            {
                try { client.Dispose(); } catch { /* already gone */ }
                continue;
            }

            _ = _control.HandleControlAsync(client, ct); // fire-and-forget per connection
        }
    }

    /// <summary>Always-on leveled channel for per-connection lifecycle + faults: unlike _ctx.Diag it is NOT a debug-level diag line — an incident where a register got no answer was undiagnosable precisely because every line went through the verbose sink. No-op when no host wired one (most tests).</summary>
    private void Log(LogLevel level, string message) => _log?.Invoke(level, message);

    /// <summary>An always-on line whose per-source volume is bounded (plan server-admission-hardening #213 AC 6): at most one
    /// emission per key per window, suppressions folded into the next line of that key as <c>(+N suppressed)</c> — the
    /// <see cref="DiagThrottle"/> shape with a size-bounded per-address key set. The bound is unconditional (spec #236: the
    /// flood guard has no off switch). Throttle state advances even with no sink wired.</summary>
    private void LogThrottled(LogLevel level, string key, string message)
    {
        if (_ctx.Flood.LogLines.ShouldEmit(key, out var suppressed))
        {
            Log(level, suppressed > 0 ? $"{message} (+{suppressed} suppressed)" : message);
        }
    }

    internal void AccountExitTraffic(byte[] srcId, byte[] dstId, int bytes) => _udpRelay.AccountExitTraffic(srcId, dstId, bytes); // spec #329 item 2: also the seam the concurrent-accounting test drives directly; production calls it from both relay paths — #641: the accounting rides the UdpRelay collaborator, the façade forwards the seam

    // ---- helpers ---------------------------------------------------------------------

    private static string FromEp(IPEndPoint ep) => $"{ep.Address}:{ep.Port}";

    /// <summary>Broadcast one directory message to every connected member (optionally skipping one).</summary>
    private void Broadcast(ControlMessage msg, string? except)
    {
        List<Member> targets;
        lock (_ctx.Gate)
        {
            targets = _ctx.Net.Members.Values.Where(m => m.NodeIdHex != except && m.ControlConn is not null).ToList();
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
                lock (_ctx.Gate)
                {
                    stale.AddRange(_ctx.Net.Members.Values.Where(m => _ctx.Time.GetElapsedTime(m.LastSeenTs) > _presenceTimeout).Select(m => (m.NodeIdHex, m, m.ControlConn))); // (#433) monotonic elapsed time — a wall-clock step neither mass-evicts a pinging fleet (forward) nor freezes the sweep (backward)
                }

                foreach (var (id, snap, conn) in stale)
                {
                    try // spec #243: guard EACH member's eviction — RemoveMember dispatches Broadcast / PresenceChanged / RaiseRegistryPresence synchronously on this thread, and ONE throwing subscriber must not skip the remaining stale members of this sweep nor kill the reaper
                    {
                        // Evict ONLY the very registration captured in the snapshot: one that re-registered after the snapshot
                        // owns a fresh entry and socket the sweep must not touch (#242 — remove-by-id TOCTOU).
                        if (!RemoveMember(id, snap, conn)) // directory update + events — only when this snapshot still owns the entry
                        {
                            // Spec #243: the post-decision _ctx.Diag lines sit OUTSIDE the guarded decision — a throwing diag host
                            // must not relabel a skipped sweep or a COMPLETED eviction as an "eviction faulted" Warn.
                            try { _ctx.Diag?.Invoke($"presence: node={id[..Math.Min(8, id.Length)]} sweep skipped — id no longer holds the snapshotted registration (re-registered or already gone)"); } // the fresh session's own re-registration closed the superseded socket
                            catch { /* a diag fault is not an eviction fault */ }
                            continue;
                        }

                        try { conn?.Dispose(); } catch { /* already gone */ } // force the evicted client to observe EOF and re-register — see summary above
                        try { _ctx.Diag?.Invoke($"presence: node={id[..Math.Min(8, id.Length)]} silent for over {_presenceTimeout.TotalSeconds:0}s — evicted, control connection closed"); }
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
        lock (_ctx.Gate)
        {
            if ((removedAny = _ctx.Net.Members.TryGetValue(nodeIdHex, out var m)
                    && (expected is null || (ReferenceEquals(m, expected) && m!.ControlConn == snapshottedConn)) // no expectation: unconditional (leave / revoke paths); with one: this registration only, conn rebound included (#242)
                    && _ctx.Net.Members.Remove(nodeIdHex, out m)))
            {
                gone = m;
                overlayIp = m!.OverlayIp; overlayIpv6 = m.OverlayIpv6; hostname = m.Hostname ?? "";
                _registry.CloseUdpSessionLocked(m); // control EOF / eviction / revoke: UDP lookups for this session miss from now on
                _ctx.Net.Leases[nodeIdHex] = (overlayIp, overlayIpv6, _ctx.Time.GetTimestamp()); // lease the address(es) for a quick reconnect (#433: monotonic stamp — TakeLeaseLocked ages it on the same provider; spec #639: the v6 half rides the same lease)
                _ctx.Traffic?.SetMember(nodeIdHex, present: false, gateway: false); // task 07 mirror: departure clears exit classification under the same gate (pending byte counters survive until TakeDelta)
            }
        }

        if (!removedAny || gone is null)
        {
            return false; // already gone (e.g. a re-registering peer's stale connection closing) or the id now holds a fresher registration (#242)
        }

        CloseDataLink(gone);

        Broadcast(new PeerLeft { NodeIdHex = nodeIdHex }, except: null);
        PresenceChanged?.Invoke(new MeshPresence(nodeIdHex, hostname, overlayIp, false, "", NetworkInfo.DefaultNetworkId));
        _ctx.RaiseRegistryPresence(false, gone);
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
        lock (_ctx.Gate)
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
        lock (_ctx.Gate)
        {
            conn = _ctx.Net.Members.TryGetValue(nodeIdHex, out var m) ? m.ControlConn : null;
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
        lock (_ctx.Gate)
        {
            return [.. _ctx.Net.Members.Values.Select(ToStatus)];
        }
    }

    public bool TryResolve(string deviceName, out string? overlayIp)
    {
        var name = DnsServer.NormalizeName(deviceName); // queries may carry raw casing/dots; stored names are already normalized
        lock (_ctx.Gate)
        {
            foreach (var m in _ctx.Net.Members.Values)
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
        lock (_ctx.Gate)
        {
            foreach (var m in _ctx.Net.Members.Values)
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
        lock (_ctx.Gate)
        {
            if (!_ctx.Net.Members.TryGetValue(nodeIdHex, out member))
            {
                return false;
            }

            if (member.ApprovedGateway != approved)
            {
                member.ApprovedGateway = approved;
                _ctx.Traffic?.SetMember(nodeIdHex, present: true, gateway: member.IsGateway); // keep the exit-classification mirror exact
                changed = true;
            }
        }

        if (changed)
        {
            Broadcast(new PeerJoined { Peer = _registry.ToEntry(member!) }, except: null); // everyone, self included: the effective role moved for the whole directory
            GatewayPresenceChanged?.Invoke();
        }

        return true;
    }

    private DeviceStatus ToStatus(Member m) => new(
        m.NodeIdHex, m.DirectoryName.Length > 0 ? m.DirectoryName : m.Hostname ?? "", m.OverlayIp,
        Online: _ctx.Time.GetElapsedTime(m.LastSeenTs) <= _presenceTimeout, // (#433) the same monotonic measurement the reaper uses — the flag and the eviction can never disagree across a clock step
        LastSeenUtc: m.LastSeenUtc, // display-only wall stamp (#433): it may jump with a clock step; no decision reads it
        Gateway: m.IsGateway,
        GatewayClaimed: m.GatewayClaimed, // display-only: the UI must see an unapproved claim to offer the toggle (#213)
        ClientVersion: m.ClientVersion ?? "",
        Transport: m.DataLink is null ? "udp" : "tcp",
        OverlayIpv6: m.OverlayIpv6); // spec #639: the /128 overlay IPv6 beside the v4 address (null on a v4-only network)

    // #641: RaiseRegistryPresence (the explicit INetworkRegistry subscription's raise) rides the ServerContext — the
    // registration and removal paths raise through _ctx.RaiseRegistryPresence; the explicit-interface add/remove below
    // writes _ctx.RegistryPresence under _ctx.Gate exactly as before.

    event Action<DeviceEvent>? INetworkRegistry.PresenceChanged
    {
        add
        {
            lock (_ctx.Gate)
            {
                _ctx.RegistryPresence += value;
            }
        }
        remove
        {
            lock (_ctx.Gate)
            {
                _ctx.RegistryPresence -= value;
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
        lock (_ctx.Gate)
        {
            members = [.. _ctx.Net.Members.Values];
            _ctx.Net.Members.Clear();
            foreach (var m in members)
            {
                _registry.CloseUdpSessionLocked(m);
            }
        }
        foreach (var m in members)
        {
            try { m.ControlConn?.Dispose(); } catch { /* already gone */ }
            CloseDataLink(m);
        }

        _ctx.Udp.Dispose();
    }
}

/// <summary>Flat, serializable projection of one member for the management plane (web UI, tests). A raw server view —
/// the liveness-evaluated form is <see cref="DeviceStatus"/>. <c>Transport</c> (plan
/// tcp-data-transport) is the member's effective data-plane transport: "tcp" while a data-link is bound, else "udp".</summary>
public sealed record MemberSnapshot(string NodeIdHex, string Name, string OverlayIp, DateTime LastSeenUtc, string? ObservedUdp, bool Gateway, string ClientVersion, string Transport = "udp", bool GatewayClaimed = false, string? OverlayIpv6 = null); // GatewayClaimed: the raw registration claim beside the effective flag (plan #213); OverlayIpv6: spec #639 — the member's /128 overlay IPv6, null while the network is v4-only
