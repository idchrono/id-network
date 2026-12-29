namespace IdNet.Tests;

/// <summary>Spec #318/#433 acceptance criteria, source-scan half: the wall-clock-free reads of ControlPlaneLink and
/// CoordinationServer. Split out of the former HeartbeatClockTests (spec #617 step 4) — these are instant source
/// scans, and keeping them with the real-time scenarios only stretched that class's serial chain.</summary>
public class HeartbeatClockSourceTests
{
    /// <summary>Acceptance criterion: <c>ControlPlaneLink.cs</c> never reads the wall clock directly — wall time goes
    /// through the <see cref="TimeProvider"/> seam's <c>GetUtcNow()</c> and elapsed time through
    /// <c>GetTimestamp()</c>/<c>GetElapsedTime()</c>, so a later edit cannot quietly reintroduce a step-sensitive deadline.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ControlPlaneLink_Reads_No_Wall_Clock_Directly()
    {
        var source = File.ReadAllText(Path.Combine(HeartbeatClockTestSupport.RepositoryRoot(), "src", "IdNet.Core", "Mesh", "ControlPlaneLink.cs"));

        Assert.DoesNotContain("DateTime.UtcNow", source);
        Assert.Contains("GetTimestamp()", source);
        Assert.Contains("GetElapsedTime(", source);
    }

    /// <summary>Acceptance criterion (#433): <c>CoordinationServer.cs</c> never reads the wall clock directly — every
    /// elapsed-time decision (the presence reaper, the lease age, the Online flag) goes through the
    /// <see cref="TimeProvider"/> seam's <c>GetTimestamp()</c>/<c>GetElapsedTime()</c>, and wall values (the Tai64N
    /// sanity checks, the displayed LastSeenUtc) through its <c>GetUtcNow()</c>, so a later edit cannot quietly
    /// reintroduce a step-sensitive eviction.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CoordinationServer_Reads_No_Wall_Clock_Directly()
    {
        var source = File.ReadAllText(Path.Combine(HeartbeatClockTestSupport.RepositoryRoot(), "src", "IdNet.Core", "Coordination", "CoordinationServer.cs"));

        Assert.DoesNotContain("DateTime.UtcNow", source);
        Assert.Contains("GetTimestamp()", source);
        Assert.Contains("GetElapsedTime(", source);
    }
}
