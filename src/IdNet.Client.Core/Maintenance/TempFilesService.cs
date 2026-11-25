using IdNet.Client.Updates;
using IdNet.Core.Maintenance;

namespace IdNet.Client.Maintenance;

/// <summary>The client's temporary-file inventory (spec #237 S3) — everything the Diagnostics → Storage panel lists and
/// the Clean button reclaims, declared as the debris classes the machine actually carries: this instance's OS-temp
/// downloaded-update artifacts (the source the <see cref="UpdateService"/> itself publishes, live paths included), a
/// crashed in-place replace's <c>&lt;exe&gt;.new</c>/<c>&lt;exe&gt;.old</c> next to the running binary, and the state
/// directory's abandoned atomic-write <c>*.tmp</c> siblings (every client store saves via tmp+rename; only a crash
/// leaves one behind). Both passes run through the shared <see cref="TempFiles"/> scanner, so GET and Clean select the
/// exact same set and every window is the owner's own — nothing here is a second opinion about someone else's names.
/// Nothing throws at the caller: an unreadable root contributes no row, an undeletable entry (foreign <c>/tmp</c> file,
/// parked running image) lands in the clean's failed list.</summary>
public sealed class TempFilesService(UpdateService updates, string stateDirectory, string? executablePath)
{
    /// <summary>The abandoned-<c>.tmp</c> window (spec #237 S3): an atomic save writes its sibling and renames within
    /// moments, so one younger than the artifact floor is a save in flight, not debris — the same hour every client
    /// debris class waits out before the panel may list or delete it.</summary>
    private static readonly TimeSpan TmpStaleAfter = TimeSpan.FromHours(1);

    /// <summary>The declared debris classes, in display order: what weighs on the disk first (downloads), then the
    /// crashed-replace binaries, then the settings litter. A class whose owner cannot name itself (no executable on an
    /// exotic host) is simply absent.</summary>
    private IEnumerable<TempFilesSource> Sources()
    {
        yield return updates.ArtifactTempFiles;
        if (SelfInstall.ExeLeftoverTempFiles(executablePath) is { } leftovers)
        {
            yield return leftovers;
        }

        yield return TempFilesSource.TopLevelFiles("settings-tmp", "abandoned settings writes", stateDirectory, "*.tmp", TmpStaleAfter);
    }

    /// <summary>Read-only pass: one row per debris class with matches (bytes, entries, root) plus the totals — deletes
    /// nothing, so the panel can open without consequence.</summary>
    public TempFilesReport Inspect() => TempFiles.Inspect(Sources());

    /// <summary>Deleting pass over the very selection <see cref="Inspect"/> reported: best effort, per-entry failures
    /// reported, never thrown.</summary>
    public TempFilesCleanResult Clean() => TempFiles.Clean(Sources());
}
