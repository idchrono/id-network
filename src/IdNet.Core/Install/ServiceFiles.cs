namespace IdNet.Core.Install;

/// <summary>Filesystem primitives shared by the two self-installers (spec #215) — deliberately tiny and free of
/// platform policy: where a file goes and how a service is registered stays in each binary's installer.</summary>
public static class ServiceFiles
{
    private static readonly UnixFileMode Executable0755 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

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

    /// <summary>Writes a secret file atomically at 0600 (the <c>ServerKeyStore</c> pattern, #211): a unique-suffixed
    /// temp file born 0600 inside the same directory, then a rename over the target — a crash mid-write can never leave
    /// the secret readable by another local user, and a stale temp can never keep an old mode.</summary>
    public static void WriteSecretFile(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        TryDelete(tmp);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var w = new StreamWriter(tmp, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false), options))
        {
            w.Write(content);
        }

        File.Move(tmp, path, overwrite: true);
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
            // best effort: the CreateNew below surfaces a real permission problem
        }
    }
}
