using System.Text;
using System.Security.Cryptography;

namespace IdNet.Core.Crypto;

/// <summary>ChaCha20-Poly1305 envelope that hides idnet traffic from Deep Packet Inspection when stealth mode is on.
/// Every message carries a fresh random 96-bit nonce and random padding, so there are no constant magic bytes to match
/// and packet sizes stop correlating with protocol events (register / ping / data). The key is derived from the mesh PSK —
/// both sides hold it before any connection exists, so no handshake or negotiation signature is needed.</summary>
public sealed class StealthBox : IDisposable
{
    private const int NonceLen = 12; // ChaCha20-Poly1305 standard nonce size

    /// <summary>Derive a purpose-separated key from the PSK (domain separation per plane and direction).</summary>
    public static byte[] DeriveKey(byte[] psk, string label) => SHA256.HashData(Encoding.UTF8.GetBytes(label).Concat(psk).ToArray());

    private readonly ChaCha20Poly1305 _cipher; // key lives for the process lifetime alongside the PSK itself
    private readonly object _gate = new(); // one EVP context: Encrypt/Decrypt must not run concurrently —
                                           // .NET's OpenSSL-backed ChaCha20Poly1305 is not thread-safe, and racing
                                           // two ops on it corrupts the cipher state (observed: SIGSEGV in EVP_EncryptUpdate
                                           // once the UDP send path and the receive loop shared this box under load)

    public StealthBox(byte[] key32) => _cipher = new ChaCha20Poly1305(key32);

    /// <summary>Seal payload as [nonce][ciphertext||tag] with up to maxPad bytes of random filler (defeats size analysis).
    /// Same ct-then-tag convention as Crypto.Seal in this project.</summary>
    public byte[] Seal(ReadOnlySpan<byte> plain, int maxPad = 0)
    {
        int padLen = maxPad > 0 ? Random.Shared.Next(maxPad + 1) : 0;
        var pt = new byte[1 + plain.Length + padLen]; // [padLen][payload][random] — receiver strips both ends
        pt[0] = (byte)padLen;
        plain.CopyTo(pt.AsSpan(1));
        RandomNumberGenerator.Fill(pt.AsSpan(1 + plain.Length));

        var nonce = new byte[NonceLen];
        RandomNumberGenerator.Fill(nonce);
        var ct = new byte[pt.Length];
        var tag = new byte[16];
        var noAd = Array.Empty<byte>();
        lock (_gate)
        {
            _cipher.Encrypt(nonce, pt, ct, tag, noAd); // matches Crypto.Seal's overload: (nonce, plaintext, ciphertext, tag, associatedData)
        }

        var box = new byte[NonceLen + ct.Length + 16];
        nonce.CopyTo(box, 0);
        ct.CopyTo(box.AsSpan(NonceLen));
        tag.CopyTo(box.AsSpan(NonceLen + ct.Length)); // TryOpen splits on it
        return box;
    }

    /// <summary>Open [nonce][ciphertext||tag]; false on any tampering/format error — callers treat that as "not our traffic".</summary>
    public bool TryOpen(ReadOnlySpan<byte> packet, out byte[] payload)
    {
        payload = [];
        if (packet.Length < NonceLen + 17)
        {
            return false; // nonce + at least [padLen][tag]
        }

        try
        {
            int ctLen = packet.Length - NonceLen - 16;
            var pt = new byte[ctLen];
            var noAd = Array.Empty<byte>();
            lock (_gate)
            {
                _cipher.Decrypt(packet[..NonceLen].ToArray(), packet.Slice(NonceLen, ctLen).ToArray(), packet[^16..].ToArray(), pt, noAd); // (nonce, ciphertext, tag, plaintext, associatedData) — same as Crypto.Open
            }

            int padLen = pt[0];
            if (pt.Length < 1 + padLen)
            {
                return false; // truncated — not our box
            }

            payload = pt[1..^padLen];
            return true;
        }
        catch (CryptographicException) { return false; } // tag mismatch: foreign or corrupted packet
    }

    public void Dispose() => _cipher.Dispose();
}
