using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace IdNet.Core;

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
        Action<string>? Diag = null, IReadOnlyList<IPAddress>? DnsServers = null, string? NetworkId = null, string? Name = null, TimeSpan? KeepaliveInterval = null); // DnsServers: resolvers that must be reached THROUGH the tunnel (via the gateway) even in split mode; NetworkId: which hosted network to join — REQUIRED (a node without a record + network is the removed legacy client); Name: device name to register (from the config/invite — becomes the DNS label in the network), falling back to the OS hostname; KeepaliveInterval: idle-peer probe cadence (also scales stale-session detection to 3x)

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
    private Action<string>? Diag => _opt.Diag;
    private long _udpTx, _udpRx;                       // tun-facing UDP frames sent/received (since start)
    private int _reconnects;                           // supervisor reconnect count for log lines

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
    private volatile string? _gatewayNodeId;   // first advertised exit node (full-tunnel default route target)

    /// <summary>Anti-DPI obfuscation box for the UDP plane: seals every outgoing datagram when Options.Stealth is on.
    /// Receivers always dual-parse (plain magic or stealth box), so mixed-mode meshes and verbatim relay both keep working.</summary>
    private readonly StealthBox? _udpBox;

    public MeshNode(KeyPair kp, byte[] psk, ITun tun, Options opt)
    {
        // A node joins a NAMED network with its web-UI-minted identity; the legacy form (no network, local keypair)
        // is gone, so fail here instead of at the server with an opaque refusal.
        if (string.IsNullOrEmpty(opt.NetworkId))
            throw new ArgumentException("Options.NetworkId is required: import a per-client config from the server's web ui (legacy default-network joins without a record are no longer supported)");
        _kp = kp; _psk = psk; _tun = tun; _opt = opt;
        if (opt.KeepaliveInterval is { } ka) { _keepaliveInterval = ka; _staleSessionAfter = TimeSpan.FromTicks(ka.Ticks * 3); } // tests shrink both together; production keeps the calm default
        NodeIdHex = Identity.Display(kp.Id);
        if (opt.Stealth) _udpBox = new StealthBox(StealthBox.DeriveKey(psk, "idnet-stealth-udp-v1"));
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
        if (gateway) { peer.IsGateway = true; _gatewayNodeId ??= nodeIdHex; } // remember an exit node for full-tunnel default routing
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
    public bool HasGateway => _gatewayNodeId is not null;

    // ---- TUN -> encrypted UDP --------------------------------------------------------

    private async ValueTask OnTunPacketAsync(byte[] pkt, int len, CancellationToken ct)
    {
        var span = pkt.AsSpan(0, len);
        var ip = ExtractDestination(span);
        if (ip is null) return;

        // A mesh member's overlay IP -> that peer. Otherwise, in full-tunnel mode with an advertised exit node, send it there.
        Peer? peer;
        if (_ipToNode.TryGetValue(ip, out var nodeIdHex))
            peer = _peers.GetOrAdd(nodeIdHex, id => new Peer(Array.Empty<byte>()) { NodeIdHex = id });
        else if (_gatewayNodeId is not null && _peers.TryGetValue(_gatewayNodeId, out var gw) && (_opt.FullTunnel || _opt.DnsServers?.Contains(ip) == true))
            peer = gw; // internet-bound default route via the exit node (it forwards + NATs out its WAN); configured resolvers too, even in split mode
        else { var b = ip.GetAddressBytes(); if (b[0] == 100 && (b[1] & 0xC0) == 64) Diag?.Invoke($"tun: drop {ip} — no such peer in directory (stale overlay IP or member left)"); return; } // 100.64.0.0/16

        await SendIpPacketAsync(peer, span.ToArray(), ct).ConfigureAwait(false);
    }

    private async Task SendIpPacketAsync(Peer peer, byte[] ipPacket, CancellationToken ct)
    {
        if (!peer.SessionReady)
        {
            // Buffer until the handshake completes — bounded drop-oldest so a permanently unreachable peer cannot grow memory.
            lock (peer.OutQueue)
            {
                if (peer.OutQueue.Count >= MaxQueuedPackets) peer.OutQueue.Dequeue();
                peer.OutQueue.Enqueue(ipPacket);
            }
            await StartHandshakeAsync(peer, ct).ConfigureAwait(false);
            return;
        }

        var frame = peer.Send!.Seal(ipPacket);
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
        // Seal unless the peer has shown it can't open sealed frames: a stealth-off peer holds no box, so a sealed frame
        // to it would be silently dropped on the far side (and its handshake would never complete). Unknown peer (first
        // frame) -> seal: that is what a stealth member asked for, and any PSK-holding peer can open it.
        if (_udpBox is not null && (peer?.LastRxSealed ?? true)) datagram = _udpBox.Seal(datagram, 32); // cap padding so envelope+body stays under the MTU

        if (type == UdpType.Data && peer is not null) peer.LastDataTxUtc = DateTime.UtcNow; // feeds the stale-session detector

        if (!_opt.ForceRelay && peer?.DirectEp is not null)
        {
            await _udp.SendAsync(datagram, peer.DirectEp, ct).ConfigureAwait(false);
            Diag?.Invoke($"udp: send {type} to {dstNodeIdHex} via direct {peer.DirectEp}");
        }
        else if (!_opt.ForceRelay && peer is not null && !peer.LastRxViaRelay && FirstRoutableEndpoint(peer) is { } ep)
        {
            await _udp.SendAsync(datagram, ep, ct).ConfigureAwait(false); // try first known candidate directly
            Diag?.Invoke($"udp: send {type} to {dstNodeIdHex} via candidate {ep}");
        }
        else
        {
            await _udp.SendAsync(datagram, _opt.ServerUdp, ct).ConfigureAwait(false);      // relay through the server
            Diag?.Invoke($"udp: send {type} to {dstNodeIdHex} via relay {_opt.ServerUdp}");
        }
        Interlocked.Increment(ref _udpTx);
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
            Diag?.Invoke($"udp: recv {env.Type} from {Identity.Display(env.SrcId)} @ {r.RemoteEndPoint}");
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
                    case UdpType.Ping: await OnPing(env.SrcId, r.RemoteEndPoint).ConfigureAwait(false); break;
                    case UdpType.Pong: OnPong(env.SrcId, r.RemoteEndPoint); break;
                }
            }
            catch (CryptographicFailure) { /* forged handshake/data -> drop */ }
        }
    }

    private async Task OnHandshakeInit(byte[] srcId, byte[] m1, IPEndPoint from, bool sealedRx)
    {
        var (done, msg2) = Handshake.Respond(m1.ToArray(), _kp.Private); // throws if forged -> ignore silently upstream? guard:
        var peer = GetOrCreatePeer(srcId, done.PeerStaticPub);

        lock (peer)
        {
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
        Diag?.Invoke($"udp: secure channel to {nodeIdHex} established"); // path (direct vs relay) becomes visible from the first OnData line below
        await FlushQueueAsync(peer).ConfigureAwait(false); // deliver IP packets buffered during the handshake
    }

    private async Task OnData(byte[] srcId, byte[] frame, IPEndPoint from)
    {
        var nodeIdHex = Identity.Display(srcId);
        if (!_peers.TryGetValue(nodeIdHex, out var peer)) return;

        byte[]? ipPacket;
        lock (peer) ipPacket = peer.Recv?.Open(frame); // null on auth failure / replay -> drop
        if (ipPacket is null) { Diag?.Invoke($"udp: data from {nodeIdHex} failed auth/replay (recv={(peer.Recv is null ? "null" : "set")}) — dropped"); return; }

        peer.LastEncryptedRxUtc = DateTime.UtcNow; // the frame authenticated: this peer's session keys are live
        if (!from.Equals(_opt.ServerUdp)) { var wasRelayOnly = peer.DirectEp is null; peer.DirectEp ??= from; if (wasRelayOnly) Diag?.Invoke($"udp: direct path to {nodeIdHex} via {from} (hole punched — no more relay)"); }

        // A zero-length payload is an encrypted keepalive probe, not an IP packet: answer in kind so the sender sees
        // authenticated life, and never hand it to the TUN stack.
        if (ipPacket.Length == 0)
        {
            var send = peer.Send; // may be torn down concurrently by the sweep — then there is nothing to seal with
            if (send is not null) await SendFrameAsync(UdpType.Data, nodeIdHex, send.Seal(KeepaliveProbe), peer, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        _tun.Write(ipPacket);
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

            foreach (var peer in _peers.Values)
            {
                if (peer.SessionLooksStale(_staleSessionAfter))
                {
                    // Drop only the dead session and its confirmed-direct shortcut — the directory's endpoint list stays:
                    // a restarted peer usually re-appears there with a fresh address, and relay covers us meanwhile.
                    lock (peer) { peer.Send = null; peer.Recv = null; peer.Pending = null; }
                    peer.DirectEp = null;
                    Diag?.Invoke($"udp: session to {peer.NodeIdHex} went stale (no authenticated reply for {(int)_staleSessionAfter.TotalSeconds}s) — torn down, re-handshaking on next packet");
                    continue; // let the directory repopulate endpoints before probing
                }

                if (!peer.SessionReady && peer.PubKey.Length != Crypto.KeyLen) continue; // placeholder without an identity: nothing we can do yet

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
            Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);

            // Exactly one read is ever in flight per stream: starting a second would corrupt the length-prefixed framing.
            var pendingRead = StartPendingRead(_controlStream!, ct);
            while (!ct.IsCancellationRequested)
            {
                if (await Task.WhenAny(pendingRead, Task.Delay(PingInterval)).ConfigureAwait(false) != pendingRead)
                {
                    // Idle interval elapsed: heartbeat out, and check whether replies have stopped coming back.
                    bool pingFailed = false;
                    try { await ControlWriteAsync(new ControlPing(), CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception e) when (e is IOException or ObjectDisposedException) { pingFailed = true; }

                    if (pingFailed) { Diag?.Invoke("control: ping write failed — link is dead, reconnecting"); break; } // dead link -> reconnect below
                    if (DateTime.UtcNow.Ticks - Volatile.Read(ref _lastControlActivityUtcTicks) >= DeadLinkTimeout.Ticks) { Diag?.Invoke($"control: no reply for {(int)DeadLinkTimeout.TotalSeconds}s — treating as half-open, reconnecting"); break; }
                    continue; // pendingRead stays in flight across the ping
                }

                ControlMessage? msg;
                try { msg = await pendingRead.ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // shutting down, not a link problem
                catch (Exception e) { Diag?.Invoke($"control: read error — {e.GetType().Name}: {e.Message}"); break; } // link dropped -> reconnect below
                if (msg is null) { Diag?.Invoke("control: server closed the connection (clean EOF), reconnecting"); break; }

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
                        PeerPresenceChanged?.Invoke(new MeshPresence(left.NodeIdHex, gone.Hostname ?? "", gone.OverlayIp?.ToString(), false));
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

                pendingRead = StartPendingRead(_controlStream!, ct); // next frame only after consuming this one
            }

            if (ct.IsCancellationRequested) return;

            // A dead link kills any in-flight update download: fail it (partial file deleted, the host's await
            // throws) so nobody waits on a TCS whose frames will never arrive. The re-register below re-offers
            // the same update, so the user can simply retry.
            var deadDl = Interlocked.Exchange(ref _activeDownload, null);
            deadDl?.OnLinkLost();

            try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2)); // server may be briefly down or restarting

            var dead = Interlocked.Exchange(ref _control, null); // close the broken socket so the server observes our departure...
            try { dead?.Dispose(); } catch { /* already gone */ }
            Diag?.Invoke($"tcp: reconnect attempt #{++_reconnects} to {_opt.ServerControlTcp}…");
            try
            {
                var (client, stream) = await ConnectAndRegisterAsync(ct).ConfigureAwait(false); // ...only after the new session is live
                _control = client;
                Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);
                _controlStream = stream;
                backoff = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) { return; } // shutting down mid-reconnect
            catch (Exception e) when (!ct.IsCancellationRequested) { Diag?.Invoke($"tcp: reconnect attempt #{_reconnects} failed — {e.Message}; retrying with backoff"); /* unreachable server / bad PSK */ }
        }
    }

    /// <summary>Periodically ask the server for our observed public endpoint so peers can reach us directly.</summary>
    private async Task WhoAmILoopAsync(CancellationToken ct)
    {
        var probe = Wire.Encode(UdpType.WhoAmI, _kp.Id, Array.Empty<byte>(), ReadOnlySpan<byte>.Empty);
        if (_udpBox is not null) probe = _udpBox.Seal(probe, 32);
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

    // Stamps SO_MARK on a socket so an ip rule can route idnet's own traffic around the TUN (full-tunnel loop avoidance). Needs CAP_NET_ADMIN.
    private const int SolSocket = 1, SoMark = 36; // SOL_SOCKET / SO_MARK (Linux)

    [DllImport("libc", SetLastError = true)]
    private static extern int setsockopt(int sockfd, int level, int optname, ref int optval, uint optlen);

    private static void TryMark(Socket s)
    {
        try
        {
            // .NET exposes no public fd; read the internal socket handle (stable for this pinned TFM) to call setsockopt.
            const BindingFlags NP = BindingFlags.NonPublic | BindingFlags.Instance;
            object? raw = typeof(Socket).GetProperty("InternalSafeHandle", NP)?.GetValue(s) ?? typeof(Socket).GetField("_handle", NP)?.GetValue(s);
            if (raw is System.Runtime.InteropServices.SafeHandle sh && !sh.IsInvalid)
            {
                int fd = checked((int)(nint)sh.DangerousGetHandle()), mark = SocketMark, len = sizeof(int);
                setsockopt(fd, SolSocket, SoMark, ref mark, (uint)len); // best-effort: ignored without CAP_NET_ADMIN
            }
        }
        catch { /* full-tunnel loop-avoidance won't apply on this host */ }
    }

    private static IPEndPoint ParseEp(string s) { var p = s.Split(':'); return new IPEndPoint(IPAddress.Parse(p[0]), int.Parse(p[1])); }

    public async ValueTask DisposeAsync()
    {
        _udp.Dispose();
        _control?.Dispose(); // closing the control socket makes the server observe our departure and broadcast PeerLeft
        _udpBox?.Dispose();
        await Task.CompletedTask;
    }
}
