using System.Globalization;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Sinks.Async;

namespace IdNet.Core.Logging;

/// <summary>The store-backed log writer (plan sqlite-storage-and-server-dashboard task 05): one open
/// writer over an <see cref="ILogStore"/>, built by <see cref="IdNetLogging.CreateStoreLog"/> —
/// a Serilog async buffer (<see cref="IdNetLogging.BufferSize"/>, blockWhenFull:false)
/// whose sink forwards every event into <see cref="ILogStore.Write(LogEntry)"/> on the buffer's single worker thread. It
/// references only Core types plus Serilog — no storage implementation leaks here.<para/>
/// Drop accounting: lines lost to a full buffer or failing writes are counted in
/// <see cref="TotalDroppedLines"/> and announced once per queue drain as a `<warn> log writer: dropped N line(s)…` row written straight
/// into the store (bookkeeping, never itself counted as lost). There is deliberately no daily size cap: retention is the store's own job
/// (7-day prune), not a byte budget per day.</summary>
public sealed class StoreLog : IDisposable
{
    private readonly Logger _logger;
    private readonly StoreLogSink _sink;
    private long _lateDrops;
    private int _disposed;

    internal StoreLog(Logger logger, StoreLogSink sink)
    {
        _logger = logger;
        _sink = sink;
    }

    /// <summary>Lines lost so far (buffer full, failed store writes, writes after Dispose), cumulative.</summary>
    public long TotalDroppedLines => _sink.TotalDroppedLines + Interlocked.Read(ref _lateDrops);

    /// <summary>Queues one entry for persistence; filtered by the level switch, dropped when the async buffer is full. Never blocks.</summary>
    public void Write(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Increment(ref _lateDrops);
            return;
        }

        try
        {
            _logger.Write(CanonicalLogFormatter.ToEvent(entry));
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _lateDrops); // Serilog does not throw from Write; belt and braces for callers on hot paths.
        }
    }

    /// <summary>Flush-and-close: drains the async buffer into the store, emits a final drop marker if needed. Idempotent; the underlying
    /// <see cref="ILogStore"/> stays open for readers (its own lifetime belongs to whoever opened it).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _logger.Dispose();
        }
        catch (Exception)
        {
            // Teardown must never fail over log flushing.
        }
    }
}

/// <summary>The sink behind <see cref="IdNetLogging.CreateStoreLog"/>, run on the async wrapper's single worker thread: converts each
/// event back into its canonical entry (<see cref="CanonicalLogFormatter"/> level mapping + rendered message — events produced by
/// <c>ToEvent</c> carry one literal token, so `{x}` in messages stays `{x}`) and forwards it to the store. As the async wrapper's
/// <see cref="IAsyncLogEventSinkMonitor"/> it sees the buffer's drop count and writes one warn marker row per drain after losses.
/// A failing store write counts as a dropped line and never escapes.</summary>
internal sealed class StoreLogSink : ILogEventSink, IAsyncLogEventSinkMonitor, IDisposable
{
    private readonly ILogStore _store;
    private readonly Func<DateTime> _clockUtc; // UTC clock seam: deterministic drop-marker timestamps in tests.
    private readonly object _sync = new();      // serializes emits with Dispose (the async wrapper stops its worker before disposing sinks).
    private IAsyncLogEventSinkInspector? _inspector;
    private long _bufferDropsSeen; // last DroppedMessagesCount read from the inspector (kept after StopMonitoring).
    private long _failedWrites;    // events the store could not persist.
    private long _announced;       // drops already announced by a marker row.
    private bool _disposed;

    internal StoreLogSink(ILogStore store, Func<DateTime>? clockUtc = null)
    {
        _store = store;
        _clockUtc = clockUtc ?? (() => DateTime.UtcNow);
    }

    /// <summary>Lines lost so far: async-buffer overflow plus failed store writes. Cumulative; drop markers never count themselves.</summary>
    internal long TotalDroppedLines
    {
        get
        {
            var inspector = Volatile.Read(ref _inspector);
            var buffer = inspector?.DroppedMessagesCount ?? Interlocked.Read(ref _bufferDropsSeen);
            return buffer + Interlocked.Read(ref _failedWrites);
        }
    }

    public void Emit(LogEvent logEvent)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                Interlocked.Increment(ref _failedWrites);
                return;
            }

            try
            {
                _store.Write(ToEntry(logEvent));
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _failedWrites); // the next event retries — a transient store failure only costs this line.
            }

            EmitDropMarkerIfDrained();
        }
    }

    public void StartMonitoring(IAsyncLogEventSinkInspector inspector) => Volatile.Write(ref _inspector, inspector);

    public void StopMonitoring(IAsyncLogEventSinkInspector inspector)
    {
        Interlocked.Exchange(ref _bufferDropsSeen, inspector.DroppedMessagesCount);
        Volatile.Write(ref _inspector, null);
    }

    /// <summary>Called by the async wrapper after it drained its queue (before StopMonitoring): last chance for the shutdown marker.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            EmitDropMarkerIfDrained();
            _disposed = true;
        }
    }

    internal static LogEntry ToEntry(LogEvent logEvent) =>
        new(logEvent.Timestamp.UtcDateTime, CanonicalLogFormatter.ToLogLevel(logEvent.Level), logEvent.RenderMessage(CultureInfo.InvariantCulture));

    /// <summary>The one warn row per drain announcing everything lost since the last marker (shared wording with the file sink). A marker
    /// that cannot be written leaves the count armed for the next drain and is never itself counted as a lost line.</summary>
    private void EmitDropMarkerIfDrained()
    {
        var inspector = Volatile.Read(ref _inspector);
        if (inspector is not null && inspector.Count != 0)
        {
            return; // still draining — announce once the queue is empty.
        }

        var pending = TotalDroppedLines - _announced;
        if (pending <= 0)
        {
            return; // nothing lost.
        }

        try
        {
            _store.Write(new LogEntry(_clockUtc(), LogLevel.Warn, $"log writer: dropped {pending} line(s)…"));
            _announced += pending;
        }
        catch (Exception)
        {
            // Bookkeeping only: stay armed, the next emit announces again. Never counts toward failedWrites.
        }
    }
}
