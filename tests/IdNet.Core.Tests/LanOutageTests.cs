using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan lan-direct #178, task 04: the OUTAGE mode. The directory persists to mesh-cache.json (atomic, 0600) so a
/// node can reopen peer sessions from the LAN while the server is unreachable — raw handshakes are answered ONLY during
/// the outage, ONLY from endpoints the directory recorded for the member they claim, on a token budget; a departed member
/// vanishes from the cache with them.</summary>
public class LanOutageTests
{
    private static readonly Func<IReadOnlyList<string>> LoopbackOnLink = () => ["127.0.0.0/8"];
    private static readonly Func<IReadOnlyList<string>> NotLoopback = () => ["10.200.0.0/16"];

    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    /// <summary>Spec #617: rides the shared <see cref="Wait"/> helper — the magic-ms deadline becomes a
    /// <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat; the `why` still names the wait on failure.</summary>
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

    /// <summary>The supervisor nulls the control client the moment a reconnect cycle starts — heartbeat "control=down" is
    /// the very gate the outage responder listens behind, so tests wait on exactly that signal.</summary>
    private static Task WaitForOutageAsync(MeshNode node) => WaitUntilAsync(() => node.FormatStatsHeartbeat(false).Contains("control=down"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Directory_Changes_Land_In_The_Cache_And_An_Orphaned_Start_Restores_Them()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-outage-{Guid.NewGuid():N}");
        var cachePath = Path.Combine(dir, "mesh-cache.json");
        try
        {
            var (tunA, _) = LoopbackTun.CreatePair();
            await using var a = fx.Node(tunA, with: o => o with { Direct = true, DirectoryCachePath = cachePath });
            await a.StartAsync(cts.Token);

            var (cfgM, kpM) = fx.Mint();
            var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kpM, Convert.FromHexString(cfgM.ServerPubHex), cfgM.Network, "cached-mate", cts.Token,
                lanAddresses: ["192.168.9.9:44444"]); // survives the server sanitizer — it must reach the cache verbatim
            Assert.NotNull(reg);
            await WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == Identity.Display(kpM.Id)));
            await WaitUntilAsync(() =>
                File.Exists(cachePath)
                && File.ReadAllText(cachePath).Contains(Identity.Display(kpM.Id))
                && File.ReadAllText(cachePath).Contains("192.168.9.9:44444"));

            Assert.True(File.Exists(cachePath));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(cachePath)); // owner-only: topology claims, like every other store
            }

            var text = File.ReadAllText(cachePath);
            Assert.Contains(Identity.Display(kpM.Id), text);
            Assert.Contains("192.168.9.9:44444", text);

            // The orphaned start: same cache, no server to dial — RestoreFromCache seeds the directory BEFORE the (failing)
            // dial, so the outage responder has a world to speak from; the node knows its cached mates.
            var (tunO, _) = LoopbackTun.CreatePair();
            await using var orphan = new MeshNode(KeyPair.Generate(), fx.ServerKey.Public, tunO, new MeshNode.Options(
                new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 1),
                NetworkId: "default", Name: "orphan", Direct: true, DirectoryCachePath: cachePath));
            await Assert.ThrowsAnyAsync<Exception>(() => orphan.StartAsync(cts.Token)); // the dial still surfaces — an outage node keeps retrying exactly like today
            var cached = Assert.Single(orphan.GetPeers(), p => p.NodeIdHex == Identity.Display(kpM.Id));
            Assert.Equal("cached-mate", cached.Name);
            conn.Dispose();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task In_Outage_A_HsInit_From_A_Recorded_Candidate_Gets_Its_HsReply_On_The_LAN()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // #712: widened from 60 s — the HsReply wait now carries the 26 s stall class; the cts must outlast the sum of the waits
        await using var fx = MeshServerFixture.Create();
        var (cfgA, kpA) = fx.Mint("outage-responder");
        var (tun, _) = LoopbackTun.CreatePair();
        await using var a = new MeshNode(kpA, Convert.FromHexString(cfgA.ServerPubHex), tun, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
            NetworkId: cfgA.Network, Name: cfgA.Name, Direct: true, LocalSubnetsProvider: LoopbackOnLink));
        await a.StartAsync(cts.Token);

        var (cfgM, kpM) = fx.Mint();
        var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kpM, Convert.FromHexString(cfgM.ServerPubHex), cfgM.Network, "would-be-mate", cts.Token);
        Assert.NotNull(reg);
        await WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == Identity.Display(kpM.Id)));
        a.TestInjectLanCandidates(Identity.Display(kpM.Id), ["127.0.0.1:19999"]); // the responder gate compares ADDRESSES: any port of this source qualifies

        await fx.Server.DisposeAsync(); // the outage begins
        await WaitForOutageAsync(a);

        using var sink = new UdpClient(AddressFamily.InterNetwork);
        sink.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var (pending, m1) = Handshake.Initiate(kpM.Private, kpA.Public); // the honest claimer: m1 carries kpM's OWN static (#212 gate)
        var frame = Wire.Encode(UdpType.HsInit, kpM.Id, Identity.FromDisplay(a.NodeIdHex), m1);
        sink.Send(frame, frame.Length, new IPEndPoint(IPAddress.Loopback, a.TestUdpPort));

        var got = await sink.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(46), cts.Token); // #712: widened from 20 s to carry the 26 s stall class — a stalled HsReply continuation under heavier-than-gate contention would read as no answer
        Assert.True(Wire.TryParse(got.Buffer, out var reply));
        Assert.Equal(UdpType.HsReply, reply.Type);
        Assert.True(reply.SrcId.AsSpan().SequenceEqual(Identity.FromDisplay(a.NodeIdHex)));
        pending.Complete(got.Buffer.AsSpan(37).ToArray()); // the handshake really completes: msg2 authenticates (37 = Wire's magic|type|srcId|dstId header)
        conn.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Claimed_Static_That_Is_Not_The_Senders_Is_Silent_And_Leaves_The_Peer_Entry_Intact()
    {
        // #212 (direct LAN path): m1 does not prove the initiator's static — a member can claim ANY
        // key under its own id. The responder compares the claimed key's fingerprint with the authenticated source
        // id: mismatch is dropped silently, NEVER reaches GetOrCreatePeer, and the peer entry is left as the
        // directory made it — the following honest handshake of the same member still establishes its session.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var (cfgA, kpA) = fx.Mint("guard-responder");
        var (tun, _) = LoopbackTun.CreatePair();
        await using var a = new MeshNode(kpA, Convert.FromHexString(cfgA.ServerPubHex), tun, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
            NetworkId: cfgA.Network, Name: cfgA.Name, Direct: true, LocalSubnetsProvider: LoopbackOnLink));
        await a.StartAsync(cts.Token);

        var (cfgM, kpM) = fx.Mint();
        var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kpM, Convert.FromHexString(cfgM.ServerPubHex), cfgM.Network, "claimant", cts.Token);
        Assert.NotNull(reg);
        await WaitUntilAsync(() => a.GetPeers().Any(p => p.NodeIdHex == Identity.Display(kpM.Id)));
        a.TestInjectLanCandidates(Identity.Display(kpM.Id), ["127.0.0.1:19999"]);

        await fx.Server.DisposeAsync(); // the outage begins
        await WaitForOutageAsync(a);

        using var sink = new UdpClient(AddressFamily.InterNetwork);
        sink.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        // The forged claim: kpM's id, a throwaway static — everything about the frame authenticates, only the
        // claimed identity is poison.
        var bogus = KeyPair.Generate();
        var (_, forgedM1) = Handshake.Initiate(bogus.Private, kpA.Public);
        var forged = Wire.Encode(UdpType.HsInit, kpM.Id, Identity.FromDisplay(a.NodeIdHex), forgedM1);
        sink.Send(forged, forged.Length, new IPEndPoint(IPAddress.Loopback, a.TestUdpPort));

        var echo = sink.ReceiveAsync(); // ONE receive task: it also catches the honest reply below (a second concurrent receive would starve)
        var winner = await Task.WhenAny(echo, Task.Delay(2000)); // WhenAny does not consume echo — the honest reply below rides the same task
        Assert.True(winner != echo, "a claimed static that is not the sender's drew an HsReply — the fingerprint gate did not hold");

        // The honest claim under the same id still gets its session — the entry was never poisoned:
        var (pending, honestM1) = Handshake.Initiate(kpM.Private, kpA.Public);
        var honest = Wire.Encode(UdpType.HsInit, kpM.Id, Identity.FromDisplay(a.NodeIdHex), honestM1);
        sink.Send(honest, honest.Length, new IPEndPoint(IPAddress.Loopback, a.TestUdpPort));
        var got = await echo.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.True(Wire.TryParse(got.Buffer, out var reply));
        Assert.Equal(UdpType.HsReply, reply.Type);
        pending.Complete(got.Buffer.AsSpan(37).ToArray());
        conn.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Forged_Claim_Relayed_Through_The_Server_Is_Dropped_At_The_Target()
    {
        // #212 (relay path): the server relays session-sealed frames, so any member can steer an HsInit to a peer
        // under its own authenticated id — claiming a foreign static must be silent AT THE TARGET: no HsReply ever
        // travels back, and nothing is bound (the gate throws before any peer entry is created or updated).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var (cfgA, kpA) = fx.Mint("relay-target");
        var (tun, _) = LoopbackTun.CreatePair();
        await using var a = new MeshNode(kpA, Convert.FromHexString(cfgA.ServerPubHex), tun, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
            NetworkId: cfgA.Network, Name: cfgA.Name));
        await a.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, a), () => "A's udp session never became relay-able");

        var (cfgM, kpM) = fx.Mint();
        var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kpM, Convert.FromHexString(cfgM.ServerPubHex), cfgM.Network, "claimant", cts.Token);
        Assert.NotNull(reg);
        using var sock = new UdpClient(AddressFamily.InterNetwork);
        sock.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var serverEp = new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort);
        await sock.SendAsync(conn.SealDatagram(UdpType.WhoAmI, kpM.Id, [], []), serverEp, cts.Token); // opens M's session: replies relay back to THIS socket
        _ = await sock.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(20), cts.Token); // WhoAmIResp

        var bogus = KeyPair.Generate();
        var (_, forgedM1) = Handshake.Initiate(bogus.Private, kpA.Public);
        await sock.SendAsync(conn.SealDatagram(UdpType.HsInit, kpM.Id, Identity.FromDisplay(a.NodeIdHex), forgedM1), serverEp, cts.Token);
        var echo = sock.ReceiveAsync(); // ONE receive task; the honest reply below arrives on it
        var winner = await Task.WhenAny(echo, Task.Delay(2000));
        Assert.True(winner != echo, "the target answered a handshake whose claimed static is not the sender's id");

        // The honest claim of the same member completes through the very same relay: session keys real on both sides.
        var (pending, honestM1) = Handshake.Initiate(kpM.Private, kpA.Public);
        await sock.SendAsync(conn.SealDatagram(UdpType.HsInit, kpM.Id, Identity.FromDisplay(a.NodeIdHex), honestM1), serverEp, cts.Token);
        var got = await echo.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.True(conn.TryOpenDatagram(got.Buffer, out var env));
        Assert.Equal(UdpType.HsReply, env.Type);
        pending.Complete(env.Body.ToArray()); // m2 authenticates — the target really holds the honest keys
        conn.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Outage_Handshakes_Off_Link_Or_Over_Budget_Are_Silent()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        // Two responders: one never considers loopback on-link (off-link source), one grants a single handshake a minute.
        var (cfgOff, kpOff) = fx.Mint("off-link");
        var (tunOff, _) = LoopbackTun.CreatePair();
        await using var offNode = new MeshNode(kpOff, Convert.FromHexString(cfgOff.ServerPubHex), tunOff, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
            NetworkId: cfgOff.Network, Name: cfgOff.Name, Direct: true, LocalSubnetsProvider: NotLoopback));
        await offNode.StartAsync(cts.Token);

        var (cfgB, kpB) = fx.Mint("budgeted");
        var (tunB, _) = LoopbackTun.CreatePair();
        await using var budgetNode = new MeshNode(kpB, Convert.FromHexString(cfgB.ServerPubHex), tunB, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
            NetworkId: cfgB.Network, Name: cfgB.Name, Direct: true, LocalSubnetsProvider: LoopbackOnLink,
            DirectHsPerSourcePerMinute: 1));
        await budgetNode.StartAsync(cts.Token);

        var (cfgM, kpM) = fx.Mint();
        var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kpM, Convert.FromHexString(cfgM.ServerPubHex), cfgM.Network, "knocker", cts.Token);
        Assert.NotNull(reg);
        var mHex = Identity.Display(kpM.Id);
        await WaitUntilAsync(
            () => offNode.GetPeers().Any(p => p.NodeIdHex == mHex) && budgetNode.GetPeers().Any(p => p.NodeIdHex == mHex),
            () => $"off=[{string.Join(",", offNode.GetPeers().Select(p => p.NodeIdHex))}] budget=[{string.Join(",", budgetNode.GetPeers().Select(p => p.NodeIdHex))}] want={mHex} offCtl={offNode.FormatStatsHeartbeat(false)} budgetCtl={budgetNode.FormatStatsHeartbeat(false)}"); // both directories carry the knocker
        offNode.TestInjectLanCandidates(mHex, ["127.0.0.1:19999"]); // candidate present but its address is not on any of THIS node's subnets
        budgetNode.TestInjectLanCandidates(mHex, ["127.0.0.1:19999"]);

        await fx.Server.DisposeAsync();
        await Task.WhenAll(WaitForOutageAsync(offNode), WaitForOutageAsync(budgetNode));

        using var sink = new UdpClient(AddressFamily.InterNetwork);
        sink.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        void Knock(IPEndPoint target, KeyPair against)
        {
            var (_, m1) = Handshake.Initiate(kpM.Private, against.Public); // honest claimer — the fingerprint gate (#212) admits it under kpM's id
            var frame = Wire.Encode(UdpType.HsInit, kpM.Id, Identity.FromDisplay(target.Port == offNode.TestUdpPort ? offNode.NodeIdHex : budgetNode.NodeIdHex), m1);
            sink.Send(frame, frame.Length, target);
        }

        Knock(new IPEndPoint(IPAddress.Loopback, offNode.TestUdpPort), kpOff); // on-link=NO — silence

        var first = sink.ReceiveAsync();
        Knock(new IPEndPoint(IPAddress.Loopback, budgetNode.TestUdpPort), kpB); // first knock to the budgeted node: answered
        var answered = await Task.WhenAny(first, Task.Delay(20_000));
        Assert.True(ReferenceEquals(first, answered), "the first in-budget outage handshake drew no reply"); // Same carries no message overload — ReferenceEquals keeps the original message

        var second = sink.ReceiveAsync();
        Knock(new IPEndPoint(IPAddress.Loopback, budgetNode.TestUdpPort), kpB); // second knock inside the same minute: budget spent — silence
        var winner = await Task.WhenAny(second, Task.Delay(1000));
        Assert.True(winner != second, "the budget was spent yet a second handshake was answered");
        conn.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cold_Peers_Shake_Hands_Over_The_LAN_When_The_Server_Dies()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // #554: the ceiling outlasts the handshake budget below — a loaded box must not cut the wait short
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink });
        // #554: the responder budget is not what this test soaks — Outage_Handshakes_Off_Link_Or_Over_Budget_Are_Silent
        // covers it — so widen it: the re-initiation cadence below must be able to knock until the session lands.
        await using var b = fx.Node(tunB, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink, DirectHsPerSourcePerMinute = 120, DirectHsGlobalPerMinute = 120 });
        a.HandshakeRetryWindow = TimeSpan.FromSeconds(1); // #554: the 8 s default fits only ~3 re-initiations in the budget below — under load a starved responder eats the whole window; re-initiate on the write cadence instead
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, a, b)); // directories settled — NO traffic yet, so NO session exists

        a.TestInjectLanCandidates(b.NodeIdHex, [$"127.0.0.1:{b.TestUdpPort}"]);
        b.TestInjectLanCandidates(a.NodeIdHex, [$"127.0.0.1:{a.TestUdpPort}"]);

        var gotB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { gotB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await fx.Server.DisposeAsync(); // the outage begins: two cold peers, no relay, no directory events coming
        await Task.WhenAll(WaitForOutageAsync(a), WaitForOutageAsync(b));

        // keep offering packets: each rewrite re-drives the (single) outage handshake until it lands. The wait is
        // outcome-based — it polls for the landing — and the budget below only bounds it: at the 1 s re-initiation
        // cadence it covers ~86 attempts, so a loaded box that starves or loses a few attempts still lands the rest
        // (#554). #712: the budget now carries the 26 s stall class (60 s → 86 s) — under heavier-than-gate contention
        // the handshake continuation stalls and a 60 s ceiling could expire before the session lands. A handshake that
        // never lands — the genuine regression this test guards — still fails it.
        Assert.True(await MeshEgressTestSupport.WriteUntilAsync(
            obsA, [FakeIpv4(b.OverlayIp!, "outage-0", src: a.OverlayIp)],
            () => gotB.Task.IsCompleted, TimeSpan.FromSeconds(86)), // #712: 60 s + 26 s stall class
            "no direct session formed while the server was down");
        var arrived = await gotB.Task;
        Assert.StartsWith("outage-", System.Text.Encoding.UTF8.GetString(arrived[20..]));
        Assert.True(b.DirectFramesReceived >= 1); // the whole exchange — handshake and data — happened on the LAN line with the server gone
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Departed_Member_Vanishes_From_The_Cache_With_Them()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-outage-{Guid.NewGuid():N}");
        var cachePath = Path.Combine(dir, "mesh-cache.json");
        Directory.CreateDirectory(dir);
        try
        {
            var (tunA, _) = LoopbackTun.CreatePair();
            await using var a = fx.Node(tunA, with: o => o with { Direct = true, DirectoryCachePath = cachePath });
            await a.StartAsync(cts.Token);
            var (cfgM, kpM) = fx.Mint();
            var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kpM, Convert.FromHexString(cfgM.ServerPubHex), cfgM.Network, "leaver", cts.Token);
            Assert.NotNull(reg);
            await WaitUntilAsync(() => File.Exists(cachePath) && File.ReadAllText(cachePath).Contains(Identity.Display(kpM.Id)));

            conn.Dispose(); // departure -> PeerLeft everywhere
            await WaitUntilAsync(() => File.Exists(cachePath) && !File.ReadAllText(cachePath).Contains(Identity.Display(kpM.Id)));
            // and while the outage lasts the responder has nobody to answer for: unknown member = silence (task-03's gate, cache-backed)
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Member_That_Left_While_Offline_Is_Pruned_On_ReRegistration()
    {
        // #251: the outage cache re-seeds the directory at start, but the registration snapshot is authoritative — a
        // member that left while this node was offline never received its PeerLeft, so the first registration after
        // (re)connecting prunes it with the same departure bookkeeping the live broadcast does. Snapshot peers are
        // reconciled, not replaced: they keep their directory state, and NO presence event fires for them.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var fx = MeshServerFixture.Create();
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-outage-{Guid.NewGuid():N}");
        var cachePath = Path.Combine(dir, "mesh-cache.json");
        Directory.CreateDirectory(dir);
        try
        {
            var (cfgA, kpA) = fx.Mint("keeper");
            var serverPub = Convert.FromHexString(cfgA.ServerPubHex);
            MeshNode.Options Opts(Action<string, IReadOnlyList<IPAddress>>? onDirect) => new(
                new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
                NetworkId: cfgA.Network, Name: cfgA.Name, Direct: true, DirectoryCachePath: cachePath, DirectEndpointsChanged: onDirect);

            var (tunA, _) = LoopbackTun.CreatePair();
            var a1 = new MeshNode(kpA, serverPub, tunA, Opts(null));
            await a1.StartAsync(cts.Token);

            var (cfgB, kpB) = fx.Mint();
            var (connB, regB, _) = await ControlClient.RawRegisterAsync(fx.Server, kpB, serverPub, cfgB.Network, "leaver", cts.Token, lanAddresses: ["192.168.9.9:44444"]);
            Assert.NotNull(regB);
            var (cfgC, kpC) = fx.Mint();
            var (connC, regC, _) = await ControlClient.RawRegisterAsync(fx.Server, kpC, serverPub, cfgC.Network, "stayer", cts.Token, lanAddresses: ["192.168.7.7:45555"]);
            Assert.NotNull(regC);
            var bHex = Identity.Display(kpB.Id);
            var cHex = Identity.Display(kpC.Id);
            await WaitUntilAsync(() =>
                a1.GetPeers().Any(p => p.NodeIdHex == bHex)
                && a1.GetPeers().Any(p => p.NodeIdHex == cHex)
                && File.Exists(cachePath)
                && File.ReadAllText(cachePath).Contains(bHex)
                && File.ReadAllText(cachePath).Contains(cHex));

            await a1.DisposeAsync(); // A goes offline: its view — B and C — sits frozen in the outage cache

            connB.Dispose(); // B leaves WHILE A is offline — the PeerLeft broadcast reaches nobody
            await WaitUntilAsync(() => !fx.Server.SnapshotMembers().Any(m => m.NodeIdHex == bHex), () => "the server never noticed B's departure");

            var directA2 = new ConcurrentQueue<string>();
            var presenceA2 = new ConcurrentQueue<string>();
            var (tunA2, _) = LoopbackTun.CreatePair();
            await using var a2 = new MeshNode(kpA, serverPub, tunA2, Opts((peer, ips) => directA2.Enqueue($"{peer}={string.Join("+", ips)}")));
            a2.PeerPresenceChanged += p => presenceA2.Enqueue($"{(p.Joined ? "join" : "left")} {p.NodeIdHex}");
            Assert.Contains(bHex, File.ReadAllText(cachePath)); // precondition: the cache still carries the zombie

            await a2.StartAsync(cts.Token); // the restore seeds B and C; the registration snapshot carries only C

            // Directory: B is gone — and it announced its departure exactly once, with its escape routes retired empty.
            Assert.DoesNotContain(a2.GetPeers(), p => p.NodeIdHex == bHex);
            Assert.Equal(1, presenceA2.Count(e => e == $"left {bHex}"));
            Assert.Contains($"{bHex}=", directA2);
            // Snapshot peers keep their state: C stays, hostnamed, with NO presence event of any kind — no flapping.
            Assert.DoesNotContain(presenceA2, e => e.Contains(cHex, StringComparison.Ordinal));
            var stayed = Assert.Single(a2.GetPeers(), p => p.NodeIdHex == cHex);
            Assert.Equal("stayer", stayed.Name); // its directory state (device name from registration) survived the reconcile
            // The written cache has no B entry but keeps C with its LAN claim (the snapshot data survived the reconcile).
            var cache = File.ReadAllText(cachePath);
            Assert.DoesNotContain(bHex, cache);
            Assert.Contains(cHex, cache);
            Assert.Contains("192.168.7.7:45555", cache);
            connC.Dispose();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Outage_Responder_That_Yields_Delivers_Its_Queued_Packets()
    {
        // #431 (outage path): the same simultaneous open with the control link down. N (lower static key, Direct)
        // queues a packet and bare-sends its HsInit to the peer's recorded LAN candidate; M (higher key, driven by
        // the test from its own socket) answers with its own bare HsInit — N yields, replies HsReply on the LAN,
        // and the queued packet must ride a bare Data frame back to M's candidate endpoint (the relay copy went to
        // the dead server, so only the LAN line can deliver it).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        // The outage responder's tie-break makes the LOWER static key the responder: N must hold it.
        var (cfg1, kp1) = fx.Mint("outage-yielding");
        var (cfg2, kp2) = fx.Mint("outage-peer");
        var (cfgN, kpN, cfgM, kpM) = kp1.Public.AsSpan().SequenceCompareTo(kp2.Public) <= 0
            ? (cfg1, kp1, cfg2, kp2)
            : (cfg2, kp2, cfg1, kp1);

        var (tunN, obsN) = LoopbackTun.CreatePair();
        await using var n = new MeshNode(kpN, Convert.FromHexString(cfgN.ServerPubHex), tunN, new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort),
            NetworkId: cfgN.Network, Name: cfgN.Name, Direct: true, LocalSubnetsProvider: LoopbackOnLink));
        await n.StartAsync(cts.Token);

        var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kpM, Convert.FromHexString(cfgM.ServerPubHex), cfgM.Network, "outage-peer", cts.Token);
        Assert.NotNull(reg);
        var mHex = Identity.Display(kpM.Id);
        await WaitUntilAsync(() => n.GetPeers().Any(p => p.NodeIdHex == mHex));

        // M's candidate endpoint is its own socket: the outage responder's bare frames land here.
        using var sink = new UdpClient(AddressFamily.InterNetwork);
        sink.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var sinkPort = ((IPEndPoint)sink.Client.LocalEndPoint!).Port;
        n.TestInjectLanCandidates(mHex, [$"127.0.0.1:{sinkPort}"]);

        await fx.Server.DisposeAsync(); // the outage begins
        await WaitForOutageAsync(n);

        // The packet is written AFTER the outage begins: N queues it, and its bare HsInit goes to M's candidate.
        obsN.Write(FakeIpv4(IPAddress.Parse(reg.AssignedIp), "queued-outage", src: n.OverlayIp));

        var gotInit = await sink.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
        Assert.True(Wire.TryParse(gotInit.Buffer, out var envInit));
        Assert.Equal(UdpType.HsInit, envInit.Type); // N's bare outage handshake reached M's candidate
        Assert.True(envInit.SrcId.AsSpan().SequenceEqual(Identity.FromDisplay(n.NodeIdHex)));

        // M answers with its own bare HsInit — the simultaneous open on the LAN line.
        var (pending, m1) = Handshake.Initiate(kpM.Private, kpN.Public);
        var mFrame = Wire.Encode(UdpType.HsInit, kpM.Id, Identity.FromDisplay(n.NodeIdHex), m1);
        sink.Send(mFrame, mFrame.Length, new IPEndPoint(IPAddress.Loopback, n.TestUdpPort));

        var gotReply = await sink.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
        Assert.True(Wire.TryParse(gotReply.Buffer, out var envReply));
        Assert.Equal(UdpType.HsReply, envReply.Type);
        var done = pending.Complete(envReply.Body.ToArray()); // the responder keys are real on M's side

        // #431: the yielding outage responder drains its queue — the queued packet rides a bare Data frame to the
        // candidate endpoint within 5 s.
        var gotData = await sink.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
        Assert.True(Wire.TryParse(gotData.Buffer, out var envData));
        Assert.Equal(UdpType.Data, envData.Type);
        var ip = new CipherState(done.RecvKey!).Open(envData.Body.ToArray());
        Assert.NotNull(ip);
        Assert.Equal("queued-outage", System.Text.Encoding.UTF8.GetString(ip![20..]));
        Assert.True(n.DirectFramesReceived >= 1); // the exchange happened on the LAN line, the server gone
        conn.Dispose();
    }
}
