using System.Text.Json;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Storage;

/// <summary>The machine-local capture file (plan exit-node-domain-capture): the running instance's session registry,
/// mirrored to disk so one-shot CLI invocations (<c>exit-rules add-from-capture</c>) and external scripts can read what a
/// live observe-only round captured. Machine-local only — never sent anywhere; 0600 + atomic tmp+move like routing.json.
/// Cleared with the registry on every new session start (each connect is a fresh capture round) and by the Clear action.</summary>
public static class CapturedDomainsFile
{
    public const string FileName = "captured-domains.json";

    /// <summary>The default location: next to routing.json in the client state directory.</summary>
    public static string DefaultPath => ConfigPaths.File(FileName);

    private sealed record FileShape(List<IpDomainMap.CapturedDomain>? Domains, DateTime WrittenAtUtc);

    /// <summary>Persists a registry snapshot (atomic tmp+move + 0600). Best effort: a disk problem must never take the
    /// session down — memory stays authoritative and the next flush retries.</summary>
    public static void Write(string path, IReadOnlyList<IpDomainMap.CapturedDomain> domains)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new FileShape([.. domains], DateTime.UtcNow)));
            File.Move(tmp, path, overwrite: true); // rename is atomic on POSIX — a reader never sees a half-written file
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                try { System.IO.File.SetUnixFileMode(path, System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite); } catch { /* best effort */ }
            }
        }
        catch (Exception) { /* disk problem — the in-memory registry is authoritative; the next flush retries */ }
    }

    /// <summary>Reads a snapshot: empty when the file is missing, corrupt or unreadable (a stale/partial capture list must
    /// never block an import with garbage).</summary>
    public static List<IpDomainMap.CapturedDomain> Read(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return [];
            }

            var shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path));
            return shape?.Domains is { Count: > 0 } d ? [.. d.Where(x => x is not null)] : [];
        }
        catch (Exception) { return []; } // corrupt/partial/unreadable — treat as an empty round
    }

    /// <summary>Clears the file to an empty round (session start / Clear action). Best effort like <see cref="Write"/>.</summary>
    public static void Clear(string path) => Write(path, []);
}
