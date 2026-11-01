using System.Buffers.Binary;
using System.Security.Cryptography;

namespace IdNet.Core.Crypto;

/// <summary>How <see cref="SessionCipher.TryOpen(ReadOnlySpan{byte}, out byte[])"/> polices the sequence number.</summary>
public enum SessionReplayMode
{
    /// <summary>UDP / data-link: 64-entry sliding window — reordering inside the window is accepted, repeats and
    /// anything older than the window are rejected.</summary>
    Window,

    /// <summary>Control TCP (ordered transport): the first frame must carry seq 0 and every next one exactly the
    /// previous + 1; a gap or a repeat fails (the caller then closes the connection).</summary>
    Strict,
}

/// <summary>One direction of a client ↔ server session plane (plan #17): seals and opens
/// <c>[random nonce 12][ChaCha20-Poly1305_k(seq u64 BE ‖ padLen u8 ‖ payload ‖ random pad)]</c>, ciphertext then
/// tag. The random nonce keeps the header free of visible counters; the sequence number travels inside the AEAD.
/// A sender uses one instance with the plane's send key, a receiver another with the matching receive key.
/// Thread-safe: the send sequence is reserved atomically, the single <see cref="ChaCha20Poly1305"/> runs behind a
/// lock (the OpenSSL-backed implementation is not safe for concurrent use: racing two operations on one instance
/// corrupted the cipher state under load — a SIGSEGV in EVP_EncryptUpdate), and the
/// replay check-and-mark is atomic, so the same datagram opened concurrently is accepted at most once.</summary>
public sealed class SessionCipher : IDisposable
{
    public const int NonceLen = Crypto.NonceLen;
    public const int SeqLen = 8;
    public const int HeaderLen = SeqLen + 1; // seq ‖ padLen inside the plaintext

    /// <summary>Bytes added to an unpadded payload: nonce + seq + padLen + tag.</summary>
    public const int Overhead = NonceLen + HeaderLen + Crypto.TagLen;

    /// <summary>Padding ceiling for UDP and data-link datagrams.</summary>
    public const int UdpMaxPad = 32;

    /// <summary>Padding ceiling for control frames.</summary>
    public const int ControlMaxPad = 64;

    private readonly ChaCha20Poly1305 _aead;
    private readonly object _aeadGate = new();
    private readonly object _replayGate = new();
    private readonly ReplayWindow _window = new();
    private readonly SessionReplayMode _mode;
    private readonly int _maxPad;
    private long _sendSeq = -1; // Interlocked.Increment yields 0 for the first frame
    private ulong _nextStrict;

    /// <param name="key">32-byte plane key (one of <see cref="SessionKeys"/>).</param>
    /// <param name="maxPad">Random padding per sealed message is 0..maxPad bytes (0..255).</param>
    /// <param name="mode">Replay policy applied by the opening side.</param>
    public SessionCipher(byte[] key, int maxPad, SessionReplayMode mode)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != Crypto.KeyLen)
        {
            throw new ArgumentException("Session key must be 32 bytes.", nameof(key));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(maxPad);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPad, byte.MaxValue);
        _aead = new ChaCha20Poly1305(key);
        _maxPad = maxPad;
        _mode = mode;
    }

    /// <summary>UDP / data-link direction: padding 0..32, replay window.</summary>
    public static SessionCipher ForDatagrams(byte[] key) => new(key, UdpMaxPad, SessionReplayMode.Window);

    /// <summary>Control TCP direction: padding 0..64, strict sequence.</summary>
    public static SessionCipher ForControl(byte[] key) => new(key, ControlMaxPad, SessionReplayMode.Strict);

    public int MaxPad => _maxPad;

    public SessionReplayMode Mode => _mode;

    /// <summary>Seal <paramref name="payload"/> under the next send sequence number with fresh random padding.</summary>
    public byte[] Seal(ReadOnlySpan<byte> payload)
    {
        // Reserve the sequence number atomically: several send paths may seal at once, and a repeated seq would
        // make the receiver drop a legitimate datagram.
        var seq = unchecked((ulong)Interlocked.Increment(ref _sendSeq));
        var padLen = _maxPad > 0 ? RandomNumberGenerator.GetInt32(_maxPad + 1) : 0;

        var ptLen = HeaderLen + payload.Length + padLen;
        var plain = new byte[ptLen];
        BinaryPrimitives.WriteUInt64BigEndian(plain, seq);
        plain[SeqLen] = (byte)padLen;
        payload.CopyTo(plain.AsSpan(HeaderLen));
        RandomNumberGenerator.Fill(plain.AsSpan(HeaderLen + payload.Length));

        var box = new byte[NonceLen + ptLen + Crypto.TagLen];
        var nonce = box.AsSpan(0, NonceLen);
        RandomNumberGenerator.Fill(nonce);
        lock (_aeadGate)
        {
            _aead.Encrypt(nonce, plain, box.AsSpan(NonceLen, ptLen), box.AsSpan(NonceLen + ptLen, Crypto.TagLen));
        }

        Array.Clear(plain);
        return box;
    }

    /// <summary>Open a sealed message; false on a bad tag, malformed padding or a replay-policy violation.
    /// Callers treat false as "not ours" (UDP: drop silently; control: close the connection).</summary>
    public bool TryOpen(ReadOnlySpan<byte> sealedMessage, out byte[] payload) => TryOpen(sealedMessage, out payload, out _);

    /// <inheritdoc cref="TryOpen(ReadOnlySpan{byte}, out byte[])"/>
    /// <param name="seq">The authenticated sequence number of the accepted message.</param>
    public bool TryOpen(ReadOnlySpan<byte> sealedMessage, out byte[] payload, out ulong seq)
    {
        payload = [];
        seq = 0;
        if (sealedMessage.Length < Overhead)
        {
            return false;
        }

        var ptLen = sealedMessage.Length - NonceLen - Crypto.TagLen;
        var plain = new byte[ptLen];
        try
        {
            lock (_aeadGate)
            {
                _aead.Decrypt(
                    sealedMessage[..NonceLen],
                    sealedMessage.Slice(NonceLen, ptLen),
                    sealedMessage[^Crypto.TagLen..],
                    plain);
            }
        }
        catch (CryptographicException)
        {
            return false; // tag mismatch: foreign, corrupted or wrong-key message
        }

        var padLen = plain[SeqLen];
        if (HeaderLen + padLen > ptLen)
        {
            return false;
        }

        var candidate = BinaryPrimitives.ReadUInt64BigEndian(plain);
        if (!Accept(candidate))
        {
            return false;
        }

        seq = candidate;
        payload = plain.AsSpan(HeaderLen, ptLen - HeaderLen - padLen).ToArray();
        return true;
    }

    // The sequence number is only readable after decryption, so the replay decision happens post-AEAD; doing the
    // check and the mark under one lock keeps concurrent opens of the same message from both being accepted.
    private bool Accept(ulong candidate)
    {
        lock (_replayGate)
        {
            if (_mode == SessionReplayMode.Strict)
            {
                if (candidate != _nextStrict || candidate == ulong.MaxValue)
                {
                    return false;
                }

                _nextStrict = candidate + 1;
                return true;
            }

            if (!_window.IsFresh(candidate))
            {
                return false;
            }

            _window.MarkAccepted(candidate);
            return true;
        }
    }

    public void Dispose() => _aead.Dispose();
}
