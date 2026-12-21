using System.Security.Cryptography;
using System.Text;
using IdNet.Core.Updates;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>DownloadsManifest + DownloadsCatalog (plan client-auto-update, task 01): wire-shape round-trip and the disk cross-check that turns a root manifest.json into an effective catalog. Driven against temp dirs — no ASP.NET involved.</summary>
public class DownloadsCatalogTests
{
    private static string TempDir() => Path.Combine(Path.GetTempPath(), $"idnet-dl-{Guid.NewGuid():N}");

    /// <summary>A deterministic 64-char lowercase hex per file name (the real SHA-256 of the name) — distinct enough to catch artifacts being mixed up.</summary>
    private static string HashFor(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static DownloadArtifact Artifact(string platform, string file, long size) => new() { Platform = platform, File = file, Sha256 = HashFor(file), Size = size };

    private static DownloadVersionEntry Entry(string version, params DownloadArtifact[] artifacts) => new() { Version = version, Artifacts = artifacts.ToList() };

    private static DownloadsManifest Manifest(string? latest, params DownloadVersionEntry[] versions) => new() { Latest = latest, Versions = versions.ToList() };

    /// <summary>Writes the root manifest and materializes the given version dirs with their artifact files (content is irrelevant — the catalog checks existence only).</summary>
    private static void Publish(string dir, DownloadsManifest manifest, params string[] presentVersions)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), manifest.ToJson());
        foreach (var v in presentVersions)
        {
            var entry = Assert.Single(manifest.Versions, e => e.Version == v); // xUnit2031: predicate overload — same single-match semantics
            var vdir = Path.Combine(dir, v);
            Directory.CreateDirectory(vdir);
            foreach (var a in entry.Artifacts)
            {
                File.WriteAllBytes(Path.Combine(vdir, a.File), new byte[4]);
            }
        }
    }

    [Fact]
    public void Manifest_Round_Trips_Through_Wire_Shape()
    {
        var manifest = Manifest("2026.10.08-153000", Entry("2026.10.08-153000", Artifact("linux-x64", "idnet-client-linux-x64", 987), Artifact("android", "idnet-client-android.apk", 42)));

        // Wire shape per plan: camelCase keys, nulls omitted — pinned exactly.
        var expected = "{\"latest\":\"2026.10.08-153000\",\"versions\":[{\"version\":\"2026.10.08-153000\",\"artifacts\":[" +
            $"{{\"platform\":\"linux-x64\",\"file\":\"idnet-client-linux-x64\",\"sha256\":\"{HashFor("idnet-client-linux-x64")}\",\"size\":987}}," +
            $"{{\"platform\":\"android\",\"file\":\"idnet-client-android.apk\",\"sha256\":\"{HashFor("idnet-client-android.apk")}\",\"size\":42}}]}}]}}";
        Assert.Equal(expected, manifest.ToJson());

        var back = DownloadsManifest.Parse(manifest.ToJson());
        Assert.Equal(manifest.Latest, back.Latest);
        Assert.Single(back.Versions);
        Assert.Equal("2026.10.08-153000", back.Versions[0].Version);
        for (var i = 0; i < manifest.Versions[0].Artifacts.Count; i++)
        {
            var a = manifest.Versions[0].Artifacts[i];
            var b = back.Versions[0].Artifacts[i];
            Assert.Equal((a.Platform, a.File, a.Sha256, a.Size), (b.Platform, b.File, b.Sha256, b.Size)); // sha256/size verbatim through the round trip
        }

        // Null omission: an unmarked manifest serializes without the "latest" key at all.
        Assert.DoesNotContain("\"latest\"", Manifest(null, Entry("2026.10.08-153000")).ToJson());
    }

    [Fact]
    public void Missing_Or_Corrupt_Manifest_Yields_Empty_Catalog()
    {
        var dir = TempDir(); // not created yet — the first case is "no directory at all"
        try
        {
            Assert.True(DownloadsCatalog.Load(Path.Combine(dir, "absent")).IsEmpty); // never throws

            Directory.CreateDirectory(dir);
            Assert.True(DownloadsCatalog.Load(dir).IsEmpty); // dir exists but no manifest.json yet

            File.WriteAllText(Path.Combine(dir, "manifest.json"), "{ not json !!");
            var corrupt = DownloadsCatalog.Load(dir);
            Assert.True(corrupt.IsEmpty);
            Assert.Empty(corrupt.Versions);
            Assert.Null(corrupt.Latest);

            // A schema violation (required sha256 missing) degrades the same way.
            File.WriteAllText(Path.Combine(dir, "manifest.json"), "{\"versions\":[{\"version\":\"2026.1\",\"artifacts\":[{\"platform\":\"linux-x64\",\"file\":\"f\"}]}]}");
            Assert.True(DownloadsCatalog.Load(dir).IsEmpty);

            // Blank path → empty catalog too (Load never throws on any input).
            Assert.True(DownloadsCatalog.Load("").IsEmpty);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public void Listed_Version_Dir_Absent_On_Disk_Is_Dropped_And_The_Rest_Sorts_Newest_First()
    {
        var dir = TempDir();
        try
        {
            // Three versions listed; 2026.10.09-090000 was never uploaded (no dir on disk).
            Publish(dir, Manifest("2026.10.07-120000",
                Entry("2026.10.07-120000", Artifact("linux-x64", "idnet-client-linux-x64", 987)),
                Entry("2026.10.08-153000", Artifact("osx-arm64", "idnet-client-mac", 55), Artifact("win-x64", "idnet-client-win.exe", 77)),
                Entry("2026.10.09-090000", Artifact("linux-arm64", "idnet-client-linux-arm64", 3))), new[] { "2026.10.07-120000", "2026.10.08-153000" });

            var catalog = DownloadsCatalog.Load(dir);
            Assert.False(catalog.IsEmpty);
            // The absent version is gone; the survivors are newest-first by stamp name, artifacts verbatim.
            Assert.Equal(new[] { "2026.10.08-153000", "2026.10.07-120000" }, catalog.Versions.Select(v => v.Version));

            var newest = catalog.Versions[0].Artifacts;
            Assert.Equal(new[] { "osx-arm64", "win-x64" }, newest.Select(a => a.Platform));
            Assert.Equal(55L, newest[0].Size);
            Assert.Equal(77L, newest[1].Size);

            var oldest = catalog.Versions[1].Artifacts;
            var only = Assert.Single(oldest);
            Assert.Equal(("linux-x64", "idnet-client-linux-x64"), (only.Platform, only.File));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Artifact_File_Absent_On_Disk_Is_Dropped_From_Its_Version()
    {
        var dir = TempDir();
        try
        {
            Publish(dir, Manifest(null, Entry("2026.10.08-153000", Artifact("linux-x64", "idnet-client-linux-x64", 987), Artifact("win-x64", "idnet-client-win.exe", 5))), new[] { "2026.10.08-153000" });
            File.Delete(Path.Combine(dir, "2026.10.08-153000", "idnet-client-win.exe")); // simulate a partial upload

            var catalog = DownloadsCatalog.Load(dir);
            Assert.False(catalog.IsEmpty);
            var only = Assert.Single(Assert.Single(catalog.Versions).Artifacts);
            Assert.Equal("linux-x64", only.Platform); // the missing file is gone, its sibling survives verbatim
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Latest_Prefers_The_Manifest_Marker_Even_Over_Newer_Stamps()
    {
        // Rule (documented on DownloadsCatalog): manifest.Latest wins when that version survives the disk cross-check — even if a newer stamp is also published.
        var dir = TempDir();
        try
        {
            Publish(dir, Manifest("2026.10.07-120000",
                Entry("2026.10.07-120000", Artifact("linux-x64", "idnet-client-linux-x64", 987)),
                Entry("2026.10.08-153000", Artifact("osx-arm64", "idnet-client-mac", 55))), new[] { "2026.10.07-120000", "2026.10.08-153000" });

            Assert.Equal("2026.10.07-120000", DownloadsCatalog.Load(dir).Latest?.Version);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Latest_Falls_Back_To_Newest_Stamp_When_The_Marker_Is_Gone()
    {
        var dir = TempDir();
        try
        {
            // The marker names a version that IS listed but absent on disk → fall back to the newest surviving stamp.
            Publish(dir, Manifest("2099.01.01-000000",
                Entry("2026.10.07-120000", Artifact("linux-x64", "idnet-client-linux-x64", 987)),
                Entry("2026.10.08-153000", Artifact("osx-arm64", "idnet-client-mac", 55)),
                Entry("2099.01.01-000000", Artifact("win-x64", "idnet-client-win.exe", 7))), new[] { "2026.10.07-120000", "2026.10.08-153000" });
            Assert.Equal("2026.10.08-153000", DownloadsCatalog.Load(dir).Latest?.Version);

            // No marker at all → same fallback (the manifest is rewritten in place; the version dirs are untouched).
            Publish(dir, Manifest(null,
                Entry("2026.10.07-120000", Artifact("linux-x64", "idnet-client-linux-x64", 987)),
                Entry("2026.10.08-153000", Artifact("osx-arm64", "idnet-client-mac", 55)))); // version dirs from the first Publish stay in place
            Assert.Equal("2026.10.08-153000", DownloadsCatalog.Load(dir).Latest?.Version);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Artifact_Sha256_And_Size_Are_Surfaced_Verbatim_From_The_Manifest()
    {
        var dir = TempDir();
        try
        {
            const long Size = 12345; // the file on disk is only 4 bytes — a re-measure would give a different answer
            Publish(dir, Manifest(null, Entry("2026.10.08-153000", Artifact("linux-x64", "idnet-client-linux-x64", Size))), new[] { "2026.10.08-153000" });

            var a = Assert.Single(DownloadsCatalog.Load(dir).Versions[0].Artifacts);
            // Verbatim: exactly what the manifest says — not re-hashed or re-measured from disk.
            Assert.Equal(HashFor("idnet-client-linux-x64"), a.Sha256);
            Assert.Equal(Size, a.Size);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory] // spec #278: System.Text.Json surfaces these silently — the "Load never throws" contract must eat them all
    [InlineData("{\"latest\":null,\"versions\":[null]}")]
    [InlineData("{\"latest\":\"x\",\"versions\":null}")]
    [InlineData("{\"latest\":null,\"versions\":[{\"version\":\"2026.11.20.120000\",\"artifacts\":null}]}")]
    public void Hostile_Null_Shapes_Yield_An_Empty_Catalog_And_Never_Throw(string manifestJson)
    {
        var dir = TempDir();
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "manifest.json"), manifestJson);
            Directory.CreateDirectory(Path.Combine(dir, "2026.11.20.120000")); // the on-disk dir that lets the third shape reach the artifacts loop

            var catalog = DownloadsCatalog.Load(dir);
            Assert.True(catalog.IsEmpty);
            Assert.Null(catalog.Latest);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact] // spec #278: boot constructs the catalog outside any try/catch — a hand-edited null manifest must never kill it
    public void Null_Shapes_Bootstrapping_The_State_Never_Throw()
    {
        var dir = TempDir();
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "manifest.json"), "{\"latest\":null,\"versions\":[null]}");
            using var state = new IdNet.Server.Web.DownloadsState(dir); // the boot shape: constructor + watcher arming, unguarded in Program.cs
            Assert.True(state.Current.IsEmpty);
            state.Reload(); // the timer-thread shape, called directly
            Assert.True(state.Current.IsEmpty);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
