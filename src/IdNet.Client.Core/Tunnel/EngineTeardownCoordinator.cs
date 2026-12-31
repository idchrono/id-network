using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Core.Mesh;

namespace IdNet.Client.Tunnel;

// #641: the teardown coordinator's vocabulary — the per-session state it operates on and the session-end record it
// fires. They stay Engine-nested (the public records the tests reference as Engine.X are untouched); the aliases keep
// the moved bodies verbatim.
using Session = IdNet.Client.Tunnel.Engine.Session;
using SessionEndInfo = IdNet.Client.Tunnel.Engine.SessionEndInfo;

/// <summary>#641: the engine's TEARDOWN PAIR + the #241 shutdown completion, extracted verbatim from the <see cref="Engine"/>
/// façade: <see cref="TeardownAsync"/> (the #241 single-flight teardown — the #415 install-lock flip, the DNS-gate-thread
/// removal await, the platform/kernel removals, the node/Tun disposal and the Idle publication), <see cref="TeardownOnExitAsync"/>
/// and the exit shutdown path (the idempotent flag, the #414 epoch bump, the #619-F2 DNS-gate-thread stop pulse and the
/// completion signal that rides the in-flight owner). The façade keeps the public surface (Shutdown/ShutdownCompleted/
/// WaitForShutdownCompletion forward here; DisconnectAsync keeps its epoch bump + session read under the Gate and calls
/// in) and the DNS-gate thread itself; this collaborator references only the <see cref="EngineContext"/>, the platform,
/// and the seams it cannot own — the state-change signal, the session-end event, the DNS-gate-thread hop, the gate-stop
/// pulse and the four node-event forwarders it unsubscribes with — never the façade back. The #241/#415 lock order is
/// unchanged: the Gate holds are the same holds, the install-lock flip is the same flip, and the completion signal is
/// still only ever set by the owner or the ride.</summary>
internal sealed class TeardownCoordinator
{
    private readonly EngineContext _ctx;
    private readonly IClientPlatform _platform;                 // the kernel removals: TeardownFullTunnel / TeardownExitNodeNat / the app-mode reflection block
    private readonly Action _fireStateChanged;                  // the façade's FireStateChanged — the Idle frame rides the state signal
    private readonly Action<SessionEndInfo> _fireSessionEnded;  // the façade's SessionEnded event — the final counters ride it
    private readonly Func<Session, Task> _removeSessionDns;     // the façade's DNS-gate-thread hop: RunDnsGateStepAsync(s, () => _dnsGate.RemoveSessionDns(s)) — the removal runs on the dedicated thread, awaited not blocked
    private readonly Action _requestDnsGateStop;                // the façade's #619-F2 pulse: _dnsGateStopRequested + Monitor.Pulse under the queue gate, called INSIDE the Gate hold exactly where it sat before
    private readonly Action<ControlLinkLost> _forwardLinkLost;              // the façade's node-event forwarders — unsubscribed with the SAME delegate instances the node was handed (exact-delegate rule)
    private readonly Action<ControlLinkRestored> _forwardLinkRestored;
    private readonly Action<int> _forwardControlLinkReconnecting;           // #339
    private readonly Action<int, string, TimeSpan> _forwardControlLinkReconnectFailed; // #379

    // Issue #241: the exit teardown's observable completion. ClientHost waits on it (bounded by a grace window)
    // BEFORE it final-flushes stats, disposes the app and detaches the log store — the route/DNS/leak-guard removal
    // happens inside TeardownAsync, and the old fire-and-forget raced the process exit, leaving the host
    // half-configured (stale DNS redirect, half-deleted rules, surviving Windows block).
    private readonly TaskCompletionSource _shutdownCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TeardownCoordinator(
        EngineContext ctx,
        IClientPlatform platform,
        Action fireStateChanged,
        Action<SessionEndInfo> fireSessionEnded,
        Func<Session, Task> removeSessionDns,
        Action requestDnsGateStop,
        Action<ControlLinkLost> forwardLinkLost,
        Action<ControlLinkRestored> forwardLinkRestored,
        Action<int> forwardControlLinkReconnecting,
        Action<int, string, TimeSpan> forwardControlLinkReconnectFailed)
    {
        _ctx = ctx;
        _platform = platform;
        _fireStateChanged = fireStateChanged;
        _fireSessionEnded = fireSessionEnded;
        _removeSessionDns = removeSessionDns;
        _requestDnsGateStop = requestDnsGateStop;
        _forwardLinkLost = forwardLinkLost;
        _forwardLinkRestored = forwardLinkRestored;
        _forwardControlLinkReconnecting = forwardControlLinkReconnecting;
        _forwardControlLinkReconnectFailed = forwardControlLinkReconnectFailed;
    }

    /// <summary>Completes when the teardown started by <see cref="Engine.Shutdown"/> finishes — already completed when the
    /// shutdown found neither a live session nor a teardown already in flight. Never faults: a best-effort teardown
    /// that failed is still finished. Stays incomplete until <see cref="Engine.Shutdown"/> is called.</summary>
    internal Task ShutdownCompleted => _shutdownCompleted.Task;

    /// <summary>Blocks up to <paramref name="cap"/> for the completion signal and returns <see langword="false"/> when
    /// the cap elapses — the caller proceeds either way: a wedged teardown must never hang shutdown (issue #241). The
    /// signal is only ever completed successfully, so the wait never throws.</summary>
    internal bool WaitForShutdownCompletion(TimeSpan cap) => _shutdownCompleted.Task.Wait(cap);

    /// <summary>Hard shutdown used at process exit: tears down whatever session exists, best effort, no await storms.
    /// The completion of that teardown is observable through <see cref="ShutdownCompleted"/>. The caller
    /// (<see cref="Engine.Shutdown"/>) disarms the reconnect loop first — no loop may outlive the process.</summary>
    internal void Shutdown()
    {
        Session? session;
        lock (_ctx.Gate)
        {
            if (_ctx.ShutdownStarted)
            {
                return; // idempotent: the first call owns the teardown AND the completion signal — never a second teardown task
            }

            _ctx.StopEpoch++; // #414: record the stop — a ConnectCore build still resolving (or the loop's own attempt) is refused at the swap, so nothing installs after the process exit
            _ctx.ShutdownStarted = true;
            // #619 F2: the DNS-gate thread's termination path — shutdown IS the engine's end of life, so the thread
            // must end with it instead of blocking on the queue gate forever. The flag rides the queue's own gate
            // (the thread reads it there); the pulse wakes an idle thread, which ends on the first drained-queue
            // pass — and an item enqueued after the signal (the exit teardown's own DNS steps race it) starts the
            // thread again through the façade's enqueue, runs it, and ends the same way: no item is ever dropped, and
            // the thread never outlives the engine. Lock order: this adds Gate → the queue gate only — nothing
            // takes Gate, _dnsGate or InstallLock while holding the queue gate, so the #415 order is not inverted.
            _requestDnsGateStop();

            session = _ctx.Session;
            if (session is null)
            {
                if (_ctx.TeardownInFlight is { } owner)
                {
                    // No session, but its teardown may still run: the owner clears the session BEFORE the kernel
                    // removals, so a stop racing a Disconnect finds the session gone while the route/DNS removal is
                    // mid-list — completing here would exit out from under it (issue #241). Ride the owner instead.
                    owner.Task.ContinueWith(static (_, s) => ((TaskCompletionSource)s!).TrySetResult(), _shutdownCompleted, TaskScheduler.Default);
                }
                else
                {
                    _shutdownCompleted.SetResult(); // nothing to tear down and nothing in flight — the signal is completed right here
                }

                return;
            }
        }

        session.Cts.Cancel();
        _ = Task.Run(() => TeardownOnExitAsync(session));
    }

    /// <summary>Runs the captured exit teardown and completes the completion signal whatever happens to the
    /// best-effort work (issue #241) — the waiters above must never hang on it.</summary>
    private async Task TeardownOnExitAsync(Session s)
    {
        try
        {
            await TeardownAsync(s, "stopped", logFinal: false);
        }
        finally
        {
            _shutdownCompleted.TrySetResult();
        }
    }

    internal async Task TeardownAsync(Session s, string finalStatus, bool logFinal = true)
    {
        // Issue #241: single-flight teardown. The first caller OWNS the kernel work (TornDown keeps its meaning
        // for the many "is this session still live" checks); every later caller waits for the owner to FINISH
        // instead of returning at once — Shutdown()'s captured teardown can lose that race to the pump's finally
        // (Cts.Cancel wakes it), and the shutdown completion signal is only honest if it rides the owner.
        // #415: the flip happens under the session's install lock — the same lock every pump setup step takes —
        // so a teardown that lands mid-setup waits for the step in progress before it removes anything, and every
        // later step sees the flip (or the cancelled CTS) and skips. Nothing else locks the session object.
        Task? inFlight = null;
        TaskCompletionSource? ownerSignal = null;
        lock (s.InstallLock)
        {
            if (s.TornDown)
            {
                inFlight = s.TeardownCompleted!; // set with TornDown under this lock — an owner always exists
            }
            else
            {
                s.TornDown = true;
                ownerSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                s.TeardownCompleted = ownerSignal.Task;
            }
        }

        if (ownerSignal is not null)
        {
            lock (_ctx.Gate)
            {
                _ctx.TeardownInFlight = ownerSignal; // published under the Gate BEFORE the session is cleared below: a Shutdown() that finds no session always finds the running teardown instead (issue #241)
            }
        }

        if (inFlight is not null)
        {
            await inFlight.ConfigureAwait(false);
            return;
        }

        var routing = s.Routing; // captured before the session fields are cleared — the platform needs the server/overlay IPs
        try
        {
            lock (_ctx.Gate)
            {
                if (ReferenceEquals(_ctx.Session, s))
                {
                    _ctx.Session = null;
                }
            }
            // Session stats BEFORE the node dies: the counters are final and the node object is still ours.
            _fireSessionEnded(new SessionEndInfo(finalStatus, s.Node.GetTrafficStats()));
            try
            {
                s.Cts.Cancel();
                // #619 item 2: the removal runs on the engine's dedicated DNS-gate thread and is AWAITED, not blocked
                // on — TeardownDnsRedirect is a synchronous platform call (uci + a dnsmasq restart on OpenWrt: seconds)
                // and must not occupy this thread. An in-flight re-apply (the exit-routing re-apply -> EnsureLocalDns) must
                // not rebuild the resolver or reinstall the redirection after teardown — and both removals happen here
                // so they cannot race a re-apply (the gate thread runs queued items in order, after any re-apply that
                // was queued first). The cancellation above is what makes a racing EnsureLocalDns bail out.
                await _removeSessionDns(s).ConfigureAwait(false); // #641: the removal half lives on the DnsGate collaborator (RemoveSessionDns) behind the façade's gate-thread hop — same _dnsGate hold, same gate thread, same ordering as before
                if (s.AppMode && _platform is IAppLocalEgress appEgress)
                {
                    s.Node.LocalEgress = null; // plan macos-app-groups: stop reflecting before the block goes
                    s.AppDirectInstalled = false;
                    try { appEgress.RemoveAppDirect(); } catch { /* best effort by contract — cleanup-routing covers a leftover */ }
                }

                try { s.LocalExit?.Dispose(); s.LocalExit = null; } catch { /* already gone */ } // per-destination routes go BEFORE the global rule/table flush (plan local-exit-node) — and it unsubscribes from the map first, so a racing Record cannot re-apply mid-teardown

                try { s.Domains?.Dispose(); } catch { /* already gone */ } // per-session IP→domain map (plan exit-node-domain-rules)
                _platform.TeardownFullTunnel(routing); // idempotent + best-effort on the platform side — removes whatever global rule this session's mode installed
                if (s.Params.ExitNode)
                {
                    _platform.TeardownExitNodeNat(); // #247: the exit role's NAT leaves with the session — best-effort + idempotent by contract, and a role-on re-converges through SetupExitNodeNat
                }
                try
                {
                    s.Node.LinkLost -= _forwardLinkLost;
                    s.Node.LinkRestored -= _forwardLinkRestored;
                    s.Node.ControlLinkReconnectAttempt -= _forwardControlLinkReconnecting; // #339: the same delegate instances the node was handed — equal delegates, unsubscribes cleanly
                    s.Node.ControlLinkReconnectFailed -= _forwardControlLinkReconnectFailed; // #379: same exact-delegate rule
                    if (s.UpdateHandler is { } uh)
                    {
                        s.Node.UpdateChanged -= uh; // plan client-auto-update: same exact-delegate rule as the DNS policy handler
                    }
                }
                catch { /* never subscribed */ }
                _ctx.ControlLinkReconnectAttempt = 0; // #339 F1: a session dying with its link down never raises LinkRestored — the attempt number goes with the session, not just with a restore
                await s.Node.DisposeAsync();
            }
            catch (Exception e) { AppLog.Warn($"teardown: {e.Message}"); }
            try { s.Tun.Dispose(); } catch { /* best effort */ }

            _ctx.State = TunnelState.Idle;
            _ctx.Status = finalStatus;
            if (logFinal)
            {
                AppLog.Info(finalStatus);
            }

            _fireStateChanged();
            await Task.CompletedTask;
        }
        finally
        {
            lock (_ctx.Gate)
            {
                if (ReferenceEquals(_ctx.TeardownInFlight, ownerSignal))
                {
                    _ctx.TeardownInFlight = null; // the owner is done (or completing) — nothing left for a later shutdown to ride
                }
            }

            ownerSignal!.TrySetResult(); // the owner ALWAYS completes — late callers (and the shutdown signal) must never hang on it
        }
    }
}
