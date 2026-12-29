namespace IdNet.Core.Mesh;

/// <summary>Monotonic traffic + locally-observed-loss counters since a MeshNode started (a fresh node per session, so these ARE the session totals). Read with Interlocked — the hot paths add, the host app samples.
/// TUN boundary = IP traffic the user actually moved; UDP wire = bytes on the socket (encryption/relay/keepalive overhead). Loss is only what the client can OBSERVE: end-to-end UDP loss has no ACK in the protocol, so it is not measured here — the counters are the local drops by reason plus the decrypt failures.</summary>
public sealed record TrafficStats(
    long TunTxBytes, long TunRxBytes, long TunTxPackets, long TunRxPackets,
    long UdpTxBytes, long UdpRxBytes,
    long DropNoPeer, long DropNoExit, long DropUnroutable, long DropQueueOverflow, long RxAuthFailed, long StaleSessions,
    long DropSpoofedSource = 0, // inbound: the inner source is not one the sending peer may use (InboundSourcePolicy) — appended, so additive
    long RefusedFilterBlocked = 0); // a block row refused it (plan internet-filter #161, one-routing-table #283) — NOT a silent drop: the host answers with an active TCP RST / ICMP admin-prohibited

/// <summary>The mutable counter state behind a MeshNode's <see cref="TrafficStats"/> snapshot. Every method is an
/// atomic increment from the data-plane hot paths; hosts sample via <see cref="Snapshot"/> without touching this type.</summary>
internal sealed class TrafficCounters
{
    private long _tunTxBytes, _tunRxBytes;             // IP packets at the TUN boundary — the user-visible traffic
    private long _tunTxPackets, _tunRxPackets;
    private long _udpFramesSent, _udpFramesReceived;   // tun-facing UDP frames sent/received (since start)
    private long _udpTxBytes, _udpRxBytes;             // wire datagram bytes incl. session envelope + padding (overhead visible)
    private long _dropNoPeer, _dropNoExit;             // packets with nowhere to go (stale overlay IP / no exit node)
    private long _dropUnroutable, _dropQueueOverflow;  // split-mode foreign destination / OutQueue full (drop-oldest)
    private long _rxAuthFailed, _staleSessions;        // received but failed AEAD/replay / session torn down as stale
    private long _dropSpoofedSource;                   // inbound source-IP anti-spoofing said no
    private long _refusedFilterBlocked;                // a block row refused it, the sink answered (plan internet-filter #161)
    private long _linkFramesSent, _linkFramesReceived; // frames carried by the TCP data-link (plan tcp-data-transport) — their bytes go into the wire totals too
    private long _dropDataLink;                        // tcp transport: frame lost because the data-link was down (or closed underneath the send)
    private long _dropDataLinkQueue;                   // #631: frame evicted from the link's FULL send queue (drop-oldest) — split out of _dropDataLink so the storm attribution can name the stage
    private long _linkRxDrops;                         // #631: frame that ARRIVED on the TCP data-link but no live session key opened/parsed it (stale rekey generation, replay or foreign) — the receive/drain drop stage, previously silent
    private long _reflected;                           // full-tunnel packets handed to Options.LocalEgress (plan macos-app-groups) — delivered, not dropped
    private long _directFramesSent, _directBytesSent;   // plan lan-direct #178: bare envelopes sent straight to a peer's LAN endpoint (never counted as UDP relay wire bytes — a separate line in the stats heartbeat)
    private long _directFramesReceived, _directBytesReceived; // bare envelopes that failed the server-plane open and parsed as ours on the direct line (counted before the AEAD decision, like the UDP line)

    /// <summary>One IP packet left the TUN toward the mesh (bytes + one packet).</summary>
    public void TunPacketSent(int bytes) { Interlocked.Add(ref _tunTxBytes, bytes); Interlocked.Increment(ref _tunTxPackets); }

    /// <summary>One decrypted IP packet arrived from a peer and was written into the TUN (bytes + one packet).</summary>
    public void TunPacketReceived(int bytes) { Interlocked.Add(ref _tunRxBytes, bytes); Interlocked.Increment(ref _tunRxPackets); }

    /// <summary>One UDP frame went out on the wire; pass the POST-SEAL length — the bytes that actually left.</summary>
    public void UdpFrameSent(int wireBytes) { Interlocked.Increment(ref _udpFramesSent); Interlocked.Add(ref _udpTxBytes, wireBytes); }

    /// <summary>One UDP frame arrived on the socket (before any parse decision).</summary>
    public void UdpFrameReceived(int wireBytes) { Interlocked.Increment(ref _udpFramesReceived); Interlocked.Add(ref _udpRxBytes, wireBytes); }

    /// <summary>Dropped: destination is in the overlay space but no such peer exists (stale IP or a member that left).</summary>
    public void DropNoPeer() => Interlocked.Increment(ref _dropNoPeer);

    /// <summary>Dropped: internet-bound but no exit node advertises itself.</summary>
    public void DropNoExit() => Interlocked.Increment(ref _dropNoExit);

    /// <summary>Dropped in split mode: a foreign destination that is not tunneled by design.</summary>
    public void DropUnroutable() => Interlocked.Increment(ref _dropUnroutable);

    /// <summary>The oldest packet queued for an un-handshaken peer was evicted (bounded OutQueue, drop-oldest).</summary>
    public void DropQueueOverflow() => Interlocked.Increment(ref _dropQueueOverflow);

    /// <summary>A received frame failed AEAD authentication or the replay guard.</summary>
    public void RxAuthFailed() => Interlocked.Increment(ref _rxAuthFailed);

    /// <summary>A session was torn down as stale — keepalives went unanswered (a coarse link-quality signal).</summary>
    public void NoteStaleSession() => Interlocked.Increment(ref _staleSessions);

    /// <summary>Dropped on receive: the decrypted packet's source is not one its sending peer may use (<see cref="InboundSourcePolicy"/>).</summary>
    public void DropSpoofedSource() => Interlocked.Increment(ref _dropSpoofedSource);

    /// <summary>One frame went out on the TCP data-link (plan tcp-data-transport); its bytes count as wire bytes like a UDP datagram's.</summary>
    public void LinkFrameSent(int wireBytes) { Interlocked.Increment(ref _linkFramesSent); Interlocked.Add(ref _udpTxBytes, wireBytes); }

    /// <summary>One parsed frame arrived on the TCP data-link; its bytes count as wire bytes like a UDP datagram's.</summary>
    public void LinkFrameReceived(int wireBytes) { Interlocked.Increment(ref _linkFramesReceived); Interlocked.Add(ref _udpRxBytes, wireBytes); }

    /// <summary>Tcp transport: a frame was dropped because the data-link was down (or closed underneath the send).
    /// Queue-overflow evictions count separately (<see cref="DropDataLinkQueue"/>), #631's stage attribution.</summary>
    public void DropDataLink() => Interlocked.Increment(ref _dropDataLink);

    /// <summary>Tcp transport: a frame was evicted from the link's full send queue (drop-oldest, #213's bound biting on
    /// COUNT) — the send-queue stage of #631's per-stage attribution, split out of the down-link counter.</summary>
    public void DropDataLinkQueue() => Interlocked.Increment(ref _dropDataLinkQueue);

    /// <summary>Tcp transport: a frame arrived on the data-link but no live session key opened or parsed it — a stale
    /// rekey generation, a replay or foreign bytes on the link (#631's receive/drain stage; previously dropped silently).</summary>
    public void LinkRxDrop() => Interlocked.Increment(ref _linkRxDrops);

    /// <summary>One bare envelope went straight to a peer's LAN endpoint (plan lan-direct #178) — counted separately from the
    /// relay's UDP frames: an unpinned dual-copy frame appears on both lines.</summary>
    public void DirectFrameSent(int wireBytes) { Interlocked.Increment(ref _directFramesSent); Interlocked.Add(ref _directBytesSent, wireBytes); }

    /// <summary>A direct-line frame arrived and parsed as one of ours (counted before the AEAD decision, like the UDP line;
    /// a failed open additionally counts as <see cref="RxAuthFailed"/>).</summary>
    public void DirectFrameReceived(int wireBytes) { Interlocked.Increment(ref _directFramesReceived); Interlocked.Add(ref _directBytesReceived, wireBytes); }

    /// <summary>An internet-bound full-tunnel packet a block row refused — the host's sink answers it with an active
    /// refusal (plan internet-filter #161); the packet never reaches a peer, so it is neither a delivery nor a silent drop.</summary>
    public void RefusedFilterBlocked() => Interlocked.Increment(ref _refusedFilterBlocked);

    /// <summary>A full-tunnel packet got a "this device" verdict and was handed to <c>MeshNode.Options.LocalEgress</c> (plan
    /// macos-app-groups) — delivered outside the mesh, not a drop.</summary>
    public void Reflected() => Interlocked.Increment(ref _reflected);

    /// <summary>Packets handed to <c>LocalEgress</c> since start — the minute <c>stats:</c> line only, deliberately not part of
    /// <see cref="TrafficStats"/> (the /api/stats shape stays unchanged, like <see cref="DataLinkDrops"/>).</summary>
    public long ReflectedPackets => Interlocked.Read(ref _reflected);

    /// <summary>Frames sent over the TCP data-link since start.</summary>
    public long LinkFramesSent => Interlocked.Read(ref _linkFramesSent);

    /// <summary>Bare envelopes sent on the LAN-direct line since start (plan lan-direct #178) — the minute <c>stats:</c> line.</summary>
    public long DirectFramesSent => Interlocked.Read(ref _directFramesSent);

    /// <summary>Direct-line frames received since start (plan lan-direct #178) — the minute <c>stats:</c> line.</summary>
    public long DirectFramesReceived => Interlocked.Read(ref _directFramesReceived);

    /// <summary>Frames received over the TCP data-link since start.</summary>
    public long LinkFramesReceived => Interlocked.Read(ref _linkFramesReceived);

    /// <summary>Frames lost to a down data-link since start (send-queue evictions count separately, #631).</summary>
    public long DataLinkDrops => Interlocked.Read(ref _dropDataLink);

    /// <summary>Frames evicted from the link's full send queue (drop-oldest) since start — #631's send-queue stage.</summary>
    public long DataLinkQueueDrops => Interlocked.Read(ref _dropDataLinkQueue);

    /// <summary>Frames that arrived on the TCP data-link but no live session key opened since start — #631's
    /// receive/drain stage (stale rekey generation, replay or foreign).</summary>
    public long LinkRxDrops => Interlocked.Read(ref _linkRxDrops);

    /// <summary>UDP frames sent since start (the WhoAmI heartbeat log line).</summary>
    public long UdpFramesSent => Interlocked.Read(ref _udpFramesSent);

    /// <summary>UDP frames received on the socket since start.</summary>
    public long UdpFramesReceived => Interlocked.Read(ref _udpFramesReceived);

    /// <summary>A consistent-enough snapshot for hosts: each counter is read atomically, but not all at one instant — fine for stats display.</summary>
    public TrafficStats Snapshot() => new(
        Interlocked.Read(ref _tunTxBytes), Interlocked.Read(ref _tunRxBytes),
        Interlocked.Read(ref _tunTxPackets), Interlocked.Read(ref _tunRxPackets),
        Interlocked.Read(ref _udpTxBytes), Interlocked.Read(ref _udpRxBytes),
        Interlocked.Read(ref _dropNoPeer), Interlocked.Read(ref _dropNoExit),
        Interlocked.Read(ref _dropUnroutable), Interlocked.Read(ref _dropQueueOverflow),
        Interlocked.Read(ref _rxAuthFailed), Interlocked.Read(ref _staleSessions),
        Interlocked.Read(ref _dropSpoofedSource), Interlocked.Read(ref _refusedFilterBlocked));
}
