using IdNet.Core.Maintenance;
using IdNet.Server.Backup;
using IdNet.Server.Web;

namespace IdNet.Server.Maintenance;

/// <summary>The server's temporary-file inventory (spec #237 S4) — everything the Maintenance card lists and the Clean
/// button reclaims, declared as the debris classes OTHER owners carry: abandoned release uploads (the live publisher's
/// own staging class, registered-live set skipped — a staged retry is never the card's to eat), a crashed backup's
/// <c>.part</c> survivor (the backup service's own directory and suffix), and abandoned atomic-write <c>*.tmp</c>
/// siblings in the data dir and the downloads dir (every store saves via tmp+rename; only a crash leaves one behind).
/// The downloads owner is resolved per pass through the LIVE #236 runtime, so a runtime enable, a disable or a dir
/// switch moves the staging and downloads rows immediately. Junk-only by construction: published version dirs and
/// <c>bundle-extract/</c> match no pattern and are never listed or deleted. Nothing throws at the caller — the S2
/// scanner never fails a card over an unreadable root, and an undeletable entry lands in the clean's failed list.</summary>
public sealed class TempFilesService(string dataDir, DownloadsRuntime? downloads, BackupService? backups)
{
    /// <summary>The abandoned-<c>.tmp</c> window (spec #237 S4): an atomic save writes its sibling and renames within
    /// moments, so anything younger is a save in flight, not debris — and a 5-minute floor still reclaims today's
    /// crash survivors, unlike a 24 h wait.</summary>
    private static readonly TimeSpan TmpStaleAfter = TimeSpan.FromMinutes(5);

    /// <summary>The declared debris classes, in display order: what usually weighs the most first (release uploads),
    /// then the backup corpse, then the stores' litter. A class whose owner does not exist (no publisher while
    /// downloads are off, no backups service wired) is simply absent.</summary>
    private IEnumerable<TempFilesSource> Sources()
    {
        if (downloads?.Publisher is { } publisher)
        {
            yield return publisher.StagingTempFiles;
        }

        if (backups is { } backupsService)
        {
            yield return backupsService.BackupPartTempFiles;
        }

        yield return TempFilesSource.TopLevelFiles("data-tmp", "abandoned data writes", Path.GetFullPath(dataDir), "*.tmp", TmpStaleAfter);

        if (downloads is { } runtime)
        {
            yield return TempFilesSource.TopLevelFiles("downloads-tmp", "abandoned downloads writes", runtime.Dir, "*.tmp", TmpStaleAfter);
        }
    }

    /// <summary>Read-only pass: one row per debris class with matches (bytes, entries, root) plus the totals — deletes
    /// nothing, so the card can open without consequence.</summary>
    public TempFilesReport Inspect() => TempFiles.Inspect(Sources());

    /// <summary>Deleting pass over the very selection <see cref="Inspect"/> reported: best effort, per-entry failures
    /// reported, never thrown.</summary>
    public TempFilesCleanResult Clean() => TempFiles.Clean(Sources());
}
