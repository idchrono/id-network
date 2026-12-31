using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace IdNet.Server.Backup;

/// <summary>Spec #638: opt-in passphrase encryption for backup archives — a small header (magic, format
/// version, KDF params) followed by the tar.gz payload sealed in fixed-size ChaCha20-Poly1305 chunks with
/// AAD = chunk index, so truncation or reordering fails authentication. The key is PBKDF2-HMAC-SHA256 (the
/// .NET built-in — no new dependency) over the UTF-8 passphrase and a per-archive 32-byte salt at the
/// configured iteration count (floor <see cref="MinIterations"/>, OWASP 2023); the per-archive 12-byte nonce
/// keeps the chunk nonces unique (the chunk index is XORed into its last 8 bytes). The passphrase rides only
/// the create request or the <c>IDNET_BACKUP_PASSPHRASE</c> env seam — never persisted, never logged, never
/// argv. A sealed archive is named <c>idnet-backup-&lt;stamp&gt;.tar.gz.idnetenc</c>: the extension carries
/// the format, and plaintext archives stay valid as they are.</summary>
public static class EncryptedBackupArchive
{
    /// <summary>The suffix of a sealed archive, appended to the <c>.tar.gz</c> name.</summary>
    public const string FileSuffix = ".idnetenc";

    public const string Magic = "IDNETENC"; // 8 bytes at offset 0
    public const byte FormatVersion = 1;    // one byte at offset 8
    public const int SaltLen = 32;          // random per archive, right after the 4-byte iteration count
    public const int NonceLen = 12;         // random per archive, after the salt
    public const int KeyLen = 32;          // ChaCha20-Poly1305 key
    public const int TagLen = 16;          // AEAD tag appended to every sealed chunk
    public const int HeaderLen = 57; // Magic.Length (8) + version (1) + iterations (4) + SaltLen (32) + NonceLen (12) — written first
    public const int ChunkSize = 64 * 1024; // plaintext bytes per sealed chunk (the last data chunk may be shorter)
    public const int MinIterations = 600_000; // the OWASP 2023 floor for PBKDF2-HMAC-SHA256 — the config refuses less

    /// <summary>Derives the 32-byte key: PBKDF2-HMAC-SHA256 over the UTF-8 passphrase bytes, the archive's
    /// salt and the configured iteration count.</summary>
    public static byte[] DeriveKey(string passphrase, ReadOnlySpan<byte> salt, int iterations)
        => Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, iterations, HashAlgorithmName.SHA256, KeyLen);

    /// <summary>Wraps a stream (the hash tee over the archive's <c>.part</c> file) so everything written to
    /// it is sealed: header first, then fixed-size chunks with AAD = chunk index, then an authenticated
    /// empty end-marker chunk — a stream truncated anywhere fails to read back.</summary>
    public static EncryptedBackupWriter CreateWriter(Stream inner, string passphrase, int iterations)
        => new(inner, passphrase, iterations);

    /// <summary>Unwraps a sealed archive: reads and authenticates the header, then the chunks, handing back
    /// the plaintext tar.gz. A wrong passphrase, a truncation or a reordering throws
    /// <see cref="InvalidDataException"/> with the reason — never partial output. The inner stream is left
    /// open (the caller's <c>using</c> owns it), like the gzip writer's <c>leaveOpen</c> convention.</summary>
    public static EncryptedBackupReader CreateReader(Stream outer, string passphrase)
        => new(outer, passphrase);

    /// <summary>The chunk nonce: the archive's random nonce with the chunk index (little-endian) XORed into
    /// its last 8 bytes — unique per (archive, chunk): the base nonce differs per archive, the index per
    /// chunk within it. Never reuse a nonce under one key: ChaCha20-Poly1305 loses its integrity then.</summary>
    internal static byte[] ChunkNonce(ReadOnlySpan<byte> baseNonce, long index)
    {
        var n = baseNonce.ToArray();
        Span<byte> idx = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(idx, (ulong)index);
        for (int i = 0; i < 8; i++)
        {
            n[NonceLen - 8 + i] ^= idx[i];
        }

        return n;
    }

    /// <summary>The chunk AAD: the chunk index as 8 little-endian bytes — reordering chunks swaps their AADs
    /// with their positions and fails authentication.</summary>
    internal static byte[] ChunkAad(long index)
    {
        var aad = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(aad, (ulong)index);
        return aad;
    }

    /// <summary>Seals one chunk: returns ciphertext||tag (the same shape <c>Crypto.Seal</c> uses, but with
    /// the archive's own nonce and the chunk index as AAD — the Noise counter-nonce wrapper does not fit).</summary>
    internal static byte[] SealChunk(byte[] key, byte[] nonce, byte[] aad, ReadOnlySpan<byte> plaintext)
    {
        var ct = new byte[plaintext.Length];
        var tag = new byte[TagLen];
        using var cipher = new ChaCha20Poly1305(key);
        cipher.Encrypt(nonce, plaintext.ToArray(), ct, tag, aad);
        var output = new byte[ct.Length + TagLen];
        Buffer.BlockCopy(ct, 0, output, 0, ct.Length);
        Buffer.BlockCopy(tag, 0, output, ct.Length, TagLen);
        return output;
    }

    /// <summary>Opens one sealed chunk (ciphertext||tag). Null on an auth failure or tamper — the caller
    /// words it (wrong passphrase / damaged archive), like <c>Crypto.Open</c>.</summary>
    internal static byte[]? OpenChunk(byte[] key, byte[] nonce, byte[] aad, ReadOnlySpan<byte> sealedChunk)
    {
        if (sealedChunk.Length < TagLen)
        {
            return null;
        }

        var ctLen = sealedChunk.Length - TagLen;
        var pt = new byte[ctLen];
        using var cipher = new ChaCha20Poly1305(key);
        try
        {
            cipher.Decrypt(nonce, sealedChunk[..ctLen].ToArray(), sealedChunk[ctLen..].ToArray(), pt, aad);
        }
        catch (CryptographicException)
        {
            return null; // auth failure / tamper
        }

        return pt;
    }
}

/// <summary>The sealing half of <see cref="EncryptedBackupArchive"/>: a write-only stream wrapper around the
/// archive's payload stream. The header (magic, version, iterations, salt, nonce) is written on construction;
/// every <see cref="ChunkSize"/> plaintext bytes are sealed as one chunk (4-byte little-endian length prefix +
/// ciphertext||tag, AAD = chunk index); <see cref="Dispose(bool)"/> seals the final partial chunk and then an
/// empty end-marker chunk, so a stream truncated at ANY point — mid-chunk or exactly at a chunk boundary —
/// fails to read back. The wrapped stream is never disposed here (the caller's <c>using</c> chain owns it,
/// the gzip writer's <c>leaveOpen</c> convention), and a <see cref="Flush"/> never splits a chunk.</summary>
public sealed class EncryptedBackupWriter : Stream
{
    private readonly Stream _inner;
    private readonly byte[] _key;
    private readonly byte[] _nonce;
    private readonly byte[] _buf = new byte[EncryptedBackupArchive.ChunkSize];
    private int _bufLen;
    private long _chunkIndex;
    private bool _sealed; // Dispose ran — the end marker is on the wire, no further writes

    internal EncryptedBackupWriter(Stream inner, string passphrase, int iterations)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        if (iterations < EncryptedBackupArchive.MinIterations)
        {
            throw new ArgumentOutOfRangeException(nameof(iterations), $"iterations must be >= {EncryptedBackupArchive.MinIterations} (the OWASP 2023 PBKDF2-HMAC-SHA256 floor)");
        }

        _inner = inner;
        var salt = new byte[EncryptedBackupArchive.SaltLen];
        RandomNumberGenerator.Fill(salt);
        _nonce = new byte[EncryptedBackupArchive.NonceLen];
        RandomNumberGenerator.Fill(_nonce);
        _key = EncryptedBackupArchive.DeriveKey(passphrase, salt, iterations);
        WriteHeader(salt, iterations); // the header is written first — magic, version, KDF params, salt, nonce
    }

    private void WriteHeader(byte[] salt, int iterations)
    {
        var h = new byte[EncryptedBackupArchive.HeaderLen];
        Encoding.ASCII.GetBytes(EncryptedBackupArchive.Magic, 0, EncryptedBackupArchive.Magic.Length).CopyTo(h, 0);
        h[EncryptedBackupArchive.Magic.Length] = EncryptedBackupArchive.FormatVersion;
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(EncryptedBackupArchive.Magic.Length + 1, 4), (uint)iterations);
        salt.CopyTo(h, EncryptedBackupArchive.Magic.Length + 5);
        _nonce.CopyTo(h, EncryptedBackupArchive.Magic.Length + 5 + EncryptedBackupArchive.SaltLen);
        _inner.Write(h);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>Forwards the flush without sealing: a flush must never split a chunk (the fixed-size chunk
    /// framing is what the reader's AAD/index scheme assumes); the buffered bytes stay whole until Dispose.</summary>
    public override void Flush() => _inner.Flush();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if ((uint)offset > buffer.Length || (uint)count > buffer.Length - (uint)offset)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "the write range is outside the buffer");
        }

        if (_sealed)
        {
            throw new InvalidOperationException("the archive is sealed — its end marker is already on the wire");
        }

        while (count > 0)
        {
            var take = Math.Min(count, EncryptedBackupArchive.ChunkSize - _bufLen);
            Buffer.BlockCopy(buffer, offset, _buf, _bufLen, take);
            _bufLen += take;
            offset += take;
            count -= take;
            if (_bufLen == EncryptedBackupArchive.ChunkSize)
            {
                SealChunk(EncryptedBackupArchive.ChunkSize);
                _bufLen = 0;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_sealed)
        {
            _sealed = true;
            if (_bufLen > 0)
            {
                SealChunk(_bufLen); // the final partial chunk
                _bufLen = 0;
            }

            SealChunk(0); // the authenticated empty end marker — truncation anywhere fails to read
        }

        base.Dispose(disposing); // the inner stream is NOT disposed here — the caller's using chain owns it
    }

    private void SealChunk(int len)
    {
        var sealedChunk = EncryptedBackupArchive.SealChunk(_key, EncryptedBackupArchive.ChunkNonce(_nonce, _chunkIndex), EncryptedBackupArchive.ChunkAad(_chunkIndex), _buf.AsSpan(0, len));
        var prefix = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, (uint)len);
        _inner.Write(prefix);
        _inner.Write(sealedChunk);
        _chunkIndex++;
    }
}

/// <summary>The opening half of <see cref="EncryptedBackupArchive"/>: a read-only stream that authenticates
/// the header (magic, version, the iteration floor) and then every chunk against the passphrase-derived key —
/// the chunk nonce and AAD are rebuilt from the header nonce and the chunk index, so a reordered or swapped
/// chunk fails its tag, and a stream truncated anywhere (mid-chunk, at a chunk boundary without the end
/// marker, or inside the marker itself) throws <see cref="InvalidDataException"/> naming the reason. The
/// wrapped stream is left open on dispose (the caller's <c>using</c> owns it).</summary>
public sealed class EncryptedBackupReader : Stream
{
    private readonly Stream _inner;
    private readonly byte[] _key;
    private readonly byte[] _nonce;
    private readonly byte[] _buf = new byte[EncryptedBackupArchive.ChunkSize];
    private int _bufLen;
    private int _bufPos;
    private long _chunkIndex;
    private bool _eof; // the empty end marker authenticated — the stream ended cleanly here

    internal EncryptedBackupReader(Stream outer, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(outer);
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        _inner = outer;

        var header = ReadExactly(EncryptedBackupArchive.HeaderLen, "the header is incomplete");
        if (!Encoding.ASCII.GetString(header, 0, EncryptedBackupArchive.Magic.Length).Equals(EncryptedBackupArchive.Magic, StringComparison.Ordinal))
        {
            throw new InvalidDataException("not an encrypted backup archive — the IDNETENC magic is missing");
        }

        if (header[EncryptedBackupArchive.Magic.Length] != EncryptedBackupArchive.FormatVersion)
        {
            throw new InvalidDataException($"unsupported backup archive format version {header[EncryptedBackupArchive.Magic.Length]} — this build reads version {EncryptedBackupArchive.FormatVersion}");
        }

        var iterations = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(EncryptedBackupArchive.Magic.Length + 1, 4));
        if (iterations < EncryptedBackupArchive.MinIterations)
        {
            throw new InvalidDataException($"backup archive KDF iterations {iterations} are below the {EncryptedBackupArchive.MinIterations} floor — refusing a weak key derivation");
        }

        var saltOffset = EncryptedBackupArchive.Magic.Length + 5;
        var salt = header.AsSpan(saltOffset, EncryptedBackupArchive.SaltLen).ToArray();
        _nonce = header.AsSpan(saltOffset + EncryptedBackupArchive.SaltLen, EncryptedBackupArchive.NonceLen).ToArray();
        _key = EncryptedBackupArchive.DeriveKey(passphrase, salt, (int)iterations);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if ((uint)offset > buffer.Length || (uint)count > buffer.Length - (uint)offset)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "the read range is outside the buffer");
        }

        if (_bufPos >= _bufLen)
        {
            if (_eof)
            {
                return 0; // the end marker authenticated — a clean end of stream
            }

            FillNextChunk();
            if (_bufLen == 0)
            {
                return 0; // the end marker was this chunk
            }
        }

        var n = Math.Min(count, _bufLen - _bufPos);
        Buffer.BlockCopy(_buf, _bufPos, buffer, offset, n);
        _bufPos += n;
        return n;
    }

    /// <summary>Reads, authenticates and buffers the next chunk. The length prefix ends the stream only at
    /// the authenticated empty end marker — a bare end of stream at any other point is a truncation.</summary>
    private void FillNextChunk()
    {
        var prefix = ReadExactly(4, "the archive ends before a chunk boundary — truncated or missing its end marker");
        var len = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        if (len > EncryptedBackupArchive.ChunkSize)
        {
            throw new InvalidDataException($"backup archive chunk {len} bytes is larger than the {EncryptedBackupArchive.ChunkSize}-byte chunk size — not a valid sealed archive");
        }

        var sealedChunk = ReadExactly((int)len + EncryptedBackupArchive.TagLen, $"chunk {_chunkIndex} is incomplete — truncated");
        var pt = EncryptedBackupArchive.OpenChunk(_key, EncryptedBackupArchive.ChunkNonce(_nonce, _chunkIndex), EncryptedBackupArchive.ChunkAad(_chunkIndex), sealedChunk);
        if (pt is null)
        {
            throw new InvalidDataException($"backup archive failed authentication at chunk {_chunkIndex} — the passphrase is wrong or the archive is damaged");
        }

        _chunkIndex++;
        if (len == 0)
        {
            _eof = true; // the empty end marker authenticated — the stream ended cleanly here
            return;
        }

        Buffer.BlockCopy(pt, 0, _buf, 0, pt.Length);
        _bufLen = pt.Length;
        _bufPos = 0;
    }

    /// <summary>Reads exactly <paramref name="count"/> bytes or throws — a short read or an end of stream is
    /// always a truncation for a sealed archive (the end marker makes even a boundary-exact cut detectable).</summary>
    private byte[] ReadExactly(int count, string truncation)
    {
        var buf = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = _inner.Read(buf, read, count - read);
            if (n <= 0)
            {
                throw new InvalidDataException($"backup archive is truncated — {truncation}");
            }

            read += n;
        }

        return buf;
    }
}
