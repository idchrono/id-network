using IdNet.Core.Coordination;
using Xunit;

namespace IdNet.Tests;

/// <summary>NetworkStore (single-network): the networks.json persistence — the default row's PSK plus the fixed
/// subnet. File-backed cases use a temp file; the store is the single writer of it.</summary>
public class NetworkStoreTests
{
    private static readonly byte[] DefaultPsk = Convert.FromHexString("00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff");

    private static string TempPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"idnet-networks-{Guid.NewGuid():N}.json");
        return path;
    }

    [Fact]
    public void Snapshot_Yields_The_Default_Network_With_The_Given_Psk()
    {
        var store = new NetworkStore(null, DefaultPsk);
        var def = store.Snapshot();
        Assert.Equal((NetworkInfo.DefaultNetworkId, NetworkStore.DefaultSubnet), (def.Id, def.Subnet));
        Assert.Equal(DefaultPsk, def.Psk);
    }

    [Fact]
    public void Persistence_Survives_Reload_And_File_Default_Psk_Wins()
    {
        var path = TempPath();
        try
        {
            var first = new NetworkStore(path, DefaultPsk);
            Assert.True(File.Exists(path));

            // Reload with a DIFFERENT default PSK: the file's persisted "default" row wins over the argument.
            var second = new NetworkStore(path, new byte[32]);
            var loaded = second.Snapshot();
            Assert.Equal(DefaultPsk, loaded.Psk);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Ctor_Persists_Minted_Default_Row_When_File_Absent()
    {
        // Plan container-deploy (backups prerequisite): a fresh single-network server must have its minted
        // default PSK on disk at first boot — before any web-UI mutation — or a backup captures nothing.
        var path = TempPath();
        try
        {
            new NetworkStore(path, DefaultPsk);
            Assert.True(File.Exists(path), "networks.json must appear at first boot when the ctor minted the default row");

            var reloaded = new NetworkStore(path, new byte[32]); // a different PSK argument — the file's row wins
            var def = reloaded.Snapshot();
            Assert.Equal(DefaultPsk, def.Psk);
            Assert.Equal(NetworkStore.DefaultSubnet, def.Subnet);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Ctor_Leaves_Existing_Default_Row_Untouched()
    {
        var path = TempPath();
        try
        {
            // a persisted default PSK different from the constructor's argument
            File.WriteAllText(path,
                """{"networks":[{"id":"default","name":"Default","pskHex":"ff11","subnet":"100.64.0.0/16"}]}""");
            var store = new NetworkStore(path, DefaultPsk);
            var def = store.Snapshot();
            Assert.Equal(Convert.FromHexString("ff11"), def.Psk); // the file's row wins
            // the ctor rewrote nothing: the on-disk bytes are exactly what was there
            var text = File.ReadAllText(path);
            Assert.Contains("\"ff11\"", text);
            Assert.DoesNotContain(Convert.ToHexString(DefaultPsk).ToLowerInvariant(), text);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Extra_Content_In_File_Does_Not_Crash_Load()
    {
        // Rows other than "default" and unknown keys are simply not used: the default row's PSK wins, the subnet is fixed.
        var path = TempPath();
        try
        {
            File.WriteAllText(path,
                """{"version":2,"networks":[{"id":"default","name":"Default","pskHex":"ff11","subnet":"100.65.0.0/24","extra":1},{"id":"office","name":"Office","pskHex":"aa22","subnet":"100.65.1.0/24"}]}""");
            var def = new NetworkStore(path, DefaultPsk).Snapshot();
            Assert.Equal(Convert.FromHexString("ff11"), def.Psk);
            Assert.Equal((NetworkInfo.DefaultNetworkId, NetworkStore.DefaultSubnet), (def.Id, def.Subnet));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Ctor_Rejects_Corrupt_Files_And_Garbage_Default_Psk()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json");
            Assert.ThrowsAny<Exception>(() => new NetworkStore(path, DefaultPsk));

            File.WriteAllText(path, """{"networks":[{"id":"default","name":"Default","pskHex":"zz","subnet":"100.64.0.0/16"}]}""");
            Assert.ThrowsAny<Exception>(() => new NetworkStore(path, DefaultPsk)); // garbage default PSK hex fails loud
        }
        finally { File.Delete(path); }
    }
}
