using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Core.Coordination;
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
        Name = name, // no Stealth: obsolete field ignored by current builds (plan control-channel-stealth-always-on)
        Network = "work",
        ClientId = clientId,
        NodeKeyHex = nodeKey ?? Convert.ToHexString(new byte[32]).ToLowerInvariant(),
    };

    [Fact]
    public void Missing_File_Yields_One_Empty_Profile()
    {
        var (profiles, active) = ProfileStore.Load(TempPath());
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
            var p1 = new Profile { Name = "a", Host = "192.0.2.1", PskHex = "00" };
            var p2 = new Profile { Name = "b", Host = "192.0.2.2" };
            ProfileStore.Save([p1, p2], p2.Id, path);

            var (loaded, active) = ProfileStore.Load(path);
            Assert.Equal(2, loaded.Count);
            Assert.Equal(p2.Id, active);
            Assert.Equal("b", loaded[1].Name);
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
            // The store's own shape (PascalCase, per ProfileStore.FileShape) with the pre-feature fields still present
            // — including the brief per-profile DnsMode/DohProvider of 24f9267 (moved to routing.json 2026-10-08).
            var legacy = """
            {"Profiles":[{"Id":"p1","Name":"old","Host":"192.0.2.3","TcpPort":7443,"UdpPort":7443,"PskHex":"00","FullTunnel":true,"ProxyPort":1080,"Stealth":true,"Dns":["9.9.9.9"],"LocalSubnets":["192.168.1.0/24"],"DohUrl":"https://cloudflare-dns.com/dns-query","DohRoute":"tunnel","DohEnabled":true,"DnsMode":"gateway","DohProvider":"google","NodeKeyHex":"","ClientId":"","Network":"","DeviceName":""}],"Active":"p1","Mode":"extended"}
            """;
            File.WriteAllText(path, legacy);
            var (loaded, active) = ProfileStore.Load(path);
            Assert.Single(loaded);
            Assert.Equal("p1", active);
            Assert.Equal("old", loaded[0].Name);
            Assert.Equal("192.0.2.3", loaded[0].Host);

            ProfileStore.Save(loaded, active, path); // the next save rewrites the file without the legacy fields
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("\"Dns\"", raw);      // the legacy per-profile resolver list…
            Assert.DoesNotContain("\"DohUrl\"", raw);   // …and the legacy doh* keys are gone —
            Assert.DoesNotContain("\"DohRoute\"", raw);
            Assert.DoesNotContain("\"DohEnabled\"", raw);
            Assert.DoesNotContain("\"DnsMode\"", raw);    // DNS egress moved to routing.json (RoutingSettings) too —
            Assert.DoesNotContain("\"DohProvider\"", raw); // profiles carry no DNS keys at all any more
            Assert.DoesNotContain("FullTunnel", raw); // the per-profile mode is gone for good — every connection is full tunnel now
            Assert.DoesNotContain("LocalSubnets", raw); // LAN bypass moved to routing.json (RoutingSettings) — not a profile field anymore
            Assert.DoesNotContain("\"Mode\"", raw);    // the selectable tunnel mode no longer exists at all
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Legacy_Profile_File_With_Stealth_False_Loads_And_Drops_The_Field()
    {
        // Plan control-channel-stealth-always-on: Stealth left the Profile shape, but an on-disk profiles.json written
        // by an older build still carries it (here even as FALSE). It must load cleanly — the unknown key is ignored,
        // so the upgrade cannot lose the user's servers — and be gone after the next save. The session this profile
        // produces seals regardless of the flag (see DesktopAlwaysSealedTests).
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """
            {"Profiles":[{"Id":"p1","Name":"old","Host":"192.0.2.4","TcpPort":7443,"UdpPort":7443,"PskHex":"00","Stealth":false,"NodeKeyHex":"","ClientId":"","Network":"","DeviceName":""}],"Active":"p1"}
            """);
            var (loaded, active) = ProfileStore.Load(path);
            Assert.Single(loaded);
            Assert.Equal("p1", active);
            Assert.Equal("192.0.2.4", loaded[0].Host);

            ProfileStore.Save(loaded, active, path); // the next save rewrites without the legacy field
            Assert.DoesNotContain("tealth", File.ReadAllText(path)); // neither "Stealth" nor any casing survives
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
            var (profiles, _) = ProfileStore.Load(path);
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
        // The config's stealth flag is NOT copied any more (plan control-channel-stealth-always-on): sealing is
        // unconditional and a profile cannot carry an opt-out — even though this old-shape cfg still has it.
    }

    [Fact]
    public void Legacy_Config_With_Dns_Imports_Cleanly()
    {
        // Plan server-controlled-dns: an OLD one-time config that still carries "dns" imports fine (unknown
        // field ignored) — the profile simply has no resolver settings; the server delivers DNS now.
        var app = new DesktopApp(TempPath(), accessRulesPath: TempPath()); // temp rule file — keep the test off ~/.config/idnet
        var json = JsonSerializer.Serialize(new
        {
            server = "192.0.2.50",
            tcpPort = 7443,
            udpPort = 7443,
            pskHex = Convert.ToHexString(new byte[32]).ToLowerInvariant(),
            stealth = true,
            name = "office-pc",
            dns = new[] { "9.9.9.9" },
            network = "work",
            clientId = "c-1",
            nodeKeyHex = Convert.ToHexString(new byte[32]).ToLowerInvariant(),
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

            var (profiles, active) = ProfileStore.Load(path);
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
