using IdNet.Client.Storage;

namespace IdNet.Client.Tunnel;

/// <summary>Mirrors one session's capture registry to disk (plan exit-node-domain-capture) so a one-shot CLI invocation or an
/// external script can read what the live observe round captured. Subscribes to the map's <see cref="IpDomainMap.Changed"/> and
/// debounces writes to at most one per second — a chatty resolver must not churn the file; explicit flushes (session start,
/// Clear action, teardown) are never debounced. Best effort throughout: persistence is an aid for other processes, never part of the tunnel.</summary>
public sealed class DomainCaptureLog : IDisposable
{
    /// <summary>The minimum spacing between two change-driven writes ("debounced ≤1 write/s").</summary>
    public static readonly TimeSpan MinFlushInterval = TimeSpan.FromSeconds(1);

    private readonly IpDomainMap _map;
    private readonly string _path;
    private readonly object _gate = new();
    private DateTime _lastWriteUtc = DateTime.MinValue; // MinValue: the first change (the session-start clear) writes immediately
    private Timer? _pending;                            // a coalesced write already scheduled — at most one exists
    private bool _disposed;

    /// <param name="map">The owning session's registry — its Changed event drives the debounced writes.</param>
    /// <param name="path">Where to mirror it (the client state directory in production).</param>
    public DomainCaptureLog(IpDomainMap map, string path)
    {
        _map = map;
        _path = path;
        _map.Changed += OnChanged; // fires from the resolver thread and the sweeper — the handler only arms a timer or writes once per second
    }

    /// <summary>Writes the current registry right now, bypassing the debounce (session start clears it to an empty round, the
    /// Clear action empties it mid-session, teardown takes the final snapshot). Safe from any thread.</summary>
    public void FlushNow()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try { _pending?.Dispose(); } catch { /* already fired */ }
            _pending = null;
            WriteLocked();
        }
    }

    /// <summary>Stops mirroring (unsubscribes + drops a pending write). Does NOT flush — the owner takes its final snapshot explicitly.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try { _map.Changed -= OnChanged; } catch { /* never subscribed */ }
            try { _pending?.Dispose(); } catch { /* already fired */ }
            _pending = null;
        }
    }

    private void OnChanged()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var sinceLast = DateTime.UtcNow - _lastWriteUtc;
            if (sinceLast >= MinFlushInterval)
            {
                WriteLocked();          // far enough from the last write — go now…
            }
            else if (_pending is null)                                 // …otherwise coalesce into one scheduled write at the 1 s mark
            {
                _pending = new Timer(_ => PendingFired(), null, MinFlushInterval - sinceLast, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void PendingFired()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try { _pending?.Dispose(); } catch { /* already fired */ }
            _pending = null;
            WriteLocked(); // changes that arrived while the write was pending ride this snapshot — the next change re-arms on its own schedule
        }
    }

    private void WriteLocked()
    {
        try { CapturedDomainsFile.Write(_path, _map.CapturedDomains()); _lastWriteUtc = DateTime.UtcNow; }
        catch (Exception) { /* best effort by contract — the in-memory registry stays authoritative */ }
    }
}
