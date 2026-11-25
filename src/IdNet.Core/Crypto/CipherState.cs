using System.Buffers.Binary;

namespace IdNet.Core.Crypto;

/// <summary>One-direction transport cipher: ChaCha20-Poly1305 with an explicit big-endian counter in
/// every frame (bound into the AEAD) plus a sliding-window replay guard. UDP reordering is tolerated
/// up to 63 frames behind the highest accepted counter; duplicates and too-old frames are dropped.</summary>
/// <remarks>Thread-safety (#329): <see cref="Seal"/> may be called concurrently — it reserves its counter
/// atomically — but the replay check-and-mark in <see cref="Open"/> is not atomic: two concurrent calls can
/// both pass <see cref="IsFresh"/> before either <see cref="MarkAccepted"/> lands and admit a replay. One
/// instance carries one peer's receive direction, so callers must serialize access per peer — that is what the
/// <c>lock (peer)</c> around <c>MeshNode.OnData</c> provides; nothing inside this class makes sharing safe.</remarks>
public sealed class CipherState(byte[] key)
{
    private readonly byte[] _key = key;
    private ulong _sendCounter;

    // Replay state: `window` bit i means counter (highest - i) was already accepted.
    private bool _started;
    private ulong _highest;
    private ulong _window;
    private const int WindowBits = 64;

    public byte[] Seal(ReadOnlySpan<byte> plaintext)
    {
        // Seal is called from several send paths at once (TUN data, keepalive probes, queue flush): reserve the
        // counter atomically so two frames can never get the same counter — with a fixed key a repeated
        // ChaCha20-Poly1305 counter is a repeated nonce, which breaks AEAD security for the whole session.
        var counter = unchecked(Interlocked.Increment(ref _sendCounter) - 1);
        var frame = new byte[8 + plaintext.Length + Crypto.TagLen];
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(0, 8), counter);
        // AAD binds the counter so frames cannot be reordered or replayed without breaking the tag.
        var sealed_ = Crypto.Seal(_key, counter, frame.AsSpan(0, 8), plaintext);
        Buffer.BlockCopy(sealed_, 0, frame, 8, sealed_.Length);
        return frame;
    }

    public byte[]? Open(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 8 + Crypto.TagLen)
        {
            return null;
        }

        var counter = BinaryPrimitives.ReadUInt64BigEndian(frame[..8]);

        // Pre-check replay before trusting the AEAD.
        if (_started && !IsFresh(counter))
        {
            return null;
        }

        var pt = Crypto.Open(_key, counter, frame[..8], frame[8..]);
        if (pt is null)
        {
            return null;
        }

        MarkAccepted(counter);
        return pt;
    }

    private bool IsFresh(ulong c)
    {
        if (!_started || c > _highest)
        {
            return true; // new high watermark
        }

        var diff = _highest - c;                    // 0..: at or below the highest seen
        if (diff >= WindowBits)
        {
            return false;       // too old to track -> reject
        }

        return (_window & (1UL << (int)diff)) == 0; // not already accepted
    }

    private void MarkAccepted(ulong c)
    {
        if (!_started)
        {
            _started = true; _highest = c; _window = 1UL; return;
        }
        if (c > _highest)
        {
            var shift = Math.Min(c - _highest, WindowBits);
            _window = shift >= WindowBits ? 0 : _window << (int)shift; // age old bits relative to new highest
            _highest = c;
            _window |= 1UL;                            // mark the newest counter accepted
        }
        else
        {
            var diff = _highest - c;
            if (diff < WindowBits)
            {
                _window |= 1UL << (int)diff;
            }
        }
    }

}
