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

    private static async Task WaitUntilAsync(Func<bool> condition, Func<string>? why = null, int timeoutMs = 15_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException(why is null ? "condition not met in time" : why());
            }

            await Task.Delay(25);
        }
    }

    /// <summary>The supervisor nulls the control client the moment a reconnect cycle starts — heartbeat "control=down" is
    /// the very gate the outage responder listens behind, so tests wait on exactly that signal.</summary>
    private static Task WaitForOutageAsync(MeshNode node) => WaitUntilAsync(() => node.FormatStatsHeartbeat(false).Contains("control=down"));

    [Fact]
    public async Task Directory_Changes_Land_In_The_Cache_And_An_Orphaned_Start_Restores_Them()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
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

    [Fact]
    public async Task In_Outage_A_HsInit_From_A_Recorded_Candidate_Gets_Its_HsReply_On_The_LAN()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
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
        var (pending, m1) = Handshake.Initiate(KeyPair.Generate().Private, kpA.Public);
        var frame = Wire.Encode(UdpType.HsInit, kpM.Id, Identity.FromDisplay(a.NodeIdHex), m1);
        sink.Send(frame, frame.Length, new IPEndPoint(IPAddress.Loopback, a.TestUdpPort));

        var got = await sink.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5), cts.Token); // throws on timeout — no answer IS the failure
        Assert.True(Wire.TryParse(got.Buffer, out var reply));
        Assert.Equal(UdpType.HsReply, reply.Type);
        Assert.True(reply.SrcId.AsSpan().SequenceEqual(Identity.FromDisplay(a.NodeIdHex)));
        pending.Complete(got.Buffer.AsSpan(37).ToArray()); // the handshake really completes: msg2 authenticates (37 = Wire's magic|type|srcId|dstId header)
        conn.Dispose();
    }

    [Fact]
    public async Task Outage_Handshakes_Off_Link_Or_Over_Budget_Are_Silent()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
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
            var (_, m1) = Handshake.Initiate(KeyPair.Generate().Private, against.Public);
            var frame = Wire.Encode(UdpType.HsInit, kpM.Id, Identity.FromDisplay(target.Port == offNode.TestUdpPort ? offNode.NodeIdHex : budgetNode.NodeIdHex), m1);
            sink.Send(frame, frame.Length, target);
        }

        Knock(new IPEndPoint(IPAddress.Loopback, offNode.TestUdpPort), kpOff); // on-link=NO — silence

        var first = sink.ReceiveAsync();
        Knock(new IPEndPoint(IPAddress.Loopback, budgetNode.TestUdpPort), kpB); // first knock to the budgeted node: answered
        Assert.True(first.Wait(5000), "the first in-budget outage handshake drew no reply");

        var second = sink.ReceiveAsync();
        Knock(new IPEndPoint(IPAddress.Loopback, budgetNode.TestUdpPort), kpB); // second knock inside the same minute: budget spent — silence
        Assert.False(second.Wait(1000), "the budget was spent yet a second handshake was answered");
        conn.Dispose();
    }

    [Fact]
    public async Task Cold_Peers_Shake_Hands_Over_The_LAN_When_The_Server_Dies()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = fx.Node(tunA, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink });
        await using var b = fx.Node(tunB, with: o => o with { Direct = true, LocalSubnetsProvider = LoopbackOnLink });
        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => MeshServerFixture.RelayReady(fx.Server, a, b)); // directories settled — NO traffic yet, so NO session exists

        a.TestInjectLanCandidates(b.NodeIdHex, [$"127.0.0.1:{b.TestUdpPort}"]);
        b.TestInjectLanCandidates(a.NodeIdHex, [$"127.0.0.1:{a.TestUdpPort}"]);

        var gotB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { gotB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await fx.Server.DisposeAsync(); // the outage begins: two cold peers, no relay, no directory events coming
        await Task.WhenAll(WaitForOutageAsync(a), WaitForOutageAsync(b));

        for (var i = 0; i < 20; i++) // keep offering packets: each re-initiates the (single) outage handshake until it lands
        {
            obsA.Write(FakeIpv4(b.OverlayIp!, $"outage-{i}", src: a.OverlayIp));
            if (await Task.WhenAny(gotB.Task, Task.Delay(500)) == gotB.Task)
            {
                var arrived = await gotB.Task;
                Assert.StartsWith("outage-", System.Text.Encoding.UTF8.GetString(arrived[20..]));
                Assert.True(b.DirectFramesReceived >= 1);
                return; // the whole exchange — handshake and data — happened on the LAN line with the server gone
            }
        }

        Assert.Fail("no direct session formed while the server was down");
    }

    [Fact]
    public async Task A_Departed_Member_Vanishes_From_The_Cache_With_Them()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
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
            await WaitUntilAsync(() => File.ReadAllText(cachePath).Contains(Identity.Display(kpM.Id)));

            conn.Dispose(); // departure -> PeerLeft everywhere
            await WaitUntilAsync(() => !File.ReadAllText(cachePath).Contains(Identity.Display(kpM.Id)));
            // and while the outage lasts the responder has nobody to answer for: unknown member = silence (task-03's gate, cache-backed)
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
