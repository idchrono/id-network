using System.Net;
using System.Net.Http.Headers;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using Xunit;

namespace IdNet.Tests;

/// <summary>DohClient (plan dns-over-https) against a scripted in-memory handler: the RFC 8484 request shape
/// (POST + application/dns-message + the raw wire-format body), the wire-format round-trip through DnsWire, the
/// retry/timeout policy, the error-only stats, and the hot-swap (UpdateUrl/UpdateRoute) behaviour. No sockets —
/// the internal constructor injects the handler, so the SO_MARK path (ConnectCallback) stays out of scope here;
/// its mark selection is covered by the MarkForRoute theory.</summary>
public class DohClientTests
{
    private const string Url = "https://doh.test/dns-query";

    /// <summary>A scripted <see cref="HttpMessageHandler"/>: each request pops the next canned response (the last
    /// repeats) and is recorded with its body. <paramref name="delay"/> emulates a slow/unreachable provider.</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _script;
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _last;
        private readonly TimeSpan _delay;

        public ScriptedHandler(IEnumerable<Func<HttpRequestMessage, HttpResponseMessage>> script, TimeSpan delay = default)
        {
            var items = script.ToList();
            _script = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>(items);
            _last = items[^1]; // once the script runs out, the final response repeats
            _delay = delay;
        }

        public List<HttpRequestMessage> Requests { get; } = [];
        public List<byte[]> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (_delay > TimeSpan.Zero)
            {
                await Task.Delay(_delay, ct);
            }

            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            lock (Requests) { Requests.Add(request); Bodies.Add(body); }
            Func<HttpRequestMessage, HttpResponseMessage> next;
            lock (_script)
            {
                next = _script.Count > 0 ? _script.Dequeue() : _last;
            }

            return next(request);
        }

        public static HttpResponseMessage Ok(byte[] bytes) => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("application/dns-message") } },
        };

        public static HttpResponseMessage Status(HttpStatusCode code) => new(code) { Content = new ByteArrayContent([]) };
    }

    /// <summary>A query + the NOERROR/A response a well-behaved provider would return for it (id echoed).</summary>
    private static (byte[] Query, byte[] Response) Pair(ushort id, string name, IPAddress answer)
    {
        var q = DnsWire.BuildQuery(id, name, DnsWire.TypeA);
        var r = DnsWire.BuildResponse(id, name, DnsWire.TypeA, DnsWire.RcodeNoError, true, 60, answer);
        return (q, r);
    }

    private static DohClient Client(ScriptedHandler handler, int retries = 0, TimeSpan? timeout = null) =>
        new(Url, timeout ?? TimeSpan.FromSeconds(5), retries, useSocketMark: false, diag: null, handler);

    [Fact]
    public async Task Resolve_Posts_The_Wire_Format_And_Returns_The_Response()
    {
        const ushort id = 0x1234;
        var (q, r) = Pair(id, "example.com", IPAddress.Parse("93.184.216.34"));
        var handler = new ScriptedHandler([req => ScriptedHandler.Ok(r)]);
        using var client = Client(handler);

        var bytes = await client.ResolveAsync(q, CancellationToken.None);

        Assert.NotNull(bytes);
        Assert.Equal(r, bytes!);
        // The request IS the RFC 8484 shape: POST, the provider url, application/dns-message both ways, body = the raw query.
        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal(Url, req.RequestUri!.ToString());
        Assert.Equal("application/dns-message", req.Content!.Headers.ContentType!.MediaType);
        Assert.Contains("application/dns-message", req.Headers.Accept.Select(a => a.MediaType));
        Assert.Equal(q, Assert.Single(handler.Bodies));
        // And the response parses as the answer we expect (the wire-format round-trip).
        Assert.True(DnsWire.TryParseResponse(bytes!, out var rid, out var rcode, out var qname, out var answers));
        Assert.Equal(id, rid);
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("example.com", qname);
        Assert.Equal(IPAddress.Parse("93.184.216.34"), Assert.Single(answers).A);
    }

    [Fact]
    public async Task Http_Error_Is_A_Recorded_Failure()
    {
        var handler = new ScriptedHandler([req => ScriptedHandler.Status(HttpStatusCode.InternalServerError)]);
        using var client = Client(handler);
        DohStats? seen = null;
        client.Error += s => seen = s;

        var (q, _) = Pair(1, "example.com", IPAddress.Loopback);
        var bytes = await client.ResolveAsync(q, CancellationToken.None);

        Assert.Null(bytes);
        var stats = client.Stats;
        Assert.Equal(1, stats.ErrorCount);
        Assert.NotNull(stats.LastErrorAtUtc);
        Assert.Contains("500", stats.LastErrorMessage);
        Assert.Equal(1, seen!.ErrorCount); // the event fires once per failed query, with the post-update stats
    }

    [Fact]
    public async Task Unparseable_Body_Is_A_Parse_Failure()
    {
        var handler = new ScriptedHandler([req => ScriptedHandler.Ok([1, 2, 3, 4])]); // 200 but not a DNS response
        using var client = Client(handler);

        var (q, _) = Pair(1, "example.com", IPAddress.Loopback);
        var bytes = await client.ResolveAsync(q, CancellationToken.None);

        Assert.Null(bytes);
        Assert.Equal(1, client.Stats.ErrorCount);
        Assert.Contains("unparseable", client.Stats.LastErrorMessage);
    }

    [Fact]
    public async Task Slow_Provider_Hits_The_Timeout()
    {
        var handler = new ScriptedHandler([req => ScriptedHandler.Ok([])], delay: TimeSpan.FromSeconds(2));
        using var client = Client(handler, retries: 0, timeout: TimeSpan.FromMilliseconds(150));

        var (q, _) = Pair(1, "example.com", IPAddress.Loopback);
        var bytes = await client.ResolveAsync(q, CancellationToken.None);

        Assert.Null(bytes);
        Assert.Equal(1, client.Stats.ErrorCount);
        Assert.Contains("timed out", client.Stats.LastErrorMessage);
    }

    [Fact]
    public async Task Retries_Then_Succeeds()
    {
        const ushort id = 7;
        var (q, r) = Pair(id, "example.com", IPAddress.Parse("93.184.216.34"));
        var handler = new ScriptedHandler(
            [req => ScriptedHandler.Status(HttpStatusCode.BadGateway), req => ScriptedHandler.Ok(r)]);
        using var client = Client(handler, retries: 2);

        var bytes = await client.ResolveAsync(q, CancellationToken.None);

        Assert.Equal(r, bytes);
        Assert.Equal(2, handler.Requests.Count); // first failed, second answered
        Assert.Equal(1, client.Stats.ErrorCount); // only the failed attempt is a recorded error
    }

    [Fact]
    public async Task Retries_Exhausted_Counts_Each_Failed_Attempt()
    {
        var handler = new ScriptedHandler([req => ScriptedHandler.Status(HttpStatusCode.ServiceUnavailable)]);
        using var client = Client(handler, retries: 2);
        var events = 0;
        client.Error += _ => Interlocked.Increment(ref events);

        var (q, _) = Pair(1, "example.com", IPAddress.Loopback);
        var bytes = await client.ResolveAsync(q, CancellationToken.None);

        Assert.Null(bytes);
        Assert.Equal(3, handler.Requests.Count); // 1 + 2 retries
        Assert.Equal(3, client.Stats.ErrorCount);
        Assert.Equal(1, events); // one event per failed QUERY, not per attempt
    }

    [Fact]
    public async Task Caller_Cancellation_Is_Not_Counted_As_An_Error()
    {
        var handler = new ScriptedHandler([req => ScriptedHandler.Ok([])], delay: TimeSpan.FromSeconds(2));
        using var client = Client(handler, timeout: TimeSpan.FromSeconds(5));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var (q, _) = Pair(1, "example.com", IPAddress.Loopback);
        var bytes = await client.ResolveAsync(q, cts.Token);

        Assert.Null(bytes);
        Assert.Equal(0, client.Stats.ErrorCount); // the caller gave up — the provider did nothing wrong
    }

    [Fact]
    public async Task UpdateUrl_Routes_Requests_To_The_New_Endpoint()
    {
        const ushort id = 9;
        var (q, r) = Pair(id, "example.com", IPAddress.Parse("93.184.216.34"));
        var handler = new ScriptedHandler([req => ScriptedHandler.Ok(r)]);
        using var client = Client(handler);
        client.UpdateUrl("https://other.test/dns-query");

        Assert.Equal("https://other.test/dns-query", client.Url);
        await client.ResolveAsync(q, CancellationToken.None);

        Assert.Equal("https://other.test/dns-query", Assert.Single(handler.Requests).RequestUri!.ToString());
    }

    [Fact]
    public void UpdateRoute_Switches_The_Route_And_The_Socket_Mark_Follows()
    {
        var handler = new ScriptedHandler([req => ScriptedHandler.Ok([])]);
        using var client = Client(handler);

        Assert.Equal(DohRoute.Direct, client.Route);
        client.UpdateRoute(DohRoute.Tunnel);
        Assert.Equal(DohRoute.Tunnel, client.Route);
        // The mark that would be stamped on new sockets tracks the route (the ConnectCallback seam).
        Assert.Equal(MeshNode.SocketMark, DohClient.MarkForRoute(DohRoute.Direct));
        Assert.Equal(0, DohClient.MarkForRoute(DohRoute.Tunnel));
        Assert.Equal(MeshNode.SocketMark, 0x4944); // "ID" — the full-tunnel loop-avoidance mark
    }

    [Fact]
    public async Task ProtectSocket_Applies_To_The_Direct_Route_Only()
    {
        // The injected-handler tests bypass ConnectCallback, so the platform-bypass seam (Android VpnService.protect)
        // needs the public constructor's real SocketsHttpHandler path: a loopback TCP listener that answers each
        // request with a genuine DNS response.
        using var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint!).Port;
        const ushort id = 0x77;
        var (q, r) = Pair(id, "example.com", IPAddress.Parse("93.184.216.34"));
        var http = HttpDnsResponse(r);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _ = Task.Run(() =>
        {
            for (var i = 0; i < 2; i++)
            {
                try
                {
                    using var client = tcp.AcceptTcpClient();
                    using var s = client.GetStream();
                    var buf = new byte[8192];
                    _ = s.Read(buf, 0, buf.Length); // swallow the request — the reply is canned
                    s.Write(http, 0, http.Length);
                }
                catch { /* the test is done and the listener is going away */ }
            }
        });

        var protectedCalls = 0;
        using var client = new DohClient($"http://127.0.0.1:{port}/dns-query", TimeSpan.FromSeconds(5), retries: 0,
            useSocketMark: false, diag: null, protectSocket: s => { Interlocked.Increment(ref protectedCalls); return true; });

        Assert.Equal(r, await client.ResolveAsync(q, cts.Token)); // Direct is the default route
        Assert.Equal(1, Volatile.Read(ref protectedCalls)); // the Direct socket was protected before it connected

        client.UpdateRoute(DohRoute.Tunnel); // the handler is rebuilt — the next socket must NOT be protected
        Assert.Equal(r, await client.ResolveAsync(q, cts.Token));
        Assert.Equal(1, Volatile.Read(ref protectedCalls)); // a Tunnel-route socket rides the platform tunnel
    }

    private static byte[] HttpDnsResponse(byte[] dns)
    {
        var head = System.Text.Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: application/dns-message\r\nContent-Length: {dns.Length}\r\nConnection: close\r\n\r\n");
        return head.Concat(dns).ToArray();
    }

    [Fact]
    public void Ctor_Rejects_An_Empty_Url()
    {
        var handler = new ScriptedHandler([req => ScriptedHandler.Ok([])]);
        Assert.Throws<ArgumentException>(() => new DohClient("", TimeSpan.FromSeconds(1), 0, false, null, handler));
        Assert.Throws<ArgumentException>(() => new DohClient("   ", TimeSpan.FromSeconds(1), 0, false, null, handler));
    }

    [Fact]
    public void UpdateUrl_Rejects_An_Empty_Url()
    {
        var handler = new ScriptedHandler([req => ScriptedHandler.Ok([])]);
        using var client = Client(handler);
        Assert.Throws<ArgumentException>(() => client.UpdateUrl(""));
        Assert.Equal(Url, client.Url); // unchanged
    }
}
