using IdNet.Core.Crypto;

namespace IdNet.Tests;

/// <summary>#329 item 6: the <see cref="Tai64NReplayFloor"/> cap is a RAM bound enforced at the mutation itself —
/// the new floor makes room (or the window prunes) before it is added, so no observed table state exceeds it.</summary>
public class Tai64NReplayFloorTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tai64N_Replay_Floor_Keeps_At_Most_MaxSeen_Entries_While_Newer_Stamps_Flood_In()
    {
        // An abusive key holder keeps issuing strictly newer stamps inside one window: every accept runs the
        // newer-than-floor path with its cap check, and SeenCount must stay within the cap after each accept —
        // including right after a prune, the transient state "the cap holds" promises (#329 item 6).
        var window = Tai64N.MaxFutureSkew; // 5 min
        var baseTime = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        var table = new Tai64NReplayFloor(Tai64N.Encode(baseTime));

        // 3× the cap of strictly newer stamps, all inside one window: no window prune can shrink the table, so
        // from MaxSeen accepts on, every admission must evict the oldest remembered stamp to stay bounded.
        for (var i = 1; i <= 3 * Tai64NReplayFloor.MaxSeen; i++)
        {
            Assert.True(table.TryAdmit(Tai64N.Encode(baseTime.AddSeconds(i)), window), $"stamp +{i}s was refused");
            Assert.InRange(table.SeenCount, 1, Tai64NReplayFloor.MaxSeen); // never above the cap, after every accept
        }

        Assert.Equal(Tai64NReplayFloor.MaxSeen, table.SeenCount); // the cap is what binds here, not the window prune
    }
}
