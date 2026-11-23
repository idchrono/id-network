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

    [Fact]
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

    [Fact]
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

    [Fact]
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
}
