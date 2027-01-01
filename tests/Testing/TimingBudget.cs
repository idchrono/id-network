namespace IdNet.Tests;

/// <summary>Spec #617: the budget policy every timing wait rides — one <see cref="Wait"/> helper, and every
/// ceiling a RATIO of a product interval (the mirrored constants below, each naming the product member it
/// mirrors) plus the measured load floor — and, where a window spans two thread-pool-driven events, the
/// measured stall class — never an ad-hoc literal at the call site. The ~28 private
/// WaitUntilAsync copies with their divergent magic budgets (5/8/10/12/15/20/45 s) are what this replaces:
/// a budget now says WHAT it is a multiple of, and <see cref="LoadFloor"/> and <see cref="StallClass"/> are
/// the numbers tuned by measurement (scripts/tests/load-verify.sh and #628's full-suite stall measurement)
/// instead of per test.</summary>
internal readonly record struct TimingBudget
{
    // ---- The product intervals the budgets are ratios of ----------------------------------------------
    // Each mirrors one production constant (the product keeps its own copy; the mirror here is the single
    // test-side source, and a product change to any of these intervals must be mirrored here too).

    /// <summary>Mirrors <c>ControlPlaneLink.PingInterval</c> — the production control-heartbeat cadence (15 s).</summary>
    internal static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);

    /// <summary>Mirrors <c>MeshNode</c>'s production keepalive default (<c>_keepaliveInterval</c>, 20 s; the
    /// stale-session window is 3× it).</summary>
    internal static readonly TimeSpan KeepaliveInterval = TimeSpan.FromSeconds(20);

    /// <summary>Mirrors <c>MeshNode</c>'s production handshake retry window (<c>_handshakeRetryAfter</c> default, 8 s).</summary>
    internal static readonly TimeSpan HandshakeRetryWindow = TimeSpan.FromSeconds(8);

    /// <summary>Mirrors <c>CoordinationServer</c>'s production first-frame bound (null default → 30 s).</summary>
    internal static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Mirrors <c>CoordinationServer</c>'s production presence timeout (null default → 45 s).</summary>
    internal static readonly TimeSpan PresenceTimeout = TimeSpan.FromSeconds(45);

    /// <summary>Mirrors the control redial ladder's series start (<c>ControlPlaneLink.RunAsync</c>: the backoff
    /// starts at 1 s and every failed attempt doubles the wait, <c>NextLinkReconnectBackoff</c>) — the product
    /// interval a redial pacing budget is a ratio of (issue #677).</summary>
    internal static readonly TimeSpan RedialStep = TimeSpan.FromSeconds(1);

    /// <summary>The worst-case runner stall every ceiling carries as slack — a tuned number in the policy,
    /// set from the stalls scripts/tests/load-verify.sh reports under busy-loop load (raise it if a family flakes
    /// under load; it only ever widens ceilings, never narrows them). Issue #628 measured a full-suite run's stalls
    /// but did NOT raise it: the widen is not unconditionally safe — a <see cref="Wait.SettleAsync"/> window that a
    /// product/test TTL bounds from above (IpDomainMapTests' floored-TTL settle, Beat(125) = 2.5 s + floor, must stay
    /// under its 5 s floor) breaks once the floor pushes the window past that TTL — which is why the measured
    /// stall class lives in <see cref="StallClass"/> instead. The #628 timing flakes were each
    /// fixed at their cause (a call-site budget, a liveness knob, a collection lane) instead.</summary>
    public static TimeSpan LoadFloor { get; } = TimeSpan.FromSeconds(2);

    /// <summary>The thread-pool stall class a full-suite run imposes — the slack a wall-clock window spanning two
    /// thread-pool-driven events carries, the way every ceiling carries <see cref="LoadFloor"/>. #628 measured the
    /// class at 16–26 s under busy-loop load (the storm-stalled-continuation class in guides/testing.md); this is
    /// its top, the worst of the measured class. Kept apart from <see cref="LoadFloor"/> on purpose: the floor's
    /// widen is not unconditionally safe (a SettleAsync window a product/test TTL bounds from above breaks once the
    /// floor pushes past that TTL), so the stall class rides only the budgets that span stalled continuations —
    /// the redial pacing family (issue #677) among them.</summary>
    public static TimeSpan StallClass { get; } = TimeSpan.FromSeconds(26);

    /// <summary>Four handshake retry windows plus the floor: covers the 10 s control-dial timeout, the redial
    /// ladder's first steps (1 s, 2 s, 4 s) and a stall — the shape of "the handshake/relay outcome landed".</summary>
    public static TimingBudget Handshake(TimeSpan retryWindow) => new(retryWindow * 4 + LoadFloor);

    /// <summary><paramref name="n"/> production keepalive windows plus the floor — the shape of "n keepalive
    /// cadences of liveness elapsed".</summary>
    public static TimingBudget KeepaliveWindows(int n) => new(n * KeepaliveInterval + LoadFloor);

    /// <summary>The production first-frame bound plus the floor — the shape of "the first frame arrived".</summary>
    public static TimingBudget FirstFrame() => new(FirstFrameTimeout + LoadFloor);

    /// <summary><paramref name="windows"/> presence-timeout windows of a reaper configured with
    /// <paramref name="presenceTimeout"/>, plus the floor — the shape of "enough reap windows elapsed for the
    /// reaper to have acted (or not)".</summary>
    public static TimingBudget Reaper(int windows, TimeSpan presenceTimeout) => new(windows * presenceTimeout + LoadFloor);

    /// <summary>The generic fallback for waits the product offers no interval of (a log line, a counter, a file
    /// landing): <paramref name="beats"/> × the 20 ms sampling beat <see cref="Wait"/> polls at — the one
    /// interval these waits were ever really paced by — plus the floor. Keeps the old magic-ms budgets' shape
    /// while sourcing every number from one policy.</summary>
    public static TimingBudget Beat(int beats) => new(TimeSpan.FromMilliseconds(Wait.PollMs * (long)beats) + LoadFloor);

    /// <summary><paramref name="beats"/> sampling beats plus the stall class plus the floor — the ceiling a
    /// wall-clock window spanning thread-pool-driven continuations carries: the beat part is <see cref="Beat"/>'s
    /// generic fallback (the product work the window waits for), the stall class is the slack a full-suite storm
    /// imposes on the continuations bracketing it (the storm-stalled-continuation class in guides/testing.md), and
    /// — like every ceiling — the budget only bounds how long a real defect takes to surface (issue #693).</summary>
    public static TimingBudget BeatWithStall(int beats) => new(Beat(beats).Ceiling + StallClass);

    /// <summary>The nth rung of the redial ladder plus the stall class plus the floor — the ceiling a wall-clock
    /// gap between two failed redial attempts carries: the gap IS the armed rung, stretched by whatever stall the
    /// runner's thread pool imposes on the continuations bracketing it (#628's measured class). The call site's
    /// FLOOR (a fraction of the rung) stays the defect catch — a fixed shorter step (the storm's own one-second
    /// pacing) reads below it; the ceiling only bounds how long a stalled run takes to surface (issue #677).</summary>
    public static TimingBudget RedialGap(int rung) => new(rung * RedialStep + StallClass + LoadFloor);

    /// <summary>The span of a redial series of <paramref name="attempts"/> failed attempts: every wait between
    /// them — the ladder's rungs (2 s, 4 s, …), each carrying the stall class and the floor, the shape of
    /// <see cref="RedialGap"/> — so the wait outlasts the sum of the gaps it lets through. The budget only bounds
    /// how long a real defect takes to surface.</summary>
    public static TimingBudget RedialSeries(int attempts)
    {
        var span = TimeSpan.Zero;
        var rung = RedialStep;
        for (var i = 1; i < attempts; i++)
        {
            rung *= 2; // the series starts at 1 s and every failed attempt doubles the wait (NextLinkReconnectBackoff)
            span += rung + StallClass + LoadFloor;
        }
        return new(span);
    }

    /// <summary>The ceiling every wait under this budget is bounded by (the product part plus the measured
    /// slack the factory adds — the load floor, and the stall class where the budget spans stalled
    /// continuations).</summary>
    public TimeSpan Ceiling { get; }

    private TimingBudget(TimeSpan ceiling) => Ceiling = ceiling;
}
