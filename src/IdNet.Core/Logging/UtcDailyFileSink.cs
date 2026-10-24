using System.Globalization;
using System.Text;
using Serilog;
using Serilog.Configuration;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Sinks.Async;
using Serilog.Sinks.File;

namespace IdNet.Core.Logging;

/// <summary>The day-rolling file sink behind <see cref="IdNetLogging.CreateDailyFileLog"/>, run on the async wrapper's single worker
/// thread. It picks `<dir>/<prefix>-YYYYMMDD.log` from the EVENT's UTC timestamp (never the host's local clock — stock
/// `rollingInterval: Day` names files by local time) and hands the append to a per-day stock `WriteTo.File` sink built through
/// <see cref="LoggerSinkConfiguration.CreateSink"/> (Serilog's FileSink: FileShare.Read writer, no BOM, flushed per event, never `_NNN`
/// sequence files) — built that way rather than via the obsolete FileSink constructor, and checked: when Sinks.File cannot open the
/// file it silently substitutes a permanently failed sink, which this class detects and retries on the next event instead. Day files older than <see cref="RetentionDays"/>
/// whole UTC days are pruned at startup and after every rotation (stock `retainedFileTimeLimit` is local-clock based and one day
/// short). As the async wrapper's <see cref="IAsyncLogEventSinkMonitor"/> it sees the buffer's drop count and writes one
/// `[warn] log writer: dropped N line(s)…` marker each time the queue has drained after losses (buffer overflow or failed writes).
/// IO failure never escapes: a failed open/write is counted as a dropped line and the next event retries.
/// Volume guard: each day file is capped at <see cref="DailySizeCapBytes"/> by an own byte counter (stock `fileSizeLimitBytes` cannot
/// leave room for a marker). The cap is checked before each append, so the line that crosses it is still written whole; right after it
/// one `[warn] log writer: daily size cap of N reached…` marker goes in and the rest of that UTC day stays out of the file (counted in
/// <see cref="TotalCappedLines"/>, not as drops — the callers' ring/UI/console still have those lines). Never `_NNN` files; a file
/// already at the cap when (re)opened stays capped without a second marker; the next UTC day starts a fresh file.</summary>
internal sealed class UtcDailyFileSink : ILogEventSink, IAsyncLogEventSinkMonitor, ILoggingFailureListener, IDisposable
{
    /// <summary>Day files older than this many whole days are deleted at startup and after each rotation.</summary>
    internal const int RetentionDays = 7;

    /// <summary>Per-day file size cap: a debug storm cannot fill the disk (≈ 1.8 GiB worst case over the retention window).</summary>
    internal const long DailySizeCapBytes = 256L * 1024 * 1024;

    private static readonly UTF8Encoding NoBomUtf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _directory;
    private readonly string _prefix;
    private readonly ITextFormatter _formatter;
    private readonly long _sizeCapBytes;
    private readonly Func<DateTime> _clockUtc; // UTC clock seam: prune cutoff + marker timestamp (the day file follows the event itself).
    private readonly Action? _beforeAppend;    // test seam: lets a test park the worker inside Emit to fill the async buffer deterministically.
    private readonly object _sync = new();

    private FileSink? _current;    // the per-day stock file sink (Infinite interval ⇒ one plain FileSink), null until first write / after failure.
    private DateTime _currentDayUtc;
    private IAsyncLogEventSinkInspector? _inspector;
    private long _bufferDropsSeen; // last DroppedMessagesCount read from the inspector (kept after StopMonitoring).
    private long _failedWrites;    // events the file layer could not persist (open failure or a write reported by the failure listener).
    private long _announced;       // drops already announced by a marker.
    private bool _writingMarker;   // a failed marker is re-armed, not counted as a lost line.
    private long _dayBytes;        // bytes in the current day file: its length at open plus everything formatted into it since.
    private bool _dayCapped;       // the current day file reached the cap: further lines of that day are kept out of it.
    private long _cappedLines;     // lines kept out of a day file by the cap.
    private bool _disposed;

    internal UtcDailyFileSink(string directory, string prefix, Func<DateTime>? clockUtc = null, Action? beforeAppend = null,
        long sizeCapBytes = DailySizeCapBytes)
    {
        _directory = Path.GetFullPath(directory ?? throw new ArgumentNullException(nameof(directory)));
        _prefix = prefix;
        _sizeCapBytes = Math.Max(1, sizeCapBytes);
        _formatter = new CountingFormatter(this);
        _clockUtc = clockUtc ?? (() => DateTime.UtcNow);
        _beforeAppend = beforeAppend;
        PruneExpiredFiles(); // startup prune, before any entry lands.
    }

    /// <summary>Lines lost so far: async-buffer overflow plus failed writes. Cumulative; drop markers never count themselves.</summary>
    internal long TotalDroppedLines
    {
        get
        {
            var inspector = Volatile.Read(ref _inspector);
            var buffer = inspector?.DroppedMessagesCount ?? Interlocked.Read(ref _bufferDropsSeen);
            return buffer + Interlocked.Read(ref _failedWrites);
        }
    }

    /// <summary>Lines kept out of a day file because it had reached <see cref="DailySizeCapBytes"/>. Cumulative.</summary>
    internal long TotalCappedLines => Interlocked.Read(ref _cappedLines);

    public void Emit(LogEvent logEvent)
    {
        _beforeAppend?.Invoke();
        lock (_sync)
        {
            if (_disposed)
            {
                Interlocked.Increment(ref _failedWrites);
                return;
            }

            TryAppend(logEvent);
            EmitDropMarkerIfDrained();
        }
    }

    public void StartMonitoring(IAsyncLogEventSinkInspector inspector) => Volatile.Write(ref _inspector, inspector);

    public void StopMonitoring(IAsyncLogEventSinkInspector inspector)
    {
        Interlocked.Exchange(ref _bufferDropsSeen, inspector.DroppedMessagesCount);
        Volatile.Write(ref _inspector, null);
    }

    /// <summary>Failure listener of the per-day FileSink: an event it reports as not written (e.g. a size cap) is a lost line.</summary>
    public void OnLoggingFailed(object sender, LoggingFailureKind kind, string message, IReadOnlyCollection<LogEvent>? events, Exception? exception)
    {
        if (events is { Count: > 0 })
        {
            Interlocked.Add(ref _failedWrites, events.Count);
        }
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
            CloseCurrent();
        }
    }

    /// <summary>Deletes `<prefix>-YYYYMMDD.log` files older than the retention window relative to today's UTC date. Failures are
    /// swallowed — pruning must never take logging down.</summary>
    internal void PruneExpiredFiles()
    {
        try
        {
            if (!Directory.Exists(_directory))
            {
                return;
            }

            var cutoff = _clockUtc().Date.AddDays(-RetentionDays); // strictly older than this date goes.
            foreach (var path in Directory.GetFiles(_directory, $"{_prefix}-*.log"))
            {
                if (TryParseDayFromFileName(Path.GetFileName(path), _prefix, out var day) && day < cutoff)
                {
                    File.Delete(path);
                }
            }
        }
        catch (Exception)
        {
            // Unreadable directory or a locked file: try again at the next rotation.
        }
    }

    /// <summary>True when `fileName` is exactly `<prefix>-YYYYMMDD.log`; parses the UTC calendar date out of it.</summary>
    internal static bool TryParseDayFromFileName(string fileName, string prefix, out DateTime dayUtc)
    {
        dayUtc = default;
        var marker = $"{prefix}-";

        if (!fileName.StartsWith(marker, StringComparison.Ordinal) || !fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int dateStart = marker.Length;
        if (fileName.Length != dateStart + 8 + ".log".Length) // exactly eight digits between the dash and the extension.
        {
            return false;
        }

        return DateTime.TryParseExact(
            fileName.Substring(dateStart, 8), "yyyyMMdd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out dayUtc);
    }

    /// <summary>Appends one event, rotating when its UTC date changes. Returns false (counted unless it is a marker) on failure.</summary>
    private bool TryAppend(LogEvent logEvent)
    {
        var failedBefore = Interlocked.Read(ref _failedWrites);
        try
        {
            var day = logEvent.Timestamp.UtcDateTime.Date;
            if (_current is null || day != _currentDayUtc)
            {
                RotateTo(day);
            }

            if (_dayCapped && !_writingMarker)
            {
                Interlocked.Increment(ref _cappedLines); // over the cap: the file keeps no more of this day (ring/UI/console still do).
                return true;
            }

            _current!.Emit(logEvent); // a write IOException surfaces here (FileSink does not swallow it).
            if (!_dayCapped && _dayBytes >= _sizeCapBytes)
            {
                _dayCapped = true;
                WriteCapMarker(logEvent.Timestamp.UtcDateTime);
            }
        }
        catch (Exception)
        {
            CloseCurrent(); // the next event retries opening (permissions / disk space may come back).
            Interlocked.Increment(ref _failedWrites);
        }

        var failed = Interlocked.Read(ref _failedWrites) - failedBefore;
        if (failed > 0 && _writingMarker)
        {
            Interlocked.Add(ref _failedWrites, -failed); // the marker is bookkeeping, not a lost line — it is re-armed instead.
        }

        return failed == 0;
    }

    private void RotateTo(DateTime dayUtc)
    {
        var rotating = _current is not null;
        CloseCurrent(); // close the finished day first so its file is complete for readers.

        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, $"{_prefix}-{dayUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");
        var sink = LoggerSinkConfiguration.CreateSink(wt => wt.File(_formatter, path, rollingInterval: RollingInterval.Infinite,
            rollOnFileSizeLimit: false, fileSizeLimitBytes: null, buffered: false, encoding: NoBomUtf8));
        if (sink is not FileSink file)
        {
            (sink as IDisposable)?.Dispose();
            throw new IOException($"cannot open log file {path}"); // Sinks.File's FailedSink stand-in: count this event, retry on the next one.
        }

        _dayBytes = ExistingLength(path); // a restart on the same day continues counting where the file is.
        _dayCapped = _dayBytes >= _sizeCapBytes; // already capped (and marked) by an earlier run: no second marker.
        ((ISetLoggingFailureListener)file).SetFailureListener(this); // per-event write failures it reports (size cap) count as lost lines instead of going to SelfLog.
        _current = file;
        _currentDayUtc = dayUtc;

        if (rotating)
        {
            PruneExpiredFiles(); // long-running processes expire old days without a restart.
        }
    }

    /// <summary>Writes one warn marker for everything lost since the last one — only once the async queue is empty (one marker per
    /// drain, as the previous writer did). A marker that cannot be written leaves the count armed for the next drain.</summary>
    private void EmitDropMarkerIfDrained()
    {
        var inspector = Volatile.Read(ref _inspector);
        if (inspector is not null && inspector.Count != 0)
        {
            return; // still draining — announce once the queue is empty.
        }

        var pending = TotalDroppedLines - _announced;
        if (pending <= 0 || _dayCapped)
        {
            return; // nothing lost — or the day file is full: stay armed, the next day file gets the drop marker.
        }

        _writingMarker = true;
        try
        {
            var marker = new LogEntry(_clockUtc(), LogLevel.Warn, $"log writer: dropped {pending} line(s)…");
            if (TryAppend(CanonicalLogFormatter.ToEvent(marker)))
            {
                _announced += pending;
            }
        }
        finally
        {
            _writingMarker = false;
        }
    }

    /// <summary>The one marker at the cap, written past it on purpose (same UTC day as the line that crossed it). Not counted if lost.</summary>
    private void WriteCapMarker(DateTime dayTimestampUtc)
    {
        var marker = new LogEntry(dayTimestampUtc, LogLevel.Warn,
            $"log writer: daily size cap of {FormatSize(_sizeCapBytes)} reached — further lines today go to the live buffer only");
        var wasWritingMarker = _writingMarker; // a drop marker may be the line that crossed the cap.
        var failedBefore = Interlocked.Read(ref _failedWrites);
        _writingMarker = true;
        try
        {
            _current!.Emit(CanonicalLogFormatter.ToEvent(marker));
        }
        catch (Exception)
        {
            // The marker is bookkeeping: a failed write just leaves the capped file without it.
        }
        finally
        {
            Interlocked.Exchange(ref _failedWrites, failedBefore); // the marker is never a lost line (we hold the lock: nothing else counted meanwhile).
            _writingMarker = wasWritingMarker;
        }
    }

    private static string FormatSize(long bytes) =>
        bytes % (1024 * 1024) == 0 ? $"{bytes / (1024 * 1024)} MiB" : $"{bytes} bytes";

    private static long ExistingLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception)
        {
            return 0; // unreadable metadata: count from zero rather than refuse to log.
        }
    }

    private void CloseCurrent()
    {
        var current = _current;
        _current = null;
        try
        {
            current?.Dispose(); // flushes and closes the day file.
        }
        catch (Exception)
        {
            // A failing close must not escape either.
        }
    }

    /// <summary>The canonical formatter, counting the UTF-8 bytes of every line it hands the day file (the sink's own size counter).</summary>
    private sealed class CountingFormatter(UtcDailyFileSink owner) : ITextFormatter
    {
        private readonly CanonicalLogFormatter _inner = new();

        public void Format(LogEvent logEvent, TextWriter output)
        {
            using var line = new StringWriter(CultureInfo.InvariantCulture);
            _inner.Format(logEvent, line);
            var text = line.ToString();
            output.Write(text);
            owner._dayBytes += NoBomUtf8.GetByteCount(text); // runs on the worker thread under the sink's lock (inside FileSink.Emit).
        }
    }
}
