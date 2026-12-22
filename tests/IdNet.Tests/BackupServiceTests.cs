using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using IdNet.Core.Coordination;
using IdNet.Core.Logging;
using IdNet.Server.Backup;
using Xunit;

namespace IdNet.Tests;

/// <summary>BackupService (plan container-deploy): in-server backups — config store, single-flight
/// CreateAsync, the scheduler (injectable clock), retention, exclusions, manifest reconciliation,
/// and a valid ustar archive every time.</summary>
public class BackupServiceTests
{
    private sealed class TempDataDir : IDisposable
    {
        public string Path { get; }
        public TempDataDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"idnet-backups-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch { } }
    }

    private static void SeedDataDir(string dir)
    {
        File.WriteAllText(Path.Combine(dir, "networks.json"), """{"networks":[{"id":"default","name":"Default","subnet":"100.64.0.0/16"}]}""");
        File.WriteAllText(Path.Combine(dir, "clients.json"), """{"clients":[]}""");
        Directory.CreateDirectory(Path.Combine(dir, "updates"));
        File.WriteAllText(Path.Combine(dir, "updates", "u-1a2b3c_idnet-desktop"), "artifact-bytes");
    }

    /// <summary>Minimal in-test tar reader (header + data walk) — no system dependency for the unit level;
    /// the system-`tar` interop is covered by TarGzTests.</summary>
    private static Dictionary<string, byte[]> ExtractTar(byte[] tar)
    {
        var outMap = new Dictionary<string, byte[]>();
        for (int off = 0; off + 512 <= tar.Length;)
        {
            if (tar[off] == 0)
            {
                break; // end block
            }

            string Field(int o, int n) => Encoding.ASCII.GetString(tar, off + o, n).TrimEnd('\0', ' ');
            var size = Convert.ToInt64(Field(124, 11), 8);
            var name = Field(0, 100);
            var prefix = Field(345, 155);
            if (prefix.Length > 0)
            {
                name = prefix + "/" + name;
            }

            if (tar[off + 156] == (byte)'0' && size > 0)
            {
                var data = new byte[size];
                Array.Copy(tar, off + 512, data, 0, (int)size);
                outMap[name] = data;
            }
            off += 512 + (int)((size + 511) / 512 * 512);
        }
        return outMap;
    }

    private static byte[] ReadArchive(BackupService svc, BackupInfo info)
        => TarGz.ReadGz(File.OpenRead(Path.Combine(svc.BackupDirectory, info.FileName)));

    // ---- create ------------------------------------------------------------------------------

    [Fact]
    public async Task Create_Produces_A_Entry_A_Valid_Archive_And_A_Manifest_Row()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var svc = new BackupService(td.Path);

        var info = await svc.CreateAsync();
        Assert.StartsWith(BackupService.DefaultFileNamePrefix, info.FileName);
        Assert.EndsWith(".tar.gz", info.FileName);
        Assert.True(File.Exists(Path.Combine(svc.BackupDirectory, info.FileName)));
        Assert.True(info.SizeBytes > 0);

        // the recorded SHA-256 is the archive's actual hash
        var bytes = await File.ReadAllBytesAsync(Path.Combine(svc.BackupDirectory, info.FileName));
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        Assert.Equal(sha, info.Sha256);

        // the archive is a valid tar with the data dir's content (updates/ included, recursively)
        var files = ExtractTar(ReadArchive(svc, info));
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

    [Fact]
    public async Task Create_Excludes_The_Backup_Dir_And_Tmp_Files()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        File.WriteAllText(Path.Combine(td.Path, "stray.tmp"), "not part of any store");
        File.WriteAllText(Path.Combine(td.Path, "updates", "u-x.tmp"), "half-written artifact");
        var svc = new BackupService(td.Path);
        var first = await svc.CreateAsync(); // puts a real archive into the backup dir
        var second = await svc.CreateAsync(); // a later run must not back up the earlier archives

        var files = ExtractTar(ReadArchive(svc, second));
        Assert.False(files.Keys.Any(k => k.EndsWith(".tmp")), $"stray .tmp files leaked into the archive: {string.Join(", ", files.Keys)}");
        Assert.False(files.Keys.Any(k => k.StartsWith("backups/")), "the backup dir must not back up itself");
        Assert.False(files.Keys.Select(Path.GetFileName).Contains(first.FileName), "an earlier archive must not be re-archived");
    }

    [Fact]
    public async Task Create_Excludes_Root_Security_Json_But_Archives_Neighbors()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        File.WriteAllText(Path.Combine(td.Path, "security.json"), """{"totpSecret":"JBSWY3DPEHPK3PXP","enabled":true}""");
        Directory.CreateDirectory(Path.Combine(td.Path, "sub"));
        File.WriteAllText(Path.Combine(td.Path, "sub", "security.json"), "unrelated nested file of that name");
        var svc = new BackupService(td.Path);

        // audit finding #4: the root security.json carries the base32 TOTP secret — a downloadable
        // archive containing it would be a full 2FA bypass, so it is never archived (restore comes
        // up 2FA-off; re-enroll via UI or --web-totp-reset)
        var info = await svc.CreateAsync();
        var files = ExtractTar(ReadArchive(svc, info));
        Assert.False(files.ContainsKey("security.json"), $"root security.json leaked into the archive: {string.Join(", ", files.Keys)}");

        // neighboring data-dir files are still archived as before
        Assert.True(files.ContainsKey("networks.json"), "neighbors must still be archived");
        Assert.True(files.ContainsKey("clients.json"), "neighbors must still be archived");
        Assert.True(files.ContainsKey("backups.json"), "the manifest itself is part of the snapshot");

        // only the exact data-dir-root entry is skipped; nested same-named files are not ours and stay in
        Assert.Equal("unrelated nested file of that name", Encoding.UTF8.GetString(files["sub/security.json"]));
    }

    [Fact]
    public async Task Create_Excludes_Root_Tls_Dir_But_Archives_Nested_Decoy()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        Directory.CreateDirectory(Path.Combine(td.Path, "tls"));
        File.WriteAllText(Path.Combine(td.Path, "tls", "account.key"), "acme-account-private-key");
        File.WriteAllText(Path.Combine(td.Path, "tls", "cert.pem"), "private-key-leaf-and-chain");
        Directory.CreateDirectory(Path.Combine(td.Path, "sub", "tls"));
        File.WriteAllText(Path.Combine(td.Path, "sub", "tls", "note.txt"), "unrelated nested dir of that name");
        var svc = new BackupService(td.Path);

        // The removed built-in TLS feature (#252) left its keys in <data>/tls/: the ACME account key and the
        // certificate's private key. The exclusion stays so stale private keys never ride a downloadable, restorable
        // archive — importing another host's ACME account key would be a hijack, not a restore — and the directory
        // itself stays untouched on disk (the operator may delete it or reuse the PEM pair behind a proxy).
        var info = await svc.CreateAsync();
        var raw = ReadArchive(svc, info);
        var files = ExtractTar(raw);
        Assert.False(files.Keys.Any(k => k.StartsWith("tls/", StringComparison.Ordinal)),
            $"the tls/ subtree leaked into the archive: {string.Join(", ", files.Keys)}");
        Assert.DoesNotContain("account.key", Encoding.UTF8.GetString(raw)); // no entry name survives under any other spelling either

        // the key material is gone, the rest of the data dir is archived exactly as before
        Assert.True(files.ContainsKey("networks.json"), "neighbors must still be archived");
        Assert.True(files.ContainsKey("clients.json"), "neighbors must still be archived");

        // only the data-dir-root tls/ dir is skipped; a nested dir of that name is not ours and stays in
        Assert.Equal("unrelated nested dir of that name", Encoding.UTF8.GetString(files["sub/tls/note.txt"]));
    }

    [Fact]
    public async Task Create_Excludes_Root_Bundle_Extract_Dir_But_Archives_Nested_Decoy()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        Directory.CreateDirectory(Path.Combine(td.Path, "bundle-extract", "nested"));
        File.WriteAllText(Path.Combine(td.Path, "bundle-extract", "p000-IdNet.Server"), "extracted-single-file-payload-bytes");
        File.WriteAllText(Path.Combine(td.Path, "bundle-extract", "nested", "p001-assembly"), "deeper-payload-bytes");
        Directory.CreateDirectory(Path.Combine(td.Path, "sub", "bundle-extract"));
        File.WriteAllText(Path.Combine(td.Path, "sub", "bundle-extract", "note.txt"), "unrelated nested dir of that name");
        var svc = new BackupService(td.Path);

        // #248: the unit points DOTNET_BUNDLE_EXTRACT_BASE_DIR at <data>/bundle-extract, where the single-file host
        // extracts its whole ~100-150 MB payload. The tree is a regenerable cache — never a credential — and archiving
        // it on every run turned keep archives into multi-GB files and disk self-DoS on small hosts, so it never rides one.
        var info = await svc.CreateAsync();
        var raw = ReadArchive(svc, info);
        var files = ExtractTar(raw);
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
        using var restored = new TempDataDir();
        foreach (var (name, data) in files)
        {
            var target = Path.Combine(restored.Path, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, data);
        }
        foreach (var name in new[] { "networks.json", "clients.json", "updates/u-1a2b3c_idnet-desktop", "sub/bundle-extract/note.txt" })
        {
            Assert.True(File.Exists(Path.Combine(restored.Path, name)), $"restored data dir lost {name}");
        }

        Assert.False(Directory.Exists(Path.Combine(restored.Path, "bundle-extract")), "the runtime re-creates the extract cache on start");
    }

    [Fact]
    public async Task Create_Excludes_Root_IdNet_Db_Files_But_Archives_Nested_Decoy()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        File.WriteAllText(Path.Combine(td.Path, "idnet.db"), "sqlite-main-db-bytes");
        File.WriteAllText(Path.Combine(td.Path, "idnet.db-wal"), "live-wal-bytes");
        File.WriteAllText(Path.Combine(td.Path, "idnet.db-shm"), "shm-header-bytes");
        Directory.CreateDirectory(Path.Combine(td.Path, "sub"));
        File.WriteAllText(Path.Combine(td.Path, "sub", "idnet.db"), "unrelated nested file of that name");
        var svc = new BackupService(td.Path);

        // a live WAL SQLite database cannot be archived consistently, and logs/metrics are not
        // credentials — the three root idnet.db* files are never archived (a restore comes up with
        // empty logs/metrics)
        var info = await svc.CreateAsync();
        var files = ExtractTar(ReadArchive(svc, info));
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

    [Fact]
    public async Task Server_Key_Is_Archived_And_A_Restore_Brings_Back_The_Same_Key()
    {
        // plan per-client-keys #17: <data>/server-key.json is the session handshake's server static — every issued
        // config pins its public half, so a backup that lost it would force reissuing every config on restore.
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var original = ServerKeyStore.LoadOrMint(Path.Combine(td.Path, ServerKeyStore.FileName), out _);
        var onDisk = File.ReadAllBytes(Path.Combine(td.Path, ServerKeyStore.FileName));
        var svc = new BackupService(td.Path);

        var info = await svc.CreateAsync();
        var files = ExtractTar(ReadArchive(svc, info));
        Assert.True(files.ContainsKey(ServerKeyStore.FileName), $"server-key.json missing from the archive: {string.Join(", ", files.Keys)}");
        Assert.Equal(onDisk, files[ServerKeyStore.FileName]);

        // restore = unpack the archive into an empty data dir; the next boot must LOAD the same key, not mint one
        using var restored = new TempDataDir();
        foreach (var (name, data) in files)
        {
            var target = Path.Combine(restored.Path, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, data);
        }
        var reloaded = ServerKeyStore.LoadOrMint(Path.Combine(restored.Path, ServerKeyStore.FileName), out var minted);
        Assert.False(minted, "a restored data dir must reuse the backed-up server key");
        Assert.Equal(original.Private, reloaded.Private);
        Assert.Equal(original.Public, reloaded.Public);
    }

    [Fact]
    public async Task Custom_Directory_Outside_The_Data_Dir_Is_Honored()
    {
        using var td = new TempDataDir();
        using var other = new TempDataDir();
        SeedDataDir(td.Path);
        var svc = new BackupService(td.Path);
        var cfg = svc.UpdateConfig(directory: other.Path);
        Assert.Equal(other.Path, cfg.Directory);
        Assert.Equal(other.Path, svc.BackupDirectory);

        var info = await svc.CreateAsync();
        Assert.True(File.Exists(Path.Combine(other.Path, info.FileName)));
        Assert.False(Directory.Exists(Path.Combine(td.Path, "backups")));
    }

    // ---- retention ----------------------------------------------------------------------------

    [Fact]
    public async Task Retention_Trimmes_The_Oldest_Beyond_Keep()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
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
        Assert.False(File.Exists(Path.Combine(slow.BackupDirectory, names[0])));
        Assert.False(File.Exists(Path.Combine(slow.BackupDirectory, names[1])));
    }

    // ---- manifest reconciliation / delete ------------------------------------------------------

    [Fact]
    public async Task Manifest_Reconciles_With_The_Directory_On_Load()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var svc = new BackupService(td.Path);
        var info = await svc.CreateAsync();
        Assert.Single(svc.List());

        File.Delete(Path.Combine(svc.BackupDirectory, info.FileName)); // an operator deleted it by hand
        var reloaded = new BackupService(td.Path);
        Assert.Empty(reloaded.List()); // the row dropped out of the manifest
        var manifest = File.ReadAllText(Path.Combine(td.Path, "backups.json"));
        Assert.DoesNotContain(info.FileName, manifest);
    }

    [Fact]
    public async Task Delete_Only_Exact_Manifest_Entries()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var svc = new BackupService(td.Path);
        var info = await svc.CreateAsync();

        Assert.True(svc.Delete(info.FileName));
        Assert.False(File.Exists(Path.Combine(svc.BackupDirectory, info.FileName)));
        Assert.Empty(svc.List());
        Assert.False(svc.Delete(info.FileName), "a deleted entry is unknown now");
        Assert.False(svc.Delete("../networks.json"), "no traversal through the manifest");
        Assert.False(svc.Delete("backups/elsewhere.tar.gz"));
        Assert.False(svc.Delete("nope.tar.gz"));
        // the data dir itself is untouched by a manifest delete
        Assert.True(File.Exists(Path.Combine(td.Path, "networks.json")));
    }

    // ---- config ------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, 0, null)]
    [InlineData(null, 8761, null)]
    [InlineData(null, null, 0)]
    [InlineData(null, null, 101)]
    public async Task Config_Validation_Bounds(bool? enabled, int? interval, int? keep)
    {
        using var td = new TempDataDir();
        var svc = new BackupService(td.Path);
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await Task.Run(() => svc.UpdateConfig(enabled, interval, keep)));
    }

    [Fact]
    public async Task Config_Validation_Rejects_Relative_Directory()
    {
        using var td = new TempDataDir();
        var svc = new BackupService(td.Path);
        Assert.Throws<ArgumentException>(() => svc.UpdateConfig(directory: "relative/backups"));
    }

    [Fact]
    public void Config_Rejects_A_Directory_Overlapping_The_Data_Dir_And_Leaves_The_File_Alone()
    {
        // spec #315: the operator types a backup dir that would empty every archive (the data dir or a parent). Spec #461
        // removed the downloads dir and its rule with the server's release hosting.
        using var td = new TempDataDir();
        var svc = new BackupService(td.Path);
        var manifest = Path.Combine(td.Path, "backups.json");
        var before = File.ReadAllBytes(manifest);

        foreach (var bad in new[] { td.Path, Path.GetDirectoryName(td.Path)! })
        {
            var e = Assert.Throws<ArgumentException>(() => svc.UpdateConfig(enabled: false, directory: bad));
            Assert.Contains("'directory' rejected", e.Message);
            Assert.Equal(before, File.ReadAllBytes(manifest)); // nothing applied — not even the enabled flag riding along
            Assert.True(svc.Config.Enabled);
        }

        // a dir inside the data dir stays allowed (the default <data>/backups is one)
        var inside = Path.Combine(td.Path, "mybackups");
        Assert.Equal(inside, svc.UpdateConfig(directory: inside).Directory);
    }

    [Fact]
    public async Task Create_With_A_Persisted_Data_Dir_As_Backup_Dir_Fails_Before_Writing_Anything()
    {
        // a backups.json written before the rules existed points the backup dir at the data dir itself
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        File.WriteAllText(Path.Combine(td.Path, "backups.json"),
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

    [Fact]
    public async Task Config_Persists_And_Reloads()
    {
        using var td = new TempDataDir();
        var svc = new BackupService(td.Path);
        var cfg = svc.UpdateConfig(enabled: false, intervalHours: 6, keep: 3);
        Assert.Equal((false, 6, 3), (cfg.Enabled, cfg.IntervalHours, cfg.Keep));
        var reloaded = new BackupService(td.Path);
        Assert.Equal((false, 6, 3), (reloaded.Config.Enabled, reloaded.Config.IntervalHours, reloaded.Config.Keep));
    }

    // ---- single-flight -----------------------------------------------------------------------

    [Fact]
    public async Task CreateAsync_While_A_Run_Is_In_Flight_Throws()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        // a large incompressible update artifact makes the run take long enough to observe the in-flight state
        var big = Path.Combine(td.Path, "updates", "u-big_idnet-desktop");
        var data = new byte[1536 * 1024 * 1024];
        Random.Shared.NextBytes(data); // random = incompressible, so the archive stays ~1.5 GB
        await File.WriteAllBytesAsync(big, data);

        var svc = new BackupService(td.Path);
        var run = svc.CreateAsync();
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!svc.Running && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(svc.Running, "the run should still be in flight with a 1.5 GB artifact");

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.CreateAsync());

        var info = await run;
        Assert.True(info.SizeBytes > 1500 * 1024 * 1024, $"archive {info.SizeBytes} bytes");
    }

    [Fact]
    public async Task Log_Levels_Created_Is_Info_And_A_Failed_Run_Is_Error()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var lines = new List<(LogLevel Level, string Message)>();

        var ok = new BackupService(td.Path, log: (l, m) => lines.Add((l, m)));
        var info = await ok.CreateAsync();
        Assert.Contains(lines, e => e.Level == LogLevel.Info && e.Message == $"[backup] created {info.FileName} ({info.SizeBytes} bytes)"); // lifecycle → Info

        lines.Clear();
        var failing = new FailingBackupService(td.Path, (l, m) => lines.Add((l, m)));
        await Assert.ThrowsAsync<IOException>(() => failing.CreateAsync());
        var (level, message) = Assert.Single(lines);
        Assert.Equal(LogLevel.Error, level); // the backup did not happen and will not heal by itself → Error
        Assert.Equal("[backup] backup failed: simulated disk full", message);
    }

    /// <summary>A run that always fails — pins the failure path's log level without filling a real disk.</summary>
    private sealed class FailingBackupService(string dataDir, Action<LogLevel, string> log) : BackupService(dataDir, log)
    {
        protected override Task<BackupInfo> CreateCoreAsync(CancellationToken ct) => Task.FromException<BackupInfo>(new IOException("simulated disk full"));
    }

    // ---- scheduler ---------------------------------------------------------------------------

    [Fact]
    public async Task Scheduler_Runs_Only_When_Enabled_And_Then_At_The_Interval()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var t = new DateTime(2026, 9, 23, 0, 0, 0, DateTimeKind.Utc);
        var clock = () => new DateTimeOffset(t, TimeSpan.Zero);
        // the fake delay "passes" the requested time by advancing the fake clock
        // (clamped far from the DateTime overflow the idle spin would otherwise reach).
        // It must yield to the thread pool: an already-completed task would let RunAsync's
        // while-loop spin synchronously on the caller's thread and never return. And it must
        // cost some real time: a zero-cost interval wait would let the loop race through dozens
        // of 24 h boundaries before the test observes it, and retention would trim the very
        // archives the assertions read.
        var delay = async (TimeSpan span, CancellationToken ct) =>
        {
            t = t.Add(span);
            if (t.Year > 3000)
            {
                t = new DateTime(3000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        };
        var svc = new BackupService(td.Path, clock: clock, delay: delay);
        svc.UpdateConfig(intervalHours: 24, keep: 10);
        svc.UpdateConfig(enabled: false); // start disabled

        using var cts = new CancellationTokenSource();
        var loop = svc.RunAsync(cts.Token);
        try
        {
            // while disabled: the loop only idles — let it spin (fake time races ahead) and check nothing was made
            var idleDeadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < idleDeadline)
            {
                await Task.Delay(10);
            }

            Assert.Empty(svc.List());

            var atEnable = t;
            svc.UpdateConfig(enabled: true);
            // enabled + no archives yet = due at the very next loop pass (a fresh install backs up
            // immediately). The loop then races through the 24 h boundaries in fake time, so wait for
            // two archives and stop the loop to freeze the state before reading it.
            await WaitUntilAsync(() => svc.List().Count >= 2, TimeSpan.FromSeconds(15));
            cts.Cancel();
            try { await loop; } catch (OperationCanceledException) { }

            // the first archive was made right after the enable — inside one interval, not at a later
            // boundary — and the second is exactly the interval later
            var listed = svc.List(); // newest first
            var b1 = listed[^1];
            var b2 = listed[^2];
            Assert.InRange(b1.CreatedAtUtc, atEnable, atEnable.AddHours(1));
            Assert.Equal(TimeSpan.FromHours(24), b2.CreatedAtUtc - b1.CreatedAtUtc);
        }
        finally
        {
            cts.Cancel();
            try { await loop; } catch (OperationCanceledException) { }
        }
    }

    /// <summary>A service whose runs fail while <see cref="FailuresLeft"/> lasts — the backoff seam (spec #278);
    /// once they run out the real <c>CreateCoreAsync</c> runs and fills archives.</summary>
    private sealed class FlakyBackupService(string dataDir, Func<DateTimeOffset> clock, Func<TimeSpan, CancellationToken, Task> delay)
        : BackupService(dataDir, clock: clock, delay: delay)
    {
        public volatile int FailuresLeft = int.MaxValue;
        protected override Task<BackupInfo> CreateCoreAsync(CancellationToken ct)
        {
            if (FailuresLeft > 0)
            {
                FailuresLeft--; // consumed by this attempt — once the budget runs out, the real run fills archives
                return Task.FromException<BackupInfo>(new IOException("simulated disk full"));
            }

            return base.CreateCoreAsync(ct);
        }
    }

    [Fact]
    public async Task Scheduler_BacksOff_Failed_Runs_Instead_Of_Hot_Looping()
    {
        // Before spec #278: with no archive ever made, NextRunLocked returned `now` — every pass was due with
        // wait zero, and a failing CreateAsync looped hot: full data-dir walks, two log lines, one SSE event each.
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var t = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
        var clock = () => new DateTimeOffset(t, TimeSpan.Zero);
        var waits = new List<TimeSpan>();
        var svc = new FlakyBackupService(td.Path, clock, (span, ct) =>
        {
            lock (waits) { waits.Add(span); }
            t = t.Add(span); // the fake clock keeps pace with the waits, exactly like the interval test above
            return Task.Delay(10, ct);
        });
        svc.UpdateConfig(intervalHours: 24, keep: 10); // enabled by default — a fresh install is due at once

        using var cts = new CancellationTokenSource();
        var loop = svc.RunAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => { lock (waits) { return waits.Count(w => w > TimeSpan.Zero) >= 13; } }, TimeSpan.FromSeconds(20));
            lock (waits)
            {
                Assert.Equal(TimeSpan.Zero, waits[0]); // the fresh-install first attempt is untouched
                // The recorded stream alternates: a zero wait on each due pass (the attempt itself), the backoff
                // in between. Two consecutive zeros would be the old hot loop — the sequence pins both shapes.
                for (var i = 1; i < waits.Count; i++)
                {
                    Assert.False(waits[i] == TimeSpan.Zero && waits[i - 1] == TimeSpan.Zero, "two due passes in a row — hot loop");
                }
                var nz = waits.Where(w => w > TimeSpan.Zero).ToList();
                for (var k = 0; k <= 10; k++)
                {
                    Assert.Equal(TimeSpan.FromSeconds(60L << k), nz[k]); // doubles from the 60 s floor …
                }
                Assert.Equal(TimeSpan.FromHours(24), nz[11]); // … and is capped at the interval, never longer
                Assert.Equal(TimeSpan.FromHours(24), nz[12]);
            }
            Assert.Empty(svc.List()); // nothing succeeded: the loop is paced by the backoff, not by a schedule entry
        }
        finally
        {
            cts.Cancel();
            try { await loop; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task Scheduler_Resumes_The_Plain_Schedule_After_The_First_Success()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var t = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
        var clock = () => new DateTimeOffset(t, TimeSpan.Zero);
        var waits = new List<TimeSpan>();
        var svc = new FlakyBackupService(td.Path, clock, (span, ct) =>
        {
            lock (waits) { waits.Add(span); }
            t = t.Add(span);
            return Task.Delay(10, ct);
        });
        svc.UpdateConfig(intervalHours: 1, keep: 5);
        svc.FailuresLeft = 3; // attempts 1..3 fail, the 4th runs the real archive

        using var cts = new CancellationTokenSource();
        var loop = svc.RunAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => { lock (waits) { return waits.Count >= 7; } }, TimeSpan.FromSeconds(15));
            lock (waits)
            {
                Assert.Equal(TimeSpan.FromSeconds(60), waits[1]); // the backoff is live while the list stays empty …
                Assert.Equal(TimeSpan.FromSeconds(120), waits[3]);
                Assert.Equal(TimeSpan.FromSeconds(240), waits[5]); // the 4th due attempt (waits[6]) runs the real archive
            }

            await WaitUntilAsync(() => svc.List().Count >= 1, TimeSpan.FromSeconds(15)); // it completed — failures cleared (the fake clock may race past the next interval, so >= not ==)
            await WaitUntilAsync(() => { lock (waits) { return waits.Count >= 8; } }, TimeSpan.FromSeconds(15));
            lock (waits)
            {
                Assert.Equal(TimeSpan.FromHours(1), waits[7]); // the plain interval schedule resumes at once
            }
        }
        finally
        {
            cts.Cancel();
            try { await loop; } catch (OperationCanceledException) { }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> cond, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!cond())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("the scheduler condition was not met in time");
            }

            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Archive_And_Manifest_Are_Born_0600_And_The_Part_Stream_Is_Created_Tight()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var svc = new BackupService(td.Path);
        var info = await svc.CreateAsync();

        if (!OperatingSystem.IsWindows())
        {
            // #211: a rename preserves the creation mode, so the final 0600 proves the .part was born 0600 — the archive
            // carries web-token/server-key.json and must never sit at umask mode during or after the build.
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(td.Path, "backups", info.FileName)));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(td.Path, "backups.json")));
        }

        // The creation options themselves (#211): the .part FileStream is created 0600 via UnixCreateMode under the
        // !IsWindows() guard — Android included — instead of being chmod'd after the archive completed.
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, BackupService.PartStreamOptions().UnixCreateMode);
        }
    }

    // ---- #277: mode fidelity — the archive records what the data dir actually holds ------------------------------

    /// <summary>The mode field of one member from the raw ustar headers (the <see cref="ExtractTar"/> walk, mode instead of data).</summary>
    private static string? ModeFieldOf(byte[] tar, string name)
    {
        for (int off = 0; off + 512 <= tar.Length;)
        {
            if (tar[off] == 0)
            {
                break;
            }

            string Field(int o, int n) => Encoding.ASCII.GetString(tar, off + o, n).TrimEnd('\0', ' ');
            var size = Convert.ToInt64(Field(124, 11), 8);
            if (Field(0, 100) == name)
            {
                return Field(100, 6);
            }

            off += 512 + (int)((size + 511) / 512 * 512);
        }

        return null;
    }

    [Fact]
    public async Task The_Archive_Carries_The_Real_Modes_A_0600_Secret_Stays_0600()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        if (OperatingSystem.IsWindows())
        {
            return; // modes do not exist there; the writer emits the historic defaults
        }

        var secret = Path.Combine(td.Path, "server-key.json");
        File.WriteAllText(secret, """{"privateHex":"00","publicHex":"00"}""");
        File.SetUnixFileMode(secret, UnixFileMode.UserRead | UnixFileMode.UserWrite); // BORN 0600 — the secret rule
        File.SetUnixFileMode(Path.Combine(td.Path, "networks.json"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var updates = Path.Combine(td.Path, "updates");
        File.SetUnixFileMode(updates, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute); // an off-default 0750 dir

        var svc = new BackupService(td.Path);
        var info = await svc.CreateAsync();
        var tar = TarGz.ReadGz(File.OpenRead(Path.Combine(svc.BackupDirectory, info.FileName)));

        Assert.Equal("000600", ModeFieldOf(tar, "server-key.json")); // #277: never rewritten back to the fixed 0644
        Assert.Equal("000644", ModeFieldOf(tar, "networks.json"));   // a real 0644 keeps its own bits
        Assert.Equal("000750", ModeFieldOf(tar, "updates/"));        // the real directory mode, not a fixed default
    }

    // ---- #412: quarantine, re-index, directory availability --------------------------------------------------------

    /// <summary>A manifest with the given directory + three indexed rows whose archives are nowhere on disk — the
    /// state a missing/unmounted backup disk leaves behind.</summary>
    private static void WriteIndexedManifest(string dataDir, string directory, params string[] fileNames)
    {
        var rows = string.Join(",", fileNames.Select((n, i) =>
            $$"""{"fileName":{{System.Text.Json.JsonSerializer.Serialize(n)}},"createdAtUtc":"2026-12-0{{i + 1}}T03:00:00Z","sizeBytes":100,"sha256":"{{new string('a', 64)}}"}"""));
        File.WriteAllText(Path.Combine(dataDir, "backups.json"),
            $$"""{"enabled":true,"intervalHours":24,"keep":14,"directory":{{System.Text.Json.JsonSerializer.Serialize(directory)}},"entries":[{{rows}}]}""");
    }

    [Fact]
    public void A_corrupt_manifest_is_quarantined_and_the_archives_re_indexed()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var backupsDir = Path.Combine(td.Path, "backups");
        Directory.CreateDirectory(backupsDir);
        var names = new[] { "idnet-backup-2026.12.01-030000.tar.gz", "idnet-backup-2026.12.02-030000.tar.gz" };
        for (int i = 0; i < names.Length; i++)
        {
            File.WriteAllText(Path.Combine(backupsDir, names[i]), $"archive-bytes-{i}");
        }

        var corrupt = "{ not json at all";
        var manifest = Path.Combine(td.Path, "backups.json");
        File.WriteAllText(manifest, corrupt);

        var warns = new List<string>();
        var svc = new BackupService(td.Path, (level, message) => { if (level == LogLevel.Warn) { warns.Add(message); } }); // no exception escapes the constructor

        // the old bytes survive in the quarantine copy, and the manifest itself is the fresh default one
        Assert.Equal(corrupt, File.ReadAllText(Path.Combine(td.Path, "backups.json.corrupt")));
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
            var bytes = File.ReadAllBytes(Path.Combine(backupsDir, row.FileName));
            Assert.Equal(bytes.Length, row.SizeBytes);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), row.Sha256);
        }

        // one Warn names the quarantine and the re-index count
        var warn = Assert.Single(warns, w => w.Contains("backups.json") && w.Contains("corrupt"));
        Assert.Contains("2 archive(s) re-indexed", warn);
    }

    [Theory]
    [InlineData("""{"enabled":true,"intervalHours":24,"keep":14,"directory":"","entries":null}""")]
    [InlineData("""{"enabled":true,"intervalHours":24,"keep":14,"directory":"","entries":[null]}""")]
    [InlineData("""{"enabled":true,"intervalHours":24,"keep":14,"directory":"","entries":[{"fileName":null,"createdAtUtc":"2026-12-01T03:00:00Z","sizeBytes":100,"sha256":"aaaa"}]}""")]
    public async Task Degenerate_manifest_entries_drop_cleanly_and_the_service_stays_usable(string manifest)
    {
        // #412: a hand-edited manifest may carry "entries": null, null elements or a row with a null fileName —
        // the load drops them instead of crash-looping the boot (AddRange on a null list, a deref of a null
        // element, a Path.Combine on a null fileName at the first reconcile/adopt).
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        File.WriteAllText(Path.Combine(td.Path, "backups.json"), manifest);

        var svc = new BackupService(td.Path); // no exception escapes the constructor
        Assert.Empty(svc.List());

        var info = await svc.CreateAsync(); // the service is usable: a run lands and lists …
        Assert.Equal(info.FileName, Assert.Single(svc.List()).FileName);
        var reloaded = new BackupService(td.Path); // … and the persisted manifest is clean — no null row rides along
        Assert.Equal(info.FileName, Assert.Single(reloaded.List()).FileName);
    }

    [Fact]
    public void Out_of_range_values_fall_back_to_defaults()
    {
        // #412: an out-of-range keep/intervalHours resets to its default with one Warn — the old
        // InvalidDataException took the server down at every boot (AC: "keep": 0 → keep 14, one Warn, no exception)
        using var td = new TempDataDir();
        File.WriteAllText(Path.Combine(td.Path, "backups.json"),
            """{"enabled":true,"intervalHours":24,"keep":0,"directory":"","entries":[]}""");
        var warns = new List<string>();
        var svc = new BackupService(td.Path, (level, message) => { if (level == LogLevel.Warn) { warns.Add(message); } });

        Assert.Equal(14, svc.Config.Keep);
        Assert.Equal(24, svc.Config.IntervalHours);
        var warn = Assert.Single(warns);
        Assert.Contains("keep 0 out of range", warn);
        Assert.Contains("default 14 in effect", warn);

        // the same for an out-of-range intervalHours, on a fresh data dir
        using var td2 = new TempDataDir();
        File.WriteAllText(Path.Combine(td2.Path, "backups.json"),
            """{"enabled":true,"intervalHours":8761,"keep":14,"directory":"","entries":[]}""");
        var warns2 = new List<string>();
        var svc2 = new BackupService(td2.Path, (level, message) => { if (level == LogLevel.Warn) { warns2.Add(message); } });

        Assert.Equal(24, svc2.Config.IntervalHours);
        var warn2 = Assert.Single(warns2);
        Assert.Contains("intervalHours 8761 out of range", warn2);
        Assert.Contains("default 24 in effect", warn2);
    }

    [Fact]
    public async Task A_missing_configured_directory_is_not_created_and_keeps_its_index()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var missing = Path.Combine(Path.GetTempPath(), $"idnet-bk-missing-{Guid.NewGuid():N}"); // never created by anyone
        WriteIndexedManifest(td.Path, missing,
            "idnet-backup-2026.12.01-030000.tar.gz", "idnet-backup-2026.12.02-030000.tar.gz", "idnet-backup-2026.12.03-030000.tar.gz");

        var svc = new BackupService(td.Path); // the load survives the missing dir — no exception, no creation

        Assert.False(Directory.Exists(missing), "the configured dir must not be created — not by the load, not by anything");
        var manifest = File.ReadAllText(Path.Combine(td.Path, "backups.json"));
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
        Assert.False(Directory.Exists(Path.Combine(td.Path, "backups")), "the default dir is not created either — the configured one rules");
        Assert.Empty(Directory.EnumerateFiles(td.Path, "*.tar.gz*", SearchOption.AllDirectories)); // no archive, no .part, anywhere
    }

    [Fact]
    public async Task An_unmarked_directory_without_the_indexed_archives_keeps_its_index()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        using var mount = new TempDataDir(); // the "unmounted mount point": exists, no marker, holds none of the archives
        WriteIndexedManifest(td.Path, mount.Path,
            "idnet-backup-2026.12.01-030000.tar.gz", "idnet-backup-2026.12.02-030000.tar.gz", "idnet-backup-2026.12.03-030000.tar.gz");

        var svc = new BackupService(td.Path);

        // the load did NOT adopt the dir (no marker is written for a dir without any indexed archive) …
        Assert.False(File.Exists(Path.Combine(mount.Path, ".idnet-backup-dir")));
        // … the index survives, the problem text says what is wrong, and nothing is written
        Assert.NotNull(svc.DirectoryProblem);
        Assert.Contains(mount.Path, svc.DirectoryProblem);
        Assert.Contains("is missing the .idnet-backup-dir marker", svc.DirectoryProblem); // the text names the missing marker, not a claim that the archives are absent (a read-only mount can hold them)
        Assert.Contains("the 3 indexed archive", svc.DirectoryProblem);
        var manifest = File.ReadAllText(Path.Combine(td.Path, "backups.json"));
        Assert.Contains("idnet-backup-2026.12.01-030000.tar.gz", manifest);
        Assert.Contains("idnet-backup-2026.12.02-030000.tar.gz", manifest);
        Assert.Contains("idnet-backup-2026.12.03-030000.tar.gz", manifest);
        Assert.Empty(svc.List());
        Assert.Empty(Directory.EnumerateFiles(mount.Path, "*", SearchOption.AllDirectories));
        await Assert.ThrowsAsync<BackupDirectoryRejectedException>(() => svc.CreateAsync());

        // the disk is back: marker + the indexed archives present — the next List shows them, problem is null
        File.WriteAllText(Path.Combine(mount.Path, ".idnet-backup-dir"), "back");
        foreach (var name in new[] { "idnet-backup-2026.12.01-030000.tar.gz", "idnet-backup-2026.12.02-030000.tar.gz", "idnet-backup-2026.12.03-030000.tar.gz" })
        {
            File.WriteAllText(Path.Combine(mount.Path, name), $"restored-{name}");
        }

        Assert.Null(svc.DirectoryProblem);
        var listed = svc.List();
        Assert.Equal(3, listed.Count);
        Assert.Equal(
            ["idnet-backup-2026.12.03-030000.tar.gz", "idnet-backup-2026.12.02-030000.tar.gz", "idnet-backup-2026.12.01-030000.tar.gz"],
            listed.Select(b => b.FileName)); // newest first, as List() orders them
    }

    [Fact]
    public void An_unmarked_directory_holding_an_indexed_archive_is_adopted_at_load()
    {
        // #412 upgrade rule, the write direction the skip test above leaves open: a pre-marker configured dir that
        // already holds an indexed archive is adopted at load — the marker is written, the dir reads available and
        // the archive lists, with no operator action.
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        using var preMarker = new TempDataDir(); // the real disk before the marker existed: no marker, holds the indexed archive
        var name = "idnet-backup-2026.12.01-030000.tar.gz";
        File.WriteAllText(Path.Combine(preMarker.Path, name), "archive-bytes");
        WriteIndexedManifest(td.Path, preMarker.Path, name);

        var svc = new BackupService(td.Path); // the load writes the marker (AdoptDirectoryLocked)

        Assert.True(File.Exists(Path.Combine(preMarker.Path, ".idnet-backup-dir")), "the pre-marker dir is adopted with a marker at load");
        Assert.Null(svc.DirectoryProblem);
        var row = Assert.Single(svc.List());
        Assert.Equal(name, row.FileName);
    }

    [Fact]
    public async Task Unlisted_archives_are_adopted_on_load()
    {
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var svc = new BackupService(td.Path);
        await svc.CreateAsync(); // one indexed archive …

        // … and one that exists but is not indexed — what a restore of an older backups.json brings back
        var unlisted = Path.Combine(svc.BackupDirectory, "idnet-backup-2026.11.30-030000.tar.gz");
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

    [Fact]
    public async Task CreateNow_Records_The_Archive_Once_Even_When_The_Index_Already_Lists_The_Name()
    {
        // #412 follow-up (R3-F3): the add site drops an existing same-FileName row first — the state a reconcile
        // that raced the run leaves behind (a directory re-save mid-run adopted the just-renamed archive before
        // CreateNow recorded it) must never become a duplicate row: double listing, retention deleting the shared
        // file under a second row, Delete removing only one. A stale row whose archive the operator deleted, with
        // the run re-picking the very name, is the same add-site state without racing the private rename→record
        // window (CreateNow is not hookable from a test subclass).
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var t = new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc);
        var svc = new BackupService(td.Path, clock: () => new DateTimeOffset(t, TimeSpan.Zero));
        var first = await svc.CreateAsync();
        Assert.Equal("idnet-backup-2026.12.01-030000.tar.gz", first.FileName);

        File.Delete(Path.Combine(svc.BackupDirectory, first.FileName)); // the operator deleted the archive by hand — the row stays until the next reconcile …

        var second = await svc.CreateAsync(); // … and the fixed clock re-picks the very name the index already lists
        Assert.Equal(first.FileName, second.FileName);
        Assert.Equal(first.FileName, Assert.Single(svc.List()).FileName); // recorded exactly once — not the pre-fix double row

        var reloaded = new BackupService(td.Path); // the persisted manifest carries the single row
        Assert.Equal(first.FileName, Assert.Single(reloaded.List()).FileName);
    }

    [Fact]
    public void A_configured_dir_that_cannot_be_enumerated_keeps_its_index_and_never_takes_the_load_down()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the unreadable dir is built with POSIX mode bits (the suite's host is Linux; the production analogue is a marked dir that lost its read permission, or a disk failing mid-enumeration)
        }

        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        var backupsDir = Path.Combine(td.Path, "configured");
        Directory.CreateDirectory(backupsDir);
        File.WriteAllText(Path.Combine(backupsDir, ".idnet-backup-dir"), "marker");
        var indexedName = "idnet-backup-2026.12.01-030000.tar.gz";
        File.WriteAllText(Path.Combine(backupsDir, indexedName), "archive-bytes");
        WriteIndexedManifest(td.Path, backupsDir, indexedName);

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
            Assert.Contains(indexedName, File.ReadAllText(Path.Combine(td.Path, "backups.json")));
        }
        finally
        {
            File.SetUnixFileMode(backupsDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); // restore so the temp dir cleans up
        }
    }

    [Fact]
    public async Task Switching_Directory_Logs_The_Archives_That_Stay_Behind_As_Info()
    {
        // #412 approach step 5 (the KB's PATCH contract promises it): the archives left behind in the directory
        // being switched away from are named by ONE Info line — they are not listed, downloaded or pruned from
        // here on. Same sink as the Warn-asserting tests above, level pinned to Info.
        using var td = new TempDataDir();
        SeedDataDir(td.Path);
        using var other = new TempDataDir();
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
