using System.Collections.Concurrent;
using System.Net;
using IdNet.Core;
using IdNet.Core.Crypto;
using IdNet.Core.Dns;
using IdNet.Core.Protocol;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace IdNet.Core.Coordination;

/// <summary>The coordination server (runs on the VPS). Responsibilities: per-network member registries, directory
/// broadcasts, whoami/relay on the shared UDP port, and presence reaping.
///
/// Multi-network partitioning: every hosted network has its own PSK, member table, IP allocator and lease window
/// (<see cref="Net"/>). Directory broadcasts, punch hints and cross-member relay never cross that boundary — a frame
/// between two networks is dropped, not forwarded, because the node ids of the two meshes are unrelated to each
/// other's peers.</summary>
public sealed class CoordinationServer : IAsyncDisposable, INetworkRegistry, IDeviceDirectory, ITrafficRegistry, IDnsPolicyBroadcaster
{
    // One hosted network: PSK + members + allocator + leases. All multi-network isolation hangs on this partitioning.
    private sealed class Net(HostedNetwork info)
    {
        public readonly string Id = info.Id;
        public readonly string Name = info.Name;
        public readonly byte[] Psk = info.Psk;
        public readonly OverlaySubnet Subnet = OverlaySubnet.Parse(info.Subnet); // validated at boot: a bad CIDR fails fast, not mid-allocation
        public readonly Dictionary<string, Member> Members = new();   // nodeIdHex -> member
        public readonly Dictionary<string, (string Ip, DateTime Utc)> Leases = new(); // short-lived IP leases for quick reconnects
        public uint NextHost; // 1-based counter into the subnet (first joiner gets base+1)

        public NetworkInfo Info => new(Id, Name, Subnet.Cidr);
    }

    private readonly Dictionary<string, Net> _nets = new(); // networkId -> partition; the default network is always present (the exit node lives there)
    private readonly List<StealthBox> _udpBoxes = new();    // one parse-only box per network (stealth datagrams carry no network id)
    private readonly TimeSpan _presenceTimeout; // members silent longer than this are evicted by the reaper
    private readonly TcpListener _tcp;
    private readonly UdpClient _udp;
    private readonly Action<string>? _diag; // optional verbose sink (connection lifecycle, UDP counters) — null in tests
    // Per-client registration (plan SPLIT T2, revised): (networkId, nodeIdHex) -> the web-UI-minted record, or null
    // when the node is unknown. Wired by the host to ClientStore.FindByNodeId. Identity is the node key; the shared
    // network PSK proves authorization and drives stealth — so no per-client stealth boxes.
    private readonly Func<string, string, ClientEntry?> _clientLookup;
    // Writes back a persisted IP assignment after allocation so it survives restarts. Wired to ClientStore.SetAssignedIp.
    private readonly Action<string, string, string>? _persistAssignedIp;
    private readonly Action<IPEndPoint>? _endpointObserved; // every received datagram's source (plan auto-server-address)
    private long _udpRx, _udpDropped, _udpRelayed; // data-plane visibility: is the forwarded port actually delivering?
    private long _linkRx, _linkDropped, _linkRelayed; // the same for TCP data-links (plan tcp-data-transport); _linkDropped also counts send-queue overflow (drop-oldest)
    private readonly bool _enableDataLink; // false = behave like a pre-data-link server: no Registered.DataToken, every DataLinkHello refused
    private readonly ConcurrentDictionary<string, ExitTrafficCounters> _exitTraffic = new();
    private CancellationTokenSource _cts = new();

    public sealed record ExitTrafficCounters(long TxBytes, long RxBytes);

    public IReadOnlyDictionary<string, ExitTrafficCounters> GetExitTraffic() => new Dictionary<string, ExitTrafficCounters>(_exitTraffic);

    public IReadOnlyDictionary<string, ExitTrafficStats> GetExitTrafficForClient(string networkId, string nodeIdHex)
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

    // Registry: networkId -> members. Guarded by _gate for mutations that must be atomic w.r.t. broadcasts.
    private readonly object _gate = new();
    private Action<DeviceEvent>? _registryPresence; // INetworkRegistry.PresenceChanged subscribers (explicit interface event)
    private readonly Func<string, DnsEndpoint?>? _dnsEndpoint; // (networkId) -> served DNS endpoint or null (plan server-controlled-dns); null = server serves no DNS
    private readonly Func<UpdateAnnouncement?>? _updateAnnouncement; // published client artifacts for self-update (plan client-auto-update), resolved per registration; null = nothing to announce — Registered.Update is omitted entirely

    public int TcpPort { get; private set; }
    public int UdpPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    /// <summary>PSK of the implicit default network, lowercase hex — that network's shared authorization/stealth key
    /// (printed at startup so an operator can diff it against a client's config).</summary>
    public string PskHex => Convert.ToHexString(_nets[NetworkInfo.DefaultNetworkId].Psk).ToLowerInvariant();

    /// <summary>Flat snapshot of every member across all networks for the management plane (web UI, tests).
    /// Names may be empty when a client registered without one.</summary>
    public IReadOnlyList<MemberSnapshot> SnapshotMembers()
    {
        lock (_gate)
        {
            return
            [
                .. _nets.Values
                    .SelectMany(n => n.Members.Values)
                    .Select(m => new MemberSnapshot(
                        m.NodeIdHex, m.Hostname ?? "", m.OverlayIp, m.LastSeenUtc,
                        m.ObservedUdp is null ? null : FromEp(m.ObservedUdp), m.IsGateway, m.ClientVersion ?? "",
                        m.DataLink is null ? "udp" : "tcp")),
            ];
        }
    }

    /// <summary>Raised when a member's presence changes: first admitted = joined(true); control connection dropped = left(false).
    /// Carries the device hostname (when known) so the CLI can label members by name. Core stays free of console I/O.</summary>
    public event Action<MeshPresence>? PresenceChanged;

    /// <summary>Raised when a control connection is refused (bad membership MAC, unknown network, malformed frame). Carries the
    /// remote address and the network that was targeted, so an operator can spot misconfigured clients.</summary>
    public event Action<RegistrationRefused>? RegistrationRefused;

    /// <summary>Raised whenever a network's GATEWAY presence changes: registration (incl. re-registration, where the
    /// overlay IP may have moved) or departure. Argument = the network id. The server wiring uses it to push a
    /// <see cref="DnsPolicy"/> update — the served DNS endpoint IS the gateway's overlay IP (plan server-controlled-dns).</summary>
    public event Action<string>? GatewayPresenceChanged;

    /// <summary>A connected mesh member.</summary>
    private sealed class Member(string nodeIdHex, string pubKeyHex, string overlayIp, string hostname, bool gateway)
    {
        public string NodeIdHex = nodeIdHex;
        public string PubKeyHex = pubKeyHex;
        public string OverlayIp = overlayIp;
        public string Hostname = hostname;      // device name from registration (display label)
        /// <summary>The effective DNS name in this member's network: the sanitized hostname, or that name plus a
        /// short node-id suffix when a collision needed disambiguation (assigned once at first registration, stable
        /// across reconnects like the IP lease — <see cref="AssignDirectoryNameLocked"/>). What the management UI
        /// shows and what <c>&lt;name&gt;.&lt;network&gt;.idnet</c> resolves.</summary>
        public string DirectoryName = "";
        public bool IsGateway = gateway;        // advertises internet exit for full-tunnel clients
        public volatile bool ServesDns;         // serves mesh DNS on its overlay IP with DoH egress (plan gateway-doh-dns) — broadcast in the directory
        public List<string>? LanSubnets;        // physical LAN CIDRs this exit node reaches (plan exit-node-lan-access): sanitized at registration, same authority as ServesDns — null for non-gateways and old clients
        public string? ClientVersion;           // app build stamp reported at registration (diagnostics only)
        public TcpClient? ControlConn;
        public Stream? ControlStream; // the member's MODE-AWARE stream (crypto-wrapped when stealth) — never write raw to ControlConn.GetStream(): broadcasts leaked plaintext into sealed sessions
        public IPEndPoint? ObservedUdp;   // learned from WhoAmI or any relayed packet's source
        public string? PreferredGatewayNodeId; // per-client preferred exit-node (set via SelectGateway message)
        public byte[]? DataToken;           // plan tcp-data-transport: fresh per registration, proves a DataLinkHello belongs to this registration; null when data-links are disabled
        public volatile DataLink? DataLink; // the bound TCP data-link (plan tcp-data-transport); non-null = deliver this member's frames over it instead of UDP

        /// <summary>Refreshed on every control frame received (incl. pings). The presence reaper evicts members
        /// silent for longer than the timeout — authoritative liveness even when a NAT blackholes the socket.</summary>
        public DateTime LastSeenUtc = DateTime.UtcNow;

        /// <summary>Serializes writes to this member's control stream: broadcasts, registration replies and pongs
        /// all target it from different threads; interleaved frames would corrupt the length-prefixed JSON.</summary>
        public readonly SemaphoreSlim SendGate = new(1, 1);
    }

    /// <summary>A member's TCP data-link (plan tcp-data-transport): the relay side enqueues datagrams without ever
    /// blocking (bounded, drop-oldest — a stalled consumer only loses its OWN oldest frames), and one writer task drains
    /// the queue onto the raw socket with <see cref="DataLinkFraming"/>. Closing is idempotent and ends the writer.</summary>
    private sealed class DataLink
    {
        private const int QueueCapacity = 1024;
        private readonly TcpClient _conn;
        private readonly Stream _raw;
        private readonly Channel<byte[]> _queue;
        private readonly CancellationTokenSource _cts = new();
        private int _closed;

        public DataLink(TcpClient conn, Stream raw, Action onDropped)
        {
            _conn = conn;
            _raw = raw;
            _queue = Channel.CreateBounded<byte[]>(
                new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
                _ => onDropped());
            _ = WriterAsync();
        }

        /// <summary>Never blocks: a full queue drops its oldest frame. False only once the link is closed.</summary>
        public bool TryEnqueue(byte[] datagram) => Volatile.Read(ref _closed) == 0 && _queue.Writer.TryWrite(datagram);

        private async Task WriterAsync()
        {
            try
            {
                await foreach (var d in _queue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                {
                    await DataLinkFraming.WriteAsync(_raw, d, _cts.Token).ConfigureAwait(false);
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

    /// <param name="networks">Hosted networks (from a NetworkStore snapshot). The default network must be among them —
    /// the built-in exit node (serve --exit-node) registers into it.</param>
    /// <param name="clientLookup">Per-client records (web-UI "Add device"): (networkId, nodeIdHex) -> record or null.
    /// Every registering node must have a record (not revoked, pubkey matches, MAC verifies against the network
    /// PSK) — shared-PSK-only joins without a record are the removed legacy path and are refused on ALL networks.</param>
    /// <param name="persistAssignedIp">Writes back a persisted IP assignment: (networkId, nodeIdHex, ip). Called after
    /// allocating an IP at registration so it survives restarts. null = no persistence (tests).</param>
    /// <param name="assignedIps">Persisted IP assignments per network at startup, used to initialize the sequential
    /// allocator past existing assignments so new clients never collide. null = no pre-seeding (tests).</param>
    /// <param name="endpointObserved">Invoked with the source endpoint of EVERY received UDP datagram (before
    /// parsing — plan auto-server-address): a client's datagram source is by definition the public endpoint it
    /// dials, which the server's PublicAddress detector consumes. Cheap by design — filtering and dedupe live in
    /// the consumer. null = no observer (tests, the pre-feature wiring).</param>
    /// <param name="dnsEndpoint">(plan server-controlled-dns) Resolves the DNS endpoint served to a registering
    /// network, or null when that network gets none. Stamped into <see cref="Registered.Dns"/> so the client can
    /// point its resolvers at the mesh with no config. null = this server serves no DNS.</param>
    /// <param name="updateAnnouncement">(plan client-auto-update) Resolves the published-artifact announcement stamped
    /// into every <see cref="Registered.Update"/> reply — version + download BaseUrl + per-platform SHA-256, so clients
    /// can self-update from this server's public /downloads endpoint. Evaluated at EACH registration (not once at
    /// startup) and allowed to return null: a host that only learns its public address later starts announcing on the
    /// next join instead of emitting an unresolvable URL now. null = this server publishes no artifacts — the field is
    /// omitted and every client behaves exactly as before.</param>
    /// <param name="enableDataLink">(plan tcp-data-transport) Accept TCP data-links: hand out a fresh
    /// <see cref="Registered.DataToken"/> per registration and honour <see cref="DataLinkHello"/>. false reproduces a
    /// server predating the feature (no token, hellos refused) — clients then stay on UDP.</param>
    public CoordinationServer(IReadOnlyList<HostedNetwork> networks, int tcpPort, int udpPort, Func<string, string, ClientEntry?> clientLookup, Action<string, string, string>? persistAssignedIp = null, Func<string, IReadOnlyList<(string NodeIdHex, string Ip)>>? assignedIps = null, TimeSpan? presenceTimeout = null, Action<string>? diag = null, Action<IPEndPoint>? endpointObserved = null, Func<string, DnsEndpoint?>? dnsEndpoint = null, Func<UpdateAnnouncement?>? updateAnnouncement = null, bool enableDataLink = true)
    {
        if (networks.Count == 0)
        {
            throw new ArgumentException("at least one network is required");
        }

        _diag = diag; // verbose per-connection / UDP diagnostics for the serve console
        _clientLookup = clientLookup;
        _persistAssignedIp = persistAssignedIp;
        _endpointObserved = endpointObserved;
        _dnsEndpoint = dnsEndpoint;
        _updateAnnouncement = updateAnnouncement;
        _enableDataLink = enableDataLink;
        _presenceTimeout = presenceTimeout ?? TimeSpan.FromSeconds(45);
        foreach (var n in networks)
        {
            if (!NetworkInfo.IsSafeLabel(n.Id))
            {
                throw new ArgumentException($"network id '{n.Id}' is not a safe label");
            }

            if (_nets.ContainsKey(n.Id))
            {
                throw new ArgumentException($"duplicate network id '{n.Id}'");
            }

            var net = new Net(n);
            if (assignedIps is not null)
            {
                foreach (var (_, ip) in assignedIps(n.Id))
                {
                    if (net.Subnet.OffsetOf(ip) is { } off && off > net.NextHost)
                    {
                        net.NextHost = off;
                    }
                }
            }
            _nets[n.Id] = net;
            _udpBoxes.Add(new StealthBox(StealthBox.DeriveKey(n.Psk, "idnet-stealth-udp-v1"))); // parse-only: sealed datagrams reveal no network id, so every box is tried
        }
        if (!_nets.ContainsKey(NetworkInfo.DefaultNetworkId))
        {
            throw new ArgumentException($"network '{NetworkInfo.DefaultNetworkId}' is required: the built-in exit node registers into it");
        }

        _tcp = new TcpListener(IPAddress.Any, tcpPort);
        _udp = new UdpClient(udpPort); // binds immediately (ephemeral when 0)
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
    }

    private async Task StatsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            int members; lock (_gate)
            {
                members = _nets.Values.Sum(n => n.Members.Count);
            }

            _diag?.Invoke($"udp: rx={Interlocked.Read(ref _udpRx)} relayed={Interlocked.Read(ref _udpRelayed)} dropped={Interlocked.Read(ref _udpDropped)}, members={members}"); // dropped>0 with rx==0 => wrong PSK or port not really forwarded; rx growing but clients see nothing => forward points elsewhere
            _diag?.Invoke($"data-link: rx={Interlocked.Read(ref _linkRx)} relayed={Interlocked.Read(ref _linkRelayed)} dropped={Interlocked.Read(ref _linkDropped)}");
        }
    }

    // ---- Control plane (TCP) ---------------------------------------------------------

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _tcp.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }

            _ = HandleControlAsync(client, ct); // fire-and-forget per connection
        }
    }

    private async Task HandleControlAsync(TcpClient client, CancellationToken ct)
    {
        string? nodeIdHex = null;
        Member? self = null; // bound after a successful Register; carries the send gate + liveness clock for this connection
        Net? selfNet = null;
        bool firstFrame = true;      // a DataLinkHello is honoured only as the very first frame of a connection
        string? dataLinkNode = null; // set once this connection became a data-link (for the close diag)
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        _diag?.Invoke($"tcp: connection from {remote}");
        try
        {
            // Sniffs the first frame: plain JSON or a stealth box under SOME network's key (stealth is per-network —
            // the shared PSK — not per-client). Replies follow the client's mode.
            using var stream = (Stream)ControlCryptoStream.ForServer(client.GetStream(), _nets.Values.Select(n => n.Psk).ToArray(), diag: m => _diag?.Invoke($"{remote}: {m}"));
            while (!ct.IsCancellationRequested)
            {
                var msg = await ControlFraming.ReadAsync(stream, ct).ConfigureAwait(false);
                if (msg is null)
                {
                    break; // peer closed
                }

                if (msg is DataLinkHello hello) // plan tcp-data-transport: this connection becomes a data-link (never mixed with a control session)
                {
                    if (!firstFrame)
                    {
                        _diag?.Invoke($"data-link: {remote} sent a hello after other control frames — closing");
                        return;
                    }

                    var bound = await AcceptDataLinkAsync(hello, stream, remote, ct).ConfigureAwait(false);
                    if (bound is null)
                    {
                        return; // refused — finally closes the socket
                    }

                    dataLinkNode = bound.NodeIdHex;
                    await DataLinkLoopAsync(bound, client, remote, ct).ConfigureAwait(false);
                    return;
                }
                firstFrame = false;

                self?.LastSeenUtc = DateTime.UtcNow; // any frame — including pings — proves the member is alive

                switch (msg)
                {
                    case Register reg:
                        var (member, net) = await OnRegister(reg, client, stream, ct).ConfigureAwait(false);
                        if (member is null)
                        {
                            return; // rejected — RegisterRejected already sent; finally closes the socket
                        }

                        self = member; selfNet = net; nodeIdHex = member.NodeIdHex;
                        break;
                    case PunchRequest pr when nodeIdHex is not null && selfNet is not null:
                        OnPunchRequest(selfNet!, nodeIdHex!, pr); // the when-clause above proves both non-null
                        break;
                    case ControlPing when self is not null: // heartbeat reply keeps the node's own liveness clock fresh too
                        await SendOnGateAsync(self, stream, new ControlPong(), ct).ConfigureAwait(false);
                        break;

                    case SelectGateway sg when self is not null && selfNet is not null:
                        OnSelectGateway(selfNet!, self!, sg);
                        break;

                    case ControlUnknown uk: // a newer client build sending a message type this server predates: skip, never fatal
                        _diag?.Invoke($"{remote}: skipping unknown control message type '{uk.Type}' (newer client?)");
                        break;
                }
            }
        }
        catch (IOException e) { _diag?.Invoke($"tcp: {remote} reset — {e.Message}"); } // connection reset mid-session
        catch (ObjectDisposedException) { /* torn down out-of-band by a presence reap, eviction or shutdown; the finally block cleans up */ }
        catch (OperationCanceledException) { /* server shutting down while this read was pending */ }
        finally
        {
            // Only evict if this connection is still the member's live one: a reconnecting node rebinds ControlConn to its
            // new socket first, and a presence-reaped member was already removed — neither should be double-counted as gone.
            bool mine = false;
            lock (_gate)
            {
                mine = nodeIdHex is not null && selfNet is not null && selfNet!.Members.TryGetValue(nodeIdHex, out var cur) && ReferenceEquals(cur, self) && self!.ControlConn == client;
            }

            if (mine)
            {
                RemoveMember(selfNet!, nodeIdHex!);
            }

            _diag?.Invoke($"tcp: {remote} closed{(dataLinkNode is not null ? $" (data-link node={dataLinkNode[..Math.Min(8, dataLinkNode.Length)]})" : nodeIdHex is null ? " (never registered)" : $" node={nodeIdHex[..Math.Min(8, nodeIdHex.Length)]}")}");
            client.Dispose();
        }
    }

    private async Task<(Member?, Net?)> OnRegister(Register reg, TcpClient client, Stream stream, CancellationToken ct)
    {
        // Per-client only: the target network is REQUIRED (a register without it is a legacy client — refused, with
        // an explicit reason so the operator sees WHY instead of a silent hang), and the node must hold a web-UI
        // record: identity is its node key (nodeId = fingerprint of its public half), the record is not revoked, the
        // pubkey matches, and the MAC verifies against the network PSK. Shared-PSK-only joins without a record are
        // the removed legacy path — refused on every network, default included.
        if (string.IsNullOrEmpty(reg.Network))
        {
            await RejectAsync(stream, client, reg, "registration without a network is not supported (legacy client) — import a fresh config from the server web ui", NetworkInfo.DefaultNetworkId);
            return (null, null);
        }
        var netId = reg.Network;
        Net? net;
        lock (_gate)
        {
            net = _nets.TryGetValue(netId, out var n) ? n : null;
        }

        if (net is null)
        {
            await RejectAsync(stream, client, reg, $"unknown network '{netId}' — this server hosts: {string.Join(", ", _nets.Keys)}", netId);
            return (null, null);
        }

        // null = admitted.
        string? rejectReason;
        var rec = _clientLookup(netId, reg.NodeIdHex);
        if (rec is null)
        {
            rejectReason = $"unknown client for network '{netId}' — add it via the web ui";
        }
        else if (rec.Revoked)
        {
            rejectReason = $"client revoked ({rec.ClientId})";
        }
        else if (!string.Equals(rec.PubKeyHex, reg.PubKeyHex, StringComparison.Ordinal))
        {
            rejectReason = $"key mismatch for client {rec.ClientId}";
        }
        else
        {
            rejectReason = VerifyNetworkMac(net, reg); // network PSK; the record's config carries it, so the MAC matches
        }

        if (rejectReason is null)
        {
            string? otherNet = null;
            lock (_gate)
            {
                otherNet = FindNetOfMemberLocked(reg.NodeIdHex, exclude: net);
            }

            if (otherNet is not null)
            {
                rejectReason = $"node id already registered in network '{otherNet}' — one keypair may join one network per server (MVP limit)";
            }
        }
        if (rejectReason is not null)
        {
            await RejectAsync(stream, client, reg, rejectReason, netId);
            return (null, null);
        }

        List<PeerEntry> snapshot;
        string assignedIp, displayName; string? dataToken; bool isNewMember, wasGateway; Member member;
        lock (_gate)
        {
            isNewMember = !net.Members.ContainsKey(reg.NodeIdHex);
            member = net.Members.TryGetValue(reg.NodeIdHex, out var existing) && existing != null
                ? existing : AddMemberLocked(net, reg);
            if (!string.IsNullOrEmpty(reg.Hostname))
            {
                member.Hostname = reg.Hostname; // refresh display name on (re)register
            }

            if (isNewMember)
            {
                member.DirectoryName = AssignDirectoryNameLocked(net, member); // first appearance decides the DNS name; stable thereafter
            }

            wasGateway = member.IsGateway;                                              // gateway advertisement may change
            member.IsGateway = reg.Gateway;
            member.ServesDns = reg.Dns && reg.Gateway;                                  // plan gateway-doh-dns: same authority as IsGateway — and meaningless without it (old clients omit -> false)
            member.LanSubnets = SanitizeLanSubnets(reg);                                // plan exit-node-lan-access: advertised only while the gateway role is active; malformed entries are dropped, never fatal to registration
            if (!string.IsNullOrEmpty(reg.ClientVersion))
            {
                member.ClientVersion = reg.ClientVersion; // newest build wins across reconnects
            }

            member.DataToken = _enableDataLink ? RandomNumberGenerator.GetBytes(32) : null; // plan tcp-data-transport: fresh per registration — an older registration's token no longer opens links
            member.ControlConn = client;   // (re)bind the live control connection
            member.ControlStream = stream; // and its mode-aware wrapper — all server->client writes go through it
            assignedIp = member.OverlayIp;
            displayName = member.Hostname;
            dataToken = member.DataToken is null ? null : Convert.ToHexString(member.DataToken).ToLowerInvariant();

            snapshot = net.Members.Values.Where(m => m.NodeIdHex != reg.NodeIdHex).Select(ToEntry).ToList(); // this network's directory only
        }

        await SendOnGateAsync(member, stream, new Registered { AssignedIp = assignedIp, Peers = snapshot, ServerVersion = AppVersion.Current, Subnet = net.Subnet.Cidr, Dns = _dnsEndpoint?.Invoke(net.Id), Update = _updateAnnouncement?.Invoke(), DataToken = dataToken }, ct).ConfigureAwait(false);

        // Tell everyone else in THIS network about the newcomer.
        Broadcast(net, new PeerJoined { Peer = ToEntry(net.Members[reg.NodeIdHex]) }, except: reg.NodeIdHex);
        if (isNewMember)
        {
            var version = member.ClientVersion ?? "";
            PresenceChanged?.Invoke(new MeshPresence(reg.NodeIdHex, displayName, assignedIp, true, version, net.Id)); // genuine join only, not reconnects
            RaiseRegistryPresence(true, net, member);
        }
        if (reg.Gateway || wasGateway)
        {
            GatewayPresenceChanged?.Invoke(net.Id); // the served endpoint IS the gateway's overlay IP — push a DNS policy update whenever its presence changes
        }

        return (member, net);
    }

    /// <summary>Network-bound membership proof: the MAC mixes the target network id into the input, so a correctly-
    /// configured node (the record's config carries this network's PSK) always verifies, and a PSK from another
    /// network — or a legacy unbound MAC — never does. Returns null when verified, else the refusal reason.</summary>
    private static string? VerifyNetworkMac(Net net, Register reg)
    {
        try
        {
            var provided = Convert.FromHexString(reg.AuthMac);
            return Membership.VerifyMacForNetwork(net.Psk, reg.Network!, reg.NodeIdHex, reg.PubKeyHex, provided)
                ? null : "membership MAC mismatch (wrong PSK?)";
        }
        catch (FormatException) { return "malformed AuthMac in register frame"; } // not valid hex — likely a foreign or corrupted client
    }

    private async Task RejectAsync(Stream stream, TcpClient client, Register reg, string reason, string netId)
    {
        try { await ControlFraming.WriteAsync(stream, new RegisterRejected { Reason = reason }, CancellationToken.None).ConfigureAwait(false); } catch (IOException) { /* client already gone */ }
        RegistrationRefused?.Invoke(new RegistrationRefused(RefusedAddr(client), reg.NodeIdHex ?? "", reg.Hostname ?? "", reason, netId));
    }

    private Member AddMemberLocked(Net net, Register reg)
    {
        var persisted = _clientLookup(net.Id, reg.NodeIdHex)?.AssignedIp;
        string ip;
        if (persisted is not null && net.Subnet.OffsetOf(persisted) is not null)
        {
            ip = persisted;
        }
        else
        {
            ip = TakeLeaseLocked(net, reg.NodeIdHex) ?? AllocateIp(net);
        }
        net.Leases.Remove(reg.NodeIdHex);                               // active again — no longer a candidate for reuse by someone else
        var m = new Member(reg.NodeIdHex, reg.PubKeyHex, ip, reg.Hostname, reg.Gateway);
        net.Members[reg.NodeIdHex] = m;
        _persistAssignedIp?.Invoke(net.Id, reg.NodeIdHex, ip);
        return m;
    }

    /// <summary>The effective DNS name for a freshly registered member: the sanitized hostname, or a
    /// <c>name-&lt;nodeId[:6]&gt;</c> suffix when another live member of THIS network already holds it. The DNS zone is a
    /// flat namespace per network, so collisions must stay resolvable — and the name the management UI shows for a
    /// device is exactly the label that resolves (the caller holds the gate and the new member is already in
    /// <c>net.Members</c>, so the collision scan sees every contender).</summary>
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

    private string? TakeLeaseLocked(Net net, string nodeIdHex)
    {
        if (!net.Leases.TryGetValue(nodeIdHex, out var lease))
        {
            return null;
        }

        net.Leases.Remove(nodeIdHex); // expired or not, it's consumed either way (caller falls back to a fresh allocation when expired)
        return DateTime.UtcNow - lease.Utc <= LeaseTtl ? lease.Ip : null;
    }

    /// <summary>The network a member with this node id lives in (excluding <paramref name="exclude"/>), or null.
    /// Node ids are pubkey-derived and globally unique, so a hit in another partition means the same keypair already
    /// joined elsewhere — rejected rather than silently shadowed.</summary>
    private string? FindNetOfMemberLocked(string nodeIdHex, Net? exclude = null) =>
        _nets.Values.FirstOrDefault(n => n != exclude && n.Members.ContainsKey(nodeIdHex))?.Id;

    private void OnPunchRequest(Net net, string fromNodeId, PunchRequest req)
    {
        // Forward a hint to the target so it can start punching toward us too. Include our observed endpoint.
        // The target must live in the SAME network: punch hints are directory traffic and never cross partitions.
        Member? from, to;
        lock (_gate) { net.Members.TryGetValue(fromNodeId, out from); net.Members.TryGetValue(req.ToNodeIdHex, out to); }
        if (from?.ControlConn is null || to?.ControlConn is null)
        {
            return;
        }

        var eps = new List<string>();
        if (from.ObservedUdp is not null)
        {
            eps.Add(FromEp(from.ObservedUdp));
        }

        _ = SafeSendAsync(to, new PunchHint { FromNodeIdHex = fromNodeId, Endpoints = eps });
    }

    /// <summary>A client selected a preferred exit-node gateway. Store the preference and push a per-client DNS
    /// policy update pointing at the chosen gateway's overlay IP (so DNS routes through the selected exit).</summary>
    private void OnSelectGateway(Net net, Member member, SelectGateway sg)
    {
        lock (_gate)
        {
            member.PreferredGatewayNodeId = sg.NodeIdHex;
        }

        _diag?.Invoke($"gateway: {member.NodeIdHex[..Math.Min(8, member.NodeIdHex.Length)]} selected preferred exit-node: {sg.NodeIdHex ?? "(auto)"}");

        DnsEndpoint? dnsEp = _dnsEndpoint?.Invoke(net.Id);
        if (dnsEp is null && sg.NodeIdHex is not null)
        {
            lock (_gate)
            {
                if (net.Members.TryGetValue(sg.NodeIdHex, out var gw) && gw.IsGateway)
                {
                    dnsEp = new DnsEndpoint(gw.OverlayIp, 53);
                }
            }
        }
        _ = SafeSendAsync(member, new DnsPolicy { Dns = dnsEp });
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

            _endpointObserved?.Invoke(r.RemoteEndPoint); // plan auto-server-address: the source is the client's dial-able endpoint, protocol or not
            if (!TryParseAnyNetwork(r.Buffer, out var env)) { Interlocked.Increment(ref _udpDropped); continue; } // not our protocol (plain magic or any network's stealth box) — wrong PSK or foreign noise
            Interlocked.Increment(ref _udpRx);

            switch (env.Type)
            {
                case UdpType.WhoAmI:
                    await _udp.SendAsync(Wire.Encode(UdpType.WhoAmIResp, Array.Empty<byte>(), env.SrcId, Wire.EncodeEndpoint(r.RemoteEndPoint)), r.RemoteEndPoint).ConfigureAwait(false);
                    RecordObserved(env.SrcId, r.RemoteEndPoint);
                    break;

                default: // relay any peer-directed frame verbatim to its destination endpoint (same-network check below)
                    if (env.DstId.Length == 16)
                    {
                        RecordObserved(env.SrcId, r.RemoteEndPoint); // relaying also reveals the sender's address
                        if (RelayTo(env.DstId, r.Buffer, env.SrcId))
                        {
                            Interlocked.Increment(ref _udpRelayed);
                            AccountExitTraffic(env.SrcId, env.DstId, r.Buffer.Length);
                        }
                        else { Interlocked.Increment(ref _udpDropped); _diag?.Invoke($"udp: relay dropped — no same-network destination for {Identity.Display(env.DstId)}"); }
                    }
                    break;
            }
        }
    }

    /// <summary>Plain envelope first (constant magic, no allocation), then each network's stealth box in turn — a
    /// sealed datagram carries no network id, and AEAD tags make a wrong-key open cryptographically negligible.</summary>
    private bool TryParseAnyNetwork(ReadOnlySpan<byte> data, out Wire.Parsed parsed)
    {
        if (Wire.TryParse(data, out parsed))
        {
            return true;
        }

        foreach (var box in _udpBoxes)
        {
            if (box.TryOpen(data, out var inner) && Wire.TryParse(inner, out parsed))
            {
                return true;
            }
        }

        parsed = default;
        return false;
    }

    /// <summary>Relay a frame verbatim to its destination's observed endpoint. Cross-network frames are dropped, not
    /// forwarded: the envelope names only node ids, so isolation has to be enforced here from the membership tables —
    /// a member of net A can at worst push bytes that net B's member will fail to decrypt (AEAD), never reach one.</summary>
    private bool RelayTo(byte[] dstId, byte[] originalDatagram, byte[] srcId)
    {
        (Net N, Member M)? target = null, source = null;
        lock (_gate)
        {
            foreach (var n in _nets.Values)
            {
                if (n.Members.TryGetValue(Identity.Display(dstId), out var m)) { target = (n, m); break; }
            }

            if (srcId.Length == 16)
            {
                foreach (var n in _nets.Values)
                {
                    if (n.Members.TryGetValue(Identity.Display(srcId), out var s)) { source = (n, s); break; }
                }
            }
        }
        var dst = target?.M;
        if (dst is null || (dst.DataLink is null && dst.ObservedUdp is null))
        {
            return false; // no known destination (or none in this server's networks) -> drop
        }

        if (source is not null && target is not null && source.Value.N != target.Value.N)
        { _diag?.Invoke($"udp: cross-network relay blocked: {Identity.Display(srcId)} ({source.Value.N.Id}) -> {Identity.Display(dstId)} ({target.Value.N.Id})"); return false; }
        return Deliver(dst, originalDatagram);
    }

    /// <summary>Transport-aware delivery (plan tcp-data-transport): the member's data-link when one is bound (enqueue
    /// never blocks), else UDP to its observed endpoint, else drop. Verbatim either way — the server forwards with no
    /// re-encoding and no special relay message type.</summary>
    private bool Deliver(Member target, byte[] datagram)
    {
        if (target.DataLink is { } link && link.TryEnqueue(datagram))
        {
            return true;
        }

        var ep = target.ObservedUdp;
        if (ep is null)
        {
            return false;
        }

        _udp.Send(datagram, ep);
        return true;
    }

    // ---- Data plane (TCP data-links, plan tcp-data-transport) -------------------------

    /// <summary>Validates a <see cref="DataLinkHello"/> (registered node, constant-time token match) and replies
    /// <see cref="DataLinkAccepted"/> through the mode-aware control stream. Null = refused (the caller closes).</summary>
    private async Task<Member?> AcceptDataLinkAsync(DataLinkHello hello, Stream stream, string remote, CancellationToken ct)
    {
        var who = hello.NodeIdHex ?? "";
        var shortId = who[..Math.Min(8, who.Length)];
        if (!_enableDataLink)
        {
            _diag?.Invoke($"data-link: {remote} node={shortId} refused — data-links disabled on this server");
            return null;
        }

        Member? member = null;
        byte[]? expected = null;
        lock (_gate)
        {
            foreach (var n in _nets.Values)
            {
                if (n.Members.TryGetValue(who, out var m))
                {
                    member = m;
                    expected = m.DataToken;
                    break;
                }
            }
        }

        byte[] provided;
        try { provided = Convert.FromHexString(hello.Token ?? ""); }
        catch (FormatException) { provided = []; }

        if (member is null || expected is null || !CryptographicOperations.FixedTimeEquals(expected, provided))
        {
            _diag?.Invoke($"data-link: {remote} node={shortId} refused — {(member is null ? "node not registered" : "token mismatch")}");
            return null;
        }

        await ControlFraming.WriteAsync(stream, new DataLinkAccepted(), ct).ConfigureAwait(false); // before the link's writer exists: nothing else writes this socket yet
        return member;
    }

    /// <summary>Runs an accepted data-link: binds it to the member (replacing and closing any previous link), then reads
    /// <see cref="DataLinkFraming"/> frames off the RAW socket and relays them exactly like the UDP default branch.
    /// Frames whose srcId is not the bound node are dropped (anti-spoof); WhoAmI is meaningless here and ignored.</summary>
    private async Task DataLinkLoopAsync(Member member, TcpClient client, string remote, CancellationToken ct)
    {
        var raw = client.GetStream();
        var link = new DataLink(client, raw, () => Interlocked.Increment(ref _linkDropped));
        DataLink? old = null; Net? net = null; bool hadUdp = false;
        lock (_gate)
        {
            foreach (var n in _nets.Values)
            {
                if (n.Members.TryGetValue(member.NodeIdHex, out var cur) && ReferenceEquals(cur, member))
                {
                    net = n;
                    break;
                }
            }

            if (net is not null)
            {
                old = member.DataLink;
                member.DataLink = link;
                hadUdp = member.ObservedUdp is not null;
                member.ObservedUdp = null; // a tcp node is reached over its link — never advertise a stale UDP endpoint for it
            }
        }
        old?.Close();
        if (net is null)
        {
            link.Close(); // removed between hello and bind
            return;
        }

        _diag?.Invoke($"data-link: {remote} bound to node={member.NodeIdHex[..Math.Min(8, member.NodeIdHex.Length)]}{(old is not null ? " (replaced previous link)" : "")}");
        if (hadUdp)
        {
            Broadcast(net, new PeerJoined { Peer = ToEntry(member) }, except: member.NodeIdHex); // directory refresh without the dropped UDP endpoint
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await DataLinkFraming.ReadAsync(raw, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    break; // clean EOF
                }

                member.LastSeenUtc = DateTime.UtcNow; // link traffic proves liveness like control frames do
                if (!TryParseAnyNetwork(frame, out var env))
                {
                    Interlocked.Increment(ref _linkDropped);
                    continue;
                }

                Interlocked.Increment(ref _linkRx);
                if (Identity.Display(env.SrcId) != member.NodeIdHex)
                {
                    Interlocked.Increment(ref _linkDropped); // anti-spoof: a link speaks only for its bound node
                    continue;
                }

                if (env.Type == UdpType.WhoAmI || env.DstId.Length != 16)
                {
                    continue; // no UDP endpoint to report over a TCP link
                }

                if (RelayTo(env.DstId, frame, env.SrcId))
                {
                    Interlocked.Increment(ref _linkRelayed);
                    AccountExitTraffic(env.SrcId, env.DstId, frame.Length);
                }
                else { Interlocked.Increment(ref _linkDropped); _diag?.Invoke($"data-link: relay dropped — no same-network destination for {Identity.Display(env.DstId)}"); }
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

    private void AccountExitTraffic(byte[] srcId, byte[] dstId, int bytes)
    {
        (Net N, Member M)? src = null, dst = null;
        lock (_gate)
        {
            foreach (var n in _nets.Values)
            {
                if (n.Members.TryGetValue(Identity.Display(srcId), out var s))
                {
                    src = (n, s);
                }

                if (n.Members.TryGetValue(Identity.Display(dstId), out var d))
                {
                    dst = (n, d);
                }
            }
        }
        if (src is null || dst is null)
        {
            return;
        }

        if (dst.Value.M.IsGateway)
        {
            var key = $"{src.Value.M.NodeIdHex}:{dst.Value.M.NodeIdHex}";
            var t = _exitTraffic.GetOrAdd(key, _ => new ExitTrafficCounters(0, 0));
            _exitTraffic[key] = t with { TxBytes = t.TxBytes + bytes };
        }
        if (src.Value.M.IsGateway)
        {
            var key = $"{dst.Value.M.NodeIdHex}:{src.Value.M.NodeIdHex}";
            var t = _exitTraffic.GetOrAdd(key, _ => new ExitTrafficCounters(0, 0));
            _exitTraffic[key] = t with { RxBytes = t.RxBytes + bytes };
        }
    }

    /// <summary>Record a node's observed public UDP endpoint; when newly learned or CHANGED, rebroadcast the directory entry
    /// (within its own network) so peers can reach it directly instead of relying on relay. When the endpoint changed from a
    /// previously KNOWN one, also fan out one PunchHint carrying it (plan stale-endpoint-handshake-deadlock: after a peer
    /// restarts with a new NAT binding, peers append it and handshake toward the live port instead of blackholing to the
    /// stale candidate forever). A first observation rides only the PeerJoined entry — no hint kick at join time.</summary>
    private void RecordObserved(byte[] nodeId, IPEndPoint ep)
    {
        (Net N, Member M)? found = null;
        bool firstObservation = false; // true when the endpoint was merely LEARNED now: it rides the PeerJoined entry below — a PunchHint here would only kick join-time handshakes peers don't need yet
        lock (_gate)
        {
            foreach (var n in _nets.Values)
            {
                if (n.Members.TryGetValue(Identity.Display(nodeId), out var mm))
                {
                    if (mm.ObservedUdp is null || !mm.ObservedUdp.Equals(ep))
                    {
                        firstObservation = mm.ObservedUdp is null; // the in-lock comparison IS the dedupe: unchanged probes never reach here at all
                        mm.ObservedUdp = ep; found = (n, mm);
                    }

                    break; // node ids are globally unique: first (only) partition hit wins
                }
            }
        }

        // never to the node itself — a self-directed directory entry makes it create a self-peer and
        // handshake with itself forever (the "session to <self> went stale" log loop)
        if (found is not null)
        {
            Broadcast(found.Value.N, new PeerJoined { Peer = ToEntry(found.Value.M) }, except: Identity.Display(nodeId));

            // plan stale-endpoint-handshake-deadlock: the endpoint genuinely CHANGED from a previously KNOWN one — after a peer restarts with a fresh NAT binding this is what
            // un-sticks peers blackholing to the stale candidate. One PunchHint per change (the comparison above dedupes), same-network only, never self-directed; mirrors OnPunchRequest's emission.
            if (!firstObservation)
            {
                Broadcast(found.Value.N, new PunchHint { FromNodeIdHex = found.Value.M.NodeIdHex, Endpoints = [FromEp(ep)] }, except: Identity.Display(nodeId));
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

    private PeerEntry ToEntry(Member m) => new()
    {
        NodeIdHex = m.NodeIdHex,
        PubKeyHex = m.PubKeyHex,
        OverlayIp = m.OverlayIp,
        Hostname = m.Hostname ?? "",
        Gateway = m.IsGateway,
        Dns = m.ServesDns, // plan gateway-doh-dns: the capability bit rides every directory broadcast
        LanSubnets = m.LanSubnets is { Count: > 0 } l ? [.. l] : null,                   // plan exit-node-lan-access: the advertised LANs ride every directory broadcast too; omitted when empty so old peers keep their exact wire shape
        ClientVersion = string.IsNullOrEmpty(m.ClientVersion) ? null : m.ClientVersion, // omitted on the wire when unknown (old client)
        Endpoints = m.ObservedUdp is null ? [] : [FromEp(m.ObservedUdp)],
    };

    /// <summary>Plan exit-node-lan-access: sanitize a LAN advertisement before it is stored and broadcast — accepted only while the
    /// gateway role is active (same authority rule as <c>ServesDns</c>: a non-gateway never advertises, even with a list), and each
    /// entry must be an acceptable IPv4 CIDR per <see cref="LanCidr"/>. Malformed entries are DROPPED rather than rejecting the whole
    /// registration (a typo in one subnet must not take the exit service down); duplicates collapse to their canonical form.</summary>
    private static List<string>? SanitizeLanSubnets(Register reg)
    {
        if (!reg.Gateway || reg.LanSubnets is not { Count: > 0 } list)
        {
            return null;
        }

        var clean = new List<string>(list.Count);
        foreach (var raw in list)
        {
            if (LanCidr.TryParse(raw, out var parsed) && LanCidr.ValidatePolicy(parsed) is null && !clean.Contains(parsed.Cidr))
            {
                clean.Add(parsed.Cidr); // canonical: host bits masked off — "192.168.50.7/24" and ".0/24" are one subnet
            }
        }

        return clean.Count > 0 ? clean : null;
    }

    private static string RefusedAddr(TcpClient c) => c.Client.RemoteEndPoint is IPEndPoint ep ? $"{ep.Address}:{ep.Port}" : "unknown";

    private static string FromEp(IPEndPoint ep) => $"{ep.Address}:{ep.Port}";
    public static IPEndPoint ParseEp(string s) { var p = s.Split(':'); return new IPEndPoint(IPAddress.Parse(p[0]), int.Parse(p[1])); }

    /// <summary>Broadcast one directory message to every connected member of ONE network (optionally skipping one).</summary>
    private void Broadcast(Net net, ControlMessage msg, string? except)
    {
        List<Member> targets;
        lock (_gate)
        {
            targets = net.Members.Values.Where(m => m.NodeIdHex != except && m.ControlConn is not null).ToList();
        }

        foreach (var t in targets)
        {
            _ = SafeSendAsync(t, msg);
        }
    }

    private static async Task SafeSendAsync(Member target, ControlMessage msg)
    {
        var stream = target.ControlStream; // may be replaced by a re-registration mid-flight; the gate keeps frames atomic per member either way
        if (stream is null || target.ControlConn?.Connected != true)
        {
            return;
        }

        try { await SendOnGateAsync(target, stream, msg, CancellationToken.None).ConfigureAwait(false); }
        catch { /* peer vanished; cleanup happens on its read loop */ }
    }

    /// <summary>Writes one control frame to a member's stream under the member's send gate — broadcasts, registration
    /// replies and pongs run on different threads and would otherwise interleave length-prefixed JSON.</summary>
    private static async Task SendOnGateAsync(Member m, Stream stream, ControlMessage msg, CancellationToken ct)
    {
        await m.SendGate.WaitAsync(ct).ConfigureAwait(false);
        try { await ControlFraming.WriteAsync(stream, msg, ct).ConfigureAwait(false); }
        finally { m.SendGate.Release(); }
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

            List<(Net Net, string Id, TcpClient? Conn)> stale = [];
            lock (_gate)
            {
                foreach (var n in _nets.Values)
                {
                    stale.AddRange(n.Members.Values.Where(m => DateTime.UtcNow - m.LastSeenUtc > _presenceTimeout).Select(m => (n, m.NodeIdHex, m.ControlConn)));
                }
            }

            foreach (var (net, id, conn) in stale)
            {
                RemoveMember(net, id); // directory update + events
                try { conn?.Dispose(); } catch { /* already gone */ } // force the evicted client to observe EOF and re-register — see summary above
                _diag?.Invoke($"presence: node={id[..Math.Min(8, id.Length)]} silent for over {_presenceTimeout.TotalSeconds:0}s — evicted, control connection closed");
            }
        }
    }

    private void RemoveMember(Net net, string nodeIdHex)
    {
        string? overlayIp = null, hostname = ""; bool removedAny = false; Member? gone = null;
        lock (_gate)
        {
            if ((removedAny = net.Members.Remove(nodeIdHex, out var m)))
            {
                gone = m;
                overlayIp = m!.OverlayIp; hostname = m.Hostname ?? "";
                net.Leases[nodeIdHex] = (overlayIp, DateTime.UtcNow); // lease the address for a quick reconnect
            }
        }

        if (!removedAny || gone is null)
        {
            return; // already gone (e.g. a re-registering peer's stale connection closing)
        }

        CloseDataLink(gone);

        Broadcast(net, new PeerLeft { NodeIdHex = nodeIdHex }, except: null);
        PresenceChanged?.Invoke(new MeshPresence(nodeIdHex, hostname, overlayIp, false, "", net.Id));
        RaiseRegistryPresence(false, net, gone);
        if (gone.IsGateway)
        {
            GatewayPresenceChanged?.Invoke(net.Id); // the endpoint is gone — push a null policy so clients drop the mesh DNS
        }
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

    /// <summary>Sends one control message to every connected member of a network (optionally skipping one). The
    /// server-side wiring uses it to push <see cref="DnsPolicy"/> updates after a DNS settings change or a gateway
    /// presence change (plan server-controlled-dns). No-op for an unknown network.</summary>
    public void SendToNetwork(string networkId, ControlMessage msg, string? except = null)
    {
        Net? net;
        lock (_gate)
        {
            net = _nets.TryGetValue(networkId, out var n) ? n : null;
        }

        if (net is null)
        {
            return;
        }

        Broadcast(net, msg, except);
    }

    /// <summary>IDnsPolicyBroadcaster: the web layer's seam for pushing a DNS policy change to members without
    /// depending on this concrete class.</summary>
    public void SendDnsPolicy(string networkId, DnsEndpoint? endpoint) => SendToNetwork(networkId, new DnsPolicy { Dns = endpoint });

    /// <summary>Force-remove a live member (client revocation, plan SPLIT T2): the normal departure path (lease,
    /// PeerLeft, presence events) plus an immediate close of the control connection, so the evicted device observes
    /// EOF now instead of at its next send. False when the node id has no live session in that network.</summary>
    public bool EvictMember(string networkId, string nodeIdHex)
    {
        Net? net; TcpClient? conn;
        lock (_gate)
        {
            net = _nets.TryGetValue(networkId, out var n) ? n : null;
            conn = net is not null && net.Members.TryGetValue(nodeIdHex, out var m) ? m.ControlConn : null;
        }
        if (net is null || conn is null)
        {
            return false;
        }

        RemoveMember(net, nodeIdHex);
        try { conn.Dispose(); } catch { /* already gone */ }
        return true;
    }

    // ---- INetworkRegistry / IDeviceDirectory (management plane) ---------------------------

    public IReadOnlyList<NetworkInfo> GetNetworks()
    {
        lock (_gate)
        {
            return _nets.Values.Select(n => n.Info).ToArray();
        }
    }

    public NetworkInfo? FindNetwork(string networkId)
    {
        lock (_gate)
        {
            return _nets.TryGetValue(networkId, out var n) ? n.Info : null;
        }
    }

    public IReadOnlyList<DeviceStatus> GetDevices(string networkId)
    {
        lock (_gate)
        {
            return _nets.TryGetValue(networkId, out var net)
                ? [.. net.Members.Values.Select(m => ToStatus(net, m))]
                : [];
        }
    }

    public bool TryResolve(string networkId, string deviceName, out string? overlayIp)
    {
        var name = DnsServer.NormalizeName(deviceName); // queries may carry raw casing/dots; stored names are already normalized
        lock (_gate)
        {
            if (_nets.TryGetValue(networkId, out var net))
            {
                foreach (var m in net.Members.Values)
                {
                    if (m.DirectoryName == name)
                    { overlayIp = m.OverlayIp; return true; } // only registered members resolve: offline == NXDOMAIN by construction
                }
            }
        }

        overlayIp = null;
        return false;
    }

    private static DeviceStatus ToStatus(Net net, Member m, TimeSpan presenceTimeout) => new(
        m.NodeIdHex, m.DirectoryName.Length > 0 ? m.DirectoryName : m.Hostname ?? "", m.OverlayIp,
        Online: DateTime.UtcNow - m.LastSeenUtc <= presenceTimeout,
        LastSeenUtc: m.LastSeenUtc,
        PublicEndpoint: m.ObservedUdp is null ? null : FromEp(m.ObservedUdp),
        Gateway: m.IsGateway,
        ClientVersion: m.ClientVersion ?? "",
        Transport: m.DataLink is null ? "udp" : "tcp");

    private DeviceStatus ToStatus(Net net, Member m) => ToStatus(net, m, _presenceTimeout);

    private void RaiseRegistryPresence(bool joined, Net net, Member m)
    {
        Action<DeviceEvent>? handlers;
        lock (_gate)
        {
            handlers = _registryPresence;
        }

        handlers?.Invoke(new DeviceEvent(joined, net.Id, m.NodeIdHex, m.DirectoryName.Length > 0 ? m.DirectoryName : m.Hostname ?? "", m.OverlayIp)); // outside the gate: subscribers may call back into us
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

        // Close live control connections so nodes observe EOF immediately and reconnect elsewhere instead of waiting out a dead link.
        List<Member> members;
        lock (_gate) { members = [.. _nets.Values.SelectMany(n => n.Members.Values)]; _nets.Clear(); }
        foreach (var m in members)
        {
            try { m.ControlConn?.Dispose(); } catch { /* already gone */ }
            CloseDataLink(m);
        }

        _udp.Dispose();
        foreach (var b in _udpBoxes)
        {
            b.Dispose();
        }
    }
}

/// <summary>Flat, serializable projection of one member for the management plane (web UI, tests). A raw server view
/// across ALL networks — the per-network, liveness-evaluated form is <see cref="DeviceStatus"/>. <c>Transport</c> (plan
/// tcp-data-transport) is the member's effective data-plane transport: "tcp" while a data-link is bound, else "udp".</summary>
public sealed record MemberSnapshot(string NodeIdHex, string Name, string OverlayIp, DateTime LastSeenUtc, string? ObservedUdp, bool Gateway, string ClientVersion, string Transport = "udp");
