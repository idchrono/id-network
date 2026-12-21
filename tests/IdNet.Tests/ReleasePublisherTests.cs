using System.Security.Cryptography;
using IdNet.Core.Updates;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>ReleasePublisher (plan release-upload-web-ui, task 01): the publishing kernel ported from the retired deploy script — staging, streamed SHA-256, atomic move, manifest merge + per-platform retention (plan #132), rollback delete, and the staging-leftover inventory + startup prune (plan #83 item 7). Driven against temp dirs, no ASP.NET involved (the DownloadsCatalogTests convention).</summary>
public class ReleasePublisherTests
{
    private static string TempDir() => Path.Combine(Path.GetTempPath(), $"idnet-pub-{Guid.NewGuid():N}");

    // Every publisher here is wired with a signing key (spec #210) — minted once for the class, OUTSIDE any downloads dir
    // so the secret never rides a served tree; Publish/Delete without one refuse (see Publisher_Without_A_Key_Refuses).
    private static readonly string _keyFile = Path.Combine(Path.GetTempPath(), $"idnet-pub-keys-{Guid.NewGuid():N}", "update-sign-key.json");

    private static ReleasePublisher NewPublisher(string dir, Action? onChanged = null, TimeSpan? gcInterval = null, Func<DateTime>? clock = null) =>
        new(dir, onChanged, _keyFile, stagingGcInterval: gcInterval, clock: clock);

    /// <summary>The shape date +%Y.%m.%d.%H%M%S emits; n orders the stamps (day and minute both grow with n).</summary>
    private static string Stamp(int n) => $"2026.10.{08 + n:00}.12{n:00}00";

    private static byte[] Content(int seed, int length)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>Recursive fingerprint of a dir: every relative path (dirs included, as "path/") mapped to its content hash — enough to assert "byte-identical, and no strays appeared".</summary>
    private static SortedDictionary<string, string> Snapshot(string dir)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(dir))
        {
            return map;
        }

        foreach (var d in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories))
        {
            map[Path.GetRelativePath(dir, d) + "/"] = "";
        }

        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            map[Path.GetRelativePath(dir, f)] = Sha256Hex(File.ReadAllBytes(f));
        }

        return map;
    }

    private static string ManifestJson(string version, params (string File, string Sha, long Size)[] artifacts) =>
        new DownloadsManifest
        {
            Latest = version,
            Versions = [new DownloadVersionEntry { Version = version, Artifacts = artifacts.Select(a => new DownloadArtifact { Platform = ReleasePublisher.PlatformOf(a.File)!, File = a.File, Sha256 = a.Sha, Size = a.Size }).ToList() }],
        }.ToJson();

    /// <summary>Stage a known body and publish it with a fresh publisher (no reload callback), returning it plus the staged integrity data.</summary>
    private static (ReleasePublisher Publisher, StagedArtifact Staged) PublishOne(string dir, string version, string name, byte[] body)
    {
        var publisher = NewPublisher(dir);
        var staged = publisher.Stage(version, name, new MemoryStream(body));
        publisher.Publish(version);
        return (publisher, staged);
    }

    // ---- stage / happy publish --------------------------------------------------------------

    [Fact]
    public void Happy_Publish_Moves_Staged_Bytes_Writes_Manifest_And_The_Catalog_Agrees()
    {
        var dir = TempDir();
        try
        {
            var body = Content(1, 4096);
            var win = Content(2, 1024);
            var publisher = NewPublisher(dir);

            var staged = publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(body));
            publisher.Stage(Stamp(1), "idnet-client-win.exe", new MemoryStream(win));
            var merged = publisher.Publish(Stamp(1));

            Assert.Equal(Sha256Hex(body), staged.Sha256);
            Assert.Equal(body.LongLength, staged.Size);

            // Bytes landed under <dl-dir>/<version>/<name>, staging is gone (the dir was MOVED).
            Assert.Equal(body, File.ReadAllBytes(Path.Combine(dir, Stamp(1), "idnet-client-linux-x64")));
            Assert.Equal(win, File.ReadAllBytes(Path.Combine(dir, Stamp(1), "idnet-client-win.exe")));
            Assert.False(Directory.Exists(Path.Combine(dir, ".staging-" + Stamp(1))));

            // Manifest shape: latest = the published stamp, artifacts carry the platform_of mapping + the recorded integrity data, in whitelist order.
            Assert.Equal(Stamp(1), merged.Latest);
            var entry = Assert.Single(merged.Versions);
            Assert.Equal(Stamp(1), entry.Version);
            Assert.Equal(new[] { "idnet-client-linux-x64", "idnet-client-win.exe" }, entry.Artifacts.Select(a => a.File)); // ARTIFACT_NAMES order (linux-x64 before win.exe)
            Assert.Equal(new[] { "linux-x64", "win-x64" }, entry.Artifacts.Select(a => a.Platform));
            Assert.Equal(Sha256Hex(body), entry.Artifacts[0].Sha256);
            Assert.Equal(Sha256Hex(win), entry.Artifacts[1].Sha256);

            // The catalog (manifest cross-checked against disk) agrees, and the wire file on disk parses to the same manifest.
            var catalog = DownloadsCatalog.Load(dir);
            Assert.Equal(Stamp(1), catalog.Latest?.Version);
            Assert.Equal(2, catalog.Versions[0].Artifacts.Count);
            Assert.Equal(Stamp(1), DownloadsManifest.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json"))).Latest);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Stage_Streams_In_Chunks_Never_Buffering_The_Whole_Artifact()
    {
        var dir = TempDir();
        try
        {
            var body = Content(7, 5 * 1024 * 1024); // multi-MB
            var publisher = NewPublisher(dir);

            var recorded = new ChunkRecordingStream(body);
            var staged = publisher.Stage(Stamp(1), "idnet-client-linux-x64", recorded);

            // The returned hash matches the disk file's hash AND the hash of the whole payload; the largest buffer the publisher ever asked for proves it copied chunk-by-chunk, no full-buffer ToArray anywhere in the path.
            var path = Path.Combine(dir, ".staging-" + Stamp(1), "idnet-client-linux-x64");
            Assert.Equal(Sha256Hex(File.ReadAllBytes(path)), staged.Sha256);
            Assert.Equal(Sha256Hex(body), staged.Sha256);
            Assert.Equal(body.LongLength, staged.Size);
            Assert.InRange(recorded.MaxRequest, 1, 128 * 1024);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Reload_Fires_After_Successful_Publish_Not_After_Stage_Or_Failed_Publish()
    {
        var dir = TempDir();
        try
        {
            var reloads = 0;
            var publisher = NewPublisher(dir, () => reloads++);
            publisher.Stage(Stamp(1), "idnet-client-mac", new MemoryStream(Content(3, 64)));

            Assert.Equal(0, reloads); // staging alone must not trigger a reload
            publisher.Publish(Stamp(1));
            Assert.Equal(1, reloads);

            Assert.Throws<PublishRejectedException>(() => publisher.Publish(Stamp(2))); // nothing staged → no reload
            Assert.Equal(1, reloads);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- merge + per-platform retention (plan #132) ------------------------------------------

    [Fact]
    public void Merge_Keeps_Retained_Older_Versions_Trimmed_And_Latest_Is_The_New_Stamp()
    {
        var dir = TempDir();
        try
        {
            var publisher = NewPublisher(dir);
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(Content(1, 16)));
            publisher.Stage(Stamp(1), "idnet-client-android.apk", new MemoryStream(Content(2, 16)));
            publisher.Publish(Stamp(1));

            publisher.Stage(Stamp(2), "idnet-client-linux-x64", new MemoryStream(Content(3, 16)));
            var merged = publisher.Publish(Stamp(2));

            Assert.Equal(Stamp(2), merged.Latest);
            Assert.Equal(new[] { Stamp(2), Stamp(1) }, merged.Versions.Select(v => v.Version)); // newest-first by ordinal stamp
            Assert.Equal(["idnet-client-android.apk"], merged.Versions[1].Artifacts.Select(a => a.File)); // v1 trimmed: its linux copy was replaced, the android one survives
            var catalog = DownloadsCatalog.Load(dir);
            Assert.Equal(new[] { Stamp(2), Stamp(1) }, catalog.Versions.Select(v => v.Version)); // both survive the disk cross-check
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Publish_Retains_Exactly_One_Copy_Per_Platform_Across_The_Root()
    {
        // v1 = linux + android, v2 = mac, v3 = linux again: every publish replaces only the platforms it carries,
        // so across the whole root exactly one copy of each platform survives, and dirs emptied by replacement collapse.
        var dir = TempDir();
        try
        {
            var publisher = NewPublisher(dir);
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(Content(1, 16)));
            publisher.Stage(Stamp(1), "idnet-client-android.apk", new MemoryStream(Content(2, 16)));
            publisher.Publish(Stamp(1));
            publisher.Stage(Stamp(2), "idnet-client-mac", new MemoryStream(Content(3, 16)));
            publisher.Publish(Stamp(2));
            publisher.Stage(Stamp(3), "idnet-client-linux-x64", new MemoryStream(Content(4, 16)));
            publisher.Publish(Stamp(3));

            Assert.True(File.Exists(Path.Combine(dir, Stamp(3), "idnet-client-linux-x64"))); // linux: the newest copy only…
            Assert.False(File.Exists(Path.Combine(dir, Stamp(1), "idnet-client-linux-x64"))); // …the superseded one is gone
            Assert.True(File.Exists(Path.Combine(dir, Stamp(2), "idnet-client-mac"))); // platforms the publish skipped keep their bytes
            Assert.True(File.Exists(Path.Combine(dir, Stamp(1), "idnet-client-android.apk")));
            Assert.Equal(new[] { Stamp(3), Stamp(2), Stamp(1) }, Directory.EnumerateDirectories(dir).Select(d => Path.GetFileName(d)!).OrderByDescending(n => n, StringComparer.Ordinal)); // no dir lost its last file here

            var manifest = DownloadsManifest.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
            Assert.Equal(Stamp(3), manifest.Latest);
            Assert.Equal(["idnet-client-linux-x64"], manifest.Versions.Single(v => v.Version == Stamp(3)).Artifacts.Select(a => a.File));
            Assert.Equal(["idnet-client-mac"], manifest.Versions.Single(v => v.Version == Stamp(2)).Artifacts.Select(a => a.File));
            Assert.Equal(["idnet-client-android.apk"], manifest.Versions.Single(v => v.Version == Stamp(1)).Artifacts.Select(a => a.File)); // trimmed to what survived
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Full_Publish_Collapses_History_To_One_Version_Dir()
    {
        // A release carrying every platform replaces every retained artifact — all older dirs lose their last file and go.
        var dir = TempDir();
        try
        {
            PublishOne(dir, Stamp(1), "idnet-client-android.apk", Content(1, 16));

            var publisher = NewPublisher(dir);
            foreach (var name in ReleasePublisher.ArtifactNames)
            {
                publisher.Stage(Stamp(2), name, new MemoryStream(Content(2, 16)));
            }

            var merged = publisher.Publish(Stamp(2));

            Assert.Equal([Stamp(2)], Directory.EnumerateDirectories(dir).Select(d => Path.GetFileName(d)!)); // exactly one dir remains
            Assert.Equal([Stamp(2)], merged.Versions.Select(v => v.Version));
            Assert.Equal(ReleasePublisher.ArtifactNames, merged.Versions[0].Artifacts.Select(a => a.File)); // whitelist order
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Merge_Degrades_To_The_New_Entry_When_The_Old_Manifest_Is_Corrupt()
    {
        var dir = TempDir();
        try
        {
            PublishOne(dir, Stamp(1), "idnet-client-linux-x64", Content(1, 16));
            File.WriteAllText(Path.Combine(dir, "manifest.json"), "{ not json !!"); // the script's "unreadable/corrupt — replacing" path

            var publisher = NewPublisher(dir);
            publisher.Stage(Stamp(2), "idnet-client-linux-x64", new MemoryStream(Content(2, 16)));
            var merged = publisher.Publish(Stamp(2));

            // Stamp(1)'s entry was lost with the corrupt manifest (its linux dir is also gone — superseded by Stamp(2)'s publish), exactly like old_json='{"versions":[]}'.
            Assert.Equal([Stamp(2)], merged.Versions.Select(v => v.Version));
            Assert.Equal(Stamp(2), merged.Latest);
            Assert.Equal("idnet-client-linux-x64", Assert.Single(Assert.Single(merged.Versions).Artifacts).File);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- nothing-changed + stale stamp rejects (plan #132) ------------------------------------

    [Fact]
    public void Publishing_Byte_Identical_Artifacts_Is_Rejected_As_Nothing_Changed_And_Staging_Survives()
    {
        var dir = TempDir();
        try
        {
            var linux = Content(1, 32);
            var apk = Content(2, 32);
            var publisher = NewPublisher(dir);
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(linux));
            publisher.Stage(Stamp(1), "idnet-client-android.apk", new MemoryStream(apk));
            publisher.Publish(Stamp(1));

            publisher.Stage(Stamp(2), "idnet-client-linux-x64", new MemoryStream(linux));
            publisher.Stage(Stamp(2), "idnet-client-android.apk", new MemoryStream(apk)); // every staged platform matches its retained copy byte for byte
            var before = Snapshot(dir);

            var e = Assert.Throws<NothingChangedToPublishException>(() => publisher.Publish(Stamp(2)));
            Assert.Contains("nothing to publish", e.Message);
            Assert.Equal(before, Snapshot(dir)); // <dl-dir> byte-identical: no v2 dir, manifest untouched…
            Assert.True(Directory.Exists(Path.Combine(dir, ".staging-" + Stamp(2)))); // …and the staging is preserved for a retry

            // The retry the preserved staging exists for: restage one artifact with a real change and the same stamp publishes.
            publisher.Stage(Stamp(2), "idnet-client-android.apk", new MemoryStream(Content(3, 32)));
            var merged = publisher.Publish(Stamp(2));
            Assert.Equal(Stamp(2), merged.Latest);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Publish_Proceeds_When_A_Byte_Differs_Or_A_Platform_Has_No_Retained_Copy()
    {
        var dir = TempDir();
        try
        {
            var linux = Content(1, 32);
            var publisher = NewPublisher(dir);
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(linux));
            publisher.Publish(Stamp(1));

            // Identical linux bytes PLUS a mac artifact no release has yet — the unfilled platform is a difference worth a stamp.
            publisher.Stage(Stamp(2), "idnet-client-linux-x64", new MemoryStream(linux));
            publisher.Stage(Stamp(2), "idnet-client-mac", new MemoryStream(Content(2, 32)));
            var merged = publisher.Publish(Stamp(2));

            Assert.Equal(Stamp(2), merged.Latest);
            Assert.Equal(["idnet-client-linux-x64", "idnet-client-mac"], merged.Versions[0].Artifacts.Select(a => a.File));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Publishing_A_Stamp_Older_Than_The_Newest_Published_Is_Rejected()
    {
        var dir = TempDir();
        try
        {
            PublishOne(dir, "2026.10.05.120500", "idnet-client-linux-x64", Content(1, 16));

            var publisher = NewPublisher(dir);
            publisher.Stage("2026.10.01.120100", "idnet-client-android.apk", new MemoryStream(Content(2, 16))); // valid stamp, just older than the newest dir
            var before = Snapshot(dir);

            var e = Assert.Throws<VersionOlderThanPublishedException>(() => publisher.Publish("2026.10.01.120100"));
            Assert.Contains("older than", e.Message);
            Assert.Contains("2026.10.05.120500", e.Message); // the message names the newest published release
            Assert.Equal(before, Snapshot(dir)); // disk and manifest byte-identical — the reject happened before any move

            // The equal-stamp 409 stays untouched (it even outranks this check: an exact hit is "already published", not "older than").
            Assert.Throws<VersionAlreadyPublishedException>(() => publisher.Publish("2026.10.05.120500"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- server artifacts (spec #234) ---------------------------------------------------------

    [Fact]
    public void Server_Artifacts_Publish_Under_The_Server_Platform_Keys_And_The_Manifest_Stays_Signed()
    {
        var dir = TempDir();
        var keyFile = Path.Combine(dir + "-keys", "update-sign-key.json");
        try
        {
            // A server-only release dir (the shape build.sh --release produces per Linux RID; spec #234).
            var x64 = Content(1, 64);
            var arm64 = Content(2, 48);
            var publisher = new ReleasePublisher(dir, signingKeyPath: keyFile);

            var staged = publisher.Stage(Stamp(1), "idnet-server-linux-x64", new MemoryStream(x64));
            publisher.Stage(Stamp(1), "idnet-server-linux-arm64", new MemoryStream(arm64));
            var merged = publisher.Publish(Stamp(1));

            var entry = Assert.Single(merged.Versions);
            Assert.Equal(["idnet-server-linux-x64", "idnet-server-linux-arm64"], entry.Artifacts.Select(a => a.File)); // whitelist order (x64 before arm64)
            Assert.Equal(["server-linux-x64", "server-linux-arm64"], entry.Artifacts.Select(a => a.Platform)); // the prefixed keys never collide with a client's own-key offer match
            Assert.Equal(Sha256Hex(x64), staged.Sha256);
            Assert.Equal(Sha256Hex(x64), entry.Artifacts[0].Sha256);
            Assert.Equal(arm64.LongLength, entry.Artifacts[1].Size);
            Assert.Equal(x64, File.ReadAllBytes(Path.Combine(dir, Stamp(1), "idnet-server-linux-x64")));

            // The signature (spec #210) covers the extended payload — the artifact list grew, nothing about signing changed.
            var onDisk = DownloadsManifest.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
            var store = UpdateSigningKeyStore.LoadOrMint(keyFile, out _);
            Assert.NotNull(onDisk.Signature);
            Assert.True(UpdateSigning.TryVerify(onDisk, store.PublicHex));
        }
        finally
        {
            Directory.Delete(dir, true);
            if (Directory.Exists(dir + "-keys"))
            {
                Directory.Delete(dir + "-keys", true);
            }
        }
    }

    [Fact]
    public void Newer_Server_Publish_Replaces_Only_The_Older_Server_Copies_Client_Platforms_Survive()
    {
        var dir = TempDir();
        try
        {
            var publisher = NewPublisher(dir);
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(Content(1, 16)));
            publisher.Stage(Stamp(1), "idnet-server-linux-x64", new MemoryStream(Content(2, 16)));
            publisher.Stage(Stamp(1), "idnet-server-linux-arm64", new MemoryStream(Content(3, 16)));
            publisher.Publish(Stamp(1));

            publisher.Stage(Stamp(2), "idnet-server-linux-x64", new MemoryStream(Content(4, 16))); // carries only the x64 server platform
            var merged = publisher.Publish(Stamp(2));

            Assert.True(File.Exists(Path.Combine(dir, Stamp(2), "idnet-server-linux-x64"))); // the x64 server copy moved forward…
            Assert.False(File.Exists(Path.Combine(dir, Stamp(1), "idnet-server-linux-x64"))); // …the superseded one is gone
            Assert.True(File.Exists(Path.Combine(dir, Stamp(1), "idnet-server-linux-arm64"))); // arm64 + the client platforms of the older dir survive — retention is per name
            Assert.True(File.Exists(Path.Combine(dir, Stamp(1), "idnet-client-linux-x64")));

            var v1 = merged.Versions.Single(v => v.Version == Stamp(1));
            Assert.Equal(["idnet-client-linux-x64", "idnet-server-linux-arm64"], v1.Artifacts.Select(a => a.File)); // trimmed to what survived, whitelist order
            Assert.Equal(["idnet-server-linux-x64"], merged.Versions.Single(v => v.Version == Stamp(2)).Artifacts.Select(a => a.File));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Publishing_Byte_Identical_Server_Artifacts_Is_Rejected_As_Nothing_Changed()
    {
        var dir = TempDir();
        try
        {
            var x64 = Content(1, 32);
            var arm64 = Content(2, 32);
            var publisher = NewPublisher(dir);
            publisher.Stage(Stamp(1), "idnet-server-linux-x64", new MemoryStream(x64));
            publisher.Stage(Stamp(1), "idnet-server-linux-arm64", new MemoryStream(arm64));
            publisher.Publish(Stamp(1));

            publisher.Stage(Stamp(2), "idnet-server-linux-x64", new MemoryStream(x64));
            publisher.Stage(Stamp(2), "idnet-server-linux-arm64", new MemoryStream(arm64)); // every staged server platform matches its retained copy byte for byte
            var before = Snapshot(dir);

            Assert.Throws<NothingChangedToPublishException>(() => publisher.Publish(Stamp(2)));
            Assert.Equal(before, Snapshot(dir)); // the server platforms join the gate exactly like the client ones
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- single-flight + re-publish -----------------------------------------------------------

    [Fact]
    public async Task Concurrent_Publish_Second_Call_Fails_With_In_Progress_Error() // xUnit1031: awaited, not blocked on
    {
        var dir = TempDir();
        try
        {
            var publisher = new GatedPublisher(dir);
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(Content(1, 16)));

            Assert.False(publisher.Running);
            var first = Task.Run(() => publisher.Publish(Stamp(1)));
            Assert.True(publisher.Entered.Wait(TimeSpan.FromSeconds(10))); // the gate is held inside PublishCore
            Assert.True(publisher.Running);

            Assert.Throws<PublishInProgressException>(() => publisher.Publish(Stamp(2))); // a second publish cannot pass the gate

            publisher.Release.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(10)); // same bounded wait, awaited (xUnit1031) — TimeoutException still fails an unfinished run
            Assert.False(publisher.Running); // the slot is released after the run
            Assert.True(Directory.Exists(Path.Combine(dir, Stamp(1)))); // and the first publish really completed
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Re_Publishing_A_Published_Version_Fails_With_Already_Published_Error()
    {
        var dir = TempDir();
        try
        {
            var (publisher, _) = PublishOne(dir, Stamp(1), "idnet-client-linux-x64", Content(1, 16));

            // Even with nothing staged (a successful publish clears the table) the answer is 409-style, not "nothing staged" 400.
            Assert.Throws<VersionAlreadyPublishedException>(() => publisher.Publish(Stamp(1)));
            Assert.Throws<VersionAlreadyPublishedException>(() => publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(Content(2, 16))));
            Assert.Single(Directory.EnumerateDirectories(dir)); // no .staging- dir appeared
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Publish_Without_Anything_Staged_Is_Rejected()
    {
        var dir = TempDir();
        try
        {
            var publisher = NewPublisher(dir);
            Assert.Throws<PublishRejectedException>(() => publisher.Publish(Stamp(1)));
            Assert.Empty(Directory.EnumerateFileSystemEntries(dir)); // and nothing was written
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- expected-manifest cross-check --------------------------------------------------------

    [Fact]
    public void Cross_Check_Mismatch_Aborts_Leaving_Disk_And_Manifest_Untouched()
    {
        var dir = TempDir();
        try
        {
            PublishOne(dir, Stamp(1), "idnet-client-linux-x64", Content(1, 32)); // an existing release whose manifest must not change
            var before = Snapshot(dir);

            var reloads = 0;
            var publisher = NewPublisher(dir, () => reloads++);
            var body = Content(2, 32);
            publisher.Stage(Stamp(2), "idnet-client-linux-x64", new MemoryStream(body));

            // The staged folder's own manifest lies about the size — an integrity mismatch all the way down.
            var expected = ManifestJson(Stamp(2), ("idnet-client-linux-x64", Sha256Hex(body), body.LongLength - 1));
            Assert.Throws<PublishRejectedException>(() => publisher.Publish(Stamp(2), expected));

            Assert.Equal(before, Snapshot(dir)); // <dl-dir> byte-identical: no <Stamp(2)> dir, manifest unchanged, AND staging cleaned
            Assert.Equal(0, reloads); // a failed publish never triggers the reload
            Assert.Throws<PublishRejectedException>(() => publisher.Publish(Stamp(2))); // the abort also dropped the in-memory table ("nothing staged")
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Cross_Check_Missing_Or_Extra_Artifact_Is_A_Mismatch()
    {
        var dir = TempDir();
        try
        {
            var body = Content(3, 32);
            var sha = Sha256Hex(body);
            var publisher = NewPublisher(dir);
            void Stage() => publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(body)); // re-stage after each abort — a mismatch cleans the staging

            Stage();
            // expected lists an artifact that was never staged
            Assert.Throws<PublishRejectedException>(() => publisher.Publish(Stamp(1), ManifestJson(Stamp(1), ("idnet-client-linux-x64", sha, 32), ("idnet-client-mac", sha, 32))));

            Stage();
            // staged carries an artifact the expected manifest does not know
            Assert.Throws<PublishRejectedException>(() => publisher.Publish(Stamp(1), ManifestJson(Stamp(1))));

            Stage();
            // a manifest whose only entry names a different version
            Assert.Throws<PublishRejectedException>(() => publisher.Publish(Stamp(1), ManifestJson(Stamp(5), ("idnet-client-linux-x64", sha, 32))));

            Assert.Empty(Directory.EnumerateFileSystemEntries(dir)); // nothing published, every abort cleaned its staging
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Cross_Check_Matching_Expected_Manifest_Publishes_The_Android_Apk()
    {
        var dir = TempDir();
        try
        {
            var publisher = NewPublisher(dir);
            var body = Content(4, 48);
            var staged = publisher.Stage(Stamp(1), "idnet-client-android.apk", new MemoryStream(body));

            var merged = publisher.Publish(Stamp(1), ManifestJson(Stamp(1), ("idnet-client-android.apk", staged.Sha256, staged.Size)));

            var artifact = Assert.Single(Assert.Single(merged.Versions).Artifacts);
            Assert.Equal("android", artifact.Platform); // the APK rides the same shape unconditionally
            Assert.Equal(Sha256Hex(body), artifact.Sha256);
            Assert.Equal(body, File.ReadAllBytes(Path.Combine(dir, Stamp(1), "idnet-client-android.apk")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Cross_Check_With_Unparseable_Expected_Manifest_Is_Rejected_Before_Anything_Moves()
    {
        var dir = TempDir();
        try
        {
            var publisher = NewPublisher(dir);
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(Content(5, 8)));
            Assert.Throws<PublishRejectedException>(() => publisher.Publish(Stamp(1), "}{"));
            Assert.False(Directory.Exists(Path.Combine(dir, Stamp(1))));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- validation ---------------------------------------------------------------------------

    [Fact]
    public void Invalid_Versions_And_Artifact_Names_Are_Rejected_Before_Any_Disk_Touch()
    {
        var dir = TempDir();
        var badVersions = new[] { "", "2026.10.8.120000", "2026.10.08-120000", "20261008.120000", "2026.10.08.12000", "2026.10.08.1200000", "../2026.10.08.120000", "2026.10.08.12a000" };
        var badNames = new[] { "idnet-server", "../evil", "idnet-client-linux-x64.sh", "sub/dir/idnet-client-mac", "" };

        foreach (var bad in badVersions)
        {
            Assert.Throws<PublishRejectedException>(() => NewPublisher(dir).Stage(bad, "idnet-client-linux-x64", new MemoryStream([1])));
            Assert.Throws<PublishRejectedException>(() => NewPublisher(dir).Publish(bad));
            Assert.Throws<PublishRejectedException>(() => NewPublisher(dir).Delete(bad));
        }

        foreach (var bad in badNames)
        {
            Assert.Throws<PublishRejectedException>(() => NewPublisher(dir).Stage(Stamp(1), bad, new MemoryStream([1])));
        }

        // The ctor's CreateDirectory is the only thing that happened: validation ran before ANY artifact- or staging-path write, so the dir is empty.
        Assert.True(Directory.Exists(dir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir));
    }

    [Fact]
    public void Platform_Of_Matches_The_Deploy_Script_Table()
    {
        Assert.Equal("linux-x64", ReleasePublisher.PlatformOf("idnet-client-linux-x64"));
        Assert.Equal("linux-arm64", ReleasePublisher.PlatformOf("idnet-client-linux-arm64"));
        Assert.Equal("osx-arm64", ReleasePublisher.PlatformOf("idnet-client-mac"));
        Assert.Equal("win-x64", ReleasePublisher.PlatformOf("idnet-client-win.exe"));
        Assert.Equal("android", ReleasePublisher.PlatformOf("idnet-client-android.apk"));
        Assert.Null(ReleasePublisher.PlatformOf("idnet-android.apk")); // spec #388's hard rename: the old name is off the whitelist — a pre-rename upload is rejected with 400 at stage time
        Assert.Equal("openwrt-arm64", ReleasePublisher.PlatformOf("idnet-client-openwrt-arm64")); // spec #380: the OpenWrt client rides the same pipeline
        Assert.Null(ReleasePublisher.PlatformOf("idnet-client-openwrt-x64")); // spec #387: the x64 publish is gone — the old name is unknown → 400 at stage time
        Assert.Equal("server-linux-x64", ReleasePublisher.PlatformOf("idnet-server-linux-x64"));
        Assert.Equal("server-linux-arm64", ReleasePublisher.PlatformOf("idnet-server-linux-arm64"));
        Assert.Null(ReleasePublisher.PlatformOf("idnet-client-linux"));
        Assert.Null(ReleasePublisher.PlatformOf("idnet-server")); // the raw build output is not an artifact name — only the canonical server names are
        Assert.Equal(["idnet-client-linux-x64", "idnet-client-linux-arm64", "idnet-client-mac", "idnet-client-win.exe", "idnet-client-android.apk", "idnet-client-openwrt-arm64", "idnet-server-linux-x64", "idnet-server-linux-arm64"], ReleasePublisher.ArtifactNames); // server names after the six client names = manifest artifact order
        Assert.True(ReleasePublisher.IsReleaseStamp("2025.12.31.235959"));
        Assert.False(ReleasePublisher.IsReleaseStamp("202.12.31.235959"));
    }

    // ---- delete (rollback) ---------------------------------------------------------------------

    [Fact]
    public void Delete_Drops_Dir_And_Entry_But_Leaves_Latest_For_The_Catalog_Fallback()
    {
        var dir = TempDir();
        try
        {
            PublishOne(dir, Stamp(1), "idnet-client-android.apk", Content(1, 16));
            var (publisher, _) = PublishOne(dir, Stamp(2), "idnet-client-linux-x64", Content(2, 16));

            var manifest = publisher.Delete(Stamp(2));

            Assert.False(Directory.Exists(Path.Combine(dir, Stamp(2))));
            Assert.Equal(Stamp(2), manifest.Latest); // "leave latest as-is" — the deleted marker is exactly what triggers the fallback
            Assert.Equal([Stamp(1)], manifest.Versions.Select(v => v.Version));

            // The intended rollback story: the catalog re-announces the next version without a restart.
            Assert.Equal(Stamp(1), DownloadsCatalog.Load(dir).Latest?.Version);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory] // spec #278: the delete rewrite must swallow the same hostile nulls the catalog does
    [InlineData("{\"latest\":null,\"versions\":[null]}")]
    [InlineData("{\"latest\":null,\"versions\":null}")]
    [InlineData("{\"latest\":null,\"versions\":[{\"version\":\"2026.10.09.120100\",\"artifacts\":null}]}")]
    public void Delete_Tolerates_Hostile_Manifest_Shapes(string poison)
    {
        var dir = TempDir();
        try
        {
            PublishOne(dir, Stamp(1), "idnet-client-android.apk", Content(1, 16));
            var (publisher, _) = PublishOne(dir, Stamp(2), "idnet-client-linux-x64", Content(2, 16));
            File.WriteAllText(Path.Combine(dir, "manifest.json"), poison); // a hand-edit between the publishes

            var manifest = publisher.Delete(Stamp(2)); // rewriting without the deleted entry must not throw over the nulls

            Assert.False(Directory.Exists(Path.Combine(dir, Stamp(2))));
            Assert.NotNull(manifest);
            var latest = DownloadsCatalog.Load(dir).Latest; // the rewritten manifest is whatever survives — never a crash
            Assert.True(latest is null || latest.Version == Stamp(1));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Delete_Refuses_The_Only_Version_And_Rejects_Unknown_Ones()
    {
        var dir = TempDir();
        try
        {
            PublishOne(dir, Stamp(1), "idnet-client-linux-x64", Content(1, 16));

            var reloads = 0;
            var publisher = NewPublisher(dir, () => reloads++);
            Assert.Throws<LastReleaseDeleteException>(() => publisher.Delete(Stamp(1)));
            Assert.True(Directory.Exists(Path.Combine(dir, Stamp(1)))); // nothing removed

            Assert.Throws<ReleaseNotFoundException>(() => publisher.Delete(Stamp(5))); // valid stamp, no dir

            Assert.Equal(0, reloads); // both refusals are silent
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Delete_Fires_Reload_Exactly_Once_Per_Success()
    {
        var dir = TempDir();
        try
        {
            PublishOne(dir, Stamp(1), "idnet-client-android.apk", Content(1, 16));
            PublishOne(dir, Stamp(2), "idnet-client-linux-x64", Content(2, 16));

            var reloads = 0;
            var publisher = NewPublisher(dir, () => reloads++);
            publisher.Delete(Stamp(2));
            Assert.Equal(1, reloads);
            Assert.Throws<ReleaseNotFoundException>(() => publisher.Delete(Stamp(2))); // already gone
            Assert.Equal(1, reloads);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Delete_Leaving_An_Unlisted_Stray_Dir_Yields_An_Empty_Catalog()
    {
        var dir = TempDir();
        try
        {
            PublishOne(dir, Stamp(1), "idnet-client-android.apk", Content(1, 16));
            var (publisher, _) = PublishOne(dir, Stamp(2), "idnet-client-linux-x64", Content(2, 16));

            // The manifest forgets Stamp(1) (as after a corrupt-manifest rewrite): Stamp(1)'s dir remains as a stray, so deleting the last ENTRY is allowed even though it empties the catalog.
            var current = DownloadsManifest.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
            File.WriteAllText(Path.Combine(dir, "manifest.json"), new DownloadsManifest { Latest = current.Latest, Versions = current.Versions.Where(v => v.Version == Stamp(2)).ToList() }.ToJson());

            var manifest = publisher.Delete(Stamp(2));
            Assert.Empty(manifest.Versions);
            Assert.True(DownloadsCatalog.Load(dir).IsEmpty); // empty catalog is a supported state
            Assert.True(Directory.Exists(Path.Combine(dir, Stamp(1)))); // the stray dir itself is untouched — Delete only removes what is named
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- signing (spec #210) ----------------------------------------------------------------

    [Fact]
    public void Publish_Signs_The_Manifest_First_Publish_Mints_The_Key_And_Any_Byte_Flip_Fails_Verification()
    {
        var dir = TempDir();
        var keyFile = Path.Combine(dir + "-keys", "update-sign-key.json");
        try
        {
            var body = Content(1, 4096);
            Assert.False(File.Exists(keyFile)); // nothing exists yet — the publish itself must mint
            var publisher = new ReleasePublisher(dir, signingKeyPath: keyFile); // fresh key path — this publish must mint
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(body));
            publisher.Publish(Stamp(1));

            // AC: a server publishing for the first time mints the keypair itself, private half 0600 in its dir.
            Assert.True(File.Exists(keyFile));
            var store = UpdateSigningKeyStore.LoadOrMint(keyFile, out var mintedAfter); // re-load: the pair the publish minted
            Assert.False(mintedAfter);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyFile));
            }

            // AC: the produced manifest carries a signature that verifies against the key…
            var onDisk = File.ReadAllText(Path.Combine(dir, "manifest.json"));
            var manifest = DownloadsManifest.Parse(onDisk);
            Assert.NotNull(manifest.Signature);
            Assert.True(UpdateSigning.TryVerify(manifest, store.PublicHex));

            // …and flipping a byte of the document (an attacker editing `latest` on the wire) fails verification.
            var flipped = onDisk.Replace("\"latest\":\"" + Stamp(1), "\"latest\":\"" + Stamp(2));
            Assert.NotEqual(onDisk, flipped);
            Assert.False(UpdateSigning.TryVerify(DownloadsManifest.Parse(flipped), store.PublicHex));
        }
        finally
        {
            Directory.Delete(dir, true);
            if (Directory.Exists(dir + "-keys"))
            {
                Directory.Delete(dir + "-keys", true);
            }
        }
    }

    [Fact]
    public void Delete_Resigns_The_Rewritten_Manifest()
    {
        var dir = TempDir();
        var keyFile = Path.Combine(dir + "-keys", "update-sign-key.json");
        try
        {
            var publisher = new ReleasePublisher(dir, signingKeyPath: keyFile);
            publisher.Stage(Stamp(1), "idnet-client-android.apk", new MemoryStream(Content(1, 16)));
            publisher.Publish(Stamp(1));
            publisher.Stage(Stamp(2), "idnet-client-linux-x64", new MemoryStream(Content(2, 16)));
            publisher.Publish(Stamp(2));

            var afterDelete = publisher.Delete(Stamp(2));

            var store = UpdateSigningKeyStore.LoadOrMint(keyFile, out _);
            Assert.NotNull(afterDelete.Signature); // what Delete returns is what it wrote
            var onDisk = DownloadsManifest.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
            Assert.True(UpdateSigning.TryVerify(onDisk, store.PublicHex)); // the rollback rewrite verifies — no stale signature hangs off a trimmed document
        }
        finally
        {
            Directory.Delete(dir, true);
            if (Directory.Exists(dir + "-keys"))
            {
                Directory.Delete(dir + "-keys", true);
            }
        }
    }

    [Fact]
    public void Publisher_Without_A_Key_Refuses_Before_Touching_Disk()
    {
        var dir = TempDir();
        var keyFile = Path.Combine(dir + "-keys", "update-sign-key.json");
        try
        {
            var keyed = new ReleasePublisher(dir, signingKeyPath: keyFile);
            keyed.Stage(Stamp(1), "idnet-client-android.apk", new MemoryStream(Content(1, 16)));
            keyed.Publish(Stamp(1));
            keyed.Stage(Stamp(2), "idnet-client-linux-x64", new MemoryStream(Content(2, 16)));
            keyed.Publish(Stamp(2));

            var keyless = new ReleasePublisher(dir); // the misconfiguration posture: refuse loudly, never publish unsigned
            keyless.Stage(Stamp(3), "idnet-client-mac", new MemoryStream(Content(3, 16)));
            Assert.Throws<InvalidOperationException>(() => keyless.Publish(Stamp(3)));
            Assert.True(Directory.Exists(Path.Combine(dir, ".staging-" + Stamp(3)))); // staging untouched — the refusal was before any disk touch

            Assert.Throws<InvalidOperationException>(() => keyless.Delete(Stamp(2))); // and the rollback refuses before the delete too
            Assert.True(Directory.Exists(Path.Combine(dir, Stamp(2))));
        }
        finally
        {
            Directory.Delete(dir, true);
            if (Directory.Exists(dir + "-keys"))
            {
                Directory.Delete(dir + "-keys", true);
            }
        }
    }

    // ---- staging leftovers: inventory + startup prune (plan #83 item 7) ----------------------

    [Fact]
    public void Stale_Staging_Pruned_On_Construction_While_Fresh_Leftovers_Are_Inventoried_With_Size()
    {
        var dir = TempDir();
        try
        {
            // The interrupted-upload debris: touched 25 h ago, known bytes — a nested file included, the sum is recursive.
            var stale = MakeStaging(dir, Stamp(1), ("idnet-client-linux-x64", 1000), ("parts/part-2", 250));
            Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-25));
            // Today's still-streaming upload and a stray whose suffix is no release stamp — both fresh, both survive.
            var fresh = MakeStaging(dir, Stamp(2), ("idnet-client-linux-x64", 700), ("parts/part-2", 300));
            var stray = MakeStaging(dir, "wip", ("idnet-client-mac", 40));
            // An aged PUBLISHED dir proves the prune never reaches past the .staging- prefix.
            var published = Path.Combine(dir, Stamp(3));
            Directory.CreateDirectory(published);
            Directory.SetLastWriteTimeUtc(published, DateTime.UtcNow.AddHours(-25));

            NewPublisher(dir); // the startup prune happens in the constructor

            Assert.False(Directory.Exists(stale)); // debris reclaimed…
            Assert.True(Directory.Exists(fresh)); // …while today's bytes, the stray and the published dir all survive
            Assert.True(Directory.Exists(stray));
            Assert.True(Directory.Exists(published));

            // The inventory reports the survivors: version minus the prefix (the raw suffix when it is not a stamp),
            // stamps first newest-first, with the exact recursive byte sum.
            var leftovers = ReleasePublisher.EnumerateStaging(dir);
            Assert.Equal(2, leftovers.Count);
            Assert.Equal(Stamp(2), leftovers[0].Version);
            Assert.Equal(1000L, leftovers[0].SizeBytes);
            Assert.Equal("wip", leftovers[1].Version);
            Assert.Equal(40L, leftovers[1].SizeBytes);

            Assert.Empty(ReleasePublisher.EnumerateStaging(Path.Combine(dir, "never-created"))); // and an absent dir reports nothing, throws never
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- periodic stale-staging sweep (spec #236) ----------------------------------------------

    [Fact]
    public void Stale_Staging_Gone_On_The_Sweep_Without_A_Restart()
    {
        var dir = TempDir();
        using var publisher = NewPublisher(dir, gcInterval: TimeSpan.FromMilliseconds(25)); // the construction prune already ran; now the uptime sweep takes over
        try
        {
            // The audit's hole: debris created AFTER server start waited for a restart. Aged past the 24 h window mid-uptime…
            var stale = MakeStaging(dir, Stamp(1), ("idnet-client-linux-x64", 900));
            Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-25));
            var fresh = MakeStaging(dir, Stamp(2), ("idnet-client-linux-x64", 100)); // inside the window — an upload may still be streaming into it

            Assert.True(WaitUntil(() => !Directory.Exists(stale), 10_000), "the sweep never reclaimed the stale staging dir");
            Assert.True(Directory.Exists(fresh)); // the 24 h threshold stands — nothing newer dies
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Sweep_Cutoff_Follows_The_Clock_Seam_Not_The_Wall_Clock()
    {
        var dir = TempDir();
        try
        {
            // The injected clock runs two days behind the wall one: the 25 h-old dir real time calls stale is FRESH for this publisher's cutoff.
            using var publisher = NewPublisher(dir, gcInterval: TimeSpan.FromMilliseconds(25), clock: () => DateTime.UtcNow - TimeSpan.FromDays(2));
            var aged = MakeStaging(dir, Stamp(1), ("idnet-client-linux-x64", 50));
            Directory.SetLastWriteTimeUtc(aged, DateTime.UtcNow.AddHours(-25));

            var deadline = Environment.TickCount64 + 2_000; // many sweeps — none may touch it
            while (Environment.TickCount64 < deadline)
            {
                Assert.True(Directory.Exists(aged), "the sweep aged against the wall clock, not the injected one");
                Thread.Sleep(50);
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Sweep_Never_Eats_Staging_A_Publish_Owns()
    {
        var dir = TempDir();
        var publisher = new GatedPublisher(dir, TimeSpan.FromMilliseconds(25));
        try
        {
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(Content(1, 16)));
            var staging = Path.Combine(dir, ".staging-" + Stamp(1));

            // Age the staged bytes past the window — the sweep wants them, and BOTH guards must refuse: the in-process staged
            // record owns them, and while the publish holds the single-flight gate the whole sweep stands down.
            Directory.SetLastWriteTimeUtc(staging, DateTime.UtcNow.AddHours(-25));

            var publish = Task.Run(() => publisher.Publish(Stamp(1)));
            Assert.True(publisher.Entered.Wait(TimeSpan.FromSeconds(10))); // PublishCore is entered, Running == true
            Thread.Sleep(200); // several sweep ticks with the publish in flight
            Assert.True(Directory.Exists(staging), "the sweep deleted the staging dir of the running publish");

            publisher.Release.Set();
            await publish.WaitAsync(TimeSpan.FromSeconds(10)); // same bounded wait, awaited (xUnit1031)
            Assert.True(File.Exists(Path.Combine(dir, Stamp(1), "idnet-client-linux-x64"))); // the very dir the sweep skipped moved into place
        }
        finally
        {
            publisher.Dispose();
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Sweep_Leaves_Staging_Held_For_The_Publish_Retry_Alive_Even_When_Aged()
    {
        var dir = TempDir();
        using var publisher = NewPublisher(dir, gcInterval: TimeSpan.FromMilliseconds(25));
        try
        {
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(Content(1, 16)));
            var staging = Path.Combine(dir, ".staging-" + Stamp(1));
            Directory.SetLastWriteTimeUtc(staging, DateTime.UtcNow.AddHours(-25)); // an aged staging the plan #132 retry still owns

            Thread.Sleep(200); // several sweeps — the record this process holds owns the bytes
            Assert.True(Directory.Exists(staging));

            var merged = publisher.Publish(Stamp(1)); // the retry the preserved staging exists for still completes
            Assert.Equal(Stamp(1), merged.Latest);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- delete of a staging-only version (spec #236) -------------------------------------------

    [Fact]
    public void Delete_Staging_Only_Version_Removes_The_Dir_Unknown_Versions_Still_404()
    {
        var dir = TempDir();
        try
        {
            var reloads = 0;
            var publisher = NewPublisher(dir, () => reloads++);
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(Content(1, 16)));
            publisher.Publish(Stamp(1));
            var manifestBytes = File.ReadAllBytes(Path.Combine(dir, "manifest.json"));
            Assert.Equal(1, reloads);

            // The interrupted-upload shape with no published dir behind it — the audit: this DELETE used to 404, stranding the bytes.
            var staged = MakeStaging(dir, Stamp(3), ("idnet-client-linux-x64", 42));
            var after = publisher.Delete(Stamp(3));

            Assert.False(Directory.Exists(staged));
            Assert.Equal([Stamp(1)], after.Versions.Select(v => v.Version)); // reported as-is — nothing was there to rewrite
            Assert.Equal(manifestBytes, File.ReadAllBytes(Path.Combine(dir, "manifest.json"))); // no rewrite, no re-sign
            Assert.Equal(1, reloads); // the catalog never saw the version — no reader lost anything

            // A version this process staged and the admin then deletes loses the integrity record with the bytes…
            publisher.Stage(Stamp(4), "idnet-client-linux-x64", new MemoryStream(Content(2, 8)));
            publisher.Delete(Stamp(4));
            Assert.False(Directory.Exists(Path.Combine(dir, ".staging-" + Stamp(4))));
            Assert.Throws<PublishRejectedException>(() => publisher.Publish(Stamp(4))); // "nothing staged" — the record died too

            // …and genuinely unknown versions keep the old answer.
            Assert.Throws<ReleaseNotFoundException>(() => publisher.Delete(Stamp(5)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- staging DELETE vs in-flight write (spec #236 review) ------------------------------------

    [Fact]
    public async Task Delete_Of_A_Staging_Dir_With_A_Running_Publish_Conflicts_And_The_Dir_Survives()
    {
        // Spec #236 review: while the publish holds the single-flight slot its .staging-<version>/ belongs to the
        // running write — the explicit DELETE answers the same ownership posture the hourly sweep keeps, and the
        // gated publish still completes on its own bytes.
        var dir = TempDir();
        var publisher = new GatedPublisher(dir);
        try
        {
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(Content(1, 16)));
            var publish = Task.Run(() => publisher.Publish(Stamp(1)));
            Assert.True(publisher.Entered.Wait(TimeSpan.FromSeconds(10))); // PublishCore is entered, Running == true

            var staging = Path.Combine(dir, ".staging-" + Stamp(1));
            Assert.Throws<StagingInUseException>(() => publisher.Delete(Stamp(1)));
            Assert.True(Directory.Exists(staging), "the refused delete must not touch the staging dir of the running publish");

            publisher.Release.Set();
            await publish.WaitAsync(TimeSpan.FromSeconds(10)); // same bounded wait, awaited (xUnit1031)
            Assert.True(File.Exists(Path.Combine(dir, Stamp(1), "idnet-client-linux-x64"))); // the guarded dir moved into place
        }
        finally
        {
            publisher.Dispose();
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Delete_Of_A_Staging_Dir_While_Its_Upload_Streams_Conflicts_And_The_Dir_Survives()
    {
        // The other half of the review's shape: THIS instance is still RECEIVING the upload of that version. The
        // streaming PUT owns the dir until the body is done; the admin delete waits one retry, the upload completes.
        var dir = TempDir();
        var publisher = NewPublisher(dir);
        try
        {
            using var body = new GatedUploadStream(Content(1, 32));
            var upload = Task.Run(() => publisher.Stage(Stamp(1), "idnet-client-linux-x64", body));
            var stagingFile = Path.Combine(dir, ".staging-" + Stamp(1), "idnet-client-linux-x64");
            Assert.True(WaitUntil(() => File.Exists(stagingFile), 10_000), "the upload never opened its staging file");

            Assert.Throws<StagingInUseException>(() => publisher.Delete(Stamp(1)));
            Assert.True(File.Exists(stagingFile), "the refused delete must not touch the staging file being streamed into");

            body.Release.Set();
            var staged = await upload.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(32L, staged.Size); // the upload the DELETE refused completed its integrity record
        }
        finally
        {
            publisher.Dispose();
            Directory.Delete(dir, true);
        }
    }

    // ---- undeletable files surfaced (spec #236) ---------------------------------------------------

    [Fact]
    public void Undeletable_Superseded_Copy_Is_Recorded_And_Cleared_When_A_Later_Pass_Succeeds()
    {
        var dir = TempDir();
        try
        {
            var publisher = new UndeletableMarkerPublisher(dir, Stamp(1)); // every best-effort delete naming v1 fails like a foreign owner
            publisher.Stage(Stamp(1), "idnet-client-linux-x64", new MemoryStream(Content(1, 16)));
            publisher.Publish(Stamp(1));
            var v1Copy = Path.Combine(Path.GetFullPath(dir), Stamp(1), "idnet-client-linux-x64");

            publisher.Stage(Stamp(2), "idnet-client-linux-x64", new MemoryStream(Content(2, 16)));
            var merged = publisher.Publish(Stamp(2)); // retention names the superseded v1 copy, cannot remove it — and the publish is NON-FATAL
            Assert.Equal(Stamp(2), merged.Latest);
            Assert.True(File.Exists(v1Copy)); // the bytes survive, best-effort…
            Assert.Contains(v1Copy, publisher.Undeleted); // …but never silently: the admin sees what to clean by hand

            // A later pass that succeeds forgets the path: v3 takes the platform over again with the obstacle gone.
            publisher.Blocking = false;
            publisher.Stage(Stamp(3), "idnet-client-linux-x64", new MemoryStream(Content(3, 16)));
            publisher.Publish(Stamp(3));
            Assert.False(File.Exists(v1Copy));
            Assert.Empty(publisher.Undeleted);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- helpers -------------------------------------------------------------------------------

    /// <summary>A <c>&lt;dir&gt;/.staging-&lt;version&gt;/</c> dir with the given relative files of given sizes — the disk shape of an interrupted upload.</summary>
    private static string MakeStaging(string dir, string version, params (string Rel, int Size)[] files)
    {
        var staging = Path.Combine(dir, ".staging-" + version);
        foreach (var (rel, size) in files)
        {
            var path = Path.Combine(staging, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[size]);
        }

        return staging;
    }

    /// <summary>Poll until a condition holds or the deadline passes — drives the timer-based sweep tests against their 25 ms interval.</summary>
    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return true;
            }

            Thread.Sleep(25);
        }

        return condition();
    }

    /// <summary>Publish seam (the BackupService.CreateCoreAsync pattern): holds the single-flight gate on a signal so the concurrent 409 — and the in-flight publish the sweep must never race — are deterministic.</summary>
    private sealed class GatedPublisher(string downloadsDir, TimeSpan? gcInterval = null) : ReleasePublisher(downloadsDir, null, _keyFile, stagingGcInterval: gcInterval)
    {
        public ManualResetEventSlim Entered { get; } = new(false);
        public ManualResetEventSlim Release { get; } = new(false);

        protected override DownloadsManifest PublishCore(string version, string? expectedManifestJson)
        {
            Entered.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("test gate never released");
            }

            return base.PublishCore(version, expectedManifestJson);
        }
    }

    /// <summary>An upload body that parks inside <see cref="Read"/> until released — the deterministic mid-stream upload
    /// shape the staging DELETE must refuse (the production one is just a slow artifact PUT).</summary>
    private sealed class GatedUploadStream(byte[] data) : Stream
    {
        private int _pos;

        public ManualResetEventSlim Release { get; } = new(false);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.LongLength;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!Release.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("upload gate never released");
            }

            var n = Math.Min(count, data.Length - _pos);
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>The best-effort-delete seam (spec #236): every delete naming a path that contains <em>marker</em> throws the OS shape
    /// of a foreign-owned artifact tree. The deterministic alternative to chmod-ing a temp dir — which depends on who runs the suite (root ignores permissions).</summary>
    private sealed class UndeletableMarkerPublisher(string downloadsDir, string marker) : ReleasePublisher(downloadsDir, null, _keyFile)
    {
        public bool Blocking = true;

        protected override void DeleteFileBestEffort(string file)
        {
            if (Blocking && file.Contains(marker, StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException($"access to '{file}' denied (foreign owner)");
            }

            base.DeleteFileBestEffort(file);
        }

        protected override void DeleteDirBestEffort(string dir)
        {
            if (Blocking && dir.Contains(marker, StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException($"access to '{dir}' denied (foreign owner)");
            }

            base.DeleteDirBestEffort(dir);
        }
    }

    /// <summary>Feeds a fixed payload in small pieces and records the LARGEST read buffer the publisher asked for — proof Stage copies chunk-by-chunk instead of buffering the whole artifact.</summary>
    private sealed class ChunkRecordingStream(byte[] data) : Stream
    {
        private int _pos;

        public int MaxRequest { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.LongLength;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            MaxRequest = Math.Max(MaxRequest, count);
            var n = Math.Min(count, Math.Min(4096, data.Length - _pos));
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
