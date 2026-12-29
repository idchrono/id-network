namespace IdNet.Tests;

/// <summary>Spec #617: the budget policy every timing wait rides — one <see cref="Wait"/> helper, and every
/// ceiling a RATIO of a product interval (the mirrored constants below, each naming the product member it
/// mirrors) plus the measured load floor — never an ad-hoc literal at the call site. The ~28 private
/// WaitUntilAsync copies with their divergent magic budgets (5/8/10/12/15/20/45 s) are what this replaces:
/// a budget now says WHAT it is a multiple of, and <see cref="LoadFloor"/> is the one number tuned by
/// measurement (scripts/tests/load-verify.sh) instead of per test.</summary>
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

    /// <summary>The worst-case runner stall every ceiling carries as slack — the one tuned number in the policy,
    /// set from the stalls scripts/tests/load-verify.sh reports under busy-loop load (raise it if a family flakes
    /// under load; it only ever widens ceilings, never narrows them). Issue #628 measured a full-suite run's stalls
    /// but did NOT raise it: the widen is not unconditionally safe — a <see cref="Wait.SettleAsync"/> window that a
    /// product/test TTL bounds from above (IpDomainMapTests' floored-TTL settle, Beat(125) = 2.5 s + floor, must stay
    /// under its 5 s floor) breaks once the floor pushes the window past that TTL. The #628 timing flakes were each
    /// fixed at their cause (a call-site budget, a liveness knob, a collection lane) instead.</summary>
    public static TimeSpan LoadFloor { get; } = TimeSpan.FromSeconds(2);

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

    /// <summary>The ceiling every wait under this budget is bounded by (the product part plus the load floor).</summary>
    public TimeSpan Ceiling { get; }

    private TimingBudget(TimeSpan ceiling) => Ceiling = ceiling;
}
