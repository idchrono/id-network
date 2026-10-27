namespace IdNet.Client.Diagnostics;

/// <summary>The connectivity layers a doctor run walks, in dependency order (plan diagnostics-doctor-page): each layer assumes
/// the ones before it work — you cannot learn anything from an egress probe while the control session is down — so the runner
/// executes them strictly in this enum's order and a failed gate check skips everything above. New layers append at the end so
/// existing positions (and the UI's grouping) never shift.</summary>
public enum DiagLayer
{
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
