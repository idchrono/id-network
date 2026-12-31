namespace IdNet.Client.Tunnel;

// #641: the engine's shared mutable state — the session-swap cluster the _gate lock guards, plus the state/status
// scalars the façade, the pump, the reconnect supervisor and the teardown coordinator all write. The MeshNodeContext
// pattern (IdNet.Core/Mesh): the collaborators reference only this data plus their ctor delegates — never each other
// and never back to the Engine façade that owns and wires them. Gate is the ONE lock instance the whole cluster was
// always guarded by (the old Engine._gate, moved here whole): every lock (_gate) site became lock (_ctx.Gate) with the
// same critical sections, so the #415 lock order and the #414 epoch atomicity are unchanged field for field.
/// <summary>The engine's shared state, written by the façade's lifecycle methods and the collaborators (#641): the
/// session slot (the live <see cref="Engine.Session"/> + the #414 stop/install epochs), the auto-reconnect loop's
/// owner token + budget, the #241 shutdown/teardown-in-flight signals, and the state/status scalars every path
/// settles. The collaborators reference only this data plus their ctor delegates — never each other and never back to
/// the <see cref="Engine"/> façade that owns and wires them.</summary>
internal sealed class EngineContext
{
    /// <summary>The one lock instance guarding the session-swap cluster (the engine's former <c>_gate</c>): the
    /// session, both epochs, the reconnect owner token, the teardown-in-flight signal and the shutdown flag are
    /// read/written under it in the exact critical sections they always were — the swap that refuses a stale epoch,
    /// the stop that bumps the epoch and reads the session in ONE hold, the loop finally that settles a stopped
    /// engine. Moving the field here changed the field's home, never the lock's identity or its hold sizes.</summary>
    internal readonly object Gate = new();

    /// <summary>The live session (null when idle) — swapped under <see cref="Gate"/> by the connect build and the
    /// teardown; read by every projection the façade exposes.</summary>
    internal Engine.Session? Session;

    // #414: the stop epoch — bumped by every DisconnectAsync/Shutdown() under Gate, before they read Session. Every
    // ConnectCore carries the epoch its caller captured (Connect before its disarm, ArmReconnect together with
    // ReconCts) and the swap refuses a stale one, so a stop that lands while a session is being built (DoH
    // pre-resolve, TUN, node) or while the loop is tearing down/dialing can never install one — and nothing installs
    // after Shutdown().
    internal int StopEpoch; // under Gate

    // #414 (fixer FU1): the StopEpoch value the CURRENT Session was installed under — written at the swap, next to
    // Session. A pump death landing between DisconnectAsync's disarm and its teardown clearing Session would
    // otherwise arm a loop carrying the POST-stop epoch (ArmReconnect captures whatever StopEpoch says at arm time)
    // and the attempt installs a session after the stop — the #414 failure mode in that millisecond-wide window. The
    // install epoch makes the orphan visible: ArmReconnect refuses when it differs from StopEpoch, and every stop
    // tears the session down, so after a bump the current session IS orphaned and the refusal never blocks a
    // legitimate arm.
    internal int SessionEpoch; // under Gate

    // In-session auto-reconnect (plan auto-reconnect): the TUN device can die mid-session (fd read error, interface
    // reset) while the node keeps "running" — the ConnectionSupervisor re-establishes the session with its captured
    // params. Bounded by MeshNode.MaxReconnectAttempts; user Connect/Disconnect/Shutdown cancels it via ReconCts.
    internal CancellationTokenSource? ReconCts; // non-null while the reconnect loop runs (under Gate) — doubles as the idempotent "loop armed" flag
    internal int ReconAttempts;                 // failures in the current sequence: reset when a session reaches Connected, and on arm for each fresh failure sequence

    // Issue #241: the teardown single-flight signals. ShutdownStarted is under Gate — Shutdown() starts the exit
    // teardown at most once. TeardownInFlight is under Gate — the single-flight owner's teardown signal while it
    // runs, so a shutdown that finds no session still rides the teardown already in flight (#241).
    internal bool ShutdownStarted;
    internal TaskCompletionSource? TeardownInFlight;

    // The state/status scalars — single-writer-per-session-convention scalars (the same writer set they always had:
    // the lifecycle methods, the pump, the supervisor and the teardown), read by the web/diag threads. Plain fields,
    // exactly the discipline the auto-properties had: no lock, no volatile.
    internal TunnelState State = TunnelState.Idle;
    internal string Status = "idle";

    /// <summary>The LAST session's platform exit-NAT outcome (#181): recorded around the <c>SetupExitNodeNat()</c>
    /// attempt at session start (the pump) and cleared when the next session is created (the façade's swap) — so it
    /// keeps describing the last session across a disconnect. Null = no session has run yet, or the last one was not
    /// exit-role.</summary>
    internal ExitNatOutcome? ExitNat;

    /// <summary>The attempt number of the last <see cref="Engine.ControlLinkReconnecting"/> (0 = no redial since the
    /// last registration). Written only by the node's control task or at session install/teardown (#339 F1: the
    /// number never outlives its session), the same writer set as <see cref="State"/>/<see cref="Status"/>.</summary>
    internal int ControlLinkReconnectAttempt;
}
