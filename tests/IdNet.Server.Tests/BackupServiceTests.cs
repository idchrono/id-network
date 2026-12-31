using System.Security.Cryptography;
using System.Text;
using IdNet.Core.Coordination;
using IdNet.Server.Backup;
using Xunit;

namespace IdNet.Tests;

/// <summary>BackupService (plan container-deploy): in-server backups — config store, single-flight
/// CreateAsync, the scheduler (injectable clock), retention, exclusions, manifest reconciliation,
/// and a valid ustar archive every time. Spec #617 step 4 split the former single class into the archive-content
/// half (this class), the run/scheduler half (<see cref="BackupServiceRunTests"/>, <see cref="BackupServiceSchedulerTests"/>)
/// and the #412 directory half (<see cref="BackupServiceDirectoryTests"/>) so the halves parallelize.</summary>
public class BackupServiceTests
{
    // ---- create ------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Create_Produces_A_Entry_A_Valid_Archive_And_A_Manifest_Row()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var svc = new BackupService(td.Path);

        var info = await svc.CreateAsync();
        Assert.StartsWith(BackupService.DefaultFileNamePrefix, info.FileName);
        Assert.EndsWith(".tar.gz", info.FileName);
        Assert.True(File.Exists(System.IO.Path.Combine(svc.BackupDirectory, info.FileName)));
        Assert.True(info.SizeBytes > 0);

        // the recorded SHA-256 is the archive's actual hash
        var bytes = await File.ReadAllBytesAsync(System.IO.Path.Combine(svc.BackupDirectory, info.FileName));
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        Assert.Equal(sha, info.Sha256);

        // the archive is a valid tar with the data dir's content (updates/ included, recursively)
        var files = BackupServiceTestSupport.ExtractTar(BackupServiceTestSupport.ReadArchive(svc, info));
        Assert.Equal("""{"networks":[{"id":"default","name":"Default","subnet":"100.64.0.0/16"}]}""", Encoding.UTF8.GetString(files["networks.json"]));
        Assert.Equal("""{"clients":[]}""", Encoding.UTF8.GetString(files["clients.json"]));
        Assert.Equal("artifact-bytes", Encoding.UTF8.GetString(files["updates/u-1a2b3c_idnet-desktop"]));
        Assert.True(files.ContainsKey("backups.json"), "the manifest itself is part of the snapshot");

        // the manifest row landed on disk (a reload sees it)
        var reloaded = new BackupService(td.Path);
        var listed = reloaded.List();
        var row = Assert.Single(listed);
        Assert.Equal((info.FileName, info.SizeBytes, info.Sha256), (row.FileName, row.SizeBytes, row.Sha256));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Create_Excludes_The_Backup_Dir_And_Tmp_Files()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        File.WriteAllText(System.IO.Path.Combine(td.Path, "stray.tmp"), "not part of any store");
        File.WriteAllText(System.IO.Path.Combine(td.Path, "updates", "u-x.tmp"), "half-written artifact");
        var svc = new BackupService(td.Path);
        var first = await svc.CreateAsync(); // puts a real archive into the backup dir
        var second = await svc.CreateAsync(); // a later run must not back up the earlier archives

        var files = BackupServiceTestSupport.ExtractTar(BackupServiceTestSupport.ReadArchive(svc, second));
        Assert.False(files.Keys.Any(k => k.EndsWith(".tmp")), $"stray .tmp files leaked into the archive: {string.Join(", ", files.Keys)}");
        Assert.False(files.Keys.Any(k => k.StartsWith("backups/")), "the backup dir must not back up itself");
        Assert.False(files.Keys.Select(System.IO.Path.GetFileName).Contains(first.FileName), "an earlier archive must not be re-archived");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Create_Excludes_Root_Security_Json_But_Archives_Neighbors()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        File.WriteAllText(System.IO.Path.Combine(td.Path, "security.json"), """{"totpSecret":"JBSWY3DPEHPK3PXP","enabled":true}""");
        Directory.CreateDirectory(System.IO.Path.Combine(td.Path, "sub"));
        File.WriteAllText(System.IO.Path.Combine(td.Path, "sub", "security.json"), "unrelated nested file of that name");
        var svc = new BackupService(td.Path);

        // audit finding #4: the root security.json carries the base32 TOTP secret — a downloadable
        // archive containing it would be a full 2FA bypass, so it is never archived (restore comes
        // up 2FA-off; re-enroll via UI or --web-totp-reset)
        var info = await svc.CreateAsync();
        var files = BackupServiceTestSupport.ExtractTar(BackupServiceTestSupport.ReadArchive(svc, info));
        Assert.False(files.ContainsKey("security.json"), $"root security.json leaked into the archive: {string.Join(", ", files.Keys)}");

        // neighboring data-dir files are still archived as before
        Assert.True(files.ContainsKey("networks.json"), "neighbors must still be archived");
        Assert.True(files.ContainsKey("clients.json"), "neighbors must still be archived");
        Assert.True(files.ContainsKey("backups.json"), "the manifest itself is part of the snapshot");

        // only the exact data-dir-root entry is skipped; nested same-named files are not ours and stay in
        Assert.Equal("unrelated nested file of that name", Encoding.UTF8.GetString(files["sub/security.json"]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Create_Excludes_Root_Tls_Dir_But_Archives_Nested_Decoy()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        Directory.CreateDirectory(System.IO.Path.Combine(td.Path, "tls"));
        File.WriteAllText(System.IO.Path.Combine(td.Path, "tls", "account.key"), "acme-account-private-key");
        File.WriteAllText(System.IO.Path.Combine(td.Path, "tls", "cert.pem"), "private-key-leaf-and-chain");
        Directory.CreateDirectory(System.IO.Path.Combine(td.Path, "sub", "tls"));
        File.WriteAllText(System.IO.Path.Combine(td.Path, "sub", "tls", "note.txt"), "unrelated nested dir of that name");
        var svc = new BackupService(td.Path);

        // The removed built-in TLS feature (#252) left its keys in <data>/tls/: the ACME account key and the
        // certificate's private key. The exclusion stays so stale private keys never ride a downloadable, restorable
        // archive — importing another host's ACME account key would be a hijack, not a restore — and the directory
        // itself stays untouched on disk (the operator may delete it or reuse the PEM pair behind a proxy).
        var info = await svc.CreateAsync();
        var raw = BackupServiceTestSupport.ReadArchive(svc, info);
        var files = BackupServiceTestSupport.ExtractTar(raw);
        Assert.False(files.Keys.Any(k => k.StartsWith("tls/", StringComparison.Ordinal)),
            $"the tls/ subtree leaked into the archive: {string.Join(", ", files.Keys)}");
        Assert.DoesNotContain("account.key", Encoding.UTF8.GetString(raw)); // no entry name survives under any other spelling either

        // the key material is gone, the rest of the data dir is archived exactly as before
        Assert.True(files.ContainsKey("networks.json"), "neighbors must still be archived");
        Assert.True(files.ContainsKey("clients.json"), "neighbors must still be archived");

        // only the data-dir-root tls/ dir is skipped; a nested dir of that name is not ours and stays in
        Assert.Equal("unrelated nested dir of that name", Encoding.UTF8.GetString(files["sub/tls/note.txt"]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Create_Excludes_Root_Bundle_Extract_Dir_But_Archives_Nested_Decoy()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        Directory.CreateDirectory(System.IO.Path.Combine(td.Path, "bundle-extract", "nested"));
        File.WriteAllText(System.IO.Path.Combine(td.Path, "bundle-extract", "p000-IdNet.Server"), "extracted-single-file-payload-bytes");
        File.WriteAllText(System.IO.Path.Combine(td.Path, "bundle-extract", "nested", "p001-assembly"), "deeper-payload-bytes");
        Directory.CreateDirectory(System.IO.Path.Combine(td.Path, "sub", "bundle-extract"));
        File.WriteAllText(System.IO.Path.Combine(td.Path, "sub", "bundle-extract", "note.txt"), "unrelated nested dir of that name");
        var svc = new BackupService(td.Path);

        // #248: the unit points DOTNET_BUNDLE_EXTRACT_BASE_DIR at <data>/bundle-extract, where the single-file host
        // extracts its whole ~100-150 MB payload. The tree is a regenerable cache — never a credential — and archiving
        // it on every run turned keep archives into multi-GB files and disk self-DoS on small hosts, so it never rides one.
        var info = await svc.CreateAsync();
        var raw = BackupServiceTestSupport.ReadArchive(svc, info);
        var files = BackupServiceTestSupport.ExtractTar(raw);
        Assert.False(files.Keys.Any(k => k.StartsWith("bundle-extract/", StringComparison.Ordinal)),
            $"the bundle-extract/ subtree leaked into the archive: {string.Join(", ", files.Keys)}");
        Assert.DoesNotContain("p000-IdNet.Server", Encoding.UTF8.GetString(raw)); // no entry name survives under any other spelling either

        // the payload cache is gone, the rest of the data dir is archived exactly as before
        Assert.True(files.ContainsKey("networks.json"), "neighbors must still be archived");
        Assert.True(files.ContainsKey("clients.json"), "neighbors must still be archived");
        Assert.True(files.ContainsKey("updates/u-1a2b3c_idnet-desktop"), "update artifacts are data and stay archived");

        // only the data-dir-root bundle-extract/ dir is skipped; a nested dir of that name is not ours and stays in
        Assert.Equal("unrelated nested dir of that name", Encoding.UTF8.GetString(files["sub/bundle-extract/note.txt"]));

        // staged backup → restore round-trip (#248 AC2): unpacking into an empty data dir brings back every state file
        // and simply lacks the cache dir — the next single-file start re-extracts it, so nothing else needs restoring.
        using var restored = new BackupServiceTestSupport.TempDataDir();
        foreach (var (name, data) in files)
        {
            var target = System.IO.Path.Combine(restored.Path, name);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, data);
        }
        foreach (var name in new[] { "networks.json", "clients.json", "updates/u-1a2b3c_idnet-desktop", "sub/bundle-extract/note.txt" })
        {
            Assert.True(File.Exists(System.IO.Path.Combine(restored.Path, name)), $"restored data dir lost {name}");
        }

        Assert.False(Directory.Exists(System.IO.Path.Combine(restored.Path, "bundle-extract")), "the runtime re-creates the extract cache on start");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Create_Excludes_Root_IdNet_Db_Files_But_Archives_Nested_Decoy()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        File.WriteAllText(System.IO.Path.Combine(td.Path, "idnet.db"), "sqlite-main-db-bytes");
        File.WriteAllText(System.IO.Path.Combine(td.Path, "idnet.db-wal"), "live-wal-bytes");
        File.WriteAllText(System.IO.Path.Combine(td.Path, "idnet.db-shm"), "shm-header-bytes");
        Directory.CreateDirectory(System.IO.Path.Combine(td.Path, "sub"));
        File.WriteAllText(System.IO.Path.Combine(td.Path, "sub", "idnet.db"), "unrelated nested file of that name");
        var svc = new BackupService(td.Path);

        // a live WAL SQLite database cannot be archived consistently, and logs/metrics are not
        // credentials — the three root idnet.db* files are never archived (a restore comes up with
        // empty logs/metrics)
        var info = await svc.CreateAsync();
        var files = BackupServiceTestSupport.ExtractTar(BackupServiceTestSupport.ReadArchive(svc, info));
        foreach (var name in new[] { "idnet.db", "idnet.db-wal", "idnet.db-shm" })
        {
            Assert.False(files.ContainsKey(name), $"root {name} leaked into the archive: {string.Join(", ", files.Keys)}");
        }

        // neighboring data-dir files are still archived as before
        Assert.True(files.ContainsKey("networks.json"), "neighbors must still be archived");
        Assert.True(files.ContainsKey("clients.json"), "neighbors must still be archived");
        Assert.True(files.ContainsKey("backups.json"), "the manifest itself is part of the snapshot");
        Assert.Equal("artifact-bytes", Encoding.UTF8.GetString(files["updates/u-1a2b3c_idnet-desktop"]));

        // only the exact data-dir-root entries are skipped; a nested same-named file is not ours and stays in
        Assert.Equal("unrelated nested file of that name", Encoding.UTF8.GetString(files["sub/idnet.db"]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Server_Key_Is_Archived_And_A_Restore_Brings_Back_The_Same_Key()
    {
        // plan per-client-keys #17: <data>/server-key.json is the session handshake's server static — every issued
        // config pins its public half, so a backup that lost it would force reissuing every config on restore.
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var original = ServerKeyStore.LoadOrMint(System.IO.Path.Combine(td.Path, ServerKeyStore.FileName), out _);
        var onDisk = File.ReadAllBytes(System.IO.Path.Combine(td.Path, ServerKeyStore.FileName));
        var svc = new BackupService(td.Path);

        var info = await svc.CreateAsync();
        var files = BackupServiceTestSupport.ExtractTar(BackupServiceTestSupport.ReadArchive(svc, info));
        Assert.True(files.ContainsKey(ServerKeyStore.FileName), $"server-key.json missing from the archive: {string.Join(", ", files.Keys)}");
        Assert.Equal(onDisk, files[ServerKeyStore.FileName]);

        // restore = unpack the archive into an empty data dir; the next boot must LOAD the same key, not mint one
        using var restored = new BackupServiceTestSupport.TempDataDir();
        foreach (var (name, data) in files)
        {
            var target = System.IO.Path.Combine(restored.Path, name);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, data);
        }
        var reloaded = ServerKeyStore.LoadOrMint(System.IO.Path.Combine(restored.Path, ServerKeyStore.FileName), out var minted);
        Assert.False(minted, "a restored data dir must reuse the backed-up server key");
        Assert.Equal(original.Private, reloaded.Private);
        Assert.Equal(original.Public, reloaded.Public);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Custom_Directory_Outside_The_Data_Dir_Is_Honored()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        using var other = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var svc = new BackupService(td.Path);
        var cfg = svc.UpdateConfig(directory: other.Path);
        Assert.Equal(other.Path, cfg.Directory);
        Assert.Equal(other.Path, svc.BackupDirectory);

        var info = await svc.CreateAsync();
        Assert.True(File.Exists(System.IO.Path.Combine(other.Path, info.FileName)));
        Assert.False(Directory.Exists(System.IO.Path.Combine(td.Path, "backups")));
    }

    // ---- retention ----------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Retention_Trimmes_The_Oldest_Beyond_Keep()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var t = new DateTime(2026, 9, 23, 0, 0, 0, DateTimeKind.Utc);
        Func<DateTimeOffset> clock = () => new DateTimeOffset(t, TimeSpan.Zero);
        var slow = new BackupService(td.Path, clock: clock);
        slow.UpdateConfig(keep: 2);
        var names = new List<string>();
        for (int i = 0; i < 4; i++)
        {
            t = t.AddHours(1);
            names.Add((await slow.CreateAsync()).FileName);
        }
        Assert.Equal(2, slow.List().Count);
        var kept = slow.List().Select(b => b.FileName).ToList(); // newest first
        Assert.Equal([names[3], names[2]], kept);
        Assert.False(File.Exists(System.IO.Path.Combine(slow.BackupDirectory, names[0])));
        Assert.False(File.Exists(System.IO.Path.Combine(slow.BackupDirectory, names[1])));
    }

    // ---- manifest reconciliation / delete ------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Manifest_Reconciles_With_The_Directory_On_Load()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var svc = new BackupService(td.Path);
        var info = await svc.CreateAsync();
        Assert.Single(svc.List());

        File.Delete(System.IO.Path.Combine(svc.BackupDirectory, info.FileName)); // an operator deleted it by hand
        var reloaded = new BackupService(td.Path);
        Assert.Empty(reloaded.List()); // the row dropped out of the manifest
        var manifest = File.ReadAllText(System.IO.Path.Combine(td.Path, "backups.json"));
        Assert.DoesNotContain(info.FileName, manifest);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Delete_Only_Exact_Manifest_Entries()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var svc = new BackupService(td.Path);
        var info = await svc.CreateAsync();

        Assert.True(svc.Delete(info.FileName));
        Assert.False(File.Exists(System.IO.Path.Combine(svc.BackupDirectory, info.FileName)));
        Assert.Empty(svc.List());
        Assert.False(svc.Delete(info.FileName), "a deleted entry is unknown now");
        Assert.False(svc.Delete("../networks.json"), "no traversal through the manifest");
        Assert.False(svc.Delete("backups/elsewhere.tar.gz"));
        Assert.False(svc.Delete("nope.tar.gz"));
        // the data dir itself is untouched by a manifest delete
        Assert.True(File.Exists(System.IO.Path.Combine(td.Path, "networks.json")));
    }

    // ---- shared archive name patterns (#678) --------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Shared_Archive_Patterns_Match_Both_Shapes_And_Nothing_Else()
    {
        // Spec #678: the archive name shapes live in one shared source (BackupService.ArchiveSearchPatterns)
        // that adoption, the kept-archive count and the install service's re-own selection all enumerate.
        // This pins its coverage: both current shapes match, while a .part publish survivor and stray files
        // — including a prefix-named one — do not, the same exclusion every selection site relies on.
        using var td = new BackupServiceTestSupport.TempDataDir();
        var plaintext = "idnet-backup-2026.12.01-030000.tar.gz";
        var sealedArchive = "idnet-backup-2026.12.02-030000.tar.gz.idnetenc";
        var part = "idnet-backup-2026.12.03-030000.tar.gz.idnetenc.part"; // a publish survivor — never a finished archive
        var prefixStray = "idnet-backup-stray.txt"; // carries the prefix but no archive shape
        var stray = "notes.txt";
        foreach (var name in new[] { plaintext, sealedArchive, part, prefixStray, stray })
        {
            File.WriteAllText(System.IO.Path.Combine(td.Path, name), "bytes");
        }

        // enumerate exactly the way the three selection sites do — the shared patterns, top level only
        var matched = BackupService.ArchiveSearchPatterns
            .SelectMany(pattern => Directory.EnumerateFiles(td.Path, pattern))
            .Select(System.IO.Path.GetFileName)
            .ToArray();
        Assert.Equal([plaintext, sealedArchive], matched);
    }

    // ---- config ------------------------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(null, 0, null)]
    [InlineData(null, 8761, null)]
    [InlineData(null, null, 0)]
    [InlineData(null, null, 101)]
    public async Task Config_Validation_Bounds(bool? enabled, int? interval, int? keep)
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        var svc = new BackupService(td.Path);
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await Task.Run(() => svc.UpdateConfig(enabled, interval, keep)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Config_Validation_Rejects_Relative_Directory()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        var svc = new BackupService(td.Path);
        Assert.Throws<ArgumentException>(() => svc.UpdateConfig(directory: "relative/backups"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Config_Rejects_A_Directory_Overlapping_The_Data_Dir_And_Leaves_The_File_Alone()
    {
        // spec #315: the operator types a backup dir that would empty every archive (the data dir or a parent). Spec #461
        // removed the downloads dir and its rule with the server's release hosting.
        using var td = new BackupServiceTestSupport.TempDataDir();
        var svc = new BackupService(td.Path);
        var manifest = System.IO.Path.Combine(td.Path, "backups.json");
        var before = File.ReadAllBytes(manifest);

        foreach (var bad in new[] { td.Path, System.IO.Path.GetDirectoryName(td.Path)! })
        {
            var e = Assert.Throws<ArgumentException>(() => svc.UpdateConfig(enabled: false, directory: bad));
            Assert.Contains("'directory' rejected", e.Message);
            Assert.Equal(before, File.ReadAllBytes(manifest)); // nothing applied — not even the enabled flag riding along
            Assert.True(svc.Config.Enabled);
        }

        // a dir inside the data dir stays allowed (the default <data>/backups is one)
        var inside = System.IO.Path.Combine(td.Path, "mybackups");
        Assert.Equal(inside, svc.UpdateConfig(directory: inside).Directory);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Create_With_A_Persisted_Data_Dir_As_Backup_Dir_Fails_Before_Writing_Anything()
    {
        // a backups.json written before the rules existed points the backup dir at the data dir itself
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        File.WriteAllText(System.IO.Path.Combine(td.Path, "backups.json"),
            $$"""{"enabled":true,"intervalHours":24,"keep":14,"directory":{{System.Text.Json.JsonSerializer.Serialize(td.Path)}},"entries":[]}""");
        var svc = new BackupService(td.Path); // boot never fails over it
        BackupResult? reported = null;
        svc.Completed += r => reported = r;

        var e = await Assert.ThrowsAsync<BackupDirectoryRejectedException>(() => svc.CreateAsync()); // the one type POST /api/backups maps to 409
        Assert.Contains("is the data dir or one of its parents", e.Message);
        Assert.Empty(Directory.EnumerateFiles(td.Path, "*.tar.gz*", SearchOption.AllDirectories)); // no archive, no .part
        Assert.Equal("failed", reported?.Status);
        Assert.Empty(svc.List());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Config_Persists_And_Reloads()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        var svc = new BackupService(td.Path);
        var cfg = svc.UpdateConfig(enabled: false, intervalHours: 6, keep: 3);
        Assert.Equal((false, 6, 3), (cfg.Enabled, cfg.IntervalHours, cfg.Keep));
        var reloaded = new BackupService(td.Path);
        Assert.Equal((false, 6, 3), (reloaded.Config.Enabled, reloaded.Config.IntervalHours, reloaded.Config.Keep));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Archive_And_Manifest_Are_Born_0600_And_The_Part_Stream_Is_Created_Tight()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var svc = new BackupService(td.Path);
        var info = await svc.CreateAsync();

        if (!OperatingSystem.IsWindows())
        {
            // #211: a rename preserves the creation mode, so the final 0600 proves the .part was born 0600 — the archive
            // carries web-token/server-key.json and must never sit at umask mode during or after the build.
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(System.IO.Path.Combine(td.Path, "backups", info.FileName)));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(System.IO.Path.Combine(td.Path, "backups.json")));
        }

        // The creation options themselves (#211): the .part FileStream is created 0600 via UnixCreateMode under the
        // !IsWindows() guard — Android included — instead of being chmod'd after the archive completed.
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, BackupService.PartStreamOptions().UnixCreateMode);
        }
    }

    // ---- #277: mode fidelity — the archive records what the data dir actually holds ------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Archive_Carries_The_Real_Modes_A_0600_Secret_Stays_0600()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        if (OperatingSystem.IsWindows())
        {
            return; // modes do not exist there; the writer emits the historic defaults
        }

        var secret = System.IO.Path.Combine(td.Path, "server-key.json");
        File.WriteAllText(secret, """{"privateHex":"00","publicHex":"00"}""");
        File.SetUnixFileMode(secret, UnixFileMode.UserRead | UnixFileMode.UserWrite); // BORN 0600 — the secret rule
        File.SetUnixFileMode(System.IO.Path.Combine(td.Path, "networks.json"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var updates = System.IO.Path.Combine(td.Path, "updates");
        File.SetUnixFileMode(updates, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute); // an off-default 0750 dir

        var svc = new BackupService(td.Path);
        var info = await svc.CreateAsync();
        var tar = TarGz.ReadGz(File.OpenRead(System.IO.Path.Combine(svc.BackupDirectory, info.FileName)));

        Assert.Equal("000600", BackupServiceTestSupport.ModeFieldOf(tar, "server-key.json")); // #277: never rewritten back to the fixed 0644
        Assert.Equal("000644", BackupServiceTestSupport.ModeFieldOf(tar, "networks.json"));   // a real 0644 keeps its own bits
        Assert.Equal("000750", BackupServiceTestSupport.ModeFieldOf(tar, "updates/"));        // the real directory mode, not a fixed default
    }
}
