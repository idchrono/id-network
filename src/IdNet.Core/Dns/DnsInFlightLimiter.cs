namespace IdNet.Core.Dns;

/// <summary>Bounded concurrency for DNS query handling, shared by <see cref="DnsServer"/> and
/// <see cref="TunDnsResponder"/> (plan exit-node-domain-rules; spec #321 item 8): a resolver must NOT serialize every
/// query behind one slow forward — with a 5 s upstream timeout, serial handling starves even instant zone answers —
/// yet must not start one task and one upstream request per packet either, or a random-subdomain storm from a local
/// app turns into an unbounded fan-out. <see cref="DefaultMax"/> in-flight handlers is plenty for any real DNS rate;
/// beyond it a query is dropped (and counted), never queued — DNS clients retry.</summary>
internal sealed class DnsInFlightLimiter
{
    /// <summary>The in-flight bound both resolvers use.</summary>
    public const int DefaultMax = 32;

    private readonly SemaphoreSlim _slots;
    private long _dropped;

    public DnsInFlightLimiter(int max = DefaultMax) => _slots = new SemaphoreSlim(max, max);

    /// <summary>Queries refused because every slot was taken.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Runs <paramref name="handler"/> off the caller's thread when a slot is free and returns true; at the
    /// bound it returns false and counts the drop. The slot is released when the handler finishes, faulted or not —
    /// a fault is reported to <paramref name="onFault"/> (best effort) instead of escaping into an unobserved task.</summary>
    public bool TryRun(Func<Task> handler, Action<Exception>? onFault = null)
    {
        if (!_slots.Wait(0))
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }

        _ = Task.Run(async () =>
        {
            try { await handler().ConfigureAwait(false); }
            catch (Exception e)
            {
                try { onFault?.Invoke(e); }
                catch { /* a fault report must never leak the slot */ }
            }
            finally { _slots.Release(); }
        });
        return true;
    }
}
