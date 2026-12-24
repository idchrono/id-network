namespace IdNet.Core.Install;

/// <summary>Filesystem primitives shared by the two self-installers (spec #215) — deliberately tiny and free of
/// platform policy: where a file goes and how a service is registered stays in each binary's installer.</summary>
public static class ServiceFiles
{
    private static readonly UnixFileMode Executable0755 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    /// <summary>The one mode a secret file may hold at rest (secrets-at-rest: BORN 0600) — owner read/write.</summary>
    public const UnixFileMode Secret0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Tighten-on-read (#277): a secret file found with any mode beyond 0600 gets chmod'ed back to it —
    /// the self-heal the client's token read has done since #211, now for the server-side secrets a pre-#277 restore
    /// or a hand-copy may have left at 0644. Best effort: never turns a good read into a failure; a no-op on Windows.</summary>
    public static void TightenSecretMode(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~Secret0600) != 0)
            {
                File.SetUnixFileMode(path, Secret0600);
            }
        }
        catch
        {
            // best effort — the read stands regardless
        }
    }

    /// <summary>Creates <paramref name="path"/> when absent and applies <paramref name="mode"/> (no-op on Windows,
    /// where modes do not exist). Ownership is the caller's job — it needs the service account's name.</summary>
    public static void EnsureDirectory(string path, UnixFileMode? mode = null)
    {
        Directory.CreateDirectory(path);
        if (mode is { } m && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, m);
        }
    }

    /// <summary>Writes a secret file atomically at 0600 (the <c>ServerKeyStore</c> pattern, #211/#442): a temp file with
    /// a random per-write suffix, born 0600 inside the same directory, flushed to disk, then renamed over the target —
    /// a crash mid-write can never leave the secret readable by another local user nor publish a torn document, and two
    /// writers of one file can never delete each other's in-flight temp. A foreign <c>*.tmp</c> sibling is never touched:
    /// it belongs to another writer or a crashed one, and the <c>*.tmp</c> reclaimers (#237) sweep it once stale.</summary>
    public static void WriteSecretFile(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // #442: a random per-write suffix — a planted file at the name makes CreateNew fail rather than be reused,
        // and no writer can unlink or adopt another writer's in-flight temp (the fixed `<path>.tmp` could).
        var tmp = $"{path}.{Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant()}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            using (var fs = new FileStream(tmp, options))
            {
                fs.Write(System.Text.Encoding.UTF8.GetBytes(content)); // UTF-8, no BOM — the old StreamWriter's bytes
                fs.Flush(flushToDisk: true); // #442: durable before the rename — a power loss cannot publish unwritten blocks
            }

            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            TryDelete(tmp); // only this write's own temp; a no-op after the successful rename
        }
    }

    /// <summary>Copies the running binary to its install path and makes it executable (0755 on Unix). Copying onto
    /// itself (an <c>install-service</c> run from the installed path) is a no-op rather than an IOException.</summary>
    public static void CopyExecutable(string source, string target)
    {
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (!SamePath(source, target))
        {
            File.Copy(source, target, overwrite: true);
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(target, Executable0755);
        }
    }

    /// <summary>Whether two paths name the same file (full-path, ordinal comparison — case-sensitive on Unix, which is
    /// what the installers compare).</summary>
    public static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.Ordinal);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // best effort — a real problem already surfaced from the write itself
        }
    }
}
