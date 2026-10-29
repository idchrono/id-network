using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using IdNet.Core.Net;
using IdNet.Core.Protocol;

namespace IdNet.Client.Mac;

/// <summary>What <see cref="MacLocalRelay.Handle"/> wants done with a packet the mesh handed to "this device".</summary>
internal enum RelayAction
{
    /// <summary>Write the packet back into the utun unchanged — pf <c>route-to</c>s it onto <c>lo0</c> and <c>rdr</c>s it to the
    /// relay's listener (TCP).</summary>
    WriteBack,

    /// <summary>The relay took the packet over (sent it out its own socket); nothing to write.</summary>
    Consumed,

    /// <summary>Not relayable (malformed, or a protocol the relay does not carry) — the packet is dropped.</summary>
    Dropped,
}

/// <summary>"This device" for app groups on macOS (plan macos-app-groups, phase 2 step 11): the user-space relay that carries a direct
/// verdict out the physical interface. One instance per app-mode session, disposed with it.
/// <para/>
/// TCP: <see cref="Handle"/> answers <see cref="RelayAction.WriteBack"/> for every IPv4 TCP packet and, for a SYN (without ACK),
/// first records the destination keyed by the app's source port in a bounded pending table (<see cref="PendingCap"/>, entries live
/// <see cref="PendingTtlMs"/>; last SYN wins). Recording happens BEFORE the packet is written back, so the entry exists by the time
/// pf has <c>rdr</c>'d the SYN and the kernel hands the connection to the listener on <c>127.0.0.1:</c><see cref="Port"/>. The
/// accepted socket's peer port claims the entry (none, or expired → RST via <c>SO_LINGER</c> 0 — the app retries); an upstream
/// socket from the factory (default: scoped to the WAN with <c>IP_BOUND_IF</c>, see <see cref="SocketMarking.TryBindInterface"/>)
/// connects to the original destination (failure → RST); then both directions are spliced with half-close, and a reset on one leg
/// resets the other. The kernel completes the app's handshake before the upstream connect, so a refused destination shows up as a
/// reset after "connected" (plan Risks).
/// <para/>
/// UDP: an unfragmented IPv4 datagram answers <see cref="RelayAction.Consumed"/> and goes out the session of its overlay source
/// port — one unconnected upstream socket per port from the same factory (endpoint-independent: <c>SendTo</c> any destination).
/// Each session's receive loop turns a reply into <see cref="UdpOverIpv4.Build"/>(remote, overlay, remote port, app port) with the
/// UDP checksum filled in and hands it to the reply sink (the session's <c>ITun.Write</c>). The overlay address is the source of
/// the latest datagram on that port (no constructor parameter), so it follows an overlay-IP change on a re-install. Sessions close
/// after <see cref="UdpIdleMs"/> without a datagram either way (swept every 30 s); past <see cref="UdpSessionCap"/> the least
/// recently used one is closed. A fragment (MF set or offset ≠ 0) is <see cref="RelayAction.Dropped"/>.
/// <para/>
/// ICMP: an unfragmented echo request answers <see cref="RelayAction.Consumed"/> and goes out one <c>SOCK_DGRAM</c> /
/// <c>IPPROTO_ICMP</c> upstream socket per relay (same factory; the kernel owns the IP header). The request is remembered as
/// (remote, id, seq) → overlay source in a bounded table (<see cref="EchoPendingCap"/>, entries live <see cref="EchoPendingTtlMs"/>).
/// A reply is matched on (remote, id, seq) — or, where the kernel rewrote the id (Linux ping sockets), on the oldest request with
/// the same (remote, seq) — and rebuilt by <see cref="BuildEchoReply"/> with the ORIGINAL id and seq for the reply sink.
/// <para/>
/// Drops: other ICMP types, other IP protocols (GRE, ESP …), UDP / ICMP fragments and malformed packets answer
/// <see cref="RelayAction.Dropped"/>, are counted per reason (<see cref="DroppedFragments"/>, <see cref="DroppedProtocol"/>,
/// <see cref="DroppedIcmpType"/>, <see cref="DroppedMalformed"/>) and warned through the diag sink — like every relay warning, at
/// most once per <c>WarnIntervalMs</c> (1 min) on the injected clock. A missing upstream socket is warned, not counted.
/// <para/>
/// <see cref="Handle"/> runs on the TUN pump: it is synchronous, never throws, and copies what it keeps (the span is a pooled
/// buffer). Created and disposed by <see cref="MacPlatform.InstallAppDirect"/> / <see cref="MacPlatform.RemoveAppDirect"/>. Thread-safe.</summary>
internal sealed partial class MacLocalRelay : IDisposable
{
    /// <summary>Most SYNs waiting for their connection to be accepted; a full table evicts expired entries, else the oldest.</summary>
    internal const int PendingCap = 8192;

    /// <summary>How long a recorded SYN can still be claimed by an accepted connection (30 s), in milliseconds.</summary>
    internal const long PendingTtlMs = 30_000;

    /// <summary>Most UDP sessions open at once; a new one past this closes the least recently used.</summary>
    internal const int UdpSessionCap = 1024;

    /// <summary>A UDP session with no datagram either way for this long (2 min, the resolver's UDP TTL) is closed, in milliseconds.</summary>
    internal const long UdpIdleMs = 120_000;

    /// <summary>Most echo requests waiting for their reply; a full table evicts expired entries, else the oldest.</summary>
    internal const int EchoPendingCap = 1024;

    /// <summary>How long an echo request can still be matched by a reply (10 s), in milliseconds.</summary>
    internal const long EchoPendingTtlMs = 10_000;

    /// <summary>Time to establish the upstream TCP connection (the <see cref="Socks5Options.ConnectTimeout"/> default).</summary>
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan UdpSweepInterval = TimeSpan.FromSeconds(30);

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

    private readonly Func<SocketType, ProtocolType, Socket> _upstream;
    private readonly Action<byte[]> _reply;
    private readonly Func<long> _nowMs;
    private readonly Action<string> _diag;
    private readonly Dictionary<int, PendingFlow> _pending = [];
    private readonly Dictionary<int, UdpSession> _udp = [];
    private readonly Dictionary<EchoKey, PendingEcho> _echoes = []; // its lock also guards _icmp
    private Socket? _icmp;
    private readonly Timer _udpSweep;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _life = new(); // never disposed: in-flight handlers may still link to its token
    private readonly ConcurrentDictionary<Socket, byte> _sockets = [];
    private long _lastWarnMs = -WarnIntervalMs; // the first warning always logs
    private long _droppedFragments;
    private long _droppedProtocol;
    private long _droppedIcmpType;
    private long _droppedMalformed;
    private int _disposed;

    /// <summary>A recorded SYN: the original destination (big-endian IPv4, the <see cref="IdNet.Core.Mesh.FlowKey"/> form) and
    /// when it was seen.</summary>
    private readonly record struct PendingFlow(uint DstIp, int DstPort, long AtMs);

    /// <summary>An echo request in flight: the remote it went to (big-endian IPv4) and the app's id and sequence number.</summary>
    private readonly record struct EchoKey(uint Remote, ushort Id, ushort Seq);

    /// <summary>Where the reply of an <see cref="EchoKey"/> goes (the overlay source, big-endian IPv4) and when it was sent.</summary>
    private readonly record struct PendingEcho(uint Overlay, long AtMs);

    /// <summary>One UDP session: the upstream socket of an overlay source port. <see cref="Overlay"/> (big-endian IPv4) and
    /// <see cref="LastMs"/> are refreshed by every datagram either way.</summary>
    private sealed class UdpSession(int appPort, Socket socket, uint overlay, long nowMs)
    {
        public readonly int AppPort = appPort;
        public readonly Socket Socket = socket;
        public uint Overlay = overlay;
        public long LastMs = nowMs;
    }

    /// <summary>Production: upstream sockets are scoped to <paramref name="wan"/> (e.g. <c>en0</c>) by its interface index,
    /// looked up once here (<c>if_nametoindex</c>) — throws when there is no such interface (or off macOS).</summary>
    /// <param name="reply">Receives every synthesized UDP / ICMP reply packet (the session's <c>ITun.Write</c>).</param>
    internal MacLocalRelay(string wan, Action<byte[]> reply)
        : this(UpstreamBoundTo(wan), reply)
    {
    }

    /// <param name="upstream">Creates an unconnected IPv4 socket of the given type for an upstream leg — (Stream, Tcp),
    /// (Dgram, Udp) or (Dgram, Icmp) (test seam: plain loopback sockets; an unbound datagram socket is bound to
    /// <c>0.0.0.0:0</c>).</param>
    /// <param name="reply">Receives every synthesized UDP / ICMP reply packet; must not block (test seam: a queue).</param>
    /// <param name="nowMs">Monotonic clock in milliseconds (default <see cref="Environment.TickCount64"/>; test seam).</param>
    /// <param name="diag">Receives the relay's warnings, at most one a minute (default <see cref="AppLog.Warn"/>; test seam).</param>
    internal MacLocalRelay(Func<SocketType, ProtocolType, Socket> upstream, Action<byte[]> reply, Func<long>? nowMs = null,
        Action<string>? diag = null)
    {
        _upstream = upstream;
        _reply = reply;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _diag = diag ?? (message => AppLog.Warn(message));
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _udpSweep = new Timer(_ => SweepUdp(), null, UdpSweepInterval, UdpSweepInterval);
        AppLog.Info($"app direct: relay listening on 127.0.0.1:{Port}");
        _ = AcceptLoop();
    }

    /// <summary>The listener's port on <c>127.0.0.1</c> — the <c>rdr</c> target of the pf block.</summary>
    internal int Port { get; }

    /// <summary>UDP / ICMP packets dropped because they were IP fragments (MF set or offset ≠ 0).</summary>
    internal long DroppedFragments => Interlocked.Read(ref _droppedFragments);

    /// <summary>Packets dropped because their IP protocol is not TCP, UDP or ICMP (GRE, ESP …).</summary>
    internal long DroppedProtocol => Interlocked.Read(ref _droppedProtocol);

    /// <summary>ICMP messages dropped because they were not an echo request (type 8, code 0).</summary>
    internal long DroppedIcmpType => Interlocked.Read(ref _droppedIcmpType);

    /// <summary>Packets dropped as malformed: short, not IPv4, a bad IHL, a truncated header or a lying length field.</summary>
    internal long DroppedMalformed => Interlocked.Read(ref _droppedMalformed);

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

    /// <summary>Classifies one IPv4 packet with a direct verdict (see the type summary). Never throws.</summary>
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

            if ((((packet[6] & 0x1F) << 8) | packet[7]) != 0)
            {
                return RelayAction.WriteBack; // a later fragment of a TCP segment: no header here, the kernel reassembles
            }

            if (packet.Length < ihl + TcpMinHeaderLen)
            {
                return Drop(ref _droppedMalformed, "a truncated TCP header");
            }

            if ((packet[ihl + 13] & (TcpSyn | TcpAck)) == TcpSyn)
            {
                RecordSyn(
                    BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl, 2)),
                    BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16, 4)),
                    BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl + 2, 2)));
            }

            return RelayAction.WriteBack;
        }
        catch
        {
            Interlocked.Increment(ref _droppedMalformed);
            return RelayAction.Dropped; // never into the packet path
        }
    }

    /// <summary>Stops the listener and closes every relayed connection and UDP session.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _life.Cancel();
        _listener.Stop();
        _udpSweep.Dispose();
        foreach (var socket in _sockets.Keys)
        {
            socket.Dispose();
        }

        lock (_pending)
        {
            _pending.Clear();
        }

        UdpSession[] sessions;
        lock (_udp)
        {
            sessions = [.. _udp.Values];
            _udp.Clear();
        }

        foreach (var session in sessions)
        {
            session.Socket.Dispose();
        }

        Socket? icmp;
        lock (_echoes)
        {
            icmp = _icmp;
            _icmp = null;
            _echoes.Clear();
        }

        icmp?.Dispose();
        AppLog.Info($"app direct: relay stopped listening on 127.0.0.1:{Port}");
    }

    /// <summary>Closes every UDP session idle for longer than <see cref="UdpIdleMs"/>. Runs every 30 s; tests call it directly
    /// after moving the injected clock. Never throws (a timer callback).</summary>
    internal void SweepUdp()
    {
        try
        {
            var now = _nowMs();
            List<UdpSession>? idle = null;
            lock (_udp)
            {
                foreach (var session in _udp.Values)
                {
                    if (now - Volatile.Read(ref session.LastMs) > UdpIdleMs)
                    {
                        (idle ??= []).Add(session);
                    }
                }

                if (idle is null)
                {
                    return;
                }

                foreach (var session in idle)
                {
                    _udp.Remove(session.AppPort);
                }
            }

            foreach (var session in idle)
            {
                session.Socket.Dispose(); // ends its receive loop
            }
        }
        catch { /* never out of a timer callback */ }
    }

    /// <summary>The UDP branch of <see cref="Handle"/>: sends the payload out the session of the overlay source port.</summary>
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
        var session = UdpSessionFor(appPort, BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(12, 4)));
        if (session is null)
        {
            return RelayAction.Dropped; // no upstream socket (warned) or disposed
        }

        var target = new IPEndPoint(ToAddress(BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16, 4))),
            BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl + 2, 2)));
        try
        {
            session.Socket.SendTo(packet.Slice(ihl + UdpOverIpv4.UdpHeaderLen, udpLen - UdpOverIpv4.UdpHeaderLen), SocketFlags.None, target);
        }
        catch (Exception ex)
        {
            Warn($"UDP send to {target} failed — {ex.Message}"); // lost like on any network; the app retries
        }

        return RelayAction.Consumed;
    }

    /// <summary>The session of <paramref name="appPort"/> (refreshed), or a new one — evicting the least recently used when
    /// <see cref="UdpSessionCap"/> are open. Null when no upstream socket could be made or the relay is disposed.</summary>
    private UdpSession? UdpSessionFor(int appPort, uint overlay)
    {
        var now = _nowMs();
        UdpSession? evicted = null;
        UdpSession session;
        lock (_udp)
        {
            if (_udp.TryGetValue(appPort, out var existing))
            {
                Volatile.Write(ref existing.Overlay, overlay);
                Volatile.Write(ref existing.LastMs, now);
                return existing;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return null; // checked under the lock: Dispose empties the table after setting the flag
            }

            Socket socket;
            try
            {
                socket = NewDatagramSocket(ProtocolType.Udp);
            }
            catch (Exception ex)
            {
                Warn($"no upstream UDP socket — {ex.Message}");
                return null;
            }

            if (_udp.Count >= UdpSessionCap)
            {
                foreach (var candidate in _udp.Values)
                {
                    if (evicted is null || Volatile.Read(ref candidate.LastMs) < Volatile.Read(ref evicted.LastMs))
                    {
                        evicted = candidate;
                    }
                }

                _udp.Remove(evicted!.AppPort);
            }

            session = new UdpSession(appPort, socket, overlay, now);
            _udp[appPort] = session;
        }

        evicted?.Socket.Dispose();
        _ = ReceiveUdpAsync(session);
        return session;
    }

    /// <summary>A bound, non-blocking upstream datagram socket — <see cref="ProtocolType.Udp"/> or <see cref="ProtocolType.Icmp"/>.</summary>
    private Socket NewDatagramSocket(ProtocolType protocol)
    {
        var socket = _upstream(SocketType.Dgram, protocol);
        try
        {
            if (!socket.IsBound)
            {
                socket.Bind(new IPEndPoint(IPAddress.Any, 0)); // the receive loop needs the local port before the first SendTo
            }

            socket.Blocking = false; // SendTo runs on the TUN pump: a full send buffer loses the datagram instead of stalling
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Writes every datagram the session's socket receives back to the app as a synthesized IPv4/UDP packet, until the
    /// socket is closed (idle, evicted, disposed) or fails.</summary>
    private async Task ReceiveUdpAsync(UdpSession session)
    {
        var buffer = new byte[64 * 1024]; // the largest datagram, so nothing is truncated
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!_life.IsCancellationRequested)
            {
                SocketReceiveFromResult got;
                try
                {
                    got = await session.Socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _life.Token);
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    continue; // Windows reports an ICMP port-unreachable for an earlier SendTo here; the socket is fine
                }

                if (got.RemoteEndPoint is not IPEndPoint { AddressFamily: AddressFamily.InterNetwork } from)
                {
                    continue;
                }

                Volatile.Write(ref session.LastMs, _nowMs());
                try
                {
                    var reply = UdpOverIpv4.Build(from.Address, ToAddress(Volatile.Read(ref session.Overlay)), from.Port,
                        session.AppPort, buffer.AsSpan(0, got.ReceivedBytes).ToArray());
                    SetUdpChecksum(reply);
                    _reply(reply);
                }
                catch (Exception ex)
                {
                    Warn($"UDP reply not written — {ex.Message}");
                }
            }
        }
        catch (Exception) { /* closed: idle, evicted or disposed — or a socket error, which ends the session below */ }
        finally
        {
            lock (_udp)
            {
                if (_udp.TryGetValue(session.AppPort, out var current) && current == session)
                {
                    _udp.Remove(session.AppPort);
                }
            }

            session.Socket.Dispose();
        }
    }

    /// <summary>Fills in the UDP checksum of a <see cref="UdpOverIpv4.Build"/> packet, which leaves it 0 ("none"): RFC 768 over
    /// the pseudo-header (addresses, protocol, UDP length), the UDP header and the payload; a computed 0 goes out as 0xFFFF.</summary>
    private static void SetUdpChecksum(byte[] packet)
    {
        const int udp = UdpOverIpv4.IpHeaderLen;
        var udpLen = packet.Length - udp;
        uint sum = IpProtoUdp + (uint)udpLen;
        for (var i = 12; i < udp; i += 2)
        {
            sum += (uint)((packet[i] << 8) | packet[i + 1]); // source + destination address
        }

        for (var i = udp; i + 1 < packet.Length; i += 2)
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

        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(udp + 6, 2), checksum);
    }

    /// <summary>The ICMP branch of <see cref="Handle"/>: an echo request goes out the relay's ICMP socket (see the type summary);
    /// anything else is dropped and counted.</summary>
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

        var socket = IcmpSocket();
        if (socket is null)
        {
            return RelayAction.Dropped; // no upstream socket (warned) or disposed
        }

        var remote = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16, 4));
        RecordEcho(new EchoKey(remote, BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl + 4, 2)),
            BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(ihl + 6, 2))), BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(12, 4)));

        var message = packet[ihl..total].ToArray(); // the kernel adds the IP header (and recomputes the checksum on Linux)
        message[2] = 0;
        message[3] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2, 2), Checksum(message, 0));
        var target = new IPEndPoint(ToAddress(remote), 0);
        try
        {
            socket.SendTo(message, SocketFlags.None, target);
        }
        catch (Exception ex)
        {
            Warn($"ICMP echo to {target.Address} failed — {ex.Message}"); // lost like on any network; ping reports a timeout
        }

        return RelayAction.Consumed;
    }

    /// <summary>The relay's ICMP socket, made (and its receive loop started) on first use. Null when no upstream socket could
    /// be made — retried on the next echo — or the relay is disposed.</summary>
    private Socket? IcmpSocket()
    {
        Socket socket;
        lock (_echoes)
        {
            if (_icmp is not null)
            {
                return _icmp;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return null; // checked under the lock: Dispose takes the socket after setting the flag
            }

            try
            {
                socket = NewDatagramSocket(ProtocolType.Icmp);
            }
            catch (Exception ex)
            {
                Warn($"no upstream ICMP socket — {ex.Message}");
                return null;
            }

            _icmp = socket;
        }

        _ = ReceiveIcmpAsync(socket);
        return socket;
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

    /// <summary>Takes the request a reply from <paramref name="remote"/> answers: the exact (remote, id, seq) entry, else —
    /// the kernel rewrote the id (Linux ping sockets use their own) — the oldest entry with the same remote and seq. False when
    /// there is none or it expired. <paramref name="original"/> carries the app's id.</summary>
    private bool TryClaimEcho(uint remote, ushort id, ushort seq, out EchoKey original, out PendingEcho echo)
    {
        lock (_echoes)
        {
            original = new EchoKey(remote, id, seq);
            if (!_echoes.Remove(original, out echo))
            {
                var found = false;
                foreach (var (candidate, pending) in _echoes)
                {
                    if (candidate.Remote == remote && candidate.Seq == seq && (!found || pending.AtMs < echo.AtMs))
                    {
                        (original, echo, found) = (candidate, pending, true);
                    }
                }

                if (!found)
                {
                    return false;
                }

                _echoes.Remove(original);
            }
        }

        return _nowMs() - echo.AtMs <= EchoPendingTtlMs;
    }

    /// <summary>Writes every echo reply the ICMP socket receives back to the app as a rebuilt IPv4/ICMP packet (original id and
    /// seq), until the socket is closed (disposed) or fails — the next echo then makes a new one.</summary>
    private async Task ReceiveIcmpAsync(Socket socket)
    {
        var buffer = new byte[64 * 1024]; // the largest datagram, so nothing is truncated
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!_life.IsCancellationRequested)
            {
                var got = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _life.Token);
                if (got.RemoteEndPoint is not IPEndPoint { AddressFamily: AddressFamily.InterNetwork } from
                    || !TryParseEchoReply(buffer.AsSpan(0, got.ReceivedBytes), out var id, out var seq, out var dataAt))
                {
                    continue; // not an echo reply (the socket may also see other ICMP messages)
                }

                var remote = BinaryPrimitives.ReadUInt32BigEndian(from.Address.GetAddressBytes());
                if (!TryClaimEcho(remote, id, seq, out var original, out var echo))
                {
                    continue; // unknown, expired or a duplicate — ping counts it lost
                }

                try
                {
                    _reply(BuildEchoReply(remote, echo.Overlay, original.Id, original.Seq, buffer.AsSpan(dataAt, got.ReceivedBytes - dataAt)));
                }
                catch (Exception ex)
                {
                    Warn($"ICMP echo reply not written — {ex.Message}");
                }
            }
        }
        catch (Exception) { /* closed: disposed — or a socket error, which ends this socket below */ }
        finally
        {
            lock (_echoes)
            {
                if (_icmp == socket)
                {
                    _icmp = null;
                }
            }

            socket.Dispose();
        }
    }

    /// <summary>Reads an ICMP echo reply (type 0, code 0) as an ICMP datagram socket returns it: Linux hands over the ICMP
    /// message alone, macOS (xnu) prefixes the received IPv4 header. A leading IPv4 header is recognised by its version nibble
    /// (an echo reply's first byte, its type, is 0) and skipped by its IHL; its length field is not trusted (xnu may have
    /// rewritten it), the datagram's own length is. False for anything else.</summary>
    /// <param name="dataAt">Where the echo data (after the 8-byte ICMP header) starts in <paramref name="datagram"/>.</param>
    internal static bool TryParseEchoReply(ReadOnlySpan<byte> datagram, out ushort id, out ushort seq, out int dataAt)
    {
        id = 0;
        seq = 0;
        dataAt = 0;
        var at = 0;
        if (datagram.Length > 0 && (datagram[0] >> 4) == 4)
        {
            at = (datagram[0] & 0x0F) * 4;
            if (at < 20 || datagram.Length < at || datagram[9] != IpProtoIcmp)
            {
                return false; // a garbage IHL, or not ICMP at all
            }
        }

        if (datagram.Length < at + IcmpHeaderLen || datagram[at] != IcmpEchoReply || datagram[at + 1] != 0)
        {
            return false;
        }

        id = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(at + 4, 2));
        seq = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(at + 6, 2));
        dataAt = at + IcmpHeaderLen;
        return true;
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

    private void RecordSyn(int srcPort, uint dstIp, int dstPort)
    {
        var now = _nowMs();
        lock (_pending)
        {
            if (_pending.Count >= PendingCap && !_pending.ContainsKey(srcPort))
            {
                EvictLocked(now);
            }

            _pending[srcPort] = new PendingFlow(dstIp, dstPort, now); // last SYN wins (retransmit or a reused port)
        }
    }

    /// <summary>Makes room in a full table: every expired entry goes, or — when none expired — the oldest one.</summary>
    private void EvictLocked(long now)
    {
        List<int>? expired = null;
        var oldestPort = -1;
        var oldestAt = long.MaxValue;
        foreach (var (port, flow) in _pending)
        {
            if (now - flow.AtMs > PendingTtlMs)
            {
                (expired ??= []).Add(port);
            }
            else if (flow.AtMs < oldestAt)
            {
                oldestAt = flow.AtMs;
                oldestPort = port;
            }
        }

        if (expired is not null)
        {
            foreach (var port in expired)
            {
                _pending.Remove(port);
            }
        }
        else if (oldestPort >= 0)
        {
            _pending.Remove(oldestPort);
        }
    }

    /// <summary>Takes the pending entry of <paramref name="srcPort"/>; false when there is none or it expired.</summary>
    private bool TryClaim(int srcPort, out IPEndPoint target)
    {
        target = null!;
        PendingFlow flow;
        lock (_pending)
        {
            if (!_pending.Remove(srcPort, out flow))
            {
                return false;
            }
        }

        if (_nowMs() - flow.AtMs > PendingTtlMs)
        {
            return false;
        }

        target = new IPEndPoint(ToAddress(flow.DstIp), flow.DstPort);
        return true;
    }

    private async Task AcceptLoop()
    {
        while (!_life.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await _listener.AcceptSocketAsync(_life.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (_life.IsCancellationRequested)
                {
                    break;
                }

                Warn($"accept failed — {ex.Message}");
                continue;
            }

            _ = Task.Run(() => ServeAsync(socket)); // off the accept loop: the upstream connect may take a while
        }
    }

    private async Task ServeAsync(Socket client)
    {
        _sockets.TryAdd(client, 0);
        Socket? upstream = null;
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || !TryClaim(((IPEndPoint)client.RemoteEndPoint!).Port, out var target))
            {
                Reset(client); // no SYN seen for this port (or too old): the app retries
                return;
            }

            upstream = await ConnectAsync(target);
            if (upstream is null)
            {
                Reset(client); // the app sees the refused / unreachable destination as a reset
                return;
            }

            client.NoDelay = true; // forward each read as it comes — both legs already ran their own Nagle where it mattered
            upstream.NoDelay = true;
            if (!await RelayAsync(client, upstream))
            {
                Reset(client);
                Reset(upstream);
            }
        }
        catch (Exception) { /* connection ended — cleanup below */ }
        finally
        {
            _sockets.TryRemove(client, out _);
            client.Dispose();
            if (upstream is not null)
            {
                _sockets.TryRemove(upstream, out _);
                upstream.Dispose();
            }
        }
    }

    private async Task<Socket?> ConnectAsync(IPEndPoint target)
    {
        Socket socket;
        try
        {
            socket = _upstream(SocketType.Stream, ProtocolType.Tcp);
        }
        catch (Exception ex)
        {
            Warn($"no upstream socket — {ex.Message}");
            return null;
        }

        _sockets.TryAdd(socket, 0);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            timeout.CancelAfter(ConnectTimeout);
            await socket.ConnectAsync(target, timeout.Token);
            return socket; // stays in _sockets for the relay; ServeAsync removes it
        }
        catch (Exception)
        {
            _sockets.TryRemove(socket, out _);
            socket.Dispose();
            return null;
        }
    }

    /// <summary>Copies both directions until each has reached EOF; an EOF is forwarded as a half-close (shutdown send). False
    /// when either side failed (reset / abort / disposal) — that ends both directions. The <c>Socks5Server</c> relay, copied.</summary>
    private async Task<bool> RelayAsync(Socket client, Socket upstream)
    {
        using var link = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        var done = await Task.WhenAll(PumpAsync(client, upstream, link), PumpAsync(upstream, client, link));
        return done[0] && done[1];
    }

    private static async Task<bool> PumpAsync(Socket from, Socket to, CancellationTokenSource link)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = await from.ReceiveAsync(buffer, SocketFlags.None, link.Token);
                if (read == 0)
                {
                    break;
                }

                var sent = 0;
                while (sent < read)
                {
                    sent += await to.SendAsync(buffer.AsMemory(sent, read - sent), SocketFlags.None, link.Token);
                }
            }

            to.Shutdown(SocketShutdown.Send);
            return true;
        }
        catch (Exception)
        {
            link.Cancel(); // reset / abort on one side ends the whole relay
            return false;
        }
    }

    /// <summary>Closes <paramref name="socket"/> with an RST (<c>SO_LINGER</c> on, timeout 0) instead of a FIN.</summary>
    private static void Reset(Socket socket)
    {
        try
        {
            socket.LingerState = new LingerOption(true, 0);
            socket.Close();
        }
        catch { /* already gone */ }
    }

    /// <summary>The production upstream factory: a socket scoped to <paramref name="wan"/> with <c>IP_BOUND_IF</c>. A socket the
    /// kernel would not scope is refused — unscoped, it would follow the utun <c>/1</c> split back into the tunnel.</summary>
    private static Func<SocketType, ProtocolType, Socket> UpstreamBoundTo(string wan)
    {
        var index = (int)Darwin.if_nametoindex(wan);
        if (index == 0)
        {
            throw new IOException($"app direct: no network interface named \"{wan}\" (errno {Marshal.GetLastPInvokeError()})");
        }

        return (type, protocol) =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, type, protocol);
            string? why = null;
            if (!SocketMarking.TryBindInterface(socket, index, d => why = d))
            {
                socket.Dispose();
                throw new IOException(why ?? $"IP_BOUND_IF {wan} not applied");
            }

            return socket;
        };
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
                    + $"malformed {DroppedMalformed})");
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

    /// <summary>The libSystem export this file needs, through the source-generated interop like <see cref="MacSocketOwner"/>.
    /// Resolved at first call, so this compiles and loads on any host.</summary>
    private static partial class Darwin
    {
        // unsigned int if_nametoindex(const char *ifname);
        [LibraryImport("libSystem.B.dylib", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial uint if_nametoindex(string ifname);
    }
}
