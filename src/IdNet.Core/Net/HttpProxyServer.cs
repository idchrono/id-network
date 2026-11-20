using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using IdNet.Core.Logging;

namespace IdNet.Core.Net;

/// <summary>In-process plaintext HTTP forward proxy (CONNECT tunnels + absolute-form request forwarding, nothing else)
/// bound to one endpoint — in production the node's overlay IP, so only mesh peers reach it. The companion of
/// <see cref="Socks5Server"/>: same per-connection pipeline (overlay-source check → lockout check → device gate
/// (<c>authorizeSource</c>) → global / per-device limits), same credential verifier and
/// <see cref="Socks5DestinationFilter"/>, same options record — but its OWN counters and lockout table, so the caps are
/// per listener by design. Per connection: read request line + headers under one handshake deadline with an 8 KiB cap;
/// require <c>Proxy-Authorization: Basic</c> (missing ⇒ a free 407 challenge — browsers negotiate that way and it is not
/// counted against the lockout; present-but-wrong or undecodable ⇒ recorded failure, delay, 407). CONNECT dials the
/// authority after filtering every resolved address (only the first validated one is dialed) and relays raw bytes both
/// ways with half-close; an absolute-form <c>METHOD http://host/path</c> forwards its own request line plus the headers
/// verbatim minus Proxy-Authorization and hop-by-hop headers, then relays the same way — end-to-end HTTP rides the pipe.
/// Anything else is a 400. Status codes: 407 auth (with <c>Proxy-Authenticate</c>), 403 filter-denied destination or DNS
/// failure with no allowed address, 502 connect failures / unresolvable name, 504 dial timeout, 431 oversized head. Logs
/// are prefixed <c>http-proxy:</c>: listener started/stopped, one line per successful tunnel/forward, one warn per
/// lockout — never credentials.</summary>
public sealed class HttpProxyServer : IAsyncDisposable
{
    /// <summary>Total cap of the request line + headers (the head terminator included); beyond it a 431 is sent.</summary>
    public const int MaxHeadBytes = 8 * 1024;

    private static readonly byte[] HeadTerminator = "\r\n\r\n"u8.ToArray();
    private static readonly Encoding Latin1 = Encoding.Latin1; // every byte round-trips, so forwarded headers stay intact

    /// <summary>Header names never forwarded upstream (Proxy-Authorization carries the credentials; the rest are RFC 9110
    /// hop-by-hop and meaningless — or dangerous — across this proxy). #279 audit: this list only ever touches the client
    /// REQUEST head — response bytes, chunked codings included, ride the relay pipe frame-for-frame untouched
    /// (<c>Chunked_Response_Rides_Back_Frame_For_Frame_Untouched</c>). A chunked request BODY still reaches upstream
    /// byte-exact with its coding header stripped: exactly one head is parsed per connection and everything after it is
    /// raw relay, so nothing can be smuggled through this proxy — the residue is an exotic client whose request upstream
    /// mis-frames, never an injection point (<c>Chunked_Request_Body_Reaches_Upstream_Byte_Exact_With_Its_Coding_Header_Stripped</c>).</summary>
    private static readonly HashSet<string> StrippedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "proxy-authorization", "connection", "keep-alive", "proxy-connection", "transfer-encoding", "te", "trailer", "upgrade",
    };

    /// <summary>Parsing/protocol failure carrying the HTTP status to answer with; 407 additionally sends the challenge.</summary>
    private sealed class HttpProxyError(int statusCode, bool authenticate = false) : Exception
    {
        public int StatusCode { get; } = statusCode;
        public bool Authenticate { get; } = authenticate;
    }

    private readonly Socks5Options _options; // limits/timeouts shared by shape with the SOCKS listener (own instance per server)
    private readonly Func<IPAddress, Socks5Peer?> _authorizeSource;
    private readonly Func<string, string, ValueTask<bool>> _verifyCredentials;
    private readonly Socks5DestinationFilter _filter;
    private readonly Action<LogLevel, string>? _log;
    private readonly bool _allowLoopbackTests;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _life = new();
    private readonly Task _acceptLoop;
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _perDevice = [];
    private readonly Dictionary<IPAddress, SourceAuthState> _authState = [];
    private readonly ConcurrentDictionary<Socket, byte> _sockets = [];
    private readonly ConcurrentDictionary<Task, byte> _handlers = [];
    private int _active;
    private int _preAuth; // sockets admitted at accept whose auth phase has not resolved — counted against MaxConnections with _active (spec #278)
    private int _disposed;

    /// <summary>Binds <paramref name="bind"/> and starts accepting (throws when the bind fails). The parameters mirror
    /// <see cref="Socks5Server"/>'s constructor: <paramref name="authorizeSource"/> maps a source IP to its device
    /// (null = reject, closed before any parsing), <paramref name="verifyCredentials"/> checks Basic credentials. The test
    /// flag skips the overlay-space source check so tests can run on 127.0.0.1.</summary>
    public HttpProxyServer(
        IPEndPoint bind,
        Socks5Options options,
        Func<IPAddress, Socks5Peer?> authorizeSource,
        Func<string, string, ValueTask<bool>> verifyCredentials,
        Socks5DestinationFilter filter,
        Action<LogLevel, string>? log = null,
        bool allowLoopbackTests = false)
    {
        _options = options;
        _authorizeSource = authorizeSource;
        _verifyCredentials = verifyCredentials;
        _filter = filter;
        _log = log;
        _allowLoopbackTests = allowLoopbackTests;
        _listener = new TcpListener(bind);
        _listener.Start();
        LocalEndPoint = (IPEndPoint)_listener.LocalEndpoint;
        Log(LogLevel.Info, $"http-proxy: listening on {LocalEndPoint}");
        _acceptLoop = AcceptLoop();
    }

    /// <summary>The bound endpoint (the real port when bound to port 0).</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>Connections currently counted against the limits (handshaking or relaying).</summary>
    public int ActiveConnections => Volatile.Read(ref _active);

    /// <summary>Stops the listener and closes every active connection.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _life.Cancel();
        _listener.Stop();
        foreach (var socket in _sockets.Keys)
        {
            socket.Dispose();
        }

        try
        {
            await Task.WhenAll([_acceptLoop, .. _handlers.Keys]).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException) { /* handlers exit on their next cancelled await */ }
        catch (Exception) { /* teardown — nothing to propagate */ }

        Log(LogLevel.Info, $"http-proxy: stopped listening on {LocalEndPoint}");
        _life.Dispose();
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

                Log(LogLevel.Warn, $"http-proxy: accept failed — {ex.Message}");
                continue;
            }

            // Pre-auth budget (spec #278): the socket is admitted here, BEFORE the auth phase — TryAcquire alone
            // counted only post-auth traffic, so unauthenticated sockets (a client that never finishes a request
            // head) were unbounded while MaxConnections was promised. Admission check + increment share one lock,
            // and the conversion into _active happens under the same lock, so _active + _preAuth never exceeds
            // the cap: the promise is now literally "connections accepted at once".
            var admitted = false;
            lock (_gate)
            {
                if (_active + _preAuth < _options.MaxConnections)
                {
                    _preAuth++;
                    admitted = true;
                }
            }

            if (!admitted)
            {
                socket.Dispose(); // refused without a byte read — the accept queue must not fill with doomed handlers
                Log(LogLevel.Warn, $"http-proxy: refused a new connection — the {_options.MaxConnections}-connection limit is reached (auth-in-flight counted)");
                continue;
            }

            var handler = Task.Run(() => HandleAsync(socket)); // off the accept loop: the gates call into the host
            _handlers.TryAdd(handler, 0);
            _ = handler.ContinueWith(t => _handlers.TryRemove(t, out _), TaskScheduler.Default);
        }
    }

    private async Task HandleAsync(Socket client)
    {
        _sockets.TryAdd(client, 0);
        var holdsPreAuth = true; // the admission slot taken at accept (spec #278): TryAcquire converts it into _active under one lock, every other exit releases it in the finally below
        try
        {
            var source = ((IPEndPoint)client.RemoteEndPoint!).Address;
            if (source.IsIPv4MappedToIPv6)
            {
                source = source.MapToIPv4();
            }

            if (!_allowLoopbackTests && !PortForwarder.IsOverlaySource(source))
            {
                return; // non-mesh source — dropped before any HTTP exchange
            }

            if (IsLockedOut(source))
            {
                return;
            }

            var peer = _authorizeSource(source);
            if (peer is null)
            {
                return; // unknown / revoked / not allowed device — closed before parsing anything
            }

            if (!TryAcquire(peer.DeviceId))
            {
                return; // over the global or per-device cap: accepted then closed, existing relays untouched
            }

            holdsPreAuth = false; // the slot moved from _preAuth to _active inside TryAcquire's lock

            try
            {
                await ServeAsync(client, source, peer);
            }
            finally
            {
                Release(peer.DeviceId);
            }
        }
        catch (Exception) { /* connection ended — cleanup below */ }
        finally
        {
            if (holdsPreAuth)
            {
                lock (_gate)
                {
                    _preAuth--; // auth phase resolved without acquiring (dropped source, lockout, over per-device/global cap, error): the admission slot returns
                }
            }

            _sockets.TryRemove(client, out _);
            client.Dispose();
        }
    }

    private async Task ServeAsync(Socket client, IPAddress source, Socks5Peer peer)
    {
        Socket? upstream = null;
        var handedOff = false; // true once the tunnel/request is established and RelayAsync owns the upstream socket
        string target = "";
        try
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(_life.Token))
            {
                deadline.CancelAfter(_options.HandshakeTimeout);
                var ct = deadline.Token;

                var (headText, leftover) = await ReadHeadAsync(client, ct); // request line + headers as text; bytes past the terminator kept too
                var lines = headText.Split("\r\n");
                var parts = lines[0].Split(' ');
                if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
                {
                    throw new HttpProxyError(400); // not "METHOD target HTTP/1.x" — garbage lands here, origin-form via the scheme check
                }

                var isConnect = parts[0].Equals("CONNECT", StringComparison.Ordinal);
                var (host, port) = ParseTarget(isConnect, parts[1]);
                await AuthenticateAsync(client, source, peer, lines, ct); // throws 407 before anything else happens on failure

                IReadOnlyList<IPAddress> candidates;
                if (IPAddress.TryParse(host, out var literal))
                {
                    candidates = [literal];
                }
                else
                {
                    try
                    {
                        candidates = await System.Net.Dns.GetHostAddressesAsync(host, ct);
                    }
                    catch (SocketException)
                    {
                        throw new HttpProxyError(502); // unresolvable name — the proxy cannot reach that host
                    }
                }

                var allowed = candidates.FirstOrDefault(_filter.IsAllowed);
                if (allowed is null)
                {
                    throw new HttpProxyError(403); // every resolved address denied by the egress policy
                }

                upstream = await ConnectAsync(allowed.IsIPv4MappedToIPv6 ? allowed.MapToIPv4() : allowed, port);
                target = $"{host}:{port}";
                if (isConnect)
                {
                    await SendStatusAsync(client, 200, "Connection Established", ct: ct); // the tunnel opens only after this reply
                }

                var toSend = isConnect ? leftover : [.. BuildForwardedHead(headText), .. leftover]; // the request itself / bytes pipelined after CONNECT
                if (toSend.Length > 0)
                {
                    await upstream.SendAsync(toSend, SocketFlags.None, ct);
                }

                handedOff = true;
            }
        }
        catch (HttpProxyError e)
        {
            if (!_life.IsCancellationRequested)
            {
                try { await SendStatusAsync(client, e.StatusCode, Reason(e.StatusCode), authenticate: e.Authenticate); }
                catch (Exception) { /* the client is gone — nothing to answer */ }
            }

            return; // error paths never relay; EndOfStream/cancellation propagate silently through HandleAsync like Socks5Server's handshake errors
        }
        finally
        {
            if (!handedOff && upstream is not null)
            {
                _sockets.TryRemove(upstream, out _);
                upstream.Dispose();
            }
        }

        Log(LogLevel.Info, $"http-proxy: connect {peer.Name} ({source}) → {target}");
        try
        {
            await RelayAsync(client, upstream!);
        }
        finally
        {
            _sockets.TryRemove(upstream!, out _);
            upstream!.Dispose();
        }
    }

    /// <summary>Reads bytes until CRLFCRLF or the 8 KiB cap (431 beyond it). Returns the head text plus whatever was
    /// already read past the terminator — a body pipelined into the same packet must still reach upstream.</summary>
    private static async Task<(string Head, byte[] Leftover)> ReadHeadAsync(Socket client, CancellationToken ct)
    {
        var buffer = new byte[MaxHeadBytes];
        var total = 0;
        while (true)
        {
            var n = await client.ReceiveAsync(buffer.AsMemory(total), SocketFlags.None, ct);
            if (n == 0)
            {
                throw new EndOfStreamException(); // silent client — no response is possible or wanted
            }

            total += n;
            var end = IndexOfTerminator(buffer, total);
            if (end >= 0)
            {
                return (Latin1.GetString(buffer, 0, end), buffer[(end + HeadTerminator.Length)..total]);
            }

            if (total == buffer.Length)
            {
                throw new HttpProxyError(431); // request line + headers exceed the cap
            }
        }
    }

    private static int IndexOfTerminator(byte[] buffer, int total)
    {
        for (var i = 0; i <= total - HeadTerminator.Length; i++)
        {
            if (buffer.AsSpan(i, HeadTerminator.Length).SequenceEqual(HeadTerminator))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The forwarded head for absolute-form requests: the original request line plus every header except the
    /// stripped ones, re-encoded byte-exact (Latin-1) with a fresh terminator.</summary>
    private static byte[] BuildForwardedHead(string headText)
    {
        var lines = headText.Split("\r\n"); // [0] is the request line; every later element up to the end is one header
        return Latin1.GetBytes(string.Join("\r\n", [lines[0], .. KeptHeaders(lines)]) + "\r\n\r\n");

        static IEnumerable<string> KeptHeaders(string[] lines)
        {
            for (var i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon <= 0)
                {
                    throw new HttpProxyError(400); // a header without "name:" is malformed — strict on purpose against smuggling
                }

                if (!StrippedHeaders.Contains(lines[i][..colon]))
                {
                    yield return lines[i];
                }
            }
        }
    }

    /// <summary>CONNECT authority or absolute-form http:// URI → host + port. IPv6 literals arrive bracketed in both
    /// forms and are un-bracketed here so they parse as addresses.</summary>
    private static (string Host, int Port) ParseTarget(bool isConnect, string target)
    {
        var authority = target;
        if (!isConnect)
        {
            const string scheme = "http://"; // this plaintext proxy forwards only http:// absolute URIs (https goes via CONNECT)
            if (!target.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                throw new HttpProxyError(400); // origin-form ("/path") and foreign schemes are not forwardable here
            }

            var pathStart = target.IndexOf('/', scheme.Length);
            authority = pathStart < 0 ? target[scheme.Length..] : target[scheme.Length..pathStart];
        }

        return ParseAuthority(authority, isConnect ? 443 : 80);
    }

    private static (string Host, int Port) ParseAuthority(string authority, int defaultPort)
    {
        if (authority.Length == 0)
        {
            throw new HttpProxyError(400);
        }

        string host;
        var portText = "";
        if (authority[0] == '[') // [::1]:8080 — an IPv6 literal, brackets mandatory per RFC 3986
        {
            var close = authority.IndexOf(']');
            if (close < 0 || (close + 1 != authority.Length && authority[close + 1] != ':'))
            {
                throw new HttpProxyError(400);
            }

            host = authority[1..close];
            portText = close + 2 <= authority.Length ? authority[(close + 1)..].TrimStart(':') : "";
        }
        else
        {
            var first = authority.IndexOf(':');
            if (first < 0)
            {
                return (authority, defaultPort); // host with no port at all
            }

            if (authority.IndexOf(':', first + 1) >= 0)
            {
                throw new HttpProxyError(400); // a bare unbracketed IPv6 — ambiguous, reject rather than guess
            }

            host = authority[..first];
            portText = authority[(first + 1)..];
        }

        if (portText.Length == 0)
        {
            return (host, defaultPort);
        }

        if (!int.TryParse(portText, out var port) || port is < 1 or > 65535)
        {
            throw new HttpProxyError(400);
        }

        return (host, port);
    }

    /// <summary>The Basic-credential gate. A missing Proxy-Authorization header gets a free challenge — that is how HTTP
    /// negotiation and browsers work, so it never counts toward the lockout; present-but-wrong or undecodable credentials
    /// are recorded like SOCKS failed logins (delay + 5-in-window → source locked out).</summary>
    private async Task AuthenticateAsync(Socket client, IPAddress source, Socks5Peer peer, string[] lines, CancellationToken ct)
    {
        var header = "";
        for (var i = 1; i < lines.Length && header.Length == 0; i++) // raw scan — Proxy-Authorization is stripped before forwarding but must be read here
        {
            if (lines[i].StartsWith("proxy-authorization:", StringComparison.OrdinalIgnoreCase))
            {
                header = lines[i];
            }
        }

        if (header.Length == 0)
        {
            throw new HttpProxyError(407, authenticate: true); // free challenge — not a credential attempt
        }

        var value = header[(header.IndexOf(':') + 1)..].Trim();
        string username = "", password = "";
        try
        {
            const string basic = "basic ";
            if (!value.StartsWith(basic, StringComparison.OrdinalIgnoreCase))
            {
                throw new FormatException("only Basic is supported"); // other schemes count as failed credentials
            }

            var decoded = Latin1.GetString(Convert.FromBase64String(value[basic.Length..]));
            var colon = decoded.IndexOf(':'); // RFC 7617: the user id owns everything before the FIRST colon
            (username, password) = colon < 0 ? (decoded, "") : (decoded[..colon], decoded[(colon + 1)..]);
        }
        catch (FormatException)
        {
            username = ""; // undecodable → verify fails below and this counts as a failed login
        }

        var ok = await _verifyCredentials(username, password).AsTask().WaitAsync(ct);
        if (!ok)
        {
            RecordFailure(source, peer); // counted before the delay so parallel guesses still hit the lockout
            await Task.Delay(_options.FailedAuthDelay, ct);
            throw new HttpProxyError(407, authenticate: true);
        }
    }

    private async Task<Socket> ConnectAsync(IPAddress address, int port)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        _sockets.TryAdd(socket, 0);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        timeout.CancelAfter(_options.ConnectTimeout);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token);
            return socket; // stays registered in _sockets until the relay finishes or disposal runs
        }
        catch (Exception ex)
        {
            _sockets.TryRemove(socket, out _);
            socket.Dispose();
            _life.Token.ThrowIfCancellationRequested(); // server shutting down — no reply is sent at all
            throw new HttpProxyError(ex is OperationCanceledException ? 504 : 502); // dial timeout vs everything else (refused/unreachable)
        }
    }

    /// <summary>Copies both directions until each has reached EOF; an EOF is forwarded as a half-close (shutdown send) so
    /// request/response protocols that close their write side keep working. A failure on either side ends both.</summary>
    private async Task RelayAsync(Socket client, Socket upstream)
    {
        using var link = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        await Task.WhenAll(PumpAsync(client, upstream, link), PumpAsync(upstream, client, link));
    }

    private static async Task PumpAsync(Socket from, Socket to, CancellationTokenSource link)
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
        }
        catch (Exception)
        {
            link.Cancel(); // reset / abort on one side ends the whole relay
        }
    }

    private static async Task SendStatusAsync(Socket client, int code, string reason, bool authenticate = false, CancellationToken ct = default)
    {
        var text = $"HTTP/1.1 {code} {reason}\r\n" + (authenticate ? "Proxy-Authenticate: Basic realm=\"IdNet\"\r\n" : "") + "Content-Length: 0\r\nConnection: close\r\n\r\n";
        await client.SendAsync(Encoding.ASCII.GetBytes(text), SocketFlags.None, ct);
    }

    private static string Reason(int code) => code switch
    {
        400 => "Bad Request",
        403 => "Forbidden",
        407 => "Proxy Authentication Required",
        431 => "Request Header Fields Too Large",
        502 => "Bad Gateway",
        _ => "Gateway Timeout", // 504 — the only remaining code this server sends
    };

    private bool TryAcquire(string deviceId)
    {
        lock (_gate)
        {
            _perDevice.TryGetValue(deviceId, out var count);
            if (_active >= _options.MaxConnections || count >= _options.MaxConnectionsPerDevice)
            {
                return false;
            }

            _perDevice[deviceId] = count + 1;
            _active++;
            _preAuth--; // the socket converts from its admission slot to _active in this same lock — the sum never dips or overshoots (spec #278)
            return true;
        }
    }

    private void Release(string deviceId)
    {
        lock (_gate)
        {
            _active--;
            if (_perDevice.TryGetValue(deviceId, out var count) && count > 1)
            {
                _perDevice[deviceId] = count - 1;
            }
            else
            {
                _perDevice.Remove(deviceId);
            }
        }
    }

    private bool IsLockedOut(IPAddress source)
    {
        var now = Stopwatch.GetElapsedTime(0);
        lock (_gate)
        {
            return _authState.TryGetValue(source, out var state) && state.LockedUntil > now;
        }
    }

    private void RecordFailure(IPAddress source, Socks5Peer peer)
    {
        var now = Stopwatch.GetElapsedTime(0);
        lock (_gate)
        {
            PruneLocked(now);
            if (!_authState.TryGetValue(source, out var state))
            {
                state = new SourceAuthState();
                _authState[source] = state;
            }

            if (state.LockedUntil > now)
            {
                return; // already locked — one warn per lockout
            }

            state.Failures.Enqueue(now);
            while (state.Failures.TryPeek(out var first) && now - first > _options.LockoutWindow)
            {
                state.Failures.Dequeue();
            }

            if (state.Failures.Count >= _options.LockoutFailures)
            {
                state.Failures.Clear();
                state.LockedUntil = now + _options.LockoutDuration;
                Log(LogLevel.Warn, $"http-proxy: {peer.Name} ({source}) locked out for {_options.LockoutDuration.TotalMinutes:0.#} min after {_options.LockoutFailures} failed logins");
            }
        }
    }

    /// <summary>Drops sources with neither a live lockout nor a failure inside the window, keeping the table bounded.</summary>
    private void PruneLocked(TimeSpan now)
    {
        List<IPAddress>? stale = null;
        foreach (var (ip, state) in _authState)
        {
            var recent = state.Failures.TryPeek(out _) && now - state.Failures.Last() <= _options.LockoutWindow;
            if (state.LockedUntil <= now && !recent)
            {
                (stale ??= []).Add(ip);
            }
        }

        if (stale is not null)
        {
            foreach (var ip in stale)
            {
                _authState.Remove(ip);
            }
        }
    }

    private void Log(LogLevel level, string message) => _log?.Invoke(level, message);

    private sealed class SourceAuthState
    {
        public readonly Queue<TimeSpan> Failures = new();
        public TimeSpan LockedUntil;
    }
}
