using System.Text.Json;
using IdNet.Core;
using IdNet.Client;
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
        Network = "work",
        ClientId = clientId,
        NodeKeyHex = nodeKey ?? Convert.ToHexString(new byte[32]).ToLowerInvariant(),
    };

    [Fact]
    public void Missing_File_Yields_One_Empty_Profile()
    {
        var (profiles, active, mode, _) = ProfileStore.Load(TempPath());
        Assert.Single(profiles);
        Assert.Equal(profiles[0].Id, active);
        Assert.Equal("default", profiles[0].Name);
        Assert.Equal(ConnMode.Split, mode);
    }

    [Fact]
    public void Save_Then_Load_Roundtrips_Profiles_Active_And_Mode()
    {
        var path = TempPath();
        try
        {
            var p1 = new Profile { Name = "a", Host = "192.0.2.1", PskHex = "00", Stealth = true };
            var p2 = new Profile { Name = "b", Host = "192.0.2.2" };
            ProfileStore.Save([p1, p2], p2.Id, ConnMode.Full, null, path);

            var (loaded, active, mode, _) = ProfileStore.Load(path);
            Assert.Equal(2, loaded.Count);
            Assert.Equal(p2.Id, active);
            Assert.Equal("b", loaded[1].Name);
            Assert.Equal(ConnMode.Full, mode);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Legacy_Profile_File_With_Dns_And_Doh_Fields_Loads_And_Drops_Them()
    {
        // Plan server-controlled-dns migration: a pre-existing profiles.json that still carries per-profile
        // dns + doh.* must load cleanly — the unknown fields are ignored and gone after the next save.
        var path = TempPath();
        try
        {
            // The store's own shape (PascalCase, per ProfileStore.FileShape) with the pre-feature fields still present.
            var legacy = """
            {"Profiles":[{"Id":"p1","Name":"old","Host":"192.0.2.3","TcpPort":7443,"UdpPort":7443,"PskHex":"00","FullTunnel":true,"ProxyPort":1080,"Stealth":true,"Dns":["9.9.9.9"],"LocalSubnets":["192.168.1.0/24"],"DohUrl":"https://cloudflare-dns.com/dns-query","DohRoute":"tunnel","DohEnabled":true,"NodeKeyHex":"","ClientId":"","Network":"","DeviceName":""}],"Active":"p1"}
            """;
            File.WriteAllText(path, legacy);
            var (loaded, active, _, _) = ProfileStore.Load(path);
            Assert.Single(loaded);
            Assert.Equal("p1", active);
            Assert.Equal("old", loaded[0].Name);
            Assert.Equal("192.0.2.3", loaded[0].Host);

            ProfileStore.Save(loaded, active, ConnMode.Split, null, path); // the next save rewrites the file without the legacy fields
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("dns", raw);
            Assert.DoesNotContain("doh", raw);
            Assert.DoesNotContain("FullTunnel", raw); // the per-profile mode is gone for good — it is the store's "Mode" now
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Chain_Active_Selection_And_Mode_Roundtrip()
    {
        // The selection is a profile id OR a "chain:<id>" chain id; a dangling one falls back to the first profile.
        var path = TempPath();
        try
        {
            var p1 = new Profile { Name = "a", Host = "192.0.2.1", PskHex = "00" };
            var p2 = new Profile { Name = "b", Host = "192.0.2.2", PskHex = "00" };
            var chain = new ChainProfile("c1", "a→b", [p1.Id, p2.Id]);
            ProfileStore.Save([p1, p2], "chain:c1", ConnMode.Full, [chain], path);

            var (loaded, active, mode, chains) = ProfileStore.Load(path);
            Assert.Equal("chain:c1", active);
            Assert.Equal(ConnMode.Full, mode);
            Assert.Single(chains);

            // a chain the file no longer carries is dangling — the selection falls back to the first profile
            ProfileStore.Save(loaded, "chain:gone", ConnMode.Full, [chain], path);
            var (_, active2, _, _) = ProfileStore.Load(path);
            Assert.Equal(p1.Id, active2);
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
            var (profiles, _, _, _) = ProfileStore.Load(path);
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
    }

    [Fact]
    public void Legacy_Config_With_Dns_Imports_Cleanly()
    {
        // Plan server-controlled-dns: an OLD one-time config that still carries "dns" imports fine (unknown
        // field ignored) — the profile simply has no resolver settings; the server delivers DNS now.
        var app = new DesktopApp(TempPath(), accessRulesPath: TempPath()); // temp rule file — keep the test off ~/.config/idnet
        var json = JsonSerializer.Serialize(new
        {
            server = "192.0.2.50", tcpPort = 7443, udpPort = 7443,
            pskHex = Convert.ToHexString(new byte[32]).ToLowerInvariant(), stealth = true,
            name = "office-pc", dns = new[] { "9.9.9.9" }, network = "work",
            clientId = "c-1", nodeKeyHex = Convert.ToHexString(new byte[32]).ToLowerInvariant(),
        });
        var p = app.ImportConfig(json);
        Assert.Equal("office-pc", p.Name);
        Assert.Equal("work", p.Network);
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
            var app = new DesktopApp(path, accessRulesPath: TempPath()); // temp rule file — keep the test off ~/.config/idnet
            var first = app.ImportConfig(Cfg("office-pc", "c-1").ToJson());
            var second = app.ImportConfig(Cfg("renamed", "c-1").ToJson()); // same clientId, new display name
            Assert.Equal(first.Id, second.Id);
            Assert.Equal("renamed", second.Name);

            var (profiles, active, _, _) = ProfileStore.Load(path);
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
            var app = new DesktopApp(path, accessRulesPath: TempPath()); // temp rule file — keep the test off ~/.config/idnet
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
