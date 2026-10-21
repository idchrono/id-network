using System.Collections.Concurrent;
using System.Net;
using IdNet.Core.Tun;
using System.Net.Sockets;
using Xunit;

namespace IdNet.Tests;

public class MeshConnectivityTests
{
    private static readonly byte[] Psk = System.Text.Encoding.UTF8.GetBytes("mesh-connectivity-test-psk-01234");

    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 8_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Two_Nodes_Can_Communicate_Directly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB);

        var receivedByB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        await WaitUntilAsync(() => a.GetEndpointsFor(b.NodeIdHex).Count > 0 && b.GetEndpointsFor(a.NodeIdHex).Count > 0);

        obsA.Write(FakeIpv4(b.OverlayIp!, "hello-from-a", src: a.OverlayIp));

        var arrived = await receivedByB.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.Equal("hello-from-a", System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    [Fact]
    public async Task Two_Nodes_Can_Communicate_Via_Relay()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA, with: o => o with { ForceRelay = true });
        await using var b = fx.Node(tunB, with: o => o with { ForceRelay = true });

        var receivedByB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        await WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == b.NodeIdHex));

        obsA.Write(FakeIpv4(b.OverlayIp!, "relay-test", src: a.OverlayIp));

        var arrived = await receivedByB.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.Equal("relay-test", System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    [Fact]
    public async Task Three_Nodes_All_To_All_Connectivity()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        var (tunC, obsC) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA, name: "node-a");
        await using var b = fx.Node(tunB, name: "node-b");
        await using var c = fx.Node(tunC, name: "node-c");

        var receivedByA = new ConcurrentBag<string>();
        var receivedByB = new ConcurrentBag<string>();
        var receivedByC = new ConcurrentBag<string>();

        _ = obsA.RunAsync((pkt, len, _) => { receivedByA.Add(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.Add(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);
        _ = obsC.RunAsync((pkt, len, _) => { receivedByC.Add(System.Text.Encoding.UTF8.GetString(pkt[20..len])); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await c.StartAsync(cts.Token);

        await WaitUntilAsync(() =>
            a.GetPeers().Count >= 2 &&
            b.GetPeers().Count >= 2 &&
            c.GetPeers().Count >= 2, 15_000);

        await Task.Delay(500, cts.Token);

        for (int attempt = 0; attempt < 5; attempt++)
        {
            obsA.Write(FakeIpv4(b.OverlayIp!, "a-to-b", src: a.OverlayIp));
            obsA.Write(FakeIpv4(c.OverlayIp!, "a-to-c", src: a.OverlayIp));
            obsB.Write(FakeIpv4(a.OverlayIp!, "b-to-a", src: b.OverlayIp));
            obsB.Write(FakeIpv4(c.OverlayIp!, "b-to-c", src: b.OverlayIp));
            obsC.Write(FakeIpv4(a.OverlayIp!, "c-to-a", src: c.OverlayIp));
            obsC.Write(FakeIpv4(b.OverlayIp!, "c-to-b", src: c.OverlayIp));

            try
            {
                await WaitUntilAsync(() => receivedByA.Count >= 2 && receivedByB.Count >= 2 && receivedByC.Count >= 2, 5_000);
                break;
            }
            catch (TimeoutException) when (attempt < 4)
            {
                await Task.Delay(200, cts.Token);
            }
        }

        Assert.Contains("b-to-a", receivedByA);
        Assert.Contains("c-to-a", receivedByA);
        Assert.Contains("a-to-b", receivedByB);
        Assert.Contains("c-to-b", receivedByB);
        Assert.Contains("a-to-c", receivedByC);
        Assert.Contains("b-to-c", receivedByC);
    }

    [Fact]
    public async Task Node_Joins_Later_And_Communicates()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA, name: "early-node");
        await a.StartAsync(cts.Token);

        await Task.Delay(500, cts.Token);

        await using var b = fx.Node(tunB, name: "late-node");

        var receivedByB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await b.StartAsync(cts.Token);

        await WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == b.NodeIdHex));

        obsA.Write(FakeIpv4(b.OverlayIp!, "welcome-newcomer", src: a.OverlayIp));

        var arrived = await receivedByB.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.Equal("welcome-newcomer", System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    [Fact]
    public async Task Bidirectional_Traffic_Works()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB);

        var receivedByA = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedByB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = obsA.RunAsync((pkt, len, _) => { receivedByA.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        await WaitUntilAsync(() => a.GetEndpointsFor(b.NodeIdHex).Count > 0);

        obsA.Write(FakeIpv4(b.OverlayIp!, "ping", src: a.OverlayIp));
        var atB = await receivedByB.Task.WaitAsync(TimeSpan.FromSeconds(8), cts.Token);
        Assert.Equal("ping", System.Text.Encoding.UTF8.GetString(atB[20..]));

        obsB.Write(FakeIpv4(a.OverlayIp!, "pong", src: b.OverlayIp));
        var atA = await receivedByA.Task.WaitAsync(TimeSpan.FromSeconds(8), cts.Token);
        Assert.Equal("pong", System.Text.Encoding.UTF8.GetString(atA[20..]));
    }

    [Fact]
    public async Task Large_Packet_Transfer()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB);

        var receivedByB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        await WaitUntilAsync(() => a.GetEndpointsFor(b.NodeIdHex).Count > 0);

        var largePayload = new string('X', 1200);
        obsA.Write(FakeIpv4(b.OverlayIp!, largePayload, src: a.OverlayIp));

        var arrived = await receivedByB.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.Equal(largePayload, System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    [Fact]
    public async Task FullTunnel_Without_Socket_Exemption_Relays_P2P_Traffic()
    {
        // macOS full tunnel has no SO_MARK/protect equivalent: a raw "direct" send to an internet endpoint would match the
        // /1 default routes and re-enter our own utun (self-encapsulating by whatever gateway is active — switching the
        // preferred gateway to that peer blackholed all traffic). Unmarked full-tunnel nodes must relay every P2P frame.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        await using var a = fx.Node(tunA, with: o => o with { FullTunnel = true });
        if (a.DirectSendsBypassTunnel)
        {
            return; // host exempted the socket (Linux + CAP_NET_ADMIN): relay fallback not in effect here
        }

        Assert.False(a.DirectSendsBypassTunnel);

        var receivedByB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { receivedByB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await using var b = fx.Node(tunB);
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        // Endpoint must be learned (directory/WhoAmI) even though A never sends raw — otherwise the relay path has nothing to target.
        await WaitUntilAsync(() => a.GetEndpointsFor(b.NodeIdHex).Count > 0 && b.GetEndpointsFor(a.NodeIdHex).Count > 0);

        obsA.Write(FakeIpv4(b.OverlayIp!, "relay-despite-known-endpoint", src: a.OverlayIp));

        var arrived = await receivedByB.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.Equal("relay-despite-known-endpoint", System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }
}
