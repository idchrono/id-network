using System.Net;
using System.Security.Cryptography;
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
/// directory does not carry — a registered source would land in the directory via PeerJoined and keep the old path.
/// <para>
/// Spec #701 closes the one race the gate left open: a source's m1 that beats its own PeerJoined leaves the keys
/// pending, and the PeerJoined then creates a sessionless directory entry — OnData's known-entry branch falls through
/// to the pending table, so the completing Data frame installs the pending's keys into that entry instead of drawing
/// the silent RxAuthFailed drop; a frame that opens under neither key still drops (#212 posture unchanged).</para></summary>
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
    /// policy to read a source address. <paramref name="src"/> stamps the header's source field: the #701 tests set
    /// it to the peer's overlay IP so the policy's verdict is Allow and a processed frame rides through to the TUN.</summary>
    private static byte[] FakeIpv4(string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        pkt[3] = 20; // total length
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_M1_Before_Its_PeerJoined_Still_Completes_Into_The_Directory_Entry()
    {
        // #701: the m1-before-PeerJoined race. An m1 from a source the directory does not carry leaves the
        // responder keys pending (#681); when the source's own PeerJoined is processed before the completing
        // Data frame, it creates a sessionless directory entry and the frame lands in OnData's known-entry
        // branch — which now falls through to the pending table instead of counting RxAuthFailed and dropping.
        // The test drives the race's three observable steps in order: m1 → pending (the #681 seed hook standing
        // in for the m1 the responder would have answered — the real path's keys ride a random responder
        // ephemeral the test cannot know, which is why the hook exists; the real m1 → pending transition is
        // pinned by An_Incomplete_Handshake_Leaves_No_Directory_Peer_Entry above), entry creation (the source's
        // real PeerJoined through the fixture registration), and the completing Data frame sealed under the
        // controlled keys.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var (cfgN, kpN) = fx.Mint("v2-responder");
        var (cfgM, kpM) = fx.Mint("race-stranger"); // the member whose registration rides the PeerJoined AFTER the m1
        var (tun, obs) = LoopbackTun.CreatePair();
        var delivered = new List<string>();
        await using var n = new MeshNode(kpN, Convert.FromHexString(cfgN.ServerPubHex), tun, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
            NetworkId: cfgN.Network, Name: cfgN.Name, Direct: true, LocalSubnetsProvider: LoopbackOnLink));
        await n.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, n), () => "the responder never became relay-ready");
        _ = obs.RunAsync((pkt, len, _) => { lock (delivered) { delivered.Add(System.Text.Encoding.UTF8.GetString(pkt, 20, len - 20)); } return ValueTask.CompletedTask; }, cts.Token);

        var strangerHex = Identity.Display(kpM.Id);
        Assert.DoesNotContain(n.GetPeers(), p => p.NodeIdHex == strangerHex); // precondition: the directory does not carry the source

        // Step 1 — m1 → pending: the pending the responder holds after answering the m1, seeded with the
        // controlled done so the test holds both sides of the handshake (doneS.SendKey == doneN.RecvKey: the
        // stranger's Data frame opens under the pending cipher).
        var (pendingS, m1) = Handshake.Initiate(kpM.Private, kpN.Public);
        var (doneN, m2) = Handshake.Respond(m1, kpN.Private);
        n.TestSeedPendingResponderHandshake(strangerHex, doneN);
        var doneS = pendingS.Complete(m2);
        Assert.Equal(1, n.TestPendingResponderCount);

        // Step 2 — entry creation: the source's real PeerJoined (the server broadcasts it at registration)
        // creates the sessionless directory entry — the state the race leaves behind.
        var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kpM, Convert.FromHexString(cfgM.ServerPubHex), cfgM.Network, "race-stranger", cts.Token);
        Assert.NotNull(reg);
        await WaitUntilAsync(() => n.GetPeers().Any(p => p.NodeIdHex == strangerHex), () => "the PeerJoined never created the directory entry");

        // Step 3 — the completing Data frame: sealed under the stranger's session send key it opens under the
        // pending receive key — the known-entry branch falls through to the pending table, installs the pending's
        // keys into the EXISTING entry and processes the frame as inbound: delivered to the TUN, never counted.
        var rxBefore = n.GetTrafficStats().RxAuthFailed;
        var srcIp = IPAddress.Parse(reg.AssignedIp);
        var sender = new CipherState(doneS.SendKey!);
        var completing = sender.Seal(FakeIpv4("race-complete", src: srcIp));
        await n.TestReceiveDataAsync(kpM.Id, completing);

        await WaitUntilAsync(() => { lock (delivered) { return delivered.Contains("race-complete"); } },
            () => "the completing Data frame was dropped instead of processed as inbound");
        Assert.Equal(rxBefore, n.GetTrafficStats().RxAuthFailed); // not counted auth-failed — the #212 drop did not happen
        Assert.Equal(0, n.TestPendingResponderCount); // the pending is consumed
        Assert.Contains(n.GetPeers(), p => p.NodeIdHex == strangerHex); // the directory entry survives

        // The keys are installed on the entry: the pending is gone, so the sender's NEXT frame (the next counter
        // on the same cipher) opens only through the entry's receive side — the pending cipher handed over as-is.
        await n.TestReceiveDataAsync(kpM.Id, sender.Seal(FakeIpv4("race-follow", src: srcIp)));
        await WaitUntilAsync(() => { lock (delivered) { return delivered.Contains("race-follow"); } },
            () => "the entry's installed keys did not open the follow-up frame");
        Assert.Equal(rxBefore, n.GetTrafficStats().RxAuthFailed);

        // Handed over as-is: the completing frame's counter is already in the installed cipher's replay window,
        // so redelivering it is a replay the entry rejects — counted, dropped, never re-processed (the no-pending
        // drop path — unchanged from #681 — is what counts it).
        await n.TestReceiveDataAsync(kpM.Id, completing);
        Assert.Equal(rxBefore + 1, n.GetTrafficStats().RxAuthFailed);
        lock (delivered) { Assert.Equal(2, delivered.Count); } // the replay never reached the TUN

        conn.Dispose(); // the registration connection lives to the end — disposing earlier would broadcast PeerLeft and drop the entry
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Data_Frame_A_Known_Source_Cannot_Open_Still_Drops_Silently()
    {
        // #701 keeps #212's posture on the known-entry branch: the fall-through consults the pending table and
        // nothing else. A Data frame from a known source that opens under neither the entry's receive key (none
        // installed — no pending materialisation happened) nor a pending one still counts RxAuthFailed and drops
        // silently — no TUN write, nothing bound — and a pending that cannot open the frame stays (it expires on
        // the retry window: An_Expired_Pending_Handshake_Leaves_Nothing_Behind).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var (cfgN, kpN) = fx.Mint("v2-responder");
        var (cfgM, kpM) = fx.Mint("known-stranger");
        var (tun, obs) = LoopbackTun.CreatePair();
        var delivered = new List<string>();
        await using var n = new MeshNode(kpN, Convert.FromHexString(cfgN.ServerPubHex), tun, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
            NetworkId: cfgN.Network, Name: cfgN.Name, Direct: true, LocalSubnetsProvider: LoopbackOnLink));
        await n.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, n), () => "the responder never became relay-ready");
        _ = obs.RunAsync((pkt, len, _) => { lock (delivered) { delivered.Add(System.Text.Encoding.UTF8.GetString(pkt, 20, len - 20)); } return ValueTask.CompletedTask; }, cts.Token);

        var strangerHex = Identity.Display(kpM.Id);

        // The source's real PeerJoined creates the sessionless entry — the race's step-2 state, with no pending.
        var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kpM, Convert.FromHexString(cfgM.ServerPubHex), cfgM.Network, "known-stranger", cts.Token);
        Assert.NotNull(reg);
        await WaitUntilAsync(() => n.GetPeers().Any(p => p.NodeIdHex == strangerHex), () => "the PeerJoined never created the directory entry");

        var rxBefore = n.GetTrafficStats().RxAuthFailed;
        var srcIp = IPAddress.Parse(reg.AssignedIp);

        // No pending, no receive key: the frame opens under nothing — counted and dropped, silently.
        var stray = new CipherState(RandomNumberGenerator.GetBytes(32)).Seal(FakeIpv4("stray", src: srcIp));
        await n.TestReceiveDataAsync(kpM.Id, stray);
        Assert.Equal(rxBefore + 1, n.GetTrafficStats().RxAuthFailed);
        Assert.Equal(0, n.TestPendingResponderCount);

        // A pending that cannot open the frame: counted the same — and the pending stays for the retry window.
        var (_, m1) = Handshake.Initiate(kpM.Private, kpN.Public);
        var (doneN, _) = Handshake.Respond(m1, kpN.Private);
        n.TestSeedPendingResponderHandshake(strangerHex, doneN);
        var wrongKey = new CipherState(RandomNumberGenerator.GetBytes(32)).Seal(FakeIpv4("wrong", src: srcIp)); // opens under no pending receive key
        await n.TestReceiveDataAsync(kpM.Id, wrongKey);
        Assert.Equal(rxBefore + 2, n.GetTrafficStats().RxAuthFailed);
        Assert.Equal(1, n.TestPendingResponderCount); // the pending survives the failed open

        lock (delivered) { Assert.Empty(delivered); } // nothing ever reached the TUN
        Assert.Contains(n.GetPeers(), p => p.NodeIdHex == strangerHex); // the entry was never poisoned or removed
        conn.Dispose();
    }
}
