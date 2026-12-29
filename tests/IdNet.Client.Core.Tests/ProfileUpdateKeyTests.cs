using IdNet.Client.Storage;
using IdNet.Core.Coordination;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #461 retires the per-profile pinned update-signing key (spec #210): manifests verify against the built-in
/// release key only. An existing <c>profiles.json</c> that still carries <c>UpdateSignPublicHex</c> loads without error and
/// the key is dropped on the next save (convention #5); an old server's join config that still stamps
/// <c>updateSignPublicHex</c> imports normally, and a new config never emits the field.</summary>
public class ProfileUpdateKeyTests
{
    private const string KeyA = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"; // two distinct valid 32-byte hex keys
    private const string KeyB = "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Profiles_Json_With_A_Pinned_Key_Loads_And_The_Key_Is_Dropped_On_The_Next_Save()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-pinkey-").FullName;
        var path = Path.Combine(dir, "profiles.json");
        try
        {
            File.WriteAllText(path, $$"""{"Profiles":[{"Id":"x","Name":"old","Host":"h","UpdateSignPublicHex":"{{KeyA}}"}],"Active":"x"}"""); // a pre-#461 file
            var (profiles, active) = ProfileStore.Load(path);
            Assert.Equal("old", Assert.Single(profiles).Name); // loads — never a crash
            Assert.Equal("x", active);

            ProfileStore.Save(profiles, active, path); // the next save…
            Assert.DoesNotContain("UpdateSignPublicHex", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase); // …drops the retired key
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Old_Servers_Join_Config_With_A_Signing_Key_Imports_And_A_New_Config_Never_Emits_It()
    {
        var json = $$"""{"server":"h","serverPubHex":"{{KeyB}}","name":"home","network":"default","clientId":"c-1","nodeKeyHex":"{{KeyA}}","updateSignPublicHex":"{{KeyA}}"}""";
        var cfg = ClientConfig.Parse(json);
        var p = ProfileStore.FromClientConfig(cfg);
        Assert.Equal("home", p.Name); // the old server's config imports like any other

        var emitted = cfg.ToJson();
        Assert.DoesNotContain("updateSignPublicHex", emitted, StringComparison.OrdinalIgnoreCase);
    }
}
