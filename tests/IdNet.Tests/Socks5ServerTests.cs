using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using IdNet.Core.Logging;
using IdNet.Core.Net;

namespace IdNet.Tests;

/// <summary>The Core SOCKS5 server on loopback (<c>allowLoopbackTests: true</c> skips the overlay-source check that
/// production relies on): method negotiation, RFC 1929 login with the failed-auth delay and lockout, the handshake
/// deadline, the device gate, the destination filter (IP literal, DOMAINNAME, IPv4-mapped IPv6), CONNECT-only,
/// global / per-device limits, a real relay to a local echo server and teardown. Options are shrunk to keep it fast.</summary>
public class Socks5ServerTests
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
        public Socks5Server Server = null!;

        public static Harness Start(Socks5Options? options = null, Socks5DestinationFilter? filter = null)
        {
            var h = new Harness();
            h.Server = new Socks5Server(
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

        public async Task<NetworkStream> Authenticated()
        {
            var s = await Open();
            await Greet(s);
            await s.WriteAsync(Login(User, Pass));
            Assert.Equal(new byte[] { 0x01, 0x00 }, await Read(s, 2));
            return s;
        }

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    private static async Task Greet(NetworkStream s)
    {
        await s.WriteAsync(new byte[] { 0x05, 0x02, 0x00, 0x02 });
        Assert.Equal(new byte[] { 0x05, 0x02 }, await Read(s, 2));
    }

    private static byte[] Login(string user, string pass)
    {
        var u = Encoding.UTF8.GetBytes(user);
        var p = Encoding.UTF8.GetBytes(pass);
        return [0x01, (byte)u.Length, .. u, (byte)p.Length, .. p];
    }

    private static byte[] ConnectIp(IPAddress ip, int port, byte cmd = 0x01)
    {
        var addr = ip.GetAddressBytes();
        return [0x05, cmd, 0x00, addr.Length == 4 ? (byte)0x01 : (byte)0x04, .. addr, (byte)(port >> 8), (byte)port];
    }

    private static byte[] ConnectDomain(string host, int port)
    {
        var name = Encoding.ASCII.GetBytes(host);
        return [0x05, 0x01, 0x00, 0x03, (byte)name.Length, .. name, (byte)(port >> 8), (byte)port];
    }

    private static async Task<byte[]> Read(NetworkStream s, int count)
    {
        var buffer = new byte[count];
        using var cts = new CancellationTokenSource(Io);
        await s.ReadExactlyAsync(buffer, cts.Token);
        return buffer;
    }

    /// <summary>The reply header + an IPv4 bound address (10 bytes); returns REP.</summary>
    private static async Task<byte> ReadReply(NetworkStream s)
    {
        var reply = await Read(s, 10);
        Assert.Equal(0x05, reply[0]);
        Assert.Equal(0x01, reply[3]);
        return reply[1];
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

    /// <summary>The handler counts asynchronously after accept — wait for the expected global count deterministically.</summary>
    private static async Task WaitUntilActive(Socks5Server server, int expected)
    {
        using var cts = new CancellationTokenSource(Io);
        while (server.ActiveConnections != expected)
        {
            await Task.Delay(25, cts.Token);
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

    [Fact]
    public async Task Greeting_Without_UserPass_Gets_NoAcceptableMethods_And_Close()
    {
        await using var h = Harness.Start();
        using var s = await h.Open();
        await s.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }); // "no auth" only
        Assert.Equal(new byte[] { 0x05, 0xFF }, await Read(s, 2));
        await AssertClosed(s);
    }

    [Fact]
    public async Task Good_Credentials_Succeed()
    {
        await using var h = Harness.Start();
        using var s = await h.Authenticated();
    }

    [Fact]
    public async Task Bad_Credentials_Get_Failure_After_The_Delay_And_Close()
    {
        await using var h = Harness.Start(Fast with { FailedAuthDelay = TimeSpan.FromMilliseconds(300) });
        using var s = await h.Open();
        await Greet(s);
        var sw = Stopwatch.StartNew();
        await s.WriteAsync(Login(User, "wrong password!"));
        Assert.Equal(new byte[] { 0x01, 0x01 }, await Read(s, 2));
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(250), $"answered after {sw.Elapsed.TotalMilliseconds} ms");
        await AssertClosed(s);
        lock (h.Logs)
        {
            Assert.DoesNotContain(h.Logs, l => l.Message.Contains("wrong password!") || l.Message.Contains(Pass));
        }
    }

    [Fact]
    public async Task Five_Failures_Lock_The_Source_Out()
    {
        await using var h = Harness.Start();
        for (var i = 0; i < 5; i++)
        {
            using var s = await h.Open();
            await Greet(s);
            await s.WriteAsync(Login(User, "guess " + i));
            Assert.Equal(new byte[] { 0x01, 0x01 }, await Read(s, 2));
        }

        using (var locked = await h.Open())
        {
            await locked.WriteAsync(new byte[] { 0x05, 0x01, 0x02 });
            await AssertClosed(locked); // closed immediately — no method reply, even for the right password later
        }

        lock (h.Logs)
        {
            var warn = Assert.Single(h.Logs, l => l.Level == LogLevel.Warn);
            Assert.Contains("locked out", warn.Message);
            Assert.Contains("laptop", warn.Message);
        }
    }

    [Fact]
    public async Task Handshake_Deadline_Closes_A_Silent_Client()
    {
        await using var h = Harness.Start(Fast with { HandshakeTimeout = TimeSpan.FromMilliseconds(300) });
        using var s = await h.Open();
        var sw = Stopwatch.StartNew();
        await AssertClosed(s);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"closed after {sw.Elapsed}");
        Assert.Equal(0, h.Server.ActiveConnections);
    }

    [Fact]
    public async Task Unauthorized_Device_Is_Closed_Before_Auth()
    {
        await using var h = Harness.Start();
        h.Peer = null;
        using var s = await h.Open();
        await s.WriteAsync(new byte[] { 0x05, 0x01, 0x02 });
        await AssertClosed(s); // never sees the 0x05 0x02 method choice
    }

    public static TheoryData<string> DeniedIps => ["127.0.0.1", "10.0.0.1", "100.64.0.9", "::ffff:127.0.0.1", "::1"];

    [Theory]
    [MemberData(nameof(DeniedIps))]
    public async Task Denied_Ip_Destination_Gets_NotAllowed(string ip)
    {
        await using var h = Harness.Start();
        using var s = await h.Authenticated();
        await s.WriteAsync(ConnectIp(IPAddress.Parse(ip), 80));
        Assert.Equal(0x02, await ReadReply(s));
        await AssertClosed(s);
    }

    [Fact]
    public async Task Domain_Resolving_To_Loopback_Gets_NotAllowed()
    {
        await using var h = Harness.Start();
        using var s = await h.Authenticated();
        await s.WriteAsync(ConnectDomain("localhost", 80));
        Assert.Equal(0x02, await ReadReply(s));
    }

    [Fact]
    public async Task Non_Connect_Command_Gets_CommandNotSupported()
    {
        await using var h = Harness.Start();
        using var s = await h.Authenticated();
        await s.WriteAsync(ConnectIp(IPAddress.Parse("1.1.1.1"), 80, cmd: 0x03)); // UDP ASSOCIATE
        Assert.Equal(0x07, await ReadReply(s));
        await AssertClosed(s);
    }

    [Fact]
    public async Task Unknown_Address_Type_Gets_AddressTypeNotSupported()
    {
        await using var h = Harness.Start();
        using var s = await h.Authenticated();
        await s.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x09 });
        Assert.Equal(0x08, await ReadReply(s));
    }

    [Fact]
    public async Task Global_Limit_Closes_The_Overflow_Connection()
    {
        await using var h = Harness.Start(Fast with { MaxConnections = 2 });
        using var a = await h.Open();
        await Greet(a);
        h.Peer = new("dev-b", "phone"); // another device: only the global cap applies
        using var b = await h.Open();
        await Greet(b);

        using var c = await h.Open();
        await c.WriteAsync(new byte[] { 0x05, 0x01, 0x02 });
        await AssertClosed(c);
        Assert.Equal(2, h.Server.ActiveConnections);

        // the existing connections were untouched by the overflow
        await a.WriteAsync(Login(User, Pass));
        Assert.Equal(new byte[] { 0x01, 0x00 }, await Read(a, 2));
    }

    [Fact]
    public async Task Per_Device_Limit_Closes_Only_That_Device()
    {
        await using var h = Harness.Start(Fast with { MaxConnectionsPerDevice = 2 });
        using var a1 = await h.Open();
        await Greet(a1);
        using var a2 = await h.Open();
        await Greet(a2);

        using var a3 = await h.Open();
        await a3.WriteAsync(new byte[] { 0x05, 0x01, 0x02 });
        await AssertClosed(a3);

        h.Peer = new("dev-b", "phone");
        using var b1 = await h.Open();
        await Greet(b1); // another device still gets in

        // the existing connections were untouched by the overflow
        await a1.WriteAsync(Login(User, Pass));
        Assert.Equal(new byte[] { 0x01, 0x00 }, await Read(a1, 2));
    }

    [Fact]
    public async Task Pre_Auth_Flood_Fills_The_Global_Cap_And_Cold_Sockets_Are_Refused()
    {
        // spec #278: sockets that never authenticate consume the global budget AT ACCEPT — before the fix only
        // post-auth traffic was counted, so cold sockets slipped past MaxConnections without bound.
        await using var h = Harness.Start(Fast with { MaxConnections = 4, MaxConnectionsPerDevice = 3 });
        using var a1 = await h.Open();
        await Greet(a1); // a greeted dev-a pair standing in for "the authenticated devices" the cap must never disturb
        using var a2 = await h.Open();
        await Greet(a2);

        h.Peer = new("dev-b", "phone");
        using var f1 = await h.Open(); // never sends a byte — still fills one global slot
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

        // the greeted connections were untouched by the flood — their exchange continues
        await a1.WriteAsync(Login(User, Pass));
        Assert.Equal(new byte[] { 0x01, 0x00 }, await Read(a1, 2));

        // and the flood never entered dev-a's per-device ledger: release one cold dev-b socket and dev-a's
        // third connection (MaxConnectionsPerDevice = 3) gets in and logs in normally
        f1.Dispose();
        await WaitUntilActive(h.Server, 3);
        h.Peer = new("dev-a", "laptop");
        using var a3 = await h.Open();
        await Greet(a3);
        await a3.WriteAsync(Login(User, Pass));
        Assert.Equal(new byte[] { 0x01, 0x00 }, await Read(a3, 2));
    }

    [Fact]
    public async Task Connect_Relays_Both_Ways_With_Half_Close()
    {
        using var echoLife = new CancellationTokenSource();
        var echoPort = StartTcpEchoServer(echoLife.Token);
        await using var h = Harness.Start(filter: Socks5DestinationFilter.ForTests(IPAddress.IsLoopback));
        using var s = await h.Authenticated();
        await s.WriteAsync(ConnectIp(IPAddress.Loopback, echoPort));
        Assert.Equal(0x00, await ReadReply(s));

        var payload = Encoding.ASCII.GetBytes("hello through the mesh proxy");
        await s.WriteAsync(payload);
        Assert.Equal(payload, await Read(s, payload.Length));

        s.Socket.Shutdown(SocketShutdown.Send); // half-close: the echo server sees EOF and closes its side
        await AssertClosed(s);

        lock (h.Logs)
        {
            Assert.Contains(h.Logs, l => l.Level == LogLevel.Info && l.Message.Contains($"connect laptop (127.0.0.1) → 127.0.0.1:{echoPort}"));
        }

        echoLife.Cancel();
    }

    [Fact]
    public async Task Domain_Connect_Uses_The_Validated_Address()
    {
        using var echoLife = new CancellationTokenSource();
        var echoPort = StartTcpEchoServer(echoLife.Token);
        await using var h = Harness.Start(filter: Socks5DestinationFilter.ForTests(ip => ip.Equals(IPAddress.Loopback)));
        using var s = await h.Authenticated();
        await s.WriteAsync(ConnectDomain("localhost", echoPort)); // ::1 stays denied, 127.0.0.1 is allowed
        Assert.Equal(0x00, await ReadReply(s));
        await s.WriteAsync(new byte[] { 42 });
        Assert.Equal(new byte[] { 42 }, await Read(s, 1));
        echoLife.Cancel();
    }

    [Fact]
    public async Task Dispose_Closes_Active_Relays()
    {
        using var echoLife = new CancellationTokenSource();
        var echoPort = StartTcpEchoServer(echoLife.Token);
        var h = Harness.Start(filter: Socks5DestinationFilter.ForTests(IPAddress.IsLoopback));
        using var s = await h.Authenticated();
        await s.WriteAsync(ConnectIp(IPAddress.Loopback, echoPort));
        Assert.Equal(0x00, await ReadReply(s));
        Assert.Equal(1, h.Server.ActiveConnections);

        await h.DisposeAsync();
        await AssertClosed(s);
        lock (h.Logs)
        {
            Assert.Contains(h.Logs, l => l.Message.Contains("stopped listening"));
        }

        echoLife.Cancel();
    }
}
