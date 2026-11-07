using System.Buffers.Binary;
using System.Net;

namespace IdNet.Client.Mac;

/// <summary>The state of a <see cref="LocalTcpFlow"/>'s spliced connection.
/// <c>SynSent → Established → Closing → Closed</c>, any state except a finished one able to go to <see cref="Reset"/>.</summary>
internal enum TcpFlowState
{
    /// <summary>The app has been answered with a SYN-ACK; our SYN to the server is in flight and app data is buffered.</summary>
    SynSent,

    /// <summary>The server's SYN-ACK arrived: both legs are open and data splices.</summary>
    Established,

    /// <summary>One leg has sent its FIN (the fin-wait / close-wait pair collapsed): data keeps flowing the open way.</summary>
    Closing,

    /// <summary>Both legs have sent their FIN. Nothing more is sent; the relay removes the flow.</summary>
    Closed,

    /// <summary>An RST ended the flow — the app's own, the server's (a refused connect shows up as this), or ours after an
    /// expiry. The app has been given an RST unless it sent the reset itself.</summary>
    Reset,
}

/// <summary>The userspace TCP core of ONE direct-verdict IPv4/TCP flow — plan #19's "userspace TCP termination in the
/// TUN pump + hand-rolled TCP core" (spike #2, 2026-11-07): the app leg is <em>terminated</em> here (the app's kernel
/// talks to us, never to the real server), the server leg is an <em>active open</em> over raw egress. Two sequence
/// spaces, spliced; no kernel socket on either side, no threads, no timers — the relay hosts the flow, owns the sweep
/// and drives the two sinks.
/// <para/>
/// App leg: <see cref="Handle"/> takes the app's packet exactly as the pump saw it; every reply goes to the
/// <c>inject</c> sink and carries <b>dst = the app's overlay address</b> (the kernel only delivers injected packets with
/// a local destination — #1 spike's blocker 1), the byte shape proven by the spike's <c>BuildTcp</c>: src = the real
/// server address, window 65535, DF, TTL 64, both checksums filled. The construction IS the handshake: the SYN-ACK is
/// injected and the server-leg SYN transmitted before the constructor returns, so a connect always succeeds locally; a
/// refused or reset upstream shows up to the app as an RST after "connected" — the documented TCP-semantics limitation
/// of termination, not a defect.
/// <para/>
/// Server leg: outbound segments are built here as full IPv4 packets (src = the physical interface address the relay
/// chose) and handed to the <c>transmit</c> sink — task 03's glue wraps them in Ethernet for the BPF device. Inbound
/// tap segments arrive at <see cref="HandleServer"/>. Downstream payload is segmented at the MSS the app announced
/// (default <see cref="DefaultMss"/>), since the kernel drops an oversized injected segment.
/// <para/>
/// Loss: there is no retransmission and no windowing — the agreed residual risk of the spike. Duplicate and
/// out-of-window segments are ACKed and otherwise ignored: a payload is forwarded exactly once, an already-satisfied
/// pure ACK does nothing, and a segment that matches no state cannot crash the machine. Kernel-forged RSTs
/// (src = the overlay address, for tuples whose socket is gone — #19 leg (c)) carry the numbers of the packet that
/// provoked them, never the app's send sequence: an app-leg RST resets the flow only when its seq is exactly what we
/// have ACKed, so a forged one falls out-of-window and is ignored while we still own the flow. Own flow state IS the
/// filter that replaced pf suppression.
/// <para/>
/// <see cref="Handle"/> and <see cref="HandleServer"/> run on the pump / tap threads: synchronous, never throwing,
/// reading the span without keeping it. Thread-safe against both at once (one lock; the sinks are called under it, so
/// the two legs keep their packet order). Timers belong to the relay: <see cref="TryExpire"/> is its sweep hook.</summary>
internal sealed class LocalTcpFlow
{
    /// <summary>The receive MSS assumed when the app's SYN announces none (RFC 6691's floor — the spike's default).</summary>
    internal const int DefaultMss = 536;

    /// <summary>How long a flow whose server leg never completed its handshake may live (<see cref="MacLocalRelay.ConnectTimeout"/>).</summary>
    internal const long ConnectTimeoutMs = 10_000;

    /// <summary>How long a flow with no segment either way survives (<see cref="MacLocalRelay.UdpIdleMs"/>'s 2 min).</summary>
    internal const long IdleTimeoutMs = 120_000;

    /// <summary>App payload kept until the server leg connects; past this the data goes un-ACKed, so the app retransmits
    /// after the connect completes or the flow expires.</summary>
    internal const int ConnectBufferCap = 256 * 1024;

    private const byte ProtoTcp = 6;
    private const byte TcpFin = 0x01;
    private const byte TcpSyn = 0x02;
    private const byte TcpRst = 0x04;
    private const byte TcpPsh = 0x08;
    private const byte TcpAck = 0x10;
    private const int TcpMinHeaderLen = 20;

    private readonly Action<byte[]> _inject;   // app-leg replies: every packet has dst = the overlay address
    private readonly Action<byte[]> _transmit; // server-leg segments: full IPv4, task 03 frames them for the BPF device
    private readonly Func<long> _nowMs;
    private readonly object _gate = new();

    private readonly uint _appIp;     // the overlay address (the SYN's src), big-endian
    private readonly uint _serverIp;  // the real server (the SYN's dst), big-endian
    private readonly uint _localIp;   // our egress address on the physical wire, big-endian
    private readonly ushort _appPort;
    private readonly ushort _serverPort;
    private readonly ushort _localPort;
    private readonly uint _isn;       // this flow's random ISN, used on both legs' SYN/SYN-ACK
    private readonly int _appMss;     // segment downstream payload at the MSS the app announced
    private readonly long _startedMs;

    // Sequence state (big-endian, equality-compared — wrap behaves).
    private uint _appNext;     // the app sequence we expect next, also our ack number toward the app
    private uint _toAppSeq;    // our next sequence toward the app
    private uint _serverNext;  // the server sequence we expect next, also our ack toward the server (set by its SYN-ACK)
    private uint _toServerSeq; // our next sequence toward the server

    private List<byte[]>? _pendingData; // app payload kept while the connect is outstanding, flushed in arrival order
    private int _pendingBytes;
    private bool _pendingFin;           // an app FIN queued behind that data

    private TcpFlowState _state = TcpFlowState.SynSent;
    private bool _connected;    // the server's SYN-ACK was seen: the upstream handshake completed (kept apart from
                                // _state, which half-close moves on before the connect can still complete)
    private bool _appClosed;    // the app's FIN was seen: the app → server direction is done
    private bool _serverClosed; // the server's FIN was seen: the server → app direction is done
    private long _lastMs;

    /// <summary>A parsed, tuple-checked TCP segment inside an IPv4 packet.</summary>
    private readonly ref struct Segment
    {
        internal readonly uint Src;
        internal readonly uint Dst;
        internal readonly ushort Sport;
        internal readonly ushort Dport;
        internal readonly uint Seq;
        internal readonly byte Flags;
        internal readonly ReadOnlySpan<byte> Options;
        internal readonly ReadOnlySpan<byte> Payload;

        internal Segment(uint src, uint dst, ushort sport, ushort dport, uint seq, byte flags, ReadOnlySpan<byte> options,
            ReadOnlySpan<byte> payload)
        {
            Src = src;
            Dst = dst;
            Sport = sport;
            Dport = dport;
            Seq = seq;
            Flags = flags;
            Options = options;
            Payload = payload;
        }
    }

    /// <summary>Opens a flow from the app's SYN (validated IPv4/TCP, SYN without ACK — the relay classifies before it
    /// constructs; anything else throws <see cref="ArgumentException"/>): records the four-tuple and the announced MSS,
    /// picks a random ISN, injects the SYN-ACK to the app and transmits the SYN to the server. The two sinks must not
    /// block; their packets are owned by the sink.</summary>
    /// <param name="local">The source address the egress will carry (the WAN's interface address).</param>
    /// <param name="localPort">The source port the relay chose for this flow's upstream tuple.</param>
    /// <param name="inject">App-leg sink: receives every reply packet, each with dst = the overlay address.</param>
    /// <param name="transmit">Server-leg sink: receives every outbound segment as a full IPv4 packet.</param>
    /// <param name="nowMs">Monotonic clock in milliseconds (default <see cref="Environment.TickCount64"/>; test seam).</param>
    internal LocalTcpFlow(ReadOnlySpan<byte> syn, IPAddress local, int localPort, Action<byte[]> inject, Action<byte[]> transmit,
        Func<long>? nowMs = null)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(localPort, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThan(localPort, 1);
        if (local.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            throw new ArgumentException("the egress source address must be IPv4", nameof(local));
        }

        if (!TryParse(syn, out var seg) || (seg.Flags & (TcpSyn | TcpAck)) != TcpSyn)
        {
            throw new ArgumentException("not an IPv4/TCP SYN (without ACK)", nameof(syn));
        }

        _inject = inject;
        _transmit = transmit;
        _nowMs = nowMs ?? (static () => Environment.TickCount64);
        _appIp = seg.Src;
        _serverIp = seg.Dst;
        _appPort = seg.Sport;
        _serverPort = seg.Dport;
        _localIp = ToU32(local);
        _localPort = (ushort)localPort;
        _appMss = ParseMss(seg.Options);
        _isn = NextIsn();
        _appNext = seg.Seq + 1;
        _toAppSeq = _isn + 1;
        _toServerSeq = _isn + 1;
        _startedMs = _lastMs = _nowMs();

        // A connect always succeeds locally: the app is connected before the upstream is even asked.
        _inject(BuildTcp(_serverIp, _appIp, _serverPort, _appPort, _isn, _appNext, TcpSyn | TcpAck));
        _transmit(BuildTcp(_localIp, _serverIp, _localPort, _serverPort, _isn, 0, TcpSyn));
    }

    /// <summary>The flow's state now (the relay uses it for logging; <see cref="Finished"/> for eviction).</summary>
    internal TcpFlowState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>True once the flow is Closed or Reset — it sends nothing more and the relay's next sweep removes it.</summary>
    internal bool Finished
    {
        get
        {
            lock (_gate)
            {
                return _state is TcpFlowState.Closed or TcpFlowState.Reset;
            }
        }
    }

    /// <summary>One app-leg packet, exactly as the TUN pump saw it. Anything that is not an in-tuple segment of a live
    /// flow — foreign tuple, junk, a re-SYN (the relay resets and replaces), a duplicate, an already-satisfied ACK, a
    /// kernel-forged RST — is ignored, by state; nothing here throws. Never call with the lock of the sink held.</summary>
    internal void Handle(ReadOnlySpan<byte> packet)
    {
        try
        {
            lock (_gate)
            {
                if (_state is TcpFlowState.Closed or TcpFlowState.Reset)
                {
                    return; // finished until the sweep removes us: the app's trailing ACK belongs to a dead socket
                }

                if (!TryParse(packet, out var seg)
                    || seg.Src != _appIp || seg.Dst != _serverIp || seg.Sport != _appPort || seg.Dport != _serverPort)
                {
                    return;
                }

                _lastMs = _nowMs();

                if ((seg.Flags & TcpRst) != 0)
                {
                    // A real app RST (close with unread data) carries the send sequence we have just ACKed. The kernel's
                    // forged RST for a dead tuple carries the numbers of the packet that provoked it (#19 leg (c):
                    // measured `Flags [R], seq 1, win 0`) — out-of-window for us, so it falls through as ignored.
                    if (seg.Seq == _appNext)
                    {
                        ResetUpstream();
                    }

                    return;
                }

                if ((seg.Flags & TcpSyn) != 0)
                {
                    return; // a re-SYN on a live tuple: the relay owns the reset-and-replace policy
                }

                var ackApp = false;
                if (seg.Payload.Length > 0)
                {
                    if (seg.Seq == _appNext && !_appClosed)
                    {
                        if (_connected || _pendingBytes + seg.Payload.Length <= ConnectBufferCap)
                        {
                            ForwardToServer(seg.Payload);
                            _appNext += (uint)seg.Payload.Length;
                            ackApp = true;
                        }
                        // else: the connect buffer is full — leave it un-ACKed, the app retransmits later
                    }
                    else
                    {
                        ackApp = true; // duplicate or out-of-window: deliver nothing twice, just repeat our ACK
                    }
                }

                if ((seg.Flags & TcpFin) != 0 && !_appClosed && seg.Seq + (uint)seg.Payload.Length == _appNext)
                {
                    _appClosed = true;
                    _appNext += 1; // the FIN occupies one sequence number
                    CloseServerLeg();
                    ackApp = true;
                    _state = _serverClosed ? TcpFlowState.Closed : TcpFlowState.Closing;
                }

                if (ackApp)
                {
                    _inject(BuildTcp(_serverIp, _appIp, _serverPort, _appPort, _toAppSeq, _appNext, TcpAck));
                }
            }
        }
        catch { /* never into the packet path */ }
    }

    /// <summary>One inbound segment of the server leg: the raw IPv4 packet from the BPF tap (its glue already stripped
    /// the Ethernet header and pre-matched the tuple — matching again is this class's own line of defence). Never
    /// throws; unrecognised segments are ignored like on the app leg.</summary>
    internal void HandleServer(ReadOnlySpan<byte> packet)
    {
        try
        {
            lock (_gate)
            {
                if (_state is TcpFlowState.Closed or TcpFlowState.Reset)
                {
                    return;
                }

                if (!TryParse(packet, out var seg)
                    || seg.Src != _serverIp || seg.Dst != _localIp || seg.Sport != _serverPort || seg.Dport != _localPort)
                {
                    return;
                }

                _lastMs = _nowMs();

                if ((seg.Flags & TcpRst) != 0)
                {
                    ResetApp(); // a refused connect is exactly this: the app is already "connected", now it learns
                    return;
                }

                if (!_connected)
                {
                    if ((seg.Flags & (TcpSyn | TcpAck)) == (TcpSyn | TcpAck))
                    {
                        _connected = true;
                        _serverNext = seg.Seq + 1;
                        if (_state != TcpFlowState.Closing) // the app may already have half-closed behind us
                        {
                            _state = TcpFlowState.Established;
                        }

                        FlushPending(); // buffered app data, then a queued FIN — the order the app sent them
                        if (_toServerSeq == _isn + 1)
                        {
                            // nothing was flushed: complete the upstream handshake with a bare ACK
                            _transmit(BuildTcp(_localIp, _serverIp, _localPort, _serverPort, _toServerSeq, _serverNext, TcpAck));
                        }
                    }

                    return; // anything else before the SYN-ACK is not ours to act on
                }

                var ackServer = false;
                if (seg.Payload.Length > 0)
                {
                    if (seg.Seq == _serverNext && !_serverClosed)
                    {
                        ForwardToApp(seg.Payload);
                        _serverNext += (uint)seg.Payload.Length;
                        ackServer = true;
                    }
                    else
                    {
                        ackServer = true; // duplicate or out-of-window, or past the server's FIN: re-ACK, never re-deliver
                    }
                }

                if ((seg.Flags & TcpFin) != 0 && !_serverClosed && seg.Seq + (uint)seg.Payload.Length == _serverNext)
                {
                    _serverClosed = true;
                    _serverNext += 1;
                    _inject(BuildTcp(_serverIp, _appIp, _serverPort, _appPort, _toAppSeq, _appNext, TcpFin | TcpAck));
                    _toAppSeq += 1;
                    ackServer = true;
                    _state = _appClosed ? TcpFlowState.Closed : TcpFlowState.Closing;
                }

                if (ackServer)
                {
                    _transmit(BuildTcp(_localIp, _serverIp, _localPort, _serverPort, _toServerSeq, _serverNext, TcpAck));
                }
            }
        }
        catch { /* never into the tap path */ }
    }

    /// <summary>The relay's sweep hook (it owns the timers; this class starts none): true when the flow must leave the
    /// flow table — already finished, or expired now. An expiry resets the flow: an RST goes to the app so it does not
    /// hang on a dead connection, and — when the server leg was connected — an RST upstream. The connect timeout does
    /// not reset upstream: an unanswered SYN left no state there to clear.</summary>
    internal bool TryExpire(long nowMs)
    {
        try
        {
            lock (_gate)
            {
                if (_state is TcpFlowState.Closed or TcpFlowState.Reset)
                {
                    return true;
                }

                var expired = !_connected
                    ? nowMs - _startedMs >= ConnectTimeoutMs
                    : nowMs - _lastMs >= IdleTimeoutMs;
                if (!expired)
                {
                    return false;
                }

                _state = TcpFlowState.Reset;
                _pendingData = null;
                if (_connected)
                {
                    _transmit(BuildTcp(_localIp, _serverIp, _localPort, _serverPort, _toServerSeq, 0, TcpRst));
                }

                _inject(BuildTcp(_serverIp, _appIp, _serverPort, _appPort, _toAppSeq, 0, TcpRst));
                return true;
            }
        }
        catch
        {
            return Finished; // never out of a timer callback
        }
    }

    /// <summary>App payload toward the server: transmitted at once when connected, buffered (as delivered) while the
    /// upstream handshake is still outstanding.</summary>
    private void ForwardToServer(ReadOnlySpan<byte> payload)
    {
        if (!_connected)
        {
            (_pendingData ??= []).Add(payload.ToArray());
            _pendingBytes += payload.Length;
            return;
        }

        _transmit(BuildTcp(_localIp, _serverIp, _localPort, _serverPort, _toServerSeq, _serverNext, TcpPsh | TcpAck, payload));
        _toServerSeq += (uint)payload.Length;
    }

    /// <summary>The app's FIN toward the server (half-close): sent now, or queued behind the buffered data.</summary>
    private void CloseServerLeg()
    {
        if (!_connected)
        {
            _pendingFin = true;
            return;
        }

        _transmit(BuildTcp(_localIp, _serverIp, _localPort, _serverPort, _toServerSeq, _serverNext, TcpFin | TcpAck));
        _toServerSeq += 1;
    }

    /// <summary>The server's SYN-ACK arrived: flush what the app already sent, in order, then a queued FIN.</summary>
    private void FlushPending()
    {
        if (_pendingData is { } data)
        {
            foreach (var chunk in data)
            {
                _transmit(BuildTcp(_localIp, _serverIp, _localPort, _serverPort, _toServerSeq, _serverNext, TcpPsh | TcpAck, chunk));
                _toServerSeq += (uint)chunk.Length;
            }
        }

        _pendingData = null;
        _pendingBytes = 0;
        if (_pendingFin)
        {
            _pendingFin = false;
            CloseServerLeg();
        }
    }

    /// <summary>Server payload toward the app, segmented at the announced MSS (an oversized injected segment is
    /// dropped by the kernel).</summary>
    private void ForwardToApp(ReadOnlySpan<byte> payload)
    {
        var chunkSize = Math.Max(1, _appMss);
        while (payload.Length > 0)
        {
            var n = Math.Min(chunkSize, payload.Length);
            _inject(BuildTcp(_serverIp, _appIp, _serverPort, _appPort, _toAppSeq, _appNext, TcpPsh | TcpAck, payload[..n]));
            _toAppSeq += (uint)n;
            payload = payload[n..];
        }
    }

    /// <summary>The app reset the connection (or its socket was reset): the upstream gets an RST too, and the flow is
    /// done — the app needs no RST back, it caused this one.</summary>
    private void ResetUpstream()
    {
        if (_connected)
        {
            _transmit(BuildTcp(_localIp, _serverIp, _localPort, _serverPort, _toServerSeq, 0, TcpRst));
        }

        _state = TcpFlowState.Reset;
        _pendingData = null;
    }

    /// <summary>The server reset (refused, or killed the connection): the app is connected, so it gets an RST.</summary>
    private void ResetApp()
    {
        _inject(BuildTcp(_serverIp, _appIp, _serverPort, _appPort, _toAppSeq, 0, TcpRst));
        _state = TcpFlowState.Reset;
        _pendingData = null;
    }

    /// <summary>Parses an IPv4/TCP packet — header lengths against the packet's own length field, payload bounded by
    /// it, options and payload sliced — false for anything short, not IPv4, not TCP, or lying about its length. Does
    /// not check the checksums: these packets come off our own utun / BPF tap, already validated by the kernel.</summary>
    private static bool TryParse(ReadOnlySpan<byte> p, out Segment seg)
    {
        seg = default;
        if (p.Length < 40 || (p[0] >> 4) != 4 || p[9] != ProtoTcp)
        {
            return false;
        }

        var ihl = (p[0] & 0x0F) * 4;
        var total = ReadU16(p, 2);
        if (ihl < 20 || total < ihl + TcpMinHeaderLen || p.Length < total)
        {
            return false;
        }

        var off = (p[ihl + 12] >> 4) * 4;
        if (off < 20 || total < ihl + off)
        {
            return false;
        }

        seg = new Segment(ReadU32(p, 12), ReadU32(p, 16), ReadU16(p, ihl), ReadU16(p, ihl + 2), ReadU32(p, ihl + 4),
            p[ihl + 13], p[(ihl + 20)..(ihl + off)], p[(ihl + off)..total]);
        return true;
    }

    /// <summary>The MSS the app announced in its SYN's options (default <see cref="DefaultMss"/> when absent or
    /// nonsense), clamped to what one IPv4/TCP packet can carry.</summary>
    private static int ParseMss(ReadOnlySpan<byte> options)
    {
        var mss = DefaultMss;
        var at = 0;
        while (at + 1 < options.Length)
        {
            var kind = options[at];
            if (kind == 0) // EOL
            {
                break;
            }

            if (kind == 1) // NOP
            {
                at += 1;
                continue;
            }

            var len = options[at + 1];
            if (len < 2 || at + len > options.Length)
            {
                break; // malformed option — stop
            }

            if (kind == 2 && len == 4) // MSS
            {
                mss = Math.Clamp((options[at + 2] << 8) | options[at + 3], 68, 65535 - 40);
            }

            at += len;
        }

        return mss;
    }

    /// <summary>An IPv4/TCP packet in the shape the spike proved the kernel delivers: version 4 / IHL 5 / data offset 5,
    /// DF, TTL 64, window 65535, both checksums filled (a computed TCP 0 goes out as 0xFFFF).</summary>
    private static byte[] BuildTcp(uint srcIp, uint dstIp, ushort sport, ushort dport, uint seq, uint ack, byte flags,
        ReadOnlySpan<byte> payload = default)
    {
        var total = 40 + payload.Length;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(total, (int)ushort.MaxValue);
        var pkt = new byte[total];
        pkt[0] = 0x45; // IPv4, IHL 5
        WriteU16(pkt, 2, (ushort)total);
        pkt[6] = 0x40; // DF, offset 0
        pkt[8] = 64;   // TTL
        pkt[9] = ProtoTcp;
        WriteU32(pkt, 12, srcIp);
        WriteU32(pkt, 16, dstIp);

        WriteU16(pkt, 20, sport);
        WriteU16(pkt, 22, dport);
        WriteU32(pkt, 24, seq);
        WriteU32(pkt, 28, ack);
        pkt[32] = 0x50;      // data offset 5 (×4 = 20)
        pkt[33] = flags;
        WriteU16(pkt, 34, 65535); // window
        if (!payload.IsEmpty)
        {
            payload.CopyTo(pkt.AsSpan(40));
        }

        WriteU16(pkt, 10, Checksum(pkt.AsSpan(0, 20)));
        WriteU16(pkt, 36, SegmentChecksum(srcIp, dstIp, pkt.AsSpan(20)));
        return pkt;
    }

    private static ushort Checksum(ReadOnlySpan<byte> data, uint sum = 0)
    {
        for (var i = 0; i + 1 < data.Length; i += 2)
        {
            sum += (uint)((data[i] << 8) | data[i + 1]);
        }

        if ((data.Length & 1) != 0)
        {
            sum += (uint)(data[^1] << 8);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)~sum;
    }

    private static ushort SegmentChecksum(uint src, uint dst, ReadOnlySpan<byte> segment)
    {
        uint sum = ProtoTcp + (uint)segment.Length;
        sum += (src >> 16) + (src & 0xFFFF);
        sum += (dst >> 16) + (dst & 0xFFFF);
        var cs = Checksum(segment, sum);
        return cs == 0 ? (ushort)0xFFFF : cs;
    }

    /// <summary>A per-flow random ISN (the spike used a constant to make its capture assertable; production must not).</summary>
    private static uint NextIsn()
    {
        Span<byte> bytes = stackalloc byte[4];
        Random.Shared.NextBytes(bytes);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    private static uint ToU32(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        address.GetAddressBytes().CopyTo(bytes);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    private static ushort ReadU16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16BigEndian(b.Slice(at, 2));
    private static uint ReadU32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32BigEndian(b.Slice(at, 4));
    private static void WriteU16(byte[] b, int at, ushort v) => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(at, 2), v);
    private static void WriteU32(byte[] b, int at, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(at, 4), v);
}
