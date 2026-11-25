using IdNet.Client.Storage;
using IdNet.Core.Mesh;
using Xunit;

namespace IdNet.Tests;

/// <summary>AccessRuleStore persistence hygiene (#211): the machine-wide access-rules file joins the born-0600 family
/// (tmp+move created 0600, state dir 0700). Rule behavior itself lives in the access-rules API suites; this file pins
/// the file mode only.</summary>
public class AccessRuleStoreFileModeTests
{
    [Fact]
    public void Saved_Rules_File_Is_Born_0600_And_The_Dir_Is_0700()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        var dir = Directory.CreateTempSubdirectory("idnet-rules-").FullName;
        var path = Path.Combine(dir, "rules.json");
        try
        {
            using var store = new AccessRuleStore(path);
            store.Add(new string('a', 32), PeerAccessAction.Allow);

            Assert.True(File.Exists(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // #211: born 0600, no umask window
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir)); // state dir 0700
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
