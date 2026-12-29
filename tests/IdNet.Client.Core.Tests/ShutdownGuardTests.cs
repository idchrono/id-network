using IdNet.Client.App;
using Xunit;

namespace IdNet.Tests;

/// <summary>plan windows-client-real-service: the shutdown guard's one-shot contract — the external stop token (SCM
/// STOP/PRESHUTDOWN) and a console signal can both fire, and exactly the FIRST claim may run the graceful teardown
/// (a second call must be a no-op, not a double Engine.Shutdown / app.Dispose). This guard is what ClientHost's
/// Shutdown closure is made idempotent with; hosting ClientHost.RunAsync itself is deployment-time (see the task's
/// escape clause: the test process cannot redirect the Windows state dir away from the real user profile).</summary>
public class ShutdownGuardTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Second_Call_Is_A_No_Op()
    {
        var guard = new ShutdownGuard();
        Assert.True(guard.TryBegin());
        Assert.False(guard.TryBegin());
        Assert.False(guard.TryBegin());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Concurrent_Claimers_Exactly_One_Wins()
    {
        var guard = new ShutdownGuard();
        var wins = 0;
        const int racers = 8;
        var barrier = new Barrier(racers);
        var threads = Enumerable.Range(0, racers).Select(_ => new Thread(() =>
        {
            barrier.SignalAndWait();
            if (guard.TryBegin())
            {
                Interlocked.Increment(ref wins);
            }
        })).ToArray();

        foreach (var t in threads) { t.Start(); }
        foreach (var t in threads) { t.Join(); }

        Assert.Equal(1, wins);
    }
}
