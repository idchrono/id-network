using System.Text.Json;
using IdNet.Client.Tunnel;
using IdNet.Core.Install;

namespace IdNet.Client.Storage;

/// <summary>The machine-local capture file (plan exit-node-domain-capture): the running instance's session registry,
/// mirrored to disk so one-shot CLI invocations (<c>exit-rules add-from-capture</c>) and external scripts can read what a
/// live observe-only round captured. Machine-local only — never sent anywhere; 0600 + atomic tmp+move like routing.json.
/// Cleared with the registry on every new session start (each connect is a fresh capture round).</summary>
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
            // #211: state dir 0700, file BORN 0600 through the shared secret writer (atomic tmp+move) — the old
            // after-move chmod exposed the published file at umask mode until it ran, and skipped Android.
            ServiceFiles.EnsureDirectory(Path.GetDirectoryName(path)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ServiceFiles.WriteSecretFile(path, JsonSerializer.Serialize(new FileShape([.. domains], DateTime.UtcNow)));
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
}
