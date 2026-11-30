using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using IdNet.Core.Logging;
using IdNet.Core.Mesh;
using IdNet.Core.Net;

namespace IdNet.Core.Dns;

/// <summary>A plain DNS server transport (plan dns-forwarding #135): the numeric <c>IPv4[:port]</c> entry of the
/// forwarder list, dialed straight out of this machine — UDP first (per-attempt deadline, exactly one retry), and on a
/// truncated answer (TC, RFC 1035 §4.2.2) the SAME query re-sent over TCP (2-byte length prefix) to the same endpoint;
/// the TCP answer wins, a failing TCP attempt fails the whole call (a truncated answer is never served on).
/// Sockets get the same platform handling as <see cref="DohClient"/>'s: the Linux <see cref="MeshNode.SocketMark"/>
/// escape (the tunnel's own resolver traffic must never re-enter the tunnel), the Android <c>protect</c> hook, and the
/// optional fixed source-port bind — a test seam only since #341: it existed for the macOS loop guard (#135), which
/// #322's service DNS override retired, and the fixed window then only made concurrent dials collide. Errors follow
/// DohClient's error-only pattern: recorded once per failed call, raised through <see cref="Error"/>; the forwarder
/// counts it like a DoH provider failure.</summary>
public sealed class PlainDnsClient : IDnsTransport
{
    /// <summary>How many source ports a <see cref="SourcePortRange"/> bind may spread over (the macOS guard excludes
    /// exactly this width — the two sides of the seam must agree; task 12).</summary>
    public const int SourceRangeWidth = 16;

    private readonly IPEndPoint _endpoint;
    private readonly TimeSpan _timeout;
    private readonly int _retries;
    private readonly bool _useSocketMark;
    private readonly Action<string>? _diag;
    private readonly DiagThrottle _diagThrottle = new();
    private readonly Func<Socket, bool>? _protectSocket;
    private readonly Func<Socket, int>? _sourcePortRange;

    private readonly object _gate = new();
    private long _errorCount;
    private DateTime? _lastErrorAtUtc;
    private string? _lastErrorMessage;

    /// <summary>Raised once per failed <see cref="ResolveAsync"/> (after its retries are exhausted) with the
    /// post-update stats — the same SSE-facing contract as <see cref="DohClient.Error"/>.</summary>
    public event Action<DohStats>? Error;

    public PlainDnsClient(
        IPEndPoint endpoint,
        TimeSpan? timeout = null,
        int retries = 1,
        bool useSocketMark = false,
        Action<string>? diag = null,
        Func<Socket, bool>? protectSocket = null,
        Func<Socket, int>? sourcePortRange = null)
    {
        _endpoint = endpoint;
        _timeout = timeout ?? TimeSpan.FromSeconds(5);
        _retries = Math.Max(0, retries);
        _useSocketMark = useSocketMark;
        _diag = diag;
        _protectSocket = protectSocket;
        _sourcePortRange = sourcePortRange ?? DefaultSourcePortRange;
    }

    /// <summary>The constructor's default <c>sourcePortRange</c> — NONE since #341. The macOS fixed-window bind
    /// (<see cref="IdNet.Core.Net.PfDnsRedirect.PlainDnsSourcePortBase"/>…+<see cref="SourceRangeWidth"/>−1) existed so
    /// plain dials could escape the pf <c>rdr</c> loop (#135, #295); #322 replaced that redirect with the service DNS
    /// override, and the dead 16-port window only made concurrent macOS dials collide on <c>EADDRINUSE</c>. Plain
    /// sockets use ephemeral source ports like every other platform; the explicit seam above stays for tests. The
    /// <see cref="PfDnsRedirect"/> escape chain itself retires in separate work. Pinned off-host by PlainDnsClientTests.</summary>
    internal static Func<Socket, int>? DefaultSourcePortRange => null;

    /// <summary>The dialed server — the entry's parsed form (a plain slot's "pin" is the endpoint itself).</summary>
    public IPEndPoint Endpoint => _endpoint;

    /// <summary>Whether sockets get the Linux escape mark (test seam — the default forwarder factory binds it to the OS).</summary>
    internal bool UsesSocketMark => _useSocketMark;

    public DohStats Stats
    {
        get
        {
            lock (_gate)
            {
                return new DohStats(_lastErrorAtUtc, _errorCount, _lastErrorMessage);
            }
        }
    }

    public async Task<byte[]?> ResolveAsync(byte[] query, CancellationToken ct)
    {
        for (var attempt = 0; attempt <= _retries; attempt++)
        {
            if (attempt > 0)
            {
                var backoff = TimeSpan.FromMilliseconds(100 * (1 << (attempt - 1)));
                try { await Task.Delay(backoff, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return null; }
            }

            var (ok, bytes, error) = await SendOnceAsync(query, ct).ConfigureAwait(false);
            if (ok)
            {
                return bytes;
            }

            if (error is null)
            {
                return null; // caller cancelled — not a provider failure
            }

            RecordError(error);
        }

        Error?.Invoke(Stats);
        return null;
    }

    private async Task<(bool Ok, byte[]? Bytes, string? Error)> SendOnceAsync(byte[] query, CancellationToken ct)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(_timeout);
        try
        {
            var bytes = await UdpQueryAsync(query, attempt.Token).ConfigureAwait(false);
            if (bytes is not null && Truncated(bytes))
            {
                // TC: the UDP answer is a fragment — re-send the SAME query over TCP to the SAME server (RFC 1035 §4.2.2)
                var tcp = await TcpQueryAsync(query, attempt.Token).ConfigureAwait(false);
                return tcp is not null
                    ? (true, tcp, null)
                    : (false, null, $"DNS server {_endpoint} truncated the answer and the TCP retry failed"); // a fragment is never served on
            }

            return bytes is not null ? (true, bytes, null) : (false, null, $"DNS server {_endpoint} returned an unparseable response");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, null, null);
        }
        catch (OperationCanceledException)
        {
            return (false, null, $"plain DNS to {_endpoint} timed out after {_timeout.TotalSeconds:0.#}s");
        }
        catch (Exception ex)
        {
            return (false, null, $"plain DNS to {_endpoint} failed: {Truncate(ex.InnerException?.Message ?? ex.Message)}");
        }
    }

    private async Task<byte[]?> UdpQueryAsync(byte[] query, CancellationToken ct)
    {
        using var socket = NewSocket(SocketType.Dgram, ProtocolType.Udp);
        await socket.SendToAsync(query, _endpoint, ct).ConfigureAwait(false);
        var buf = new byte[4096];
        // the source check: an unconnected UDP socket answers from ANY source, so ReceiveFrom is the only origin check
        // the plain transport has — an answer that did not come from the upstream endpoint is dropped (spec #278)
        var any = new IPEndPoint(_endpoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        var got = await socket.ReceiveFromAsync(buf, any, ct).ConfigureAwait(false);
        if (got.RemoteEndPoint is not IPEndPoint source || !source.Equals(_endpoint))
        {
            return null; // spoofed source — never served on
        }

        var bytes = buf[..got.ReceivedBytes];
        // parseable, or a flagged-truncated header (TC answers carry records the parse may choke on — the TCP re-send below settles it)
        return bytes.Length >= 12 && (DnsWire.TryParseResponse(bytes, out _, out _, out _, out _) || Truncated(bytes)) ? bytes : null;
    }

    private async Task<byte[]?> TcpQueryAsync(byte[] query, CancellationToken ct)
    {
        try
        {
            using var socket = NewSocket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(_endpoint, ct).ConfigureAwait(false);
            var framed = new byte[query.Length + 2];
            BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)query.Length);
            query.CopyTo(framed.AsSpan(2));
            await socket.SendAsync(framed, SocketFlags.None, ct).ConfigureAwait(false);

            var header = new byte[2];
            if (await ReceiveExactAsync(socket, header, ct).ConfigureAwait(false) is null)
            {
                return null;
            }

            var len = BinaryPrimitives.ReadUInt16BigEndian(header);
            if (len == 0)
            {
                return null;
            }

            var body = new byte[len];
            var got = await ReceiveExactAsync(socket, body, ct).ConfigureAwait(false);
            if (got is null || !DnsWire.TryParseResponse(body, out _, out _, out _, out _))
            {
                return null;
            }

            return body;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null; // the TCP leg is best-effort — its failure fails the call, the forwarder fails over
        }
    }

    private static async Task<byte[]?> ReceiveExactAsync(Socket socket, byte[] into, CancellationToken ct)
    {
        var got = 0;
        while (got < into.Length)
        {
            var n = await socket.ReceiveAsync(into.AsMemory(got), SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0)
            {
                return null;
            }

            got += n;
        }

        return into;
    }

    private Socket NewSocket(SocketType type, ProtocolType protocol)
    {
        var socket = new Socket(_endpoint.AddressFamily, type, protocol);
        if (_useSocketMark)
        {
            SocketMarking.TryMark(socket, MeshNode.SocketMark, _diag); // SO_MARK escape: out the physical interface, never the TUN
        }

        // Platform bypass seam (Android VpnService.protect), before the socket sends anything — like DohClient's.
        try { if (_protectSocket is { } p) { p(socket); } }
        catch { /* best effort: the socket takes whatever route the platform gives it */ }

        if (_sourcePortRange is { } range)
        {
            // explicit source-port bind seam (tests; task 12): the macOS loop guard it served is retired history
            // (#135/#295/#322) — the default is null (#341) and only an explicit seam reaches this bind.
            socket.Bind(new IPEndPoint(IPAddress.Any, range(socket) + Random.Shared.Next(SourceRangeWidth)));
        }

        return socket;
    }

    /// <summary>The TC bit: flags byte 0, bit 1 (RFC 1035 §4.1.1).</summary>
    private static bool Truncated(byte[] response) => response.Length >= 3 && (response[2] & 0x02) != 0;

    private void RecordError(string message)
    {
        lock (_gate)
        {
            _errorCount++;
            _lastErrorAtUtc = DateTime.UtcNow;
            _lastErrorMessage = message;
        }

        _diagThrottle.Log(_diag, "plain-dns-error", $"dns: {message}");
    }

    private static string Truncate(string s) => s.Length <= 160 ? s : s[..160] + "…";

    public void Dispose()
    {
        // stateless per query — nothing pooled
    }
}
