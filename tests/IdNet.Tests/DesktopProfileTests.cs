using IdNet.Core;
using IdNet.Desktop;
using Xunit;

namespace IdNet.Tests;

/// <summary>The desktop client's profile store (the Linux port of the Android ProfileStore): the JSON roundtrip,
/// the one-time-config import (the config IS the credential — its identity fields must be preserved verbatim),
/// and unique naming. The store path is explicit so tests never touch the real user profile.</summary>
public class DesktopProfileTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), "idnet-test-" + Guid.NewGuid().ToString("N") + ".json");

    private static ClientConfig Cfg(string name = "office-pc", string clientId = "c-1", string? nodeKey = null) => new()
    {
        Server = "192.0.2.50",
        TcpPort = 7443,
        UdpPort = 7443,
        PskHex = Convert.ToHexString(new byte[32]).ToLowerInvariant(),
        Stealth = true,
        Name = name,
        Dns = ["9.9.9.9"],
        Network = "work",
        ClientId = clientId,
        NodeKeyHex = nodeKey ?? Convert.ToHexString(new byte[32]).ToLowerInvariant(),
    };

    [Fact]
    public void Missing_File_Yields_One_Empty_Profile()
    {
        var (profiles, active, _) = ProfileStore.Load(TempPath());
        Assert.Single(profiles);
        Assert.Equal(profiles[0].Id, active);
        Assert.Equal("default", profiles[0].Name);
    }

    [Fact]
    public void Save_Then_Load_Roundtrips_Profiles_And_Active()
    {
        var path = TempPath();
        try
        {
            var p1 = new Profile { Name = "a", Host = "192.0.2.1", PskHex = "00", Stealth = true };
            var p2 = new Profile { Name = "b", Host = "192.0.2.2", Dns = ["1.1.1.1", "8.8.8.8"] };
            ProfileStore.Save([p1, p2], p2.Id, null, path);

            var (loaded, active, _) = ProfileStore.Load(path);
            Assert.Equal(2, loaded.Count);
            Assert.Equal(p2.Id, active);
            Assert.Equal("b", loaded[1].Name);
            Assert.Equal(2, loaded[1].Dns.Count);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void New_Profile_Has_DoH_Off_With_A_Direct_Route()
    {
        var p = new Profile();
        Assert.False(p.DohEnabled);
        Assert.Equal("", p.DohUrl);
        Assert.Equal("direct", p.DohRoute);
    }

    [Fact]
    public void DoH_Fields_Roundtrip_Through_The_Store()
    {
        var path = TempPath();
        try
        {
            var p = new Profile
            {
                Name = "doh",
                Host = "192.0.2.3",
                PskHex = "00",
                DohEnabled = true,
                DohUrl = "https://cloudflare-dns.com/dns-query",
                DohRoute = "tunnel",
            };
            ProfileStore.Save([p], p.Id, null, path);

            var (loaded, _, _) = ProfileStore.Load(path);
            Assert.True(loaded[0].DohEnabled);
            Assert.Equal("https://cloudflare-dns.com/dns-query", loaded[0].DohUrl);
            Assert.Equal("tunnel", loaded[0].DohRoute);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Corrupt_File_Reseed_To_A_Fresh_Default()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json at all");
            var (profiles, _, _) = ProfileStore.Load(path);
            Assert.Single(profiles);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FromClientConfig_Copies_The_Credential_Material_Verbatim()
    {
        var cfg = Cfg();
        var p = ProfileStore.FromClientConfig(cfg);
        Assert.Equal(cfg.NodeKeyHex, p.NodeKeyHex);
        Assert.Equal(cfg.ClientId, p.ClientId);
        Assert.Equal(cfg.Network, p.Network);
        Assert.Equal(cfg.Name, p.Name);
        Assert.Equal(cfg.Server, p.Host);
        Assert.True(p.Stealth);
        Assert.Equal(["9.9.9.9"], p.Dns);
    }

    [Fact]
    public void UniqueName_Suffixes_Collisions()
    {
        var list = new List<Profile> { new() { Name = "x" }, new() { Name = "x-2" } };
        Assert.Equal("x-3", ProfileStore.UniqueName(list, "x"));
        Assert.Equal("y", ProfileStore.UniqueName(list, "y"));
    }

    [Fact]
    public void Import_Updates_The_Same_Device_In_Place_Rather_Than_Duplicating()
    {
        var path = TempPath();
        try
        {
            var app = new DesktopApp(path);
            var first = app.ImportConfig(Cfg("office-pc", "c-1").ToJson());
            var second = app.ImportConfig(Cfg("renamed", "c-1").ToJson()); // same clientId, new display name
            Assert.Equal(first.Id, second.Id);
            Assert.Equal("renamed", second.Name);

            var (profiles, active, _) = ProfileStore.Load(path);
            Assert.Equal(2, profiles.Count); // the default + the imported device
            Assert.Equal(second.Id, active);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Hand_Edit_Preserves_Imported_Identity()
    {
        var path = TempPath();
        try
        {
            var app = new DesktopApp(path);
            var imported = app.ImportConfig(Cfg("office-pc", "c-1").ToJson());
            var edited = app.UpsertProfile(new Profile
            {
                Id = imported.Id,
                Name = "office-pc",
                Host = "192.0.2.99",
                PskHex = imported.PskHex,
                NodeKeyHex = "deadbeef", // must NOT override the imported key
                ClientId = "something-else",
            });
            Assert.Equal(imported.NodeKeyHex, edited.NodeKeyHex);
            Assert.Equal(imported.ClientId, edited.ClientId);
            Assert.Equal("192.0.2.99", edited.Host);
        }
        finally { File.Delete(path); }
    }
}
