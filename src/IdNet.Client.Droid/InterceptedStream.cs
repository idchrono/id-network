// Blocking in-memory pipe exposed as a System.IO.Stream so an intercepted WebResourceResponse can carry a whole
// response body written asynchronously (the ApiResponse.StreamBody path — today the log download). Promoted from the
// task-04 spike's stream adapter; note that Chromium only delivers an intercepted body at close, which is fine for
// downloads but was ruled out for live streaming (see findings §Task 04 — events use EventBridge instead).
using System.Collections.Concurrent;

namespace IdNet.Client.Droid;

/// <summary>One-producer/consumer byte pipe. Frames queue whole; reads drain them sequentially and BLOCK between chunks.
/// <see cref="Complete"/> gives the consumer EOF; consumer-side dispose marks the pipe abandoned so every writer call
/// throws <see cref="IOException"/> — how the pumping task learns the page went away.</summary>
internal sealed class InterceptedStream : Stream
{
    private readonly BlockingCollection<byte[]> _queue = new(new ConcurrentQueue<byte[]>());
    private readonly CancellationTokenSource _cts = new();
    private int _buffered;      // queued-but-unread bytes (also serves Length/position heuristics)
    private byte[]? _current;   // chunk a reader is midway through
    private int _pos;
    private volatile bool _completed;   // producer finished → EOF after drain
    private volatile bool _abandoned;   // consumer disposed → writers fail

    /// <summary>True once the WebView closed its side of the response.</summary>
    public bool Abandoned => _abandoned;

    /// <summary>Appends a chunk, waking a blocked reader. Throws <see cref="IOException"/> once dead.</summary>
    public void Push(byte[] bytes)
    {
        if (_abandoned || _completed)
        {
            throw new IOException("intercepted stream closed");
        }

        try
        {
            _queue.Add(bytes);
            Interlocked.Add(ref _buffered, bytes.Length);
        }
        catch (InvalidOperationException)
        {
            throw new IOException("intercepted stream closed"); // raced with Complete()
        }
    }

    /// <summary>Signals EOF: queued chunks still drain, then reads return 0 forever.</summary>
    public void Complete()
    {
        _completed = true;
        try { _queue.CompleteAdding(); }
        catch (ObjectDisposedException) { /* Close won the race — nothing left to signal. */ }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => !_abandoned && !_completed;

    // Never throw from Length/Position: the java.io.InputStream bridge may probe them for available().
    public override long Length => Math.Max(0, Volatile.Read(ref _buffered));
    public override long Position { get => 0; set { } }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0)
        {
            return 0;
        }

        while (true)
        {
            var cur = _current;
            if (cur != null && _pos < cur.Length)
            {
                var n = Math.Min(count, cur.Length - _pos);
                Buffer.BlockCopy(cur, _pos, buffer, offset, n);
                _pos += n;
                Interlocked.Add(ref _buffered, -n);
                if (_pos >= cur.Length)
                {
                    _current = null;
                    _pos = 0;
                }

                return n;
            }

            _current = null;
            _pos = 0;
            try { _current = _queue.Take(_cts.Token); } // block until the next chunk lands
            catch (InvalidOperationException) { return 0; } // completed and drained → EOF
            catch (OperationCanceledException) { return 0; } // abandoned mid-read
        }
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _abandoned = true; // writers fail from now on — this is the disconnect signal
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        base.Dispose(disposing);
    }
}
