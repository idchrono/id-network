using System.Text.RegularExpressions;

namespace IdNet.Tests;

/// <summary>Spec #617 acceptance: the budget policy is derived, not literal — a ceiling is always
/// (windows × the product interval) + <see cref="TimingBudget.LoadFloor"/> (and, where the window spans two
/// thread-pool-driven events, + <see cref="TimingBudget.StallClass"/>), so every ms of the interval or of the
/// slack moves the ceiling, and no factory bakes a magic number in. The <see cref="Reaper"/> derivation is
/// the pinned example (issue #617 AC: "TimingBudget.Reaper(windows: 2, presenceTimeout: 10s).Ceiling is derived
/// from the interval + measured LoadFloor, not a literal"). The mirrored product intervals are themselves pinned
/// against the product sources — a product-side change fails
/// <see cref="Every_Mirrored_Interval_Still_Matches_The_Product_Default_It_Mirrors"/> instead of silently
/// mis-sizing the ratio budgets.</summary>
public sealed class TimingBudgetTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reaper_Ceiling_Is_Derived_From_The_Interval_And_The_LoadFloor_Not_A_Literal()
    {
        var budget = TimingBudget.Reaper(windows: 2, presenceTimeout: TimeSpan.FromSeconds(10));

        // Two 10 s presence-timeout windows are exactly 20 s of product time, plus the measured load floor…
        Assert.Equal(TimeSpan.FromSeconds(20) + TimingBudget.LoadFloor, budget.Ceiling);

        // …and the floor is ADDED, not baked in: every product part moves the ceiling by exactly its size.
        Assert.Equal(TimeSpan.FromSeconds(40) + TimingBudget.LoadFloor, TimingBudget.Reaper(4, TimeSpan.FromSeconds(10)).Ceiling); // twice the windows
        Assert.Equal(TimeSpan.FromSeconds(40) + TimingBudget.LoadFloor, TimingBudget.Reaper(2, TimeSpan.FromSeconds(20)).Ceiling); // twice the timeout
        Assert.NotEqual(budget.Ceiling, TimingBudget.Reaper(2, TimeSpan.FromSeconds(11)).Ceiling); // one more second of interval moves it a whole second

        // The floor is shared, positive and measured — every budget carries the same slack.
        Assert.True(TimingBudget.LoadFloor > TimeSpan.Zero);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Every_Factory_Is_A_Ratio_Of_Its_Product_Interval_Plus_The_LoadFloor()
    {
        // Handshake: k × retryWindow + floor (k = 4 — the dial timeout plus the redial ladder's first steps).
        Assert.Equal(TimeSpan.FromSeconds(8) * 4 + TimingBudget.LoadFloor, TimingBudget.Handshake(TimeSpan.FromSeconds(8)).Ceiling);
        Assert.NotEqual(TimingBudget.Handshake(TimeSpan.FromSeconds(8)).Ceiling, TimingBudget.Handshake(TimeSpan.FromSeconds(4)).Ceiling);

        // KeepaliveWindows: n × the production keepalive interval + floor.
        Assert.Equal(TimingBudget.KeepaliveInterval * 2 + TimingBudget.LoadFloor, TimingBudget.KeepaliveWindows(2).Ceiling);
        Assert.Equal(TimingBudget.KeepaliveInterval * 3 + TimingBudget.LoadFloor, TimingBudget.KeepaliveWindows(3).Ceiling);

        // FirstFrame: the production first-frame bound + floor.
        Assert.Equal(TimingBudget.FirstFrameTimeout + TimingBudget.LoadFloor, TimingBudget.FirstFrame().Ceiling);

        // Beat: the generic fallback is a ratio of the helper's own 20 ms sampling beat + floor.
        Assert.Equal(TimeSpan.FromMilliseconds(Wait.PollMs * 250L) + TimingBudget.LoadFloor, TimingBudget.Beat(250).Ceiling);
        Assert.NotEqual(TimingBudget.Beat(250).Ceiling, TimingBudget.Beat(500).Ceiling);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_BeatWithStall_Budget_Is_The_Beats_Plus_The_Stall_Class_And_The_Floor()
    {
        // BeatWithStall (issue #693): beats × the 20 ms sampling beat + the measured stall class + the floor — the
        // ceiling a wall-clock window spanning stalled thread-pool continuations carries.
        Assert.Equal(TimeSpan.FromMilliseconds(Wait.PollMs * 300L) + TimingBudget.StallClass + TimingBudget.LoadFloor,
            TimingBudget.BeatWithStall(300).Ceiling);
        Assert.NotEqual(TimingBudget.BeatWithStall(300).Ceiling, TimingBudget.BeatWithStall(500).Ceiling); // more beats move it a whole beat-ratio
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Redial_Gap_And_Series_Budgets_Are_Ratios_Of_The_Rung_Plus_The_Stall_Class_And_The_Floor()
    {
        // RedialGap (issue #677): rung × the ladder's 1 s step + the measured stall class + the floor — the
        // ceiling a wall-clock gap between two failed redial attempts carries.
        Assert.Equal(2 * TimingBudget.RedialStep + TimingBudget.StallClass + TimingBudget.LoadFloor, TimingBudget.RedialGap(2).Ceiling);
        Assert.NotEqual(TimingBudget.RedialGap(2).Ceiling, TimingBudget.RedialGap(4).Ceiling); // one more rung moves it a whole rung

        // RedialSeries: the sum of the gaps the series lets through — every wait between the attempts rides
        // RedialGap's shape, so the wait outlasts the assertion stack below it.
        Assert.Equal(TimingBudget.RedialGap(2).Ceiling, TimingBudget.RedialSeries(2).Ceiling); // two attempts: one gap, one budget
        Assert.Equal(TimingBudget.RedialGap(2).Ceiling + TimingBudget.RedialGap(4).Ceiling, TimingBudget.RedialSeries(3).Ceiling);
        Assert.Equal(TimingBudget.RedialGap(2).Ceiling + TimingBudget.RedialGap(4).Ceiling + TimingBudget.RedialGap(8).Ceiling, TimingBudget.RedialSeries(4).Ceiling);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Every_Mirrored_Interval_Still_Matches_The_Product_Default_It_Mirrors() // meaningfulness: asserts via AssertMirroredSeconds (each product default pinned against its TimingBudget mirror)
    {
        // The product keeps its own copy of each interval TimingBudget mirrors; the mirrors stay correct only
        // while the product's default is unchanged. The pins read the product sources the way
        // HeartbeatClockSourceTests does (comments stripped first, so a commented-out old declaration cannot
        // stand in), so a product-side change to any of these intervals fails here instead of silently
        // mis-sizing KeepaliveWindows()/FirstFrame() and the other ratio budgets.
        var root = TestSourceScanner.RepositoryRoot();
        var controlPlaneLink = TestSourceScanner.StripComments(
            File.ReadAllText(Path.Combine(root, "src", "IdNet.Core", "Mesh", "ControlPlaneLink.cs")));
        var meshNode = TestSourceScanner.StripComments(
            File.ReadAllText(Path.Combine(root, "src", "IdNet.Core", "Mesh", "MeshNode.cs")));
        var coordinationServer = TestSourceScanner.StripComments(
            File.ReadAllText(Path.Combine(root, "src", "IdNet.Core", "Coordination", "CoordinationServer.cs")));

        AssertMirroredSeconds("ControlPlaneLink.PingInterval", controlPlaneLink,
            @"TimeSpan\s+PingInterval\s*=\s*TimeSpan\.FromSeconds\((\d+)\)", TimingBudget.PingInterval);
        AssertMirroredSeconds("ControlPlaneLink.RunAsync's redial series start", controlPlaneLink,
            @"var\s+backoff\s*=\s*TimeSpan\.FromSeconds\((\d+)\)", TimingBudget.RedialStep);
        AssertMirroredSeconds("MeshNode._handshakeRetryAfter", meshNode,
            @"_handshakeRetryAfter\s*=\s*TimeSpan\.FromSeconds\((\d+)\)", TimingBudget.HandshakeRetryWindow);
        AssertMirroredSeconds("MeshNode._keepaliveInterval", meshNode,
            @"_keepaliveInterval\s*=\s*TimeSpan\.FromSeconds\((\d+)\)", TimingBudget.KeepaliveInterval);
        AssertMirroredSeconds("CoordinationServer._firstFrameTimeout", coordinationServer,
            @"_firstFrameTimeout\s*=\s*firstFrameTimeout\s*\?\?\s*TimeSpan\.FromSeconds\((\d+)\)", TimingBudget.FirstFrameTimeout);
        AssertMirroredSeconds("CoordinationServer._presenceTimeout", coordinationServer,
            @"_presenceTimeout\s*=\s*presenceTimeout\s*\?\?\s*TimeSpan\.FromSeconds\((\d+)\)", TimingBudget.PresenceTimeout);
    }

    /// <summary>The product default the pattern pins must still be exactly <paramref name="mirrored"/> seconds —
    /// a changed value, or a renamed/reshaped declaration that leaves the pattern without a match, fails with the
    /// member named.</summary>
    private static void AssertMirroredSeconds(string member, string source, string pattern, TimeSpan mirrored)
    {
        var match = Regex.Match(source, pattern, RegexOptions.CultureInvariant);
        Assert.True(match.Success,
            $"{member}: no '{pattern}' default in the product source — the interval changed shape or value; update the TimingBudget mirror or the pin");
        Assert.Equal(mirrored, TimeSpan.FromSeconds(int.Parse(match.Groups[1].Value)));
    }
}
