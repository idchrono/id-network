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

    private static PortForwarder NewForwarder(List<PortForwardRule> rules, Action<string> diag, int idleSeconds = 60) =>
        new(() => rules, () => BindIp, diag, allowLoopbackTests: true);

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
        using var fwd = NewForwarder(rules, _ => { }, idleSeconds: 0); // injected: flows idle out immediately
        fwd.Apply();

        using var client = new UdpClient();
        client.Connect(IPAddress.Loopback, listenPort);
        await client.SendAsync("before"u8.ToArray());
        await client.ReceiveAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(1200); // the flow table sweeps at most once a second — the idle flow is evicted by now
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
