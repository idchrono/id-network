using System.Net;
using System.Net.Sockets;
using Xunit;
using IdNet.Core.Net;

namespace IdNet.Tests;

/// <summary>The Core port-forward relay on loopback (127.0.0.1 binds via <c>allowLoopbackTests: true</c> — in
/// production the overlay-space source check would drop non-mesh sources): TCP bidirectional relay through real
/// echo servers, UDP per-flow state with injected idle eviction, apply reconcile semantics and the pure overlay
/// range check against <see cref="ExitNode.OverlaySpace"/>.</summary>
public class PortForwardTests
{
    private static IPAddress BindIp => IPAddress.Loopback;

    private static async Task<int> StartTcpEchoServer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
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
                    }
                });
            }

            listener.Stop();
        });
        return port;
    }

    private static async Task<int> StartUdpEchoServer()
    {
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                UdpReceiveResult received;
                try
                {
                    received = await udp.ReceiveAsync();
                }
                catch
                {
                    break;
                }

                await udp.SendAsync(received.Buffer, received.Buffer.Length, received.RemoteEndPoint);
            }
        });
        return port;
    }

    private static PortForwarder NewForwarder(List<PortForwardRule> rules, Action<string> diag, TimeSpan? flowIdleTimeout = null) =>
        new(() => rules, () => BindIp, diag, allowLoopbackTests: true, flowIdleTimeout ?? TimeSpan.FromSeconds(60));

    /// <summary>A target that answers only after the request stream ends: reads to EOF, then writes <paramref name="reply"/>
    /// and closes — the shape of a half-close client (`nc -N`, HTTP/1.0-style request-then-FIN).</summary>
    private static int StartReplyAfterEofServer(byte[] reply)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            listener.Stop();
            var stream = client.GetStream();
            await stream.CopyToAsync(Stream.Null); // the whole request, up to the client's FIN
            await stream.WriteAsync(reply);
        });
        return port;
    }

    [Fact]
    public async Task Tcp_Forward_Relays_Bidirectionally_Through_The_Listener()
    {
        var echoPort = await StartTcpEchoServer();
        var listenPort = FreeTcpPort();
        var rules = new List<PortForwardRule> { new("r1", listenPort, "127.0.0.1", echoPort) };
        using var fwd = NewForwarder(rules, _ => { });
        fwd.Apply();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, listenPort);
        var stream = client.GetStream();
        var payload = "hello relay"u8.ToArray();
        await stream.WriteAsync(payload);
        var buffer = new byte[payload.Length];
        await ReadExactlyAsync(stream, buffer);
        Assert.Equal(payload, buffer);
        await stream.WriteAsync("second write on the same connection"u8.ToArray()); // the relay keeps working both ways
        var second = new byte["second write on the same connection"u8.ToArray().Length];
        await ReadExactlyAsync(stream, second);
        Assert.Equal("second write on the same connection"u8.ToArray(), second);
    }

    [Fact]
    public async Task Tcp_Client_Half_Close_Still_Receives_The_Full_Reply()
    {
        var reply = new byte[256 * 1024]; // several socket buffers: the reply is still in flight long after the client's FIN
        Random.Shared.NextBytes(reply);
        var targetPort = StartReplyAfterEofServer(reply);
        var listenPort = FreeTcpPort();
        var rules = new List<PortForwardRule> { new("r1", listenPort, "127.0.0.1", targetPort) };
        using var fwd = NewForwarder(rules, _ => { });
        fwd.Apply();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, listenPort);
        var stream = client.GetStream();
        await stream.WriteAsync("GET / HTTP/1.0\r\n\r\n"u8.ToArray());
        client.Client.Shutdown(SocketShutdown.Send); // request done — the relay must keep the reply direction open

        using var received = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stream.CopyToAsync(received, cts.Token); // to EOF: the relay closes only after the target finished
        Assert.Equal(reply, received.ToArray());
    }

    [Fact]
    public async Task Udp_Idle_Flows_Are_Swept_During_Silence_Without_Another_Datagram()
    {
        var echoPort = await StartUdpEchoServer();
        var listenPort = FreeUdpPort();
        var rules = new List<PortForwardRule> { new("r1", listenPort, "127.0.0.1", echoPort) };
        // long enough that no flow can idle out during the 16 sequential loopback round trips below on a loaded host
        var idle = TimeSpan.FromSeconds(2);
        using var fwd = NewForwarder(rules, _ => { }, idle);
        fwd.Apply();

        const int flows = 16;
        var clients = Enumerable.Range(0, flows).Select(_ => new UdpClient()).ToList();
        try
        {
            foreach (var c in clients)
            {
                c.Connect(IPAddress.Loopback, listenPort);
                await c.SendAsync("burst"u8.ToArray());
                await c.ReceiveAsync(TimeSpan.FromSeconds(5)); // the flow is live end to end
            }

            Assert.Equal(flows, fwd.UdpFlowCount);

            // silence: nothing else reaches the rule's socket, yet every flow must go within the timeout plus one sweep tick
            // (idle / 2) — the deadline adds scheduling slack on top
            var deadline = DateTime.UtcNow + idle + (idle / 2) + TimeSpan.FromSeconds(2);
            while (fwd.UdpFlowCount > 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }

            Assert.Equal(0, fwd.UdpFlowCount);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task Udp_Forward_Rides_The_Same_Flow_For_A_Second_Datagram()
    {
        var echoPort = await StartUdpEchoServer();
        var listenPort = FreeUdpPort();
        var rules = new List<PortForwardRule> { new("r1", listenPort, "127.0.0.1", echoPort) };
        using var fwd = NewForwarder(rules, _ => { });
        fwd.Apply();

        using var client = new UdpClient();
        client.Connect(IPAddress.Loopback, listenPort);
        await client.SendAsync("first"u8.ToArray());
        var reply = await client.ReceiveAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("first"u8.ToArray(), reply);
        await client.SendAsync("second"u8.ToArray()); // same source endpoint → same flow socket
        var reply2 = await client.ReceiveAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("second"u8.ToArray(), reply2);
    }

    [Fact]
    public async Task Udp_Flow_Eviction_After_The_Injected_Idle_Timeout_Opens_A_New_Flow()
    {
        var echoPort = await StartUdpEchoServer();
        var listenPort = FreeUdpPort();
        var rules = new List<PortForwardRule> { new("r1", listenPort, "127.0.0.1", echoPort) };
        using var fwd = NewForwarder(rules, _ => { }, TimeSpan.FromMilliseconds(300)); // injected: flows idle out fast
        fwd.Apply();

        using var client = new UdpClient();
        client.Connect(IPAddress.Loopback, listenPort);
        await client.SendAsync("before"u8.ToArray());
        await client.ReceiveAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(1200); // timeout + one 150 ms sweep tick, with slack — the idle flow is evicted by now
        Assert.Equal(0, fwd.UdpFlowCount);
        await client.SendAsync("after"u8.ToArray()); // new flow for the same source endpoint
        var reply = await client.ReceiveAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("after"u8.ToArray(), reply);
    }

    [Fact]
    public async Task Apply_Is_Idempotent_Second_Apply_Logs_Nothing()
    {
        var echoPort = await StartTcpEchoServer();
        var listenPort = FreeTcpPort();
        var rules = new List<PortForwardRule> { new("r1", listenPort, "127.0.0.1", echoPort) };
        var logs = new List<string>();
        using var fwd = NewForwarder(rules, logs.Add);
        fwd.Apply();
        var afterFirst = logs.Count;
        fwd.Apply();
        Assert.Equal(afterFirst, logs.Count); // no churn: nothing opened, closed or retried
    }

    [Fact]
    public async Task Apply_Closes_Sockets_For_Removed_Rules_Port_Becomes_Bindable()
    {
        var echoPort = await StartTcpEchoServer();
        var listenPort = FreeTcpPort();
        var rules = new List<PortForwardRule> { new("r1", listenPort, "127.0.0.1", echoPort) };
        using var fwd = NewForwarder(rules, _ => { });
        fwd.Apply();
        rules.Clear();
        fwd.Apply();

        // the port is free again — another socket (the "test process" of the criterion) can bind it
        using var takeover = new TcpListener(IPAddress.Loopback, listenPort);
        takeover.Start();
        takeover.Stop();
    }

    [Fact]
    public async Task Busy_Listen_Port_Logs_The_Port_Other_Rules_Still_Applied()
    {
        var echoPort = await StartTcpEchoServer();
        var blocked = new TcpListener(IPAddress.Loopback, 0);
        blocked.Start();
        var busyPort = ((IPEndPoint)blocked.LocalEndpoint).Port;
        var freePort = FreeTcpPort();
        var rules = new List<PortForwardRule>
        {
            new("busy", busyPort, "127.0.0.1", echoPort),
            new("ok", freePort, "127.0.0.1", echoPort),
        };
        var logs = new List<string>();
        using var fwd = NewForwarder(rules, logs.Add);
        fwd.Apply();

        Assert.Contains(logs, l => l.Contains($"port {busyPort}"));
        // the healthy rule still listens
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, freePort);
        blocked.Stop();
    }

    [Theory]
    [InlineData("100.64.5.5", true)]
    [InlineData("100.127.255.254", true)]
    [InlineData("100.128.0.0", false)]
    [InlineData("100.63.255.255", false)]
    [InlineData("192.168.1.5", false)]
    [InlineData("::1", false)]
    public void IsOverlaySource_Matches_Only_The_Overlay_Space(string source, bool expected) =>
        Assert.Equal(expected, PortForwarder.IsOverlaySource(IPAddress.Parse(source)));

    [Fact]
    public void IsOverlaySource_Null_Is_False() => Assert.False(PortForwarder.IsOverlaySource(null));

    private static int FreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static int FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    private static async Task ReadExactlyAsync(NetworkStream stream, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read));
            if (n == 0)
            {
                throw new InvalidOperationException("connection closed before the echo arrived");
            }

            read += n;
        }
    }
}

/// <summary>Small helpers kept off <see cref="PortForwardTests"/>'s surface: the receive with timeout used by the UDP
/// facts (xunit's Assert-friendly wrapper around <see cref="UdpClient.ReceiveAsync(CancellationToken)"/>).</summary>
file static class PortForwardTestHelpers
{
    public static async Task<byte[]> ReceiveAsync(this UdpClient client, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var received = await client.ReceiveAsync(cts.Token);
        return received.Buffer;
    }
}
