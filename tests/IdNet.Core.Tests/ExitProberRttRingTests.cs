using System.Net;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;

namespace IdNet.Tests;

/// <summary>The ExitProber collaborator's ring discipline (#294 slice 3, plan #190), driven directly through its two
/// ctor delegates: re-targeting the probe to another exit node drops the old node's samples — a snapshot never mixes
/// samples from two exits — and a late reply stamped for the old target is swallowed, never folded into the new ring.</summary>
public sealed class ExitProberRttRingTests
{
    private static Peer MakePeer(string nodeIdHex, string overlayIp) =>
        new(new byte[32]) { NodeIdHex = nodeIdHex, OverlayIp = IPAddress.Parse(overlayIp) };

    private static MeshNodeContext MakeCtx() => new()
    {
        Opt = new MeshNode.Options(new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2)),
    };

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Retargeting_The_Exit_Probe_Drops_The_Old_Ring_And_Its_Outstanding_Stamp()
    {
        var ctx = MakeCtx();
        var ourIp = IPAddress.Parse("10.200.0.2");
        var peerA = MakePeer(new string('a', 64), "10.200.0.3");
        var peerB = MakePeer(new string('b', 64), "10.200.0.4");
        ExitProbeTarget? target = new(ourIp, peerA, peerA.OverlayIp!);
        var sent = new List<(Peer Peer, byte[] Packet)>();

        var prober = new ExitProber(ctx, () => target, (peer, packet, _) => { sent.Add((peer, packet)); return Task.CompletedTask; });

        // One measured round to exit A: the probe goes out stamped, the kernel answer lands as a sample naming A.
        await prober.ProbeAsync(CancellationToken.None);
        Assert.Equal(peerA, Assert.Single(sent).Peer);
        Assert.True(IcmpProbe.IsPeerEchoRequest(sent[0].Packet));
        prober.RecordReply(peerA.NodeIdHex, peerA.OverlayIp, IcmpProbe.BuildPeerKernelReply(peerA.OverlayIp!, ourIp));
        var snap = prober.Snapshot();
        Assert.NotNull(snap);
        Assert.Equal(peerA.NodeIdHex, snap!.NodeIdHex);
        Assert.NotNull(snap.LastMs);

        // The effective exit changes: the ring restarts empty under the new name, and the in-flight stamp dies with it.
        target = new ExitProbeTarget(ourIp, peerB, peerB.OverlayIp!);
        await prober.ProbeAsync(CancellationToken.None);
        Assert.Equal(2, sent.Count);
        Assert.Null(prober.Snapshot()); // samples of the old exit are gone — nothing mixed

        // A late answer from A, whose stamp the retarget already cleared, must not attribute to the new ring either.
        prober.RecordReply(peerA.NodeIdHex, peerA.OverlayIp, IcmpProbe.BuildPeerKernelReply(peerA.OverlayIp!, ourIp));
        Assert.Null(prober.Snapshot());

        // …one probe, one answer: the swallowed late reply consumed the outstanding stamp, so B's own answer opens the
        // new ring only from the next probe's stamp.
        await prober.ProbeAsync(CancellationToken.None); // same target — the ring survives, no retarget
        Assert.Equal(3, sent.Count);
        prober.RecordReply(peerB.NodeIdHex, peerB.OverlayIp, IcmpProbe.BuildPeerKernelReply(peerB.OverlayIp!, ourIp));
        var fresh = prober.Snapshot();
        Assert.NotNull(fresh);
        Assert.Equal(peerB.NodeIdHex, fresh!.NodeIdHex);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Nothing_Measurable_Sends_Nothing_And_Clears_The_Ring()
    {
        var ctx = MakeCtx();
        var peerA = MakePeer(new string('a', 64), "10.200.0.3");
        ExitProbeTarget? target = new(IPAddress.Parse("10.200.0.2"), peerA, peerA.OverlayIp!);
        int sends = 0;
        var prober = new ExitProber(ctx, () => target, (_, _, _) => { sends++; return Task.CompletedTask; });

        await prober.ProbeAsync(CancellationToken.None);
        prober.RecordReply(peerA.NodeIdHex, peerA.OverlayIp, IcmpProbe.BuildPeerKernelReply(peerA.OverlayIp!, IPAddress.Parse("10.200.0.2")));
        Assert.NotNull(prober.Snapshot());

        target = null; // the façade's gate says nothing is measurable (exit role, no tunnel, no gateway advertises)
        await prober.ProbeAsync(CancellationToken.None);
        Assert.Equal(1, sends);       // nothing sent this round
        Assert.Null(prober.Snapshot()); // and no stale snapshot outlives the path it measured
    }
}
