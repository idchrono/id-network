namespace IdNet.Client.Diagnostics;

/// <summary>A single diagnostic probe (plan diagnostics-doctor-page step 1): one file per check under <c>Diagnostics/Checks/</c>.
/// Deliberately a tiny interface over data + one async method so the suite is just a list — trivially unit-testable with fakes,
/// and adding a check never touches the runner. Implementations must honour the cancellation token passed to their
/// <c>RunAsync</c> (the runner enforces a hard timeout by abandoning them, but only cooperative checks release their sockets
/// promptly) and should return rather than throw: an escaping exception lands in the report as a Fail with the exception message.</summary>
public interface IDiagCheck
{
    /// <summary>Stable wire id shown in the CLI/API/UI ("server-tcp"); unique across the whole suite.</summary>
    string Id { get; }

    /// <summary>Which dependency layer this check belongs to — decides when it runs.</summary>
    DiagLayer Layer { get; }

    /// <summary>Human-readable one-liner for the checklist row ("Server control port reachable").</summary>
    string Title { get; }

    /// <summary>Whether a <see cref="DiagStatus.Fail"/> here makes every remaining higher-layer check meaningless
    /// (skipped, naming this id). Non-gate failures are reported but let the walk continue.</summary>
    bool Gate { get; }

    /// <summary>Plan #177: run this check even when a lower-layer gate has already failed — the skip cascade may never hide
    /// evidence this check carries ABOUT that very failure. <c>leak-guard</c> holds that position by leading the walk;
    /// <c>tun-routing</c> (whose escape-route probe IS the FM2 signature of a failed server-tcp) cannot lead, so it declares
    /// the exemption. The flag only defeats the gate skip — the check's verdict obeys the same <see cref="Gate"/> rules
    /// and its own Skip conditions remain its own.</summary>
    bool Unskippable => false;

    /// <summary>Runs the probe against whatever live state <paramref name="ctx"/> exposes. Must complete or cancel within
    /// the runner's budgets; must not assume any particular context provider is non-null (report Skip instead).</summary>
    Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct);
}
