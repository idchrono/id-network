using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using IdNet.Server.Backup;
using Xunit;

namespace IdNet.Tests;

/// <summary>TarGz (plan container-deploy, backups): the minimal ustar writer — header layout, checksum,
/// octal fields, padding, directory entries, the gzip round-trip, and extraction by the system `tar`
/// when one is present (skipped otherwise — the archive must be plain POSIX ustar either way).</summary>
public class TarGzTests
{
    private sealed record RawEntry(string Name, byte Type, string Mode, string SizeField, string ChksumField, string Magic, string Prefix);

    /// <summary>Parses the raw ustar headers (no decompression) — the tests check the wire layout, not our own reader.
    /// Name is re-joined per ustar: prefix + "/" + name (the prefix is empty for short names).</summary>
    private static List<RawEntry> ParseHeaders(byte[] tar)
    {
        var list = new List<RawEntry>();
        for (int off = 0; off + 512 <= tar.Length; off += 512)
        {
            if (tar[off] == 0)
            {
                break; // end block
            }

            string Field(int o, int n) => Encoding.ASCII.GetString(tar, off + o, n).TrimEnd('\0', ' ');
            var size = Convert.ToInt64(Field(124, 11), 8);
            var namePart = Field(0, 100);
            var prefix = Field(345, 155);
            list.Add(new RawEntry(
                prefix.Length > 0 ? prefix + "/" + namePart : namePart,
                tar[off + 156],
                Field(100, 6), Field(124, 11), Field(148, 6), Field(257, 6),
                prefix));
            off += (int)((size + 511) / 512 * 512); // skip the data to the next 512 boundary
        }
        return list;
    }

    private static long ChecksumOf(byte[] header)
    {
        var h = (byte[])header.Clone();
        for (int i = 148; i < 156; i++)
        {
            h[i] = 0x20;
        }

        long sum = 0;
        foreach (var b in h)
        {
            sum += b;
        }

        return sum;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Header_Layout_Magic_Version_Typeflag_And_Checksum()
    {
        var data = new byte[] { 1, 2, 3, 4, 5 };
        var tar = new MemoryStream();
        TarGz.WriteTar(tar, [TarEntry.File("networks.json", data, new DateTime(2026, 9, 23, 12, 0, 0, DateTimeKind.Utc))]);
        var raw = tar.ToArray();

        Assert.Equal(512 + 512 + 1024, raw.Length); // header + one data block (padded) + two end blocks
        var entries = Assert.Single(ParseHeaders(raw));
        Assert.Equal("networks.json", entries.Name);
        Assert.Equal((byte)'0', entries.Type);
        Assert.Equal("000600", entries.Mode); // #277: an unspecified mode floors a file at 0600 — the old fixed 0644 leaked restored secrets
        Assert.Equal("00000000005", entries.SizeField); // 5 octal, right-justified in 11 digits
        Assert.Equal("ustar", entries.Magic);
        // the stored checksum must equal the header sum with the field treated as spaces
        var header = raw[0..512];
        Assert.Equal(Convert.ToString(ChecksumOf(header), 8).PadLeft(6, '0'), entries.ChksumField);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Size_Is_Octal_And_Padding_Aligns_To_512()
    {
        var size = 3 * 512 + 1; // 1537 = 0o27601: a size with more octal digits than the trivial case
        var data = new byte[size];
        for (int i = 0; i < size; i++)
        {
            data[i] = (byte)(i % 251);
        }

        var tar = new MemoryStream();
        TarGz.WriteTar(tar,
        [
            TarEntry.File("a.bin", data, DateTime.UnixEpoch),
            TarEntry.Dir("updates"),
            TarEntry.File("updates/u-1a2b3c_idnet-desktop", new byte[10], DateTime.UnixEpoch),
        ]);
        var raw = tar.ToArray();
        var entries = ParseHeaders(raw);
        Assert.Equal(3, entries.Count);

        Assert.Equal(1537, Convert.ToInt64(entries[0].SizeField, 8)); // octal 3001, right-justified in 11 digits
        // the second header starts right after the padded first entry: 512 + ceil(1537/512)*512
        Assert.Equal("updates/", entries[1].Name);
        Assert.Equal((byte)'5', entries[1].Type);
        Assert.Equal("000755", entries[1].Mode);
        Assert.Equal(0, Convert.ToInt64(entries[1].SizeField, 8));
        Assert.Equal("updates/u-1a2b3c_idnet-desktop", entries[2].Name);
        Assert.Equal(10, Convert.ToInt64(entries[2].SizeField, 8));
        // padding bytes between the data and the next header are zero
        for (int i = 512 + 1537; i < 512 + 2048; i++)
        {
            Assert.Equal(0, raw[i]);
        }
    }

    // ---- #277: the mode field is the member's real mode, floored at 0600 for files -------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Mode_Field_Carries_The_Real_Mode_Floors_Files_At_0600_And_Drops_High_Bits()
    {
        var data = new byte[] { 1 };
        var tar = new MemoryStream();
        TarGz.WriteTar(tar,
        [
            TarEntry.File("secret", data, DateTime.UnixEpoch, UnixFileMode.UserRead | UnixFileMode.UserWrite),
            TarEntry.File("artifact", data, DateTime.UnixEpoch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead),
            TarEntry.File("smuggled", data, DateTime.UnixEpoch, (UnixFileMode)0x400 | UnixFileMode.UserRead | UnixFileMode.UserWrite), // setuid (04000) — no UnixFileMode enum member above the nine bits
            TarEntry.Dir("secrets", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
            TarEntry.Dir("plain"),
        ]);
        var entries = ParseHeaders(tar.ToArray());

        Assert.Equal("000600", entries[0].Mode); // a 0600 secret stays 0600 — never rewritten to the old fixed 0644
        Assert.Equal("000644", entries[1].Mode); // a real 0644 file keeps its own bits
        Assert.Equal("000600", entries[2].Mode); // setuid never rides an archive (#277)
        Assert.Equal("000700", entries[3].Mode); // directories carry the source mode
        Assert.Equal("000755", entries[4].Mode); // and the historic default when none is given
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Long_Names_Split_Into_Ustar_Prefix()
    {
        var prefix = new string('p', 120);
        var name = prefix + "/" + new string('f', 90); // 211 chars total — over the 100-char name field
        var tar = new MemoryStream();
        TarGz.WriteTar(tar, [TarEntry.File(name, new byte[1], DateTime.UnixEpoch)]);
        var entries = Assert.Single(ParseHeaders(tar.ToArray()));
        Assert.Equal(name, entries.Name); // the parser re-joins prefix + "/" + name
        Assert.Equal(prefix, entries.Prefix);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Duplicate_Entry_Names_Are_Rejected()
    {
        Assert.Throws<ArgumentException>(() =>
            TarGz.WriteTar(new MemoryStream(), [TarEntry.Dir("d"), TarEntry.Dir("d")]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Gzip_Round_Trip_Produces_The_Same_Archive()
    {
        var entries = new[]
        {
            TarEntry.Dir("updates"),
            TarEntry.File("networks.json", Encoding.UTF8.GetBytes("""{"networks":[]}"""), new DateTime(2026, 9, 20, 8, 0, 0, DateTimeKind.Utc)),
            TarEntry.File("updates/u-1a2b3c_apk", new byte[] { 9, 8, 7 }, DateTime.UnixEpoch),
        };
        var plain = new MemoryStream();
        TarGz.WriteTar(plain, entries);
        var gz = new MemoryStream();
        TarGz.WriteGz(gz, entries);

        var decompressed = TarGz.ReadGz(new MemoryStream(gz.ToArray()));
        Assert.Equal(plain.ToArray(), decompressed); // the gzip wrapper must be transparent
        // the magic bytes of a gzip stream, not of a tar
        Assert.Equal((0x1f, 0x8b), (gz.ToArray()[0], gz.ToArray()[1]));
    }

    /// <summary>Extracts a tar (optionally gzipped) with the system `tar` when present — the real proof
    /// that the writer emits standard ustar. null on hosts without the binary (the caller returns early).</summary>
    private static async Task<(string Listing, string ExtractDir)?> ExtractWithSystemTarAsync(byte[] archive, bool gz)
    {
        if (await TarAvailableAsync() is not { } tar)
        {
            return null;
        }

        var dir = Path.Combine(Path.GetTempPath(), $"idnet-tar-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, gz ? "archive.tar.gz" : "archive.tar");
        await File.WriteAllBytesAsync(file, archive);
        var args = gz ? $"-tzf {file}" : $"-tf {file}";
        var listing = await RunAsync(tar, args, dir);
        var extractDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(extractDir);
        await RunAsync(tar, gz ? $"-xzf {file} -C {extractDir}" : $"-xf {file} -C {extractDir}", dir);
        return (listing, extractDir);
    }

    private static async Task<string?> TarAvailableAsync()
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("tar", "--version") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
            if (p is null)
            {
                return null;
            }

            await p.WaitForExitAsync();
            return p.ExitCode == 0 ? "tar" : null;
        }
        catch { return null; }
    }

    private static async Task<string> RunAsync(string file, string args, string workDir)
    {
        var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = workDir })!;
        var stdout = await p.StandardOutput.ReadToEndAsync();
        var stderr = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        Assert.True(p.ExitCode == 0, $"`{file} {args}` exited {p.ExitCode}: {stderr}");
        return stdout;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task System_Tar_Lists_And_Extracts_The_Archive()
    {
        var file1 = Encoding.UTF8.GetBytes("networks here");
        var file2 = new byte[7000]; // crosses several 512 boundaries
        for (int i = 0; i < file2.Length; i++)
        {
            file2[i] = (byte)(i * 7 % 256);
        }

        var gz = new MemoryStream();
        TarGz.WriteGz(gz,
        [
            TarEntry.Dir("updates"),
            TarEntry.File("networks.json", file1, new DateTime(2026, 9, 23, 0, 0, 0, DateTimeKind.Utc)),
            TarEntry.File("updates/big.bin", file2, DateTime.UnixEpoch),
        ]);
        if (await ExtractWithSystemTarAsync(gz.ToArray(), gz: true) is not (var listing, var dir))
        {
            return; // no `tar` binary on this host — the layout is still pinned by the header tests above
        }

        try
        {
            Assert.Contains("networks.json", listing);
            Assert.Contains("updates/", listing);
            Assert.Contains("updates/big.bin", listing);
            Assert.Equal(file1, await File.ReadAllBytesAsync(Path.Combine(dir, "networks.json")));
            Assert.Equal(file2, await File.ReadAllBytesAsync(Path.Combine(dir, "updates", "big.bin")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
