using System.Net;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;

namespace IdNet.Tests;

/// <summary>The PeerDirectory collaborator's registration-snapshot reconcile (#294 slice 4, spec #251), driven socket-free
/// through its ctor delegates: the snapshot is authoritative about MEMBERSHIP — a sessionless outage-cache zombie the
/// snapshot does not carry is pruned with its overlay mapping and a presence-left event — while the session guard keeps
/// an absent peer that HAS established a session (a mid-reconnect race, not a zombie).</summary>
public sealed class PeerDirectoryTests
{
    private static readonly string Self = new('0', 64);
    private static readonly string Zombie = new('a', 64);
    private static readonly string Live = new('b', 64);

    private static MeshNodeContext MakeCtx() => new()
    {
        NodeIdHex = Self,
        Opt = new MeshNode.Options(new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2)),
    };

    private static PeerEntry SnapshotEntry(string nodeIdHex, string overlayIp) =>
        new() { NodeIdHex = nodeIdHex, PubKeyHex = Convert.ToHexString(new byte[32]), OverlayIp = overlayIp };

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ApplySnapshot_Prunes_The_Sessionless_Zombie_With_Its_Mapping_And_A_Presence_Left()
    {
        var presence = new List<MeshPresence>();
        var dir = new PeerDirectory(MakeCtx(), () => ("100.64.0.2", "100.64.0.0/16"), presence.Add, null, () => TimeSpan.FromSeconds(60));

        // The outage-cache placeholder shape: identity and address, but no session was ever authenticated against it.
        dir.UpsertPeer(Zombie, new byte[32], "100.64.0.9", "ghost");
        Assert.True(dir.Peers.ContainsKey(Zombie));
        Assert.True(dir.IpToNode.ContainsKey(IPAddress.Parse("100.64.0.9")));

        // The next registration snapshot says the directory has no such member — it left while this node was offline.
        dir.ApplySnapshot([]);

        Assert.Empty(dir.Peers);                                        // the zombie is gone…
        Assert.Empty(dir.IpToNode);                                     // …with its overlay mapping (its address is up for reassignment)
        var left = Assert.Single(presence);                             // and the departure is visible exactly like a live PeerLeft
        Assert.Equal(Zombie, left.NodeIdHex);
        Assert.False(left.Joined);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ApplySnapshot_Keeps_An_Absent_Peer_With_An_Established_Session()
    {
        var presence = new List<MeshPresence>();
        var dir = new PeerDirectory(MakeCtx(), () => ("100.64.0.2", "100.64.0.0/16"), presence.Add, null, () => TimeSpan.FromSeconds(60));

        dir.UpsertPeer(Live, new byte[32], "100.64.0.8", "peer");
        var peer = dir.Peers[Live];
        peer.Send = new CipherState(new byte[32]); // an end-to-end session that outlived the server restart…
        peer.Recv = new CipherState(new byte[32]); // …both directions: SessionReady

        // The first re-registering node sees everyone else absent from the snapshot — pruning this entry would blackhole
        // the direction that kept its session; the guard holds until session teardown.
        dir.ApplySnapshot([]);

        Assert.True(dir.Peers.ContainsKey(Live));
        Assert.True(dir.IpToNode.ContainsKey(IPAddress.Parse("100.64.0.8")));
        Assert.Empty(presence); // no spurious departure — the guarded entry self-heals via the peer's PeerJoined
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ApplySnapshot_Reconfirms_A_Snapshot_Member_Without_Touching_Its_Session()
    {
        var presence = new List<MeshPresence>();
        var dir = new PeerDirectory(MakeCtx(), () => ("100.64.0.2", "100.64.0.0/16"), presence.Add, null, () => TimeSpan.FromSeconds(60));

        dir.UpsertPeer(Live, new byte[32], "100.64.0.8", "peer");
        var peer = dir.Peers[Live];
        peer.Send = new CipherState(new byte[32]);
        peer.Recv = new CipherState(new byte[32]);

        // Same member, same address, carried by the snapshot: upsert re-confirms it and the prune leaves it alone.
        dir.ApplySnapshot([SnapshotEntry(Live, "100.64.0.8")]);

        Assert.Same(peer, dir.Peers[Live]); // the entry — and its session — survive the reconcile untouched
        Assert.True(peer.SessionReady);
        Assert.Empty(presence);
    }

    // Spec #321 item 9: the outage cache is a whole-file rewrite, so a registration snapshot (or a restore) of N members must
    // write it once — not once per member on the control loop's thread — while a single live PeerJoined still writes it.
    private static PeerDirectory DirectoryWithCache(string cachePath)
    {
        var ctx = MakeCtx();
        ctx.Opt = ctx.Opt with { DirectoryCachePath = cachePath };
        return new PeerDirectory(ctx, () => ("100.64.0.2", "100.64.0.0/16"), null, null, () => TimeSpan.FromSeconds(60));
    }

    private static string MemberId(int i) => i.ToString("x64");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_50_Member_Snapshot_Writes_The_Outage_Cache_Once_And_A_Single_Join_Once_More()
    {
        var path = Path.Combine(TestTempDir.Create("mesh-cache"), $"idnet-mesh-cache-{Guid.NewGuid():N}.json");
        try
        {
            var dir = DirectoryWithCache(path);

            dir.ApplySnapshot([.. Enumerable.Range(1, 50).Select(i => SnapshotEntry(MemberId(i), $"100.64.1.{i}"))]);

            Assert.Equal(1, MeshDirectoryCache.WriteCount(path));
            Assert.Equal(50, MeshDirectoryCache.Load(path)!.Peers.Length); // the one write carries the whole snapshot

            dir.UpsertPeer(MemberId(51), new byte[32], "100.64.1.51", "late"); // the PeerJoined event path

            Assert.Equal(2, MeshDirectoryCache.WriteCount(path));
            Assert.Equal(51, MeshDirectoryCache.Load(path)!.Peers.Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Restoring_A_50_Member_Cache_Writes_It_Back_Once()
    {
        var path = Path.Combine(TestTempDir.Create("mesh-cache"), $"idnet-mesh-cache-{Guid.NewGuid():N}.json");
        try
        {
            var members = Enumerable.Range(1, 50)
                .Select(i => new CachedPeer(MemberId(i), Convert.ToHexString(new byte[32]), $"100.64.1.{i}", $"m{i}", null))
                .ToArray();
            MeshDirectoryCache.Save(path, new CachedDirectory("100.64.0.2", "100.64.0.0/16", members)); // the previous session's cache
            var dir = DirectoryWithCache(path);

            dir.RestoreFromCache();

            Assert.Equal(50, dir.Peers.Count);
            Assert.Equal(2, MeshDirectoryCache.WriteCount(path)); // the seed write above, plus exactly one for the restore
        }
        finally
        {
            File.Delete(path);
        }
    }
}
