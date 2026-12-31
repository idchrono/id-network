using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using IdNet.Core.Crypto;
using IdNet.Core.Dns;
using IdNet.Core.Protocol;

namespace IdNet.Core.Mesh;

using Crypto = IdNet.Core.Crypto.Crypto; // the class — from within IdNet.Core.* a bare `Crypto` would bind to namespace IdNet.Core.Crypto (enclosing-namespace lookup) instead

/// <summary>Per-peer link state: identity, directory attributes, and the established session (if any).</summary>
internal sealed class Peer(byte[] pubKey)
{
    public required string NodeIdHex { get; init; }
    public byte[] PubKey = pubKey;
    public IPAddress? OverlayIp;
    public IPAddress? OverlayIpv6;                   // spec #639: the peer's /128 overlay IPv6 (null for a v4-only member) — the v6 half of the overlay→peer index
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

    // Peer-session rekey (spec #636): when a completed re-handshake replaces the key pair, the replaced
    // receive cipher is retained as a generation that keeps opening frames until its own grace ends — a
    // frame sealed under the old send key, still in flight when the peer switched, is not lost. Newest
    // first, capped at DatagramPlane.MaxReceiveGenerations. Only touched under `lock (peer)` — the same
    // serialization OnData's open already rides (CipherState's check-and-mark is not atomic, and the
    // replaced ciphers are not disposed: an open may still be running on them).
    private sealed record RxGeneration(CipherState Cipher, DateTime UntilUtc);
    private RxGeneration[] _rxGrace = [];

    // Clock discipline (spec #651): the peer-session grace/deadline fields below — and the retained
    // generations' `UntilUtc` — ride the WALL clock (`DateTime.UtcNow`), one discipline end to end:
    // `Peer`'s established choice, shared with its whole timestamp family (`LastSpoofDiagUtc` up top)
    // and the staleness comparisons (`SessionLooksStale`/`PeerOnline`). `DatagramPlane`'s per-
    // generation grace is the monotonic outlier (`Environment.TickCount64`); aligning these to it
    // would mix clock types inside the stuck-rekey retry-horizon decision, which reads the wall-clock
    // `LastHandshakeAttemptUtc` and arms `NextRekeyUtc` from that horizon (`MeshNode`). Bound: a
    // clock step can only fire a rekey, a grace expiry or a stale teardown early or late — the
    // session keeps working on the old keys until a rekey completes and the grace/retry machinery
    // bounds the exposure; nothing is lost uncounted.
    public DateTime LastHandshakeAttemptUtc;      // gates re-initiation of a stalled handshake
    public DateTime LastEncryptedRxUtc = DateTime.UtcNow;  // last frame that AUTHENTICATED from this peer — the staleness clock
    public DateTime LastDataTxUtc;                // last Data frame we sent it ("we're talking, they answer nothing" detector)
    public DateTime LastKeepaliveTxUtc;           // last keepalive probe we sent (throttle replies to avoid ping-pong)
    public DateTime NextRekeyUtc;                 // when the current key set reaches end of life (spec #636); default = not armed / rekey off

    /// <summary>True when a session exists but authenticated replies stopped while we keep sending: the peer most
    /// likely restarted (its replay window/keys reset), so every frame we send fails its AEAD silently forever.</summary>
    public bool SessionLooksStale(TimeSpan staleAfter) =>
        Send is not null && Recv is not null
        && LastDataTxUtc > LastEncryptedRxUtc
        && DateTime.UtcNow - LastEncryptedRxUtc >= staleAfter;

    public bool SessionReady => Send is not null && Recv is not null;

    /// <summary>Install a completed handshake's key pair — no in-place reset, fresh <see cref="CipherState"/>
    /// instances (crypto-and-handshake.md → Transport frames). The send side switches atomically (a seal
    /// already running finishes under the old key — the peer still accepts that key for the grace); the
    /// receive side installs the new generation and retains the replaced one until its own grace ends
    /// (#631's per-generation pattern, on <see cref="DatagramPlane"/>, here on the peer session's pair —
    /// spec #636). Returns true when the pair replaced a LIVE session — a rekey — false on the first
    /// install. Caller holds <c>lock (peer)</c>.</summary>
    public bool InstallSessionKeys(byte[] sendKey, byte[] recvKey, TimeSpan grace)
        => InstallSessionKeys(sendKey, new CipherState(recvKey), grace);

    /// <summary>#681: the receive-cipher form — installs a ready <see cref="CipherState"/> as the receive side
    /// instead of building a fresh one from a raw key. The pending-responder materialization hands over the very
    /// cipher that opened the completing Data frame, so its replay window already carries that frame's counter and
    /// the frame is not replayable through the fresh-entry boundary (a fresh cipher would re-admit it). The send
    /// side is always fresh (the responder has sent nothing under these keys yet). Caller holds <c>lock (peer)</c>.</summary>
    public bool InstallSessionKeys(byte[] sendKey, CipherState recv, TimeSpan grace)
    {
        var rekeyed = SessionReady;
        if (Recv is { } replaced)
        {
            var now = DateTime.UtcNow;
            var next = new RxGeneration[unchecked(_rxGrace.Length + 1)];
            next[0] = new RxGeneration(replaced, now + grace); // the replaced generation earns its grace from NOW (#631)
            for (var i = 0; i < _rxGrace.Length; i++)
            {
                next[i + 1] = _rxGrace[i]; // deeper generations keep the deadline they earned when they were replaced (they expire earliest — oldest first)
            }

            _rxGrace = TrimRxGrace(next, now);
        }

        Send = new CipherState(sendKey);
        Recv = recv;
        return rekeyed;
    }

    /// <summary>Open one inbound Data frame: the current receive cipher first, then every retained
    /// generation still inside its grace (newest first — an honest frame is the current key or one of the
    /// recent ones). Null on a bad tag, a replay or an expired generation — the caller counts the frame
    /// (<c>RxAuthFailed</c>), it is never dropped silently. Caller holds <c>lock (peer)</c>.</summary>
    public byte[]? OpenInbound(ReadOnlySpan<byte> frame)
    {
        var opened = Recv?.Open(frame);
        if (opened is not null)
        {
            return opened;
        }

        var now = DateTime.UtcNow;
        foreach (var generation in _rxGrace)
        {
            if (now >= generation.UntilUtc)
            {
                continue; // expired generation — pruned at the next install
            }

            opened = generation.Cipher.Open(frame);
            if (opened is not null)
            {
                return opened;
            }
        }

        return null;
    }

    /// <summary>Tear the session down (the stale-session detector: the peer restarted or vanished): the
    /// keys go, and with them the retained receive generations — a fresh session starts a fresh lineage
    /// (spec #636). Caller holds <c>lock (peer)</c>.</summary>
    public void TearDownSession()
    {
        Send = null;
        Recv = null;
        Pending = null;
        _rxGrace = [];
    }

    /// <summary>Drop expired generations and the oldest past <see cref="DatagramPlane.MaxReceiveGenerations"/>
    /// — the bound on memory and on the worst-case open work per frame (one AEAD open per retained
    /// generation). Caller holds <c>lock (peer)</c>.</summary>
    private static RxGeneration[] TrimRxGrace(RxGeneration[] generations, DateTime now)
    {
        var keep = generations.Length;
        while (keep > 0 && generations[keep - 1].UntilUtc <= now)
        {
            keep--; // expired (oldest first — the list is newest first)
        }

        if (keep > DatagramPlane.MaxReceiveGenerations)
        {
            keep = DatagramPlane.MaxReceiveGenerations; // over the cap: the oldest generations go first
        }

        return keep == generations.Length ? generations : generations.AsSpan(0, keep).ToArray();
    }
}

/// <summary>The member-directory cluster (#294 slice 4): who belongs to this network — the peer directory, the overlay
/// index, the advertising gateways and their anchors — plus the registration-snapshot reconcile (spec #251), the outage
/// cache (plan lan-direct #178), the LAN-claim swap behind the on-link predicate, and the display projections. The
/// collaborator touches only the context plus the commands the façade wires: the presence and gateway-selection events
/// it may raise, the registration's overlay assignment the cache persists, and the instance's stale-session window —
/// no back-reference to <see cref="MeshNode"/>.</summary>
internal sealed class PeerDirectory(
    MeshNodeContext ctx,
    Func<(string? OverlayIp, string? OverlaySubnet)> overlay,
    Action<MeshPresence>? presenceChanged,
    Action? gatewaysChanged,
    Func<TimeSpan>? staleSessionAfter)
{
    private readonly MeshNodeContext _ctx = ctx;
    private readonly Func<(string? OverlayIp, string? OverlaySubnet)> _overlay = overlay; // our registration's assignment, for the outage cache
    private readonly Action<MeshPresence>? _presenceChanged = presenceChanged;            // the façade's PeerPresenceChanged edge
    private readonly Action? _gatewaysChanged = gatewaysChanged;                          // the façade's gateway-selection re-fire
    private readonly Func<TimeSpan>? _staleSessionAfter = staleSessionAfter;              // the instance's stale-session window (the keepalive knob may shrink it)

    private readonly ConcurrentDictionary<string, Peer> _peers = new();          // nodeIdHex -> peer
    private readonly ConcurrentDictionary<IPAddress, string> _ipToNode = new();  // overlay IP -> nodeIdHex
    private volatile string? _gatewayNodeId;   // first advertised exit node (default-route anchor)
    private readonly ConcurrentDictionary<string, Peer> _gateways = new();       // nodeIdHex -> peer for every peer currently advertising exit
    private volatile string? _preferredGatewayNodeId; // user-selected preferred gateway (null = auto-pick)

    /// <summary>Façade accessors (#294 slice 4): <see cref="MeshNode"/> keeps one-line forwarders so every remaining
    /// call site — the transport cluster included — reads and writes exactly the state this collaborator owns.</summary>
    internal ConcurrentDictionary<string, Peer> Peers => _peers;
    internal ConcurrentDictionary<IPAddress, string> IpToNode => _ipToNode;
    internal ConcurrentDictionary<string, Peer> Gateways => _gateways;
    internal string? GatewayNodeId { get => _gatewayNodeId; set => _gatewayNodeId = value; }
    internal string? PreferredGatewayNodeId { get => _preferredGatewayNodeId; set => _preferredGatewayNodeId = value; }

    private Action<string>? Diag => _ctx.Opt.Diag;

    // ---- LAN direct plane (plan lan-direct #178) -------------------------------------------------------------

    /// <summary>Cache TTL for the local-prefix enumeration behind the on-link predicate: interfaces come and go
    /// (Wi-Fi ↔ cable), and a directory update forces a refresh too — but not per packet.</summary>
    private static readonly TimeSpan LocalPrefixTtl = TimeSpan.FromSeconds(30);

    private DateTime _localPrefixesAtUtc = DateTime.MinValue;
    private IReadOnlyList<(uint Net, int Len)> _localPrefixes = [];

    /// <summary>The on-link address set: live non-loopback, non-TUN IPv4 prefixes, or the injected snapshot (tests).
    /// <paramref name="LocalSubnetsProvider"/> (Options) returns CIDR strings; a malformed entry is skipped.</summary>
    private IReadOnlyList<(uint Net, int Len)> LocalPrefixes()
    {
        if (_ctx.Opt.LocalSubnetsProvider is { } provider)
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
    internal bool IsOnLink(IPAddress ip)
    {
        var u = Ipv4Cidr.ToUInt32(ip);
        return LocalPrefixes().Any(p => IpInPrefix(u, p.Net, p.Len));
    }

    /// <summary>Plan lan-direct #178, spec step 4: persist the directory (own assignment + members with their LAN claims)
    /// so a later session can open peer sessions from the LAN while the server is unreachable. Fire-and-forget durable:
    /// any I/O failure only costs the outage feature, never the live data plane. Disabled without a path or with direct=off.</summary>
    private void WriteCache()
    {
        if (!_ctx.Opt.Direct || _ctx.Opt.DirectoryCachePath is not { Length: > 0 } path)
        {
            return;
        }

        try
        {
            var peers = _peers.Values
                .Where(p => p.PubKey.Length == Crypto.KeyLen) // an identity we cannot authenticate a handshake against is not worth an outage entry
                .Select(p => new CachedPeer(p.NodeIdHex, Convert.ToHexString(p.PubKey), p.OverlayIp?.ToString(), p.Hostname, p.LanCandidates.Count > 0 ? [.. p.LanCandidates.Select(c => c.ToString()!)] : null))
                .ToArray();
            var (overlayIp, overlaySubnet) = _overlay(); // our own assignment comes from the façade's registration state (#294 slice 4 wiring)
            MeshDirectoryCache.Save(path, new CachedDirectory(overlayIp, overlaySubnet, peers));
        }
        catch (Exception e)
        {
            _ctx.DiagThrottle.Log(Diag, "lan-cache", $"lan: directory cache write failed ({e.Message}) — outage mode will start empty");
        }
    }

    /// <summary>Seed members from the outage cache (plan lan-direct #178). Only the LOCAL node's view of the world is
    /// restored — identity, overlay address, LAN claims — sessions are never cached (the point of the outage handshake
    /// is to build a fresh one). Entries are placeholders the directory will re-confirm or replace.</summary>
    internal void RestoreFromCache()
    {
        if (!_ctx.Opt.Direct || _ctx.Opt.DirectoryCachePath is not { Length: > 0 } path)
        {
            return;
        }

        var cached = MeshDirectoryCache.Load(path);
        if (cached is null)
        {
            return;
        }

        var restored = 0;
        foreach (var p in cached.Peers)
        {
            if (p.NodeIdHex == _ctx.NodeIdHex || !p.PubKeyHex.All(c => Uri.IsHexDigit(c)) || p.PubKeyHex.Length != Crypto.KeyLen * 2)
            {
                continue; // a cache we wrote ourselves should not contain these — a hand-edited one is treated as junk
            }

            ApplyPeer(p.NodeIdHex, Convert.FromHexString(p.PubKeyHex), p.OverlayIp, p.Hostname, lanAddresses: p.LanAddresses ?? []); // spec #639: the outage cache carries no v6 half — the first registration re-confirms it
            restored++;
        }

        if (restored > 0)
        {
            WriteCache(); // once for the whole restore, not once per member (spec #321 item 9)
        }

        Diag?.Invoke($"lan: outage cache restored — {cached.Peers.Length} member(s) from {path}");
    }

    /// <summary>The registration-snapshot loop plus the spec #251 directory reconcile — moved whole out of the façade's
    /// ApplyRegistration (#294 slice 4).</summary>
    internal void ApplySnapshot(IReadOnlyList<PeerEntry> snapshot)
    {
        foreach (var p in snapshot)
        {
            ApplyPeer(p.NodeIdHex, Convert.FromHexString(p.PubKeyHex), p.OverlayIp, p.Hostname, p.Gateway, p.ClientVersion, lanAddresses: p.LanAddresses ?? [], transport: p.Transport, overlayIpv6Str: p.OverlayIpv6); // plan lan-direct #178: the directory's LAN endpoint claims (empty = none); plan tcp-badge #186: the declared transport (null = udp); spec #639: the member's /128 overlay IPv6 (null = v4-only member)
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
        // by itself, but the data plane does: SessionLooksStale wants a Data frame sent AFTER the last authenticated receive,
        // and the keepalive probes count as sent Data frames — so even an idle session to a vanished peer is torn down within
        // ~3x KeepaliveInterval by its own unanswered probes, and the guarded entry is pruned by the next registration's
        // reconcile (or re-added by PeerJoined).
        // The mirror race INSIDE the guard: a member that registered after this snapshot was built, whose PeerJoined has not
        // been processed yet and whose entry only the data plane created, is sessionless and snapshot-absent — it is pruned
        // with a spurious presence-left and a torn handshake, then re-added by that PeerJoined. The window is snapshot build
        // → prune (milliseconds); closing it would mean touching the handshake path, which is wider than this fix.
        var snapshotIds = new HashSet<string>(snapshot.Select(p => p.NodeIdHex), StringComparer.Ordinal);
        foreach (var stale in _peers.ToArray())
        {
            if (stale.Key != _ctx.NodeIdHex && !stale.Value.SessionReady && !snapshotIds.Contains(stale.Key) && _peers.TryRemove(stale.Key, out var gone))
            {
                RemoveDepartedPeer(stale.Key, gone, writeCache: false); // the one write below covers the prune too
            }
        }

        WriteCache(); // ONE write per snapshot (spec #321 item 9) — the outage cache follows the reconciled directory — the snapshot plus any guarded live-sessioned entry it does not carry yet (plan lan-direct #178, spec #251)
    }

    /// <summary>One directory change from the event path (a live <c>PeerJoined</c>): apply it and rewrite the outage cache.</summary>
    internal void UpsertPeer(string nodeIdHex, byte[] pub, string? overlayIpStr, string? hostname, bool gateway = false, string? clientVersion = null, IReadOnlyList<string>? lanAddresses = null, string? transport = null, string? overlayIpv6Str = null)
    {
        ApplyPeer(nodeIdHex, pub, overlayIpStr, hostname, gateway, clientVersion, lanAddresses, transport, overlayIpv6Str);
        WriteCache(); // join / address / LAN-claim change: keep the outage cache current (plan lan-direct #178)
    }

    /// <summary>Apply one member to the directory WITHOUT touching the outage cache: the batch paths (snapshot, restore) write
    /// the cache once when the whole batch is in — it is a whole-file rewrite (spec #321 item 9).</summary>
    private void ApplyPeer(string nodeIdHex, byte[] pub, string? overlayIpStr, string? hostname, bool gateway = false, string? clientVersion = null, IReadOnlyList<string>? lanAddresses = null, string? transport = null, string? overlayIpv6Str = null)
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

        if (overlayIpv6Str is not null && IPAddress.TryParse(overlayIpv6Str, out var ip6)) // spec #639: the /128 overlay IPv6 indexes the same map — IPAddress keys carry both families
        {
            peer.OverlayIpv6 = ip6;
            _ipToNode[ip6] = nodeIdHex;
        }
    }

    /// <summary>Departure bookkeeping for a peer already removed from <see cref="_peers"/>: overlay/gateway indexes, the
    /// outage cache, its direct escape routes, the gateway anchors, and the presence event. ONE path serves both departures
    /// the directory can see — the live <c>PeerLeft</c> broadcast and the registration-snapshot reconcile (spec #251: a
    /// member that left while this node was offline vanishes with exactly the bookkeeping the live broadcast would have done).</summary>
    internal void RemoveDepartedPeer(string nodeIdHex, Peer gone, bool writeCache = true)
    {
        if (gone.OverlayIp is not null)
        {
            // Value-checked: the reconcile prunes AFTER the snapshot upsert and an overlay IP can be reassigned (a server
            // restart hands the same address to another member), so the map may already name the NEW owner — dropping that
            // entry blackholes the live member until its own re-registration. Only the departed peer's own mapping goes.
            _ipToNode.TryRemove(new KeyValuePair<IPAddress, string>(gone.OverlayIp, nodeIdHex));
        }

        if (gone.OverlayIpv6 is not null) // spec #639: the v6 half leaves with the same value-check
        {
            _ipToNode.TryRemove(new KeyValuePair<IPAddress, string>(gone.OverlayIpv6, nodeIdHex));
        }

        _gateways.TryRemove(nodeIdHex, out _);
        if (writeCache)
        {
            WriteCache(); // the outage cache must not resurrect a departed member for a direct handshake (plan lan-direct #178)
        }

        _ctx.Opt.DirectEndpointsChanged?.Invoke(nodeIdHex, []); // and its escape routes go with it (plan lan-direct #178)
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
        _presenceChanged?.Invoke(new MeshPresence(nodeIdHex, gone.Hostname ?? "", gone.OverlayIp?.ToString(), false));
        if (gone.IsGateway)
        {
            _gatewaysChanged?.Invoke();
        }
    }

    /// <summary>Plan lan-direct #178: swap in a peer's announced LAN endpoints — strict parse (the server already policy-checked;
    /// this only shields against a hand-built or older directory). A CHANGED claim resets the pin: the old endpoint may be a
    /// stale lease and the new ones must earn it again with an authenticated frame; the local-prefix cache is invalidated too
    /// (an interface change is exactly the moment both sides move).</summary>
    internal void ApplyLanCandidates(Peer peer, IReadOnlyList<string> claims)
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
            _ctx.Opt.DirectEndpointsChanged?.Invoke(peer.NodeIdHex, ActiveDirectEndpoints(peer)); // plan lan-direct #178: the platform escape routes track the ACTIVE set (the owner is a no-op where the marked socket already escapes)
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

    /// <summary>Display liveness for the peer panels: a live session, or authenticated traffic within the stale-session
    /// window. A directory entry alone is not proof of life (the server may not have noticed a dead member yet).</summary>
    internal bool PeerOnline(Peer p) => p.SessionReady || DateTime.UtcNow - p.LastEncryptedRxUtc < (_staleSessionAfter?.Invoke() ?? TimeSpan.FromSeconds(60));

    /// <summary>The DNS name this peer answers under — <c>&lt;device&gt;.&lt;network&gt;.idnet</c>, exactly what the local
    /// resolver (DnsServer + MeshDeviceDirectory) matches: normalized device label, lowercased network id. Null until
    /// both are known or the name normalizes to nothing.</summary>
    internal string? DnsNameFor(Peer p)
    {
        if (string.IsNullOrEmpty(p.Hostname) || _ctx.Opt.NetworkId is not { Length: > 0 } net)
        {
            return null;
        }

        var label = DnsServer.NormalizeName(p.Hostname);
        return label.Length == 0 ? null : $"{label}.{net.ToLowerInvariant()}.idnet";
    }

    /// <summary>True when the node is a CURRENTLY advertised exit gateway — directory membership plus the live flag, so a
    /// left or demoted peer stops being picked on its very next packet.</summary>
    internal bool TryGetAdvertisedGateway(string nodeIdHex, out Peer? peer)
    {
        var hit = _peers.TryGetValue(nodeIdHex, out var p);
        peer = hit && p!.IsGateway ? p : null;
        return peer is not null;
    }
}
