using IdNet.Client.Tunnel;
using IdNet.Core.Net;

namespace IdNet.Client.Diagnostics;

/// <summary>The connectivity layers a doctor run walks, in dependency order (plan diagnostics-doctor-page): each layer assumes
/// the ones before it work — you cannot learn anything from an egress probe while the control session is down — so the runner
/// executes them strictly in this enum's order and a failed gate check skips everything above. New layers append at the end so
/// existing positions (and the UI's grouping) never shift — with ONE exception (plan leak-guard-desktop): <see cref="LeakGuard"/>
/// leads the walk because it judges a state that exists BEFORE and BESIDE every network layer (the OS egress block the tunnel
/// depends on), and being skipped behind a failed lower gate is exactly wrong for it — the guard is what turns a broken server
/// into "LAN only", the doctor must name that first. Serialization is enum-BY-NAME (camelCase), so the inserted position is
/// wire-safe; only the walk order moved.</summary>
public enum DiagLayer
{
    /// <summary>The OS leak guard: does the installed block match the connect intent (plan leak-guard-desktop). Never a gate —
    /// a guard verdict never invalidates the layers below it, and nothing may ever hide it.</summary>
    LeakGuard,

    /// <summary>Raw reachability of the profile's server control address (TCP + TLS).</summary>
    Server,

    /// <summary>The registered, acknowledged control session on top of that connection.</summary>
    ControlPlane,

    /// <summary>Mesh name resolution (<c>&lt;name&gt;.&lt;network&gt;.idnet</c>) and DoH egress for foreign names.</summary>
    Dns,

    /// <summary>TUN device, overlay IP and the fwmark/escape-route policy routing around it.</summary>
    TunRouting,

    /// <summary>Data-plane paths to directory peers (direct vs relay, drop counters).</summary>
    DataPlane,

    /// <summary>Traffic leaving through the active gateway to the public internet.</summary>
    GatewayEgress,

    /// <summary>Heuristics over live stats counters (e.g. the FM1 frozen-rx signature).</summary>
    Health,
}

/// <summary>What the leak guard <c>leak-guard</c> check compares installed reality against (plan leak-guard-desktop): the
/// DesktopApp lifecycle truth — <see cref="Armed"/> means the connect desire stands with the guard installed (armed at the
/// Connect press, released only by an explicit Disconnect or a target switch off the tunnel) — and <see cref="Expected"/>,
/// the very policy last handed to the platform, so "stale allow-list" means drifted from THIS, not from a guess. Null from
/// the provider = this host has no guard seam (Android) and the check Skips. <see cref="ArmError"/> (plan #177) is the
/// message of a FAILED install attempt for the still-standing connect desire — "not armed" without it is an honest idle
/// state, with it it is an unguarded session and the check FAILS: clearing the intent on a throw used to hide exactly the
/// pfctl-bug incident behind a quiet pass.</summary>
public sealed record DiagLeakGuardWanted(bool Armed, GuardPolicy? Expected, string? ArmError = null);

/// <summary>The block-row projection for <c>internet-filter</c> (plan internet-filter #161, re-homed onto the ONE table by
/// plan one-routing-table #283): how many enabled block rows the table carries (and how many of them steer by NAME — those
/// need the DNS observation to match), whether a rule-applying session runs right now (connected full tunnel — exit-node
/// sessions forward and never apply rows), the live reason observation is not running, and the cumulative refusal counter.
/// The wiring reads routing.json + the live engine + the stats store each call; null provider = host without the seam →
/// the check reports Skip.</summary>
public sealed record DiagBlockRulesState(bool Applying, int BlockCount, int DomainBlockCount, string? DomainsInertReason, long Refused);

/// <summary>The exit-role INTENT behind <c>exit-nat</c> (plan exit-node-role honesty #181): the process role flag DesktopApp
/// carries from <c>--exit-node</c>/<c>IDNET_EXIT_NODE</c> — the machine's NAT reality (<c>ip_forward</c>, IDNET/IDFWD) is
/// judged against exactly this truth. Null provider = host without a role seam → the check reports Skip.</summary>
public sealed record DiagExitNatIntent(bool ExitRoleActive);

/// <summary>Outcome vocabulary shared by every check and the UI color coding: green/yellow/red/grey.</summary>
public enum DiagStatus
{
    /// <summary>The layer/probe behaves as expected.</summary>
    Pass,

    /// <summary>Something is off but not provably broken (heuristic suspicion, degraded mode) — never blocks higher layers.</summary>
    Warn,

    /// <summary>Proven broken (including a timed-out probe); a gate check failing this way skips all higher layers.</summary>
    Fail,

    /// <summary>Not executed: blocked by a failed lower-layer gate, the time budget ran out, or the situation does not apply.</summary>
    Skip,
}

/// <summary>One check's verdict for one run. Serialized verbatim into the report JSON via <c>Web/Api/ApiJson</c> (camelCase
/// properties, lowercase enums), so field names here are wire contract once the diag API ships. <see cref="Hint"/> is the
/// operator-facing "what to do next" line shown under failures (FM-catalog references where applicable); null on passes.</summary>
public sealed record DiagCheckResult(
    string Id,
    DiagLayer Layer,
    string Title,
    DiagStatus Status,
    string Detail,
    string? Hint,
    double DurationMs);

/// <summary>One check's terminal status DURING a run — the payload of the SSE "diag-progress" frames (issue #459): the run id the
/// runner minted at start, so the SPA can tell the page's own run's frames (dropped once its report is rendered) from a run started
/// elsewhere. Serialized camelCase as <c>{ runId, checkId, status }</c>.</summary>
public sealed record DiagProgress(string RunId, string CheckId, DiagStatus Status);

/// <summary>All checks of one layer inside a <see cref="DiagRunReport"/>, in registration order.</summary>
public sealed record DiagLayerReport(DiagLayer Layer, IReadOnlyList<DiagCheckResult> Checks);

/// <summary>The full result of one doctor run — the body <c>POST /api/diag/run</c> returns and the SPA renders:
/// <c>{ runId, startedUtc, durationMs, layers: [{ layer, checks: [...] }] }</c>. Layers with no registered checks are
/// omitted; blocked layers appear with every check marked <see cref="DiagStatus.Skip"/>.</summary>
public sealed record DiagRunReport(
    string RunId,
    DateTime StartedUtc,
    double DurationMs,
    IReadOnlyList<DiagLayerReport> Layers);
