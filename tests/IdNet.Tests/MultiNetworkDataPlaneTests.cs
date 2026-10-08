using System.Net;
using System.Net.Sockets;
using IdNet.Core.Dns;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan T8 — post-merge integration: the DATA plane across networks (not just the control plane).
/// Two real MeshNode agents with loopback TUNs verify that multi-network isolation holds where it matters —
/// encrypted delivery — and that the cross-track chain (invite name -> registration -> DNS answer) works end to end.
/// Every agent is a per-client device (minted record + node key + the network PSK).</summary>
public class MultiNetworkDataPlaneTests
{
    private static byte[] FakeIpv4(IPAddress dst, string payload)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5 (no options)
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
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

    /// <summary>Two agents on the NAMED network (network-bound MACs, per-network PSK/subnet) deliver encrypted
    /// packets TUN-to-TUN — both over the direct path and forced through the server relay.</summary>
    [Theory]
    [InlineData(false)] // direct
    [InlineData(true)]  // relayed
    public async Task Named_Network_Nodes_Deliver_Packets(bool forceRelay)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(extraNetworks: ["work"]);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, networkId: "work", with: o => o with { ForceRelay = forceRelay });
        await using var b = fx.Node(tunB, networkId: "work");

        var gotB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { gotB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        // Both live in the 100.65.1.0/24 subnet of the named network, not the default range.
        await WaitUntilAsync(() => a.GetEndpointsFor(b.NodeIdHex).Count > 0 && b.GetEndpointsFor(a.NodeIdHex).Count > 0);
        Assert.StartsWith("100.65.1.", b.OverlayIp!.ToString());

        obsA.Write(FakeIpv4(b.OverlayIp, "ping-over-named-network"));
        var arrived = await gotB.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.Equal("ping-over-named-network", System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    /// <summary>Isolation where it matters: an agent in "default" cannot deliver to a "work" member — neither by
    /// itself (the peer is not in its directory) nor through the server relay (cross-network dstId is dropped).</summary>
    [Fact]
    public async Task Cross_Network_Traffic_Never_Arrives_Even_Via_Relay()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(extraNetworks: ["work"]);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, networkId: "default");
        await using var b = fx.Node(tunB, networkId: "work");

        System.Threading.Channels.Channel<byte[]> arrivedB = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        _ = obsB.RunAsync((pkt, len, _) => { arrivedB.Writer.TryWrite(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => a.OverlayIp is not null && b.OverlayIp is not null);

        // (a) The default-network agent doesn't even know the work member exists.
        Assert.DoesNotContain(a.GetPeers(), p => p.NodeIdHex == b.NodeIdHex);

        // (b) A packet A injects toward B's overlay IP never lands on B's TUN.
        obsA.Write(FakeIpv4(b.OverlayIp!, "cross-network-must-not-arrive"));

        // (c) Even a FORGED relay request through the server is dropped: same dstId, but the source lives in
        // another network, so RelayTo refuses to forward.
        using var raw = new UdpClient();
        var forged = Wire.Encode(UdpType.Data, Convert.FromHexString(a.NodeIdHex), Convert.FromHexString(b.NodeIdHex), new byte[] { 1, 2, 3, 4 });
        raw.Send(forged, forged.Length, new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort));

        using var quiet = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => arrivedB.Reader.WaitToReadAsync(quiet.Token).AsTask()); // B's TUN must stay silent
    }

    /// <summary>The cross-track chain: a device configured with a name (as a web invite / Add device would) joins a
    /// named network and becomes resolvable by exactly that name; a second device with its own name resolves by its own.
    /// (Names are unique per network by construction — the web UI refuses a mint under a name an active client holds.)</summary>
    [Fact]
    public async Task Configured_Name_Resolves_Through_Dns_End_To_End()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(extraNetworks: ["work"]);
        var dns = new DnsServer(fx.Server, 0);
        dns.Start();
        await using var _ = dns;

        var (tunA, _) = LoopbackTun.CreatePair();
        var (tunB, _) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, networkId: "work", name: "office-phone");
        await using var b = fx.Node(tunB, networkId: "work", name: "office-laptop");

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => a.OverlayIp is not null && b.OverlayIp is not null);

        // The configured name is exactly what the DNS zone answers...
        Assert.Equal(IPAddress.Parse(a.OverlayIp!.ToString()),
            Assert.Single(ControlClient.DnsQuery(dns, "office-phone.work.idnet").Answers).A);
        Assert.Equal(IPAddress.Parse(b.OverlayIp!.ToString()),
            Assert.Single(ControlClient.DnsQuery(dns, "office-laptop.work.idnet").Answers).A);

        // ...and the names the DNS zone answers are exactly the names the management plane lists.
        var names = fx.Server.GetDevices("work").Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(new HashSet<string>(["office-phone", "office-laptop"], StringComparer.Ordinal), names);
    }
}
