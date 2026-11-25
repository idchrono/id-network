using System.Security.Cryptography;
using IdNet.Core.Updates;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The holder's FS-watch surface: writes that bypass the in-process publisher — the deploy script's rsync
/// publish into <c>&lt;dl-dir&gt;</c> over ssh, a manual fix-up — must hot-swap <see cref="DownloadsState.Current"/>
/// (and raise <see cref="DownloadsState.Changed"/>) without a restart, exactly like the publisher's own reload. The
/// watch is top-level only (manifest.json + version-dir create/delete), debounced, and skipped when the dir does not
/// exist at construction (tests that let the publisher create it later; production units get it from the installer).
/// In-process publishes keep their direct <see cref="DownloadsState.Reload"/> call — covered by ReleaseUploadWebApiTests.</summary>
public class DownloadsStateWatchTests
{
    private const string V1 = "2026.10.17.100000";
    private const string V2 = "2026.10.17.110000";

    [Fact]
    public async Task ExternalPublish_ReloadsCatalogAndRaisesChanged()
    {
        var dir = FreshDir();
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, V1));
        File.WriteAllBytes(Path.Combine(dir, V1, "idnet-client-linux-x64"), new byte[] { 1, 1, 1 });
        WriteManifest(dir, V1);
        using var state = new DownloadsState(dir);
        var reloads = 0;
        state.Changed += () => Interlocked.Increment(ref reloads);

        Assert.Equal(V1, state.Current.Latest!.Version);

        // the deploy script's remote publish, replayed on disk: a new version dir + the merged manifest atomically moved over the old one
        Directory.CreateDirectory(Path.Combine(dir, V2));
        File.WriteAllBytes(Path.Combine(dir, V2, "idnet-client-linux-x64"), new byte[] { 9, 9, 9 });
        WriteManifest(dir, V2, V1);

        await WaitUntil(() => state.Current.Latest?.Version == V2);
        Assert.True(reloads >= 1, "Changed must fire for an external publish");
    }

    [Fact]
    public async Task ExternalPrune_RemovesDeletedVersionFromCatalog()
    {
        var dir = FreshDir();
        Directory.CreateDirectory(dir);
        WriteManifest(dir, V2, V1);
        Directory.CreateDirectory(Path.Combine(dir, V1));
        Directory.CreateDirectory(Path.Combine(dir, V2));
        File.WriteAllBytes(Path.Combine(dir, V1, "idnet-client-linux-x64"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(dir, V2, "idnet-client-linux-x64"), new byte[] { 2 });
        using var state = new DownloadsState(dir);

        Assert.Equal(V2, state.Current.Latest!.Version);

        // the prune step, replayed on disk: the older dir is deleted and the manifest rewritten without its entry
        Directory.Delete(Path.Combine(dir, V1), recursive: true);
        WriteManifest(dir, V2);

        await WaitUntil(() => state.Current.Versions.Count == 1);
        Assert.Equal(V2, state.Current.Latest!.Version);
    }

    [Fact]
    public async Task DirMissingAtConstruction_IsNotWatched()
    {
        var dir = FreshDir(); // deliberately not created — the constructor must not throw on it
        using var state = new DownloadsState(dir);
        Assert.True(state.Current.IsEmpty);

        Directory.CreateDirectory(dir);
        WriteManifest(dir, V1);

        await Task.Delay(1500); // longer than the watch debounce — nothing may pick this up, by design
        Assert.True(state.Current.IsEmpty, "a dir absent at construction is deliberately not watched");
    }

    private static string FreshDir() => Path.Combine(Path.GetTempPath(), $"idnet-dlwatch-{Guid.NewGuid():N}");

    private static void WriteManifest(string dir, string latest, params string[] olderVersions)
    {
        var versions = new List<DownloadVersionEntry> { Entry(latest) };
        versions.AddRange(olderVersions.Select(Entry));
        var tmp = Path.Combine(dir, $".manifest-tmp-{Guid.NewGuid():N}");
        File.WriteAllText(tmp, new DownloadsManifest { Latest = latest, Versions = versions }.ToJson());
        File.Move(tmp, Path.Combine(dir, "manifest.json"), overwrite: true);
    }

    private static DownloadVersionEntry Entry(string version) => new()
    {
        Version = version,
        Artifacts = new List<DownloadArtifact>
        {
            new()
            {
                Platform = "linux-x64",
                File = "idnet-client-linux-x64",
                Sha256 = Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3 })).ToLowerInvariant(),
                Size = 3,
            },
        },
    };

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 50; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.True(condition(), "the debounced watch reload did not observe the external change in time");
    }

    [Fact] // spec #278: a hand-edited manifest poisons the reload the FS-watcher fires on its Timer thread — must degrade, not die
    public async Task HostileManifest_HotSwap_SurvivesTheDebouncedWatcher()
    {
        var dir = FreshDir();
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, V1));
        File.WriteAllBytes(Path.Combine(dir, V1, "idnet-client-linux-x64"), new byte[] { 1 });
        WriteManifest(dir, V1);
        using var state = new DownloadsState(dir);
        Assert.Equal(V1, state.Current.Latest!.Version);

        File.WriteAllText(Path.Combine(dir, "manifest.json"), "{\"latest\":null,\"versions\":[null]}");

        await WaitUntil(() => state.Current.IsEmpty); // the timer-thread Reload() survived the poison and swapped in the empty catalog
        Assert.Null(state.Current.Latest);
    }
}
