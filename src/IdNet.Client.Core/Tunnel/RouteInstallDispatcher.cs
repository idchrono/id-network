namespace IdNet.Client.Tunnel;

/// <summary>#645: #619's dedicated-thread shape, generalized to the per-destination route owners. Each owner of
/// kernel routes (<see cref="LocalExitRouter"/>, <see cref="DirectEndpointRoutes"/>, <see cref="DohProviderRoutes"/>)
/// gets one of these: a single DEDICATED background thread runs the blocking platform calls (the synchronous
/// <c>ProcessRunner.Run</c> behind AddDirectRoute/AddTunnelRoute and friends), so a hung <c>ip rule</c> install
/// never occupies a pool thread and a burst of triggers coalesces into at most one pass per window. The field
/// evidence this removes: every observed DNS answer fired <see cref="IpDomainMap.Changed"/> → an apply on a pool
/// thread → blocking install; under DNS churn those piled up until the pool starved and the process froze.</summary>
/// <para/>
/// Two submission modes mirror the two caller kinds:
/// <list type="bullet">
/// <item><see cref="Run"/> — the owner's synchronous public entries (Apply, SetEndpoints, SetPins): the item is
/// queued and the caller WAITS until it ran, preserving the owners' "returns converged" contract (the engine's
/// ordering — rows landed before the state frame fires, routes before the pinned client — rides on it).</item>
/// <item><see cref="Signal"/> — the high-frequency triggers (the map's Changed event, the grace timer):
/// fire-and-forget and COALESCED — at most one pending item at a time, running no earlier than the coalescing
/// window after the burst's first signal. Signal never blocks and never installs: it fires on the resolver's
/// answer path.</item>
/// </list>
/// The thread starts lazily on the first item (an idle owner never spawns one) and is a background thread.
/// <see cref="Stop"/> ends it once the queue drains — explicit items are never dropped (a Run caller waits on
/// one) and pending coalesced items are (advisory recomputes; the owner is going away) — so an owner disposed
/// per session never leaks the thread (#619 F2's end contract).</summary>
internal sealed class RouteInstallDispatcher : IDisposable
{
    /// <summary>#645: the coalescing window for signaled passes — a DNS-answer burst collapses into at most
    /// one install pass per window (~250 ms), bounding the route-install work under churn. The pass is a diff
    /// over the live set, so coalescing delays convergence by at most the window — negligible next to the
    /// 120 s grace window (<see cref="LocalExitRouter.DefaultGraceSeconds"/>).</summary>
    internal const int DefaultCoalesceMilliseconds = 250;

    /// <summary>The join bound <see cref="Stop"/> gives the thread to end: an idle thread ends at the next
    /// pulse (microseconds); one mid-install leaves with the install — a hung <c>ip rule</c> is bounded by the
    /// ProcessRunner timeout either way, and the owner's teardown takes its own lock behind this bound.</summary>
    private static readonly TimeSpan JoinBound = TimeSpan.FromSeconds(5);

    private readonly string _threadName;
    private readonly TimeSpan _coalesceWindow;
    private readonly Action<Exception>? _onFault;
    private readonly object _gate = new();
    private readonly List<Item> _queue = []; // caller holds _gate — at most ONE coalesced item is ever queued (Signal coalesces into it)
    private bool _coalescePending;           // under _gate — a coalesced item is queued; further signals drop into it
    private bool _stopRequested;             // under _gate — Stop() ran; the thread ends once the queue drains (#619 F2)
    private Thread? _thread;

    /// <summary>One queued pass: <c>work</c> is the owner's whole synchronized body (it takes the owner's own
    /// lock); <c>coalesced</c> marks a signal pass — runnable only once its window (<c>runAtUtc</c>) has expired;
    /// <c>done</c> is the Run caller's completion (explicit items only — a signal has no waiter).</summary>
    private sealed record Item(Action Work, bool Coalesced, DateTime RunAtUtc, TaskCompletionSource? Done);

    public RouteInstallDispatcher(string threadName, TimeSpan coalesceWindow, Action<Exception>? onFault = null)
    {
        _threadName = threadName;
        _coalesceWindow = coalesceWindow;
        _onFault = onFault;
    }

    /// <summary>Queues one work item and waits until it ran — the owner's synchronous contract, preserved: the
    /// caller sees the converged state when this returns. Dropped (a no-op) once <see cref="Stop"/> ran — an
    /// Apply racing a teardown must not resurrect routes (the owner's post-dispose contract). Never call this
    /// from the dispatcher's own thread: the wait would deadlock on itself.</summary>
    public void Run(Action work)
    {
        TaskCompletionSource done;
        lock (_gate)
        {
            if (_stopRequested)
            {
                return;
            }

            done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(new Item(work, false, DateTime.MinValue, done));
            EnsureThreadLocked();
        }

        done.Task.Wait(); // fault-safe: the thread catches every item fault and completes the waiter either way
    }

    /// <summary>Signals a coalesced pass — the high-frequency trigger's whole cost on the signaling thread (a
    /// queue add and a pulse; it fires on the resolver's answer path and must never block or install there).
    /// A burst of signals collapses into at most one pending item, running no earlier than the coalescing
    /// window after the burst's first signal. Dropped once <see cref="Stop"/> ran.</summary>
    public void Signal(Action work)
    {
        lock (_gate)
        {
            if (_stopRequested || _coalescePending)
            {
                return;
            }

            _coalescePending = true;
            _queue.Add(new Item(work, true, DateTime.UtcNow + _coalesceWindow, null));
            EnsureThreadLocked();
        }
    }

    /// <summary>Requests the thread's end (idempotent): it finishes the queued EXPLICIT items — a Run caller is
    /// waiting on one — drops pending coalesced ones and ends on the first drained pass (#619 F2's contract).
    /// The bounded join keeps a teardown from hanging on a mid-install thread; the owner's own lock serializes
    /// whatever outlives the bound.</summary>
    public void Stop()
    {
        Thread? thread;
        lock (_gate)
        {
            thread = _thread;
            if (thread is null)
            {
                return; // never started — nothing to end
            }

            _stopRequested = true;
            Monitor.Pulse(_gate);
        }

        try { thread.Join(JoinBound); }
        catch (ThreadInterruptedException) { /* the joiner was interrupted — the thread is background and dies with the process */ }
    }

    public void Dispose() => Stop();

    private void EnsureThreadLocked()
    {
        if (_thread is not null)
        {
            Monitor.Pulse(_gate);
            return;
        }

        _thread = new Thread(Loop) { IsBackground = true, Name = _threadName };
        _thread.Start();
    }

    private void Loop()
    {
        while (true)
        {
            Item item;
            lock (_gate)
            {
                while (true)
                {
                    var now = DateTime.UtcNow;
                    var pick = -1;
                    for (var i = 0; i < _queue.Count; i++)
                    {
                        // An explicit item is always runnable; a coalesced one waits out its window.
                        if (!_queue[i].Coalesced || _queue[i].RunAtUtc <= now) { pick = i; break; }
                    }

                    if (pick >= 0)
                    {
                        item = _queue[pick];
                        _queue.RemoveAt(pick);
                        if (item.Coalesced) { _coalescePending = false; } // the window is consumed — the next signal opens a new one
                        break;
                    }

                    if (_stopRequested)
                    {
                        // #619 F2: stopped and nothing runnable left — end. An explicit item cannot remain (it
                        // would be runnable, and Run only queues before the stop flag); a pending coalesced one
                        // is dropped here — an advisory recompute for an owner that is going away.
                        return;
                    }

                    // Wait for the earliest coalesced deadline, or for a pulse (a new item, or Stop). At most
                    // one coalesced item is queued, so the head is the only deadline that matters.
                    if (_queue.Count == 0)
                    {
                        Monitor.Wait(_gate);
                    }
                    else
                    {
                        var wait = _queue[0].RunAtUtc - DateTime.UtcNow;
                        Monitor.Wait(_gate, wait < TimeSpan.Zero ? TimeSpan.Zero : wait);
                    }
                }
            }

            // Run outside the gate. An item's fault is reported and swallowed — a throwing item must never end
            // this thread (a dead installer would stall every later pass, teardown included; #619 F2's posture).
            try { item.Work(); }
            catch (Exception e) { _onFault?.Invoke(e); }
            finally { item.Done?.TrySetResult(); }
        }
    }
}
