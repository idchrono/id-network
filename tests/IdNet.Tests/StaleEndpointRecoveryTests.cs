using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets; // raw spoofed WhoAmI probe from a fresh loopback port (PunchHintFanoutTests pattern)
using IdNet.Core.Coordination; // CoordinationServer.ParseEp — compare A's endpoint list against the server-observed "ip:port"
using IdNet.Core.Crypto; // Identity.FromDisplay — B's node id bytes for the probe envelope
using IdNet.Core.Mesh;
using IdNet.Core.Protocol; // Wire.Encode(UdpType.WhoAmI, …)
using IdNet.Core.Tun; // LoopbackTun.CreatePair()
using Xunit;

namespace IdNet.Tests;

/// <summary>End-to-end regression for the stale-endpoint handshake deadlock (plan stale-endpoint-handshake-deadlock): both
/// halves of the fix working together on real MeshNodes — task 01's dual-copy HsInit retry and task 02's fresh-observation
/// propagation. MeshConnectivityTests style: in-proc fixture, LoopbackTun pairs, bounded WaitUntilAsync only (no flaky sleeps).
/// Loopback caveat: a genuine NAT rebind is not reproducible in-proc — the TEST-NET injection stands in for the stale
/// post-restart candidate that always wins over relay; full fidelity remains the manual live check (plan AC5).</summary>
public class StaleEndpointRecoveryTests
{
    private static readonly byte[] Psk = System.Text.Encoding.UTF8.GetBytes("stale-endpoint-recovery-psk-01234");

    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 8_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline || ct.IsCancellationRequested)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20, ct);
        }
    }

    [Fact]
    public async Task Stale_Blackhole_Candidate_Recovers_Via_Server_Relay_No_Control_Churn()
    {
        // AC1: a blackhole candidate that always wins over relay must not deadlock the retry loop — after N=2 unanswered
        // attempts every re-initiated HsInit also rides an explicit copy to the server, which forwards from its fresh view.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        var diagA = new ConcurrentQueue<string>();
        var controlChurn = new ConcurrentQueue<ControlLinkLost>(); // any entry on either side would be a reconnect — recovery must not need one

        await using var a = fx.Node(tunA, name: "stale-a", with: o => o with { Diag = l => diagA.Enqueue(l), SendRouteTrace = StaleEndpointHandshakeTests.RouteTrace(diagA) });
        a.HandshakeRetryWindow = TimeSpan.FromMilliseconds(120); // task-01 hook (set before StartAsync): each TUN write re-initiates almost immediately

        await using var b = fx.Node(tunB, name: "stale-b");
        a.LinkLost += e => controlChurn.Enqueue(e);
        b.LinkLost += e => controlChurn.Enqueue(e);

        var arrivedAtB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { arrivedAtB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        // Endpoints learned via the directory (first WhoAmI probe rebroadcast): loopback ports, never direct-targeted. No
        // traffic yet — no session on either side and LastRxViaRelay unset, so A's raw-send target is exactly the candidate below.
        await WaitUntilAsync(() => a.GetEndpointsFor(b.NodeIdHex).Count > 0 && b.GetEndpointsFor(a.NodeIdHex).Count > 0, cts.Token);

        // The stale post-restart candidate of the incident: TEST-NET is unroutable and never replies — non-loopback, so it
        // wins over relay in FirstRoutableEndpoint forever (the deadlock precondition from plan Context).
        var blackhole = new IPEndPoint(IPAddress.Parse("192.0.2.88"), 45008);
        a.AddTestEndpoint(b.NodeIdHex, blackhole);

        // Drive re-initiation with TUN writes — what any retrying app does: attempts 1-2 go raw into the void; from N=2 on,
        // each HsInit also goes as an explicit relay copy to the server (task 01), which forwards it verbatim to B's fresh socket.
        byte[]? got = null;
        var deadline = DateTime.UtcNow.AddSeconds(8);
        for (int i = 0; got is null && DateTime.UtcNow < deadline; i++)
        {
            obsA.Write(FakeIpv4(b.OverlayIp!, "stale-probe", src: a.OverlayIp)); // queued while no session exists, flushed once the relayed copy establishes it
            try { got = await arrivedAtB.Task.WaitAsync(TimeSpan.FromMilliseconds(300), cts.Token); } catch (TimeoutException) { }
        }

        Assert.NotNull(got); // payload reached B: raw copies died at TEST-NET and nothing else was ever sent to the server for this peer — only a dual-copied HsInit could open this session
        Assert.Equal("stale-probe", System.Text.Encoding.UTF8.GetString(got![20..]));

        Assert.Contains(diagA, l => l == $"udp: secure channel to {b.NodeIdHex} established"); // the session came up on A ...
        Assert.Contains(diagA, l => l.Contains($"HsInit -> {b.NodeIdHex}: dual-send (candidate + relay)")); // ... through task 01's dual-copy retry line, observed on A
        Assert.Contains(diagA, l => l.Contains($"direct to candidate endpoint {blackhole}")); // the raw send still goes out first — fallback is additive

        // No control-plane churn: neither side re-registered or dropped its control link (the fixture was never touched by this test).
        Assert.Empty(controlChurn);
        Assert.DoesNotContain(diagA, l => l.Contains("reconnect"));
    }

    [Fact]
    public async Task Peer_Restart_On_New_Udp_Port_Resumes_Traffic_And_Fresh_Endpoint_Wins()
    {
        // AC3 end-to-end: B restarts (full node recreation from the SAME minted config/keypair — new UDP socket ⇒ new
        // ephemeral port) and A recovers with no manual intervention; the fresh observed endpoint is A's most-recent entry.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, obsA) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, name: "restart-watcher");

        // B's identity is minted once and survives the restart — like a production client keeping its config across reboot.
        var (cfgB, kpB) = fx.Mint(name: "restarting-peer");
        MeshNode.Options BOpts() => new(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort), NetworkId: cfgB.Network, Name: cfgB.Name);

        var (tunB1, obsB1) = LoopbackTun.CreatePair();
        var b1 = new MeshNode(kpB, Convert.FromHexString(cfgB.PskHex), tunB1, BOpts());

        var firstAtB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB1.RunAsync((pkt, len, _) => { firstAtB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b1.StartAsync(cts.Token);

        // Traffic flows pre-restart (loopback endpoints are never direct targets, so this already rides the server relay —
        // what matters here is that sessions and directory entries on both sides are live).
        obsA.Write(FakeIpv4(b1.OverlayIp!, "pre-restart", src: a.OverlayIp));
        var pre = await firstAtB.Task.WaitAsync(TimeSpan.FromSeconds(8), cts.Token);
        Assert.Equal("pre-restart", System.Text.Encoding.UTF8.GetString(pre[20..]));

        // The endpoint A holds for B, learned from b1's WhoAmI probe — the one that goes stale when B restarts on a new port.
        var nodeId = b1.NodeIdHex;
        string? Observed() => fx.Server.SnapshotMembers().FirstOrDefault(m => m.NodeIdHex == nodeId)?.ObservedUdp; // "ip:port" as the server sees it, null until probed
        var oldObserved = Observed();
        Assert.NotNull(oldObserved);

        // Full node restart: dispose B entirely (control socket closes → server removes the member and A's PeerLeft handler
        // drops its whole peer record), then recreate a fresh MeshNode from the same minted config/keypair. New UDP socket ⇒ new ephemeral source port.
        await b1.DisposeAsync();
        await WaitUntilAsync(() => !a.GetPeers().Any(p => p.NodeIdHex == nodeId), cts.Token);

        var (tunB2, obsB2) = LoopbackTun.CreatePair();
        await using var b2 = new MeshNode(kpB, Convert.FromHexString(cfgB.PskHex), tunB2, BOpts()); // same identity: the server admits it and re-assigns its overlay IP

        var recoveredAtB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB2.RunAsync((pkt, len, _) => { recoveredAtB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);
        await b2.StartAsync(cts.Token);

        byte[]? got = null;
        var deadline = DateTime.UtcNow.AddSeconds(8); // no manual intervention on A: the join snapshot re-adds the peer and relay covers the data plane meanwhile
        for (int i = 0; got is null && DateTime.UtcNow < deadline; i++)
        {
            obsA.Write(FakeIpv4(b2.OverlayIp!, "post-restart", src: a.OverlayIp)); // dropped while A's directory still lacks the member — retried every iteration like a retrying app
            try { got = await recoveredAtB.Task.WaitAsync(TimeSpan.FromMilliseconds(300), cts.Token); } catch (TimeoutException) { }
        }

        Assert.NotNull(got); // traffic flows again with zero manual intervention on A ...
        Assert.Equal("post-restart", System.Text.Encoding.UTF8.GetString(got![20..]));

        // The fresh observed loopback port must be A's MOST-RECENT entry for the peer ("most recent wins"). Which channels feed that append: in this deterministic ordering (PeerLeft fully processed before b2 re-registers) it is RecordObserved's directory rebroadcast — a first observation of the new member rides only PeerJoined, no PunchHint. Had b2 registered before the server noticed b1 was gone, task 02's change fan-out would instead emit exactly one PunchHint; both channels append through the same AddEndpoint and the pre-existing client hint handler (unmodified). AC3's dedicated exactly-one-hint semantics live in PunchHintFanoutTests.
        await WaitUntilAsync(() => Observed() is not null && Observed() != oldObserved, cts.Token); // server sees b2 on a genuinely new port ...

        var fresh = Observed();
        Assert.NotNull(fresh);
        Assert.NotEqual(oldObserved, fresh); // the recreated node's UDP socket really did get a different ephemeral source port (the restart premise)

        var eps = a.GetEndpointsFor(nodeId);
        Assert.NotEmpty(eps);
        Assert.Equal(CoordinationServer.ParseEp(fresh!), eps[^1]); // ... and A appended it as its most-recent entry — the stale candidate can never win again
    }

    [Fact]
    public async Task PunchHint_Appends_Fresh_Port_And_Kicks_Handshake_Attempt_With_Zero_Tun_Writes()
    {
        // AC3 client half (plan stale-endpoint-handshake-deadlock): a REAL MeshNode applies the server-emitted PunchHint — appends its fresh port as the most-recent entry AND immediately attempts an HsInit with NO TUN write. Attribution is exact: StartHandshakeAsync has exactly two callers
        // (SendIpPacketAsync for queued traffic, and the PunchHint handler in ControlSupervisorAsync); obsA.Write never happens below so no packet can ever be queued, and the baseline guard proves zero handshake-attempt diag lines toward B before the spoofed probe — only the hint could have fired it.
        // Honest note: both PeerJoined and PunchHint carry X (RecordObserved broadcasts both on a change), but ONLY the hint triggers an immediate attempt — UpsertPeer never calls StartHandshakeAsync; "next direct send uses most-recent" is FirstRoutableEndpoint semantics already proven in test B above,
        // and loopback cannot host a non-loopback spoofed source so full NAT fidelity stays manual (plan AC5). Deviation from the task wording "traffic established": A↔B must NOT hold an open session at hint time — StartHandshakeAsync early-returns on SessionReady and no hook tears one down within bounded
        // waits, so with live traffic the kick is unobservable by construction; instead both nodes are LIVE (registered, directory synced) with real data-plane WhoAmI probe traffic keeping B's observation KNOWN — precisely what makes X a change worth fanning out (task 02), and exactly when the hint matters.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create(Psk);

        var (tunA, _) = LoopbackTun.CreatePair(); // NEVER written — A's TUN stays silent for the whole test: no queued traffic exists by construction
        var diagA = new ConcurrentQueue<string>();
        await using var a = fx.Node(tunA, name: "hint-watcher", with: o => o with { Diag = l => diagA.Enqueue(l), SendRouteTrace = StaleEndpointHandshakeTests.RouteTrace(diagA) });

        var (tunB, _) = LoopbackTun.CreatePair(); // B live but idle — no app traffic either direction
        await using var b = fx.Node(tunB, name: "hint-target");

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        string? Observed() => fx.Server.SnapshotMembers().FirstOrDefault(m => m.NodeIdHex == b.NodeIdHex)?.ObservedUdp; // null until B's first WhoAmI probe lands — the hint needs a KNOWN endpoint to change from (task 02)
        await WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == b.NodeIdHex) && Observed() is not null, cts.Token);

        var staleCandidate = new IPEndPoint(IPAddress.Parse("192.0.2.83"), 45007); // TEST-NET: the incident's non-loopback candidate — FirstRoutableEndpoint skips loopbacks and picks it while X (loopback) is skipped at send time
        a.AddTestEndpoint(b.NodeIdHex, staleCandidate);

        Assert.DoesNotContain(diagA, l => l.Contains($"udp: HsInit -> {b.NodeIdHex}") || l.Contains($"endpoints for {b.NodeIdHex}")); // baseline attribution: no attempt toward B without TUN writes (the keepalive sweep probes only pending/sessioned peers — none here)

        var realObserved = CoordinationServer.ParseEp(Observed()!);
        using var spoofer = new UdpClient(); // fresh ephemeral port X; its source endpoint becomes B's observed address on the server → task-02 fan-out (PunchHint + PeerJoined, both carrying X)
        await spoofer.SendAsync(Wire.Encode(UdpType.WhoAmI, Identity.FromDisplay(b.NodeIdHex), Array.Empty<byte>(), ReadOnlySpan<byte>.Empty),
            new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort), cts.Token);

        var x = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)spoofer.Client.LocalEndPoint!).Port); // loopback delivery: the server sees 127.0.0.1:X
        Assert.NotEqual(realObserved, x); // genuinely fresh port — B's own socket still holds Y (both bound simultaneously ⇒ distinct by construction)

        await WaitUntilAsync(() => a.GetEndpointsFor(b.NodeIdHex)[^1].Equals(x), cts.Token, 5_000); // 1. the client APPLIED the received PunchHint: fresh port is the most-recent entry ...

        // The kick may trail X's append by one control-loop beat (PeerJoined(X) and PunchHint ride the same stream — UpsertPeer can land first), so wait on it too rather than asserting instantly.
        await WaitUntilAsync(() => diagA.Any(l => l == $"udp: HsInit -> {b.NodeIdHex}: direct to candidate endpoint {staleCandidate}"), cts.Token, 3_000); // 2. ... and an immediate HsInit attempt followed (task-01's path, candidate-send diag) — with zero TUN writes only the hint handler could have fired it

        await Task.Delay(300, cts.Token); // settle: exactly ONE kick per single hint (Pending + retry-window dedupe any re-entry; PeerJoined carrying X rides the same stream but UpsertPeer never handshakes)
        Assert.Equal(1, diagA.Count(l => l.Contains($"udp: HsInit -> {b.NodeIdHex}")));

        // B's real WhoAmI loop (~every 10 s from node start — setup consumed only part of that window) reverts the observation to Y and fires a second hint; everything asserted above ran well inside it, which is why all waits are bounded.
    }
}
