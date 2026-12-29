using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Anti-spoofing end to end, at both layers. The relay (plan per-client-keys): a datagram opens only under its
/// sender's session, and the server drops it when the envelope's srcId names any node but that session's own — so no
/// member can speak for another. The receiver: a member can encrypt any packet it
/// likes toward a peer — AEAD only proves who sent the frame — so the RECEIVER must refuse inner sources the sender may
/// not use, before anything reaches its TUN.</summary>
public class MeshSourceSpoofingTests
{

    /// <summary>A minimal IPv4 header from <paramref name="src"/> to <paramref name="dst"/> carrying a text payload.</summary>
    private static byte[] Ipv4(IPAddress src, IPAddress dst, string payload)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5 (no options)
        src.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    /// <summary>Collects the payloads a node writes to its TUN (what the host's IP stack would have received).</summary>
    private static Channel<string> Collect(LoopbackTun observer, CancellationToken ct)
    {
        var arrived = Channel.CreateUnbounded<string>();
        _ = observer.RunAsync((pkt, len, _) => { arrived.Writer.TryWrite(System.Text.Encoding.UTF8.GetString(pkt, 20, len - 20)); return ValueTask.CompletedTask; }, ct);
        return arrived;
    }

    /// <summary>Writes a legitimate packet (re-numbered each try) until it surfaces at the receiver — the first may wait
    /// behind the handshake. Returns every OTHER payload seen on the way, so callers can assert nothing leaked.</summary>
    private static async Task<List<string>> DeliverAsync(LoopbackTun from, Func<int, byte[]> packet, string marker, Channel<string> at)
    {
        var other = new List<string>();
        // Issue #628: 25 s (was 10 s) — a storm-stalled relay path can hold the first packet past the old deadline
        // (observed: 'legit' never arrived); the deadline only bounds how long a real delivery defect takes to surface.
        var deadline = DateTime.UtcNow.AddSeconds(25);
        for (var i = 0; DateTime.UtcNow < deadline; i++)
        {
            from.Write(packet(i));
            using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            try
            {
                while (true)
                {
                    var got = await at.Reader.ReadAsync(wait.Token);
                    // Issue #628: ANY attempt's marker counts, not just the current index — under storm the delivery
                    // latency can exceed the 500 ms window, so the packet written in attempt i surfaces during attempt
                    // i+1's read; the old current-index check discarded it as "not mine" and the marker then never
                    // matched (observed). A marker surfacing at all IS the claim — "a legitimate packet reached the
                    // receiver" — and the in-order path means anything that leaked surfaced before it (collected in
                    // `other`), so returning on the first marker keeps the leak set complete.
                    if (got.StartsWith(marker + "-", StringComparison.Ordinal))
                    {
                        return other;
                    }

                    other.Add(got);
                }
            }
            catch (OperationCanceledException) { /* not yet — retry with the next number */ }
        }

        throw new TimeoutException($"'{marker}' never arrived");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Relay_Drops_A_Datagram_Whose_SrcId_Is_Not_Its_Sessions_Node_And_Reseals_The_Genuine_One()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // #628: must outlast the two 5 s receives plus the 27 s relayed-counter wait below
        await using var fx = MeshServerFixture.Create();
        var (a, aReg, _, aKp) = await ControlClient.RegisterAsync(fx, "spoofer", cts.Token);
        var (b, bReg, _, bKp) = await ControlClient.RegisterAsync(fx, "victim", cts.Token);
        var (c, cReg, _, cKp) = await ControlClient.RegisterAsync(fx, "impersonated", cts.Token);
        using var _a = a;
        using var _b = b;
        using var _c = c;
        Assert.NotNull(aReg);
        Assert.NotNull(bReg);
        Assert.NotNull(cReg);
        var serverEp = new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort);
        using var sockA = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sockB = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await sockB.SendAsync(b.SealDatagram(UdpType.WhoAmI, bKp.Id, [], []), serverEp, cts.Token);
        await sockB.ReceiveAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), cts.Token); // B's relay target is known

        // A seals under its OWN session (the server opens it) but names C as the source — then a genuine datagram behind it.
        var relayed = fx.Server.UdpRelayedCount;
        await sockA.SendAsync(a.SealDatagram(UdpType.Data, cKp.Id, bKp.Id, "spoofed"u8), serverEp, cts.Token);
        await sockA.SendAsync(a.SealDatagram(UdpType.Data, aKp.Id, bKp.Id, "genuine"u8), serverEp, cts.Token);

        // The UDP loop is processed in order: had the spoof been relayed, it would arrive first.
        var got = (await sockB.ReceiveAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), cts.Token)).Buffer;
        Assert.False(Wire.TryParse(got, out _)); // never the sender's bytes verbatim: re-sealed for B
        Assert.True(b.TryOpenDatagram(got, out var env), "the relayed datagram opens under B's session");
        Assert.Equal(aKp.Id, env.SrcId);
        Assert.Equal("genuine", System.Text.Encoding.UTF8.GetString(env.Body.Span));
        // Issue #628: the server bumps the relayed counter AFTER the loopback relay has already delivered to B, so under a
        // storm the UDP-loop thread can be descheduled between the two — B receives the datagram (and this test proceeds)
        // before the increment is visible, and a one-shot read catches the stale pre-increment value. Wait for the counter
        // to land instead; the claim (exactly +1 — the spoof was dropped) is unchanged.
        await ControlClient.WaitUntilAsync(() => fx.Server.UdpRelayedCount >= relayed + 1, cts.Token, 25_000);
        Assert.Equal(relayed + 1, fx.Server.UdpRelayedCount); // the spoof was never relayed
        Assert.False(a.TryOpenDatagram(got, out _)); // and A's keys cannot read what the server sends B
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Packet_Claiming_A_Third_Nodes_Overlay_Ip_Is_Dropped_And_Counted()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // #628: must outlast the peer wait + the shared DeliverAsync 25 s deadline (up to three calls)
        await using var fx = MeshServerFixture.Create();

        var diagB = new ConcurrentQueue<string>();
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        var (tunC, _) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, name: "spoofer");
        await using var b = fx.Node(tunB, name: "victim", with: o => o with { Diag = diagB.Enqueue });
        await using var c = fx.Node(tunC, name: "impersonated");
        var atB = Collect(obsB, cts.Token);
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await c.StartAsync(cts.Token);
        await ControlClient.WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == b.NodeIdHex) && b.GetPeers().Any(p => p.NodeIdHex == a.NodeIdHex)
            && b.GetPeers().Any(p => p.NodeIdHex == c.NodeIdHex), cts.Token, 10_000);

        // Baseline: A's own source gets through, so the session is up before anything is spoofed.
        await DeliverAsync(obsA, i => Ipv4(a.OverlayIp!, b.OverlayIp!, $"legit-{i}"), "legit", atB);
        Assert.Equal(0, b.GetTrafficStats().DropSpoofedSource);
        var rxBefore = b.GetTrafficStats().TunRxPackets;

        // A sends a packet "from" C's overlay IP over its own (authenticated) session with B...
        obsA.Write(Ipv4(c.OverlayIp!, b.OverlayIp!, "spoofed-as-c"));
        // ...and a legit marker behind it on the same in-order path: once the marker is in, the spoofed one is decided.
        var leaked = await DeliverAsync(obsA, i => Ipv4(a.OverlayIp!, b.OverlayIp!, $"after-{i}"), "after", atB);

        Assert.DoesNotContain("spoofed-as-c", leaked);
        Assert.Equal(1, b.GetTrafficStats().DropSpoofedSource);
        Assert.Equal(0, a.GetTrafficStats().DropSpoofedSource); // the check is on the receiver; the sender saw nothing odd
        Assert.True(b.GetTrafficStats().TunRxPackets > rxBefore); // the markers were counted, the spoofed packet was not
        Assert.Contains(diagB, l => l.Contains("dropped packet from") && l.Contains(nameof(InboundSourceVerdict.DropSpoofedOverlay)) && l.Contains(c.OverlayIp!.ToString()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Regular_Peer_Cannot_Inject_Foreign_Sources_And_Drops_Log_Once_Per_Window()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // #628: must outlast the peer wait + the shared DeliverAsync 25 s deadline (up to three calls)
        await using var fx = MeshServerFixture.Create();

        var diagB = new ConcurrentQueue<string>();
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA);
        await using var b = fx.Node(tunB, with: o => o with { Diag = diagB.Enqueue });
        var atB = Collect(obsB, cts.Token);
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await ControlClient.WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == b.NodeIdHex) && b.GetPeers().Any(p => p.NodeIdHex == a.NodeIdHex), cts.Token, 10_000);
        await DeliverAsync(obsA, i => Ipv4(a.OverlayIp!, b.OverlayIp!, $"legit-{i}"), "legit", atB);

        // Three drops in a row from a non-gateway: a foreign source, a source of nobody's, and another overlay member.
        obsA.Write(Ipv4(IPAddress.Parse("8.8.8.8"), b.OverlayIp!, "foreign"));
        obsA.Write(Ipv4(IPAddress.Parse("192.168.1.10"), b.OverlayIp!, "lan-claim"));
        obsA.Write(Ipv4(IPAddress.Parse("100.64.250.250"), b.OverlayIp!, "overlay-claim"));
        var leaked = await DeliverAsync(obsA, i => Ipv4(a.OverlayIp!, b.OverlayIp!, $"after-{i}"), "after", atB);

        Assert.DoesNotContain("foreign", leaked);
        Assert.DoesNotContain("lan-claim", leaked);
        Assert.DoesNotContain("overlay-claim", leaked);
        Assert.Equal(3, b.GetTrafficStats().DropSpoofedSource);
        Assert.Single(diagB, l => l.Contains("dropped packet from")); // throttled: every drop counted, one log line per peer per window
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Gateway_Delivers_Internet_Replies_But_Cannot_Claim_An_Overlay_Address()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // #628: must outlast the peer wait + the shared DeliverAsync 25 s deadline (up to three calls)
        await using var fx = MeshServerFixture.Create();

        var (tunGw, obsGw) = LoopbackTun.CreatePair();
        await using var gateway = fx.Node(tunGw, with: o => o with { AdvertiseGateway = true });
        var atGw = Collect(obsGw, cts.Token);
        await gateway.StartAsync(cts.Token);

        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with { FullTunnel = true });
        var atC = Collect(obsC, cts.Token);
        await client.StartAsync(cts.Token);
        Assert.True(client.HasGateway);

        // The client's internet-bound packet egresses at the gateway (its own overlay source — allowed)...
        await DeliverAsync(obsC, i => Ipv4(client.OverlayIp!, IPAddress.Parse("8.8.8.8"), $"egress-{i}"), "egress", atGw);
        // ...and the NATed reply comes back from an internet source: allowed only because the sender is a gateway.
        await DeliverAsync(obsGw, i => Ipv4(IPAddress.Parse("8.8.8.8"), client.OverlayIp!, $"reply-{i}"), "reply", atC);
        Assert.Equal(0, client.GetTrafficStats().DropSpoofedSource);

        // Gateways are not exempt from overlay impersonation.
        obsGw.Write(Ipv4(IPAddress.Parse("100.64.250.250"), client.OverlayIp!, "gateway-spoof"));
        var leaked = await DeliverAsync(obsGw, i => Ipv4(IPAddress.Parse("1.1.1.1"), client.OverlayIp!, $"after-{i}"), "after", atC);

        Assert.DoesNotContain("gateway-spoof", leaked);
        Assert.Equal(1, client.GetTrafficStats().DropSpoofedSource);
    }
}
