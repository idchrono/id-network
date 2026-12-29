namespace IdNet.Tests;

/// <summary>Spec #318 (monotonic heartbeat clock), backward-step half: a wall-clock step back must not silence the
/// heartbeat — the server's presence reaper must not evict the node. Split out of the former HeartbeatClockTests so
/// the step scenarios run in their own xUnit collections (spec #617 step 4: split big single classes).</summary>
public class HeartbeatClockBackwardStepTests
{
    /// <summary>A backward step moves "now" an hour before the deadline the supervisor armed. The deadline is re-read
    /// whenever an inbound frame wakes the read loop, so the step bites when a directory frame (here a member joining)
    /// arrives before the next tick: a wall-clock deadline then waits an hour, the 10 s reaper evicts the node and the
    /// link drops as <c>server-closed</c>.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public Task Backward_Wall_Clock_Step_Does_Not_Stop_The_Heartbeat() => // meaningfulness: asserts via HeartbeatClockTestSupport.AssertLinkSurvivesStep
        HeartbeatClockTestSupport.AssertLinkSurvivesStep(TimeSpan.FromHours(-1), memberJoinsAfterStep: true);
}
