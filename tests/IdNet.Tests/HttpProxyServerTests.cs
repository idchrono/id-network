using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using IdNet.Core.Logging;
using IdNet.Core.Net;

namespace IdNet.Tests;

/// <summary>The Core HTTP forward proxy on loopback (<c>allowLoopbackTests: true</c>): the free 407 challenge for a
/// missing Proxy-Authorization header (never counted), wrong credentials with delay + lockout, CONNECT tunnels to an
/// echo server, absolute-form forwarding through a capturing upstream that proves stripped headers never leave and the
/// response rides back, origin-form/garbage/oversized-head rejections, destination filtering on both request forms,
/// global / per-device limits, the handshake deadline and teardown. Options are shrunk to keep it fast.</summary>
public class HttpProxyServerTests
{
    private const string User = "proxy-user";
    private const string Pass = "correct horse battery";
    private static readonly TimeSpan Io = TimeSpan.FromSeconds(5);

    private static readonly Socks5Options Fast = new()
    {
        HandshakeTimeout = TimeSpan.FromSeconds(5),
        ConnectTimeout = TimeSpan.FromSeconds(2),
        FailedAuthDelay = TimeSpan.FromMilliseconds(20),
        LockoutWindow = TimeSpan.FromSeconds(30),
        LockoutDuration = TimeSpan.FromSeconds(30),
    };

    private sealed class Harness : IAsyncDisposable
    {
        public readonly List<(LogLevel Level, string Message)> Logs = [];
        public Socks5Peer? Peer = new("dev-a", "laptop");
        public HttpProxyServer Server = null!;

        public static Harness Start(Socks5Options? options = null, Socks5DestinationFilter? filter = null)
        {
            var h = new Harness();
            h.Server = new HttpProxyServer(
                new IPEndPoint(IPAddress.Loopback, 0),
                options ?? Fast,
                _ => h.Peer,
                (u, p) => ValueTask.FromResult(u == User && p == Pass),
                filter ?? new Socks5DestinationFilter(),
                (level, message) => { lock (h.Logs) { h.Logs.Add((level, message)); } },
                allowLoopbackTests: true);
            return h;
        }

        public async Task<NetworkStream> Open()
        {
            var client = new TcpClient();
            await client.ConnectAsync(Server.LocalEndPoint);
            return client.GetStream(); // the stream owns nothing; tests dispose via the stream's socket
        }

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    private static string BasicCreds(string user, string pass) => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));

    /// <summary>One request as bytes: the lines joined by CRLF plus the head terminator.</summary>
    private static byte[] Request(params string[] lines) => Encoding.Latin1.GetBytes(string.Join("\r\n", lines) + "\r\n\r\n");

    private static byte[] ConnectRequest(string authority, bool auth = true) =>
        Request($"CONNECT {authority} HTTP/1.1", $"Host: {authority}", auth ? $"Proxy-Authorization: Basic {BasicCreds(User, Pass)}" : "X-None: 1");

    /// <summary>Reads bytes until CRLFCRLF (the terminator included) — enough for status lines and small heads.</summary>
    private static async Task<string> ReadHead(NetworkStream s)
    {
        var ms = new MemoryStream();
        var buffer = new byte[512];
        while (true)
        {
            using var cts = new CancellationTokenSource(Io);
            var n = await s.ReadAsync(buffer, cts.Token);
            if (n == 0)
            {
                throw new EndOfStreamException("closed before a full head");
            }

            ms.Write(buffer, 0, n);
            if (Encoding.Latin1.GetString(ms.ToArray()).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                return Encoding.Latin1.GetString(ms.ToArray());
            }
        }
    }

    /// <summary>The server closed the connection: EOF, or a reset when our unread bytes were discarded.</summary>
    private static async Task AssertClosed(NetworkStream s)
    {
        using var cts = new CancellationTokenSource(Io);
        try
        {
            var buffer = new byte[16];
            Assert.Equal(0, await s.ReadAsync(buffer, cts.Token));
        }
        catch (IOException) { /* reset — closed as well */ }
    }

    private static async Task WaitUntilActive(HttpProxyServer server, int expected)
    {
        using var cts = new CancellationTokenSource(Io);
        while (server.ActiveConnections != expected)
        {
            await Task.Delay(25, cts.Token); // the handler counts asynchronously after accept — wait for it deterministically
        }
    }

    private static int StartTcpEchoServer(CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ct.Register(listener.Stop);
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        var buffer = new byte[4096];
                        while (true)
                        {
                            var read = await stream.ReadAsync(buffer);
                            if (read == 0)
                            {
                                break;
                            }

                            await stream.WriteAsync(buffer.AsMemory(0, read));
                        }

                        client.Client.Shutdown(SocketShutdown.Send); // echo our half-close back
                    }
                });
            }
        });
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>A one-shot upstream: captures the head it receives, answers 204 and closes. The captured text proves what
    /// actually crossed the proxy.</summary>
    private static int StartCapturingUpstream(TaskCompletionSource<string> capture, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ct.Register(listener.Stop);
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                capture.TrySetResult(await ReadHead(client.GetStream()));
                var response = Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await client.GetStream().WriteAsync(response, CancellationToken.None);
            }
            catch (Exception ex)
            {
                capture.TrySetException(ex);
            }
        });
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task Missing_Auth_Header_Gets_Free_407_Challenge_Not_Counted_Toward_Lockout()
    {
        await using var h = Harness.Start();
        for (var i = 0; i < 6; i++) // six unauthenticated probes — the challenge is free, so no lockout may follow
        {
            using var s = await h.Open();
            await s.WriteAsync(ConnectRequest("example.invalid:443", auth: false));
            var head = await ReadHead(s);
            Assert.StartsWith("HTTP/1.1 407 ", head, StringComparison.Ordinal);
            Assert.Contains("Proxy-Authenticate: Basic", head, StringComparison.OrdinalIgnoreCase);
        }

        using (var stillOpen = await h.Open()) // and a wrong credential is STILL answered with its own challenge — not locked out
        {
            await stillOpen.WriteAsync(Request("CONNECT example.invalid:443 HTTP/1.1", "Proxy-Authorization: Basic " + BasicCreds(User, "guess")));
            Assert.StartsWith("HTTP/1.1 407 ", await ReadHead(stillOpen), StringComparison.Ordinal);
        }

        lock (h.Logs)
        {
            Assert.DoesNotContain(h.Logs, l => l.Level == LogLevel.Warn && l.Message.Contains("locked out"));
        }
    }

    [Fact]
    public async Task Bad_Credentials_Get_407_After_The_Delay_And_Close()
    {
        await using var h = Harness.Start(Fast with { FailedAuthDelay = TimeSpan.FromMilliseconds(300) });
        using var s = await h.Open();
        var sw = Stopwatch.StartNew();
        await s.WriteAsync(Request("CONNECT example.invalid:443 HTTP/1.1", "Proxy-Authorization: Basic " + BasicCreds(User, "wrong password!")));
        Assert.StartsWith("HTTP/1.1 407 ", await ReadHead(s), StringComparison.Ordinal);
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(250), $"answered after {sw.Elapsed.TotalMilliseconds} ms");
        await AssertClosed(s);
        lock (h.Logs)
        {
            Assert.DoesNotContain(h.Logs, l => l.Message.Contains("wrong password!") || l.Message.Contains(Pass));
        }
    }

    [Fact]
    public async Task Five_Bad_Logins_Lock_The_Source_Out()
    {
        await using var h = Harness.Start();
        for (var i = 0; i < 5; i++)
        {
            using var s = await h.Open();
            await s.WriteAsync(Request("CONNECT example.invalid:443 HTTP/1.1", "Proxy-Authorization: Basic " + BasicCreds(User, "guess " + i)));
            Assert.StartsWith("HTTP/1.1 407 ", await ReadHead(s), StringComparison.Ordinal);
        }

        using (var locked = await h.Open()) // closed immediately — no response at all, even with the right credentials
        {
            await locked.WriteAsync(ConnectRequest("example.invalid:443"));
            await AssertClosed(locked);
        }

        lock (h.Logs)
        {
            var warn = Assert.Single(h.Logs, l => l.Level == LogLevel.Warn);
            Assert.Contains("locked out", warn.Message);
            Assert.Contains("laptop", warn.Message);
        }
    }

    [Fact]
    public async Task Connect_Tunnel_Roundtrips_With_Half_Close()
    {
        using var echoLife = new CancellationTokenSource();
        var echoPort = StartTcpEchoServer(echoLife.Token);
        await using var h = Harness.Start(filter: Socks5DestinationFilter.ForTests(IPAddress.IsLoopback));
        using var s = await h.Open();
        await s.WriteAsync(ConnectRequest($"127.0.0.1:{echoPort}"));
        Assert.StartsWith("HTTP/1.1 200 ", await ReadHead(s), StringComparison.Ordinal);

        var payload = Encoding.ASCII.GetBytes("hello through the http proxy");
        await s.WriteAsync(payload);
        using (var cts = new CancellationTokenSource(Io))
        {
            var echo = new byte[payload.Length];
            await s.ReadExactlyAsync(echo, cts.Token);
            Assert.Equal(payload, echo);

            s.Socket.Shutdown(SocketShutdown.Send); // half-close: the echo server sees EOF and closes its side
            await AssertClosed(s);
        }

        lock (h.Logs)
        {
            Assert.Contains(h.Logs, l => l.Level == LogLevel.Info && l.Message.Contains($"connect laptop (127.0.0.1) → 127.0.0.1:{echoPort}"));
        }

        echoLife.Cancel();
    }

    [Fact]
    public async Task Absolute_Get_Forwards_Stripped_Head_And_Returns_Response()
    {
        var capture = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var upstreamLife = new CancellationTokenSource(Io);
        var port = StartCapturingUpstream(capture, upstreamLife.Token);
        await using var h = Harness.Start(filter: Socks5DestinationFilter.ForTests(IPAddress.IsLoopback));

        using var s = await h.Open();
        await s.WriteAsync(Request(
            $"GET http://127.0.0.1:{port}/path HTTP/1.1",
            "Host: 127.0.0.1", // the end-to-end Host header stays; browsers send it and upstreams expect it
            $"Proxy-Authorization: Basic {BasicCreds(User, Pass)}",
            "Connection: keep-alive",
            "X-Kept: yes"));

        var forwarded = await capture.Task.WaitAsync(Io); // what the proxy actually sent upstream — one line at a time below
        Assert.StartsWith($"GET http://127.0.0.1:{port}/path HTTP/1.1\r\n", forwarded, StringComparison.Ordinal);
        foreach (var line in forwarded.Split("\r\n")[1..])
        {
            var name = line[..Math.Max(line.IndexOf(':'), 0)];
            Assert.False(name.Equals("proxy-authorization", StringComparison.OrdinalIgnoreCase) || name.Equals("connection", StringComparison.OrdinalIgnoreCase), $"hop-by-hop header leaked: {line}");
        }

        Assert.Contains("Host: 127.0.0.1", forwarded, StringComparison.Ordinal); // end-to-end headers survive verbatim
        Assert.Contains("X-Kept: yes", forwarded, StringComparison.Ordinal);

        var response = await ReadHead(s); // the upstream's answer rides back through the relay untouched
        Assert.StartsWith("HTTP/1.1 204 ", response, StringComparison.Ordinal);
    }

    /// <summary>A one-shot upstream that answers with a real <c>Transfer-Encoding: chunked</c> response (three chunks +
    /// terminator), captures the forwarded request head, and closes — the round-trip the #279 audit demanded: response
    /// framing must ride the proxy pipe untouched, since the strip list is a request-head mechanism only.</summary>
    private static int StartChunkingUpstream(TaskCompletionSource<string> capture, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ct.Register(listener.Stop);
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                capture.TrySetResult(await ReadHead(client.GetStream()));
                var response = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n7\r\nMozilla\r\n9\r\nDeveloper\r\n7\r\nNetwork\r\n0\r\n\r\n");
                await client.GetStream().WriteAsync(response, CancellationToken.None);
                client.Client.Shutdown(SocketShutdown.Send);
            }
            catch (Exception ex)
            {
                capture.TrySetException(ex);
            }
        });
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task Chunked_Response_Rides_Back_Frame_For_Frame_Untouched() // #279 audit: response direction is NOT header-stripped
    {
        var capture = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var upstreamLife = new CancellationTokenSource(Io);
        var port = StartChunkingUpstream(capture, upstreamLife.Token);
        await using var h = Harness.Start(filter: Socks5DestinationFilter.ForTests(IPAddress.IsLoopback));

        using var s = await h.Open();
        await s.WriteAsync(Request(
            $"GET http://127.0.0.1:{port}/big HTTP/1.1",
            "Host: 127.0.0.1",
            $"Proxy-Authorization: Basic {BasicCreds(User, Pass)}"));

        var ms = new MemoryStream(); // the relay copies raw bytes — read to EOF, whatever split the frames arrived in
        var buffer = new byte[1024];
        using (var life = new CancellationTokenSource(Io))
        {
            while (true)
            {
                var n = await s.ReadAsync(buffer, life.Token);
                if (n == 0)
                {
                    break;
                }

                ms.Write(buffer, 0, n);
            }
        }

        Assert.Equal( // the upstream wrote it, the client must read it — every chunk marker and byte, byte-exact
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n7\r\nMozilla\r\n9\r\nDeveloper\r\n7\r\nNetwork\r\n0\r\n\r\n",
            Encoding.Latin1.GetString(ms.ToArray()));
        await capture.Task.WaitAsync(Io); // and the request direction behaved as documented: forwarded, credentials stripped
    }

    /// <summary>Like <see cref="StartCapturingUpstream"/> but keeps draining until the upstream goes quiet, so a head split
    /// across segments still captures its full pipelined body — the #279 chunked-request test needs the bytes, not just
    /// the head. Answers 204 and closes.</summary>
    private static int StartCapturingUpstreamRaw(TaskCompletionSource<string> capture, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ct.Register(listener.Stop);
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                var stream = client.GetStream();
                var ms = new MemoryStream();
                var buffer = new byte[4096];
                while (true)
                {
                    int n;
                    try
                    {
                        using var quiet = new CancellationTokenSource(250); // 250 ms of quiet means the client sent everything it had
                        n = await stream.ReadAsync(buffer, quiet.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break; // quiet — the head (and body) are in ms
                    }

                    if (n == 0)
                    {
                        break;
                    }

                    ms.Write(buffer, 0, n);
                }

                capture.TrySetResult(Encoding.Latin1.GetString(ms.ToArray()));
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), CancellationToken.None);
            }
            catch (Exception ex)
            {
                capture.TrySetException(ex);
            }
        });
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task Chunked_Request_Body_Reaches_Upstream_Byte_Exact_With_Its_Coding_Header_Stripped() // #279 audit: request direction — body never dropped, TE stripped, one head parsed per connection
    {
        var capture = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var upstreamLife = new CancellationTokenSource(Io);
        var port = StartCapturingUpstreamRaw(capture, upstreamLife.Token);
        await using var h = Harness.Start(filter: Socks5DestinationFilter.ForTests(IPAddress.IsLoopback));

        using var s = await h.Open();
        var head = Encoding.Latin1.GetBytes(string.Join("\r\n",
            $"POST http://127.0.0.1:{port}/upload HTTP/1.1",
            "Host: 127.0.0.1",
            $"Proxy-Authorization: Basic {BasicCreds(User, Pass)}",
            "Transfer-Encoding: chunked") + "\r\n\r\n");
        var body = Encoding.Latin1.GetBytes("5\r\nhello\r\n0\r\n\r\n");
        byte[] full = [.. head, .. body];
        await s.WriteAsync(full); // one packet: head + pipelined body — exactly what the proxy buffers together

        var forwarded = await capture.Task.WaitAsync(Io); // ReadHead keeps bytes past the terminator too
        Assert.DoesNotContain("Transfer-Encoding", forwarded, StringComparison.Ordinal); // the strip list applies here…
        Assert.EndsWith("5\r\nhello\r\n0\r\n\r\n", forwarded, StringComparison.Ordinal); // …but the body bytes ride on untouched
    }

    [Fact]
    public async Task Origin_Form_Gets_400()
    {
        await using var h = Harness.Start();
        using var s = await h.Open(); // no credentials needed — the request line itself is not forwardable here
        await s.WriteAsync(Request("GET /path HTTP/1.1", "Host: example.invalid"));
        Assert.StartsWith("HTTP/1.1 400 ", await ReadHead(s), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Denied_Ip_Destination_Gets_403_On_Both_Forms()
    {
        await using var h = Harness.Start(); // the default policy filter: loopback and RFC1918 are denied
        using (var s = await h.Open())
        {
            await s.WriteAsync(ConnectRequest("127.0.0.1:80"));
            Assert.StartsWith("HTTP/1.1 403 ", await ReadHead(s), StringComparison.Ordinal);
        }

        using (var g = await h.Open())
        {
            await g.WriteAsync(Request($"GET http://10.0.0.1/x HTTP/1.1", $"Proxy-Authorization: Basic {BasicCreds(User, Pass)}"));
            Assert.StartsWith("HTTP/1.1 403 ", await ReadHead(g), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Oversized_Head_Gets_431()
    {
        await using var h = Harness.Start();
        using var s = await h.Open();
        await s.WriteAsync(Request("GET http://example.invalid/ HTTP/1.1", "X-Big: " + new string('a', HttpProxyServer.MaxHeadBytes))); // one header over the cap
        Assert.StartsWith("HTTP/1.1 431 ", await ReadHead(s), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Global_Limit_Closes_The_Overflow_Connection()
    {
        await using var h = Harness.Start(Fast with { MaxConnections = 2 });
        const string partial = "GET http://example.invalid/ HTTP/1.1\r\nHost: x\r\n"; // head never terminated — the connection stays in handshake, counted

        using var a = await h.Open();
        await a.WriteAsync(Encoding.ASCII.GetBytes(partial));
        h.Peer = new("dev-b", "phone"); // another device: only the global cap applies
        using var b = await h.Open();
        await b.WriteAsync(Encoding.ASCII.GetBytes(partial));

        await WaitUntilActive(h.Server, 2);
        using var c = await h.Open();
        await AssertClosed(c); // over the cap — closed without a byte of response
        Assert.Equal(2, h.Server.ActiveConnections);
    }

    [Fact]
    public async Task Per_Device_Limit_Closes_Only_That_Device()
    {
        await using var h = Harness.Start(Fast with { MaxConnectionsPerDevice = 2 });
        const string partial = "GET http://example.invalid/ HTTP/1.1\r\nHost: x\r\n";

        using var a1 = await h.Open();
        await a1.WriteAsync(Encoding.ASCII.GetBytes(partial));
        using var a2 = await h.Open();
        await a2.WriteAsync(Encoding.ASCII.GetBytes(partial));
        await WaitUntilActive(h.Server, 2);

        using var a3 = await h.Open(); // the third from dev-a is out — and only dev-a's are
        await AssertClosed(a3);

        h.Peer = new("dev-b", "phone");
        using var b1 = await h.Open();
        await b1.WriteAsync(Encoding.ASCII.GetBytes(partial)); // another device still gets in (no close)
    }

    [Fact]
    public async Task Pre_Auth_Flood_Fills_The_Global_Cap_And_Cold_Sockets_Are_Refused()
    {
        // spec #278: sockets that never complete a request head consume the global budget AT ACCEPT — before the
        // fix only post-auth traffic was counted, so cold sockets slipped past MaxConnections without bound.
        await using var h = Harness.Start(Fast with { MaxConnections = 4, MaxConnectionsPerDevice = 3 });
        const string partial = "GET http://example.invalid/ HTTP/1.1\r\nHost: x\r\n"; // head never terminated — the connection stays in handshake, counted
        using var a1 = await h.Open();
        await a1.WriteAsync(Encoding.ASCII.GetBytes(partial));
        using var a2 = await h.Open();
        await a2.WriteAsync(Encoding.ASCII.GetBytes(partial));

        h.Peer = new("dev-b", "phone");
        using var f1 = await h.Open(); // fully cold — not one byte sent
        using var f2 = await h.Open();
        await WaitUntilActive(h.Server, 4);

        using var f3 = await h.Open();
        await AssertClosed(f3); // cap reached (a1+a2+f1+f2 = 4): further sockets die at accept
        using var f4 = await h.Open();
        await AssertClosed(f4);

        var warn = 0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2); // the refusal is logged right after the dispose — give the loop a moment
        while (true)
        {
            lock (h.Logs)
            {
                warn = h.Logs.Count(l => l.Level == LogLevel.Warn && l.Message.Contains("refused a new connection"));
            }

            if (warn == 2 || DateTime.UtcNow > deadline)
            {
                break;
            }

            await Task.Delay(25);
        }

        Assert.Equal(2, warn); // exactly one warn line per refusal

        // the in-handshake connections were untouched by the flood — terminate a1's pending head, it is served
        await a1.WriteAsync(Encoding.ASCII.GetBytes("\r\n"));
        Assert.StartsWith("HTTP/1.1 ", await ReadHead(a1), StringComparison.Ordinal); // answered (example.invalid → an error status) — refusing new sockets never cancels established ones

        // and the flood never entered dev-a's per-device ledger: release one cold dev-b socket and dev-a's
        // third connection (MaxConnectionsPerDevice = 3) gets in and is served
        f1.Dispose();
        await WaitUntilActive(h.Server, 3);
        h.Peer = new("dev-a", "laptop");
        using var a3 = await h.Open();
        await a3.WriteAsync(Request("GET http://example.invalid/ HTTP/1.1", "Host: x"));
        Assert.StartsWith("HTTP/1.1 ", await ReadHead(a3), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Handshake_Deadline_Closes_A_Silent_Client()
    {
        await using var h = Harness.Start(Fast with { HandshakeTimeout = TimeSpan.FromMilliseconds(300) });
        using var s = await h.Open();
        var sw = Stopwatch.StartNew();
        await AssertClosed(s); // sent nothing at all — closed once the head deadline passed
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"closed after {sw.Elapsed}");

        await WaitUntilActive(h.Server, 0);
    }

    [Fact]
    public async Task Unauthorized_Device_Is_Closed_Before_Any_Response()
    {
        await using var h = Harness.Start();
        h.Peer = null;
        using var s = await h.Open();
        await s.WriteAsync(ConnectRequest("example.invalid:443")); // even a perfect request gets nothing — the gate is before parsing
        await AssertClosed(s);
    }

    [Fact]
    public async Task Dispose_Closes_Active_Relays()
    {
        using var echoLife = new CancellationTokenSource();
        var echoPort = StartTcpEchoServer(echoLife.Token);
        var h = Harness.Start(filter: Socks5DestinationFilter.ForTests(IPAddress.IsLoopback));
        using var s = await h.Open();
        await s.WriteAsync(ConnectRequest($"127.0.0.1:{echoPort}"));
        Assert.StartsWith("HTTP/1.1 200 ", await ReadHead(s), StringComparison.Ordinal);

        await WaitUntilActive(h.Server, 1); // the relay is live before teardown begins
        await h.DisposeAsync();
        await AssertClosed(s);
        lock (h.Logs)
        {
            Assert.Contains(h.Logs, l => l.Message.Contains("stopped listening"));
        }

        echoLife.Cancel();
    }
}
