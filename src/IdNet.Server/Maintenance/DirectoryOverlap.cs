namespace IdNet.Server.Maintenance;

/// <summary>The directory rule of spec #315 between the server's data and backup dirs: the backup dir may not be the data
/// dir or one of its parents (every archive would be empty — the walk skips the backup dir). A backup dir INSIDE the data
/// dir stays allowed (the default <c>&lt;data&gt;/backups</c>). Paths are compared as full paths with a trailing
/// separator — <c>OrdinalIgnoreCase</c> on Windows, <c>Ordinal</c> elsewhere; symlinks are not resolved. (Spec #461
/// removed the downloads dir and its rules with the server's release hosting.)</summary>
internal static class DirectoryOverlap
{
    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>True when <paramref name="a"/> is <paramref name="b"/> or one of its parents.</summary>
    public static bool IsSameOrAncestor(string a, string b) => Normalize(b).StartsWith(Normalize(a), Comparison);

    /// <summary>True when either dir is the other or contains it.</summary>
    public static bool Overlaps(string a, string b) => IsSameOrAncestor(a, b) || IsSameOrAncestor(b, a);

    /// <summary>Why <paramref name="backupDir"/> cannot be the backup dir, or null when it may (the PATCH 400 / create 409 text).</summary>
    public static string? CheckBackupDir(string dataDir, string backupDir) => BackupCoversData(dataDir, backupDir);

    /// <summary>The boot check: the message of the forbidden overlap, or null when the dirs are fine. A null backup dir
    /// (backups not wired) takes part in no rule.</summary>
    public static string? Describe(string dataDir, string? backupDir) =>
        backupDir is null ? null : BackupCoversData(dataDir, backupDir);

    private static string? BackupCoversData(string dataDir, string backupDir) => IsSameOrAncestor(backupDir, dataDir)
        ? $"the backup dir '{Path.GetFullPath(backupDir)}' is the data dir or one of its parents — every archive would be empty"
        : null;

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        return Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
    }
}
