namespace IdNet.Tests;

/// <summary>Spec #318 (monotonic heartbeat clock), forward-step half: a wall-clock step forward must not fake a
/// <c>no-reply</c> reconnect. Split out of the former HeartbeatClockTests so the step scenarios run in their own
/// xUnit collections (spec #617 step 4: split big single classes).</summary>
public class HeartbeatClockForwardStepTests
{
    /// <summary>A forward step makes the last control reply look an hour old: the dead-link check of the first heartbeat
    /// after the step, read on the wall clock, fakes a <c>no-reply</c> reconnect. No inbound frame may land between the
    /// step and that heartbeat — its activity stamp would be taken on the stepped clock and hide the defect.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public Task Forward_Wall_Clock_Step_Does_Not_Fake_A_Dead_Link() => // meaningfulness: asserts via HeartbeatClockTestSupport.AssertLinkSurvivesStep
        HeartbeatClockTestSupport.AssertLinkSurvivesStep(TimeSpan.FromHours(1), memberJoinsAfterStep: false);
}
