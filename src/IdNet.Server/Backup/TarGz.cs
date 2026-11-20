using System.IO.Compression;
using System.Text;

namespace IdNet.Server.Backup;

/// <summary>One entry of a ustar archive: a regular file (<see cref="Data"/> set) or a directory
/// (<see cref="Data"/> null, the stored name carries the trailing '/'). Paths are the archive-relative
/// entries, '/'-separated, without a leading '/'. <see cref="Mode"/> is the member's real Unix mode as
/// recorded by the snapshot (#277 — the archive must not silently rewrite 0600 into 0644); null keeps the
/// writer's default (0600 for files, 0755 for directories).</summary>
public sealed record TarEntry(string Name, bool Directory, byte[]? Data, long MtimeUtc)
{
    public UnixFileMode? Mode { get; init; }

    public static TarEntry File(string name, byte[] data, DateTime modifiedUtc)
        => new(name, false, data, new DateTimeOffset(modifiedUtc).ToUnixTimeSeconds());

    public static TarEntry File(string name, byte[] data, DateTime modifiedUtc, UnixFileMode mode)
        => new(name, false, data, new DateTimeOffset(modifiedUtc).ToUnixTimeSeconds()) { Mode = mode };

    public static TarEntry Dir(string name) => new(name.TrimEnd('/') + "/", true, null, 0);

    public static TarEntry Dir(string name, UnixFileMode mode) => new(name.TrimEnd('/') + "/", true, null, 0) { Mode = mode };
}

/// <summary>A minimal ustar+gzip tar writer — no `tar` binary dependency, so the server can snapshot its
/// own data dir in the single-binary and container deploys alike (plan container-deploy, backups).
/// Emits POSIX ustar (512-byte headers, "ustar\0" magic, octal fields, two end blocks) wrapped in
/// GZipStream. Names up to 256 chars (name + ustar prefix split); sizes up to 8 GiB (11 octal digits).</summary>
public static class TarGz
{
    private static readonly byte[] Zeros = new byte[512];

    /// <summary>Writes the entries as a plain (uncompressed) ustar tar to <paramref name="dest"/>
    /// (left open by the caller). Entry order is preserved — directories must be emitted before their files.</summary>
    public static void WriteTar(Stream dest, IEnumerable<TarEntry> entries)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (!seen.Add(e.Name))
            {
                throw new ArgumentException($"duplicate archive entry '{e.Name}'");
            }

            WriteHeader(dest, e);
            if (!e.Directory)
            {
                var data = e.Data!;
                var written = 0;
                while (written < data.Length)
                {
                    var n = Math.Min(512, data.Length - written);
                    dest.Write(data, written, n);
                    written += n;
                }
                var pad = (512 - (data.Length % 512)) % 512; // pad to the 512 boundary; 0 for aligned sizes
                if (pad > 0)
                {
                    dest.Write(Zeros, 0, pad);
                }
            }
        }
        dest.Write(Zeros, 0, 512); // end of archive: two all-zero blocks
        dest.Write(Zeros, 0, 512);
    }

    /// <summary>Writes the entries gzip-compressed to <paramref name="dest"/> (left open by the caller).</summary>
    public static void WriteGz(Stream dest, IEnumerable<TarEntry> entries)
    {
        using var gz = new GZipStream(dest, CompressionLevel.Optimal, leaveOpen: true);
        WriteTar(gz, entries);
    }

    /// <summary>A streaming file entry: header from the known size, then the source copied in 512-byte chunks
    /// (never buffered whole) + padding — for backups of files that can be hundreds of MB (update artifacts).</summary>
    public static void WriteFileEntry(Stream tar, string name, long size, long mtimeUtc, Stream source, UnixFileMode? mode = null)
    {
        WriteHeader(tar, name, directory: false, size, mtimeUtc, mode: mode);
        var buf = new byte[64 * 1024];
        long written = 0;
        int n;
        while (written < size && (n = source.Read(buf, 0, buf.Length)) > 0)
        {
            tar.Write(buf, 0, n);
            written += n;
        }
        if (written != size)
        {
            throw new IOException($"file '{name}' shrank or grew mid-backup (want {size}, got {written})");
        }

        var pad = (512 - (int)(size % 512)) % 512;
        if (pad > 0)
        {
            tar.Write(Zeros, 0, pad);
        }
    }

    /// <summary>Decompresses a gzip stream fully into memory (tests).</summary>
    public static byte[] ReadGz(Stream src)
    {
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    internal static void WriteHeader(Stream dest, TarEntry e)
        => WriteHeader(dest, e.Name, e.Directory, e.Directory ? 0L : e.Data!.Length, e.MtimeUtc, e.Mode);

    internal static void WriteHeader(Stream dest, string name, bool directory, long size, long mtimeUtc, UnixFileMode? mode = null)
    {
        var h = new byte[512];
        var (namePart, prefix) = SplitName(name);
        Put(h, 0, 100, namePart);
        PutOctal(h, 100, 6, ModeBits(directory, mode), [0x00, 0x20]); // #277: the member's real mode — files never below 0600, dirs default 0755
        PutOctal(h, 108, 6, 0, [0x00, 0x20]);                          // uid
        PutOctal(h, 116, 6, 0, [0x00, 0x20]);                          // gid
        PutOctal(h, 124, 11, directory ? 0L : size, [0x00]);           // size: 11 digits + NUL
        PutOctal(h, 136, 11, mtimeUtc, [0x00]);                        // mtime
        h[156] = (byte)(directory ? '5' : '0'); // typeflag: directory / regular file
        Encoding.ASCII.GetBytes("ustar\0", 0, 6).CopyTo(h, 257);       // magic
        h[263] = (byte)'0'; h[264] = (byte)'0';                        // version "00"
        Put(h, 345, 155, prefix);                                      // ustar prefix (long names)
        for (int i = 148; i < 156; i++)
        {
            h[i] = 0x20; // the chksum covers every other byte (field as spaces)
        }

        long sum = 0;
        for (int i = 0; i < 512; i++)
        {
            sum += h[i];
        }

        PutOctal(h, 148, 6, sum, [0x00, 0x20]);
        dest.Write(h, 0, 512);
    }

    /// <summary>The mode field (#277): the member's real permission bits, high bits (setuid/setgid/sticky) dropped —
    /// an archive must never smuggle them. Files are floored at 0600 (a secret stays a secret after a round trip);
    /// an unspecified mode defaults to 0600 for files and 0755 for directories, the historic writer shape except the
    /// old 0644 floor that leaked restored secrets world-readable.</summary>
    private static long ModeBits(bool directory, UnixFileMode? mode)
    {
        const long all = 0b111_111_111; // the nine permission bits
        if (mode is null)
        {
            return directory ? 493 /* 0755 */ : 384 /* 0600 */;
        }

        var bits = (long)mode.Value & all;
        return directory ? bits : bits | 384 /* 0600 floor */;
    }

    /// <summary>Splits a name &gt; 100 chars into (name ≤ 100, prefix ≤ 155) at a '/' boundary, per ustar.</summary>
    internal static (string Name, string Prefix) SplitName(string name)
    {
        if (name.Length <= 100)
        {
            return (name, "");
        }

        for (int i = name.Length - 1; i > 0; i--)
        {
            if (name[i] != '/')
            {
                continue;
            }

            var namePart = name[(i + 1)..];
            var prefix = name[..i];
            if (namePart.Length <= 100 && prefix.Length <= 155)
            {
                return (namePart, prefix);
            }
        }
        throw new ArgumentException($"archive name '{name}' is too long even split (ustar: prefix ≤ 155, name ≤ 100)");
    }

    private static void Put(byte[] h, int offset, int length, string text)
    {
        if (text.Length > length)
        {
            throw new ArgumentException($"field overflow at offset {offset} ({length} bytes)");
        }

        Encoding.ASCII.GetBytes(text, 0, text.Length).CopyTo(h, offset);
    }

    /// <summary>Right-justified octal into <paramref name="digits"/> chars, then the terminator bytes
    /// (NUL+space for the 8-byte fields, NUL for the 12-byte size/mtime fields).</summary>
    private static void PutOctal(byte[] h, int offset, int digits, long value, byte[] terminators)
    {
        if (value < 0)
        {
            throw new ArgumentException("negative value in an octal field");
        }

        var s = Convert.ToString(value, 8);
        if (s.Length > digits)
        {
            throw new ArgumentException($"value {value} needs more than {digits} octal digits");
        }

        if (offset + digits + terminators.Length > 512)
        {
            throw new ArgumentException($"octal field at {offset} overflows the header");
        }

        Encoding.ASCII.GetBytes(s.PadLeft(digits, '0'), 0, digits).CopyTo(h, offset);
        for (int i = 0; i < terminators.Length; i++)
        {
            h[offset + digits + i] = terminators[i];
        }
    }
}
