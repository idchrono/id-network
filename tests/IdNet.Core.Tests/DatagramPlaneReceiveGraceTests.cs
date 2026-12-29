using System.Security.Cryptography;
using IdNet.Core.Crypto;
using Xunit;

namespace IdNet.Tests;

/// <summary>Issue #631 — the regression guard for the attributed Tcp relay frame-loss channel. Under storm the soak's
/// frames are DELAYED (thread-pool starvation), and a frame delayed past its receive key's generation used to die:
/// <see cref="DatagramPlane"/> kept only ONE previous generation, so a rekey cadence faster than the grace shortened
/// the grace to a single interval — every frame still in flight two generations back failed to open (dropped at the
/// receive/drain stage). The grace is now per generation: every key installed within <c>grace</c> keeps opening, up to
/// <see cref="DatagramPlane.MaxReceiveGenerations"/>. These tests go red if that retention regresses (the first one is
/// exactly the storm mechanism, deterministic), and guard the two boundaries the retention must not cross: the grace
/// expiry (a generation stops opening when its grace ends) and the cap (beyond it the oldest generation is evicted —
/// the bound on memory and on the worst-case open work per datagram — and replay stays per generation).</summary>
public class DatagramPlaneReceiveGraceTests
{
    /// <summary>The #631 mechanism, deterministic: three rekey generations inside one grace window, then a frame
    /// delayed from the OLDEST of them. The old one-previous-generation retention dropped it at the second install —
    /// this assert is the channel's permanent witness.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Frames_Delayed_Past_One_Rekey_Generation_Still_Open_Inside_The_Grace()
    {
        var grace = TimeSpan.FromMilliseconds(2_000); // generous: the point is the generations outlive the installs, not the clock
        var keys = Enumerable.Range(0, 3).Select(_ => new SessionKeyPair(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32))).ToArray();
        var plane = new DatagramPlane(keys[0]);
        var peer = keys.Select(k => SessionCipher.ForDatagrams(k.Recv)).ToArray(); // the peer's send cipher per generation = the plane's receive key

        // Frames sealed under each generation BEFORE the plane moves on — the in-flight shape of a storm stall.
        var f0 = peer[0].Seal([0]);
        var f1 = peer[1].Seal([1]);
        var f2 = peer[2].Seal([2]);

        plane.Rekey(keys[1], grace);
        plane.Rekey(keys[2], grace); // the second install is where the old retention dropped generation 0

        // Every generation installed within the grace still opens — newest first is the walk, none is skipped.
        Assert.True(plane.TryOpen(f2, out var p2));
        Assert.Equal([2], p2);
        Assert.True(plane.TryOpen(f1, out var p1));
        Assert.Equal([1], p1);
        Assert.True(plane.TryOpen(f0, out var p0), "a frame delayed two generations back must still open inside the grace (#631)");
        Assert.Equal([0], p0);

        // The send side switched twice over: what we seal now opens under the newest key only.
        var sealedNow = plane.Tx.Seal([3]);
        Assert.True(SessionCipher.ForDatagrams(keys[2].Send).TryOpen(sealedNow, out _));
        Assert.False(SessionCipher.ForDatagrams(keys[0].Send).TryOpen(sealedNow, out _));
    }

    /// <summary>The grace boundary: a generation stops opening once ITS grace ended — retention extends the window,
    /// it does not make keys immortal. (The per-generation deadline is earned when the generation is replaced.)</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Generation_Stops_Opening_Once_Its_Grace_Ended()
    {
        var grace = TimeSpan.FromMilliseconds(400);
        var old = new SessionKeyPair(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        var fresh = new SessionKeyPair(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        var plane = new DatagramPlane(old);
        var peerOld = SessionCipher.ForDatagrams(old.Recv);
        var peerFresh = SessionCipher.ForDatagrams(fresh.Recv);

        var delayed = peerOld.Seal([1]); // sealed under the founding generation
        plane.Rekey(fresh, grace);       // the founding generation's grace starts when it is replaced
        Assert.True(plane.TryOpen(delayed, out _)); // still inside it

        await Task.Delay(600); // a documented margin beat (the existing grace test's shape)
        Assert.False(plane.TryOpen(peerOld.Seal([2]), out _), "grace over — the old generation opens nothing");
        Assert.False(plane.TryOpen(delayed, out _));
        Assert.True(plane.TryOpen(peerFresh.Seal([3]), out _), "the current generation is untouched by the expiry");
    }

    /// <summary>The cap boundary: past <see cref="DatagramPlane.MaxReceiveGenerations"/> the OLDEST generations are
    /// evicted early — frames sealed under them fail (counted at the drop stage downstream), and the cap keeps both
    /// the memory and the worst-case open work per datagram bounded. Replay stays per generation: an already-opened
    /// frame of a retained generation is still a replay.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Retention_Is_Capped_And_Replay_Stays_Per_Generation()
    {
        var grace = TimeSpan.FromMinutes(5); // no expiry in play — the cap is what bites
        var generations = DatagramPlane.MaxReceiveGenerations + 5;
        var keys = Enumerable.Range(0, generations).Select(_ => new SessionKeyPair(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32))).ToArray();
        var plane = new DatagramPlane(keys[0]);
        var peer = keys.Select(k => SessionCipher.ForDatagrams(k.Recv)).ToArray(); // one sender cipher per generation — its seq continues across seals

        // Seal one frame per generation up front, then install every generation after the first.
        var sealedPerGeneration = new byte[generations][];
        for (var i = 0; i < keys.Length; i++)
        {
            sealedPerGeneration[i] = peer[i].Seal([(byte)i]);
        }

        for (var i = 1; i < keys.Length; i++)
        {
            plane.InstallReceiveKey(keys[i].Recv, grace);
        }

        // The cap keeps the newest MaxReceiveGenerations: the five oldest installs were evicted, their frames fail…
        for (var i = 0; i < 5; i++)
        {
            Assert.False(plane.TryOpen(sealedPerGeneration[i], out _), $"generation {i} is past the cap — evicted");
        }

        // …the retained ones still open (the boundary generation and the current one).
        Assert.True(plane.TryOpen(sealedPerGeneration[5], out var atCap), "the newest MaxReceiveGenerations generations are retained");
        Assert.Equal([5], atCap);
        Assert.True(plane.TryOpen(sealedPerGeneration[^1], out _), "the current generation opens");

        // Replay stays per generation: re-opening an already-opened retained frame is a replay, even with the whole
        // retained stack walkable — while the NEXT frame of the current generation (its sender's seq moved on) is fresh.
        Assert.False(plane.TryOpen(sealedPerGeneration[5], out _), "a retained generation's replay window still rejects its replay");
        Assert.True(plane.TryOpen(peer[^1].Seal([99]), out _), "the current generation's next frame opens — its own window is untouched by the older generations' opens");
    }
}
