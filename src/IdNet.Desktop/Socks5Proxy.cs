using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using IdNet.Core;

namespace IdNet.Desktop;

/// <summary>A local SOCKS5 proxy (no auth) whose traffic rides the mesh: every outbound socket it opens is
/// stamped with <see cref="Rt.ProxyMark"/> so the kernel's policy routing (<see cref="NetConfig.SetupProxyRouting"/>)
/// sends it through the TUN — the rest of the host keeps its normal routing, unlike full tunnel. CONNECT pipes
/// TCP over a marked socket; UDP ASSOCIATE relays datagrams over per-target marked sockets. Domain targets are
/// resolved THROUGH the mesh (the profile's DNS servers, over a marked socket) and fall back to the local
/// resolver only when the tunnel has no answer, so names don't leak to the LAN by default. The <see cref="Engine"/>
/// starts one per proxy-mode session and stops it on disconnect.</summary>
public sealed class Socks5Proxy : IAsyncDisposable
{
    // ---- RFC 1928 reply codes -----------------------------------------------------------
    private const byte RepSuccess = 0x00,
        RepGeneralFailure = 0x01,
        RepNetworkUnreachable = 0x03,
        RepHostUnreachable = 0x04,
        RepConnectionRefused = 0x05,
        RepCommandNotSupported = 0x07,
        RepAddressNotSupported = 0x08;

    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DnsTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DnsMinTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DnsMaxTtl = TimeSpan.FromSeconds(300);
    private static readonly TimeSpan DnsNegativeTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);

    private readonly IPAddress _bind;
    private readonly IReadOnlyList<IPEndPoint> _tunnelDns;
    private readonly bool _stealth;
    private readonly Action<string>? _diag;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _dnsCacheGate = new();
    private readonly Dictionary<string, (IPAddress? Ip, DateTime ExpiresUtc)> _dnsCache = new();
    private int _started, _markChecked;

    private long _dnsCacheHits, _dnsCacheMisses, _dnsTunnelQueries, _dnsLocalQueries, _dnsFailures;
    private long _dnsTotalLatencyMs;

    /// <param name="bind">Interface to listen on (127.0.0.1 = local-only clients).</param>
    /// <param name="port">TCP port (0 = ephemeral — read <see cref="Port"/> after <see cref="Start"/>).</param>
    /// <param name="tunnelDns">Resolvers to query THROUGH the mesh (the profile's dns list); null/empty = local resolution only.</param>
    /// <param name="stealth">When true, local DNS fallback is disabled — all resolution must go through the tunnel.</param>
    public Socks5Proxy(IPAddress bind, int port, IReadOnlyList<IPEndPoint>? tunnelDns = null, bool stealth = false, Action<string>? diag = null)
    {
        _bind = bind;
        _tunnelDns = tunnelDns ?? [];
        _stealth = stealth;
        _diag = diag;
        _listener = new TcpListener(bind, port);
    }

    /// <summary>The bound port (the real value when constructed with port 0 — meaningful after <see cref="Start"/>).</summary>
    public int Port { get; private set; }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        CheckMarkOnce();
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint)!.Port;
        _diag?.Invoke($"SOCKS5 listening on {_bind}:{Port} — its traffic is stamped {Rt.ProxyMark:x} and routed through the mesh");
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>One probe per proxy lifetime: without the mark the proxy still answers, but its connections go
    /// DIRECT — the user must see that loudly in the log.</summary>
    private void CheckMarkOnce()
    {
        if (Interlocked.Exchange(ref _markChecked, 1) == 1) return;
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (!SocketMarking.TryMark(probe, Rt.ProxyMark, _diag))
            _diag?.Invoke("SOCKS5: WARNING — cannot stamp the proxy's sockets (needs root/CAP_NET_ADMIN): its connections will go DIRECT, not through the mesh");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try { client = await _listener.AcceptSocketAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (Exception) { break; } // listener closed/shutting down
            _ = Task.Run(() => HandleConnectionAsync(client, ct).ConfigureAwait(false));
        }
    }

    // ---- one SOCKS client connection ------------------------------------------------------

    private async Task HandleConnectionAsync(Socket client, CancellationToken ct)
    {
        using var net = new NetworkStream(client, ownsSocket: true);
        try
        {
            using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hs.CancelAfter(HandshakeTimeout);

            // Greeting: VER NMETHODS METHODS — we only speak "no authentication required".
            var head = new byte[2];
            await ReadExactAsync(net, head, hs.Token).ConfigureAwait(false);
            if (head[0] != 0x05) { _diag?.Invoke($"socks: client speaks SOCKS v{head[0]}, not 5 — closed"); return; }
            var nmethods = head[1];
            if (nmethods == 0 || nmethods > 16) return;
            var methods = new byte[nmethods];
            await ReadExactAsync(net, methods, hs.Token).ConfigureAwait(false);
            var noAuth = false;
            for (var i = 0; i < methods.Length; i++) if (methods[i] == 0x00) noAuth = true;
            if (!noAuth)
            {
                await net.WriteAsync(new byte[] { 0x05, 0xFF }, hs.Token).ConfigureAwait(false); // no acceptable methods
                return;
            }
            await net.WriteAsync(new byte[] { 0x05, 0x00 }, hs.Token).ConfigureAwait(false);

            // Request: VER CMD RSV ATYP ADDR PORT
            var req = new byte[4];
            await ReadExactAsync(net, req, hs.Token).ConfigureAwait(false);
            if (req[0] != 0x05) return;
            var cmd = req[1];
            var atyp = req[3];

            IPAddress? addr = null;
            string? domain = null;
            if (atyp == 0x01) // IPv4 literal
            {
                var b = new byte[4];
                await ReadExactAsync(net, b, hs.Token).ConfigureAwait(false);
                addr = new IPAddress(b);
            }
            else if (atyp == 0x03) // domain name
            {
                var lb = new byte[1];
                await ReadExactAsync(net, lb, hs.Token).ConfigureAwait(false);
                if (lb[0] == 0) return;
                var name = new byte[lb[0]];
                await ReadExactAsync(net, name, hs.Token).ConfigureAwait(false);
                domain = Encoding.UTF8.GetString(name);
                if (domain.Length == 0) return;
            }
            else
            {
                var v6 = new byte[16];
                await ReadExactAsync(net, v6, hs.Token).ConfigureAwait(false); // keep the stream in sync before the reply
                await net.WriteAsync(FailureReply(RepAddressNotSupported), hs.Token).ConfigureAwait(false); // the mesh is IPv4-only
                return;
            }
            var port = new byte[2];
            await ReadExactAsync(net, port, hs.Token).ConfigureAwait(false);
            var targetPort = (port[0] << 8) | port[1];
            if (cmd == 0x01 && targetPort == 0) { await net.WriteAsync(FailureReply(RepGeneralFailure), ct).ConfigureAwait(false); return; } // CONNECT needs a real port; ASSOCIATE carries 0.0.0.0:0

            switch (cmd)
            {
                case 0x01: await TcpConnectAsync(client, net, addr, domain, targetPort, ct).ConfigureAwait(false); break;
                case 0x04: await UdpAssociateAsync(net, ct).ConfigureAwait(false); break;
                default: await net.WriteAsync(FailureReply(RepCommandNotSupported), ct).ConfigureAwait(false); break;
            }
        }
        catch (OperationCanceledException) { /* shutting down or the client timed away */ }
        catch (Exception ex) when (ex is IOException or SocketException) { /* the client went away mid-handshake */ }
        catch (Exception ex) { _diag?.Invoke($"socks: connection handler failed: {ex.Message}"); }
    }

    /// <summary>CONNECT: resolve (through the mesh when possible), open a marked socket to the target, answer,
    /// then pipe both directions until either side hangs up.</summary>
    private async Task TcpConnectAsync(Socket clientSock, NetworkStream net, IPAddress? addr, string? domain, int port, CancellationToken ct)
    {
        IPAddress target;
        try
        {
            target = addr ?? await ResolveTargetAsync(domain!, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _diag?.Invoke($"socks: cannot resolve '{domain}': {ex.Message}");
            await net.WriteAsync(FailureReply(RepHostUnreachable), ct).ConfigureAwait(false);
            return;
        }

        using var targetSock = MarkedSocket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            using var conn = CancellationTokenSource.CreateLinkedTokenSource(ct);
            conn.CancelAfter(ConnectTimeout);
            await targetSock.ConnectAsync(new IPEndPoint(target, port), conn.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _diag?.Invoke($"socks: connect {target}:{port} failed: {ex.Message}");
            await net.WriteAsync(FailureReply(ConnectErrorCode(ex)), ct).ConfigureAwait(false);
            return;
        }

        await net.WriteAsync(SuccessReply(), ct).ConfigureAwait(false);
        _diag?.Invoke($"socks: connect {target}:{port} established via the mesh");
        await PipeAsync(clientSock, net, targetSock, ct).ConfigureAwait(false);
    }

    private async Task PipeAsync(Socket clientSock, NetworkStream client, Socket target, CancellationToken ct)
    {
        using var ts = new NetworkStream(target, ownsSocket: true);
        var up = Task.Run(() => PumpOneWayAsync(client, ts, ct), ct);
        var down = Task.Run(() => PumpOneWayAsync(ts, client, ct), ct);
        await Task.WhenAny(up, down).ConfigureAwait(false);
        try { clientSock.Shutdown(SocketShutdown.Send); } catch { /* already gone */ }
        try { target.Shutdown(SocketShutdown.Send); } catch { /* already gone */ }
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
        drain.CancelAfter(DrainTimeout);
        try { await Task.WhenAll(up, down).ConfigureAwait(false); }
        catch { /* drained or cancelled — closing anyway */ }
    }

    private static async Task PumpOneWayAsync(NetworkStream from, NetworkStream to, CancellationToken ct)
    {
        var buf = new byte[32 * 1024];
        while (true)
        {
            var n = await from.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
            if (n == 0) return;
            await to.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
        }
    }

    // ---- UDP ASSOCIATE --------------------------------------------------------------------

    /// <summary>UDP ASSOCIATE: bind a relay port, tell the client to send its SOCKS-framed datagrams there; each
    /// (target ip, port) gets its own marked outbound client. Lives until the proxy is stopped. UdpClient (not a
    /// raw Socket) because on an unconnected datagram socket only the RECEIVE RESULT carries the sender endpoint
    /// (<c>Socket.RemoteEndPoint</c> is null), and every reply is addressed to that learned endpoint.</summary>
    private async Task UdpAssociateAsync(NetworkStream control, CancellationToken ct)
    {
        using var relay = MarkedUdpClient();
        var relayPort = (relay.Client.LocalEndPoint as IPEndPoint)!.Port;

        var reply = new byte[10];
        reply[0] = 0x05; reply[1] = RepSuccess; reply[2] = 0; reply[3] = 0x01; // VER REP RSV ATYP=IPv4
        _bind.GetAddressBytes().CopyTo(reply.AsSpan(4, 4));
        reply[8] = (byte)(relayPort >> 8); reply[9] = (byte)relayPort;
        await control.WriteAsync(reply, ct).ConfigureAwait(false);
        _diag?.Invoke($"socks: UDP associate — relay port {relayPort}");

        var assoc = new Association(relay, s => _diag?.Invoke(s), (domain, c) => ResolveTargetAsync(domain, c));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await relay.ReceiveAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (Exception) { break; } // relay disposed
                var from = r.RemoteEndPoint as IPEndPoint;
                if (from is null) continue;
                assoc.ClientEp ??= from; // the client's single UDP endpoint, learned from the first datagram
                try { await assoc.RelayDatagramAsync(r.Buffer, from, ct).ConfigureAwait(false); }
                catch (Exception ex) { _diag?.Invoke($"socks: udp relay: {ex.Message}"); }
            }
        }
        finally { await assoc.DisposeAsync().ConfigureAwait(false); }
    }

    /// <summary>One UDP association: the relay socket, the learned client endpoint, and the per-target outbound
    /// sockets (keyed "ip:port"). Dispose retires everything when the control connection drops.</summary>
    private sealed class Association : IAsyncDisposable
    {
        private readonly UdpClient _relay;
        private readonly Action<string> _diag;
        private readonly Func<string, CancellationToken, Task<IPAddress>> _resolve;
        private readonly Dictionary<string, UdpClient> _outbound = new(); // "ip:port" -> marked client (guarded by this)
        private volatile IPEndPoint? _clientEp;

        public Association(UdpClient relay, Action<string> diag, Func<string, CancellationToken, Task<IPAddress>> resolve)
        {
            _relay = relay; _diag = diag; _resolve = resolve;
        }

        /// <summary>Set once, then read by the outbound loops (plain reference writes are atomic).</summary>
        public IPEndPoint? ClientEp { get => _clientEp; set => _clientEp = value; }

        public async Task RelayDatagramAsync(byte[] data, IPEndPoint from, CancellationToken ct)
        {
            var buf = data;
            if (buf.Length < 4 || buf[0] != 0x00) return; // not SOCKS framing — drop
            if (buf[1] != 0x00) { _diag("socks: udp fragment received — fragmentation is not supported, dropped"); return; }
            var atyp = buf[2];

            // Header is VER RSV ATYP — three bytes, so the address starts at 3 (not 4).
            int at = 3;
            IPAddress target;
            if (atyp == 0x01)
            {
                if (buf.Length < 9) return;
                target = new IPAddress(buf.AsSpan(at, 4));
                at += 4;
            }
            else if (atyp == 0x03)
            {
                if (buf.Length < 4) return;
                var len = buf[at++];
                if (len == 0 || buf.Length < at + len + 2) return;
                var domain = Encoding.UTF8.GetString(buf, at, len);
                at += len;
                try { target = await _resolve(domain, ct).ConfigureAwait(false); }
                catch
                {
                    _diag($"socks: udp: cannot resolve '{domain}'");
                    return;
                }
            }
            else
            {
                _diag("socks: udp: unsupported address type — dropped");
                return;
            }
            if (buf.Length < at + 2) return;
            var port = (buf[at] << 8) | buf[at + 1];
            at += 2;
            if (port == 0) return;

            var key = $"{target}:{port}";
            UdpClient? sock;
            lock (_outbound)
            {
                if (!_outbound.TryGetValue(key, out sock))
                {
                    sock = Socks5Proxy.MarkedUdpClient();
                    _outbound[key] = sock;
                    _ = Task.Run(() => OutboundLoopAsync(key, target, port, ct).ConfigureAwait(false));
                }
            }
            try
            {
                sock!.Send(buf.AsSpan(at).ToArray(), new IPEndPoint(target, port));
            }
            catch (Exception ex) { _diag($"socks: udp send to {target}:{port}: {ex.Message}"); }
        }

        /// <summary>Pumps one outbound target client back through the relay (SOCKS-framed). A fatal error
        /// reports a SOCKS UDP error datagram and retires the client so the next datagram reopens it.</summary>
        private async Task OutboundLoopAsync(string key, IPAddress target, int port, CancellationToken ct)
        {
            UdpClient? sock;
            lock (_outbound) { if (!_outbound.TryGetValue(key, out sock)) return; }
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    UdpReceiveResult r;
                    try { r = await sock!.ReceiveAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                    var client = _clientEp;
                    if (client is null) continue; // no client datagram yet — nothing to deliver to
                    var reply = new byte[10 + r.Buffer.Length];
                    reply[3] = 0x01; // ATYP=IPv4
                    client.Address.GetAddressBytes().CopyTo(reply.AsSpan(4, 4));
                    reply[8] = (byte)(client.Port >> 8);
                    reply[9] = (byte)client.Port;
                    Buffer.BlockCopy(r.Buffer, 0, reply, 10, r.Buffer.Length);
                    try { await _relay.SendAsync(reply, client).ConfigureAwait(false); }
                    catch { /* the client or relay is gone — the association teardown follows */ }
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                UdpClient? dead = null;
                lock (_outbound)
                {
                    if (_outbound.TryGetValue(key, out var s)) { dead = s; _outbound.Remove(key); } // retire: the next datagram reopens a fresh client
                }
                try { dead?.Dispose(); } catch { /* already gone */ }
                if (ex is SocketException se && se.SocketErrorCode is not (SocketError.OperationAborted or SocketError.Interrupted or SocketError.TimedOut))
                {
                    _diag($"socks: udp {target}:{port}: {se.Message} — target client retired");
                    var client = _clientEp;
                    if (client is not null)
                    {
                        // VER=0 RSV=1 CODE ATYP BND.ADDR(target) BND.PORT — no payload on error datagrams
                        var err = new byte[10];
                        err[1] = 0x01;
                        err[2] = se.SocketErrorCode == SocketError.ConnectionRefused ? RepConnectionRefused : RepHostUnreachable;
                        err[3] = 0x01;
                        target.GetAddressBytes().CopyTo(err.AsSpan(4, 4));
                        err[8] = (byte)(port >> 8);
                        err[9] = (byte)port;
                        try { await _relay.SendAsync(err, client).ConfigureAwait(false); }
                        catch { /* best effort */ }
                    }
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_outbound)
            {
                foreach (var s in _outbound.Values) { try { s.Dispose(); } catch { } }
                _outbound.Clear();
            }
            return ValueTask.CompletedTask;
        }
    }

    // ---- name resolution (through the mesh first, local as fallback) ------------------------

    private async Task<IPAddress> ResolveTargetAsync(string domain, CancellationToken ct)
    {
        var key = domain.ToLowerInvariant();
        lock (_dnsCacheGate)
        {
            if (_dnsCache.TryGetValue(key, out var hit))
            {
                if (hit.ExpiresUtc > DateTime.UtcNow)
                {
                    Interlocked.Increment(ref _dnsCacheHits);
                    if (hit.Ip is not null) return hit.Ip;
                    throw new SocketException((int)SocketError.HostNotFound,
                        $"cached negative result for '{domain}'");
                }
                _dnsCache.Remove(key);
            }
        }

        Interlocked.Increment(ref _dnsCacheMisses);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var (ip, ttl) = await ResolveOverTunnelAsync(domain, ct).ConfigureAwait(false);
        if (ip is null && !_stealth)
        {
            Interlocked.Increment(ref _dnsLocalQueries);
            (ip, ttl) = await ResolveLocallyWithTtlAsync(domain, ct).ConfigureAwait(false);
        }

        sw.Stop();
        Interlocked.Add(ref _dnsTotalLatencyMs, sw.ElapsedMilliseconds);

        if (ip is null)
        {
            Interlocked.Increment(ref _dnsFailures);
            lock (_dnsCacheGate)
                _dnsCache[key] = (null, DateTime.UtcNow + DnsNegativeTtl);
            throw new SocketException((int)SocketError.HostNotFound,
                _stealth
                    ? $"cannot resolve '{domain}' (tunnel resolvers failed, local fallback disabled in stealth mode)"
                    : $"cannot resolve '{domain}' (tunnel resolvers and the local resolver both failed)");
        }

        var clamped = TimeSpan.FromSeconds(Math.Clamp(ttl, DnsMinTtl.TotalSeconds, DnsMaxTtl.TotalSeconds));
        lock (_dnsCacheGate)
            _dnsCache[key] = (ip, DateTime.UtcNow + clamped);
        return ip;
    }

    public sealed record DnsStats(long CacheHits, long CacheMisses, long TunnelQueries, long LocalQueries, long Failures, double AvgLatencyMs);

    public DnsStats GetDnsStats()
    {
        var hits = Interlocked.Read(ref _dnsCacheHits);
        var misses = Interlocked.Read(ref _dnsCacheMisses);
        var total = hits + misses;
        var avgLatency = total > 0 ? (double)Interlocked.Read(ref _dnsTotalLatencyMs) / total : 0;
        return new DnsStats(hits, misses,
            Interlocked.Read(ref _dnsTunnelQueries),
            Interlocked.Read(ref _dnsLocalQueries),
            Interlocked.Read(ref _dnsFailures),
            avgLatency);
    }

    /// <summary>Queries ALL profile resolvers THROUGH the mesh in parallel (marked UDP sockets — the mesh routes
    /// them to the exit node). First valid A answer wins; CNAME chains are followed within the same response.
    /// Null when no resolver answered in time.</summary>
    private async Task<(IPAddress? Ip, int Ttl)> ResolveOverTunnelAsync(string domain, CancellationToken ct)
    {
        if (_tunnelDns.Count == 0) return (null, 0);

        Interlocked.Increment(ref _dnsTunnelQueries);
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        race.CancelAfter(DnsTimeout);

        var tasks = new List<Task<(IPAddress? Ip, int Ttl)>>(_tunnelDns.Count);
        foreach (var server in _tunnelDns)
            tasks.Add(Task.Run(() => QueryOneResolverAsync(server, domain, race.Token), race.Token));

        var first = await Task.WhenAny(tasks).ConfigureAwait(false);
        var result = await first.ConfigureAwait(false);
        if (result.Ip is not null)
        {
            race.Cancel();
            return result;
        }

        foreach (var t in tasks)
        {
            try { var r = await t.ConfigureAwait(false); if (r.Ip is not null) return r; }
            catch { /* already handled inside */ }
        }
        return (null, 0);
    }

    private async Task<(IPAddress? Ip, int Ttl)> QueryOneResolverAsync(IPEndPoint server, string domain, CancellationToken ct)
    {
        const int maxCnameHops = 8;
        const int maxRetries = 2;
        var current = domain;
        for (var hop = 0; hop < maxCnameHops; hop++)
        {
            for (var attempt = 0; attempt <= maxRetries; attempt++)
            {
                if (attempt > 0)
                {
                    var backoff = TimeSpan.FromMilliseconds(100 * (1 << (attempt - 1)));
                    try { await Task.Delay(backoff, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return (null, 0); }
                }

                using var socket = MarkedUdpClient();
                var id = (ushort)RandomNumberGenerator.GetInt32(0, ushort.MaxValue);
                var query = DnsWire.BuildQuery(id, current, DnsWire.TypeA);
                try
                {
                    await socket.SendAsync(query, server).ConfigureAwait(false);
                    UdpReceiveResult r;
                    try { r = await socket.ReceiveAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return (null, 0); }
                    if (!DnsWire.TryParseResponse(r.Buffer, out var rid, out var rcode, out _, out var answers))
                        continue;
                    if (rid != id) continue;
                    if (rcode == DnsWire.RcodeServFail) continue;
                    if (rcode != DnsWire.RcodeNoError || answers.Count == 0)
                        return (null, 0);

                    IPAddress? foundIp = null;
                    var foundTtl = 0;
                    foreach (var ans in answers)
                    {
                        if (ans.A is { } a)
                        {
                            foundIp = a;
                            foundTtl = ans.Ttl;
                            break;
                        }
                    }
                    if (foundIp is not null)
                    {
                        _diag?.Invoke($"socks: dns '{current}' -> {foundIp} (ttl={foundTtl}s, via {server}, through the mesh)");
                        return (foundIp, foundTtl);
                    }

                    var cname = answers.FirstOrDefault(a => a.CnameTarget is not null).CnameTarget;
                    if (cname is null) return (null, 0);
                    _diag?.Invoke($"socks: dns '{current}' CNAME -> {cname} (via {server})");
                    current = cname;
                    break; // next CNAME hop
                }
                catch (OperationCanceledException) { return (null, 0); }
                catch (SocketException) when (attempt < maxRetries) { continue; }
                catch { return (null, 0); }
            }
        }
        return (null, 0);
    }

    private static async Task<(IPAddress? Ip, int Ttl)> ResolveLocallyWithTtlAsync(string domain, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(DnsTimeout * 2);
            var ip = (await Dns.GetHostAddressesAsync(domain, AddressFamily.InterNetwork, cts.Token).ConfigureAwait(false)).FirstOrDefault();
            return (ip, (int)DnsMinTtl.TotalSeconds);
        }
        catch { return (null, 0); }
    }

    // ---- plumbing ---------------------------------------------------------------------------

    private static Socket MarkedSocket(SocketType type, ProtocolType proto)
    {
        var s = new Socket(AddressFamily.InterNetwork, type, proto);
        SocketMarking.TryMark(s, Rt.ProxyMark);
        return s;
    }

    /// <summary>A bound (0.0.0.0:0) marked UDP client. UdpClient, not a raw Socket, so receives carry the sender
    /// endpoint (on an unconnected raw socket only the receive result does, and <c>Socket.RemoteEndPoint</c> is null).</summary>
    private static UdpClient MarkedUdpClient()
    {
        var udp = new UdpClient(0);
        SocketMarking.TryMark(udp.Client, Rt.ProxyMark);
        return udp;
    }

    private static byte ConnectErrorCode(Exception ex)
    {
        if (ex is SocketException se)
            return se.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => RepConnectionRefused,
                SocketError.NetworkUnreachable => RepNetworkUnreachable,
                SocketError.HostUnreachable or SocketError.TimedOut => RepHostUnreachable,
                _ => RepGeneralFailure,
            };
        if (ex is OperationCanceledException) return RepHostUnreachable; // the connect deadline
        return RepGeneralFailure;
    }

    private static byte[] FailureReply(byte code) => new byte[] { 0x05, code, 0x00, 0x01, 0, 0, 0, 0, 0, 0 };
    private static byte[] SuccessReply() => new byte[] { 0x05, RepSuccess, 0x00, 0x01, 0, 0, 0, 0, 0, 0 };

    private static async Task ReadExactAsync(NetworkStream s, byte[] buf, CancellationToken ct)
    {
        var read = 0;
        while (read < buf.Length)
        {
            var n = await s.ReadAsync(buf.AsMemory(read, buf.Length - read), ct).ConfigureAwait(false);
            if (n == 0) throw new IOException("client closed the connection");
            read += n;
        }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* already stopped */ }
        try { _listener.Dispose(); } catch { /* best effort */ }
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}
