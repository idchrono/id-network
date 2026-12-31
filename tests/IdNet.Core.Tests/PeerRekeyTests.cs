using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #636 — periodic rekey of long-lived peer sessions. A peer session keeps one key set from
/// handshake until teardown; these tests pin the rekey that bounds it: the deadline-driven re-handshake under
/// traffic with the stream continuing across the swap (frames delivered or counted at the documented drop
/// stage), the receive grace the old generation rides (an old-send-key frame opens inside it, fails after
/// it — counted, never silently lost), the capped retention, the simultaneous-rekey cross (one session,
/// fresh keys, the other side's rekey tolerated or retried), and the seam's "off" (one key set for the
/// session's lifetime). The unit tests drive the receiver's peer entry directly — its receive key IS what
/// the sender seals with (A.Send == B.Recv), so a frame sealed under the old send key is exactly the
/// in-flight frame the retained generation exists for.</summary>
public class PeerRekeyTests
{
    // ---- shared helpers ---------------------------------------------------------------------------

    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    private static string Marker(byte[] pkt, int len) => System.Text.Encoding.UTF8.GetString(pkt, 20, len - 20);

    private static int Count(HashSet<string> set, string prefix) { lock (set) { return set.Count(x => x.StartsWith(prefix, StringComparison.Ordinal)); } }

    private static bool Contains(HashSet<string> set, string marker) { lock (set) { return set.Contains(marker); } }

    /// <summary>Spec #617: rides the shared <see cref="Wait"/> helper — the magic-ms deadline becomes a
    /// <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat; the `what` still names the wait on failure.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs, string what)
    {
        try
        {
            await Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"condition not met in time: {what}");
        }
    }

    // ---- AC1: the soak ---------------------------------------------------------------------------

    /// <summary>Spec #636 AC1: an established peer session under sustained traffic rekeys after the interval
    /// and the flow continues across the swap. Two MeshNodes relay a stream both ways while both rekey every
    /// 300 ms: every marker is delivered OR counted at the documented drop stage (the swap window — a frame
    /// sealed under the sender's fresh key, arriving before the receiver installed it, fails AEAD and steps
    /// <c>RxAuthFailed</c>), so no loss is uncounted; frames inside the receive grace open (the old
    /// generation is retained). A final burst then proves the flow continues on the fresh keys.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Peer_Session_Rekeys_Under_Traffic_And_The_Stream_Continues_Across_The_Swap()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(100)); // the hang net under the 120 s fact timeout
        var diags = new List<string>();
        await using var fx = MeshServerFixture.Create();
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        MeshNode.Options Fast(MeshNode.Options o) => o with
        {
            Diag = m => { lock (diags) { diags.Add($"{DateTime.Now:HH:mm:ss.fff} {m}"); } },
            PeerRekeyInterval = TimeSpan.FromMilliseconds(300), // the seam: many rekeys under traffic
            KeepaliveInterval = TimeSpan.FromSeconds(60),       // widened liveness knob (see SessionSoakTests)
        };
        await using var a = fx.Node(tunA, with: Fast);
        await using var b = fx.Node(tunB, with: Fast);

        var gotB = new HashSet<string>();
        var gotA = new HashSet<string>();
        _ = obsB.RunAsync((pkt, len, _) => { lock (gotB) { gotB.Add(Marker(pkt, len)); } return ValueTask.CompletedTask; }, cts.Token);
        _ = obsA.RunAsync((pkt, len, _) => { lock (gotA) { gotA.Add(Marker(pkt, len)); } return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => fx.RelayReady(a, b), 20_000, "relay ready");

        // Warm up the end-to-end peer sessions both ways.
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsA, [FakeIpv4(b.OverlayIp!, "warm-ab", src: a.OverlayIp)], () => Contains(gotB, "warm-ab")));
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsB, [FakeIpv4(a.OverlayIp!, "warm-ba", src: b.OverlayIp)], () => Contains(gotA, "warm-ba")));

        // Stream both ways while both peers rekey; keep the stream going until each has rekeyed ≥3 under traffic.
        const int baseCount = 60;
        var sent = 0;
        while (sent < baseCount || a.PeerRekeyCount < 3 || b.PeerRekeyCount < 3)
        {
            obsA.Write(FakeIpv4(b.OverlayIp!, $"ab-{sent}", src: a.OverlayIp));
            obsB.Write(FakeIpv4(a.OverlayIp!, $"ba-{sent}", src: b.OverlayIp));
            sent++;
            await Task.Delay(15, cts.Token); // a documented margin beat (paces the both-way stream so the rekey cadence sees delivered frames between rekeys)
            if (sent % 15 == 0)
            {
                await WaitUntilAsync(() => Count(gotB, "ab-") >= sent - 16 && Count(gotA, "ba-") >= sent - 16, 30_000,
                    $"stream keeps up at {sent} (A->B {Count(gotB, "ab-")}, B->A {Count(gotA, "ba-")})");
            }
        }

        // Drain: every marker is delivered or counted at the drop stage — no uncounted loss. The counters are
        // re-read live (a drop landing after the wait started must not strand the condition).
        await WaitUntilAsync(() => Count(gotB, "ab-") + b.GetTrafficStats().RxAuthFailed >= sent
            && Count(gotA, "ba-") + a.GetTrafficStats().RxAuthFailed >= sent, 60_000,
            $"every one of the {sent} markers each way delivered or counted at a drop stage");

        Assert.True(a.PeerRekeyCount >= 3, $"A rekeyed {a.PeerRekeyCount} times under traffic");
        Assert.True(b.PeerRekeyCount >= 3, $"B rekeyed {b.PeerRekeyCount} times under traffic");

        // The flow continues across the swap: a final burst rides the fresh keys — written until every marker
        // lands (a marker caught in a swap window is re-written and delivered on a later pass).
        var postAB = Enumerable.Range(0, 10).Select(i => FakeIpv4(b.OverlayIp!, $"post-ab-{i}", src: a.OverlayIp)).ToArray();
        var postBA = Enumerable.Range(0, 10).Select(i => FakeIpv4(a.OverlayIp!, $"post-ba-{i}", src: b.OverlayIp)).ToArray();
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsA, postAB,
            () => Enumerable.Range(0, 10).All(i => Contains(gotB, $"post-ab-{i}"))),
            "the post-rekey A->B burst never completed — the flow did not continue across the swap");
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsB, postBA,
            () => Enumerable.Range(0, 10).All(i => Contains(gotA, $"post-ba-{i}"))),
            "the post-rekey B->A burst never completed — the flow did not continue across the swap");
    }

    // ---- AC2 / AC3: the receive grace ------------------------------------------------------------

    /// <summary>Spec #636 AC3: a frame sealed under the OLD send key, still in flight when the rekey swapped
    /// the pair, opens inside the receive grace — the old generation is retained, no loss. The open
    /// necessarily comes from the RETAINED generation: the current receive key is fresh and cannot open a
    /// frame sealed under the old one.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Old_Send_Key_Frame_Still_Opens_Inside_The_Receive_Grace()
    {
        var peer = new Peer(RandomNumberGenerator.GetBytes(32)) { NodeIdHex = new('a', 64) };
        var oldSendKey = RandomNumberGenerator.GetBytes(32); // the receiver's founding Recv key == the sender's Send key (A.Send == B.Recv)
        peer.Send = new CipherState(RandomNumberGenerator.GetBytes(32));
        peer.Recv = new CipherState(oldSendKey);

        var sender = new CipherState(oldSendKey); // the peer's OLD send direction
        var delayed = sender.Seal([1, 2, 3]);     // sealed under the old key, in flight when the rekey swaps the pair

        // The rekey completes: a fresh pair installs, the old receive generation is retained for the grace.
        Assert.True(peer.InstallSessionKeys(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), TimeSpan.FromMilliseconds(2_000)));

        var opened = peer.OpenInbound(delayed);
        Assert.NotNull(opened);
        Assert.Equal([1, 2, 3], opened);

        // The retained generation stays walkable: the old sender's NEXT frame (a fresh counter) opens too.
        Assert.NotNull(peer.OpenInbound(sender.Seal([4, 5, 6])));
    }

    /// <summary>Spec #636 AC2: after the swap AND the grace, a frame sealed under the old send key does not
    /// open at the receiver — the retained generation's grace ended and the fresh current key rejects it:
    /// the open walk answers null, which OnData counts (<c>RxAuthFailed</c>) and drops — never silently
    /// lost. (Inside the grace the same frame opens — AC3's test; the soak counts the window drops end to
    /// end.)</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Old_Send_Key_Frame_Fails_After_The_Grace_Ended()
    {
        var peer = new Peer(RandomNumberGenerator.GetBytes(32)) { NodeIdHex = new('a', 64) };
        var oldSendKey = RandomNumberGenerator.GetBytes(32);
        peer.Send = new CipherState(RandomNumberGenerator.GetBytes(32));
        peer.Recv = new CipherState(oldSendKey);
        var sender = new CipherState(oldSendKey);

        Assert.True(peer.InstallSessionKeys(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), TimeSpan.FromMilliseconds(400)));

        // Inside the grace the old-key frame opens (AC3's half — the boundary this test walks past).
        Assert.NotNull(peer.OpenInbound(sender.Seal([1])));

        await Task.Delay(600); // a documented margin beat (the existing grace test's shape)

        // The grace ended: the old generation opens nothing, the fresh current key rejects the old-key frame.
        Assert.Null(peer.OpenInbound(sender.Seal([2])));                    // a fresh counter under the OLD key
        Assert.Null(peer.OpenInbound(new CipherState(oldSendKey).Seal([3]))); // another sender instance, same old key
    }

    /// <summary>The cap boundary (the spec's "capped retention", mirroring
    /// <see cref="DatagramPlaneReceiveGraceTests.Retention_Is_Capped_And_Replay_Stays_Per_Generation"/> on
    /// the peer session's pair): past <see cref="DatagramPlane.MaxReceiveGenerations"/> the OLDEST retained
    /// generations are evicted early — frames sealed under them fail to open (counted at the drop stage
    /// downstream) — bounding both memory and the worst-case open work per frame. Replay stays per
    /// generation.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Retention_Is_Capped_And_Replay_Stays_Per_Generation()
    {
        var peer = new Peer(RandomNumberGenerator.GetBytes(32)) { NodeIdHex = new('a', 64) };
        var grace = TimeSpan.FromMinutes(5); // no expiry in play — the cap is what bites
        var generations = DatagramPlane.MaxReceiveGenerations + 5;
        var keys = Enumerable.Range(0, generations).Select(_ => RandomNumberGenerator.GetBytes(32)).ToArray();
        var senders = keys.Select(k => new CipherState(k)).ToArray(); // one sender cipher per generation — its seq continues across seals

        peer.Send = new CipherState(RandomNumberGenerator.GetBytes(32));
        peer.Recv = new CipherState(keys[0]); // the founding generation

        // Seal one frame per generation up front, then install every generation after the first.
        var sealedPerGeneration = new byte[generations][];
        for (var i = 0; i < generations; i++)
        {
            sealedPerGeneration[i] = senders[i].Seal([(byte)i]);
        }

        for (var i = 1; i < generations; i++)
        {
            peer.InstallSessionKeys(RandomNumberGenerator.GetBytes(32), keys[i], grace);
        }

        // The installs push one grace entry each (the replaced generation): 68 entries, capped to the newest
        // 64 — the four oldest (generations 0..3) were evicted early, their frames fail…
        for (var i = 0; i < 4; i++)
        {
            Assert.Null(peer.OpenInbound(sealedPerGeneration[i]));
        }

        // …the retained ones still open (the boundary generation and the current one).
        Assert.NotNull(peer.OpenInbound(sealedPerGeneration[4]));
        Assert.NotNull(peer.OpenInbound(sealedPerGeneration[^1]));

        // Replay stays per generation: re-opening an already-opened retained frame is a replay, even with the
        // whole retained stack walkable — while the NEXT frame of the current generation (its sender's seq
        // moved on) is fresh.
        Assert.Null(peer.OpenInbound(sealedPerGeneration[4]));
        Assert.NotNull(peer.OpenInbound(senders[^1].Seal([99])));
    }

    /// <summary>The stale-session teardown takes the retained receive generations with the keys (spec #636):
    /// a torn-down session's old generation must not keep opening frames — a fresh session starts a fresh
    /// lineage, and a frame sealed under a pre-teardown key is counted (RxAuthFailed downstream), never
    /// opened by a generation the teardown already discarded.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TearDown_Session_Clears_The_Retained_Generations()
    {
        var peer = new Peer(RandomNumberGenerator.GetBytes(32)) { NodeIdHex = new('a', 64) };
        var oldSendKey = RandomNumberGenerator.GetBytes(32); // the founding Recv key == the sender's Send key
        peer.Send = new CipherState(RandomNumberGenerator.GetBytes(32));
        peer.Recv = new CipherState(oldSendKey);
        var delayed = new CipherState(oldSendKey).Seal([7]); // sealed under the founding send key

        peer.InstallSessionKeys(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), TimeSpan.FromMinutes(5)); // the old generation is retained
        peer.TearDownSession(); // the stale detector: keys and retained generations go together

        Assert.False(peer.SessionReady);
        Assert.Null(peer.OpenInbound(delayed)); // the retained generation went with the keys — nothing opens it any more
    }

    // ---- AC4: simultaneous rekeys from both sides -------------------------------------------------

    /// <summary>Spec #636 AC4: rekey initiation from either side works without deadlock or duplicate
    /// sessions. Both peers' rekeys are put in flight in the same window (the two triggers are microseconds
    /// apart — both HsInits are in flight before either peer can answer the other): the existing
    /// simultaneous-open tie-break resolves the cross (the lower static key yields its initiator side, the
    /// higher keeps it), one session carries fresh keys, and the deadline re-armed at the cross keeps
    /// rekeying — the other side's rekey tolerated, never wedged.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Simultaneous_Rekeys_From_Both_Peers_Converge_To_One_Session_With_Fresh_Keys()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        await using var fx = MeshServerFixture.Create();
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        MeshNode.Options Fast(MeshNode.Options o) => o with
        {
            PeerRekeyInterval = TimeSpan.FromMilliseconds(300),
            KeepaliveInterval = TimeSpan.FromSeconds(60),
        };
        await using var a = fx.Node(tunA, with: Fast);
        await using var b = fx.Node(tunB, with: Fast);

        var gotB = new HashSet<string>();
        var gotA = new HashSet<string>();
        _ = obsB.RunAsync((pkt, len, _) => { lock (gotB) { gotB.Add(Marker(pkt, len)); } return ValueTask.CompletedTask; }, cts.Token);
        _ = obsA.RunAsync((pkt, len, _) => { lock (gotA) { gotA.Add(Marker(pkt, len)); } return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => fx.RelayReady(a, b), 20_000, "relay ready");

        // Warm up the end-to-end peer sessions both ways.
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsA, [FakeIpv4(b.OverlayIp!, "warm-ab", src: a.OverlayIp)], () => Contains(gotB, "warm-ab")));
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsB, [FakeIpv4(a.OverlayIp!, "warm-ba", src: b.OverlayIp)], () => Contains(gotA, "warm-ba")));

        // Both timers fire in the same window: trigger both rekeys back to back.
        a.TestFirePeerRekey(b.NodeIdHex);
        b.TestFirePeerRekey(a.NodeIdHex);

        // One session with fresh keys: both sides complete a rekey (the yielding side installs the responder
        // pair, the other completes its initiator) — and the deadline re-armed at the cross keeps rekeying:
        // ≥3 more complete on both, nothing wedged, no deadlock.
        await WaitUntilAsync(() => a.PeerRekeyCount >= 1 && b.PeerRekeyCount >= 1, 20_000, "both peers rekeyed through the cross");
        await WaitUntilAsync(() => a.PeerRekeyCount >= 4 && b.PeerRekeyCount >= 4, 60_000, "rekeys keep completing after the cross — no deadlock");

        // The converged session carries traffic both ways.
        var crossAB = Enumerable.Range(0, 5).Select(i => FakeIpv4(b.OverlayIp!, $"cross-ab-{i}", src: a.OverlayIp)).ToArray();
        var crossBA = Enumerable.Range(0, 5).Select(i => FakeIpv4(a.OverlayIp!, $"cross-ba-{i}", src: b.OverlayIp)).ToArray();
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsA, crossAB,
            () => Enumerable.Range(0, 5).All(i => Contains(gotB, $"cross-ab-{i}"))),
            "the post-cross A->B markers never all arrived — the session did not converge to one working session");
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsB, crossBA,
            () => Enumerable.Range(0, 5).All(i => Contains(gotA, $"cross-ba-{i}"))),
            "the post-cross B->A markers never all arrived — the session did not converge to one working session");
    }

    /// <summary>A rekey whose HsInit the peer never answers must be RETRIED, not wedged: the retry horizon
    /// replaces the stuck pending with a fresh attempt (the session keeps working on the old keys meanwhile
    /// — "tolerated or retried", spec #636). M is a raw member the test drives: it answers the initial
    /// handshake (the session forms) but never the rekey's HsInit — so the rekey stays stuck and the retry
    /// must produce a second HsInit. Without the retry, exactly one HsInit would ever arrive and the peer's
    /// keys would never be rekeyed again.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Stuck_Rekey_Is_Retried_Not_Wedged()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var (tunN, obsN) = LoopbackTun.CreatePair();

        // N rekeys on a short deadline and replaces an unanswered rekey after the (shrunk) retry window.
        MeshNode.Options Fast(MeshNode.Options o) => o with
        {
            PeerRekeyInterval = TimeSpan.FromMilliseconds(200),
            KeepaliveInterval = TimeSpan.FromSeconds(60),
        };
        await using var n = fx.Node(tunN, with: Fast);
        n.HandshakeRetryWindow = TimeSpan.FromMilliseconds(500); // the retry horizon: an unanswered rekey is replaced after this
        await n.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, n), 15_000, "relay ready");

        // M: a raw member — registered (N's directory learns its key + overlay IP) but it answers no handshake
        // the test does not drive, so a rekey to it stays stuck and the retry horizon must replace it.
        var (conn, reg, rej, kpM) = await ControlClient.RegisterAsync(fx, "stuck-peer", cts.Token);
        using var _m = conn;
        Assert.Null(rej);
        Assert.NotNull(reg);
        await WaitUntilAsync(() => n.GetPeers().Any(p => p.NodeIdHex == Identity.Display(kpM.Id) && p.OverlayIp is not null), 15_000, "N's directory knows M");

        // M's relay opens from its own socket: every frame the server relays to M lands here, sealed under M's session.
        using var sock = new UdpClient(AddressFamily.InterNetwork);
        sock.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var serverEp = new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort);
        await sock.SendAsync(conn.SealDatagram(UdpType.WhoAmI, kpM.Id, [], []), serverEp, cts.Token);
        _ = await sock.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5), cts.Token); // WhoAmIResp — M's relay target is open

        // The initial handshake: a packet to M's overlay IP queues + triggers N's HsInit; the test answers it
        // as the responder, forming the N↔M session (N's side) — after which N arms its rekey deadline.
        obsN.Write(FakeIpv4(IPAddress.Parse(reg.AssignedIp), "stuck-warm", src: n.OverlayIp));
        var first = await sock.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
        Assert.True(conn.TryOpenDatagram(first.Buffer, out var envFirst));
        Assert.Equal(UdpType.HsInit, envFirst.Type);
        var (_, msg2) = Handshake.Respond(envFirst.Body.ToArray(), kpM.Private);
        await sock.SendAsync(conn.SealDatagram(UdpType.HsReply, kpM.Id, Identity.FromDisplay(n.NodeIdHex), msg2), serverEp, cts.Token);

        // N's rekey deadline fires: a rekey HsInit rides the relay to M. The test never answers it — the
        // rekey stays stuck (N keeps its old keys, the session lives on). The retry horizon must replace the
        // stuck pending with a fresh attempt: a SECOND HsInit arrives. That is the path under test.
        var hsInitsAfterSession = 0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (hsInitsAfterSession < 2 && DateTime.UtcNow < deadline)
        {
            UdpReceiveResult r;
            try { r = await sock.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2), cts.Token); }
            catch (TimeoutException) { continue; } // no frame this beat — keep waiting

            if (!conn.TryOpenDatagram(r.Buffer, out var env) || env.Type != UdpType.HsInit) { continue; } // the flushed warm-up packet etc. — not the subject
            hsInitsAfterSession++;
        }

        Assert.True(hsInitsAfterSession >= 2, $"the stuck rekey was not retried — only {hsInitsAfterSession} HsInit(s) arrived after the session");
        Assert.Equal(0, n.PeerRekeyCount); // none of them was ever answered: no rekey completed, yet the retries kept coming
    }

    // ---- AC5: the seam at "off" -------------------------------------------------------------------

    /// <summary>Spec #636 AC5: with the interval seam at "off" (Zero), no rekey ever fires — one key set for
    /// the session's lifetime. The streamed window is one during which the shrunk seam the other tests use
    /// (300 ms) would have rekeyed several times over; the off seam fires nothing, no rekey line is logged,
    /// and the founding keys carry the whole window.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task With_The_Rekey_Seam_Off_No_Rekey_Ever_Fires()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var diags = new List<string>();
        await using var fx = MeshServerFixture.Create();
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        MeshNode.Options Off(MeshNode.Options o) => o with
        {
            Diag = m => { lock (diags) { diags.Add(m); } },
            PeerRekeyInterval = TimeSpan.Zero, // OFF: no rekey ever fires
            KeepaliveInterval = TimeSpan.FromSeconds(60),
        };
        await using var a = fx.Node(tunA, with: Off);
        await using var b = fx.Node(tunB, with: Off);

        var gotB = new HashSet<string>();
        var gotA = new HashSet<string>();
        _ = obsB.RunAsync((pkt, len, _) => { lock (gotB) { gotB.Add(Marker(pkt, len)); } return ValueTask.CompletedTask; }, cts.Token);
        _ = obsA.RunAsync((pkt, len, _) => { lock (gotA) { gotA.Add(Marker(pkt, len)); } return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => fx.RelayReady(a, b), 20_000, "relay ready");

        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsA, [FakeIpv4(b.OverlayIp!, "warm-ab", src: a.OverlayIp)], () => Contains(gotB, "warm-ab")));
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(obsB, [FakeIpv4(a.OverlayIp!, "warm-ba", src: b.OverlayIp)], () => Contains(gotA, "warm-ba")));

        // Stream for a window during which a 300 ms seam would have rekeyed ~6 times over.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        var sent = 0;
        while (DateTime.UtcNow < deadline)
        {
            obsA.Write(FakeIpv4(b.OverlayIp!, $"off-ab-{sent}", src: a.OverlayIp));
            obsB.Write(FakeIpv4(a.OverlayIp!, $"off-ba-{sent}", src: b.OverlayIp));
            sent++;
            await Task.Delay(20, cts.Token); // a documented margin beat (paces the seam-off window so the founding keys stream for the whole 2 s)
        }

        Assert.Equal(0, a.PeerRekeyCount); // one key set for the session's lifetime: no rekey fired
        Assert.Equal(0, b.PeerRekeyCount);
        lock (diags) { Assert.DoesNotContain(diags, d => d.Contains("rekeyed", StringComparison.Ordinal)); }

        // The founding keys carried the whole window: every streamed marker arrived.
        await WaitUntilAsync(() => Count(gotB, "off-ab-") >= sent && Count(gotA, "off-ba-") >= sent, 60_000,
            $"every one of the {sent} markers each way arrived on the founding keys");
    }
}
