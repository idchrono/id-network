namespace IdNet.Core.Logging;

/// <summary>Rate limit for repeatable diag lines (failure paths that can fire per packet / per query): each key emits at most one
/// line per <see cref="Window"/>; the lines suppressed in between are counted and reported on the next emitted line of that key as
/// a ` (+N suppressed)` suffix. Keys are one per message KIND (a constant string, never a name or IP), so memory stays bounded.
/// Thread-safe; the UTC clock is injectable for tests. Suppressed lines after the last emission are not reported anywhere.</summary>
internal sealed class DiagThrottle
{
    /// <summary>The default window: one line per key per 30 s.</summary>
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(30);

    private readonly Func<DateTime> _clockUtc;
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public DiagThrottle(TimeSpan? window = null, Func<DateTime>? clockUtc = null)
    {
        Window = window ?? DefaultWindow;
        _clockUtc = clockUtc ?? (() => DateTime.UtcNow);
    }

    /// <summary>Minimum spacing between two emitted lines of the same key.</summary>
    public TimeSpan Window { get; }

    /// <summary>Emits <paramref name="message"/> to <paramref name="sink"/> unless the key already emitted within the window
    /// (then it only counts the suppression). Returns whether the line was emitted. A null sink is a no-op.</summary>
    public bool Log(Action<string>? sink, string key, string message)
    {
        if (sink is null)
        {
            return false;
        }

        long suppressed;
        lock (_gate)
        {
            var now = _clockUtc();
            if (_slots.TryGetValue(key, out var slot) && now - slot.LastEmitUtc < Window)
            {
                slot.Suppressed++;
                return false;
            }

            slot ??= new Slot();
            _slots[key] = slot;
            suppressed = slot.Suppressed;
            slot.Suppressed = 0;
            slot.LastEmitUtc = now;
        }

        sink(suppressed > 0 ? $"{message} (+{suppressed} suppressed)" : message);
        return true;
    }

    private sealed class Slot
    {
        public DateTime LastEmitUtc;
        public long Suppressed;
    }
}
