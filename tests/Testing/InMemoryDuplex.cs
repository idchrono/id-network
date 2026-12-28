using System.IO;
using System.IO.Pipelines;

namespace IdNet.Tests;

/// <summary>An in-memory full-duplex byte stream pair (two pipes): what one side writes the other reads; disposing a
/// side ends the other side's reads with EOF.</summary>
internal sealed class InMemoryDuplex : Stream
{
    private readonly Stream _read;
    private readonly Stream _write;
    private readonly PipeWriter _writer;

    private InMemoryDuplex(Pipe readFrom, Pipe writeTo)
    {
        _read = readFrom.Reader.AsStream();
        _writer = writeTo.Writer;
        _write = writeTo.Writer.AsStream();
    }

    public static (InMemoryDuplex A, InMemoryDuplex B) Create()
    {
        var options = new PipeOptions(pauseWriterThreshold: 0); // no back-pressure: tests write several frames before reading
        var aToB = new Pipe(options);
        var bToA = new Pipe(options);
        return (new InMemoryDuplex(bToA, aToB), new InMemoryDuplex(aToB, bToA));
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _read.ReadAsync(buffer, cancellationToken);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _write.WriteAsync(buffer, cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);
    public override void Write(byte[] buffer, int offset, int count) => _write.Write(buffer, offset, count);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _writer.Complete();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Pass-through stream that records every written byte and can corrupt one written byte (by absolute offset).</summary>
internal sealed class TapStream(Stream inner) : Stream
{
    private long _writtenSoFar;

    public MemoryStream Written { get; } = new();

    public long FlipWrittenByteAt { get; init; } = -1;

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var copy = buffer.ToArray();
        if (FlipWrittenByteAt >= _writtenSoFar && FlipWrittenByteAt < _writtenSoFar + copy.Length)
        {
            copy[FlipWrittenByteAt - _writtenSoFar] ^= 0x01;
        }

        _writtenSoFar += copy.Length;
        lock (Written)
        {
            Written.Write(copy);
        }

        return inner.WriteAsync(copy, cancellationToken);
    }

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
