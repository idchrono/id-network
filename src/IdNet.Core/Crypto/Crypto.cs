using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Parameters;

namespace IdNet.Core.Crypto;

/// <summary>Cryptographic primitives: X25519 DH, ChaCha20-Poly1305 AEAD, HKDF/HMAC/SHA-256.
/// Vetted primitives only — the protocol layer (Noise) lives in Noise.cs.</summary>
public static class Crypto
{
    public const int KeyLen = 32;      // X25519 / ChaChaPoly key
    public const int NonceLen = 12;    // ChaChaPoly nonce
    public const int TagLen = 16;      // AEAD tag

    /// <summary>Generate a fresh random X25519 private scalar (32 bytes).</summary>
    public static byte[] GeneratePrivateKey()
    {
        var seed = new byte[KeyLen];
        RandomNumberGenerator.Fill(seed);
        return seed;
    }

    /// <summary>Derive the 32-byte X25519 public key from a private scalar.</summary>
    public static byte[] PublicKeyFromPrivate(ReadOnlySpan<byte> privateKey)
    {
        var priv = new X25519PrivateKeyParameters(privateKey.ToArray(), 0);
        return priv.GeneratePublicKey().GetEncoded();
    }

    /// <summary>X25519 Diffie-Hellman. Returns the 32-byte shared secret.</summary>
    public static byte[] Dh(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> publicKey)
    {
        var agreement = new X25519Agreement();
        agreement.Init(new X25519PrivateKeyParameters(privateKey.ToArray(), 0));
        var buf = new byte[32];
        agreement.CalculateAgreement(new X25519PublicKeyParameters(publicKey.ToArray(), 0), buf, 0);
        return buf;
    }

    public static byte[] Sha256(ReadOnlySpan<byte> data) => SHA256.HashData(data);

    /// <summary>Full RFC 5869 HKDF-SHA256 (Extract then Expand): HKDF(salt = <paramref name="salt"/>, ikm = <paramref name="ikm"/>,
    /// info = <paramref name="info"/>); an empty salt or info is passed as absent. Mind the positional order — the XK handshake
    /// (<c>Noise.cs</c>) passes its label as the third argument (the salt): k1 with empty info, k2 with the transcript as info.</summary>
    public static byte[] Hkdf(byte[] ikm, int outputLen, ReadOnlySpan<byte> salt = default, ReadOnlySpan<byte> info = default)
        => HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, outputLen, ToNullIfEmpty(salt), ToNullIfEmpty(info));

    private static byte[]? ToNullIfEmpty(ReadOnlySpan<byte> s) => s.IsEmpty ? null : s.ToArray();

    /// <summary>Noise Split: derive two independent 32-byte keys from the chaining key.</summary>
    public static (byte[] k1, byte[] k2) HkdfSplit(byte[] ck)
    {
        var both = HKDF.DeriveKey(HashAlgorithmName.SHA256, ck, 64, null, null);
        return (both[..32], both[32..]);
    }

    public static byte[] HmacSha256(byte[] key, ReadOnlySpan<byte> data) => HMACSHA256.HashData(key, data);

    /// <summary>ChaCha20-Poly1305 seal. Returns ciphertext||tag (len = plaintext + 16).</summary>
    public static byte[] Seal(ReadOnlySpan<byte> key, ulong counter, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> plaintext)
    {
        var nonce = CounterNonce(counter);
        var ptArr = plaintext.ToArray();
        var ct = new byte[ptArr.Length];
        var tag = new byte[TagLen];
        using var cipher = new ChaCha20Poly1305(key.ToArray());
        cipher.Encrypt(nonce, ptArr, ct, tag, aad.ToArray());

        var output = new byte[ct.Length + TagLen];
        Buffer.BlockCopy(ct, 0, output, 0, ct.Length);
        Buffer.BlockCopy(tag, 0, output, ct.Length, TagLen);
        return output;
    }

    /// <summary>ChaCha20-Poly1305 open. Input is ciphertext||tag.</summary>
    public static byte[]? Open(ReadOnlySpan<byte> key, ulong counter, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> sealed_)
    {
        if (sealed_.Length < TagLen)
        {
            return null;
        }

        var nonce = CounterNonce(counter);
        int ctLen = sealed_.Length - TagLen;
        var pt = new byte[ctLen];
        using var cipher = new ChaCha20Poly1305(key.ToArray());
        try
        {
            // Decrypt(byte[] nonce, byte[] ciphertext, byte[] tag, byte[] plaintext, byte[]? associatedData)
            cipher.Decrypt(nonce, sealed_[..ctLen].ToArray(), sealed_[ctLen..].ToArray(), pt, aad.ToArray());
        }
        catch (CryptographicException)
        {
            return null; // auth failure / tamper
        }
        return pt;
    }

    /// <summary>Noise nonce: 4 zero bytes || 8-byte little-endian counter.</summary>
    private static byte[] CounterNonce(ulong counter)
    {
        var n = new byte[NonceLen];
        BinaryPrimitives.WriteUInt64LittleEndian(n.AsSpan(4), counter);
        return n;
    }

    public static string ToHex(this byte[] data) => Convert.ToHexString(data).ToLowerInvariant();
}
