using System.Net;
using IdNet.Core.Coordination;
using Xunit;

namespace IdNet.Tests;

/// <summary>The #213 admission primitives: continuous-refill token bucket (burst passes then starves, refill re-admits, an idle
/// bucket starts full) and the per-source table (state persists per source, sources isolated, idle sources pruned, the entry
/// count bounded under an address spray). The clock is injected so the timing claims are exact, not wall-clock races.</summary>
public class TokenBucketTests
{
    private sealed class FakeClock
    {
        public TimeSpan Now;
        public void Advance(TimeSpan by) => Now += by;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Burst_Passes_Then_Starves_And_Refill_Readmits_One_At_A_Time()
    {
        var clock = new FakeClock();
        var bucket = new TokenBucket(perSecond: 2, burst: 3, clock: () => clock.Now);

        Assert.True(bucket.TryConsume());
        Assert.True(bucket.TryConsume());
        Assert.True(bucket.TryConsume());
        Assert.False(bucket.TryConsume()); // 3-token capacity exhausted

        clock.Advance(TimeSpan.FromMilliseconds(499)); // < 0.5 s = less than one token at 2/s
        Assert.False(bucket.TryConsume());

        clock.Advance(TimeSpan.FromMilliseconds(101)); // 600 ms total = 1.2 tokens accrued
        Assert.True(bucket.TryConsume());
        Assert.False(bucket.TryConsume()); // only 0.2 left — no burst of a partial second
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Refill_Is_Capped_At_Capacity_An_Idle_Source_Starts_And_Stays_Full()
    {
        var clock = new FakeClock();
        var bucket = new TokenBucket(perSecond: 100, burst: 5, clock: () => clock.Now);

        // Idle far past a full refill: draining yields exactly the capacity, never the accrued amount.
        clock.Advance(TimeSpan.FromSeconds(100));
        var taken = 0;
        while (bucket.TryConsume())
        {
            taken++;
        }

        Assert.Equal(5, taken);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Same_Source_Keeps_Bucket_State_Different_Sources_Are_Isolated()
    {
        var clock = new FakeClock(); // frozen: no refill accrues anywhere
        var table = new SourceBucketTable(perSecond: 1, burst: 1, clock: () => clock.Now);
        var a = IPAddress.Parse("203.0.113.1");
        var b = IPAddress.Parse("203.0.113.2");

        Assert.True(table.TryConsume(a));
        Assert.False(table.TryConsume(a)); // drained state persists for the source
        Assert.True(table.TryConsume(b)); // another source is untouched by it
        Assert.False(table.TryConsume(a));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Idle_Sources_Are_Pruned_And_Return_Full()
    {
        var clock = new FakeClock();
        var table = new SourceBucketTable(perSecond: 1, burst: 1, idleHorizon: TimeSpan.FromSeconds(30), clock: () => clock.Now);
        var a = IPAddress.Parse("203.0.113.1");

        Assert.True(table.TryConsume(a));  // uses the one token
        Assert.False(table.TryConsume(a)); // starved: state persisted

        clock.Advance(TimeSpan.FromSeconds(31)); // past the horizon
        Assert.True(table.TryConsume(IPAddress.Parse("203.0.113.2"))); // a new create sweeps a away…
        Assert.Equal(1, table.SourceCount); // …so a was pruned, only the just-seen source remains

        Assert.True(table.TryConsume(a)); // a returns with a fresh full bucket (an honest client back after five minutes)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Spray_Of_Sources_Is_Bounded_By_Max_Sources()
    {
        var clock = new FakeClock();
        var table = new SourceBucketTable(perSecond: 1, burst: 1, maxSources: 16, clock: () => clock.Now);
        var bytes = new byte[4] { 198, 18, 1, 0 };

        for (byte i = 0; i < 200; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1)); // touch each so the idle sweep never fires — only the cap can bound us
            bytes[3] = i; // (byte) wraps at 256 — 200 iterations stay distinct
            table.TryConsume(new IPAddress(bytes));
        }

        Assert.Equal(16, table.SourceCount); // the entry count never exceeded the cap
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Concurrent_Consumers_Split_The_Budget_Without_Overdrawing()
    {
        var bucket = new TokenBucket(perSecond: 0.001, burst: 50); // effectively frozen at the 50-token start

        var results = new System.Collections.Concurrent.ConcurrentBag<bool>(
            Enumerable.Range(0, 200).AsParallel().AsOrdered().WithDegreeOfParallelism(8).Select(_ => bucket.TryConsume()));

        Assert.Equal(50, results.Count(r => r));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ipv4_Mapped_Ipv6_And_V4_Share_One_Bucket()
    {
        var clock = new FakeClock();
        var table = new SourceBucketTable(perSecond: 1, burst: 1, clock: () => clock.Now);
        var v4 = IPAddress.Parse("192.0.2.7");

        Assert.True(table.TryConsume(v4));
        // The mapped spelling of the same host must see the drained bucket, not a fresh one.
        var v6 = IPAddress.Parse("::ffff:192.0.2.7");
        Assert.False(table.TryConsume(v6));
    }
}
