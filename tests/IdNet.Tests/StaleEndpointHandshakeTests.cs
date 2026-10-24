using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Stale-endpoint handshake recovery (plan stale-endpoint-handshake-deadlock): a blackhole candidate endpoint that
/// always wins over relay must not deadlock the retry loop forever — after N=2 consecutive unanswered attempts every further
/// re-initiated HsInit goes out twice (raw candidate + explicit relay copy to the server). Below the threshold behavior is
/// byte-identical: exactly one datagram per attempt. FM4 rule (<c>_directSendsBypassTunnel == false</c> or ForceRelay) keeps
/// holding at/after the threshold: relay only, never a raw candidate send.</summary>
public class StaleEndpointHandshakeTests
{
    private static readonly byte[] Psk = System.Text.Encoding.UTF8.GetBytes("stale-endpoint-handshake-psk-0123456");

    /// <summary>Feeds <see cref="MeshNode.Options.SendRouteTrace"/> into the same queue as the diag lines, rendered in the wording
    /// the per-frame route diag used before it stopped being logged — so the route assertions below read as before.</summary>
    internal static Action<UdpType, string, MeshNode.SendRoute, IPEndPoint?> RouteTrace(ConcurrentQueue<string> sink) =>
        (type, dst, route, ep) => sink.Enqueue(route switch
        {
            MeshNode.SendRoute.ConfirmedEndpoint => $"udp: {type} -> {dst}: direct to confirmed endpoint {ep}",
            MeshNode.SendRoute.CandidateEndpoint => $"udp: {type} -> {dst}: direct to candidate endpoint {ep}",
            MeshNode.SendRoute.DataLink => $"tcp: {type} -> {dst}: relay via data-link",
            _ => $"udp: {type} -> {dst}: relay via server {ep}",
        });

    /// <summary>A registered member whose data plane answers NOTHING: the control connection stays open (never reaped, never
    /// PeerLeft) and its observed UDP endpoint is a raw socket that only ever sent one WhoAmI probe. Every handshake attempt
    /// toward it — candidate or relayed — goes unanswered forever, so retry counters climb deterministically.</summary>
    private sealed class SilentPeer : IDisposable
    {
        public required TcpClient ControlConn { get; init; }
        public required UdpClient DataSocket { get; init; }
        public required string NodeIdHex { get; init; }
        public required IPAddress OverlayIp { get; init; }

        public void Dispose()
        {
            ControlConn.Dispose();
            DataSocket.Dispose();
        }
    }

    private static async Task<SilentPeer> RegisterSilentMemberAsync(MeshServerFixture fx, CancellationToken ct)
    {
        var (cfg, kp) = fx.Mint(name: "silent-peer");
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(
            fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(), Convert.FromHexString(cfg.PskHex), cfg.Network, "silent-peer", ct);
        Assert.True(reg is not null, $"ghost registration rejected: {rej?.Reason}");

        var dataSocket = new UdpClient(); // never reads or replies — relayed frames land here and die
        var whoAmI = Wire.Encode(UdpType.WhoAmI, kp.Id, Array.Empty<byte>(), ReadOnlySpan<byte>.Empty);
        await dataSocket.SendAsync(whoAmI, new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort), ct); // observed UDP := this socket

        return new SilentPeer { ControlConn = conn, DataSocket = dataSocket, NodeIdHex = Identity.Display(kp.Id), OverlayIp = IPAddress.Parse(reg!.AssignedIp) };
    }

    private static byte[] FakeIpv4(IPAddress dst, string payload)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 8_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20, ct);
        }
    }

    /// <summary>Drain the silent peer's socket for up to budgetMs and count HsInit frames from initiatorId — only reachable via
    /// a copy that went through _opt.ServerUdp (raw copies go to the blackhole candidate), so each hit proves one relayed copy.</summary>
    private static async Task<int> CountRelayedHsInitAsync(UdpClient socket, string initiatorNodeIdHex, int budgetMs)
    {
        var from = Identity.FromDisplay(initiatorNodeIdHex);
        var deadline = DateTime.UtcNow.AddMilliseconds(budgetMs);
        var count = 0;
        while (DateTime.UtcNow < deadline)
        {
            using var recvCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            UdpReceiveResult r;
            try { r = await socket.ReceiveAsync(recvCts.Token); } catch (Exception e) when (e is SocketException or OperationCanceledException) { continue; }

            if (Wire.TryParseAny(r.Buffer, null, out var p) && p.Type == UdpType.HsInit && p.SrcId.AsSpan().SequenceEqual(from))
            {
                count++;
            }
        }

        return count;
    }

    [Fact]
    public async Task HsInit_Dual_Sends_Candidate_Plus_Relay_After_Two_Unanswered_Attempts()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var diagA = new ConcurrentQueue<string>();
        await using var a = fx.Node(tunA, with: o => o with { Stealth = false, Diag = l => diagA.Enqueue(l), SendRouteTrace = RouteTrace(diagA) }); // PLAIN wire by choice: these tests count exact UdpTxBytes deltas and parse relayed HsInits raw — sealed padding would randomize both
        a.HandshakeRetryWindow = TimeSpan.FromMilliseconds(120); // shrink the 8 s window so each write re-initiates almost immediately

        await a.StartAsync(cts.Token);
        using var ghost = await RegisterSilentMemberAsync(fx, cts.Token);
        await WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == ghost.NodeIdHex), cts.Token);

        var blackhole = new IPEndPoint(IPAddress.Parse("192.0.2.77"), 45001); // TEST-NET: unroutable, never replies — a stale candidate that always wins over relay
        a.AddTestEndpoint(ghost.NodeIdHex, blackhole);

        var deltas = new List<long>();
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            long before = a.GetTrafficStats().UdpTxBytes;
            obsA.Write(FakeIpv4(ghost.OverlayIp, "probe")); // queues the packet and initiates/re-initiates the handshake through SendFrameAsync's candidate branch
            await Task.Delay(500, cts.Token); // > 3x the retry window: this write replaces the expired attempt (only my writes initiate)
            deltas.Add(a.GetTrafficStats().UdpTxBytes - before);
        }

        Assert.True(deltas[0] > 0);
        Assert.Equal(deltas[0], deltas[1]); // attempts below threshold: exactly one datagram each ...
        Assert.All(deltas.Skip(2), d => Assert.Equal(2 * deltas[0], d)); // at/after the N=2 threshold: two copies of the same sealed HsInit (candidate + relay)

        Assert.Contains(diagA, l => l == $"udp: HsInit -> {ghost.NodeIdHex}: dual-send (candidate + relay) after 2 failures");
        Assert.Contains(diagA, l => l.Contains($"direct to candidate endpoint {blackhole}")); // the primary send still went raw

        var relayed = await CountRelayedHsInitAsync(ghost.DataSocket, a.NodeIdHex, budgetMs: 1_500);
        Assert.True(relayed >= 2, $"expected at least two HsInit copies through the server relay (one per dual-send attempt), saw {relayed}"); // raw copies went to TEST-NET — anything here rode _opt.ServerUdp
    }

    [Fact]
    public async Task First_Handshake_Attempt_Sends_Exactly_One_Datagram_No_Dual_Line()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var diagA = new ConcurrentQueue<string>();
        await using var a = fx.Node(tunA, with: o => o with { Stealth = false, Diag = l => diagA.Enqueue(l), SendRouteTrace = RouteTrace(diagA) }); // plain wire (see first test): raw relay-count assertions — default 8 s retry window untouched, fresh-handshake behavior

        await a.StartAsync(cts.Token);
        using var ghost = await RegisterSilentMemberAsync(fx, cts.Token);
        await WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == ghost.NodeIdHex), cts.Token);

        var blackhole = new IPEndPoint(IPAddress.Parse("192.0.2.78"), 45002); // stale candidate present from the very first attempt
        a.AddTestEndpoint(ghost.NodeIdHex, blackhole);

        long before = a.GetTrafficStats().UdpTxBytes;
        obsA.Write(FakeIpv4(ghost.OverlayIp, "one-shot"));
        await Task.Delay(500, cts.Token); // the send completes within milliseconds — nothing else initiates (no further TUN packets)

        Assert.True(a.GetTrafficStats().UdpTxBytes - before > 0);
        Assert.Equal(1, diagA.Count(l => l.Contains($"direct to candidate endpoint {blackhole}"))); // exactly one raw HsInit datagram went out ...
        Assert.DoesNotContain(diagA, l => l.Contains("dual-send")); // ... and no dual-send line on a fresh handshake

        var relayed = await CountRelayedHsInitAsync(ghost.DataSocket, a.NodeIdHex, budgetMs: 800);
        Assert.Equal(0, relayed); // nothing reached the server for this peer before the threshold was crossed
    }

    [Fact]
    public async Task Force_Relay_Never_Raw_Sends_Candidates_Even_Past_Threshold()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var diagA = new ConcurrentQueue<string>();
        await using var a = fx.Node(tunA, with: o => o with { Stealth = false, Diag = l => diagA.Enqueue(l), SendRouteTrace = RouteTrace(diagA), ForceRelay = true }); // plain wire (see first test); FM4 rule's other half: relay-only regardless of endpoints
        a.HandshakeRetryWindow = TimeSpan.FromMilliseconds(120);

        await a.StartAsync(cts.Token);
        using var ghost = await RegisterSilentMemberAsync(fx, cts.Token);
        await WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == ghost.NodeIdHex), cts.Token);

        var blackhole = new IPEndPoint(IPAddress.Parse("192.0.2.79"), 45003); // present and "routable" — yet must never be raw-sent in this mode
        a.AddTestEndpoint(ghost.NodeIdHex, blackhole);

        var deltas = new List<long>();
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            long before = a.GetTrafficStats().UdpTxBytes;
            obsA.Write(FakeIpv4(ghost.OverlayIp, "probe")); // every copy goes via server relay — the ghost never answers, so attempts keep failing past N=2
            await Task.Delay(500, cts.Token);
            deltas.Add(a.GetTrafficStats().UdpTxBytes - before);
        }

        Assert.True(deltas[0] > 0);
        Assert.All(deltas, d => Assert.Equal(deltas[0], d)); // single copy every attempt — the dual-copy doubling never engages without a raw path ...
        Assert.DoesNotContain(diagA, l => l.Contains("direct to candidate") || l.Contains($"direct to confirmed endpoint {blackhole}")); // FM4 rule: no raw sends at all
        Assert.DoesNotContain(diagA, l => l.Contains("dual-send")); // relay-only means nothing to dual-copy (and never a duplicate second copy on the same socket)
        Assert.Contains(diagA, l => l.Contains($"udp: HsInit -> {ghost.NodeIdHex}: relay via server")); // attempts still go out — over the relay only

        var relayed = await CountRelayedHsInitAsync(ghost.DataSocket, a.NodeIdHex, budgetMs: 1_500);
        Assert.True(relayed >= 4, $"expected one HsInit per attempt through the server (single copy each), saw {relayed}"); // exactly one arrives per send — no duplicates on the relay socket either
    }

    [Fact]
    public async Task Full_Tunnel_Without_Socket_Exemption_Never_Raw_Sends_Past_Threshold()
    {
        // The FM4 rule under its real trigger (macOS-style full tunnel with no SO_MARK/protect): same guard as the existing
        // FullTunnel_Without_Socket_Exemption_Relays_P2P_Traffic — hosts that exempted the socket cannot exercise relay-only mode.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var diagA = new ConcurrentQueue<string>();
        await using var a = fx.Node(tunA, with: o => o with { Stealth = false, Diag = l => diagA.Enqueue(l), SendRouteTrace = RouteTrace(diagA), FullTunnel = true }); // plain wire (see first test)
        if (a.DirectSendsBypassTunnel)
        {
            return; // host exempted the socket (Linux + CAP_NET_ADMIN): relay-only mode not in effect here
        }

        a.HandshakeRetryWindow = TimeSpan.FromMilliseconds(120);

        await a.StartAsync(cts.Token);
        using var ghost = await RegisterSilentMemberAsync(fx, cts.Token);
        await WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == ghost.NodeIdHex), cts.Token);

        var blackhole = new IPEndPoint(IPAddress.Parse("192.0.2.80"), 45004); // stale candidate present — must never be raw-sent even past the dual-copy threshold
        a.AddTestEndpoint(ghost.NodeIdHex, blackhole);

        for (int attempt = 1; attempt <= 4; attempt++)
        {
            obsA.Write(FakeIpv4(ghost.OverlayIp, "probe")); // unanswered attempts climb past N=2 while relay-only holds
            await Task.Delay(500, cts.Token);
        }

        Assert.DoesNotContain(diagA, l => l.Contains("direct to candidate") || l.Contains($"direct to confirmed endpoint {blackhole}")); // FM4 rule: never a raw send ...
        Assert.DoesNotContain(diagA, l => l.Contains("dual-send")); // ... and no dual-copy either — relay-only is single-copy by construction
    }

    [Fact]
    public async Task Adding_An_Endpoint_Resets_The_Unanswered_Retry_Counter()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var diagA = new ConcurrentQueue<string>();
        await using var a = fx.Node(tunA, with: o => o with { Stealth = false, Diag = l => diagA.Enqueue(l), SendRouteTrace = RouteTrace(diagA) }); // plain wire (see first test): exact byte-delta assertions. Authenticated-frame resets are covered by code inspection (OnHandshakeReply/OnData stamp HandshakeRetryFailures=0); this test proves the endpoint-growth reset end-to-end
        a.HandshakeRetryWindow = TimeSpan.FromMilliseconds(120);

        await a.StartAsync(cts.Token);
        using var ghost = await RegisterSilentMemberAsync(fx, cts.Token);
        await WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == ghost.NodeIdHex), cts.Token);

        var blackhole1 = new IPEndPoint(IPAddress.Parse("192.0.2.81"), 45005); // TEST-NET: unroutable, never replies
        a.AddTestEndpoint(ghost.NodeIdHex, blackhole1);

        var deltas = new List<long>();
        for (int attempt = 1; attempt <= 3; attempt++) // fresh + two retries — still single sends because the injection between them reset the counter
        {
            long before = a.GetTrafficStats().UdpTxBytes;
            obsA.Write(FakeIpv4(ghost.OverlayIp, "probe"));
            await Task.Delay(500, cts.Token);
            deltas.Add(a.GetTrafficStats().UdpTxBytes - before);

            if (attempt == 2)
            {
                a.AddTestEndpoint(ghost.NodeIdHex, new IPEndPoint(IPAddress.Parse("192.0.2.82"), 45006)); // the peer's endpoint list GROWS -> counter resets inside AddEndpoint's lock
            }
        }

        var singleLen = deltas[0];
        Assert.True(singleLen > 0);
        Assert.All(deltas, d => Assert.Equal(singleLen, d)); // three unanswered initiations but still one datagram each — without the reset, attempt #3 would have dual-sent (the counter had reached N=2 at retry #1 before the injection)
        Assert.DoesNotContain(diagA, l => l.Contains("dual-send"));

        long beforeFinal = a.GetTrafficStats().UdpTxBytes;
        obsA.Write(FakeIpv4(ghost.OverlayIp, "probe-again")); // one more unanswered re-initiation post-reset: the counter reaches N=2 again -> this attempt dual-sends
        await Task.Delay(500, cts.Token);

        Assert.Equal(2 * singleLen, a.GetTrafficStats().UdpTxBytes - beforeFinal); // two copies of the same sealed HsInit — counting restarted at zero when endpoints grew
        Assert.Contains(diagA, l => l == $"udp: HsInit -> {ghost.NodeIdHex}: dual-send (candidate + relay) after 2 failures");
    }
}
