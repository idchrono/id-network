using IdNet.Client.App;
using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>The machine-local routing settings store (<c>~/.config/idnet/routing.json</c>): the LAN-bypass subnets,
/// moved out of profiles because they have no server-side meaning. Covers defaults, roundtrip, and the one-time
/// legacy-profiles migration (a pre-move profiles.json must not lose its LocalSubnets on upgrade).</summary>
public class RoutingSettingsTests
{
    private static string TempPath(string tag = "routing") => Path.Combine(Path.GetTempPath(), $"idnet-test-{tag}-{Guid.NewGuid():N}.json");

    [Fact]
    public void Missing_File_Yields_Default_Lan()
    {
        var r = new RoutingSettings(TempPath());
        Assert.Equal(new[] { "192.168.1.0/24" }, r.LocalSubnets);
    }

    [Fact]
    public void Corrupt_File_Reseed_To_Default_Lan()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json at all");
            Assert.Equal(new[] { "192.168.1.0/24" }, new RoutingSettings(path).LocalSubnets);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SetLocalSubnets_Trims_Drops_Empties_And_Roundtrips()
    {
        var path = TempPath();
        try
        {
            new RoutingSettings(path).SetLocalSubnets([" 10.0.0.0/8 ", "192.168.5.0/24", "", "   "]);

            Assert.Equal(new[] { "10.0.0.0/8", "192.168.5.0/24" }, new RoutingSettings(path).LocalSubnets);
            var raw = File.ReadAllText(path); // the store's own shape (PascalCase, like profiles.json)
            Assert.Contains("\"LocalSubnets\":[\"10.0.0.0/8\",\"192.168.5.0/24\"]", raw);

            new RoutingSettings(path).SetLocalSubnets([]); // an explicit empty list is allowed — the user cleared it
            Assert.Empty(new RoutingSettings(path).LocalSubnets);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SeedFromLegacyProfiles_Unionizes_All_Profiles_In_File_Order()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            // The store's own shape (PascalCase) with the pre-move per-profile field still present on two profiles.
            File.WriteAllText(profiles, """
            {"Profiles":[{"Id":"p1","Name":"a","LocalSubnets":["192.168.1.0/24"]},{"Id":"p2","Name":"b","LocalSubnets":["10.0.0.0/8","192.168.1.0/24"]}],"Active":"p2"}
            """);

            RoutingSettings.SeedFromLegacyProfiles(profiles, routing);

            Assert.Equal(new[] { "192.168.1.0/24", "10.0.0.0/8" }, new RoutingSettings(routing).LocalSubnets); // deduped union
        }
        finally { File.Delete(profiles); if (File.Exists(routing)) File.Delete(routing); }
    }

    [Fact]
    public void SeedFromLegacyProfiles_Never_Overwrites_An_Existing_Routing_File()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            new RoutingSettings(routing).SetLocalSubnets(["172.16.0.0/12"]); // the user already configured it on this version
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","LocalSubnets":["192.168.1.0/24"]}]}""");

            RoutingSettings.SeedFromLegacyProfiles(profiles, routing);

            Assert.Equal(new[] { "172.16.0.0/12" }, new RoutingSettings(routing).LocalSubnets);
        }
        finally { File.Delete(profiles); if (File.Exists(routing)) File.Delete(routing); }
    }

    [Fact]
    public void SeedFromLegacyProfiles_Is_A_NoOp_Without_Legacy_Data()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a"}],"Active":"p1"}""");

            RoutingSettings.SeedFromLegacyProfiles(profiles, routing); // nothing to migrate -> no file created

            Assert.False(File.Exists(routing));
            Assert.Equal(new[] { "192.168.1.0/24" }, new RoutingSettings(TempPath()).LocalSubnets); // default still applies
        }
        finally { File.Delete(profiles); if (File.Exists(routing)) File.Delete(routing); }
    }

    [Fact]
    public void DesktopApp_Seeds_Routing_From_A_Legacy_Profiles_File_On_First_Start()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","LocalSubnets":["10.20.30.0/24"]}],"Active":"p1"}""");

            var app = new DesktopApp(profilesPath: profiles, statsPath: TempPath("stats"),
                domainRulesPath: TempPath("rules"), accessRulesPath: TempPath("access"), routingPath: routing);
            try
            {
                Assert.Equal(new[] { "10.20.30.0/24" }, app.Routing.LocalSubnets); // the machine's LAN bypass survived the upgrade
            }
            finally { app.Dispose(); }
        }
        finally { File.Delete(profiles); if (File.Exists(routing)) File.Delete(routing); }
    }
}
