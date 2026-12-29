using System.Security.Cryptography;
using IdNet.Core.Logging;
using IdNet.Server.Backup;
using Xunit;

namespace IdNet.Tests;

/// <summary>BackupService's #412 half — quarantine, re-index, directory availability and adoption: split out of the
/// former BackupServiceTests so the manifest-state scenarios parallelize with the rest of the suite (spec #617
/// step 4). No timing waits live here; the class is pure file-state.</summary>
public class BackupServiceDirectoryTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_corrupt_manifest_is_quarantined_and_the_archives_re_indexed()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var backupsDir = System.IO.Path.Combine(td.Path, "backups");
        Directory.CreateDirectory(backupsDir);
        var names = new[] { "idnet-backup-2026.12.01-030000.tar.gz", "idnet-backup-2026.12.02-030000.tar.gz" };
        for (int i = 0; i < names.Length; i++)
        {
            File.WriteAllText(System.IO.Path.Combine(backupsDir, names[i]), $"archive-bytes-{i}");
        }

        var corrupt = "{ not json at all";
        var manifest = System.IO.Path.Combine(td.Path, "backups.json");
        File.WriteAllText(manifest, corrupt);

        var warns = new List<string>();
        var svc = new BackupService(td.Path, (level, message) => { if (level == LogLevel.Warn) { warns.Add(message); } }); // no exception escapes the constructor

        // the old bytes survive in the quarantine copy, and the manifest itself is the fresh default one
        Assert.Equal(corrupt, File.ReadAllText(System.IO.Path.Combine(td.Path, "backups.json.corrupt")));
        // the config is the default
        var cfg = svc.Config;
        Assert.True(cfg.Enabled);
        Assert.Equal(24, cfg.IntervalHours);
        Assert.Equal(14, cfg.Keep);
        Assert.Equal("", cfg.Directory);
        // both archives are listed with their REAL size and SHA-256 (re-indexed, not guessed)
        var listed = svc.List();
        Assert.Equal(2, listed.Count);
        foreach (var row in listed)
        {
            var bytes = File.ReadAllBytes(System.IO.Path.Combine(backupsDir, row.FileName));
            Assert.Equal(bytes.Length, row.SizeBytes);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), row.Sha256);
        }

        // one Warn names the quarantine and the re-index count
        var warn = Assert.Single(warns, w => w.Contains("backups.json") && w.Contains("corrupt"));
        Assert.Contains("2 archive(s) re-indexed", warn);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("""{"enabled":true,"intervalHours":24,"keep":14,"directory":"","entries":null}""")]
    [InlineData("""{"enabled":true,"intervalHours":24,"keep":14,"directory":"","entries":[null]}""")]
    [InlineData("""{"enabled":true,"intervalHours":24,"keep":14,"directory":"","entries":[{"fileName":null,"createdAtUtc":"2026-12-01T03:00:00Z","sizeBytes":100,"sha256":"aaaa"}]}""")]
    public async Task Degenerate_manifest_entries_drop_cleanly_and_the_service_stays_usable(string manifest)
    {
        // #412: a hand-edited manifest may carry "entries": null, null elements or a row with a null fileName —
        // the load drops them instead of crash-looping the boot (AddRange on a null list, a deref of a null
        // element, a Path.Combine on a null fileName at the first reconcile/adopt).
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        File.WriteAllText(System.IO.Path.Combine(td.Path, "backups.json"), manifest);

        var svc = new BackupService(td.Path); // no exception escapes the constructor
        Assert.Empty(svc.List());

        var info = await svc.CreateAsync(); // the service is usable: a run lands and lists …
        Assert.Equal(info.FileName, Assert.Single(svc.List()).FileName);
        var reloaded = new BackupService(td.Path); // … and the persisted manifest is clean — no null row rides along
        Assert.Equal(info.FileName, Assert.Single(reloaded.List()).FileName);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Out_of_range_values_fall_back_to_defaults()
    {
        // #412: an out-of-range keep/intervalHours resets to its default with one Warn — the old
        // InvalidDataException took the server down at every boot (AC: "keep": 0 → keep 14, one Warn, no exception)
        using var td = new BackupServiceTestSupport.TempDataDir();
        File.WriteAllText(System.IO.Path.Combine(td.Path, "backups.json"),
            """{"enabled":true,"intervalHours":24,"keep":0,"directory":"","entries":[]}""");
        var warns = new List<string>();
        var svc = new BackupService(td.Path, (level, message) => { if (level == LogLevel.Warn) { warns.Add(message); } });

        Assert.Equal(14, svc.Config.Keep);
        Assert.Equal(24, svc.Config.IntervalHours);
        var warn = Assert.Single(warns);
        Assert.Contains("keep 0 out of range", warn);
        Assert.Contains("default 14 in effect", warn);

        // the same for an out-of-range intervalHours, on a fresh data dir
        using var td2 = new BackupServiceTestSupport.TempDataDir();
        File.WriteAllText(System.IO.Path.Combine(td2.Path, "backups.json"),
            """{"enabled":true,"intervalHours":8761,"keep":14,"directory":"","entries":[]}""");
        var warns2 = new List<string>();
        var svc2 = new BackupService(td2.Path, (level, message) => { if (level == LogLevel.Warn) { warns2.Add(message); } });

        Assert.Equal(24, svc2.Config.IntervalHours);
        var warn2 = Assert.Single(warns2);
        Assert.Contains("intervalHours 8761 out of range", warn2);
        Assert.Contains("default 24 in effect", warn2);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_missing_configured_directory_is_not_created_and_keeps_its_index()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var missing = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"idnet-bk-missing-{Guid.NewGuid():N}"); // never created by anyone
        BackupServiceTestSupport.WriteIndexedManifest(td.Path, missing,
            "idnet-backup-2026.12.01-030000.tar.gz", "idnet-backup-2026.12.02-030000.tar.gz", "idnet-backup-2026.12.03-030000.tar.gz");

        var svc = new BackupService(td.Path); // the load survives the missing dir — no exception, no creation

        Assert.False(Directory.Exists(missing), "the configured dir must not be created — not by the load, not by anything");
        var manifest = File.ReadAllText(System.IO.Path.Combine(td.Path, "backups.json"));
        foreach (var name in new[] { "idnet-backup-2026.12.01-030000.tar.gz", "idnet-backup-2026.12.02-030000.tar.gz", "idnet-backup-2026.12.03-030000.tar.gz" })
        {
            Assert.Contains(name, manifest); // the index survives — an unmounted disk's rows drop out of nothing
        }

        // the problem text names the directory; the list offers nothing while the dir is unavailable
        Assert.NotNull(svc.DirectoryProblem);
        Assert.Contains(missing, svc.DirectoryProblem);
        Assert.Contains("does not exist", svc.DirectoryProblem);
        Assert.Empty(svc.List());

        // a run is refused BEFORE any write — the 409 mapping the API carries — and still nothing is created or written
        var ex = await Assert.ThrowsAsync<BackupDirectoryRejectedException>(() => svc.CreateAsync());
        Assert.Contains("backup dir unavailable", ex.Message);
        Assert.Contains(missing, ex.Message);
        Assert.False(Directory.Exists(missing));
        Assert.False(Directory.Exists(System.IO.Path.Combine(td.Path, "backups")), "the default dir is not created either — the configured one rules");
        Assert.Empty(Directory.EnumerateFiles(td.Path, "*.tar.gz*", SearchOption.AllDirectories)); // no archive, no .part, anywhere
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_unmarked_directory_without_the_indexed_archives_keeps_its_index()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        using var mount = new BackupServiceTestSupport.TempDataDir(); // the "unmounted mount point": exists, no marker, holds none of the archives
        BackupServiceTestSupport.WriteIndexedManifest(td.Path, mount.Path,
            "idnet-backup-2026.12.01-030000.tar.gz", "idnet-backup-2026.12.02-030000.tar.gz", "idnet-backup-2026.12.03-030000.tar.gz");

        var svc = new BackupService(td.Path);

        // the load did NOT adopt the dir (no marker is written for a dir without any indexed archive) …
        Assert.False(File.Exists(System.IO.Path.Combine(mount.Path, ".idnet-backup-dir")));
        // … the index survives, the problem text says what is wrong, and nothing is written
        Assert.NotNull(svc.DirectoryProblem);
        Assert.Contains(mount.Path, svc.DirectoryProblem);
        Assert.Contains("is missing the .idnet-backup-dir marker", svc.DirectoryProblem); // the text names the missing marker, not a claim that the archives are absent (a read-only mount can hold them)
        Assert.Contains("the 3 indexed archive", svc.DirectoryProblem);
        var manifest = File.ReadAllText(System.IO.Path.Combine(td.Path, "backups.json"));
        Assert.Contains("idnet-backup-2026.12.01-030000.tar.gz", manifest);
        Assert.Contains("idnet-backup-2026.12.02-030000.tar.gz", manifest);
        Assert.Contains("idnet-backup-2026.12.03-030000.tar.gz", manifest);
        Assert.Empty(svc.List());
        Assert.Empty(Directory.EnumerateFiles(mount.Path, "*", SearchOption.AllDirectories));
        await Assert.ThrowsAsync<BackupDirectoryRejectedException>(() => svc.CreateAsync());

        // the disk is back: marker + the indexed archives present — the next List shows them, problem is null
        File.WriteAllText(System.IO.Path.Combine(mount.Path, ".idnet-backup-dir"), "back");
        foreach (var name in new[] { "idnet-backup-2026.12.01-030000.tar.gz", "idnet-backup-2026.12.02-030000.tar.gz", "idnet-backup-2026.12.03-030000.tar.gz" })
        {
            File.WriteAllText(System.IO.Path.Combine(mount.Path, name), $"restored-{name}");
        }

        Assert.Null(svc.DirectoryProblem);
        var listed = svc.List();
        Assert.Equal(3, listed.Count);
        Assert.Equal(
            ["idnet-backup-2026.12.03-030000.tar.gz", "idnet-backup-2026.12.02-030000.tar.gz", "idnet-backup-2026.12.01-030000.tar.gz"],
            listed.Select(b => b.FileName)); // newest first, as List() orders them
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_unmarked_directory_holding_an_indexed_archive_is_adopted_at_load()
    {
        // #412 upgrade rule, the write direction the skip test above leaves open: a pre-marker configured dir that
        // already holds an indexed archive is adopted at load — the marker is written, the dir reads available and
        // the archive lists, with no operator action.
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        using var preMarker = new BackupServiceTestSupport.TempDataDir(); // the real disk before the marker existed: no marker, holds the indexed archive
        var name = "idnet-backup-2026.12.01-030000.tar.gz";
        File.WriteAllText(System.IO.Path.Combine(preMarker.Path, name), "archive-bytes");
        BackupServiceTestSupport.WriteIndexedManifest(td.Path, preMarker.Path, name);

        var svc = new BackupService(td.Path); // the load writes the marker (AdoptDirectoryLocked)

        Assert.True(File.Exists(System.IO.Path.Combine(preMarker.Path, ".idnet-backup-dir")), "the pre-marker dir is adopted with a marker at load");
        Assert.Null(svc.DirectoryProblem);
        var row = Assert.Single(svc.List());
        Assert.Equal(name, row.FileName);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unlisted_archives_are_adopted_on_load()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var svc = new BackupService(td.Path);
        await svc.CreateAsync(); // one indexed archive …

        // … and one that exists but is not indexed — what a restore of an older backups.json brings back
        var unlisted = System.IO.Path.Combine(svc.BackupDirectory, "idnet-backup-2026.11.30-030000.tar.gz");
        File.WriteAllText(unlisted, "older-archive-bytes");

        var reloaded = new BackupService(td.Path);
        var listed = reloaded.List();
        Assert.Equal(2, listed.Count);
        var row = Assert.Single(listed, r => r.FileName == "idnet-backup-2026.11.30-030000.tar.gz");
        var bytes = File.ReadAllBytes(unlisted);
        Assert.Equal(bytes.Length, row.SizeBytes); // the REAL size
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), row.Sha256); // the streamed hash
        Assert.Equal(new DateTime(2026, 11, 30, 3, 0, 0, DateTimeKind.Utc), row.CreatedAtUtc); // the UTC stamp from the name

        // adopted rows are COUNTED BY RETENTION: keep 1 prunes the oldest below the next run
        reloaded.UpdateConfig(keep: 1);
        var newest = await reloaded.CreateAsync();
        Assert.Single(reloaded.List());
        Assert.Equal(newest.FileName, reloaded.List()[0].FileName);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task CreateNow_Records_The_Archive_Once_Even_When_The_Index_Already_Lists_The_Name()
    {
        // #412 follow-up (R3-F3): the add site drops an existing same-FileName row first — the state a reconcile
        // that raced the run leaves behind (a directory re-save mid-run adopted the just-renamed archive before
        // CreateNow recorded it) must never become a duplicate row: double listing, retention deleting the shared
        // file under a second row, Delete removing only one. A stale row whose archive the operator deleted, with
        // the run re-picking the very name, is the same add-site state without racing the private rename→record
        // window (CreateNow is not hookable from a test subclass).
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var t = new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc);
        var svc = new BackupService(td.Path, clock: () => new DateTimeOffset(t, TimeSpan.Zero));
        var first = await svc.CreateAsync();
        Assert.Equal("idnet-backup-2026.12.01-030000.tar.gz", first.FileName);

        File.Delete(System.IO.Path.Combine(svc.BackupDirectory, first.FileName)); // the operator deleted the archive by hand — the row stays until the next reconcile …

        var second = await svc.CreateAsync(); // … and the fixed clock re-picks the very name the index already lists
        Assert.Equal(first.FileName, second.FileName);
        Assert.Equal(first.FileName, Assert.Single(svc.List()).FileName); // recorded exactly once — not the pre-fix double row

        var reloaded = new BackupService(td.Path); // the persisted manifest carries the single row
        Assert.Equal(first.FileName, Assert.Single(reloaded.List()).FileName);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_configured_dir_that_cannot_be_enumerated_keeps_its_index_and_never_takes_the_load_down()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the unreadable dir is built with POSIX mode bits (the suite's host is Linux; the production analogue is a marked dir that lost its read permission, or a disk failing mid-enumeration)
        }

        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var backupsDir = System.IO.Path.Combine(td.Path, "configured");
        Directory.CreateDirectory(backupsDir);
        File.WriteAllText(System.IO.Path.Combine(backupsDir, ".idnet-backup-dir"), "marker");
        var indexedName = "idnet-backup-2026.12.01-030000.tar.gz";
        File.WriteAllText(System.IO.Path.Combine(backupsDir, indexedName), "archive-bytes");
        BackupServiceTestSupport.WriteIndexedManifest(td.Path, backupsDir, indexedName);

        try
        {
            File.SetUnixFileMode(backupsDir, UnixFileMode.UserExecute); // 0111: the marker and the indexed archive stay statable — the dir reads available — but the enumeration is refused

            var warns = new List<string>();
            var svc = new BackupService(td.Path, (level, message) => { if (level == LogLevel.Warn) { warns.Add(message); } }); // no exception escapes the constructor — the boot crash loop is gone

            // one Warn names the enumerate failure, and the indexed row survived: still listed, still in the persisted manifest
            var warn = Assert.Single(warns);
            Assert.Contains("could not enumerate", warn);
            Assert.Contains(backupsDir, warn);
            var row = Assert.Single(svc.List());
            Assert.Equal(indexedName, row.FileName);
            Assert.Contains(indexedName, File.ReadAllText(System.IO.Path.Combine(td.Path, "backups.json")));
        }
        finally
        {
            File.SetUnixFileMode(backupsDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); // restore so the temp dir cleans up
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Switching_Directory_Logs_The_Archives_That_Stay_Behind_As_Info()
    {
        // #412 approach step 5 (the KB's PATCH contract promises it): the archives left behind in the directory
        // being switched away from are named by ONE Info line — they are not listed, downloaded or pruned from
        // here on. Same sink as the Warn-asserting tests above, level pinned to Info.
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        using var other = new BackupServiceTestSupport.TempDataDir();
        var lines = new List<(LogLevel Level, string Message)>();
        var svc = new BackupService(td.Path, (l, m) => lines.Add((l, m)));
        await svc.CreateAsync();
        await svc.CreateAsync(); // two archives in the default dir — what the switch leaves behind
        var previous = svc.BackupDirectory;

        lines.Clear();
        svc.UpdateConfig(directory: other.Path);

        Assert.Contains(lines, e => e.Level == LogLevel.Info
            && e.Message == $"[backup] 2 archive(s) stay behind in {previous} — they are not listed, downloaded or pruned from here on");
    }
}
