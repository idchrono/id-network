using System.Collections.Concurrent;
using System.Net;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>Per-peer access control (plan mesh-inter-device-access): the matcher's semantics, and enforcement on a
/// live two-node mesh — blocked packets never arrive, are dropped silently (no ICMP back), and get counted.</summary>
public class MeshAccessControlTests
{

    // A 20-byte IPv4 header (IHL=5) with the destination at offset 16; payload starts at byte 20.
    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    // A TCP/UDP packet with a destination port: proto at byte 9, ports in the transport header (bytes 20-23 for IHL=5),
    // then an identifying payload from byte 24 on.
    private static byte[] FakeTransport(IPAddress dst, int proto, ushort srcPort, ushort dstPort, string payload, IPAddress? src = null)
    {
        var pkt = new byte[24 + payload.Length];
        pkt[0] = 0x45;
        pkt[9] = (byte)proto;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
        pkt[22] = (byte)(dstPort >> 8); pkt[23] = (byte)dstPort;
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(24));
        return pkt;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10_000)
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

    // ---- PeerAccessPolicy.Evaluate ----------------------------------------------------------

    [Fact]
    public void No_Rules_Allows_Everything()
    {
        var p = new PeerAccessPolicy();
        Assert.True(p.IsAllowed("aa", null));
        Assert.True(p.IsAllowed("aa", 22));
    }

    [Theory]
    [InlineData(null)]   // portless traffic (ICMP) — only wildcard rules can touch it
    [InlineData(80)]     // a random in-range port
    public void Wildcard_Block_Denies_All_Traffic_To_That_Peer(int? port)
    {
        var p = new PeerAccessPolicy([new PeerAccessRule("r", "aa", PeerAccessAction.Block)]);
        Assert.False(p.IsAllowed("aa", port));
        Assert.True(p.IsAllowed("bb", port)); // other peers are untouched
    }

    [Fact]
    public void Port_Range_Beats_Wildcard_And_Is_Inclusive()
    {
        var p = new PeerAccessPolicy([
            new PeerAccessRule("r1", "aa", PeerAccessAction.Block),
            new PeerAccessRule("r2", "aa", PeerAccessAction.Allow, [new PortRange(80, 90)]),
        ]);
        Assert.True(p.IsAllowed("aa", 80));   // range start — inclusive
        Assert.True(p.IsAllowed("aa", 90));   // range end — inclusive
        Assert.False(p.IsAllowed("aa", 79));  // just below the range -> wildcard block applies
        Assert.False(p.IsAllowed("aa", 91));  // just above it
        Assert.False(p.IsAllowed("aa", null));// portless traffic never matches a range rule
    }

    [Fact]
    public void Block_Wins_Ties_At_Equal_Specificity()
    {
        var p = new PeerAccessPolicy([
            new PeerAccessRule("r1", "aa", PeerAccessAction.Allow),
            new PeerAccessRule("r2", "aa", PeerAccessAction.Block),
        ]);
        Assert.False(p.IsAllowed("aa", 85)); // wildcard tie -> block wins (deny on ambiguity)

        var p2 = new PeerAccessPolicy([
            new PeerAccessRule("r1", "aa", PeerAccessAction.Allow, [new PortRange(80, 90)]),
            new PeerAccessRule("r2", "aa", PeerAccessAction.Block, [new PortRange(85, 95)]),
        ]);
        Assert.False(p2.IsAllowed("aa", 87)); // two range rules both hit -> tie -> block wins
    }

    [Fact]
    public void Node_Id_Match_Is_Case_Insensitive()
    {
        var p = new PeerAccessPolicy([new PeerAccessRule("r", "AABBCCDD", PeerAccessAction.Block)]);
        Assert.False(p.IsAllowed("aabbccdd", 22));
        Assert.False(p.IsAllowed("AAbBcCdD", null));
    }

    [Fact]
    public void All_Nodes_Block_Blocks_Any_Peer_And_Exact_Allow_Repermits_One()
    {
        var p = new PeerAccessPolicy([new PeerAccessRule("r1", PeerAccessRule.AllNodes, PeerAccessAction.Block)]);
        Assert.False(p.IsAllowed("aa", 22));   // any peer...
        Assert.False(p.IsAllowed("bb", null)); // ...any port or protocol (AC1)

        var p2 = new PeerAccessPolicy([
            new PeerAccessRule("r1", PeerAccessRule.AllNodes, PeerAccessAction.Block),
            new PeerAccessRule("r2", "aa", PeerAccessAction.Allow),
        ]);
        Assert.True(p2.IsAllowed("aa", 80));   // exact-node allow outranks "*" for every port...
        Assert.True(p2.IsAllowed("aa", null)); // ...and protocol (AC1)
        Assert.False(p2.IsAllowed("bb", 80)); // other peers stay blocked by the wildcard
    }

    [Fact]
    public void Exact_Port_Allow_Beats_Block_Star_And_Miss_Falls_Back_To_It()
    {
        var p = new PeerAccessPolicy([
            new PeerAccessRule("r1", PeerAccessRule.AllNodes, PeerAccessAction.Block),
            new PeerAccessRule("r2", "aa", PeerAccessAction.Allow, [new PortRange(22, 22)]),
        ]);
        Assert.True(p.IsAllowed("aa", 22));    // exact-node range hit beats "*" (AC2)
        Assert.False(p.IsAllowed("aa", 80));   // port miss on the exact rule does not suppress the "*" fallback
        Assert.False(p.IsAllowed("aa", null)); // ICMP at aa: a range never matches portless traffic -> "*" blocks
    }

    [Fact]
    public void Port_Specificity_Inside_All_Nodes_Scope()
    {
        var p = new PeerAccessPolicy([
            new PeerAccessRule("r1", PeerAccessRule.AllNodes, PeerAccessAction.Block),
            new PeerAccessRule("r2", PeerAccessRule.AllNodes, PeerAccessAction.Allow, [new PortRange(80, 90)]),
        ]);
        Assert.True(p.IsAllowed("aa", 85));    // range hit beats the wildcard block — same rule as for exact nodes
        Assert.False(p.IsAllowed("aa", 75));   // a range miss falls back to the other "*" rule (the block)
        Assert.False(p.IsAllowed("aa", null)); // portless traffic never matches a range -> "*" block applies

        var p2 = new PeerAccessPolicy([
            new PeerAccessRule("r1", PeerAccessRule.AllNodes, PeerAccessAction.Block),
            new PeerAccessRule("r2", PeerAccessRule.AllNodes, PeerAccessAction.Allow),
        ]);
        Assert.False(p2.IsAllowed("bb", 85)); // equal (scope, ports) tie -> Block wins (deny on ambiguity)
    }

    [Fact]
    public void All_Nodes_Sentinel_Is_Trim_Tolerant()
    {
        var p = new PeerAccessPolicy([new PeerAccessRule("r1", " * ", PeerAccessAction.Block)]); // hand-edited JSON spacing (AC: open question decision)
        Assert.False(p.IsAllowed("aa", 22)); // a padded "*" still counts as all-nodes
    }

    [Fact]
    public void All_Nodes_Sentinel_Can_Never_Equal_A_Real_Node_Id()
    {
        // Public-key hex ids are [0-9a-f], and '*' is not one of those characters, so the sentinel never matches a real node.
        Assert.DoesNotMatch("^[0-9a-f]+$", PeerAccessRule.AllNodes);
    }

    [Fact]
    public void SetRules_Swaps_The_Snapshot_Atomically()
    {
        var p = new PeerAccessPolicy([new PeerAccessRule("r1", "aa", PeerAccessAction.Block)]);
        Assert.False(p.IsAllowed("aa", 22));
        p.SetRules(null); // null clears — back to allow-all, no restart needed
        Assert.True(p.IsAllowed("aa", 22));
    }

    // ---- enforcement on a live two-node mesh --------------------------------------------------

    [Fact]
    public async Task Block_Rule_Drops_Packets_Silently_And_Counts_Them()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        var policy = new PeerAccessPolicy(); // starts empty: allow all — the baseline case
        await using var a = fx.Node(tunA, with: o => o with { Access = policy });
        await using var b = fx.Node(tunB);

        var receivedByB = new ConcurrentQueue<string>();
        _ = obsB.RunAsync((pkt, len, _) =>
        {
            if (len >= 20)
            {
                receivedByB.Enqueue(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, len - 20)));
            }

            return ValueTask.CompletedTask;
        }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => fx.RelayReady(a, b));

        // Baseline: no rules — the packet arrives.
        obsA.Write(FakeIpv4(b.OverlayIp!, "baseline", src: a.OverlayIp));
        await WaitUntilAsync(() => receivedByB.TryDequeue(out var got) && got == "baseline");
        Assert.Equal(0, a.GetTrafficStats().DropAccessBlocked);

        // Now block B wholesale — the very next packet must die silently (no ICMP back: obsA never sees anything).
        policy.SetRules([new PeerAccessRule("r1", b.NodeIdHex, PeerAccessAction.Block)]);
        var before = a.GetTrafficStats().DropAccessBlocked;
        obsA.Write(FakeIpv4(b.OverlayIp!, "blocked", src: a.OverlayIp));

        await Task.Delay(700); // generous: an allowed packet lands in well under this on loopback
        Assert.False(receivedByB.TryDequeue(out var leaked) && leaked == "blocked", "a blocked packet reached the peer");
        await WaitUntilAsync(() => a.GetTrafficStats().DropAccessBlocked >= before + 1);

        // And unblocking (clearing the rule set) restores delivery without any reconnect.
        policy.SetRules(null);
        obsA.Write(FakeIpv4(b.OverlayIp!, "after-unblock", src: a.OverlayIp));
        await WaitUntilAsync(() => receivedByB.TryDequeue(out var got2) && got2 == "after-unblock");
    }

    [Fact]
    public async Task Port_Specific_Allow_Overrides_A_Wildcard_Block()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        // The policy starts empty and is filled in once B's node id is known — the same live-swap path a UI edit takes.
        var policy = new PeerAccessPolicy();
        await using var a = fx.Node(tunA, with: o => o with { Access = policy });
        await using var b = fx.Node(tunB);

        var receivedByB = new ConcurrentQueue<string>();
        _ = obsB.RunAsync((pkt, len, _) =>
        {
            if (len >= 24)
            {
                receivedByB.Enqueue(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(24, len - 24)));
            }

            return ValueTask.CompletedTask;
        }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => fx.RelayReady(a, b));

        // Block everything to B except TCP/443 — the "allow one service" shape.
        policy.SetRules([
            new PeerAccessRule("r1", b.NodeIdHex, PeerAccessAction.Block),
            new PeerAccessRule("r2", b.NodeIdHex, PeerAccessAction.Allow, [new PortRange(443, 443)]),
        ]);

        obsA.Write(FakeTransport(b.OverlayIp!, proto: 6, srcPort: 50000, dstPort: 443, payload: "ok-443", src: a.OverlayIp)); // allowed by the range rule
        await WaitUntilAsync(() => receivedByB.TryDequeue(out var got) && got == "ok-443");

        obsA.Write(FakeTransport(b.OverlayIp!, proto: 6, srcPort: 50001, dstPort: 8080, payload: "blocked-8080", src: a.OverlayIp)); // wildcard block
        await Task.Delay(700);
        Assert.False(receivedByB.TryDequeue(out var leaked) && leaked == "blocked-8080", "a blocked packet reached the peer");

        obsA.Write(FakeIpv4(b.OverlayIp!, "portless", src: a.OverlayIp)); // portless traffic: a range rule can't match it -> wildcard block applies
        await Task.Delay(700);
        Assert.Equal(2, a.GetTrafficStats().DropAccessBlocked);
    }

    [Fact]
    public async Task A_Non_First_Fragment_Claiming_An_Allowed_Port_Is_Judged_Portless()
    {
        // Plan #268: IpV4.DstPort returns null for a non-first fragment — its transport header rode in the first
        // fragment, so the bytes at the port offset are payload. A crafted fragment must therefore never ride a
        // port-specific allow; only wildcard-port rules can judge it, exactly like portless traffic.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();

        var policy = new PeerAccessPolicy();
        await using var a = fx.Node(tunA, with: o => o with { Access = policy });
        await using var b = fx.Node(tunB);

        var receivedByB = new ConcurrentQueue<string>();
        _ = obsB.RunAsync((pkt, len, _) =>
        {
            if (len >= 24)
            {
                receivedByB.Enqueue(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(24, len - 24)));
            }

            return ValueTask.CompletedTask;
        }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        await WaitUntilAsync(() => fx.RelayReady(a, b));

        // The "allow one service" shape: block everything to B except TCP/443.
        policy.SetRules([
            new PeerAccessRule("r1", b.NodeIdHex, PeerAccessAction.Block),
            new PeerAccessRule("r2", b.NodeIdHex, PeerAccessAction.Allow, [new PortRange(443, 443)]),
        ]);

        // A real first fragment (MF set, offset 0) still carries the transport header — the allow admits it.
        var first = FakeTransport(b.OverlayIp!, proto: 6, srcPort: 50000, dstPort: 443, payload: "first-frag-443", src: a.OverlayIp);
        first[6] = 0x20; // MF set, fragment offset 0
        obsA.Write(first);
        await WaitUntilAsync(() => receivedByB.TryDequeue(out var got) && got == "first-frag-443");

        // A crafted non-first fragment encoding 443 in its first two payload bytes: the port reads as null, the range
        // rule cannot match it, the wildcard block decides — silently dropped and counted, exactly like portless traffic.
        var crafted = FakeTransport(b.OverlayIp!, proto: 6, srcPort: 50001, dstPort: 443, payload: "crafted-frag-443", src: a.OverlayIp);
        crafted[6] = 0x20; crafted[7] = 1; // MF set, fragment offset 1 (8 bytes) -> a non-first fragment
        var before = a.GetTrafficStats().DropAccessBlocked;
        obsA.Write(crafted);

        await Task.Delay(700); // generous: an allowed packet lands in well under this on loopback
        Assert.False(receivedByB.TryDequeue(out var leaked) && leaked == "crafted-frag-443", "a crafted non-first fragment rode a port-specific allow");
        await WaitUntilAsync(() => a.GetTrafficStats().DropAccessBlocked >= before + 1);
    }
}

/// <summary>The desktop client's AccessRuleStore (plan mesh-inter-device-access): dedupe, the atomic action flip with
/// conflict cleanup, node-wide removal, persistence round-trip, and hot-reload of external edits.</summary>
public class AccessRuleStoreTests : IDisposable
{
    private readonly string _dir;

    public AccessRuleStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "idnet-rules-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp cleanup */ }
    }

    private AccessRuleStore NewStore(string? name = null) => new(Path.Combine(_dir, name ?? "rules.json"));

    [Fact]
    public void Add_Duplicate_Returns_Null_And_Keeps_One_Rule()
    {
        using var s = NewStore();
        var r1 = s.Add("aa", PeerAccessAction.Block);
        Assert.NotNull(r1);
        Assert.Null(s.Add("AA", PeerAccessAction.Block)); // node id is case-insensitive; no ports on either side
        Assert.Single(s.Rules);

        // Same action + same ports in a different order are still the same rule.
        var r2 = s.Add("bb", PeerAccessAction.Allow, [new PortRange(80, 90), new PortRange(1, 2)]);
        Assert.NotNull(r2);
        Assert.Null(s.Add("bb", PeerAccessAction.Allow, [new PortRange(1, 2), new PortRange(80, 90)]));

        // A different action for the same node is a DIFFERENT rule (the matcher resolves ties).
        var r3 = s.Add("aa", PeerAccessAction.Allow);
        Assert.NotNull(r3);
    }

    [Fact]
    public void SetAction_Flips_In_Place_And_Drops_The_Conflicting_Same_Port_Rule()
    {
        using var s = NewStore();
        var blockAll = s.Add("aa", PeerAccessAction.Block)!;
        var allow22 = s.Add("aa", PeerAccessAction.Allow, [new PortRange(22, 22)])!;

        // Flipping the wildcard to allow keeps the port-22 rule (different ports — no conflict) and leaves a clean
        // all-allow state: nothing blocked anywhere for this peer.
        var flipped = s.SetAction(blockAll.Id, PeerAccessAction.Allow);
        Assert.NotNull(flipped);
        Assert.Equal(PeerAccessAction.Allow, flipped!.Action);
        Assert.Equal(2, s.Rules.Count); // wildcard allow + the port-22 allow (harmless duplicate of intent)
        Assert.True(s.Policy.IsAllowed("aa", 80));
        Assert.True(s.Policy.IsAllowed("aa", 22));

        // The real conflict: two same-port rules of opposite actions (Add only dedupes identical action+ports, so both
        // may coexist). Flipping one must drop its twin — otherwise the peer is left with an allow-all AND a block-all.
        var s2 = NewStore("conflict.json");
        var bAll = s2.Add("bb", PeerAccessAction.Block)!;
        s2.Add("bb", PeerAccessAction.Allow); // coexists: different action, same (wildcard) ports
        Assert.Equal(2, s2.Rules.Count);

        var flipped2 = s2.SetAction(bAll.Id, PeerAccessAction.Allow);
        Assert.NotNull(flipped2);
        Assert.Single(s2.Rules); // the twin was dropped by the flip — one clean wildcard allow remains
        Assert.True(s2.Policy.IsAllowed("bb", 80));

        Assert.Null(s2.SetAction("nope", PeerAccessAction.Block)); // unknown id — untouched
    }

    [Fact]
    public void Remove_By_Node_Id_Drops_Every_Rule_For_That_Node()
    {
        using var s = NewStore();
        s.Add("aa", PeerAccessAction.Block);
        s.Add("aa", PeerAccessAction.Allow, [new PortRange(22, 22)]);
        s.Add("bb", PeerAccessAction.Block);

        Assert.True(s.Remove("AA")); // case-insensitive node match removes BOTH of aa's rules
        var left = s.Rules;
        Assert.Single(left);
        Assert.Equal("bb", left[0].NodeId);

        Assert.False(s.Remove("aa")); // nothing left for that node
    }

    [Fact]
    public void Rules_Survive_A_Restart_Through_The_File()
    {
        var path = Path.Combine(_dir, "persist.json");
        using (var s1 = new AccessRuleStore(path))
        {
            Assert.NotNull(s1.Add("aa", PeerAccessAction.Block, [new PortRange(80, 90)]));
        }

        using var s2 = new AccessRuleStore(path); // a fresh process reads the same file back in
        var r = Assert.Single(s2.Rules);
        Assert.Equal(PeerAccessAction.Block, r.Action);
        Assert.NotNull(r.Ports);
        Assert.Contains(new PortRange(80, 90), r.Ports!);
    }

    [Fact]
    public void External_Edits_Are_Hot_Reloaded_Without_A_Reconnect()
    {
        var path = Path.Combine(_dir, "hot.json");
        using var s = new AccessRuleStore(path);
        Assert.Empty(s.Rules);

        // What the CLI's `access-rules add` writes: a plain JSON array next to/over the file.
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new List<PeerAccessRule>
        {
            new("r1", "aa", PeerAccessAction.Block),
        }));

        var deadline = DateTime.UtcNow.AddSeconds(5); // watcher debounce is ~150 ms; allow CI slowness
        while (s.Rules.Count == 0 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(25);
        }

        Assert.Single(s.Rules);
        Assert.False(s.Policy.IsAllowed("aa", null)); // the running policy picked it up — no restart, no reconnect
    }

    [Fact]
    public void A_Corrupt_File_Keeps_The_Last_Good_List()
    {
        var path = Path.Combine(_dir, "corrupt.json");
        using var s = new AccessRuleStore(path);
        Assert.NotNull(s.Add("aa", PeerAccessAction.Block));

        File.WriteAllText(path, "{ not json"); // a half-written / hand-broken file must not wipe memory
        Thread.Sleep(400); // let the watcher's debounce fire and fail to parse
        var r = Assert.Single(s.Rules);
        Assert.Equal("aa", r.NodeId);
    }
}
