using System.Net;
using System.Net.Sockets;
using System.Text;
using IdNet.Core;
using IdNet.Desktop;
using Xunit;

namespace IdNet.Tests;

/// <summary>The desktop proxy-mode SOCKS5 proxy, tested over real localhost sockets WITHOUT root: SO_MARK is
/// best-effort (the kernel refuses it without CAP_NET_ADMIN), so the proxy's target sockets route normally and
/// plain loopback targets answer. What is verified here is the protocol surface — handshake, CONNECT pipelining,
/// UDP ASSOCIATE framing, error replies, and DNS-through-the-tunnel (a fake resolver standing in for the mesh's
/// exit-routed resolvers). The mark itself is kernel-side and covered by the routing-command tests.</summary>
public class SocksProxyTests : IAsyncLifetime
{
    private Socks5Proxy _proxy = null!;
    private readonly List<object> _disposables = [];

    public async Task InitializeAsync()
    {
        _proxy = new Socks5Proxy(IPAddress.Loopback, 0, [], stealth: false, _ => { });
        _proxy.Start();
        await Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _proxy.DisposeAsync();
        foreach (var d in _disposables)
        {
            try { (d as IDisposable)?.Dispose(); } catch { /* test cleanup */ }
        }
    }

    // ---- targets ---------------------------------------------------------------------------

    private TcpEchoServer TcpEcho()
    {
        var s = new TcpEchoServer();
        _disposables.Add(s);
        return s;
    }

    private UdpEchoServer UdpEcho()
    {
        var s = new UdpEchoServer();
        _disposables.Add(s);
        return s;
    }

    private FakeResolver Resolver(params (string Name, IPAddress Ip)[] answers)
    {
        var r = new FakeResolver(answers.ToDictionary(a => a.Name, a => a.Ip));
        _disposables.Add(r);
        return r;
    }

    private static int FreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint)!.Port;
        l.Stop();
        return p;
    }

    // ---- tests -----------------------------------------------------------------------------

    [Fact]
    public async Task Connect_Pipes_Bytes_Both_Directions()
    {
        var echo = TcpEcho();
        using var client = await SocksClient.ConnectAsync(_proxy.Port);
        Assert.Equal(0x00, await client.RequestAsync(cmd: 0x01, host: "127.0.0.1", port: echo.Port));

        await client.Stream.WriteAsync(Encoding.UTF8.GetBytes("hello-over-the-mesh"));
        Assert.Equal("hello-over-the-mesh", Encoding.UTF8.GetString(await ReadExactAsync(client.Stream, 19)));

        // and back the other way: the echo server writes, the client reads
        await client.Stream.WriteAsync(Encoding.UTF8.GetBytes("again"));
        Assert.Equal("again", Encoding.UTF8.GetString(await ReadExactAsync(client.Stream, 5)));
    }

    [Fact]
    public async Task Connect_With_A_Domain_Target_Resolves_And_Connects()
    {
        var echo = TcpEcho();
        using var client = await SocksClient.ConnectAsync(_proxy.Port);
        Assert.Equal(0x00, await client.RequestAsync(cmd: 0x01, host: "localhost", port: echo.Port));
        await client.Stream.WriteAsync(Encoding.UTF8.GetBytes("by-name"));
        Assert.Equal("by-name", Encoding.UTF8.GetString(await ReadExactAsync(client.Stream, 7)));
    }

    [Fact]
    public async Task Connect_To_A_Closed_Port_Replies_Refused()
    {
        using var client = await SocksClient.ConnectAsync(_proxy.Port);
        Assert.Equal(0x05, await client.RequestAsync(cmd: 0x01, host: "127.0.0.1", port: FreeTcpPort())); // connection refused
    }

    [Fact]
    public async Task Connect_To_An_Unresolvable_Domain_Replies_Host_Unreachable()
    {
        using var client = await SocksClient.ConnectAsync(_proxy.Port);
        Assert.Equal(0x04, await client.RequestAsync(cmd: 0x01, host: "no-such-host-idnet.invalid", port: 80));
    }

    [Fact]
    public async Task Bind_Command_Is_Rejected()
    {
        using var client = await SocksClient.ConnectAsync(_proxy.Port);
        Assert.Equal(0x07, await client.RequestAsync(cmd: 0x02, host: "127.0.0.1", port: 0)); // command not supported
    }

    [Fact]
    public async Task UdpAssociate_Relays_Datagrams_Through_The_Proxy()
    {
        var echo = UdpEcho();
        using var control = await SocksClient.ConnectAsync(_proxy.Port);
        Assert.Equal(0x00, await control.RequestAsync(cmd: 0x04, host: "0.0.0.0", port: 0));
        var (relayHost, relayPort) = control.ReadBoundAddress();

        using var udp = new UdpClient();
        udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        // SOCKS UDP frame: VER=0 RSV=0 ATYP=1 ADDR PORT, then the payload.
        var frame = new List<byte> { 0x00, 0x00, 0x01 };
        frame.AddRange(IPAddress.Parse("127.0.0.1").GetAddressBytes());
        frame.Add((byte)(echo.Port >> 8));
        frame.Add((byte)echo.Port);
        var payload = Encoding.UTF8.GetBytes("udp-over-the-mesh");
        frame.AddRange(payload);
        await udp.SendAsync(frame.ToArray(), new IPEndPoint(relayHost, relayPort));

        var got = await udp.ReceiveAsync();
        Assert.Equal(0x00, got.Buffer[0]);
        Assert.Equal(0x00, got.Buffer[1]);
        Assert.Equal(0x00, got.Buffer[2]); // CODE=success
        Assert.Equal(0x01, got.Buffer[3]); // ATYP=IPv4
        var clientAddr = new IPAddress(got.Buffer.AsSpan(4, 4));
        var clientPort = (got.Buffer[8] << 8) | got.Buffer[9];
        Assert.Equal(IPAddress.Loopback, clientAddr);
        Assert.True(clientPort > 0, "the reply must name the client's own UDP endpoint");
        Assert.Equal(payload, got.Buffer.AsSpan(10).ToArray()); // the echo came back intact
    }

    [Fact]
    public async Task Domain_Resolution_Goes_To_The_Tunnel_Resolvers_First()
    {
        var echo = TcpEcho();
        var resolver = Resolver(("tunnel.example", IPAddress.Loopback));
        var proxy = new Socks5Proxy(IPAddress.Loopback, 0, [new IPEndPoint(IPAddress.Loopback, resolver.Port)], stealth: false, _ => { });
        _disposables.Add(proxy);
        proxy.Start();

        using var client = await SocksClient.ConnectAsync(proxy.Port);
        Assert.Equal(0x00, await client.RequestAsync(cmd: 0x01, host: "tunnel.example", port: echo.Port));

        await client.Stream.WriteAsync(Encoding.UTF8.GetBytes("resolved-in-tunnel"));
        Assert.Equal("resolved-in-tunnel", Encoding.UTF8.GetString(await ReadExactAsync(client.Stream, 18)));

        await WaitUntilAsync(() => resolver.Queries.Contains("tunnel.example")); // the query hit the (mesh-side) resolver, not the local one
    }

    [Fact]
    public async Task Tunnel_Dns_Falls_Back_To_Local_When_The_Tunnel_Has_No_Answer()
    {
        var echo = TcpEcho();
        var resolver = Resolver(); // answers nothing (NXDOMAIN for everything)
        var proxy = new Socks5Proxy(IPAddress.Loopback, 0, [new IPEndPoint(IPAddress.Loopback, resolver.Port)], stealth: false, _ => { });
        _disposables.Add(proxy);
        proxy.Start();

        using var client = await SocksClient.ConnectAsync(proxy.Port);
        Assert.Equal(0x00, await client.RequestAsync(cmd: 0x01, host: "localhost", port: echo.Port)); // the local resolver still answers
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met in time");
            await Task.Delay(20);
        }
    }

    /// <summary>Reads exactly <paramref name="count"/> bytes from the echoed stream (loopback: a small write is one segment).</summary>
    private static async Task<byte[]> ReadExactAsync(NetworkStream s, int count)
    {
        var buf = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = await s.ReadAsync(buf.AsMemory(read, count - read));
            if (n == 0) throw new IOException("stream closed early");
            read += n;
        }
        return buf;
    }

    // ---- test doubles -----------------------------------------------------------------------

    /// <summary>A minimal SOCKS5 client: the no-auth greeting plus one request; on success the stream IS the
    /// data channel (CONNECT) or the control channel (UDP ASSOCIATE).</summary>
    private sealed class SocksClient : IDisposable
    {
        private readonly TcpClient _tcp;
        public NetworkStream Stream { get; }

        private SocksClient(TcpClient tcp)
        {
            _tcp = tcp;
            Stream = tcp.GetStream();
        }

        public static async Task<SocksClient> ConnectAsync(int port)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            return new SocksClient(tcp);
        }

        private byte[] _lastReply = [];

        /// <summary>Greeting + one request; returns the reply code (0 = success).</summary>
        public async Task<byte> RequestAsync(byte cmd, string host, int port)
        {
            await Stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }); // VER NMETHODS=1 METHODS=no-auth
            var method = new byte[2];
            await ReadExactAsync(method);
            Assert.Equal(0x05, method[0]);
            Assert.Equal(0x00, method[1]); // the proxy must offer "no authentication"

            var req = new List<byte> { 0x05, cmd, 0x00 };
            if (IPAddress.TryParse(host, out var ip))
            {
                req.Add(0x01);
                req.AddRange(ip.GetAddressBytes());
            }
            else
            {
                var name = Encoding.UTF8.GetBytes(host);
                req.Add(0x03);
                req.Add((byte)name.Length);
                req.AddRange(name);
            }
            req.Add((byte)(port >> 8));
            req.Add((byte)port);
            await Stream.WriteAsync(req.ToArray());

            var reply = new byte[10];
            await ReadExactAsync(reply);
            Assert.Equal(0x05, reply[0]);
            _lastReply = reply;
            return reply[1];
        }

        /// <summary>The BND.ADDR/BND.PORT of the UDP-ASSOCIATE reply (where framed datagrams must be sent).</summary>
        public (IPAddress Host, int Port) ReadBoundAddress()
        {
            Assert.Equal(0x01, _lastReply[3]); // ATYP=IPv4
            var host = new IPAddress(_lastReply.AsSpan(4, 4));
            return (host, (_lastReply[8] << 8) | _lastReply[9]);
        }

        private async Task ReadExactAsync(byte[] buf)
        {
            var read = 0;
            while (read < buf.Length)
            {
                var n = await Stream.ReadAsync(buf.AsMemory(read, buf.Length - read));
                if (n == 0) throw new IOException("proxy closed the connection");
                read += n;
            }
        }

        public void Dispose() => _tcp.Dispose();
    }

    private sealed class TcpEchoServer : IDisposable
    {
        private readonly TcpListener _listener;
        public int Port { get; }

        public TcpEchoServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint)!.Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                Socket s;
                try { s = await _listener.AcceptSocketAsync(); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (s)
                    {
                        var buf = new byte[4096];
                        while (true)
                        {
                            int n;
                            try { n = await s.ReceiveAsync(buf.AsMemory(), SocketFlags.None); }
                            catch { break; }
                            if (n == 0) break;
                            await s.SendAsync(buf.AsMemory(0, n), SocketFlags.None);
                        }
                    }
                });
            }
        }

        public void Dispose() => _listener.Stop();
    }

    private sealed class UdpEchoServer : IDisposable
    {
        private readonly UdpClient _udp;
        public int Port { get; }

        public UdpEchoServer()
        {
            _udp = new UdpClient(0);
            Port = (_udp.Client.LocalEndPoint as IPEndPoint)!.Port;
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (true)
            {
                UdpReceiveResult r;
                try { r = await _udp.ReceiveAsync(); }
                catch { break; }
                try { await _udp.SendAsync(r.Buffer, r.RemoteEndPoint); }
                catch { /* peer gone */ }
            }
        }

        public void Dispose() => _udp.Dispose();
    }

    /// <summary>A stand-in for the mesh's resolvers: answers A-queries from a fixed table (everything else NXDOMAIN),
    /// recording every query name so tests can prove resolution took the tunnel path.</summary>
    private sealed class FakeResolver : IDisposable
    {
        private readonly UdpClient _udp;
        private readonly Dictionary<string, IPAddress> _answers;
        private readonly List<string> _queries = new();

        public int Port { get; }
        public IReadOnlyList<string> Queries { get { lock (_queries) return [.. _queries]; } }

        public FakeResolver(Dictionary<string, IPAddress> answers)
        {
            _answers = answers;
            _udp = new UdpClient(0);
            Port = (_udp.Client.LocalEndPoint as IPEndPoint)!.Port;
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (true)
            {
                UdpReceiveResult r;
                try { r = await _udp.ReceiveAsync(); }
                catch { break; }
                if (!DnsWire.TryParseQuery(r.Buffer, out var id, out var name, out var qtype, out var rd)) continue;
                lock (_queries) _queries.Add(name);
                byte[] reply;
                if (qtype == DnsWire.TypeA && _answers.TryGetValue(name, out var ip))
                    reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 60, ip);
                else
                    reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNxDomain, rd, 0, null);
                try { await _udp.SendAsync(reply, r.RemoteEndPoint); }
                catch { /* peer gone */ }
            }
        }

        public void Dispose() => _udp.Dispose();
    }
}

/// <summary>The proxy-mode kernel routing (SO_MARK fwmark rules) — asserted as exact <c>ip</c> command strings,
/// the same way the macOS builders are tested, since installing rules needs CAP_NET_ADMIN.</summary>
public class ProxyRoutingCommandsTests
{
    [Fact]
    public void Setup_Routes_Only_The_Proxy_Mark_Into_The_Tunnel_Table()
    {
        var cmds = NetConfig.ProxyRoutingCommands("idnet0", ["192.168.1.1/32", "10.0.0.0/8"]);
        Assert.Equal(new[]
        {
            "route replace 100.64.0.0/16 dev idnet0 table 200",
            "route replace default dev idnet0 table 200",
            $"rule add fwmark {Rt.ProxyMark:x} to 192.168.1.1/32 priority {Rt.PrioProxyBypass} lookup main",
            $"rule add fwmark {Rt.ProxyMark:x} to 10.0.0.0/8 priority {Rt.PrioProxyBypass} lookup main",
            $"rule add fwmark {Rt.ProxyMark:x} priority {Rt.PrioProxy} lookup {Rt.Table}",
        }, cmds);
        // The contract: NO catch-all rule — only marked sockets leave the main table.
        Assert.DoesNotContain(cmds, c => c.StartsWith("rule add priority "));
    }

    [Fact]
    public void Setup_Without_Bypass_Skips_The_Main_Table_Rules()
    {
        var cmds = NetConfig.ProxyRoutingCommands("idnet0");
        Assert.Equal(3, cmds.Count);
    }

    [Fact]
    public void Teardown_Mirrors_The_Setup_And_Flushes_The_Shared_Table()
    {
        var cmds = NetConfig.TeardownProxyRoutingCommands(["192.168.1.1/32"]);
        Assert.Equal(new[]
        {
            $"rule del fwmark {Rt.ProxyMark:x} to 192.168.1.1/32 priority {Rt.PrioProxyBypass}",
            $"rule del fwmark {Rt.ProxyMark:x} priority {Rt.PrioProxy}",
            $"route flush table {Rt.Table}",
        }, cmds);
    }

    [Fact]
    public void The_Proxy_Mark_Is_Distinct_From_The_Mesh_Socket_Mark()
    {
        Assert.NotEqual(MeshNode.SocketMark, Rt.ProxyMark); // the two mark rules must never match the same socket
    }
}
