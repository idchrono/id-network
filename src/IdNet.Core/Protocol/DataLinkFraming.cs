using System.Buffers.Binary;

namespace IdNet.Core.Protocol;

/// <summary>Binary framing of a TCP data-link (plan tcp-data-transport): after <see cref="DataLinkAccepted"/> both
/// directions are a stream of <c>[len : u16 big-endian][datagram : len bytes]</c>, where <c>datagram</c> is
/// byte-identical to what would go on UDP (plain <see cref="Wire"/> envelope or stealth-sealed box). Written on the
/// raw stream — datagrams are already sealed, so no extra crypto layer. A length of 0 or above
/// <see cref="MaxDatagram"/> is a protocol error: the link must be closed. Callers keep a single writer per direction.</summary>
public static class DataLinkFraming
{
    /// <summary>Largest datagram one frame can carry — the u16 length field's cap. Real frames are far smaller
    /// (≤ ~1600 B: a TUN MTU-sized packet plus envelope/AEAD/stealth overhead).</summary>
    public const int MaxDatagram = ushort.MaxValue;

    /// <summary>Size of the length prefix.</summary>
    public const int HeaderSize = 2;

    public static async Task WriteAsync(Stream s, ReadOnlyMemory<byte> datagram, CancellationToken ct)
    {
        if (datagram.Length is 0 or > MaxDatagram)
        {
            throw new ArgumentOutOfRangeException(nameof(datagram), datagram.Length, $"data-link datagram must be 1..{MaxDatagram} bytes");
        }

        var frame = new byte[HeaderSize + datagram.Length]; // one single write per frame: header + payload never split across calls
        BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)datagram.Length);
        datagram.Span.CopyTo(frame.AsSpan(HeaderSize));
        await s.WriteAsync(frame, ct).ConfigureAwait(false);
    }

    /// <summary>Reads one datagram. Returns null on a clean EOF at a frame boundary; throws
    /// <see cref="InvalidDataException"/> on a zero length or a frame truncated by EOF.</summary>
    public static async Task<byte[]?> ReadAsync(Stream s, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        int got = await ReadFull(s, header, ct).ConfigureAwait(false);
        if (got == 0)
        {
            return null; // clean EOF between frames
        }

        if (got < HeaderSize)
        {
            throw new InvalidDataException("truncated data-link frame header");
        }

        int len = BinaryPrimitives.ReadUInt16BigEndian(header);
        if (len is 0 or > MaxDatagram)
        {
            throw new InvalidDataException($"bad data-link frame length {len}");
        }

        var buf = new byte[len];
        if (await ReadFull(s, buf, ct).ConfigureAwait(false) < len)
        {
            throw new InvalidDataException($"truncated data-link frame (expected {len} bytes)");
        }

        return buf;
    }

    /// <summary>Fills <paramref name="dst"/> unless EOF comes first; returns the number of bytes read.</summary>
    private static async Task<int> ReadFull(Stream s, byte[] dst, CancellationToken ct)
    {
        int off = 0;
        while (off < dst.Length)
        {
            int n = await s.ReadAsync(dst.AsMemory(off), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            off += n;
        }
        return off;
    }
}
