using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace IdNet.Core.Logging;

/// <summary>Asynchronous daily-rotated file sink shared by client and server: callers hand entries to <see cref="Enqueue"/>, which
/// never blocks — a bounded channel (capacity 8192, newest-entry-dropped when full) absorbs bursts while one background task appends
/// `<dir>/<prefix>-YYYYMMDD.log` files named by UTC date. The writer rotates on day rollover and prunes files older than seven days at
/// startup and after each rotation; every line is flushed as it is written (correctness over throughput). Files open with FileShare.Read
/// so the query reader can tail them while they are still being appended. IO failure never escapes <see cref="Enqueue"/>: a broken write
/// degrades to dropping entries, which keep counting toward <see cref="TotalDroppedLines"/>, and one `[warn] log writer: dropped N line(s)…`
/// marker is emitted into the file each time the queue drains. Dispose flushes-and-stops (drains what was accepted first).</summary>
public sealed class FileLogSink : IDisposable
{
    public const int DefaultCapacity = 8192;

    /// <summary>Day files older than this many whole days are deleted at startup and after each rotation.</summary>
    internal const int RetentionDays = 7;

    private static readonly UTF8Encoding NoBomUtf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _directory;
    private readonly string _prefix;
    private readonly Func<DateTime> _clockUtc; // UTC clock seam — tests fake the date to drive rotation/pruning.
    private readonly Channel<LogEntry> _channel;
    private readonly object _writerLock = new();

    /// <summary>The loop task owns writes while it runs; Dispose may close what is left after its wait times out.</summary>
    private StreamWriter? _writer;

    private DateTime _writerDayUtc; // UTC date of the file behind _writer (undefined when _writer is null).
    private Task? _loopTask;
    private int _started;           // Interlocked guard so Start() runs at most once.
    private long _totalDropped;     // cumulative, never reset — what callers observe via TotalDroppedLines.
    private long _pendingDrops;     // drops not yet announced by a drain marker (drained on the loop thread).

    public FileLogSink(string directory, string prefix) : this(directory, prefix, null, DefaultCapacity) => Start();

    /// <summary>Test seam: fake UTC clock and channel capacity. Does NOT start the writer — production goes through the public
    /// constructor (which starts immediately); tests call <see cref="Start"/> when they are ready to consume.</summary>
    internal FileLogSink(string directory, string prefix, Func<DateTime>? clockUtc = null, int capacity = DefaultCapacity)
    {
        _directory = Path.GetFullPath(directory ?? throw new ArgumentNullException(nameof(directory)));
        _prefix = prefix;
        _clockUtc = clockUtc ?? (() => DateTime.UtcNow);

        var options = new BoundedChannelOptions(Math.Max(1, capacity))
        {
            // The waiting write path is never taken: Enqueue uses TryWrite, which fails fast when full (the newest entry is then the one
            // lost — DropNewest semantics) and lets us count drops exactly. Callers therefore can never block on a saturated queue.
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        };

        _channel = Channel.CreateBounded<LogEntry>(options);
    }

    /// <summary>Entries dropped so far (channel full or IO failure), cumulative for the sink's lifetime.</summary>
    public long TotalDroppedLines => Interlocked.Read(ref _totalDropped);

    /// <summary>Starts the background writer task. Idempotent; called by the production constructor, deferred only via the test seam.</summary>
    internal void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return; // already started — a second call must not spawn a competing writer.
        }

        Volatile.Write(ref _loopTask, Task.Run(RunAsync));
    }

    /// <summary>Appends one entry to the queue and returns without waiting: when the channel is full this (newest) entry is discarded
    /// and counted; once the queue drains a warn marker announces how many were lost. Never throws for IO reasons — disk state only
    /// affects what the background writer does with the entry.</summary>
    public void Enqueue(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (!_channel.Writer.TryWrite(entry))
        {
            RecordDrop(); // full (newest discarded by policy) or completed after Dispose: either way this line will never reach disk.
        }
    }

    /// <summary>Deletes `<prefix>-YYYYMMDD.log` files whose date is older than the retention window relative to today's UTC clock.
    /// Runs at startup and after each rotation; failures are swallowed — pruning must never take down logging.</summary>
    public void PruneExpiredFiles()
    {
        try
        {
            var cutoff = _clockUtc().Date.AddDays(-RetentionDays); // files strictly older than this date go.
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
            // Missing/unreadable directory or a locked file: nothing safe to do here beyond trying again next rotation.
        }
    }

    /// <summary>Flushes everything accepted so far, stops the writer and closes the log file. Entries still queued are written first;
    /// later Enqueue calls become counted drops instead of throwing.</summary>
    public void Dispose()
    {
        _channel.Writer.TryComplete(); // no new entries — pending ones still drain before the loop exits.

        var loop = Volatile.Read(ref _loopTask);
        if (loop is not null)
        {
            try
            {
                loop.Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // The writer task swallows its own faults; a timeout here just means we close the file below.
            }
        }

        CloseWriterQuietly();
    }

    private async Task RunAsync()
    {
        try
        {
            PruneExpiredFiles(); // startup prune (before any entry lands).

            while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var entry))
                {
                    if (!TryAppend(entry))
                    {
                        RecordDrop(); // persistent IO failure degrades to dropping writes, still counted.
                    }
                }

                EmitDropMarkerIfPending(); // queue drained — announce anything lost since the last marker.
            }

            EmitDropMarkerIfPending(); // completed and fully drained: report drops that arrived during shutdown too.
        }
        catch (Exception)
        {
            // The writer task must never fault into an unobserved exception; Enqueue-side accounting already counted what failed here.
        }
        finally
        {
            CloseWriterQuietly();
        }
    }

    /// <summary>Appends one entry, rotating the day file when its UTC date changes. A failed write closes the writer (the next entry
    /// retries opening it — e.g. after permissions or disk space return) and returns false; counting is left to the caller so a failed
    /// drop-marker can be re-armed instead of counted as an extra lost line.</summary>
    private bool TryAppend(LogEntry entry)
    {
        try
        {
            var day = entry.TimestampUtc.Date; // LogEntry guarantees Kind=Utc, so this is the UTC calendar date.
            lock (_writerLock)
            {
                if (_writer is null || day != _writerDayUtc)
                {
                    RotateTo(day);
                }

                _writer!.WriteLine(entry.Render()); // AutoFlush: every line hits disk immediately.
            }

            return true;
        }
        catch (Exception)
        {
            CloseWriterQuietly(); // persistent IO failure degrades to dropping writes — never escapes into the loop, let alone Enqueue.
            return false;
        }
    }

    /// <summary>Loop-thread: opens the day file for `dayUtc`, closing any previous one and pruning old files when rotating.</summary>
    private void RotateTo(DateTime dayUtc)
    {
        var hadWriter = _writer is not null;
        CloseWriterQuietly(); // close before opening a new day so FileShare.Read readers see the finished file.

        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, FileNameFor(dayUtc));
        _writer = new StreamWriter(
            new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read),
            NoBomUtf8)
        {
            AutoFlush = true, // correctness over throughput: no line may sit in a buffer during an incident.
        };

        _writerDayUtc = dayUtc;

        if (hadWriter)
        {
            PruneExpiredFiles(); // after each rotation — old days expire even on long-running processes that never restart.
        }
    }

    /// <summary>Loop-thread, called whenever the queue has just drained: writes one warn marker announcing everything dropped since the
    /// last drain. If even the marker cannot be written its count is re-armed for the next drain (not counted as a new drop).</summary>
    private void EmitDropMarkerIfPending()
    {
        var dropped = Interlocked.Exchange(ref _pendingDrops, 0);
        if (dropped == 0)
        {
            return;
        }

        if (!TryAppend(new LogEntry(_clockUtc(), LogLevel.Warn, $"log writer: dropped {dropped} line(s)…")))
        {
            Interlocked.Add(ref _pendingDrops, dropped);
        }
    }

    private void RecordDrop()
    {
        Interlocked.Increment(ref _totalDropped);
        Interlocked.Increment(ref _pendingDrops);
    }

    private string FileNameFor(DateTime dayUtc) => $"{_prefix}-{dayUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log";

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

    private void CloseWriterQuietly()
    {
        lock (_writerLock)
        {
            if (_writer is null)
            {
                return; // already closed (loop's finally vs Dispose).
            }

            var writer = _writer;
            _writer = null;
            try
            {
                writer.Dispose(); // flushes any buffered remainder and closes the file handle.
            }
            catch (Exception)
            {
                // A failing close must not escape Dispose either — data loss is already counted where it happened.
            }
        }
    }
}
