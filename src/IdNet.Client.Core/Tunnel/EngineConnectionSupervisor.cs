using IdNet.Core.Mesh;

namespace IdNet.Client.Tunnel;

// #641: the reconnect supervisor's vocabulary — the per-session state it operates on. It stays Engine-nested (the
// public records the tests reference as Engine.X are untouched); the alias keeps the moved bodies verbatim.
using Session = IdNet.Client.Tunnel.Engine.Session;

/// <summary>#641: the engine's IN-SESSION AUTO-RECONNECT supervisor, extracted verbatim from the <see cref="Engine"/>
/// façade (plan auto-reconnect, the #619 starvation hardening and the #414 stop/install epoch logic): the tunnel-death
/// watch, the bounded re-establishment loop (<see cref="ReconnectAsync"/>) with its backoff/pacing, the arm/disarm
/// pair and the attempt-settlement waits. The façade keeps the public surface (Connect/Disconnect/Shutdown, the
/// <see cref="Engine.AutoReconnectActive"/> flag, the session-swap epochs' writers) and the session lifecycle; this
/// collaborator references only the <see cref="EngineContext"/> (the shared session-swap cluster + state scalars) and
/// the three façade seams it cannot own — the state-change signal, the teardown pair and the connect build — never
/// the façade back. The #414 epoch atomicity is unchanged: the stop bump and the session read stay in ONE
/// <c>Gate</c> hold on the façade side, and the loop carries the epoch it captured to the swap.</summary>
internal sealed class ConnectionSupervisor
{
    private readonly EngineContext _ctx;
    private readonly Action _fireStateChanged;                  // the façade's FireStateChanged — the reconnecting/settle frames ride the state signal
    private readonly Func<Session, string, Task> _teardown;     // the façade's teardown pair — each attempt starts from a clean slate (TeardownCurrentAsync)
    private readonly Func<ConnectParams, int, CancellationTokenSource?, string?> _connectCore; // the façade's session build — the swap refuses a stale epoch or a disarmed/replaced loop (#414)

    internal ConnectionSupervisor(
        EngineContext ctx,
        Action fireStateChanged,
        Func<Session, string, Task> teardown,
        Func<ConnectParams, int, CancellationTokenSource?, string?> connectCore)
    {
        _ctx = ctx;
        _fireStateChanged = fireStateChanged;
        _teardown = teardown;
        _connectCore = connectCore;
    }

    // ---- in-session auto-reconnect (plan auto-reconnect) ----------------------------------------------

    /// <summary>Watches a session's TUN pump for an exit that is NOT our own cancellation — the tunnel-died signal. StartAsync assigns Node.TunPump only after registration completes, so poll briefly until it exists; if registration fails first this watch simply exits with the session's teardown.</summary>
    internal void WatchForTunnelDeath(Session s, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested && s.Node.TunPump is null)
                {
                    await Task.Delay(50, ct).ConfigureAwait(false); // StartAsync assigns the pump right after registration
                }

                var pump = s.Node.TunPump; if (pump is null || ct.IsCancellationRequested)
                {
                    return;
                }

                try { await pump.ConfigureAwait(false); }
                catch (OperationCanceledException) { /* intentional teardown */ return; }
                catch (Exception e) // an unlogged fault here is undiagnosable: "tun pump exited" must say WHY the read loop died
                {
                    var why = e.InnerException is { } i ? $"{e.GetType().Name}: {e.Message} — inner: {i.GetType().Name}: {i.Message}" : $"{e.GetType().Name}: {e.Message}";
                    AppLog.Warn($"tun pump exited unexpectedly: {why}"); // a dead read loop means the tunnel died either way — re-establish below
                }
            }
            catch (OperationCanceledException) { return; } // session torn down while waiting for registration to finish

            if (!s.Cts.IsCancellationRequested && IsCurrentSession(s))
            {
                ArmReconnect("tun pump exited");
            }
        });
    }

    /// <summary>True when this session is still THE active one — a stale pump exit from an already-superseded session must not re-arm with its old params.</summary>
    private bool IsCurrentSession(Session s)
    {
        lock (_ctx.Gate)
        {
            return ReferenceEquals(_ctx.Session, s);
        }
    }

    /// <summary>Arms the bounded re-establishment loop. Captures the dying session's immutable ConnectParams under the Gate lock before any teardown; each attempt tears down what remains and reconnects from scratch.</summary>
    private void ArmReconnect(string reason)
    {
        ConnectParams? single = null; CancellationTokenSource cts; int epoch;
        lock (_ctx.Gate)
        {
            if (_ctx.ReconCts is not null)
            {
                return; // already armed — idempotent
            }

            var cur = _ctx.Session;
            single = cur?.Params;
            if (single is null) { AppLog.Warn($"reconnect: tunnel died ({reason}) but no active session to re-establish — not arming"); return; }
            if (_ctx.SessionEpoch != _ctx.StopEpoch) { AppLog.Warn($"reconnect: tunnel died ({reason}) but a stop landed since this session was installed — not arming"); return; } // #414 FU1: that stop orphaned this session — arming here would carry the post-stop epoch and the attempt would install a session after it (the residual revival path: a pump death between DisconnectAsync's disarm and its teardown clearing the session)
            cts = new CancellationTokenSource(); _ctx.ReconCts = cts;
            epoch = _ctx.StopEpoch; // #414: captured together with the owner token — the swap refuses the attempt once a stop landed since the arm
        }
        _ctx.ReconAttempts = 0; // one budget per failure sequence (reset only by a Connected state that held, or on arm for the next sequence)
        AppLog.Warn($"tunnel lost mid-session ({reason}) — auto-reconnecting (up to {MeshNode.MaxReconnectAttempts} attempts)");
        _ctx.State = TunnelState.Connecting; _ctx.Status = "reconnecting…"; _fireStateChanged();
        _ = Task.Run(() => ReconnectAsync(cts, single, epoch));
    }

    /// <summary>The bounded re-establishment loop: tear down what remains of the dead session (stats end reason "tunnel lost" keeps stats.json honest), reconnect with the captured params, and wait for it to actually reach Connected — Connect() returns as soon as the pump exists, so a registration failure only surfaces 15 s later inside the pump. Exhaustion → Idle + visible error; cancellation (user intent) → silent exit, and a stopped engine settles to Idle.</summary>
    private async Task ReconnectAsync(CancellationTokenSource cts, ConnectParams single, int stopEpoch)
    {
        var ct = cts.Token;
        try
        {
            while (!ct.IsCancellationRequested && _ctx.ReconAttempts < MeshNode.MaxReconnectAttempts)
            {
                await TeardownCurrentAsync("tunnel lost").ConfigureAwait(false); // clean slate (no-op when already down — a failed attempt's own failure path tears it down)
                if (ct.IsCancellationRequested) { return; } // #414: a stop landed while the teardown ran — build nothing; the finally settles the stopped engine

                _ctx.State = TunnelState.Connecting;
                _ctx.Status = $"reconnecting… (attempt {_ctx.ReconAttempts + 1}/{MeshNode.MaxReconnectAttempts})";
                _fireStateChanged();

                string? err = _connectCore(single, stopEpoch, cts); // #414: the swap refuses this attempt once a stop superseded the epoch or disarmed/replaced the loop
                if (err is not null) { AppLog.Warn($"reconnect attempt {_ctx.ReconAttempts + 1} failed: {err}"); _ctx.ReconAttempts++; }
                else if (!await AwaitSessionSettledAsync(ct).ConfigureAwait(false)) { AppLog.Warn($"reconnect attempt {_ctx.ReconAttempts + 1} did not reach a connected session (registration failure or teardown)"); _ctx.ReconAttempts++; }
                else if (CurrentTunDead()) { AppLog.Warn($"reconnect attempt {_ctx.ReconAttempts + 1} reached Connected but its TUN pump is already dead — retrying"); _ctx.ReconAttempts++; }
                else
                {
                    return; // live and Connected with a living data plane — its own pump watch re-arms on the next death, budget already reset there
                }

                if (ct.IsCancellationRequested)
                {
                    return;   // user Stop/Connect landed mid-attempt: no further attempts, silent exit
                }

                try { await Task.Delay(MeshNode.ReconnectBackoff(_ctx.ReconAttempts), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }

            if (ct.IsCancellationRequested)
            {
                return; // user intent — silent exit
            }

            _ctx.State = TunnelState.Idle;
            _ctx.Status = $"error: reconnect failed after {MeshNode.MaxReconnectAttempts} attempts — press Connect";
            _fireStateChanged();
        }
        finally
        {
            bool ownedIt; bool settleIdle = false;
            lock (_ctx.Gate)
            {
                ownedIt = ReferenceEquals(_ctx.ReconCts, cts);
                if (ownedIt)
                {
                    _ctx.ReconCts = null;
                }
                else if (ct.IsCancellationRequested && _ctx.Session is null && _ctx.TeardownInFlight is null)
                {
                    // #414: the loop ended by a stop (disarmed by Disconnect/Shutdown/a user connect) and nothing else
                    // owns the state now — settle Idle HERE, whether or not it still owned the slot: a stopped loop must
                    // never leave the UI on "reconnecting… (attempt n/10)".
                    _ctx.State = TunnelState.Idle;
                    _ctx.Status = "disconnected";
                    settleIdle = true;
                }
            }

            if (ownedIt || settleIdle)
            {
                _fireStateChanged(); // plan startup-connect-self-heal: loop end is itself news for host layers — on budget exhaustion they take over HERE. The earlier Idle transition fired while AutoReconnectActive was still set, so their wake-up stood down then and must be woken again now that it has cleared; a superseded exit fires nothing new — except the #414 settle above, which is exactly the news a stopped engine needs
            }
        }
    }

    /// <summary>Waits for a freshly started session to either reach Connected or die. Connect() returns as soon as the pump task exists — registration failures surface 15 s later inside the pump, so an auto-reconnect attempt cannot be judged by its return value alone.</summary>
    private async Task<bool> AwaitSessionSettledAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(40); // > the pump's 15 s overlay-IP wait + margin for interface setup
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (_ctx.State == TunnelState.Connected)
            {
                return true;   // live session — its own pump watch re-arms on the next death
            }

            bool gone = false; lock (_ctx.Gate)
            {
                gone = _ctx.Session is null;  // teardown ran before Connected: registration failure, or a user disconnect racing us (which also cancels ct)
            }

            if (gone || _ctx.State == TunnelState.Idle)
            {
                return false;
            }

            try { await Task.Delay(250, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return false; }
        }
        return _ctx.State == TunnelState.Connected; // timeout: judge by current state — a session stuck in Connecting past the deadline is not one we can count on
    }

    /// <summary>True when the live session's TUN pump has already faulted. Closes the arm race where a pump death lands while this loop is mid-attempt and ArmReconnect swallows it, leaving "Connected" with a dead data plane.</summary>
    private bool CurrentTunDead()
    {
        Session? s; lock (_ctx.Gate)
        {
            s = _ctx.Session;
        }

        return _ctx.State == TunnelState.Connected && (s?.Node.TunPump is null || s.Node.TunPump.IsCompleted);
    }

    /// <summary>Tears down whatever session is currently active, with an end reason that keeps stats.json honest (plan auto-reconnect risk note). No-op when idle.</summary>
    private async Task TeardownCurrentAsync(string reason)
    {
        Session? session;
        lock (_ctx.Gate) { session = _ctx.Session; }
        if (session is not null && !session.TornDown)
        {
            await _teardown(session, reason).ConfigureAwait(false);
        }
    }

    /// <summary>Cancels an armed reconnect loop. Called on user Connect/Disconnect and Shutdown — no reconnect loop survives intentional teardown.</summary>
    internal void DisarmReconnectLoop(string why)
    {
        CancellationTokenSource? cts; lock (_ctx.Gate) { if (_ctx.ReconCts is null) { return; } cts = _ctx.ReconCts; _ctx.ReconCts = null; }
        AppLog.Info($"auto-reconnect loop stopped ({why})");
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* already gone */ }
    }
}
