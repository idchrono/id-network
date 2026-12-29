using System.Collections.Concurrent;
using IdNet.Core.Logging;
using Xunit;

namespace IdNet.Tests;

/// <summary>The diag rate limit (plan log-levels-serilog, task 08): one line per key per window, the lines suppressed in between
/// reported as `(+N suppressed)` on the next emitted line of that key, keys isolated, thread-safe.</summary>
public class DiagThrottleTests
{
    private sealed class FakeClock
    {
        public DateTime Now = new(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc);
        public void Advance(TimeSpan by) => Now += by;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void First_Line_Is_Emitted_And_Repeats_Within_The_Window_Are_Suppressed()
    {
        var clock = new FakeClock();
        var throttle = new DiagThrottle(clockUtc: () => clock.Now);
        var lines = new List<string>();

        Assert.True(throttle.Log(lines.Add, "k", "boom 1"));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.False(throttle.Log(lines.Add, "k", "boom 2"));
        clock.Advance(TimeSpan.FromSeconds(19.9));
        Assert.False(throttle.Log(lines.Add, "k", "boom 3")); // 29.9 s after the first: still inside the 30 s window

        Assert.Equal(new[] { "boom 1" }, lines);
        Assert.Equal(TimeSpan.FromSeconds(30), throttle.Window);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Next_Line_After_The_Window_Carries_The_Suppressed_Count()
    {
        var clock = new FakeClock();
        var throttle = new DiagThrottle(clockUtc: () => clock.Now);
        var lines = new List<string>();

        throttle.Log(lines.Add, "k", "boom");
        for (var i = 0; i < 5; i++)
        {
            throttle.Log(lines.Add, "k", "boom");
        }

        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(throttle.Log(lines.Add, "k", "boom again"));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(throttle.Log(lines.Add, "k", "quiet since")); // nothing suppressed in the last window -> no suffix

        Assert.Equal(new[] { "boom", "boom again (+5 suppressed)", "quiet since" }, lines);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Keys_Are_Throttled_Independently()
    {
        var clock = new FakeClock();
        var throttle = new DiagThrottle(clockUtc: () => clock.Now);
        var lines = new List<string>();

        throttle.Log(lines.Add, "a", "a1");
        throttle.Log(lines.Add, "b", "b1"); // a different kind is not held back by "a"
        throttle.Log(lines.Add, "a", "a2");
        throttle.Log(lines.Add, "a", "a3");
        clock.Advance(TimeSpan.FromSeconds(31));
        throttle.Log(lines.Add, "b", "b2"); // b suppressed nothing
        throttle.Log(lines.Add, "a", "a4");

        Assert.Equal(new[] { "a1", "b1", "b2", "a4 (+2 suppressed)" }, lines);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Null_Sink_Emits_Nothing_And_Does_Not_Start_The_Window()
    {
        var clock = new FakeClock();
        var throttle = new DiagThrottle(clockUtc: () => clock.Now);
        var lines = new List<string>();

        Assert.False(throttle.Log(null, "k", "nobody listens"));
        Assert.True(throttle.Log(lines.Add, "k", "first real line"));

        Assert.Equal(new[] { "first real line" }, lines);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Concurrent_Callers_Emit_Once_And_Account_For_Every_Suppression()
    {
        var clock = new FakeClock();
        var throttle = new DiagThrottle(clockUtc: () => { lock (clock) { return clock.Now; } });
        var lines = new ConcurrentQueue<string>();
        const int Threads = 8, PerThread = 1_000;

        await Task.WhenAll(Enumerable.Range(0, Threads).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < PerThread; i++)
            {
                throttle.Log(lines.Enqueue, "k", "burst");
            }
        })));

        Assert.Equal(new[] { "burst" }, lines); // exactly one line for 8000 calls inside one window

        lock (clock)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
        }

        throttle.Log(lines.Enqueue, "k", "after");
        Assert.Equal($"after (+{(Threads * PerThread) - 1} suppressed)", lines.Last()); // no lost or double-counted suppression
    }
}
