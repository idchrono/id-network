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

    private static ClientConfig Cfg(string name = "office-pc", string clientId = "c-1", string? nodeKey = null, string? serverPub = null) => new()
    {
        Server = "192.0.2.50",
        TcpPort = 7443,
        UdpPort = 7443,
        ServerPubHex = serverPub ?? new string('e', 64),
        Name = name, // no Stealth: the profile has no such field (sealing is unconditional)
        Network = "work",
        ClientId = clientId,
        NodeKeyHex = nodeKey ?? Convert.ToHexString(new byte[32]).ToLowerInvariant(),
    };

    [Fact]
    public void Missing_File_Yields_An_Empty_List_And_No_Selection()
    {
        // Plan #20 (import-only profiles): nothing is seeded — a fresh install has no profile until a config is imported.
        var (profiles, active) = ProfileStore.Load(TempPath());
        Assert.Empty(profiles);
        Assert.Null(active);
    }

    [Fact]
    public void Empty_Profiles_File_Yields_An_Empty_List_And_No_Selection()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"Profiles":[]}""");
            var (profiles, active) = ProfileStore.Load(path);
            Assert.Empty(profiles);
            Assert.Null(active);

            File.WriteAllText(path, """{"Profiles":[],"Active":"gone"}"""); // a stale selection naming no profile is dropped too
            (profiles, active) = ProfileStore.Load(path);
            Assert.Empty(profiles);
            Assert.Null(active);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Legacy_Blank_Seed_Is_Dropped_On_Load_While_A_Profile_With_A_Host_Is_Kept()
    {
        // Older builds seeded a blank "default" profile (no node key, no host) into an empty store; it can never connect, so
        // the load rule drops it. A hand-made profile that does carry a host stays (it keeps working until deleted).
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """
            {"Profiles":[{"Id":"seed","Name":"default","Host":"","TcpPort":7443,"UdpPort":7443,"PskHex":"","NodeKeyHex":"","ClientId":"","Network":"","DeviceName":""},{"Id":"hand","Name":"office","Host":"192.0.2.10","TcpPort":7443,"UdpPort":7443,"PskHex":"00","NodeKeyHex":"","ClientId":"","Network":"","DeviceName":""}],"Active":"seed"}
            """);
            var (profiles, active) = ProfileStore.Load(path);
            var kept = Assert.Single(profiles);
            Assert.Equal("hand", kept.Id);
            Assert.Equal("hand", active); // the stored selection named the dropped seed — the first remaining profile takes over

            File.WriteAllText(path, """
            {"Profiles":[{"Id":"seed","Name":"default","Host":" ","NodeKeyHex":""}],"Active":"seed"}
            """);
            (profiles, active) = ProfileStore.Load(path); // a store holding ONLY the blank seed loads as empty
            Assert.Empty(profiles);
            Assert.Null(active);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Deleting_The_Last_Profile_Leaves_An_Empty_List_And_No_Selection()
    {
        var path = TempPath();
        try
        {
            var app = new DesktopApp(path, accessRulesPath: TempPath(), connectionStatePath: TempPath(), updateSettingsPath: TempPath()); // temp files — keep the test off ~/.config/idnet
            var imported = app.ImportConfig(Cfg().ToJson());
            Assert.Equal(imported.Id, app.ActiveProfile?.Id);

            Assert.True(app.DeleteProfile(imported.Id));
            Assert.Null(app.ActiveProfile); // no blank profile is re-seeded…
            var (profiles, active) = ProfileStore.Load(path);
            Assert.Empty(profiles);         // …neither in memory nor on disk
            Assert.Null(active);
            Assert.Null(app.SetSelection(null)); // keeping "no selection" with an empty store is fine, not an error
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Deleting_The_Active_Profile_Selects_The_Next_Remaining_One()
    {
        var path = TempPath();
        try
        {
            var app = new DesktopApp(path, accessRulesPath: TempPath(), connectionStatePath: TempPath(), updateSettingsPath: TempPath()); // temp files — keep the test off ~/.config/idnet
            var first = app.ImportConfig(Cfg("a", "c-1", nodeKey: new string('1', 64)).ToJson());
            var second = app.ImportConfig(Cfg("b", "c-2", nodeKey: new string('2', 64)).ToJson()); // the import makes it active

            Assert.True(app.DeleteProfile(second.Id));
            Assert.Equal(first.Id, app.ActiveProfile?.Id);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Connect_With_No_Profiles_Asks_For_An_Import()
    {
        var app = new DesktopApp(TempPath(), accessRulesPath: TempPath(), connectionStatePath: TempPath(), updateSettingsPath: TempPath()); // temp files — keep the test off ~/.config/idnet
        Assert.Equal("no profile — import a config first", app.RequestConnect());
        Assert.Equal("no profile — import a config first", app.RequestConnect(""));
        Assert.Equal("unknown profile 'x'", app.RequestConnect("x")); // an explicit id still names what is missing
        Assert.False(app.ConnectionState.ConnectOnStart);             // a refused connect marks no desire
    }

    [Theory]
    [InlineData("")]                 // missing — e.g. a profile from a build that stored a PSK instead
    [InlineData("zz")]               // not hex
    [InlineData("abcd")]             // hex, but not a 32-byte X25519 key
    public void Connect_With_A_Missing_Or_Malformed_Server_Key_Is_Refused_With_A_Clear_Error(string serverPubHex)
    {
        // Plan per-client-keys: the server's static public key replaced the PSK as the profile's connect prerequisite — the
        // session handshake cannot start without it, so connect refuses up front and points at the fix (a fresh import).
        var app = new DesktopApp(TempPath(), accessRulesPath: TempPath(), connectionStatePath: TempPath(), updateSettingsPath: TempPath()); // temp files — keep the test off ~/.config/idnet
        var p = app.AddProfile(new Profile
        {
            Name = "office",
            Host = "192.0.2.10",
            ServerPubHex = serverPubHex,
            NodeKeyHex = new string('b', 64),
            Network = "work",
        });
        Assert.Equal("profile 'office': missing or malformed server key — import a fresh config from the server's web ui", app.RequestConnect(p.Id));
        Assert.False(app.ConnectionState.ConnectOnStart); // refused before anything starts
    }

    [Fact]
    public void Save_Then_Load_Roundtrips_Profiles_And_Active()
    {
        var path = TempPath();
        try
        {
            var p1 = new Profile { Name = "a", Host = "192.0.2.1", ServerPubHex = new string('e', 64) };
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
    public void Old_Format_Profile_File_With_Dns_And_Doh_Fields_Loads_And_Drops_Them()
    {
        // Plan server-controlled-dns: an old-format profiles.json that still carries per-profile
        // dns + doh.* must load cleanly — the unknown fields are ignored and gone after the next save.
        var path = TempPath();
        try
        {
            // The store's own shape (PascalCase, per ProfileStore.FileShape) with the pre-feature fields still present
            // — including the brief per-profile DnsMode/DohProvider of 24f9267 (moved to routing.json 2026-10-08).
            var oldFormat = """
            {"Profiles":[{"Id":"p1","Name":"old","Host":"192.0.2.3","TcpPort":7443,"UdpPort":7443,"PskHex":"00","FullTunnel":true,"ProxyPort":1080,"Stealth":true,"Dns":["9.9.9.9"],"LocalSubnets":["192.168.1.0/24"],"DohUrl":"https://cloudflare-dns.com/dns-query","DohRoute":"tunnel","DohEnabled":true,"DnsMode":"gateway","DohProvider":"google","NodeKeyHex":"","ClientId":"","Network":"","DeviceName":""}],"Active":"p1","Mode":"extended"}
            """;
            File.WriteAllText(path, oldFormat);
            var (loaded, active) = ProfileStore.Load(path);
            Assert.Single(loaded);
            Assert.Equal("p1", active);
            Assert.Equal("old", loaded[0].Name);
            Assert.Equal("192.0.2.3", loaded[0].Host);

            ProfileStore.Save(loaded, active, path); // the next save rewrites the file without the old fields
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("\"Dns\"", raw);      // the old per-profile resolver list…
            Assert.DoesNotContain("\"DohUrl\"", raw);   // …and the old doh* keys are gone —
            Assert.DoesNotContain("\"DohRoute\"", raw);
            Assert.DoesNotContain("\"DohEnabled\"", raw);
            Assert.DoesNotContain("\"DnsMode\"", raw);    // DNS egress moved to routing.json (RoutingSettings) too —
            Assert.DoesNotContain("\"DohProvider\"", raw); // profiles carry no DNS keys at all any more
            Assert.DoesNotContain("FullTunnel", raw); // the per-profile mode is gone for good — every connection is full tunnel now
            Assert.DoesNotContain("LocalSubnets", raw); // LAN bypass moved to routing.json (RoutingSettings) — not a profile field anymore
            Assert.DoesNotContain("\"Mode\"", raw);    // the selectable tunnel mode no longer exists at all
            Assert.DoesNotContain("PskHex", raw);      // plan per-client-keys: the legacy network PSK is ignored on read and never written back
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Old_Format_Profile_File_With_Stealth_False_Loads_And_Drops_The_Field()
    {
        // Plan control-channel-stealth-always-on: Stealth left the Profile shape, but an on-disk profiles.json written
        // in the old format still carries it (here even as FALSE). It must load cleanly — the unknown key is ignored,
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

            ProfileStore.Save(loaded, active, path); // the next save rewrites without the old field
            Assert.DoesNotContain("tealth", File.ReadAllText(path)); // neither "Stealth" nor any casing survives
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Corrupt_File_Yields_An_Empty_List_And_No_Selection()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json at all");
            var (profiles, active) = ProfileStore.Load(path);
            Assert.Empty(profiles);
            Assert.Null(active);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FromClientConfig_Copies_The_Credential_Material_Verbatim()
    {
        var cfg = Cfg();
        var p = ProfileStore.FromClientConfig(cfg);
        Assert.Equal(cfg.NodeKeyHex, p.NodeKeyHex);
        Assert.Equal(cfg.ServerPubHex, p.ServerPubHex);
        Assert.Equal(cfg.ClientId, p.ClientId);
        Assert.Equal(cfg.Network, p.Network);
        Assert.Equal(cfg.Name, p.Name);
        Assert.Equal(cfg.Server, p.Host);
        // The config's stealth flag is NOT copied any more (plan control-channel-stealth-always-on): sealing is
        // unconditional and a profile cannot carry an opt-out — even though this old-shape cfg still has it.
    }

    [Fact]
    public void Old_Format_Config_With_Dns_Imports_Cleanly()
    {
        // Plan server-controlled-dns: an OLD one-time config that still carries "dns" imports fine (unknown
        // field ignored) — the profile simply has no resolver settings; the server delivers DNS now.
        var app = new DesktopApp(TempPath(), accessRulesPath: TempPath(), updateSettingsPath: TempPath()); // temp rule file — keep the test off ~/.config/idnet
        var json = JsonSerializer.Serialize(new
        {
            server = "192.0.2.50",
            tcpPort = 7443,
            udpPort = 7443,
            pskHex = Convert.ToHexString(new byte[32]).ToLowerInvariant(),
            serverPubHex = new string('e', 64),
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
            var app = new DesktopApp(path, accessRulesPath: TempPath(), updateSettingsPath: TempPath()); // temp rule file — keep the test off ~/.config/idnet
            var first = app.ImportConfig(Cfg("office-pc", "c-1").ToJson());
            var second = app.ImportConfig(Cfg("renamed", "c-1").ToJson()); // same clientId, new display name
            Assert.Equal(first.Id, second.Id);
            Assert.Equal("renamed", second.Name);

            var (profiles, active) = ProfileStore.Load(path);
            Assert.Single(profiles); // only the imported device — no seeded default beside it
            Assert.Equal(second.Id, active);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Import_Stores_ServerPubHex_On_The_Profile_And_A_Reimport_Replaces_It()
    {
        // Plan per-client-keys #17: the profile keeps the server's static public key from the config (the session
        // handshake's remote static); re-importing the same device (e.g. after the server key changed) refreshes it.
        var path = TempPath();
        try
        {
            var app = new DesktopApp(path, accessRulesPath: TempPath(), connectionStatePath: TempPath(), updateSettingsPath: TempPath()); // temp files — keep the test off ~/.config/idnet
            var keyA = new string('1', 64);
            var keyB = new string('2', 64);
            var imported = app.ImportConfig(Cfg("office-pc", "c-1", serverPub: keyA).ToJson());
            Assert.Equal(keyA, imported.ServerPubHex);
            Assert.Equal(keyA, Assert.Single(ProfileStore.Load(path).Profiles).ServerPubHex); // persisted

            var again = app.ImportConfig(Cfg("office-pc", "c-1", serverPub: keyB).ToJson()); // same device, reissued config
            Assert.Equal(imported.Id, again.Id);
            Assert.Equal(keyB, again.ServerPubHex);
            Assert.Equal(keyB, Assert.Single(ProfileStore.Load(path).Profiles).ServerPubHex);
        }
        finally { File.Delete(path); }
    }

    // ---- plan #38: downloadsUrl is gone from configs; v1 profiles seed the update-source list once ------------------------

    private const string KeyA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string KeyB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    /// <summary>A profiles.json exactly as a v1 (#28) client wrote it: PascalCase profiles, the legacy DownloadsUrl key where the
    /// imported config carried one.</summary>
    private static string V1Profile(string id, string serverPub, string? downloadsUrl) =>
        $$"""{"Id":"{{id}}","Name":"{{id}}","Host":"192.0.2.4","TcpPort":7443,"UdpPort":7443,"ServerPubHex":"{{serverPub}}","NodeKeyHex":"{{new string('0', 64)}}","ClientId":"c-{{id}}","Network":"work","DeviceName":"{{id}}"{{(downloadsUrl is null ? "" : $",\"DownloadsUrl\":\"{downloadsUrl}\"")}}}""";

    private static DesktopApp UpgradedApp(string profiles, string updates) =>
        new(profiles, accessRulesPath: TempPath(), connectionStatePath: TempPath(), updateSettingsPath: updates,
            manifestFetcher: _ => Task.FromResult<string?>(null)); // the start-of-life check must not leave the machine

    [Fact]
    public void Upgrade_Seeds_Each_Profiles_Downloads_Root_As_A_Server_Source_Once_And_Keeps_AutoUpdate()
    {
        var (profiles, updates) = (TempPath(), TempPath());
        try
        {
            File.WriteAllText(profiles, $$"""{"Profiles":[{{V1Profile("p1", KeyA, "https://a.example/downloads/")}},{{V1Profile("p2", KeyB, "https://B.example/downloads")}}],"Active":"p2"}""");
            File.WriteAllText(updates, """{ "autoUpdate": true }"""); // v1 update-settings.json: no sources key

            var app = UpgradedApp(profiles, updates);
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(updates));
                var root = doc.RootElement;
                Assert.True(root.GetProperty("autoUpdate").GetBoolean());
                var sources = root.GetProperty("sources").EnumerateArray()
                    .Select(e => (e.GetProperty("url").GetString(), e.GetProperty("kind").GetString(), e.GetProperty("serverKey").GetString())).ToList();
                Assert.Equal([("https://a.example/downloads/", "server", KeyA), ("https://b.example/downloads/", "server", KeyB)], sources);
                Assert.Equal("https://b.example/downloads/", root.GetProperty("selectedSource").GetString()); // the ACTIVE profile's root, not the first

                app.UpdateSettings.Remove("https://a.example/downloads/"); // the user prunes the list after the upgrade
            }
            finally { app.Dispose(); }

            var restarted = UpgradedApp(profiles, updates); // the legacy roots are still in profiles.json — they must not come back
            try
            {
                Assert.Equal(["https://b.example/downloads/"], restarted.UpdateSettings.Sources.Select(x => x.Url));
                Assert.Equal("https://b.example/downloads/", restarted.UpdateSettings.SelectedSource);
            }
            finally { restarted.Dispose(); }
        }
        finally { File.Delete(profiles); File.Delete(updates); }
    }

    [Fact]
    public void Upgrade_Selects_The_First_Root_When_The_Active_Profile_Has_None()
    {
        var (profiles, updates) = (TempPath(), TempPath());
        try
        {
            File.WriteAllText(profiles, $$"""{"Profiles":[{{V1Profile("p1", KeyA, "https://a.example/downloads/")}},{{V1Profile("p2", KeyB, null)}}],"Active":"p2"}""");
            var app = UpgradedApp(profiles, updates); // no update-settings.json at all: a v1 machine that never touched the switch
            try
            {
                Assert.Equal([new UpdateSource("https://a.example/downloads/", UpdateSourceKind.Server, KeyA)], app.UpdateSettings.Sources);
                Assert.Equal("https://a.example/downloads/", app.UpdateSettings.SelectedSource);
                Assert.False(app.UpdateSettings.AutoUpdate);
            }
            finally { app.Dispose(); }
        }
        finally { File.Delete(profiles); File.Delete(updates); }
    }

    [Fact]
    public void Upgrade_Without_Legacy_Roots_Persists_An_Empty_Initialized_List()
    {
        var (profiles, updates) = (TempPath(), TempPath());
        try
        {
            File.WriteAllText(profiles, $$"""{"Profiles":[{{V1Profile("p1", KeyA, null)}}],"Active":"p1"}""");
            File.WriteAllText(updates, """{ "autoUpdate": true }""");
            UpgradedApp(profiles, updates).Dispose();

            using var doc = JsonDocument.Parse(File.ReadAllText(updates));
            Assert.Empty(doc.RootElement.GetProperty("sources").EnumerateArray()); // "initialized, empty" — the migration is spent
            Assert.True(doc.RootElement.GetProperty("autoUpdate").GetBoolean());
        }
        finally { File.Delete(profiles); File.Delete(updates); }
    }

    [Fact]
    public void A_V1_Config_Carrying_DownloadsUrl_Imports_And_The_Root_Is_Not_Kept()
    {
        // Configs minted by a #28 server still carry downloadsUrl: the import must succeed, and the value must reach neither the
        // profile store nor the update-source list (the server's root arrives through its announcement instead).
        var (profiles, updates) = (TempPath(), TempPath());
        try
        {
            var app = UpgradedApp(profiles, updates);
            try
            {
                var v1 = Cfg().ToJson().Replace("\"network\"", "\"downloadsUrl\":\"https://updates.example/downloads/\",\"network\"");
                Assert.Contains("downloadsUrl", v1);
                var imported = app.ImportConfig(v1);
                Assert.Equal("office-pc", imported.Name);
                Assert.Null(imported.DownloadsUrl);
                Assert.DoesNotContain("DownloadsUrl", File.ReadAllText(profiles));
                Assert.Empty(app.UpdateSettings.Sources);
            }
            finally { app.Dispose(); }
        }
        finally { File.Delete(profiles); File.Delete(updates); }
    }

    [Fact]
    public void Hand_Edit_Preserves_Imported_Identity()
    {
        // Plan #20 (import-only profiles): the only hand edit is a rename — the server and the identity stay as imported.
        var path = TempPath();
        try
        {
            var app = new DesktopApp(path, accessRulesPath: TempPath(), updateSettingsPath: TempPath()); // temp rule file — keep the test off ~/.config/idnet
            var imported = app.ImportConfig(Cfg("office-pc", "c-1", nodeKey: new string('c', 64)).ToJson());
            var edited = app.RenameProfile(imported.Id, "  laptop  ");
            Assert.NotNull(edited);
            Assert.Equal(imported with { Name = "laptop" }, edited); // trimmed name; every other field (id, host, ports, server key, identity) unchanged

            var (profiles, _) = ProfileStore.Load(path);
            Assert.Equal(edited, Assert.Single(profiles)); // persisted
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Rename_Keeps_Names_Unique_And_Own_Name_Is_A_No_Op()
    {
        var path = TempPath();
        try
        {
            var app = new DesktopApp(path, accessRulesPath: TempPath(), updateSettingsPath: TempPath()); // temp rule file — keep the test off ~/.config/idnet
            var office = app.ImportConfig(Cfg("office", "c-1").ToJson());
            var home = app.ImportConfig(Cfg("home", "c-2", nodeKey: new string('d', 64)).ToJson()); // a distinct device (imports match on identity)

            Assert.Equal("office-2", app.RenameProfile(home.Id, "office")!.Name); // collision with ANOTHER profile → suffix
            Assert.Equal("office", app.RenameProfile(office.Id, "office")!.Name); // its own name → kept, not "office-2"
            Assert.Equal("office-2", app.RenameProfile(home.Id, "office-2")!.Name); // likewise after the suffix

            var (profiles, _) = ProfileStore.Load(path);
            Assert.Equal(["office", "office-2"], profiles.Select(p => p.Name));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Rename_Of_An_Unknown_Profile_Returns_Null()
    {
        var path = TempPath();
        try
        {
            var app = new DesktopApp(path, accessRulesPath: TempPath(), updateSettingsPath: TempPath()); // temp rule file — keep the test off ~/.config/idnet
            app.ImportConfig(Cfg("office", "c-1").ToJson());
            Assert.Null(app.RenameProfile("no-such-id", "x"));
            Assert.Equal("office", Assert.Single(ProfileStore.Load(path).Profiles).Name); // nothing changed
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Rename_To_An_Empty_Name_Is_Rejected(string name)
    {
        var path = TempPath();
        try
        {
            var app = new DesktopApp(path, accessRulesPath: TempPath(), updateSettingsPath: TempPath()); // temp rule file — keep the test off ~/.config/idnet
            var office = app.ImportConfig(Cfg("office", "c-1").ToJson());
            Assert.Throws<ArgumentException>(() => app.RenameProfile(office.Id, name));
            Assert.Equal("office", Assert.Single(ProfileStore.Load(path).Profiles).Name); // the stored name is untouched
        }
        finally { File.Delete(path); }
    }
}
