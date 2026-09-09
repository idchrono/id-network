using System.Net;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>End-to-end: two mesh agents + a coordination server, all in-process over real localhost UDP/TCP,
/// exchanging an encrypted IP packet through loopback TUN devices. Covers both the direct path and forced relay.</summary>
public class IntegrationTests
{
    private static readonly byte[] Psk = System.Text.Encoding.UTF8.GetBytes("test-mesh-psk-0123456789abcdef"); // fixed test secret (any length)

    /// <summary>A minimal IPv4 header (enough for MeshNode to read the destination) carrying a payload.</summary>
    private static byte[] FakeIpv4(IPAddress dst, string payload)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5 (no options)
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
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

    private static async Task RunDeliveryScenarioAsync(bool forceRelay)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new CoordinationServer(Psk, tcpPort: 0, udpPort: 0);
        server.Start();

        // Each node gets one end of a loopback TUN pair; the test holds the other end to inject/observe packets.
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        var opts = new MeshNode.Options(
            ServerControlTcp: new IPEndPoint(IPAddress.Loopback, server.TcpPort),
            ServerUdp: new IPEndPoint(IPAddress.Loopback, server.UdpPort),
            ForceRelay: forceRelay);

        await using var a = new MeshNode(KeyPair.Generate(), Psk, tunA, opts);
        await using var b = new MeshNode(KeyPair.Generate(), Psk, tunB, opts);

        // B listens for whatever arrives on its TUN (i.e. the decrypted packet A sent).
        var gotB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { gotB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        // Wait until each side has learned the other's reachable UDP endpoint (server broadcast it after WhoAmI).
        await WaitUntilAsync(() => a.GetEndpointsFor(b.NodeIdHex).Count > 0 && b.GetEndpointsFor(a.NodeIdHex).Count > 0, 8_000);

        // Inject an IP packet into A's TUN destined for B's overlay address.
        var payload = "ping-over-mesh";
        obsA.Write(FakeIpv4(b.OverlayIp!, payload));

        var arrived = await gotB.Task.WaitAsync(TimeSpan.FromSeconds(8), cts.Token);
        Assert.Equal(payload, System.Text.Encoding.UTF8.GetString(arrived[20..])); // same bytes survived encrypt->relay/direct->decrypt
    }

    [Fact] public Task Delivers_Packet_Direct() => RunDeliveryScenarioAsync(forceRelay: false);
    [Fact] public Task Delivers_Packet_Via_Relay() => RunDeliveryScenarioAsync(forceRelay: true);
}
