using System.Net;
using System.Net.Sockets;
using IdNet.Core.Mesh;
using IdNet.Core.Net;

namespace IdNet.Core.Dns;

/// <summary>How DoH traffic leaves this host. <see cref="Direct"/> stamps the sockets with
/// <see cref="MeshNode.SocketMark"/> (0x4944) so the full-tunnel's fwmark rule sends them to the main table —
/// they go straight through the local internet connection and never loop back into the TUN. <see cref="Tunnel"/>
/// stamps <see cref="Rt.ProxyMark"/> (0x4950): in proxy mode the proxy-routing rule (and in full-tunnel mode the
/// catch-all rule) sends the traffic through the TUN and out the mesh's exit node — DNS stays inside the encrypted
/// mesh at the cost of latency.</summary>
public enum DohRoute { Direct, Tunnel }

/// <summary>Error-only DoH tracking (plan dns-over-https): when the last failure happened, how many there have
/// been, and its message. No success metrics by design — the operator wants to know when the provider path broke,
/// not that it is working. Read any time; written from the resolver threads under an internal lock.</summary>
public sealed record DohStats(DateTime? LastErrorAtUtc, long ErrorCount, string? LastErrorMessage);

/// <summary>The resolved DoH settings for one session (plan dns-over-https): the profile's doh.* fields with any
/// process-wide overrides applied (the desktop's CLI/env flags). Shared by the desktop and the Android client —
/// null on the connect params means DoH is off for the run.</summary>
public sealed record DohOptions(bool Enabled, string Url, DohRoute Route);

/// <summary>DNS-over-HTTPS client (RFC 8484): POSTs the binary DNS wire format to the provider endpoint
/// (<c>Content-Type: application/dns-message</c>) and returns the provider's raw response — the caller parses it
/// with <see cref="DnsWire.TryParseResponse"/>. A body that does not parse is a parse failure, not a response.
/// One <see cref="HttpClient"/> with pooled, keep-alive connections; every new socket is stamped per route in
/// <see cref="SocketsHttpHandler.ConnectCallback"/> (see <see cref="DohRoute"/>) so <see cref="UpdateRoute"/> and
/// <see cref="UpdateUrl"/> hot-swap the egress without a restart — the pooled handler is rebuilt, because pooled
/// connections would otherwise keep carrying the old mark.</summary>
public sealed class DohClient : IDisposable
{
    private const string DnsMediaType = "application/dns-message";

    private readonly object _gate = new();
    private readonly TimeSpan _timeout;
    private readonly int _retries;
    private readonly bool _useSocketMark;
    private readonly Action<string>? _diag;
    private readonly HttpMessageHandler? _injectedHandler;
    private readonly Func<Socket, bool>? _protectSocket;

    private volatile HttpClient _http;
    private string _url;
    private DohRoute _route;
    private IPAddress[]? _pinned; // recursion guard (plan client-dns-modes): pre-resolved provider addresses for the URL's host — null = self-resolve

    private long _errorCount;
    private DateTime? _lastErrorAtUtc;
    private string? _lastErrorMessage;

    /// <summary>Raised once per failed <see cref="ResolveAsync"/> (after its retries are exhausted) with the
    /// post-update stats — the desktop client pushes it over SSE as <c>doh-error</c>.</summary>
    public event Action<DohStats>? Error;

    /// <param name="url">The provider endpoint (e.g. <c>https://cloudflare-dns.com/dns-query</c>).</param>
    /// <param name="timeout">Per-attempt deadline (a query is retried, so the total can reach (retries+1)×timeout).</param>
    /// <param name="retries">Extra attempts after the first (0 = one try).</param>
    /// <param name="useSocketMark">Stamp <see cref="MarkForRoute"/> on the sockets (Linux; needs CAP_NET_ADMIN —
    /// without it the mark is refused best-effort and the traffic takes whatever route the kernel gives it).</param>
    /// <param name="protectSocket">Platform hook exempting the socket from the platform tunnel (Android
    /// <c>VpnService.protect</c>) — called on every Direct-route socket BEFORE it connects (a socket already routed
    /// through the tunnel can't be moved out of it). Null on platforms that steer by mark alone.</param>
    /// <param name="route">The initial egress route (default Direct).</param>
    /// <param name="pinnedAddresses">Pre-resolved addresses of the provider host (plan client-dns-modes, decision 2): when
    /// set, new connections go to them instead of resolving the host through system DNS — mandatory once system DNS is
    /// redirected at the very resolver this client serves, or the lookup would re-enter it. Null = self-resolve (the exit
    /// role's plain-egress path, unchanged).</param>
    public DohClient(string url, TimeSpan timeout, int retries, bool useSocketMark, Action<string>? diag = null,
        Func<Socket, bool>? protectSocket = null, DohRoute route = DohRoute.Direct, IReadOnlyList<IPAddress>? pinnedAddresses = null)
        : this(url, timeout, retries, useSocketMark, diag, handler: null, protectSocket, route, pinnedAddresses)
    {
    }

    /// <summary>Test seam: an injected message handler stands in for the provider (no sockets, no marks).</summary>
    internal DohClient(string url, TimeSpan timeout, int retries, bool useSocketMark, Action<string>? diag, HttpMessageHandler? handler,
        Func<Socket, bool>? protectSocket = null, DohRoute route = DohRoute.Direct, IReadOnlyList<IPAddress>? pinnedAddresses = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("DoH provider url is empty", nameof(url));
        }

        _url = url;
        _timeout = timeout;
        _retries = Math.Max(0, retries);
        _useSocketMark = useSocketMark;
        _diag = diag;
        _injectedHandler = handler;
        _protectSocket = protectSocket;
        _route = route;
        _pinned = pinnedAddresses is { Count: > 0 } ? [.. pinnedAddresses] : null;
        _http = BuildClient(handler);
    }

    public string Url { get { lock (_gate) { return _url; } } }
    public DohRoute Route { get { lock (_gate) { return _route; } } }

    /// <summary>The pinned provider addresses new connections use (empty = self-resolving through system DNS).</summary>
    public IReadOnlyList<IPAddress> PinnedAddresses { get { lock (_gate) { return _pinned is { } p ? [.. p] : []; } } }

    /// <summary>The provider host of <see cref="Url"/> — what a pin is for (and what <see cref="ResolveAddressesAsync"/> re-pins).</summary>
    public string Host { get { lock (_gate) { return HostOf(_url); } } }

    private static string HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.IdnHost : "";

    /// <summary>The current error-only snapshot (a value copy — safe to hold).</summary>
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

    /// <summary>The SO_MARK per route (Linux policy routing): Direct escapes the full-tunnel catch-all through the
    /// 0x4944 fwmark rule (main table → physical interface); Tunnel uses mark 0 so it falls into the catch-all
    /// and rides the TUN → exit node under full tunnel.</summary>
    public static int MarkForRoute(DohRoute route) => route == DohRoute.Tunnel ? 0 : MeshNode.SocketMark;

    /// <summary>Hot-swap the provider endpoint. In-flight requests keep their old connection; new ones go to the
    /// new endpoint (the pooled handler is rebuilt so the switch is real, not just a flag).</summary>
    public void UpdateUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("DoH provider url is empty", nameof(url));
        }

        lock (_gate)
        {
            if (url == _url)
            {
                return;
            }

            if (!string.Equals(HostOf(url), HostOf(_url), StringComparison.OrdinalIgnoreCase))
            {
                _pinned = null; // a pin belongs to one host — the caller re-pins for the new one
            }

            _url = url;
            SwapHandler();
        }
    }

    /// <summary>Re-pin the provider host's addresses (plan client-dns-modes, decision 2) — rebuilds the pooled handler like a
    /// URL hot-swap, so the next connection goes to the new set. An empty list is ignored: keeping the last good pin beats
    /// falling back to a system lookup that would loop through the local resolver.</summary>
    public void UpdatePinnedAddresses(IReadOnlyList<IPAddress> addresses)
    {
        if (addresses is not { Count: > 0 })
        {
            return;
        }

        lock (_gate)
        {
            if (_pinned is { } cur && cur.Length == addresses.Count && cur.All(addresses.Contains))
            {
                return; // same set — keep the warm pool
            }

            _pinned = [.. addresses];
            SwapHandler();
        }
    }

    /// <summary>Resolves <paramref name="host"/>'s IPv4 addresses OVER DoH — through this client's current (pinned)
    /// connection — so a session whose system DNS is redirected at its own resolver can refresh the provider pin without any
    /// escaping UDP socket. Null when the query failed or carried no A records (the caller keeps its last good pin).</summary>
    public async Task<IReadOnlyList<IPAddress>?> ResolveAddressesAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal))
        {
            return [literal];
        }

        var id = (ushort)Random.Shared.Next(0, ushort.MaxValue + 1);
        var bytes = await ResolveAsync(DnsWire.BuildQuery(id, host, DnsWire.TypeA), ct).ConfigureAwait(false);
        if (bytes is null || !DnsWire.TryParseResponse(bytes, out _, out var rcode, out _, out var answers) || rcode != DnsWire.RcodeNoError)
        {
            return null;
        }

        var ips = answers.Where(a => a.Type == DnsWire.TypeA && a.A is not null).Select(a => a.A!).Distinct().ToList(); // CNAME hops are followed by the provider: the A records arrive in the same answer
        return ips.Count > 0 ? ips : null;
    }

    /// <summary>Hot-swap the egress route (Direct ⇄ Tunnel) without a restart — see the class summary for why the
    /// handler is rebuilt (pooled sockets carry the mark they were created with).</summary>
    public void UpdateRoute(DohRoute route)
    {
        lock (_gate)
        {
            if (route == _route)
            {
                return;
            }

            _route = route;
            SwapHandler();
        }
    }

    /// <summary>One DNS query over HTTPS. Returns the provider's raw response bytes, or null when every attempt
    /// failed — each failure updates <see cref="Stats"/> (and fires <see cref="Error"/> once the retries are
    /// exhausted). A caller-side cancellation of <paramref name="ct"/> aborts the query quietly (no error stat).</summary>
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
        HttpClient http; string url;
        lock (_gate) { http = _http; url = _url; }

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(_timeout);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Accept.ParseAdd(DnsMediaType);
            req.Content = new ByteArrayContent(query) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(DnsMediaType) } };
            using var resp = await http.SendAsync(req, attempt.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, null, $"HTTP {(int)resp.StatusCode} from the DoH provider");
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync(attempt.Token).ConfigureAwait(false);
            if (!DnsWire.TryParseResponse(bytes, out _, out _, out _, out _))
            {
                return (false, null, "unparseable DNS response from the DoH provider");
            }

            return (true, bytes, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, null, null);
        }
        catch (OperationCanceledException)
        {
            return (false, null, $"timed out after {_timeout.TotalSeconds:0.#}s");
        }
        catch (Exception ex)
        {
            var inner = ex.InnerException?.Message ?? ex.Message;
            return (false, null, $"DoH request failed: {Truncate(inner)}");
        }
    }

    private void RecordError(string message)
    {
        lock (_gate)
        {
            _errorCount++;
            _lastErrorAtUtc = DateTime.UtcNow;
            _lastErrorMessage = message;
        }
        _diag?.Invoke($"doh: {message}");
    }

    /// <summary>Builds a fresh client: the injected handler in tests, or a pooled <see cref="SocketsHttpHandler"/>
    /// whose <c>ConnectCallback</c> stamps the route's mark on every new socket (the same setsockopt seam
    /// <see cref="SocketMarking"/> provides for the mesh's own sockets).</summary>
    private HttpClient BuildClient(HttpMessageHandler? injected)
    {
        if (injected is not null)
        {
            return new HttpClient(injected, disposeHandler: false); // it may be reused across hot-swaps
        }

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = (context, ct) => ConnectAsync(context, ct),
        };
        if (_pinned is not null)
        {
            handler.UseProxy = false; // a pinned client's whole point is a known path to known addresses — a system proxy would re-resolve the host and pick its own route
        }

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }; // per-attempt deadlines live in ResolveAsync
    }

    private async ValueTask<Stream> ConnectAsync(System.Net.Http.SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        // With a custom ConnectCallback the framework SKIPS its own DNS pass — the context carries the
        // unresolved host (AddressFamily.Unspecified), so resolving is on us. (An already-resolved endpoint,
        // family InterNetwork/V6, is used as-is.)
        IPAddress[] addresses;
        IPAddress[]? pinned; string pinnedHost;
        lock (_gate) { pinned = _pinned; pinnedHost = HostOf(_url); }
        if (endpoint.AddressFamily != AddressFamily.Unspecified && IPAddress.TryParse(endpoint.Host, out var literal))
        {
            addresses = [literal]; // an already-resolved endpoint (host is the IP itself)
        }
        else if (pinned is not null && string.Equals(endpoint.Host, pinnedHost, StringComparison.OrdinalIgnoreCase))
        {
            addresses = pinned; // recursion guard (plan client-dns-modes): never ask system DNS — it may be redirected at the resolver waiting on us
        }
        else
        {
            addresses = await System.Net.Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false);
        }

        SocketException? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                if (_useSocketMark)
                {
                    SocketMarking.TryMark(socket, MarkForRoute(_route), _diag);
                }

                if (_route == DohRoute.Direct)
                {
                    // Platform bypass seam (Android VpnService.protect): ONLY the Direct route may escape the
                    // platform tunnel — a Tunnel-route socket must ride it out the exit node. protect() has to
                    // run before the connect, exactly like the mesh's own protected sockets.
                    try { _protectSocket?.Invoke(socket); }
                    catch { /* best effort: the socket takes whatever route the platform gives it */ }
                }
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) { socket.Dispose(); throw; }
            catch (SocketException ex)
            {
                lastError = ex; // this candidate failed (no route, refused) — try the next resolved address
                socket.Dispose();
            }
        }
        throw lastError!; // every candidate failed
    }

    /// <summary>Caller holds <c>_gate</c>: build the replacement first, then retire the old client (its pooled
    /// connections close; in-flight requests on it complete on their own sockets). An injected test handler,
    /// when present, is carried over.</summary>
    private void SwapHandler()
    {
        var old = _http;
        _http = BuildClient(_injectedHandler);
        try { old.Dispose(); } catch { /* shutting down anyway */ }
    }

    private static string Truncate(string s) => s.Length <= 160 ? s : s[..160] + "…";

    public void Dispose()
    {
        lock (_gate)
        {
            try { _http.Dispose(); } catch { /* already gone */ }
        }
    }
}
