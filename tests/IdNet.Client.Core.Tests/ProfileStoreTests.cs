using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>ProfileStore secret hygiene (#211): <c>profiles.json</c> carries the device's private node key, so it must be
/// BORN 0600 (atomic tmp+move, republish keeps the mode), the state dir 0700, and a pre-existing loose file from an older
/// build must be tightened on load — <c>Save</c> is not guaranteed to run again. Round-trip behavior stays pinned by the
/// desktop suites (<see cref="DesktopProfileTests"/> and friends).</summary>
public class ProfileStoreTests
{
    private static string TempDir() => Directory.CreateTempSubdirectory("idnet-profiles-").FullName;

    private static List<Profile> One() => [new Profile { Name = "home", Host = "vps.example.com", NodeKeyHex = new string('a', 64) }];

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void First_Save_Is_Born_0600_And_The_Republish_Keeps_It()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        var dir = TempDir();
        try
        {
            var path = Path.Combine(dir, "profiles.json");
            const UnixFileMode secret = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            ProfileStore.Save(One(), activeId: null, path);
            Assert.Equal(secret, File.GetUnixFileMode(path)); // first save born 0600, not the umask's 0644

            var profiles = ProfileStore.Load(path).Profiles;
            ProfileStore.Save(profiles, profiles[0].Id, path); // second save = tmp+move republish
            Assert.Equal(secret, File.GetUnixFileMode(path)); // republish never re-exposes it at umask mode
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir)); // state dir 0700 (#211)
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Loose_File_From_An_Older_Build_Is_Tightened_On_Load_And_Data_Survives()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        var dir = TempDir();
        try
        {
            var path = Path.Combine(dir, "profiles.json");
            const UnixFileMode secret = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var before = Path.Combine(dir, "seed.json"); // write a store with the plain writer, then loosen it like an older build left it
            ProfileStore.Save(One(), activeId: null, before);
            File.Copy(before, path);
            File.SetUnixFileMode(path, secret | UnixFileMode.GroupRead | UnixFileMode.OtherRead); // 0644

            var (profiles, _) = ProfileStore.Load(path);

            Assert.Equal(secret, File.GetUnixFileMode(path)); // self-healed on load, without waiting for a rewrite
            Assert.Single(profiles);
            Assert.Equal("home", profiles[0].Name); // contents untouched
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ---- #351: the one-profile migration of a multi-profile file ---------------------------------------------------

    private static string MultiProfileFile(string active) => """
    {"Profiles":[{"Id":"a","Name":"office","Host":"192.0.2.1","NodeKeyHex":"aaaa","ClientId":"c-a"},{"Id":"b","Name":"home","Host":"192.0.2.2","NodeKeyHex":"bbbb","ClientId":"c-b"},{"Id":"c","Name":"laptop","Host":"192.0.2.3","NodeKeyHex":"cccc","ClientId":"c-c"}],"Active":"%s"}
    """.Replace("%s", active);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_Migrates_A_Multi_Profile_Store_Keeping_The_Active_Profile()
    {
        // #351 AC1: a profiles.json holding several profiles loads → exactly the previously ACTIVE profile remains,
        // the rest are dropped (one-time log aside — the drop names them there). The file's list shape survives the
        // roundtrip: the next save writes the ONE kept profile.
        var dir = TempDir();
        var path = Path.Combine(dir, "profiles.json");
        try
        {
            File.WriteAllText(path, MultiProfileFile(active: "b"));
            var (profiles, active) = ProfileStore.Load(path);

            var kept = Assert.Single(profiles);
            Assert.Equal("b", kept.Id);
            Assert.Equal("home", kept.Name);
            Assert.Equal("b", active);

            ProfileStore.Save(profiles, active, path); // the migration persists on the next write
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("\"laptop\"", raw);
            Assert.DoesNotContain("\"office\"", raw);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_Migrates_Without_An_Active_Profile_Keeping_The_First_Remaining()
    {
        // No stored selection (or one naming nothing left) → the FIRST remaining profile takes over, same rule the
        // blank-seed drop already used.
        var dir = TempDir();
        var path = Path.Combine(dir, "profiles.json");
        try
        {
            File.WriteAllText(path, MultiProfileFile(active: "gone")); // stale selection naming no stored profile
            var (profiles, active) = ProfileStore.Load(path);
            Assert.Equal("a", Assert.Single(profiles).Id);
            Assert.Equal("a", active);

            File.WriteAllText(path, MultiProfileFile(active: "").Replace("\"Active\":\"\"", "\"Active\":null")); // no selection at all
            (profiles, active) = ProfileStore.Load(path);
            Assert.Equal("a", Assert.Single(profiles).Id);
            Assert.Equal("a", active);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_Of_A_Single_Profile_Store_Is_An_No_Op_Migration()
    {
        // The normal case after #351: a one-profile file loads untouched — nothing is dropped, the selection stands.
        var dir = TempDir();
        var path = Path.Combine(dir, "profiles.json");
        try
        {
            var one = One();
            ProfileStore.Save(one, activeId: one[0].Id, path);
            var (profiles, active) = ProfileStore.Load(path);
            Assert.Equal("home", Assert.Single(profiles).Name);
            Assert.Equal(one[0].Id, active);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
