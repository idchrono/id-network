using System.Net;
using System.Net.Sockets;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan lan-direct #178, task 03: the same-subnet direct path in <see cref="MeshNode"/>. Two nodes on one host
/// speak through loopback LAN candidates (the on-link set injected — the production enumeration and sanitizer are pinned
/// by LanEndpointsTests/LanEndpointDirectoryTests): dual-copy until an authenticated direct frame pins, direct-only
/// after, silent to everything the direct line cannot authenticate, and quiet on the LAN once the peer is gone.</summary>
public class LanDirectPathTests
{
    private static readonly Func<IReadOnlyList<string>> LoopbackOnLink = () => ["127.0.0.0/8"];

    /// <summary>A minimal IPv4 header (enough for MeshNode to read the destination) carrying a payload.</summary>
    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat
    /// (plus the load floor, so the ceiling only ever widens).</summary>
    private static Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 12_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));

    /// <summary>Push frames until the RECEIVING node pins the sender: every frame is dual-copied, but only the copy whose
    /// AEAD opens first pins — on a same-host relay race that can be either, so keep sending (each fresh frame is a fresh
    /// race) until the direct one wins. Then one more to be sure the pin outlives the relay's replayed twin.</summary>
    private static async Task DrivePinAsync(MeshNode from, LoopbackTun obs, MeshNode to, IPAddress dst, IPAddress src)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        for (var i = 0; DateTime.UtcNow < deadline; i++)
        {
            if (to.TestPeerDirectEp(from.NodeIdHex) is not null)
            {
                await Task.Delay(50); // the pin stands — let any queued frames drain before the caller measures
                return;
            }

            obs.Write(FakeIpv4(dst, $"lan-drive-{i}", src));
            await Task.Delay(60);
        }

        Assert.Fail($"the direct pin never formed ({from.NodeIdHex} -> {to.NodeIdHex})");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IpInPrefix_Is_The_Pure_On_Link_Unit()
    {
        Assert.True(MeshNode.IpInPrefix(0x7F000001, 0x7F000000, 8)); // 127.0.0.1 in 127/8
        Assert.True(MeshNode.IpInPrefix(0xC0A80102, 0xC0A80100, 24)); // 192.168.1.2 in 192.168.1.0/24
        Assert.False(MeshNode.IpInPrefix(0xC0A80202, 0xC0A80100, 24)); // .2.2 is not
        Assert.True(MeshNode.IpInPrefix(0x0A400005, 0x0A000000, 0)); // everything is in /0
        Assert.True(MeshNode.IpInPrefix(0x0A400005, 0x0A400005, 32)); // /32 matches exactly
        Assert.False(MeshNode.IpInPrefix(0x0A400006, 0x0A400005, 32));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dual_Copy_Pins_On_First_Authenticated_Frame_Then_Goes_Direct_Only()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // #628: must outlast the drive/pin phases plus the 17 s direct-counter ceiling below
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink });
        await using var b = fx.Node(tunB, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink });
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, a, b));

        // Announce-in-the-test: each node learns the other's loopback UDP port as a LAN candidate (the production list
        // is server-sanitized RFC1918 — pinned elsewhere; the on-link gate here is the injected 127/8).
        a.TestInjectLanCandidates(b.NodeIdHex, [$"127.0.0.1:{b.TestUdpPort}"]);
        b.TestInjectLanCandidates(a.NodeIdHex, [$"127.0.0.1:{a.TestUdpPort}"]);
        Assert.True(a.GetPeers().First(p => p.NodeIdHex == b.NodeIdHex).SameSubnet); // the display hint follows candidates

        var gotB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { gotB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        // Open the session (relay-only handshake) and dual-copy Data until B pins A's loopback endpoint — the pin is
        // earned by whichever authenticated copy opens first, the twin then drops on the replay guard.
        await DrivePinAsync(a, obsA, b, b.OverlayIp!, a.OverlayIp!);
        var arrived = await gotB.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
        Assert.Contains("lan-drive-", System.Text.Encoding.UTF8.GetString(arrived[20..]));

        // The pin names A's own UDP port, whichever local address it arrived from.
        await WaitUntilAsync(() => b.TestPeerDirectEp(a.NodeIdHex) is { } pin && pin.Port == a.TestUdpPort);
        Assert.True(b.DirectFramesReceived >= 1);

        // Direct-only now: every further frame B sends leaves on the LAN line, and the relay line stays frozen.
        var relayBefore = b.UdpFramesSent;
        var directBefore = b.DirectFramesSent;
        var gotA = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsA.RunAsync((pkt, len, _) => { gotA.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);
        obsB.Write(FakeIpv4(a.OverlayIp!, "lan-pinned", src: b.OverlayIp));
        var back = await gotA.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
        Assert.Equal("lan-pinned", System.Text.Encoding.UTF8.GetString(back[20..]));

        Assert.Equal(relayBefore, b.UdpFramesSent); // not one relayed frame while pinned
        // Issue #628: the direct counter increments AFTER the send's await (TrySendDirectAsync — the kernel took the
        // datagram inside SendAsync, so delivery to A can precede the incrementing continuation under a starved pool;
        // observed: the frame arrived, the one-shot read still saw the old count). Wait for the outcome instead — a
        // product that never counts still fails the wait; the claim (the pinned frame left on the LAN line) is unchanged.
        await WaitUntilAsync(() => b.DirectFramesSent > directBefore, 15_000); // 17 s ceiling: one continuation's landing
        Assert.Contains("direct tx=", a.FormatStatsHeartbeat(tcp: false)); // the heartbeat carries the LAN line
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Platform_Seam_Hears_Every_Active_Direct_Endpoint_Change()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var (tunA, _) = LoopbackTun.CreatePair();
        var (tunB, _) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink, DirectEndpointsChanged = (peer, ips) => events.Enqueue($"{peer}={string.Join("+", ips)}") });
        await using var b = fx.Node(tunB, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink });
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, a, b));

        a.TestInjectLanCandidates(b.NodeIdHex, [$"127.0.0.1:{b.TestUdpPort}"]);
        await WaitUntilAsync(() => events.ToArray().Any(e => e == $"{b.NodeIdHex}=127.0.0.1")); // activated: the platform must route it around the tunnel

        a.TestInjectLanCandidates(b.NodeIdHex, []); // withdrawn: the escape route for this peer goes away
        await WaitUntilAsync(() => events.ToArray().Any(e => e == $"{b.NodeIdHex}="));
        Assert.DoesNotContain(events.ToArray(), e => e.StartsWith(b.NodeIdHex + "=127.0.0.2", StringComparison.Ordinal)); // nothing was ever offered that the node does not consider on-link-active
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Direct_Line_Draws_No_Reply_From_Garbage_Bad_AeAD_Or_Raw_Handshakes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        // A raw member first, so the node's directory knows the source id the frames below will claim.
        var (conn, reg, rej, kp) = await ControlClient.RegisterAsync(fx, "direct-attacker", cts.Token);
        Assert.NotNull(reg);

        var (tun, _) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tun, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink });
        await a.StartAsync(cts.Token);
        await WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == Identity.Display(kp.Id)), 15_000);

        using var sink = new UdpClient(AddressFamily.InterNetwork);
        sink.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var aEp = new IPEndPoint(IPAddress.Loopback, a.TestUdpPort);

        // 1: junk. 2: a BARE HsInit under the known id — the direct line never answers handshakes while control is up.
        // 3: a bare Data frame with a body no session can open (bad AEAD). None may draw a reply — or a pin.
        sink.Send(new byte[] { 0xde, 0xad, 0xbe, 0xef }, 4, aEp);
        var hs = Wire.Encode(UdpType.HsInit, kp.Id, Identity.FromDisplay(a.NodeIdHex), new byte[64]);
        sink.Send(hs, hs.Length, aEp);
        var bad = Wire.Encode(UdpType.Data, kp.Id, Identity.FromDisplay(a.NodeIdHex), new byte[40]);
        sink.Send(bad, bad.Length, aEp);

        var reply = sink.ReceiveAsync();
        var winner = await Task.WhenAny(reply, Task.Delay(800)); // silence window: the required answer to all three frames is NO answer
        Assert.True(winner != reply, "the node answered a direct-line frame it must silently drop");

        Assert.Null(a.TestPeerDirectEp(Identity.Display(kp.Id)));
        conn.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task PeerLeft_Drops_The_Pin_And_Silences_The_Direct_Line()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink });
        await using var b = fx.Node(tunB, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink });
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, a, b));
        a.TestInjectLanCandidates(b.NodeIdHex, [$"127.0.0.1:{b.TestUdpPort}"]);
        b.TestInjectLanCandidates(a.NodeIdHex, [$"127.0.0.1:{a.TestUdpPort}"]);

        _ = obsB.RunAsync((_, _, _) => ValueTask.CompletedTask, cts.Token);
        await DrivePinAsync(a, obsA, b, b.OverlayIp!, a.OverlayIp!); // B pins first...
        await DrivePinAsync(b, obsB, a, a.OverlayIp!, b.OverlayIp!); // ...and now every B frame is direct-only, which pins A too
        Assert.NotNull(a.TestPeerDirectEp(b.NodeIdHex));

        await b.DisposeAsync(); // departure -> PeerLeft: the whole peer (pin included) goes
        await WaitUntilAsync(() => !a.GetPeers().Any(p => p.NodeIdHex == b.NodeIdHex));

        var directAtLeave = a.DirectFramesSent;
        obsA.Write(FakeIpv4(b.OverlayIp!, "lan-after-left", src: a.OverlayIp)); // no peer left: counted no-peer drop, and above all NO direct send
        await Task.Delay(300);  // a documented margin beat
        Assert.Equal(directAtLeave, a.DirectFramesSent);
        Assert.Null(a.TestPeerDirectEp(b.NodeIdHex));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Changed_Announcement_Clears_The_Pin_And_Dual_Copy_Resumes_On_The_New_List()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink });
        await using var b = fx.Node(tunB, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink });
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, a, b));
        a.TestInjectLanCandidates(b.NodeIdHex, [$"127.0.0.1:{b.TestUdpPort}"]);
        b.TestInjectLanCandidates(a.NodeIdHex, [$"127.0.0.1:{a.TestUdpPort}"]);

        _ = obsB.RunAsync((_, _, _) => ValueTask.CompletedTask, cts.Token);
        await DrivePinAsync(a, obsA, b, b.OverlayIp!, a.OverlayIp!);
        await DrivePinAsync(b, obsB, a, a.OverlayIp!, b.OverlayIp!); // A pinned (direct-only from B)

        // The directory moves the peer (new lease / new interface): the old pin is a stale hint — cleared, and the next
        // frame goes relay-only until the NEW endpoints prove themselves.
        a.TestInjectLanCandidates(b.NodeIdHex, [$"127.0.0.2:{b.TestUdpPort}"]);
        Assert.Null(a.TestPeerDirectEp(b.NodeIdHex));

        var relayBefore = a.UdpFramesSent;
        var directBefore = a.DirectFramesSent;
        obsA.Write(FakeIpv4(b.OverlayIp!, "lan-reprobe", src: a.OverlayIp));
        await Task.Delay(300);  // a documented margin beat
        Assert.True(a.UdpFramesSent > relayBefore); // relay copy: the session is live, frames keep flowing
        Assert.True(a.DirectFramesSent >= directBefore); // 127.0.0.2 is loopback on Linux — an attempt against the new list is allowed, a pin without authentication is not
        Assert.Null(a.TestPeerDirectEp(b.NodeIdHex)); // an unauthenticated attempt never pins
    }
}
