using System.Globalization;
using IdNet.Core.Coordination;
using IdNet.Storage;

namespace IdNet.Server.Metrics;

/// <summary>Background flush loop persisting the relay traffic ledger into the monthly rollup store
/// (plan sqlite-storage-and-server-dashboard task 07): every tick takes the pending per-node deltas off the
/// <see cref="TrafficLedger"/> and UPSERTs them into <c>traffic_monthly</c>, so per-device bytes survive restarts.
/// Cadence is 60 s — deliberately the same as <c>CoordinationServer.StatsLoopAsync</c>'s heartbeat.<para/>
/// Month bucket: <see cref="DateTime.Now"/> formatted "yyyy-MM" (<b>server LOCAL time</b>) computed ONCE per tick, so
/// a whole tick's deltas land in one calendar month even if midnight crosses mid-loop. Local time is an intentional
/// decision here: the monthly buckets are operator-facing calendar months on the machine hosting the server (what
/// "this month" means when reading the Dashboard), unlike all raw bookkeeping which stays UTC.<para/>
/// Durability posture: each AddDelta autocommits; a failing node write is handed back to the ledger via
/// <see cref="TrafficLedger.Restore"/> and retried on the next tick rather than silently dropped. The loop never
/// dies on errors — metrics plumbing must not take coordination down; failures surface through the warn sink.</summary>
public sealed class TrafficPersister : IDisposable
{
    private static readonly TimeSpan DefaultCadence = TimeSpan.FromSeconds(60); // same cadence as StatsLoopAsync

    private readonly TrafficLedger _ledger;
    private readonly MetricsStore _store;
    private readonly TimeSpan _cadence;
    private readonly Action<string>? _warn;

    /// <param name="ledger">In-RAM byte counters fed by both relay paths.</param>
    /// <param name="store">Monthly rollup store (&lt;data&gt;/idnet.db, own connection instance).</param>
    /// <param name="cadence">Tick interval (null = 60 s). Seam for tests.</param>
    /// <param name="warn">Sink for persist failures (the deltas are restored to the ledger and retried) — null = silent.</param>
    public TrafficPersister(TrafficLedger ledger, MetricsStore store, TimeSpan? cadence = null, Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(store);
        _ledger = ledger;
        _store = store;
        _cadence = cadence ?? DefaultCadence;
        _warn = warn;
    }

    /// <summary>Starts the tick loop on the thread pool, tied to the host lifetime token. Returns the loop task
    /// immediately (awaitable by hosts/tests wanting the final flush to complete); the final flush happens when the
    /// token cancels (and defensively in <see cref="Dispose"/>).</summary>
    public Task Start(CancellationToken ct) => Task.Run(() => RunAsync(ct), CancellationToken.None);

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(_cadence, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            Flush();
        }

        Flush(); // final drain: everything relayed between the last tick and shutdown lands before the process exits
    }

    /// <summary>Take one delta snapshot and persist it under the current local month. Idempotent with respect to an
    /// empty ledger — safe to call from both the loop's exit path and Dispose.</summary>
    public void Flush()
    {
        var deltas = _ledger.TakeDelta();
        if (deltas.Count == 0)
        {
            return; // idle tick: touch no database at all
        }

        var month = DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture); // server LOCAL time, once per tick — see class summary for why this is deliberate
        foreach (var (nodeId, delta) in deltas)
        {
            try
            {
                _store.AddDelta(nodeId, month, delta.Tx, delta.Rx, delta.ExitTx, delta.ExitRx);
            }
            catch (Exception ex)
            {
                _warn?.Invoke($"[traffic] monthly rollup write failed for node {nodeId[..Math.Min(8, nodeId.Length)]}: {ex.Message} — bytes restored, retried next tick");
                _ledger.Restore(nodeId, delta); // never silently lose billed traffic across a transient DB failure
            }
        }
    }

    /// <summary>Final flush seam for hosts that dispose without cancelling the lifetime token first (TakeDelta makes
    /// double-flushing harmless).</summary>
    public void Dispose() => Flush();
}
