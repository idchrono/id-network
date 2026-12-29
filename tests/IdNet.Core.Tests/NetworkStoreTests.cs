using System.Text.Json;
using IdNet.Core.Coordination;
using Xunit;

namespace IdNet.Tests;

/// <summary>NetworkStore (single-network): the networks.json persistence — the default row's id / name / fixed subnet,
/// and nothing else (plan per-client-keys #17: no network-wide secret). File-backed cases use a temp file; the store is
/// the single writer of it.</summary>
public class NetworkStoreTests
{
    private static string TempPath()
    {
        var path = Path.Combine(TestTempDir.Create("networks"), $"idnet-networks-{Guid.NewGuid():N}.json");
        return path;
    }

    /// <summary>The property names of every row in the file — the persisted shape.</summary>
    private static string[][] RowKeys(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return [.. doc.RootElement.GetProperty("networks").EnumerateArray().Select(r => r.EnumerateObject().Select(p => p.Name).ToArray())];
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Snapshot_Yields_The_Default_Network()
    {
        var def = new NetworkStore(null).Snapshot();
        Assert.Equal((NetworkInfo.DefaultNetworkId, "Default", NetworkStore.DefaultSubnet), (def.Id, def.Name, def.Subnet));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ctor_Persists_The_Default_Row_At_First_Boot_With_Id_Name_Subnet_Only()
    {
        // Plan container-deploy (backups prerequisite): a fresh server must have its networks.json on disk at first boot —
        // before any web-UI mutation — or a backup captures nothing.
        var path = TempPath();
        try
        {
            _ = new NetworkStore(path);
            Assert.True(File.Exists(path), "networks.json must appear at first boot");
            var row = Assert.Single(RowKeys(path));
            Assert.Equal(["id", "name", "subnet"], row);
            Assert.DoesNotContain("pskHex", File.ReadAllText(path));

            var def = new NetworkStore(path).Snapshot(); // reload
            Assert.Equal((NetworkInfo.DefaultNetworkId, NetworkStore.DefaultSubnet), (def.Id, def.Subnet));
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ctor_Leaves_A_Current_File_Untouched()
    {
        var path = TempPath();
        try
        {
            _ = new NetworkStore(path);
            var before = File.GetLastWriteTimeUtc(path);
            var bytes = File.ReadAllBytes(path);
            File.SetLastWriteTimeUtc(path, before.AddMinutes(-5)); // a rewrite would move the stamp forward again

            _ = new NetworkStore(path);

            Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.Equal(before.AddMinutes(-5), File.GetLastWriteTimeUtc(path));
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Legacy_PskHex_Is_Ignored_On_Read_And_Not_Written_Back()
    {
        // A networks.json from before per-client keys (#17) still carries the retired network PSK. It is ignored on read and
        // the file is rewritten in the current shape at boot, so the old secret leaves the disk (and later backups).
        var path = TempPath();
        try
        {
            File.WriteAllText(path,
                """{"networks":[{"id":"default","name":"Default","pskHex":"ff11","subnet":"100.64.0.0/16"}]}""");
            var def = new NetworkStore(path).Snapshot();
            Assert.Equal((NetworkInfo.DefaultNetworkId, NetworkStore.DefaultSubnet), (def.Id, def.Subnet));

            var text = File.ReadAllText(path);
            Assert.DoesNotContain("pskHex", text);
            Assert.DoesNotContain("ff11", text);
            Assert.Equal(["id", "name", "subnet"], Assert.Single(RowKeys(path)));
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Extra_Content_In_File_Does_Not_Crash_Load()
    {
        // Rows other than "default" and unknown keys are simply not used: the subnet is fixed.
        var path = TempPath();
        try
        {
            File.WriteAllText(path,
                """{"version":2,"networks":[{"id":"default","name":"Default","pskHex":"ff11","subnet":"100.65.0.0/24","extra":1},{"id":"office","name":"Office","pskHex":"aa22","subnet":"100.65.1.0/24"}]}""");
            var def = new NetworkStore(path).Snapshot();
            Assert.Equal((NetworkInfo.DefaultNetworkId, NetworkStore.DefaultSubnet), (def.Id, def.Subnet));
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ctor_Rejects_A_Corrupt_File_Without_Overwriting_It()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json");
            Assert.ThrowsAny<Exception>(() => new NetworkStore(path));
            Assert.Equal("{ not json", File.ReadAllText(path)); // fails loud, never silently regenerated
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void First_Boot_Row_File_Is_Born_0600()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        var path = TempPath();
        try
        {
            _ = new NetworkStore(path); // first boot writes the default row
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // #211: born 0600, not the umask's 0644
        }
        finally { File.Delete(path); }
    }
}
