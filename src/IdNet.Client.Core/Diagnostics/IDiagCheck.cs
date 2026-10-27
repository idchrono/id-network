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

    /// <summary>Runs the probe against whatever live state <paramref name="ctx"/> exposes. Must complete or cancel within
    /// the runner's budgets; must not assume any particular context provider is non-null (report Skip instead).</summary>
    Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct);
}
