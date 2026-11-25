using System.Buffers.Binary;
using IdNet.Core.Crypto;

namespace IdNet.Core.Protocol;

/// <summary>Binary framing of a TCP data-link (plan tcp-data-transport). The link opens with one sealed
/// <see cref="DataLinkHello"/> / <see cref="DataLinkAccepted"/> exchange (<see cref="SealOpening"/>); after it both
/// directions are a stream of <c>[len : u16 big-endian][datagram : len bytes]</c>, where <c>datagram</c> is
/// <c>[nonce 12][AEAD(seq ‖ padLen ‖ Wire envelope ‖ pad 0..32)]</c> under the session's link-c2s / link-s2c key (plan
/// per-client-keys) — the same <see cref="SessionCipher"/> format as UDP, with its own keys. Written on the raw stream —
/// datagrams are already sealed, so no extra crypto layer. A length of 0 or above <see cref="MaxDatagram"/> is a
/// protocol error: the link must be closed. Callers keep a single writer per direction.</summary>
public static class DataLinkFraming
{
    /// <summary>Largest datagram one frame can carry — the u16 length field's cap. Real frames are far smaller
    /// (≤ ~1600 B: a TUN MTU-sized packet plus the session envelope's AEAD + padding overhead).</summary>
    public const int MaxDatagram = ushort.MaxValue;

    /// <summary>Size of the length prefix.</summary>
    public const int HeaderSize = 2;

    /// <summary>Largest body of an opening frame (<see cref="ReadOpeningAsync"/>): a sealed hello or accept is a few hundred
    /// bytes, so anything bigger is not one.</summary>
    public const int MaxOpening = 4096;

    /// <summary>One opening frame of a data-link (plan per-client-keys): <c>[4-byte BE len][nonce 12][AEAD_link(seq ‖ padLen ‖
    /// message JSON ‖ pad)]</c>, sealed with the session's link cipher of the sending side — the client's
    /// <see cref="DataLinkHello"/> under link-c2s, the server's <see cref="DataLinkAccepted"/> under link-s2c. It takes the
    /// next sequence number of that cipher, so the datagrams that follow continue its sequence and a replayed hello fails
    /// the receiver's replay window.</summary>
    public static byte[] SealOpening(SessionCipher tx, ControlMessage msg)
    {
        var box = tx.Seal(ControlFraming.Serialize(msg));
        var frame = new byte[4 + box.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, box.Length);
        box.CopyTo(frame.AsSpan(4));
        return frame;
    }

    /// <summary>Opens the body of an opening frame (without its 4-byte length) under <paramref name="rx"/>; null when it is
    /// longer than <see cref="MaxOpening"/> (checked before any decrypt, so the replay window stays untouched), the key does
    /// not open it, the replay window rejects it, or it is not a known control message.</summary>
    public static ControlMessage? OpenOpening(SessionCipher rx, ReadOnlySpan<byte> body) =>
        body.Length <= MaxOpening && rx.TryOpen(body, out var json) ? ControlFraming.Deserialize(json) : null;

    /// <summary>Reads one opening frame's body; null on EOF or a length outside 1..<see cref="MaxOpening"/> (checked before
    /// the body is read).</summary>
    public static async Task<byte[]?> ReadOpeningAsync(Stream s, CancellationToken ct)
    {
        var header = new byte[4];
        if (await ReadFull(s, header, ct).ConfigureAwait(false) < header.Length)
        {
            return null;
        }

        var len = BinaryPrimitives.ReadInt32BigEndian(header);
        if (len is <= 0 or > MaxOpening)
        {
            return null;
        }

        var body = new byte[len];
        return await ReadFull(s, body, ct).ConfigureAwait(false) < len ? null : body;
    }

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
