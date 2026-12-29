using IdNet.Core.Maintenance;
using Xunit;

namespace IdNet.Tests;

/// <summary>The shared temporary-file scanner (spec #237 S2, the foundation S3/S4 build on): one select → sum → delete
/// path with win32-style pattern matching over top-level entries, a file/directory type split, a strict stale window on
/// the caller's clock, an exact live-path skip for what the producer still holds, recursive sizing for directory sources,
/// and per-entry failure collection instead of exceptions — the same code the startup sweep and the Clean button will
/// run, exercised directly through TempFiles.</summary>
public class TempFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("idnet-tempfiles-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    // ---- selection: pattern, type, recursive sizing --------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Inspect_SelectsByPatternAndType_AndSumsDirectoriesRecursively()
    {
        var week = TimeSpan.FromHours(2);
        Write("idnet-update-2026.01.01-aaa", 10, week);
        Write("idnet-update-2026.02.02-bbb", 20, week);
        Write("keep-me.txt", 33, week);                                   // unrelated name
        Write(Path.Combine("idnet-update-outer", "sub", "deep.bin"), 7, week); // …but the directory of that name belongs to a directory source…
        Write(Path.Combine("idnet-update-outer", "top.bin"), 3, week);
        Directory.SetLastWriteTimeUtc(Path.Combine(_root, "idnet-update-outer"), DateTime.UtcNow - week); // aged like an abandoned upload (writing children refreshed it)

        var fileReport = TempFiles.Inspect([TempFilesSource.TopLevelFiles("update-downloads", "downloaded updates", _root, "idnet-update-*", week)]);
        var fileItem = Assert.Single(fileReport.Items);
        Assert.Equal(("update-downloads", "downloaded updates", _root, 30L, 2), (fileItem.Id, fileItem.Label, fileItem.Root, fileItem.Bytes, fileItem.Count)); // the two matching files only: a directory is never a file source's row
        Assert.Equal(30, fileReport.TotalBytes);
        Assert.Equal(2, fileReport.TotalCount);
        Assert.False(fileReport.IsEmpty);

        var dirReport = TempFiles.Inspect([new TempFilesSource("release-staging", "abandoned release uploads", _root, ["idnet-update-*"], Directories: true, StaleAfter: week)]);
        var dirItem = Assert.Single(dirReport.Items);
        Assert.Equal(10, dirItem.Bytes); // RECURSIVE: sub/deep.bin + top.bin
        Assert.Equal(1, dirItem.Count);  // directories counted, files within them not

        // a root with no matches — or no root at all — is the empty state, not a zero row and not a failure:
        Assert.True(TempFiles.Inspect([TempFilesSource.TopLevelFiles("d", "d", _root, "no-such-*", week)]).IsEmpty);
        Assert.True(TempFiles.Inspect([TempFilesSource.TopLevelFiles("d", "d", Path.Combine(_root, "absent"), "*", week)]).IsEmpty);
    }

    // ---- the stale window is strict and rides the injected clock --------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void StaleWindow_IsStrict_OnTheCallersClock()
    {
        var now = new DateTimeOffset(2030, 5, 5, 12, 0, 0, TimeSpan.Zero); // a fixed clock: the window boundary is exact, not timing-luck
        Func<DateTimeOffset> clock = () => now;
        Touch("idnet-update-old", TimeSpan.FromHours(2), now);
        Touch("idnet-update-exact", TimeSpan.FromHours(1), now);  // exactly StaleAfter: not yet stale…
        Touch("idnet-update-fresh", TimeSpan.FromMinutes(10), now); // …and a 10 min download just never shows

        var source = TempFilesSource.TopLevelFiles("u", "u", _root, "idnet-update-*", TimeSpan.FromHours(1));
        Assert.Equal(1, Assert.Single(TempFiles.Inspect([source], clock).Items).Count);

        var result = TempFiles.Clean([source], clock);
        Assert.Equal(1, result.Removed);
        Assert.False(File.Exists(Path.Combine(_root, "idnet-update-old")));
        Assert.True(File.Exists(Path.Combine(_root, "idnet-update-exact")));
        Assert.True(File.Exists(Path.Combine(_root, "idnet-update-fresh")));
    }

    // ---- live paths are skipped exactly, by path, whatever their age ----------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LivePaths_SkipIsExact_PrefixSiblingsStillGo()
    {
        var live = Write("idnet-update-a", 4, TimeSpan.FromHours(2));
        var sibling = Write("idnet-update-aa", 5, TimeSpan.FromHours(2)); // shares the live file's name prefix — exact skip must not skip it
        var source = TempFilesSource.TopLevelFiles("u", "u", _root, "idnet-update-*", TimeSpan.FromMinutes(5))
            with
        { LivePaths = () => [live] }; // the producer's in-flight download, older than the window right now

        Assert.Equal(1, Assert.Single(TempFiles.Inspect([source]).Items).Count); // Inspect hides the live file…
        var result = TempFiles.Clean([source]);
        Assert.Equal(5, result.FreedBytes); // …and Clean spares it while removing what the scan did report
        Assert.True(File.Exists(live));
        Assert.False(File.Exists(sibling));
    }

    // ---- file trouble is reported, never thrown -------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Clean_CollectsUndeletableEntries_PerEntry_WithoutThrowing()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the undeletable entry is built with POSIX mode bits (the suite's host is Linux; the Windows analogue is the parked running image)
        }

        // directory debris shaped like the server's staging: one abandoned upload whose recursion hits an inner
        // directory that no longer accepts unlinks — the entry must land in Failed, the rest must still be reclaimed.
        var bad = Path.Combine(_root, ".staging-bad");
        var inner = Path.Combine(bad, "chunk");
        Directory.CreateDirectory(inner);
        File.WriteAllBytes(Path.Combine(inner, "part"), new byte[9]);
        var good = Path.Combine(_root, ".staging-good");
        Directory.CreateDirectory(good);
        File.WriteAllBytes(Path.Combine(good, "part"), new byte[3]);
        var week = TimeSpan.FromDays(1);
        Directory.SetLastWriteTimeUtc(bad, DateTime.UtcNow - week);
        Directory.SetLastWriteTimeUtc(good, DateTime.UtcNow - week);

        File.SetUnixFileMode(inner, UnixFileMode.UserRead | UnixFileMode.UserExecute); // 0555: children can no longer be unlinked
        TempFilesCleanResult result;
        try
        {
            result = TempFiles.Clean([new TempFilesSource("release-staging", "abandoned release uploads", _root, [".staging-*"], Directories: true, StaleAfter: TimeSpan.FromMinutes(10))]);
        }
        finally
        {
            File.SetUnixFileMode(inner, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); // open the tree again for the disposal
        }

        Assert.Equal(1, result.Removed);
        Assert.Equal(3, result.FreedBytes);
        var failure = Assert.Single(result.Failed);
        Assert.Equal(bad, failure.Path); // the locked entry is named with its reason…
        Assert.NotEmpty(failure.Error);
        Assert.True(Directory.Exists(bad)); // …and survives, reported, not thrown at the caller
        Assert.False(Directory.Exists(good));

        // an unreadable root contributes nothing to either pass — never an exception (a sweep must not fail a start):
        var sealedRoot = Directory.CreateDirectory(Path.Combine(_root, "sealed")).FullName;
        File.WriteAllText(Path.Combine(sealedRoot, "x"), "x");
        File.SetUnixFileMode(sealedRoot, UnixFileMode.None);
        try
        {
            var ghost = new TempFilesSource("ghost", "ghost", sealedRoot, ["*"], Directories: false, StaleAfter: TimeSpan.Zero);
            Assert.True(TempFiles.Inspect([ghost]).IsEmpty);
            var ghostClean = TempFiles.Clean([ghost]);
            Assert.Equal(0, ghostClean.Removed);
            Assert.Empty(ghostClean.Failed);
        }
        finally
        {
            File.SetUnixFileMode(sealedRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private string Write(string relativePath, int bytes, TimeSpan age)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    private void Touch(string name, TimeSpan age, DateTimeOffset now)
    {
        var path = Write(name, 1, TimeSpan.Zero);
        File.SetLastWriteTimeUtc(path, now.UtcDateTime - age);
    }
}
