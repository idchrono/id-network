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

    [Fact]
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

    [Fact]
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
}
