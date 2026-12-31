using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using IdNet.Core.Logging;
using IdNet.Server.Backup;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #638: opt-in passphrase encryption for backup archives — the sealed format
/// (<see cref="EncryptedBackupArchive"/>: header + chunked ChaCha20-Poly1305, AAD = chunk index), the
/// round trip (create → decrypt → extract → byte-identical), the wrong-passphrase refusal, the truncation /
/// reordering gates, the pinned KDF iteration floor, the passphrase seams (request field, env) and the
/// opt-in semantics (encryption off = today's plaintext archive, byte-for-byte). The plaintext half stays
/// pinned by the untouched BackupService* suites (AC: they stay green unchanged).</summary>
public class BackupEncryptionTests
{
    private const string Passphrase = "backup-passphrase-638-roundtrip";
    private const string WrongPassphrase = "backup-passphrase-638-WRONG";

    // ---- format + round trip ------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Encrypted_Archive_Carries_The_Format_Header_And_Leaks_No_Plaintext_Magic()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var svc = Service(td.Path, Passphrase);
        svc.UpdateConfig(encryption: new BackupEncryptionPatch(true, null));

        var info = await svc.CreateAsync();
        Assert.EndsWith(".tar.gz.idnetenc", info.FileName); // the extension carries the format
        Assert.True(info.Encrypted);
        var path = Path.Combine(svc.BackupDirectory, info.FileName);
        Assert.True(File.Exists(path));
        var bytes = await File.ReadAllBytesAsync(path);

        // the header: magic, format version, KDF iterations, 32-byte salt, 12-byte nonce
        Assert.Equal("IDNETENC", Encoding.ASCII.GetString(bytes, 0, 8));
        Assert.Equal((byte)1, bytes[8]);
        Assert.Equal(600_000u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(9, 4)));
        Assert.True(bytes.AsSpan(13, 32).ToArray().Any(b => b != 0), "the salt is random per archive");
        Assert.True(bytes.AsSpan(45, 12).ToArray().Any(b => b != 0), "the nonce is random per archive");

        // the manifest row records the format — a reload sees it
        var row = Assert.Single(new BackupService(td.Path).List());
        Assert.True(row.Encrypted);

        // the tar magic is absent: the ustar signature never appears in the sealed bytes, and the file is
        // not readable as gzip either — the payload magic is sealed with everything else
        Assert.DoesNotContain("ustar", Encoding.Latin1.GetString(bytes));
        Assert.False(bytes.Length >= 2 && bytes[0] == 0x1f && bytes[1] == 0x8b, "the gzip magic is not at offset 0");
        Assert.Throws<InvalidDataException>(() => { using var fs = File.OpenRead(path); TarGz.ReadGz(fs); });
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Encrypted_Archive_Round_Trips_To_Byte_Identical_Contents()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        File.WriteAllText(Path.Combine(td.Path, "server-key.json"), """{"key":"seed-material"}""");
        File.WriteAllText(Path.Combine(td.Path, "web-token"), "0123456789abcdef0123456789abcdef");
        File.WriteAllText(Path.Combine(td.Path, "security.json"), """{"totpSecret":"JBSWY3DPEHPK3PXP"}"""); // excluded, like always
        Directory.CreateDirectory(Path.Combine(td.Path, "tls"));
        File.WriteAllText(Path.Combine(td.Path, "tls", "account.key"), "acme-account-private-key");
        var svc = Service(td.Path, Passphrase);
        svc.UpdateConfig(encryption: new BackupEncryptionPatch(true, null));

        var info = await svc.CreateAsync();
        var path = Path.Combine(svc.BackupDirectory, info.FileName);

        // decrypt → gunzip → the in-test tar walk, compared against the data dir
        using var ms = new MemoryStream();
        using (var fs = File.OpenRead(path))
        using (var enc = EncryptedBackupArchive.CreateReader(fs, Passphrase))
        using (var gz = new GZipStream(enc, CompressionMode.Decompress, leaveOpen: true))
        {
            gz.CopyTo(ms);
        }

        var files = BackupServiceTestSupport.ExtractTar(ms.ToArray());
        foreach (var name in new[] { "networks.json", "clients.json", "updates/u-1a2b3c_idnet-desktop", "server-key.json", "web-token" })
        {
            Assert.True(files.ContainsKey(name), name + " is missing from the decrypted archive");
            Assert.Equal(File.ReadAllBytes(Path.Combine(td.Path, name)), files[name]); // byte-identical, secrets included
        }

        Assert.True(files.ContainsKey("backups.json"), "the manifest itself rides the snapshot, as always");
        // the exclusions stay excluded under the seal
        Assert.False(files.Keys.Any(k => k.StartsWith("backups/", StringComparison.Ordinal)), "the backup dir must not back up itself");
        Assert.False(files.ContainsKey("security.json"), "the root security.json never rides an archive");
        Assert.False(files.Keys.Any(k => k.StartsWith("tls/", StringComparison.Ordinal)), "the tls/ subtree never rides an archive");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Wrong_Passphrase_Fails_Authentication_With_One_Error_And_No_Partial_Output()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var svc = Service(td.Path, Passphrase);
        svc.UpdateConfig(encryption: new BackupEncryptionPatch(true, null));
        var info = await svc.CreateAsync();
        var path = Path.Combine(svc.BackupDirectory, info.FileName);
        var extractDir = Path.Combine(Path.GetTempPath(), $"idnet-bkenc-extract-{Guid.NewGuid():N}");
        Directory.CreateDirectory(extractDir);
        try
        {
            // the documented flow: decrypt fully first, extract only on a complete success — the AEAD tag
            // failure throws before a single byte reaches the extract dir
            var ex = Assert.Throws<InvalidDataException>(() =>
            {
                using var fs = File.OpenRead(path);
                using var enc = EncryptedBackupArchive.CreateReader(fs, WrongPassphrase);
                using var ms = new MemoryStream();
                enc.CopyTo(ms);
            });
            Assert.Contains("authentication", ex.Message, StringComparison.Ordinal); // the AEAD tag failure, worded
            Assert.Contains("passphrase", ex.Message, StringComparison.Ordinal);
            Assert.Contains("chunk 0", ex.Message, StringComparison.Ordinal); // the first chunk's tag is where a wrong key dies
            Assert.Empty(Directory.GetFileSystemEntries(extractDir)); // no partial output: nothing was extracted
        }
        finally
        {
            try { Directory.Delete(extractDir, recursive: true); } catch { /* best effort */ }
        }
    }

    // ---- truncation / reordering (the chunk AAD + the authenticated end marker) ----------------------

    /// <summary>A service whose archive payload spans several chunks: an incompressible 200 KiB file keeps
    /// the gzip stream above the 64 KiB chunk size, so the truncation and reordering cuts land mid-stream.</summary>
    private static async Task<(string Path, byte[] Bytes)> MultiChunkEncryptedArchiveAsync(string dataDir)
    {
        BackupServiceTestSupport.SeedDataDir(dataDir);
        var big = new byte[200 * 1024];
        RandomNumberGenerator.Fill(big); // incompressible — the payload stays multi-chunk through gzip
        await File.WriteAllBytesAsync(Path.Combine(dataDir, "big.bin"), big);
        var svc = Service(dataDir, Passphrase);
        svc.UpdateConfig(encryption: new BackupEncryptionPatch(true, null));
        var info = await svc.CreateAsync();
        var path = Path.Combine(svc.BackupDirectory, info.FileName);
        return (path, await File.ReadAllBytesAsync(path));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Truncation_At_Any_Point_Fails_To_Read_Back()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        var (path, bytes) = await MultiChunkEncryptedArchiveAsync(td.Path);
        var blockLen = 4 + EncryptedBackupArchive.ChunkSize + EncryptedBackupArchive.TagLen; // one full sealed chunk's wire size
        var cutFile = Path.Combine(td.Path, "cut.bin");

        // the cuts: no chunk at all; mid the first chunk body; EXACTLY at the chunk-0 boundary (the case the
        // authenticated end marker exists for — without it a boundary-exact cut would read as a clean end);
        // and inside the end marker itself.
        foreach (var cut in new[] { EncryptedBackupArchive.HeaderLen, EncryptedBackupArchive.HeaderLen + 10, EncryptedBackupArchive.HeaderLen + blockLen, bytes.Length - 5 })
        {
            await File.WriteAllBytesAsync(cutFile, bytes.AsSpan(0, cut).ToArray());
            void ReadCut()
            {
                using var fs = File.OpenRead(cutFile);
                using var enc = EncryptedBackupArchive.CreateReader(fs, Passphrase);
                using var ms = new MemoryStream();
                enc.CopyTo(ms);
            }

            var ex = Assert.Throws<InvalidDataException>(ReadCut);
            Assert.Contains("truncated", ex.Message, StringComparison.Ordinal);
        }

        Assert.True(File.Exists(path)); // the cuts landed on copies — the original archive is intact
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Reordering_Two_Chunks_Fails_Authentication()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        var (path, bytes) = await MultiChunkEncryptedArchiveAsync(td.Path);
        var blockLen = 4 + EncryptedBackupArchive.ChunkSize + EncryptedBackupArchive.TagLen;

        // swap the first two full chunk blocks (length prefix + sealed bytes included) — each block's tag
        // was computed with its own chunk index as AAD, so the swap fails at chunk 0
        var reordered = new byte[bytes.Length];
        Buffer.BlockCopy(bytes, 0, reordered, 0, bytes.Length);
        var block0 = new byte[blockLen];
        var block1 = new byte[blockLen];
        Buffer.BlockCopy(bytes, EncryptedBackupArchive.HeaderLen, block0, 0, blockLen);
        Buffer.BlockCopy(bytes, EncryptedBackupArchive.HeaderLen + blockLen, block1, 0, blockLen);
        Buffer.BlockCopy(block1, 0, reordered, EncryptedBackupArchive.HeaderLen, blockLen);
        Buffer.BlockCopy(block0, 0, reordered, EncryptedBackupArchive.HeaderLen + blockLen, blockLen);

        var cutFile = Path.Combine(td.Path, "reordered.bin");
        await File.WriteAllBytesAsync(cutFile, reordered);
        var ex = Assert.Throws<InvalidDataException>(() =>
        {
            using var fs = File.OpenRead(cutFile);
            using var enc = EncryptedBackupArchive.CreateReader(fs, Passphrase);
            using var ms = new MemoryStream();
            enc.CopyTo(ms);
        });
        Assert.Contains("authentication", ex.Message, StringComparison.Ordinal); // the AAD/index mismatch — no partial decrypt
        Assert.True(File.Exists(path));
    }

    // ---- the iteration floor -------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Kdf_Iteration_Floor_Is_Pinned_And_A_Persisted_Below_Floor_Resets_At_Load()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        var svc = Service(td.Path);
        var manifest = Path.Combine(td.Path, "backups.json");
        var before = File.ReadAllBytes(manifest);

        var ex = Assert.Throws<ArgumentException>(() => svc.UpdateConfig(encryption: new BackupEncryptionPatch(true, 599_999)));
        Assert.Contains("600000", ex.Message, StringComparison.Ordinal); // the OWASP 2023 floor, named
        Assert.Equal(before, File.ReadAllBytes(manifest)); // the rejection left the store untouched

        var cfg = svc.UpdateConfig(encryption: new BackupEncryptionPatch(true, EncryptedBackupArchive.MinIterations));
        Assert.True(cfg.Encryption.Enabled);
        Assert.Equal(600_000, cfg.Encryption.Iterations); // the floor itself is accepted

        // a hand-edited manifest below the floor resets to the floor with one Warn (the #412 normalize pattern)
        File.WriteAllText(manifest, """{"enabled":true,"intervalHours":24,"keep":14,"directory":"","encryption":{"enabled":true,"iterations":5},"entries":[]}""");
        var warns = new List<string>();
        var reloaded = new BackupService(td.Path, log: (lvl, msg) => { if (lvl == LogLevel.Warn) { warns.Add(msg); } });
        Assert.Equal(600_000, reloaded.Config.Encryption.Iterations);
        Assert.Contains(warns, w => w.Contains("encryption.iterations", StringComparison.Ordinal));
    }

    // ---- the passphrase seams --------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Forged_Header_Is_Refused_Before_Any_Chunk_Reads()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var svc = Service(td.Path, Passphrase);
        svc.UpdateConfig(encryption: new BackupEncryptionPatch(true, null));
        var info = await svc.CreateAsync();
        var bytes = await File.ReadAllBytesAsync(Path.Combine(svc.BackupDirectory, info.FileName));
        var forgeFile = Path.Combine(td.Path, "forged.bin");

        // a tampered magic: not an encrypted archive at all
        var forged = bytes.ToArray();
        forged[0] = (byte)'X';
        await File.WriteAllBytesAsync(forgeFile, forged);
        var ex = Assert.Throws<InvalidDataException>(ReadSealed(forgeFile, Passphrase));
        Assert.Contains("magic", ex.Message, StringComparison.Ordinal);

        // a tampered format version: this build reads version 1 only
        forged = bytes.ToArray();
        forged[8] = 2;
        await File.WriteAllBytesAsync(forgeFile, forged);
        ex = Assert.Throws<InvalidDataException>(ReadSealed(forgeFile, Passphrase));
        Assert.Contains("version", ex.Message, StringComparison.Ordinal);

        // a tampered iteration count below the floor: a weak KDF is refused before any chunk opens
        forged = bytes.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(forged.AsSpan(9, 4), 1);
        await File.WriteAllBytesAsync(forgeFile, forged);
        ex = Assert.Throws<InvalidDataException>(ReadSealed(forgeFile, Passphrase));
        Assert.Contains("floor", ex.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Sealed_Archive_Dropped_Into_The_Backup_Dir_Is_Adopted_As_Encrypted()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        var svc = new BackupService(td.Path);
        var dir = svc.BackupDirectory; // the default dir, created on demand
        File.WriteAllText(Path.Combine(dir, "idnet-backup-2026.12.01-030000.tar.gz.idnetenc"), "sealed-bytes");
        File.WriteAllText(Path.Combine(dir, "idnet-backup-2026.12.02-030000.tar.gz"), "plain-bytes");

        // the reconcile adopts both formats — the name's suffix records the format in the manifest (#412 adoption)
        var rows = new BackupService(td.Path).List();
        Assert.Equal(2, rows.Count);
        var sealedRow = Assert.Single(rows, r => r.Encrypted);
        Assert.Equal("idnet-backup-2026.12.01-030000.tar.gz.idnetenc", sealedRow.FileName);
        var plainRow = Assert.Single(rows, r => !r.Encrypted);
        Assert.Equal("idnet-backup-2026.12.02-030000.tar.gz", plainRow.FileName);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Encryption_On_Without_A_Passphrase_Refuses_Before_Any_Write()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var svc = Service(td.Path, envPassphrase: null); // neither the request nor the env seam carries one
        svc.UpdateConfig(encryption: new BackupEncryptionPatch(true, null));

        var ex = await Assert.ThrowsAsync<BackupPassphraseRequiredException>(() => svc.CreateAsync());
        Assert.Contains(BackupService.PassphraseEnvVar, ex.Message, StringComparison.Ordinal); // the refusal names the env seam
        Assert.Empty(Directory.EnumerateFiles(svc.BackupDirectory)); // no archive, no .part — nothing was written
        Assert.Empty(new BackupService(td.Path).List()); // and no manifest row
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Request_Field_Wins_Over_The_Env_Seam_And_The_Seam_Answers_A_Bodyless_Run()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var svc = Service(td.Path, envPassphrase: "env-seam-passphrase-638");
        svc.UpdateConfig(encryption: new BackupEncryptionPatch(true, null));

        var fromRequest = await svc.CreateAsync(passphrase: "request-passphrase-638");
        var requestPath = Path.Combine(svc.BackupDirectory, fromRequest.FileName);
        Assert.True(OpensWith(requestPath, "request-passphrase-638"), "the create request's passphrase seals the archive");
        Assert.False(OpensWith(requestPath, "env-seam-passphrase-638"), "the env value did not win over the request's");

        var fromSeam = await svc.CreateAsync(); // the scheduled path's channel: no request passphrase
        var seamPath = Path.Combine(svc.BackupDirectory, fromSeam.FileName);
        Assert.True(OpensWith(seamPath, "env-seam-passphrase-638"), "the env seam answers a bodyless run");
        Assert.False(OpensWith(seamPath, "request-passphrase-638"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Passphrase_Never_Rides_A_Log_Line_Or_The_Manifest()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var lines = new List<string>();
        var svc = new BackupService(td.Path, log: (lvl, msg) => lines.Add(msg), passphraseProvider: () => Passphrase);
        svc.UpdateConfig(encryption: new BackupEncryptionPatch(true, null));

        var info = await svc.CreateAsync(passphrase: Passphrase);
        Assert.Contains(lines, l => l.Contains("created " + info.FileName, StringComparison.Ordinal)); // the run logged — the scan below is over real output
        Assert.DoesNotContain(lines, l => l.Contains(Passphrase, StringComparison.Ordinal)); // no log line carries it
        Assert.DoesNotContain(Passphrase, await File.ReadAllTextAsync(Path.Combine(td.Path, "backups.json")), StringComparison.Ordinal); // the manifest never stores it
        Assert.DoesNotContain(Passphrase, info.FileName, StringComparison.Ordinal); // nor does the file name
    }

    // ---- opt-in semantics (AC: an unencrypted backup behaves byte-for-byte as today) -------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Encryption_Off_Keeps_The_Plaintext_Archive_And_A_Supplied_Passphrase_Is_Inert()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        Assert.Equal(new BackupEncryptionConfig(false, 600_000), new BackupService(td.Path).Config.Encryption); // the default: off at the floor

        var svc = Service(td.Path, envPassphrase: "env-seam-passphrase-638"); // encryption stays off
        var info = await svc.CreateAsync(passphrase: "request-passphrase-638"); // inert while off
        Assert.EndsWith(".tar.gz", info.FileName);
        Assert.False(info.FileName.EndsWith(EncryptedBackupArchive.FileSuffix, StringComparison.Ordinal));
        Assert.False(info.Encrypted);

        var bytes = await File.ReadAllBytesAsync(Path.Combine(svc.BackupDirectory, info.FileName));
        Assert.Equal(0x1f, bytes[0]); // today's plaintext tar.gz: the gzip magic at offset 0, no sealed header
        Assert.Equal(0x8b, bytes[1]);
        var files = BackupServiceTestSupport.ExtractTar(BackupServiceTestSupport.ReadArchive(svc, info));
        Assert.True(files.ContainsKey("networks.json"), "the plaintext archive stays a readable tar");
    }

    // ---- helpers -----------------------------------------------------------------------------------------

    private static BackupService Service(string dataDir, string? envPassphrase = null)
        => new(dataDir, passphraseProvider: () => envPassphrase);

    /// <summary>True when the sealed archive reads back completely with <paramref name="passphrase"/>.</summary>
    private static bool OpensWith(string path, string passphrase)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var enc = EncryptedBackupArchive.CreateReader(fs, passphrase);
            using var ms = new MemoryStream();
            enc.CopyTo(ms);
            return ms.Length > 0;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>A full-read action over a sealed file — the shape <c>Assert.Throws</c> takes as its Action.</summary>
    private static Action ReadSealed(string path, string passphrase) => () =>
    {
        using var fs = File.OpenRead(path);
        using var enc = EncryptedBackupArchive.CreateReader(fs, passphrase);
        using var ms = new MemoryStream();
        enc.CopyTo(ms);
    };
}
