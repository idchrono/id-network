using System.Net;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #681 (the deferred candidate from #649): the tightened mesh responder. A peer whose handshake never
/// completes leaves NO directory peer entry — the m1's responder keys are held in a transient pending structure
/// instead of creating an entry / installing keys, materialised only when the first Data frame from that source opens
/// under them (the only observable end-to-end completion evidence in the two-message exchange), and expired after the
/// handshake retry window if none does. A source the directory DOES carry keeps today's install-on-m1 path (its entry
/// is directory-driven, not handshake-driven), so the #431 drain, the rekey and the simultaneous-open tie-break are
/// unchanged. The regression tests drive the responder's receive paths through the #681 test hooks with a source the
/// directory does not carry — a registered source would land in the directory via PeerJoined and keep the old path.</summary>
public class MeshResponderGateTests
{
    private static readonly Func<IReadOnlyList<string>> LoopbackOnLink = () => ["127.0.0.0/8"];

    private static async Task WaitUntilAsync(Func<bool> condition, Func<string>? why = null, int timeoutMs = 30_000)
    {
        try
        {
            await Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(why is null ? "condition not met in time" : why());
        }
    }

    /// <summary>A minimal valid IPv4 header (version 4, IHL 5) carrying a payload — enough for the inbound source
    /// policy to read a source address; the materialisation assertion does not depend on the verdict.</summary>
    private static byte[] FakeIpv4(string payload)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        pkt[3] = 20; // total length
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt, 20);
        return pkt;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Incomplete_Handshake_Leaves_No_Directory_Peer_Entry()
    {
        // #681 / #649 AC2: a v1 m1 that never completes leaves no directory peer entry on the v2 node. The m1 is
        // version-invariant (it opens normally on the v2 node), so this is also the version-mismatch posture: the
        // node answers m2 and holds the keys pending — and no Data frame ever opening under them, nothing is
        // materialised. The stranger is a source the directory does NOT carry (a registered source would land in the
        // directory via PeerJoined and keep today's install-on-m1 path), so the handshake gate is the only thing that
        // could create an entry — and after this change it no longer does.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var (cfgN, kpN) = fx.Mint("v2-responder");
        var (tun, _) = LoopbackTun.CreatePair();
        await using var n = new MeshNode(kpN, Convert.FromHexString(cfgN.ServerPubHex), tun, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
            NetworkId: cfgN.Network, Name: cfgN.Name, Direct: true, LocalSubnetsProvider: LoopbackOnLink));
        await n.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, n), () => "the responder never became relay-ready");

        var stranger = KeyPair.Generate(); // a peer the directory does not carry — never registered
        var strangerHex = Identity.Display(stranger.Id);
        Assert.DoesNotContain(n.GetPeers(), p => p.NodeIdHex == strangerHex); // precondition: not in the directory

        // The stranger's m1 — wire-identical across versions, it opens normally on the v2 node.
        var (_, m1) = Handshake.Initiate(stranger.Private, kpN.Public);
        await n.TestReceiveHandshakeInitAsync(stranger.Id, m1); // the responder answers m2 and holds the keys pending

        // The handshake never completes — no Data frame from the stranger ever opens under the pending keys, so the
        // gate never materialises an entry. The pending is held (count 1) and the directory stays clear of the source.
        await WaitUntilAsync(() => n.TestPendingResponderCount == 1, () => "the m1 did not leave a pending responder handshake");
        Assert.DoesNotContain(n.GetPeers(), p => p.NodeIdHex == strangerHex);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Completing_Handshake_Materialises_The_Peer_Entry()
    {
        // #681: the first Data frame from the source that opens under the pending responder keys IS the completion
        // evidence — it materialises the peer entry and installs the keys. The test drives both sides of a handshake
        // it fully controls (the responder keys come from Handshake.Respond, so the test holds them), seeds the
        // pending the responder would hold after answering the m1, and delivers the stranger's first Data frame
        // sealed under the matching send key.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var (cfgN, kpN) = fx.Mint("v2-responder");
        var (tun, _) = LoopbackTun.CreatePair();
        await using var n = new MeshNode(kpN, Convert.FromHexString(cfgN.ServerPubHex), tun, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
            NetworkId: cfgN.Network, Name: cfgN.Name, Direct: true, LocalSubnetsProvider: LoopbackOnLink));
        await n.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, n), () => "the responder never became relay-ready");

        var stranger = KeyPair.Generate();
        var strangerHex = Identity.Display(stranger.Id);
        Assert.DoesNotContain(n.GetPeers(), p => p.NodeIdHex == strangerHex); // precondition

        // Both sides of a handshake the test controls: the responder's keys (doneN) and the stranger's completed keys
        // (doneS) mirror — doneS.SendKey == doneN.RecvKey, so the stranger's Data frame opens under the pending cipher.
        var (pendingS, m1) = Handshake.Initiate(stranger.Private, kpN.Public);
        var (doneN, m2) = Handshake.Respond(m1, kpN.Private);
        n.TestSeedPendingResponderHandshake(strangerHex, doneN); // the pending the responder holds after answering the m1
        var doneS = pendingS.Complete(m2);

        // The stranger's first Data frame, sealed under the session send key, opens under the pending receive key.
        var frame = new CipherState(doneS.SendKey!).Seal(FakeIpv4("materialise-me"));
        await n.TestReceiveDataAsync(stranger.Id, frame);

        // The peer entry is materialised (the completing frame consumed the pending and created the entry).
        await WaitUntilAsync(() => n.GetPeers().Any(p => p.NodeIdHex == strangerHex), () => "the completing Data frame did not materialise the peer entry");
        Assert.Equal(0, n.TestPendingResponderCount); // the pending is consumed by the materialisation
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Expired_Pending_Handshake_Leaves_Nothing_Behind()
    {
        // #681: the pending responder keys expire after the handshake retry window — an incomplete handshake leaves
        // nothing behind, not even the held keys. The retry window and the keepalive interval (the sweep that runs the
        // expiry) are shrunk; the test seeds a pending and polls until the sweep has expired it.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var (cfgN, kpN) = fx.Mint("v2-responder");
        var (tun, _) = LoopbackTun.CreatePair();
        await using var n = new MeshNode(kpN, Convert.FromHexString(cfgN.ServerPubHex), tun, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
            NetworkId: cfgN.Network, Name: cfgN.Name, KeepaliveInterval: TimeSpan.FromSeconds(1)));
        n.HandshakeRetryWindow = TimeSpan.FromMilliseconds(500); // shrink before StartAsync — the expiry horizon
        await n.StartAsync(cts.Token);

        var stranger = KeyPair.Generate();
        var strangerHex = Identity.Display(stranger.Id);
        var (_, m1) = Handshake.Initiate(stranger.Private, kpN.Public);
        var (doneN, _) = Handshake.Respond(m1, kpN.Private);
        n.TestSeedPendingResponderHandshake(strangerHex, doneN);
        Assert.Equal(1, n.TestPendingResponderCount); // precondition: the pending is held

        // The keepalive sweep (every 1 s) expires the pending once it is older than the 500 ms retry window.
        await WaitUntilAsync(() => n.TestPendingResponderCount == 0, () => "the pending responder handshake was not expired by the retry window", 20_000);
        Assert.DoesNotContain(n.GetPeers(), p => p.NodeIdHex == strangerHex); // and it never created a directory entry
    }
}
