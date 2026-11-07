using System.Buffers.Binary;
using System.Net;
using IdNet.Core.Protocol;

namespace IdNet.Client.Mac;

/// <summary>What <see cref="MacLocalRelay.Handle"/> did with a packet the mesh handed to "this device": every relayable packet is
/// now <see cref="Consumed"/> (the relay owns it and answered the app itself), malformed or unsupported ones are
/// <see cref="Dropped"/>. There is no write-back: issue #19 killed the pf shape — nothing is ever written back into the utun,
/// the app's packets terminate in the relay and its replies are the only writes into the session's TUN.</summary>
internal enum RelayAction
{
    /// <summary>The relay took the packet over — a TCP flow it terminated, a UDP datagram it sent upstream, an echo request it
    /// crafted onto the wire. Nothing is to write.</summary>
    Consumed,

    /// <summary>Not relayable (malformed, unsupported, or a segment of no flow the relay owns) — the packet is dropped.</summary>
    Dropped,
}

/// <summary>What carries <see cref="MacLocalRelay"/>'s upstream packets and answers them — production is one
/// <see cref="BpfDevice"/> on the WAN (<see cref="BpfUpstreamEgress"/>), tests inject a fake that records the IPv4 packets and
/// feeds tap frames. The raw-Ethernet framing, the next-hop resolution and the routing-table bypass are the implementation's;
/// the relay only ever hands whole IPv4 packets down and receives whole Ethernet frames back.</summary>
internal interface IUpstreamEgress : IDisposable
{
    /// <summary>The interface this egress lives on (e.g. <c>en0</c>) — for logs and warnings.</summary>
    string InterfaceName { get; }

    /// <summary>The interface's own IPv4 as the big-endian <see cref="uint"/> upstream packets are sourced from; 0 when it could
    /// not be resolved (flows cannot then be opened until it can).</summary>
    uint LocalAddress { get; }

    /// <summary>Sends one complete IPv4 packet upstream (framed to Ethernet by the implementation). Never throws; false = lost
    /// like on any network — the app or the peer retries.</summary>
    bool TryTransmit(ReadOnlySpan<byte> ipv4Packet);

    /// <summary>The receive loop's body: hand raw Ethernet frames to <paramref name="onFrame"/> with their direction tagged,
    /// until <paramref name="cancellation"/> asks to stop or the device dies. The thread is the relay's; the implementation must
    /// not throw out, and a frame's payload is valid only until the callback returns.</summary>
    void RunReadLoop(CancellationToken cancellation, Action<ReadOnlySpan<byte>, BpfFrameDirection> onFrame);
}

/// <summary>"This device" for app groups on macOS (plan macos-app-groups phase 2, re-designed by issue #19 after the spike of
/// 2026-11-07): the userspace termination relay — one instance per app-mode session, disposed with it. The app's packets
/// arriving through <see cref="Handle"/> never touch the kernel's TCP/IP stack again: the relay answers the app itself and puts
/// the upstream leg on the wire through one <see cref="IUpstreamEgress"/> (raw BPF on the WAN — the app-mode <c>/1</c> split
/// cannot trap it), because <c>IP_BOUND_IF</c> upstream sockets go ENETUNREACH while that split lives and non-local-destination
/// injections are never delivered (both measured, #1). Every packet this class writes to the reply sink (the session's
/// <c>ITun.Write</c>) therefore carries <b>dst = the session's overlay address</b> — the one shape the kernel delivers.
/// <para/>
/// TCP: a flow table keyed by (overlay src ip, app source port, destination ip, destination port) hosts one
/// <see cref="LocalTcpFlow"/> per direct flow (issue #19's termination core): the app leg terminates there (own SYN-ACK, two
/// sequence spaces, splice with half-close and resets both ways — see the class), the server leg leaves through the egress and
/// its answers arrive from the receive loop. A SYN on a free tuple opens a flow (the upstream source port comes from a rolling
/// allocator); a SYN on a live tuple resets and replaces it (last SYN wins, as today's pending table did); a segment of no
/// flow — including the kernel-forged RSTs a dead tuple's answer provokes (spike #2 leg (c): unsuppressable, and filtered here
/// by the relay simply not owning the flow any more) — is <see cref="RelayAction.Dropped"/>, counted under
/// <see cref="DroppedUnknownFlow"/>. Finished and expired flows leave on the sweep. A TCP fragment is dropped outright
/// (counted under <see cref="DroppedFragments"/>): a terminating relay never needs the kernel to reassemble anything.
/// <para/>
/// UDP: an unfragmented datagram goes out the session of its overlay source port — the upstream datagram is the app's own with
/// the source address rewritten to the egress address (source port included, so answers demultiplex), and it leaves via
/// <see cref="IUpstreamEgress.TryTransmit"/>. Each session may reach many destinations (the plan's two-destinations case); a tap
/// answer at (remote ip, remote port, local port) goes back to the session's <em>current</em> overlay source, rebuilt by
/// <see cref="UdpOverIpv4.Build"/> with the UDP checksum filled. Sessions close after <see cref="UdpIdleMs"/> without traffic
/// either way (swept every 30 s); past <see cref="UdpSessionCap"/> the least recently used one goes.
/// <para/>
/// ICMP: an echo request goes out crafted whole by the relay (its ICMP id and sequence are the app's by construction — the
/// server echoes them back and the answer is matched on (remote, id, seq) in a bounded table and rebuilt by
/// <see cref="BuildEchoReply"/> for the reply sink). Other ICMP types, other IP protocols (GRE, ESP …), UDP / ICMP fragments
/// and malformed packets are dropped and counted per reason
/// (<see cref="DroppedFragments"/>, <see cref="DroppedProtocol"/>, <see cref="DroppedIcmpType"/>,
/// <see cref="DroppedMalformed"/>); every drop warns through the diag sink at most once per <c>WarnIntervalMs</c> (1 min, on the
/// injected clock), listing the counters. Lost transmits are warned, not counted.
/// <para/>
/// The tap loop (one task over <see cref="IUpstreamEgress.RunReadLoop"/>) dispatches frames by tuple: frames tagged
/// <see cref="BpfFrameDirection.Outbound"/> (the tap echoes our own transmissions — measured, spike #2 leg (b)) and anything
/// that matches no flow or session are ignored without counting — the WAN carries the whole host's traffic.
/// <para/>
/// <see cref="Handle"/> runs on the TUN pump: synchronous, never throws, copies what it keeps (the span is a pooled buffer).
/// Created and disposed by <see cref="MacPlatform.InstallAppDirect"/> / <see cref="MacPlatform.RemoveAppDirect"/>.
/// Thread-safe.</summary>
internal sealed class MacLocalRelay : IDisposable
{
    /// <summary>Most TCP flows open at once; a new one past this first drops every finished one, else closes the least recently
    /// seen (the app's connect then fails like a full listen queue).</summary>
    internal const int TcpFlowCap = 8192;

    /// <summary>Most UDP sessions open at once; a new one past this closes the least recently used.</summary>
    internal const int UdpSessionCap = 1024;

    /// <summary>A UDP session with no datagram either way for this long (2 min, the resolver's UDP TTL) is closed, in
    /// milliseconds. Also the flow-table entry the TCP sweep's own expiry reads as its horizon (see
    /// <see cref="LocalTcpFlow.IdleTimeoutMs"/>).</summary>
    internal const long UdpIdleMs = 120_000;

    /// <summary>Time to establish the upstream TCP connection (<see cref="LocalTcpFlow.ConnectTimeoutMs"/>; kept as the named
    /// constant the TCP core's docs point at).</summary>
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Most echo requests waiting for their reply; a full table evicts expired entries, else the oldest.</summary>
    internal const int EchoPendingCap = 1024;

    /// <summary>How long an echo request can still be matched by a reply (10 s), in milliseconds.</summary>
    internal const long EchoPendingTtlMs = 10_000;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);

    private const long WarnIntervalMs = 60_000;
    private const byte IpProtoIcmp = 1;
    private const byte IpProtoTcp = 6;
    private const byte IpProtoUdp = 17;
    private const int TcpMinHeaderLen = 20;
    private const byte TcpSyn = 0x02;
    private const byte TcpAck = 0x10;
    private const int IcmpHeaderLen = 8; // type, code, checksum, id, seq
    private const byte IcmpEchoReply = 0;
    private const byte IcmpEchoRequest = 8;
    private const int LocalPortFirst = 1024; // the upstream source-port pool: everything above the well-known range
    private const int LocalPortCount = ushort.MaxValue + 1 - LocalPortFirst;

    private readonly IUpstreamEgress _egress;
    private readonly Action<byte[]> _reply;
    private readonly Func<long> _nowMs;
    private readonly Action<string> _diag;
    private readonly Dictionary<AppTuple, TcpEntry> _tcp = []; // the app-side key; its lock also guards _tcpInbound/_tcpLocalPorts
    private readonly Dictionary<EgressTuple, LocalTcpFlow> _tcpInbound = []; // the tap-side key of the same flows
    private readonly HashSet<ushort> _tcpLocalPorts = [];
    private readonly Dictionary<int, UdpSession> _udp = [];
    private readonly Dictionary<UdpRemote, UdpSession> _udpRemote = []; // tap-side answers → the session of that remote
    private readonly Dictionary<EchoKey, PendingEcho> _echoes = [];
    private readonly Timer _sweep;
    private readonly CancellationTokenSource _life = new(); // never disposed: the tap task and late transmits may still read it
    private ushort _nextLocalPort = (ushort)Random.Shared.Next(LocalPortFirst, LocalPortFirst + LocalPortCount);
    private long _lastWarnMs = -WarnIntervalMs; // the first warning always logs
    private long _droppedFragments;
    private long _droppedProtocol;
    private long _droppedIcmpType;
    private long _droppedMalformed;
    private long _droppedUnknownFlow;
    private int _disposed;

    /// <summary>A direct flow's app-side identity: the overlay source (big-endian IPv4), the app's source port, and the original
    /// destination (the <see cref="IdNet.Core.Mesh.FlowKey"/> form).</summary>
    private readonly record struct AppTuple(uint Overlay, ushort AppPort, uint Remote, ushort RemotePort);

    /// <summary>The same flow seen from the wire: where its answers arrive — the server (big-endian IPv4), its port, and the
    /// upstream source port the relay chose (the address is always the egress's).</summary>
    private readonly record struct EgressTuple(uint Remote, ushort RemotePort, ushort LocalPort);

    /// <summary>A flow-table entry: the core, when the relay last saw a segment of it (the LRU key at
    /// <see cref="TcpFlowCap"/>), and the upstream source port it holds.</summary>
    private readonly record struct TcpEntry(LocalTcpFlow Flow, long SeenMs, ushort LocalPort);

    /// <summary>One answer's wire identity as the tap sees it: the remote (big-endian IPv4), its port, and the local port the
    /// answer came back to — which is the app's own source port the session forwarded from.</summary>
    private readonly record struct UdpRemote(uint Remote, ushort RemotePort, ushort LocalPort);

    /// <summary>An echo request in flight: the remote it went to (big-endian IPv4) and the app's id and sequence number.</summary>
    private readonly record struct EchoKey(uint Remote, ushort Id, ushort Seq);

    /// <summary>Where the reply of an <see cref="EchoKey"/> goes (the overlay source, big-endian IPv4) and when it was sent.</summary>
    private readonly record struct PendingEcho(uint Overlay, long AtMs);

    /// <summary>One UDP session: the state of an overlay source port. <see cref="Overlay"/> (big-endian IPv4) and
    /// <see cref="LastMs"/> are refreshed by every datagram either way; <see cref="Remotes"/> lists the answer keys it owns so
    /// closing it can take them with it.</summary>
    private sealed class UdpSession(int appPort, uint overlay, long nowMs)
    {
        public readonly int AppPort = appPort;
        public uint Overlay = overlay;
        public long LastMs = nowMs;
        public readonly List<UdpRemote> Remotes = [];
    }

    /// <summary>Production: the relay's own raw egress on <paramref name="wan"/> (e.g. <c>en0</c>) — opens a
    /// <see cref="BpfDevice"/>, which throws when there is no such interface (or off macOS / without root).</summary>
    /// <param name="reply">Receives every injected reply packet (the session's <c>ITun.Write</c>); every one has dst = the
    /// session's overlay address.</param>
    internal MacLocalRelay(string wan, Action<byte[]> reply)
        : this(new BpfUpstreamEgress(wan), reply)
    {
    }

    /// <summary>Test seam: the relay over an injected egress — tests drive <see cref="Handle"/> with realistic IPv4 packets,
    /// read the frames the egress recorded and feed tap frames back into it.</summary>
    /// <param name="reply">Receives every injected reply packet; must not block (test seam: a queue). The relay guarantees
    /// dst = the session's overlay address on every one.</param>
    /// <param name="nowMs">Monotonic clock in milliseconds (default <see cref="Environment.TickCount64"/>; test seam).</param>
    /// <param name="diag">Receives the relay's warnings, at most one a minute (default <see cref="AppLog.Warn"/>; test seam).</param>
    internal MacLocalRelay(IUpstreamEgress egress, Action<byte[]> reply, Func<long>? nowMs = null, Action<string>? diag = null)
    {
        _egress = egress;
        _reply = reply;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _diag = diag ?? (message => AppLog.Warn(message));
        _sweep = new Timer(_ => Sweep(), null, SweepInterval, SweepInterval);
        AppLog.Info($"app direct: relay up, upstream egress on {egress.InterfaceName}");
        _ = Task.Run(() => _egress.RunReadLoop(_life.Token, OnTapFrame));
    }

    /// <summary>TCP segments dropped because they belonged to no flow the relay owns — a dead tuple the app still pokes, or the
    /// kernel-forged RST its answer provoked (spike #2 leg (c): these arrive on the pump with src = the overlay).</summary>
    internal long DroppedUnknownFlow => Interlocked.Read(ref _droppedUnknownFlow);

    /// <summary>UDP / ICMP / TCP packets dropped because they were IP fragments (MF set or offset ≠ 0).</summary>
    internal long DroppedFragments => Interlocked.Read(ref _droppedFragments);

    /// <summary>Packets dropped because their IP protocol is not TCP, UDP or ICMP (GRE, ESP …).</summary>
    internal long DroppedProtocol => Interlocked.Read(ref _droppedProtocol);

    /// <summary>ICMP messages dropped because they were not an echo request (type 8, code 0).</summary>
    internal long DroppedIcmpType => Interlocked.Read(ref _droppedIcmpType);

    /// <summary>Packets dropped as malformed: short, not IPv4, a bad IHL, a truncated header or a lying length field.</summary>
    internal long DroppedMalformed => Interlocked.Read(ref _droppedMalformed);

    /// <summary>Open TCP flows (tests).</summary>
    internal int TcpFlowCount
    {
        get
        {
            lock (_tcp)
            {
                return _tcp.Count;
            }
        }
    }

    /// <summary>Open UDP sessions (tests).</summary>
    internal int UdpSessionCount
    {
        get
        {
            lock (_udp)
            {
                return _udp.Count;
            }
        }
    }

    /// <summary>Whether overlay source port <paramref name="appPort"/> has an open UDP session (tests).</summary>
    internal bool HasUdpSession(int appPort)
    {
        lock (_udp)
        {
            return _udp.ContainsKey(appPort);
        }
    }

    /// <summary>Terminates one IPv4 packet with a direct verdict (see the type summary). Never throws.</summary>
    internal RelayAction Handle(ReadOnlySpan<byte> packet)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return RelayAction.Dropped; // not counted: the session is going away
            }

            if (packet.Length < 20 || (packet[0] >> 4) != 4)
            {
                return Drop(ref _droppedMalformed, "a short or non-IPv4 packet");
            }

            var ihl = (packet[0] & 0x0F) * 4;
            if (ihl < 20 || packet.Length < ihl)
            {
                return Drop(ref _droppedMalformed, "a packet with a garbage IHL");
            }

            if (packet[9] == IpProtoUdp)
            {
                return HandleUdp(packet, ihl);
            }

            if (packet[9] == IpProtoIcmp)
            {
                return HandleIcmp(packet, ihl);
            }

            if (packet[9] != IpProtoTcp)
            {
                return Drop(ref _droppedProtocol, "a packet of IP protocol", packet[9]); // GRE, ESP … — no relay for them
            }

            if (IsFragment(packet))
            {
                return Drop(ref _droppedFragments, "a fragmented TCP segment"); // the terminating relay needs no reassembly
            }

            if (packet.Length < ihl + TcpMinHeaderLen)
            {
                return Drop(ref _droppedMalformed, "a truncated TCP header");
            }

            if ((packet[ihl + 13] & (TcpSyn | TcpAck)) == TcpSyn)
            {
                return HandleSyn(packet, ihl);
            }

            return HandleTcpSegment(packet, ihl);
        }
        catch
        {
            Interlocked.Increment(ref _droppedMalformed);
            return RelayAction.Dropped; // never into the packet path
        }
    }

    /// <summary>Stops the egress and its tap loop and empties every table (the TCP cores need no other teardown).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _life.Cancel();
        _sweep.Dispose();
        lock (_tcp)
        {
            _tcp.Clear();
            _tcpInbound.Clear();
            _tcpLocalPorts.Clear();
        }

        lock (_udp)
        {
            _udp.Clear();
            _udpRemote.Clear();
        }

        lock (_echoes)
        {
            _echoes.Clear();
        }

        _egress.Dispose();
        AppLog.Info($"app direct: relay stopped (egress on {_egress.InterfaceName} disposed)");
    }

    /// <summary>Closes UDP sessions idle for longer than <see cref="UdpIdleMs"/> and takes expired or finished TCP flows out of
    /// the table (each one resets the app on expiry — see <see cref="LocalTcpFlow.TryExpire"/>). Runs every 30 s; tests call it
    /// directly after moving the injected clock. Never throws (a timer callback).</summary>
    internal void Sweep()
    {
        try
        {
            var now = _nowMs();
            lock (_udp)
            {
                List<UdpSession>? idle = null;
                foreach (var session in _udp.Values)
                {
                    if (now - Volatile.Read(ref session.LastMs) > UdpIdleMs)
                    {
                        (idle ??= []).Add(session);
                    }
                }

                if (idle is not null)
                {
                    foreach (var session in idle)
                    {
                        _udp.Remove(session.AppPort);
                        foreach (var remote in session.Remotes)
                        {
                            if (_udpRemote.TryGetValue(remote, out var owner) && owner == session)
                            {
                                _udpRemote.Remove(remote);
                            }
                        }
                    }
                }
            }

            lock (_tcp)
            {
                List<AppTuple>? expired = null;
                foreach (var (tuple, entry) in _tcp)
                {
                    if (entry.Flow.TryExpire(now)) // finished, or expired now (the core resets the app as it goes)
                    {
                        (expired ??= []).Add(tuple);
                    }
                }

                if (expired is not null)
                {
                    foreach (var tuple in expired)
                    {
                        RemoveFlowLocked(tuple);
                    }
                }
            }
        }
        catch { /* never out of a timer callback */ }
    }

    /// <summary>The TCP branch for a SYN (without ACK): opens the flow, resetting and replacing a live one on the same app
    /// tuple (last SYN wins). The core injects its own SYN-ACK and sends its SYN from here.</summary>
    private RelayAction HandleSyn(ReadOnlySpan<byte> packet, int ihl)
    {
        var tuple = new AppTuple(BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(12, 4)),
            BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl, 2)),
            BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16, 4)),
            BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl + 2, 2)));
        var localAddress = _egress.LocalAddress;
        if (localAddress == 0)
        {
            Warn($"egress on {_egress.InterfaceName} has no IPv4 address — cannot open upstream flows");
            return RelayAction.Dropped;
        }

        var now = _nowMs();
        lock (_tcp)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return RelayAction.Dropped; // checked under the lock: Dispose empties the tables after setting the flag
            }

            if (_tcp.TryGetValue(tuple, out var previous))
            {
                // Re-SYN on a live tuple: reset and replace (last SYN wins). The old core is simply forgotten — its app socket
                // is gone (only its close lets a new SYN reach this tuple) and anything late from its server leg misses the
                // table (the replacement opens with a fresh upstream port).
                RemoveFlowLocked(tuple);
            }
            else if (_tcp.Count >= TcpFlowCap)
            {
                EvictFlowsLocked(now);
                if (_tcp.Count >= TcpFlowCap)
                {
                    Warn("the TCP flow table is full — the new flow is refused");
                    return RelayAction.Dropped;
                }
            }

            if (!TryAllocateLocalPortLocked(out var localPort))
            {
                Warn("no free upstream source port — the new flow is refused");
                return RelayAction.Dropped;
            }

            try
            {
                // The core injects its SYN-ACK and sends its SYN from here, before the tables can be read again — and under
                // this lock, so the tap cannot deliver the answer to a flow that is not in it yet.
                var flow = new LocalTcpFlow(packet, ToAddress(localAddress), localPort, InjectReply, TransmitUpstream, _nowMs);
                _tcp[tuple] = new TcpEntry(flow, now, localPort);
                _tcpInbound[new EgressTuple(tuple.Remote, tuple.RemotePort, localPort)] = flow;
            }
            catch
            {
                _tcpLocalPorts.Remove(localPort); // nothing was registered — hand the port back
                throw;
            }

            return RelayAction.Consumed;
        }
    }

    /// <summary>A segment of an established flow: into the core; one of no flow: dropped and counted (this is where the
    /// kernel-forged RSTs of dead tuples fall).</summary>
    private RelayAction HandleTcpSegment(ReadOnlySpan<byte> packet, int ihl)
    {
        var tuple = new AppTuple(BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(12, 4)),
            BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl, 2)),
            BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16, 4)),
            BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl + 2, 2)));
        LocalTcpFlow? flow;
        lock (_tcp)
        {
            if (!_tcp.TryGetValue(tuple, out var entry))
            {
                return Drop(ref _droppedUnknownFlow, "a TCP segment of no flow the relay owns");
            }

            _tcp[tuple] = entry with { SeenMs = _nowMs() };
            flow = entry.Flow;
        }

        flow.Handle(packet);
        return RelayAction.Consumed;
    }

    /// <summary>The UDP branch of <see cref="Handle"/>: sends the app's datagram — its source rewritten to the egress address,
    /// source port included — out the session of its overlay source port (see the type summary).</summary>
    private RelayAction HandleUdp(ReadOnlySpan<byte> packet, int ihl)
    {
        if (IsFragment(packet))
        {
            return Drop(ref _droppedFragments, "a fragmented UDP datagram"); // the relay carries whole datagrams only
        }

        if (packet.Length < ihl + UdpOverIpv4.UdpHeaderLen)
        {
            return Drop(ref _droppedMalformed, "a truncated UDP header");
        }

        var udpLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl + 4, 2));
        if (udpLen < UdpOverIpv4.UdpHeaderLen || packet.Length < ihl + udpLen)
        {
            return Drop(ref _droppedMalformed, "a UDP datagram whose length field lies");
        }

        var appPort = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl, 2));
        var remote = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16, 4));
        var remotePort = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl + 2, 2));
        var now = _nowMs();
        lock (_udp)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return RelayAction.Dropped; // checked under the lock: Dispose empties the table after setting the flag
            }

            if (!_udp.TryGetValue(appPort, out var session))
            {
                session = new UdpSession(appPort, BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(12, 4)), now);
                if (_udp.Count >= UdpSessionCap)
                {
                    UdpSession? oldest = null;
                    foreach (var candidate in _udp.Values)
                    {
                        if (oldest is null || Volatile.Read(ref candidate.LastMs) < Volatile.Read(ref oldest.LastMs))
                        {
                            oldest = candidate;
                        }
                    }

                    _udp.Remove(oldest!.AppPort);
                    foreach (var remote0 in oldest.Remotes)
                    {
                        if (_udpRemote.TryGetValue(remote0, out var owner) && owner == oldest)
                        {
                            _udpRemote.Remove(remote0);
                        }
                    }
                }

                _udp[appPort] = session;
            }

            Volatile.Write(ref session.Overlay, BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(12, 4)));
            Volatile.Write(ref session.LastMs, now);
            var key = new UdpRemote(remote, remotePort, appPort);
            if (!session.Remotes.Contains(key))
            {
                session.Remotes.Add(key);
            }

            _udpRemote[key] = session; // the answer of each destination the session reached comes back to it
        }

        TransmitUpstream(Rerouted(packet, _egress.LocalAddress, ihl, IpProtoUdp));
        return RelayAction.Consumed;
    }

    /// <summary>The ICMP branch of <see cref="Handle"/>: an echo request goes out crafted whole by the relay (the app's id and
    /// sequence on the wire by construction — see the type summary); anything else is dropped and counted.</summary>
    private RelayAction HandleIcmp(ReadOnlySpan<byte> packet, int ihl)
    {
        if (IsFragment(packet))
        {
            return Drop(ref _droppedFragments, "a fragmented ICMP message"); // the relay carries whole messages only
        }

        var total = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2));
        if (total < ihl + IcmpHeaderLen || packet.Length < total)
        {
            return Drop(ref _droppedMalformed, "a truncated ICMP message");
        }

        if (packet[ihl] != IcmpEchoRequest || packet[ihl + 1] != 0)
        {
            return Drop(ref _droppedIcmpType, "an ICMP message of type", packet[ihl]); // timestamp, unreachable … — echo only
        }

        var remote = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16, 4));
        RecordEcho(new EchoKey(remote, BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl + 4, 2)),
            BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl + 6, 2))), BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(12, 4)));

        TransmitUpstream(Rerouted(packet[..total], _egress.LocalAddress, ihl, IpProtoIcmp));
        return RelayAction.Consumed;
    }

    /// <summary>Remembers an echo request; a full table drops every expired entry, or — when none expired — the oldest one.
    /// The same (remote, id, seq) again replaces the entry.</summary>
    private void RecordEcho(EchoKey key, uint overlay)
    {
        var now = _nowMs();
        lock (_echoes)
        {
            if (_echoes.Count >= EchoPendingCap && !_echoes.ContainsKey(key))
            {
                List<EchoKey>? expired = null;
                EchoKey? oldest = null;
                var oldestAt = long.MaxValue;
                foreach (var (candidate, echo) in _echoes)
                {
                    if (now - echo.AtMs > EchoPendingTtlMs)
                    {
                        (expired ??= []).Add(candidate);
                    }
                    else if (echo.AtMs < oldestAt)
                    {
                        oldestAt = echo.AtMs;
                        oldest = candidate;
                    }
                }

                if (expired is not null)
                {
                    foreach (var gone in expired)
                    {
                        _echoes.Remove(gone);
                    }
                }
                else if (oldest is { } gone)
                {
                    _echoes.Remove(gone);
                }
            }

            _echoes[key] = new PendingEcho(overlay, now);
        }
    }

    /// <summary>Takes the request a reply from <paramref name="remote"/> answers — the exact (remote, id, seq) entry; false when
    /// there is none or it expired. Ids cannot be rewritten any more (the relay put them on the wire itself), so the Linux
    /// ping-socket (remote, seq) fallback of the socket relay is gone.</summary>
    private bool TryClaimEcho(uint remote, ushort id, ushort seq, out EchoKey original, out PendingEcho echo)
    {
        original = new EchoKey(remote, id, seq);
        lock (_echoes)
        {
            if (!_echoes.Remove(original, out echo))
            {
                return false;
            }
        }

        return _nowMs() - echo.AtMs <= EchoPendingTtlMs;
    }

    // ---- the tap: dispatching egress answers by tuple --------------------------------------------------------

    /// <summary>The relay's tap loop body (one task over <see cref="IUpstreamEgress.RunReadLoop"/>): frames the WAN carries for
    /// someone else simply miss every table and are ignored — nothing here counts them. Never throws.</summary>
    private void OnTapFrame(ReadOnlySpan<byte> frame, BpfFrameDirection direction)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || direction == BpfFrameDirection.Outbound)
            {
                return; // the tap echoes our own transmissions (measured, spike #2 leg (b)) — those are answers we already made
            }

            if (!BpfFraming.TryParseFrame(frame, out var parsed) || !parsed.IsIpv4 || parsed.TransportOffset < 0
                || parsed.FragmentOffset != 0)
            {
                return; // ARP, a later fragment, an unparseable frame — not ours to route
            }

            if (parsed.DestinationIp != _egress.LocalAddress)
            {
                return; // not addressed to this egress — a direction the device could not tag
            }

            switch (parsed.Protocol)
            {
                case IpProtoTcp:
                    TapTcp(frame, parsed);
                    break;
                case IpProtoUdp:
                    TapUdp(frame, parsed);
                    break;
                case IpProtoIcmp:
                    TapIcmp(frame, parsed);
                    break;
            }
        }
        catch { /* never into the tap path */ }
    }

    /// <summary>Server answers to a flow's wire tuple, into the core (the raw IPv4 packet — its glue strips the Ethernet header
    /// and re-checks the tuple itself).</summary>
    private void TapTcp(ReadOnlySpan<byte> frame, BpfFraming.ParsedFrame parsed)
    {
        LocalTcpFlow? flow;
        lock (_tcp)
        {
            if (!_tcpInbound.TryGetValue(new EgressTuple(parsed.SourceIp, parsed.SourcePort, parsed.DestinationPort), out flow))
            {
                return;
            }
        }

        flow.HandleServer(frame.Slice(BpfFraming.EthernetHeaderLen));
    }

    /// <summary>Answers at a (remote, remote port, local port) the relay sent from: back to the app as a synthesized IPv4/UDP
    /// reply whose destination is the session's overlay address.</summary>
    private void TapUdp(ReadOnlySpan<byte> frame, BpfFraming.ParsedFrame parsed)
    {
        var udpLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(parsed.TransportOffset + 4, 2));
        if (udpLen < UdpOverIpv4.UdpHeaderLen || frame.Length < parsed.TransportOffset + udpLen)
        {
            return;
        }

        UdpSession? session;
        lock (_udp)
        {
            if (!_udpRemote.TryGetValue(new UdpRemote(parsed.SourceIp, parsed.SourcePort, parsed.DestinationPort), out session))
            {
                return; // some other host's conversation
            }

            Volatile.Write(ref session!.LastMs, _nowMs());
        }

        try
        {
            var payload = frame.Slice(parsed.TransportOffset + UdpOverIpv4.UdpHeaderLen, udpLen - UdpOverIpv4.UdpHeaderLen);
            var reply = UdpOverIpv4.Build(ToAddress(parsed.SourceIp), ToAddress(Volatile.Read(ref session.Overlay)),
                parsed.SourcePort, session.AppPort, payload.ToArray());
            SetUdpChecksum(reply, UdpOverIpv4.IpHeaderLen);
            _reply(reply);
        }
        catch (Exception ex)
        {
            Warn($"UDP reply not written — {ex.Message}");
        }
    }

    /// <summary>Echo replies: claimed against the pending table and rebuilt with the ORIGINAL id and seq for the reply sink.</summary>
    private void TapIcmp(ReadOnlySpan<byte> frame, BpfFraming.ParsedFrame parsed)
    {
        if (parsed.IcmpType != IcmpEchoReply || parsed.IcmpCode != 0)
        {
            return;
        }

        if (!TryClaimEcho(parsed.SourceIp, parsed.IcmpId, parsed.IcmpSequence, out var original, out var echo))
        {
            return; // unknown, expired or a duplicate — ping counts it lost
        }

        try
        {
            var total = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(16, 2)); // the reply's own length: never the frame's pad
            var end = Math.Min(BpfFraming.EthernetHeaderLen + total, frame.Length);
            _reply(BuildEchoReply(parsed.SourceIp, echo.Overlay, original.Id, original.Seq,
                frame[(parsed.TransportOffset + IcmpHeaderLen)..end]));
        }
        catch (Exception ex)
        {
            Warn($"ICMP echo reply not written — {ex.Message}");
        }
    }

    // ---- the two relay sinks -------------------------------------------------------------------------------

    /// <summary>The app-leg sink of every <see cref="LocalTcpFlow"/>: each packet it carries already has dst = the overlay
    /// address (that is the flow's construction); this hands it to the session's utun.</summary>
    private void InjectReply(byte[] packet) => _reply(packet);

    /// <summary>The server-leg sink: the IPv4 packet out the egress. A failed send is warned, not counted — the loss belongs to
    /// the app's retransmission or to ping's timeout, like on any network. An egress without an address never puts a 0.0.0.0
    /// source on the wire.</summary>
    private void TransmitUpstream(byte[] packet)
    {
        if (_egress.LocalAddress == 0 || !_egress.TryTransmit(packet))
        {
            Warn($"upstream transmit over {_egress.InterfaceName} failed");
        }
    }

    /// <summary>The app's IPv4 packet with its source rewritten to <paramref name="newSource"/>: the whole packet copied, the
    /// source address replaced, the IP header checksum recomputed — and for UDP the checksum zeroed and recomputed over the new
    /// pseudo-header (an ICMP message's own checksum does not cover addresses and survives untouched).</summary>
    private static byte[] Rerouted(ReadOnlySpan<byte> packet, uint newSource, int ihl, byte protocol)
    {
        var copy = packet.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(12, 4), newSource);
        BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(10, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(10, 2), Checksum(copy.AsSpan(0, ihl), 0));
        if (protocol == IpProtoUdp)
        {
            BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(ihl + 6, 2), 0);
            SetUdpChecksum(copy, ihl);
        }

        return copy;
    }

    /// <summary>Fills in the UDP checksum of an IPv4/UDP packet at <paramref name="udpAt"/>: RFC 768 over the pseudo-header
    /// (addresses, protocol, UDP length), the UDP header and the payload; a computed 0 goes out as 0xFFFF.</summary>
    private static void SetUdpChecksum(byte[] packet, int udpAt)
    {
        var udpLen = packet.Length - udpAt;
        uint sum = IpProtoUdp + (uint)udpLen;
        for (var i = 12; i < 20; i += 2)
        {
            sum += (uint)((packet[i] << 8) | packet[i + 1]); // source + destination address
        }

        for (var i = udpAt; i + 1 < packet.Length; i += 2)
        {
            sum += (uint)((packet[i] << 8) | packet[i + 1]);
        }

        if ((udpLen & 1) != 0)
        {
            sum += (uint)(packet[^1] << 8); // odd length: pad with a zero byte
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        var checksum = (ushort)~sum;
        if (checksum == 0)
        {
            checksum = 0xFFFF;
        }

        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(udpAt + 6, 2), checksum);
    }

    /// <summary>An IPv4 ICMP echo reply (type 0) from <paramref name="remote"/> to <paramref name="overlay"/> (big-endian IPv4)
    /// carrying <paramref name="id"/>, <paramref name="seq"/> and <paramref name="data"/>: no options, DF set, TTL 64 (the
    /// <see cref="UdpOverIpv4.Build"/> header shape), header and ICMP checksums filled in.</summary>
    internal static byte[] BuildEchoReply(uint remote, uint overlay, ushort id, ushort seq, ReadOnlySpan<byte> data)
    {
        const int icmp = UdpOverIpv4.IpHeaderLen;
        var total = icmp + IcmpHeaderLen + data.Length;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(total, ushort.MaxValue);
        var packet = new byte[total];
        packet[0] = 0x45; // version 4, IHL 5
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)total);
        packet[6] = 0x40; // DF, offset 0
        packet[8] = 64;   // TTL
        packet[9] = IpProtoIcmp;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12, 4), remote);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16, 4), overlay);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10, 2), Checksum(packet.AsSpan(0, icmp), 0));

        packet[icmp] = IcmpEchoReply; // code 0
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(icmp + 4, 2), id);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(icmp + 6, 2), seq);
        data.CopyTo(packet.AsSpan(icmp + IcmpHeaderLen));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(icmp + 2, 2), Checksum(packet.AsSpan(icmp), 0));
        return packet;
    }

    /// <summary>The Internet checksum (RFC 1071) of <paramref name="data"/> on top of <paramref name="sum"/>: the ones'
    /// complement of the folded ones'-complement sum, an odd length padded with a zero byte.</summary>
    private static ushort Checksum(ReadOnlySpan<byte> data, uint sum)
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

    /// <summary>True for an IP fragment: MF set or a non-zero fragment offset.</summary>
    private static bool IsFragment(ReadOnlySpan<byte> packet) => (packet[6] & 0x20) != 0 || (((packet[6] & 0x1F) << 8) | packet[7]) != 0;

    /// <summary>An <see cref="IPAddress"/> from a big-endian IPv4 value (the <see cref="IdNet.Core.Mesh.FlowKey"/> form).</summary>
    private static IPAddress ToAddress(uint ip)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, ip);
        return new IPAddress(bytes);
    }

    /// <summary>Hands out the next free upstream source port (the lock is held; the port also goes into
    /// <see cref="_tcpLocalPorts"/> here — the caller only rolls back on a construction failure, which cannot happen after
    /// the checks above). False when every port of the pool is live (cannot be: <see cref="TcpFlowCap"/> is far below it).</summary>
    private bool TryAllocateLocalPortLocked(out ushort port)
    {
        for (var tries = 0; tries < LocalPortCount; tries++)
        {
            var candidate = (ushort)(LocalPortFirst + (_nextLocalPort - LocalPortFirst + tries) % LocalPortCount);
            if (!_tcpLocalPorts.Contains(candidate))
            {
                _nextLocalPort = (ushort)(candidate + 1 > LocalPortFirst + LocalPortCount - 1 ? LocalPortFirst : candidate + 1);
                _tcpLocalPorts.Add(candidate);
                port = candidate;
                return true;
            }
        }

        port = 0;
        return false;
    }

    /// <summary>Takes a flow out of every TCP table (the lock is held).</summary>
    private void RemoveFlowLocked(AppTuple tuple)
    {
        if (!_tcp.Remove(tuple, out var entry))
        {
            return;
        }

        _tcpInbound.Remove(new EgressTuple(tuple.Remote, tuple.RemotePort, entry.LocalPort));
        _tcpLocalPorts.Remove(entry.LocalPort);
    }

    /// <summary>Makes room in a full flow table: finished and expired flows first (their cores reset what they owe), and if
    /// that was not enough the least recently seen one goes (its app retransmits into a closed window — it retries).</summary>
    private void EvictFlowsLocked(long now)
    {
        List<AppTuple>? expired = null;
        foreach (var (tuple, entry) in _tcp)
        {
            if (entry.Flow.TryExpire(now))
            {
                (expired ??= []).Add(tuple);
            }
        }

        if (expired is not null)
        {
            foreach (var tuple in expired)
            {
                RemoveFlowLocked(tuple);
            }

            if (_tcp.Count < TcpFlowCap)
            {
                return;
            }
        }

        var oldest = default(AppTuple);
        var oldestAt = long.MaxValue;
        foreach (var (tuple, entry) in _tcp)
        {
            if (entry.SeenMs < oldestAt)
            {
                oldestAt = entry.SeenMs;
                oldest = tuple;
            }
        }

        RemoveFlowLocked(oldest);
    }

    /// <summary>Counts a dropped packet in <paramref name="counter"/> and answers <see cref="RelayAction.Dropped"/>; the warning
    /// (with every counter so far) is only formatted when the once-a-minute slot is free.</summary>
    /// <param name="number">Appended to <paramref name="what"/> when not negative (an IP protocol, an ICMP type).</param>
    private RelayAction Drop(ref long counter, string what, int number = -1)
    {
        Interlocked.Increment(ref counter);
        try
        {
            if (TakeWarnSlot())
            {
                _diag($"app direct: relay dropped {what}{(number >= 0 ? $" {number}" : "")} — not relayed (dropped so far: "
                    + $"fragments {DroppedFragments}, other protocols {DroppedProtocol}, ICMP types {DroppedIcmpType}, "
                    + $"malformed {DroppedMalformed}, unknown flows {DroppedUnknownFlow})");
            }
        }
        catch { /* never into the packet path */ }

        return RelayAction.Dropped;
    }

    private void Warn(string reason)
    {
        try
        {
            if (TakeWarnSlot())
            {
                _diag($"app direct: relay {reason}");
            }
        }
        catch { /* never into the relay path */ }
    }

    /// <summary>True for the first warning in <see cref="WarnIntervalMs"/> (one line a minute, on the injected clock).</summary>
    private bool TakeWarnSlot()
    {
        var now = _nowMs();
        var last = Interlocked.Read(ref _lastWarnMs);
        return now - last >= WarnIntervalMs && Interlocked.CompareExchange(ref _lastWarnMs, now, last) == last;
    }
}

/// <summary>The production <see cref="IUpstreamEgress"/>: one <see cref="BpfDevice"/> on the WAN plus the
/// <see cref="BpfFraming"/> next-hop resolver — the routing-table bypass issue #19's spike #2 leg (b) measured (a
/// <c>IP_BOUND_IF</c> socket ENETUNREACHes while the app-mode <c>/1</c> split lives; a frame written to the BPF device
/// reaches the same destination anyway).
/// <para/>
/// <see cref="TryTransmit"/> resolves the packet's destination to its gateway MAC and prepends the Ethernet header (a 60-byte
/// minimum frame, padded like the builders of <see cref="BpfFraming"/>). The /1 split poisons the per-destination route lookup
/// (the utun <c>/1</c> matches first), so an answer naming another interface falls back to resolving the default route — which
/// the split deliberately leaves at the physical gateway. Resolution failures are warned by the resolver; the packet is lost
/// like on any network.
/// <para/>
/// The read loop is the device's; a transplanted WAN (gateway swap, DHCP renewal) follows the resolver's 30 s cache. Thread-
/// safe; <see cref="Dispose"/> closes the device, which also ends the loop.</summary>
internal sealed class BpfUpstreamEgress : IUpstreamEgress
{
    private readonly BpfDevice _device;
    private readonly Action<string> _warn;

    /// <summary>Opens the BPF device on <paramref name="wan"/> and reads the interface's IPv4 once (upstream sources; 0 when
    /// the interface has none, which refuses flows until a re-install sees one). Throws what
    /// <see cref="BpfDevice"/>'s constructor throws — it runs on the install path, not a packet path.</summary>
    internal BpfUpstreamEgress(string wan, Action<string>? warn = null)
    {
        _device = new BpfDevice(wan, warn);
        _warn = warn ?? (message => AppLog.Warn(message));
        InterfaceName = wan;
        LocalAddress = BpfFraming.LookupInterfaceAddress(wan).Ip;
    }

    /// <inheritdoc />
    public string InterfaceName { get; }

    /// <inheritdoc />
    public uint LocalAddress { get; }

    /// <inheritdoc />
    public bool TryTransmit(ReadOnlySpan<byte> ipv4Packet)
    {
        try
        {
            if (ipv4Packet.Length < 20 || (ipv4Packet[0] >> 4) != 4)
            {
                return false; // the relay hands whole IPv4 packets; guard anyway — a lost packet beats a throw
            }

            if (!TryResolveNextHop(BinaryPrimitives.ReadUInt32BigEndian(ipv4Packet.Slice(16, 4)), out var hop))
            {
                return false;
            }

            var frame = new byte[Math.Max(BpfFraming.EthernetHeaderLen + ipv4Packet.Length, BpfFraming.MinFrameLen)];
            hop.GatewayMac.CopyTo(frame.AsSpan(0, 6));
            hop.InterfaceMac.CopyTo(frame.AsSpan(6, 6));
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12, 2), BpfFraming.EtherTypeIpv4);
            ipv4Packet.CopyTo(frame.AsSpan(BpfFraming.EthernetHeaderLen));
            return _device.TryTransmit(frame);
        }
        catch
        {
            return false; // never into the packet path
        }
    }

    /// <summary>Reads the device's tap until <paramref name="cancellation"/> ends it (never throws — the device's contract).
    /// The caller drops the echoed <see cref="BpfFrameDirection.Outbound"/> frames by tuple.</summary>
    public void RunReadLoop(CancellationToken cancellation, Action<ReadOnlySpan<byte>, BpfFrameDirection> onFrame) =>
        _device.RunReadLoop(cancellation, onFrame);

    public void Dispose() => _device.Dispose();

    /// <summary>The destination's gateway MAC — or, while the app-mode /1 split poisons the lookup (an answer naming the utun,
    /// or no answer at all), the default route's: that route is the physical gateway the split never touches, and the BPF write
    /// consults no routing table.</summary>
    private bool TryResolveNextHop(uint destination, out BpfFraming.NextHop hop)
    {
        if (BpfFraming.TryResolveNextHop(destination, out hop, _warn) && hop.Interface == InterfaceName)
        {
            return true;
        }

        if (destination == 0)
        {
            return false; // the fallback IS the default-route resolution — asked and answered
        }

        return BpfFraming.TryResolveNextHop(0, out hop, _warn) && hop.Interface == InterfaceName;
    }
}
