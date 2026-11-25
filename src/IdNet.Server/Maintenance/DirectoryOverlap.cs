namespace IdNet.Server.Maintenance;

/// <summary>The directory rules of spec #315 between the server's three dirs: the backup dir may not be the data dir or
/// one of its parents (every archive would be empty — the walk skips the backup dir) and may not overlap the downloads
/// dir (archives — a full credential dump — would sit under the public route, or the release artifacts would be
/// archived); the downloads dir may not overlap the data dir (artifacts archived into every backup, or data under the
/// public route). A backup dir INSIDE the data dir stays allowed (the default <c>&lt;data&gt;/backups</c>). Paths are
/// compared as full paths with a trailing separator — <c>OrdinalIgnoreCase</c> on Windows, <c>Ordinal</c> elsewhere;
/// symlinks are not resolved.</summary>
internal static class DirectoryOverlap
{
    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>True when <paramref name="a"/> is <paramref name="b"/> or one of its parents.</summary>
    public static bool IsSameOrAncestor(string a, string b) => Normalize(b).StartsWith(Normalize(a), Comparison);

    /// <summary>True when either dir is the other or contains it.</summary>
    public static bool Overlaps(string a, string b) => IsSameOrAncestor(a, b) || IsSameOrAncestor(b, a);

    /// <summary>Why <paramref name="backupDir"/> cannot be the backup dir, or null when it may (the PATCH 400 / create 409 text).</summary>
    public static string? CheckBackupDir(string dataDir, string backupDir, string? downloadsDir) =>
        BackupCoversData(dataDir, backupDir) ?? (downloadsDir is null ? null : BackupVsDownloads(backupDir, downloadsDir));

    /// <summary>Why <paramref name="downloadsDir"/> cannot be the downloads dir, or null when it may (the PUT 400 text).</summary>
    public static string? CheckDownloadsDir(string dataDir, string downloadsDir, string? backupDir) =>
        DownloadsVsData(dataDir, downloadsDir) ?? (backupDir is null ? null : BackupVsDownloads(backupDir, downloadsDir));

    /// <summary>The boot check: one message per forbidden overlap among the three dirs, joined with "; ", or null when
    /// they are disjoint. A null dir (downloads not served, backups not wired) takes part in no rule.</summary>
    public static string? Describe(string dataDir, string? downloadsDir, string? backupDir)
    {
        var problems = new List<string>();
        if (backupDir is not null && BackupCoversData(dataDir, backupDir) is { } covers)
        {
            problems.Add(covers);
        }

        if (backupDir is not null && downloadsDir is not null && BackupVsDownloads(backupDir, downloadsDir) is { } shared)
        {
            problems.Add(shared);
        }

        if (downloadsDir is not null && DownloadsVsData(dataDir, downloadsDir) is { } data)
        {
            problems.Add(data);
        }

        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    private static string? BackupCoversData(string dataDir, string backupDir) => IsSameOrAncestor(backupDir, dataDir)
        ? $"the backup dir '{Path.GetFullPath(backupDir)}' is the data dir or one of its parents — every archive would be empty"
        : null;

    private static string? BackupVsDownloads(string backupDir, string downloadsDir) => Overlaps(backupDir, downloadsDir)
        ? $"the backup dir '{Path.GetFullPath(backupDir)}' overlaps the downloads dir '{Path.GetFullPath(downloadsDir)}' — archives would sit under the public /downloads route, or the release artifacts would be archived"
        : null;

    private static string? DownloadsVsData(string dataDir, string downloadsDir) => Overlaps(downloadsDir, dataDir)
        ? $"the downloads dir '{Path.GetFullPath(downloadsDir)}' overlaps the data dir '{Path.GetFullPath(dataDir)}' — artifacts would be archived into every backup, or data would sit under the public /downloads route"
        : null;

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        return Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
    }
}
