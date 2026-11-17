using System.IO;
using System.IO.Enumeration;

namespace IdNet.Core.Maintenance;

/// <summary>One declared class of temporary debris (spec #237 S2): where it lives (<c>Root</c>), the names it carries
/// (<c>Patterns</c> — win32-style globs matched against the root's TOP-LEVEL entries only), whether its entries are
/// directories or files (<c>Directories</c>), how old an entry must be strictly to be disposable (<c>StaleAfter</c> —
/// younger is live work, never listed, never deleted), and the paths the producer still holds (<c>LivePaths</c> — exact
/// full-path set skipped regardless of age; the producer answers from its own lock, so the scanner never has to trust a
/// timestamp alone). Each debris class is built by its owner from its OWN name constants — the scanner duplicates no
/// names, and every consumer (startup sweep, storage panel) reads and reclaims the very same set through
/// <see cref="TempFiles"/>.</summary>
public sealed record TempFilesSource(
    string Id,
    string Label,
    string Root,
    IReadOnlyList<string> Patterns,
    bool Directories,
    TimeSpan StaleAfter,
    Func<IReadOnlyList<string>>? LivePaths = null)
{
    /// <summary>The common shape: top-level files under <paramref name="root"/> matching one pattern — update
    /// downloads, `.part` crash survivors, `<config>/*.tmp` siblings — no live-path set.</summary>
    public static TempFilesSource TopLevelFiles(string id, string label, string root, string pattern, TimeSpan staleAfter) =>
        new(id, label, root, [pattern], Directories: false, StaleAfter: staleAfter);
}

/// <summary>One source's inventory row (spec #237 S3/S4 wire shape): <c>Bytes</c> is the total of its selected entries —
/// for directory sources the RECURSIVE sum — and <c>Count</c> the number of entries (files, or directories for a
/// directory source). A source that selected nothing produces no row.</summary>
public sealed record TempFilesItem(string Id, string Label, string Root, long Bytes, int Count);

/// <summary>One entry <see cref="TempFiles.Clean"/> tried to delete and could not (another user's file under a shared
/// temp, the running image parked as `<exe>.old`, a vanished-race directory): path + why. Reporting, never throwing —
/// one stuck entry must not strand the rest of the sweep.</summary>
public sealed record TempFilesFailure(string Path, string Error);

/// <summary>What one <see cref="TempFiles.Clean"/> did: bytes freed and entries removed, plus the per-entry failures it
/// collected on the way. <c>FreedBytes</c> uses the size measured at selection time.</summary>
public sealed record TempFilesCleanResult(long FreedBytes, int Removed, IReadOnlyList<TempFilesFailure> Failed);

/// <summary>What one <see cref="TempFiles.Inspect"/> found: one row per source with matches; the totals and the empty
/// flag the card header renders from. Empty means nothing to show AND nothing to clean — the same selection drives both.</summary>
public sealed record TempFilesReport(IReadOnlyList<TempFilesItem> Items)
{
    public long TotalBytes => Items.Sum(i => i.Bytes);
    public int TotalCount => Items.Sum(i => i.Count);
    public bool IsEmpty => Items.Count == 0;
}

/// <summary>The single select → sum → delete path every temporary-file surface shares (spec #237 S2, the foundation of
/// S3/S4): selection (top-level pattern match, type match, the stale window against the caller's clock — an entry is
/// stale only when strictly older than <c>StaleAfter</c>, the live-path exact skip), sizing (recursive for directories),
/// and best-effort deletion with per-entry failure collection. Nothing here ever throws at the caller for file trouble:
/// an unreadable root contributes nothing, an undeletable entry lands in <c>Failed</c>, so a startup sweep can never
/// take the process down and a Clean button never half-fails with an exception.</summary>
public static class TempFiles
{
    /// <summary>Read-only pass: sum the disposable debris of every source, delete nothing. The report omits sources
    /// with no matches, so an all-quiet machine renders the empty state.</summary>
    public static TempFilesReport Inspect(IEnumerable<TempFilesSource> sources, Func<DateTimeOffset>? clock = null)
    {
        var now = clock?.Invoke() ?? DateTimeOffset.UtcNow;
        var items = new List<TempFilesItem>();
        foreach (var source in sources)
        {
            var entries = Select(source, now);
            if (entries.Count == 0)
            {
                continue; // no matches is not a row — the panel shows rows only where bytes wait
            }

            long bytes = 0;
            foreach (var entry in entries)
            {
                bytes += entry.Bytes;
            }

            items.Add(new TempFilesItem(source.Id, source.Label, source.Root, bytes, entries.Count));
        }

        return new TempFilesReport(items);
    }

    /// <summary>Deleting pass over the very selection <see cref="Inspect"/> reports: every stale, non-live, pattern- and
    /// type-matching entry, files first-class, directories recursively. Per-entry failures are collected, never
    /// thrown — the caller reports what survived and why.</summary>
    public static TempFilesCleanResult Clean(IEnumerable<TempFilesSource> sources, Func<DateTimeOffset>? clock = null)
    {
        var now = clock?.Invoke() ?? DateTimeOffset.UtcNow;
        long freed = 0;
        var removed = 0;
        var failed = new List<TempFilesFailure>();
        foreach (var source in sources)
        {
            foreach (var entry in Select(source, now))
            {
                try
                {
                    if (entry.IsDirectory)
                    {
                        Directory.Delete(entry.Path, recursive: true);
                    }
                    else
                    {
                        File.Delete(entry.Path);
                    }

                    removed++;
                    freed += entry.Bytes;
                }
                catch (Exception ex) // the spec's risk list names exactly these: foreign /tmp files, parked running images — report, move on
                {
                    failed.Add(new TempFilesFailure(entry.Path, ex.Message));
                }
            }
        }

        return new TempFilesCleanResult(freed, removed, failed);
    }

    private sealed record Entry(string Path, bool IsDirectory, long Bytes);

    // One selection implementation behind both passes — Inspect and Clean can never disagree about what is debris.
    private static List<Entry> Select(TempFilesSource source, DateTimeOffset now)
    {
        HashSet<string>? live = null;
        if (source.LivePaths is { } livePaths)
        {
            live = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in livePaths())
            {
                if (FullPath(path) is { } full)
                {
                    live.Add(full);
                }
            }
        }

        var selected = new List<Entry>();
        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(source.Root, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception)
        {
            return selected; // unreadable or vanished root: nothing to see, and a sweep must never fail a start or a Clean over it
        }

        foreach (var path in entries)
        {
            if (!Matches(source.Patterns, Path.GetFileName(path)))
            {
                continue;
            }

            var isDirectory = Directory.Exists(path); // swallows its own IO errors → false, the file answer
            if (isDirectory != source.Directories)
            {
                continue; // a file source never selects directories and a directory source never selects files
            }

            if (live is not null && FullPath(path) is { } full && live.Contains(full))
            {
                continue; // the producer still holds this exact path — an in-flight download, a registered staging
            }

            if (!IsStale(path, isDirectory, source.StaleAfter, now))
            {
                continue; // young (or un-ageable): live work, invisible to both passes
            }

            selected.Add(new Entry(path, isDirectory, Measure(path, isDirectory)));
        }

        return selected;
    }

    private static bool Matches(IReadOnlyList<string> patterns, string name)
    {
        foreach (var pattern in patterns)
        {
            if (FileSystemName.MatchesWin32Expression(pattern.AsSpan(), name.AsSpan(), ignoreCase: OperatingSystem.IsWindows()))
            {
                return true;
            }
        }

        return false;
    }

    // Stale means STRICTLY older than the window — an entry exactly StaleAfter old has not "survived an abandoned run" yet.
    // An entry whose write time cannot be read cannot be proven old either, so it stays: age it cannot prove is age it keeps.
    private static bool IsStale(string path, bool isDirectory, TimeSpan staleAfter, DateTimeOffset now)
    {
        try
        {
            var writtenUtc = isDirectory ? Directory.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path);
            return now - new DateTimeOffset(writtenUtc, TimeSpan.Zero) > staleAfter;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static long Measure(string path, bool isDirectory)
    {
        if (!isDirectory)
        {
            try { return new FileInfo(path).Length; } catch (Exception) { return 0; } // raced away between selection and sizing: counted, deletes as nothing
        }

        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch (Exception) { /* raced away inside: contributes nothing */ }
            }
        }
        catch (Exception)
        {
            // an unreadable corner inside contributes what was counted before it — inventory is best effort, deletion is the authority
        }

        return total;
    }

    private static string? FullPath(string path)
    {
        try { return Path.GetFullPath(path); } catch (Exception) { return null; } // an unresolvable live path cannot match anything
    }
}
