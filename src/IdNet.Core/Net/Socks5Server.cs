using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using IdNet.Core.Logging;

namespace IdNet.Core.Net;

/// <summary>Limits and timeouts of <see cref="Socks5Server"/>. Defaults are the production values; tests shrink them.</summary>
public sealed record Socks5Options
{
    /// <summary>Concurrent connections (handshaking + relaying) across all devices.</summary>
    public int MaxConnections { get; init; } = 256;

    /// <summary>Concurrent connections of one device.</summary>
    public int MaxConnectionsPerDevice { get; init; } = 64;

    /// <summary>Greeting, authentication and request (incl. DOMAINNAME resolution) must all finish within this.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Time to establish the outbound TCP connection to the destination.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>A failed login is answered only after this delay (slows down guessing).</summary>
    public TimeSpan FailedAuthDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>This many failed logins from one source within <see cref="LockoutWindow"/> lock the source out.</summary>
    public int LockoutFailures { get; init; } = 5;

    public TimeSpan LockoutWindow { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a locked-out source has its connections closed immediately.</summary>
    public TimeSpan LockoutDuration { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>The mesh device behind a proxy connection, as resolved from its overlay source IP.</summary>
public sealed record Socks5Peer(string DeviceId, string Name);

/// <summary>In-process SOCKS5 proxy (RFC 1928 CONNECT + RFC 1929 username/password, nothing else) bound to one
/// endpoint — in production the node's overlay IP, so only mesh peers reach it. Per connection: overlay-source check →
/// lockout check → device gate (<c>authorizeSource</c>) → global / per-device limits → greeting → login → request,
/// the last three under one handshake deadline. Destinations (IP literals and every resolved DOMAINNAME address) pass
/// the <see cref="Socks5DestinationFilter"/>; the connection goes to the first allowed address that was validated —
/// never to a second resolution. Then a bidirectional relay with half-close until both directions finish. Modelled on
/// <see cref="PortForwarder"/>; the listener starts in the constructor and <see cref="DisposeAsync"/> closes it plus
/// every active connection. Logs: listener started/stopped, one line per successful connect, one warn per lockout —
/// never credentials.</summary>
public sealed class Socks5Server : IAsyncDisposable
{
    private const byte Version = 0x05;
    private const byte MethodUserPass = 0x02;
    private const byte MethodNoneAcceptable = 0xFF;
    private const byte AuthVersion = 0x01;
    private const byte CmdConnect = 0x01;
    private const byte AtypIPv4 = 0x01;
    private const byte AtypDomain = 0x03;
    private const byte AtypIPv6 = 0x04;

    private const byte RepSucceeded = 0x00;
    private const byte RepGeneralFailure = 0x01;
    private const byte RepNotAllowed = 0x02;
    private const byte RepNetworkUnreachable = 0x03;
    private const byte RepHostUnreachable = 0x04;
    private const byte RepConnectionRefused = 0x05;
    private const byte RepTtlExpired = 0x06;
    private const byte RepCommandNotSupported = 0x07;
    private const byte RepAddressTypeNotSupported = 0x08;

    private readonly Socks5Options _options;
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

    /// <summary>Binds <paramref name="bind"/> and starts accepting (throws when the bind fails).
    /// <paramref name="authorizeSource"/> maps a source IP to its device (null = reject, closed before any auth);
    /// <paramref name="verifyCredentials"/> checks (username, password). The test flag skips the overlay-space source
    /// check so tests can run on 127.0.0.1.</summary>
    public Socks5Server(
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
        Log(LogLevel.Info, $"socks5: listening on {LocalEndPoint}");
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

        Log(LogLevel.Info, $"socks5: stopped listening on {LocalEndPoint}");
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

                Log(LogLevel.Warn, $"socks5: accept failed — {ex.Message}");
                continue;
            }

            // Pre-auth budget (spec #278): the socket is admitted here, BEFORE the auth phase — TryAcquire alone
            // counted only post-auth traffic, so unauthenticated sockets (a client that never sends a greeting)
            // were unbounded while MaxConnections was promised. The admission check and the increment share one
            // lock, and the conversion into _active happens under the same lock, so _active + _preAuth never
            // exceeds the cap: the promise is now literally "connections accepted at once".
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
                Log(LogLevel.Warn, $"socks5: refused a new connection — the {_options.MaxConnections}-connection limit is reached (auth-in-flight counted)");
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
                return; // non-mesh source — dropped
            }

            if (IsLockedOut(source))
            {
                return;
            }

            var peer = _authorizeSource(source);
            if (peer is null)
            {
                return; // unknown / revoked / not allowed device — closed before any auth exchange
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
        Socket? upstream;
        string target;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(_life.Token))
        {
            deadline.CancelAfter(_options.HandshakeTimeout);
            var ct = deadline.Token;

            // greeting: VER NMETHODS METHODS...
            var head = new byte[2];
            await ReadExactAsync(client, head, ct);
            if (head[0] != Version)
            {
                return;
            }

            var methods = new byte[head[1]];
            await ReadExactAsync(client, methods, ct);
            if (Array.IndexOf(methods, MethodUserPass) < 0)
            {
                await client.SendAsync(new byte[] { Version, MethodNoneAcceptable }, SocketFlags.None, ct);
                return;
            }

            await client.SendAsync(new byte[] { Version, MethodUserPass }, SocketFlags.None, ct);

            // RFC 1929: VER ULEN UNAME PLEN PASSWD
            var authHead = new byte[2];
            await ReadExactAsync(client, authHead, ct);
            if (authHead[0] != AuthVersion)
            {
                return;
            }

            var user = new byte[authHead[1]];
            await ReadExactAsync(client, user, ct);
            var plen = new byte[1];
            await ReadExactAsync(client, plen, ct);
            var pass = new byte[plen[0]];
            await ReadExactAsync(client, pass, ct);
            if (IsLockedOut(source))
            {
                return; // locked out while this attempt was in flight
            }

            var ok = await _verifyCredentials(Encoding.UTF8.GetString(user), Encoding.UTF8.GetString(pass)).AsTask().WaitAsync(ct);
            if (!ok)
            {
                RecordFailure(source, peer); // counted before the delay so parallel guesses still hit the lockout
                await Task.Delay(_options.FailedAuthDelay, ct);
                await client.SendAsync(new byte[] { AuthVersion, 0x01 }, SocketFlags.None, ct);
                return;
            }

            await client.SendAsync(new byte[] { AuthVersion, 0x00 }, SocketFlags.None, ct);

            // request: VER CMD RSV ATYP DST.ADDR DST.PORT
            var req = new byte[4];
            await ReadExactAsync(client, req, ct);
            if (req[0] != Version)
            {
                return;
            }

            if (req[1] != CmdConnect)
            {
                await ReplyAsync(client, RepCommandNotSupported, null, ct);
                return;
            }

            IReadOnlyList<IPAddress> candidates;
            string host;
            switch (req[3])
            {
                case AtypIPv4:
                case AtypIPv6:
                    {
                        var raw = new byte[req[3] == AtypIPv4 ? 4 : 16];
                        await ReadExactAsync(client, raw, ct);
                        var ip = new IPAddress(raw);
                        candidates = [ip];
                        host = ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();
                        break;
                    }

                case AtypDomain:
                    {
                        var len = new byte[1];
                        await ReadExactAsync(client, len, ct);
                        var name = new byte[len[0]];
                        await ReadExactAsync(client, name, ct);
                        host = Encoding.ASCII.GetString(name);
                        candidates = [];
                        break;
                    }

                default:
                    await ReplyAsync(client, RepAddressTypeNotSupported, null, ct);
                    return;
            }

            var portBytes = new byte[2];
            await ReadExactAsync(client, portBytes, ct);
            var port = (portBytes[0] << 8) | portBytes[1];

            if (req[3] == AtypDomain)
            {
                try
                {
                    candidates = await System.Net.Dns.GetHostAddressesAsync(host, ct);
                }
                catch (SocketException)
                {
                    await ReplyAsync(client, RepHostUnreachable, null, ct);
                    return;
                }
            }

            // filter EVERY resolved address and dial only the first validated one — no second resolution
            var allowed = candidates.FirstOrDefault(_filter.IsAllowed);
            if (allowed is null)
            {
                await ReplyAsync(client, RepNotAllowed, null, ct);
                return;
            }

            var (socket, rep) = await ConnectAsync(allowed.IsIPv4MappedToIPv6 ? allowed.MapToIPv4() : allowed, port);
            if (socket is null)
            {
                await ReplyAsync(client, rep, null, ct);
                return;
            }

            upstream = socket;
            _sockets.TryAdd(upstream, 0);
            target = $"{host}:{port}";
            try
            {
                await ReplyAsync(client, RepSucceeded, (IPEndPoint?)upstream.LocalEndPoint, ct);
            }
            catch
            {
                _sockets.TryRemove(upstream, out _);
                upstream.Dispose();
                throw;
            }
        }

        Log(LogLevel.Info, $"socks5: connect {peer.Name} ({source}) → {target}");
        try
        {
            await RelayAsync(client, upstream);
        }
        finally
        {
            _sockets.TryRemove(upstream, out _);
            upstream.Dispose();
        }
    }

    private async Task<(Socket? Socket, byte Rep)> ConnectAsync(IPAddress address, int port)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        _sockets.TryAdd(socket, 0);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        timeout.CancelAfter(_options.ConnectTimeout);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token);
            _sockets.TryRemove(socket, out _);
            return (socket, RepSucceeded);
        }
        catch (Exception ex)
        {
            _sockets.TryRemove(socket, out _);
            socket.Dispose();
            _life.Token.ThrowIfCancellationRequested(); // server shutting down — no reply
            return (null, ex switch
            {
                OperationCanceledException => RepTtlExpired,
                SocketException se => se.SocketErrorCode switch
                {
                    SocketError.NetworkUnreachable or SocketError.NetworkDown => RepNetworkUnreachable,
                    SocketError.HostUnreachable or SocketError.HostDown or SocketError.HostNotFound => RepHostUnreachable,
                    SocketError.ConnectionRefused => RepConnectionRefused,
                    SocketError.TimedOut => RepTtlExpired,
                    _ => RepGeneralFailure,
                },
                _ => RepGeneralFailure,
            });
        }
    }

    /// <summary>Copies both directions until each has reached EOF; an EOF is forwarded as a half-close (shutdown send)
    /// so request/response protocols that close their write side keep working. A failure on either side ends both.</summary>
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

    private static async Task ReadExactAsync(Socket socket, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None, ct);
            if (n == 0)
            {
                throw new EndOfStreamException();
            }

            read += n;
        }
    }

    /// <summary>VER REP RSV ATYP BND.ADDR BND.PORT — the bound address on success, 0.0.0.0:0 on errors.</summary>
    private static async Task ReplyAsync(Socket client, byte rep, IPEndPoint? bound, CancellationToken ct)
    {
        var address = bound?.Address ?? IPAddress.Any;
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var addressBytes = address.GetAddressBytes();
        var port = bound?.Port ?? 0;
        var reply = new byte[4 + addressBytes.Length + 2];
        reply[0] = Version;
        reply[1] = rep;
        reply[3] = addressBytes.Length == 4 ? AtypIPv4 : AtypIPv6;
        addressBytes.CopyTo(reply, 4);
        reply[^2] = (byte)(port >> 8);
        reply[^1] = (byte)port;
        await client.SendAsync(reply, SocketFlags.None, ct);
    }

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
                Log(LogLevel.Warn, $"socks5: {peer.Name} ({source}) locked out for {_options.LockoutDuration.TotalMinutes:0.#} min after {_options.LockoutFailures} failed logins");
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
