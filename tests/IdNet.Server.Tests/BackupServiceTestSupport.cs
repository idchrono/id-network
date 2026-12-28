using System.Text;
using IdNet.Server.Backup;

namespace IdNet.Tests;

/// <summary>Spec #617: the shared harness of the (split) BackupService suite — the temp data dir, the seed, the
/// in-test tar reader and the #412 manifest writers the four BackupService* classes ride. Split out so each
/// scenario class keeps its own xUnit collection and the suite's wall clock is no longer one serial chain.</summary>
internal static class BackupServiceTestSupport
{
    internal sealed class TempDataDir : IDisposable
    {
        public string Path { get; }
        public TempDataDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"idnet-backups-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch { } }
    }

    internal static void SeedDataDir(string dir)
    {
        File.WriteAllText(System.IO.Path.Combine(dir, "networks.json"), """{"networks":[{"id":"default","name":"Default","subnet":"100.64.0.0/16"}]}""");
        File.WriteAllText(System.IO.Path.Combine(dir, "clients.json"), """{"clients":[]}""");
        Directory.CreateDirectory(System.IO.Path.Combine(dir, "updates"));
        File.WriteAllText(System.IO.Path.Combine(dir, "updates", "u-1a2b3c_idnet-desktop"), "artifact-bytes");
    }

    /// <summary>Minimal in-test tar reader (header + data walk) — no system dependency for the unit level;
    /// the system-`tar` interop is covered by TarGzTests.</summary>
    internal static Dictionary<string, byte[]> ExtractTar(byte[] tar)
    {
        var outMap = new Dictionary<string, byte[]>();
        for (int off = 0; off + 512 <= tar.Length;)
        {
            if (tar[off] == 0)
            {
                break; // end block
            }

            string Field(int o, int n) => Encoding.ASCII.GetString(tar, off + o, n).TrimEnd('\0', ' ');
            var size = Convert.ToInt64(Field(124, 11), 8);
            var name = Field(0, 100);
            var prefix = Field(345, 155);
            if (prefix.Length > 0)
            {
                name = prefix + "/" + name;
            }

            if (tar[off + 156] == (byte)'0' && size > 0)
            {
                var data = new byte[size];
                Array.Copy(tar, off + 512, data, 0, (int)size);
                outMap[name] = data;
            }
            off += 512 + (int)((size + 511) / 512 * 512);
        }
        return outMap;
    }

    internal static byte[] ReadArchive(BackupService svc, BackupInfo info)
        => TarGz.ReadGz(File.OpenRead(System.IO.Path.Combine(svc.BackupDirectory, info.FileName)));

    /// <summary>A manifest with the given directory + three indexed rows whose archives are nowhere on disk — the
    /// state a missing/unmounted backup disk leaves behind (#412).</summary>
    internal static void WriteIndexedManifest(string dataDir, string directory, params string[] fileNames)
    {
        var rows = string.Join(",", fileNames.Select((n, i) =>
            $$"""{"fileName":{{System.Text.Json.JsonSerializer.Serialize(n)}},"createdAtUtc":"2026-12-0{{i + 1}}T03:00:00Z","sizeBytes":100,"sha256":"{{new string('a', 64)}}"}"""));
        File.WriteAllText(System.IO.Path.Combine(dataDir, "backups.json"),
            $$"""{"enabled":true,"intervalHours":24,"keep":14,"directory":{{System.Text.Json.JsonSerializer.Serialize(directory)}},"entries":[{{rows}}]}""");
    }

    /// <summary>The mode field of one member from the raw ustar headers (the <see cref="ExtractTar"/> walk, mode instead of data).</summary>
    internal static string? ModeFieldOf(byte[] tar, string name)
    {
        for (int off = 0; off + 512 <= tar.Length;)
        {
            if (tar[off] == 0)
            {
                break;
            }

            string Field(int o, int n) => Encoding.ASCII.GetString(tar, off + o, n).TrimEnd('\0', ' ');
            var size = Convert.ToInt64(Field(124, 11), 8);
            if (Field(0, 100) == name)
            {
                return Field(100, 6);
            }

            off += 512 + (int)((size + 511) / 512 * 512);
        }

        return null;
    }
}
