using System.Net;
using System.Net.Sockets;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>NetworkStore (plan T2): networks.json persistence, id/subnet/PSK allocation, and the INetworkAdmin
/// write path the web UI drives. File-backed cases use a temp file; the store is the single writer of it.</summary>
public class NetworkStoreTests
{
    private static readonly byte[] DefaultPsk = Convert.FromHexString("00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff");

    private static string TempPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"idnet-networks-{Guid.NewGuid():N}.json");
        return path;
    }

    [Fact]
    public void Create_Allocates_SlugId_RandomPsk_And_UniqueSubnet()
    {
        var store = new NetworkStore(null, DefaultPsk);
        var first = store.Create("Home net");
        Assert.Equal(("home-net", "100.65.1.0/24"), (first.NetworkId, first.Subnet));

        var second = store.Create("work");
        Assert.Equal(("work", "100.65.2.0/24"), (second.NetworkId, second.Subnet)); // different name -> different id -> next subnet

        // The default network is always present and carries the legacy PSK/subnet.
        var def = Assert.Single(store.Snapshot(), n => n.Id == NetworkInfo.DefaultNetworkId);
        Assert.Equal(NetworkStore.DefaultSubnet, def.Subnet);
        Assert.Equal(DefaultPsk, def.Psk);
    }

    [Fact]
    public void Create_Rejects_Duplicate_Name_But_Allows_Distinct_Slugs()
    {
        var store = new NetworkStore(null, DefaultPsk);
        store.Create("Home net");
        Assert.Throws<ArgumentException>(() => store.Create("home net")); // same normalized name -> 409 upstream
        var other = store.Create("home-net-2026"); // different name, its own slug
        Assert.Equal("home-net-2026", other.NetworkId);
    }

    [Theory]
    [InlineData("  Home -- Net!! ", "home-net")]
    [InlineData("work", "work")]
    [InlineData("!!!", "net")] // no usable characters -> fallback id
    public void Slugify_Maps_Display_Names_To_Safe_Labels(string name, string expected) =>
        Assert.Equal(expected, NetworkStore.Slugify(name));

    [Fact]
    public void Slugify_Truncates_To_A_Safe_Label_Length()
    {
        var longName = "a" + new string('x', 60);
        var slug = NetworkStore.Slugify(longName);
        Assert.True(NetworkInfo.IsSafeLabel(slug) && slug.Length <= 32 && slug.StartsWith("axx"), $"got '{slug}'");
    }

    [Fact]
    public void Persistence_Survives_Reload_And_File_Default_Psk_Wins()
    {
        var path = TempPath();
        try
        {
            NetworkInfo created = default!;
            var first = new NetworkStore(path, DefaultPsk);
            created = first.Create("office");
            Assert.True(File.Exists(path));

            // Reload with a DIFFERENT default PSK: the file's persisted "default" row wins over the argument,
            // and the created network (id/psk/subnet) comes back intact.
            var second = new NetworkStore(path, new byte[32]);
            var loaded = second.Snapshot().First(n => n.Id == created.NetworkId);
            Assert.Equal((created.Name, created.Subnet), (loaded.Name, loaded.Subnet));
            var pskRow = second.CreateDeviceConfig(created.NetworkId, "phone", serverHost: "vps.example.com");
            Assert.Equal(Convert.ToHexString(loaded.Psk).ToLowerInvariant(), pskRow.PskHex);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Ctor_Rejects_Corrupt_Or_Garbage_Files()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json");
            Assert.ThrowsAny<Exception>(() => new NetworkStore(path, DefaultPsk));

            File.WriteAllText(path, """{"networks":[{"id":"ok","name":"x","pskHex":"00","subnet":"10.0.0.0/33"}]}""");
            Assert.ThrowsAny<Exception>(() => new NetworkStore(path, DefaultPsk)); // /33 is not a valid overlay prefix

            File.WriteAllText(path, """{"networks":[{"id":"a","name":"x","pskHex":"00","subnet":"100.65.1.0/24"},{"id":"a","name":"y","pskHex":"00","subnet":"100.65.2.0/24"}]}""");
            Assert.ThrowsAny<Exception>(() => new NetworkStore(path, DefaultPsk)); // duplicate id
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Rename_Changes_Name_Only_Delete_Refuses_Default_And_Unknown()
    {
        var store = new NetworkStore(null, DefaultPsk);
        var n = store.Create("lab");
        var renamed = store.Rename(n.NetworkId, "Lab (renamed)");
        Assert.Equal(("Lab (renamed)", n.Subnet), (renamed.Name, renamed.Subnet));

        Assert.False(store.Delete(NetworkInfo.DefaultNetworkId)); // the legacy network is never deletable
        Assert.False(store.Delete("nope"));
        Assert.True(store.Delete(n.NetworkId));
        Assert.DoesNotContain(store.Snapshot(), x => x.Id == n.NetworkId);
    }

    [Fact]
    public void CreateDeviceConfig_Emits_Parsable_Config_Bound_To_Network()
    {
        var store = new NetworkStore(null, DefaultPsk, tcpPort: 7500, udpPort: 7501);
        var n = store.Create("office");
        var hosted = store.Snapshot().First(x => x.Id == n.NetworkId);
        var cfg = store.CreateDeviceConfig(n.NetworkId, "phone", stealth: true, serverHost: "vps.example.com");

        Assert.Equal(("office", "vps.example.com", "phone"), (cfg.Network, cfg.Server, cfg.Name));
        Assert.Equal((7500, 7501, true), (cfg.TcpPort, cfg.UdpPort, cfg.Stealth));
        Assert.Equal(Convert.ToHexString(hosted.Psk).ToLowerInvariant(), cfg.PskHex);

        // The config round-trips through the client-side parser (this is what `up --config` and Android import do).
        var reparsed = ClientConfig.Parse(cfg.ToJson());
        Assert.Equal(n.NetworkId, reparsed.Network);

        Assert.Throws<ArgumentException>(() => store.CreateDeviceConfig("nope", "phone", serverHost: "h")); // unknown network
        Assert.Throws<ArgumentException>(() => store.CreateDeviceConfig("office", "Bad_Name", serverHost: "h")); // not a DNS-safe label
        Assert.Throws<ArgumentException>(() => store.CreateDeviceConfig("office", "phone", serverHost: null)); // host is required
    }
}
