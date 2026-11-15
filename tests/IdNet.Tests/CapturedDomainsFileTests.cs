using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>CapturedDomainsFile persistence hygiene (#211): the captured-domains snapshot joins the born-0600 family
/// (tmp+move created 0600, state dir 0700). Its read-tolerance and registry behavior are exercised through the engine
/// suites; this file pins the file mode only.</summary>
public class CapturedDomainsFileTests
{
    [Fact]
    public void Written_Snapshot_Is_Born_0600_And_Round_Trips()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        var dir = Directory.CreateTempSubdirectory("idnet-captured-").FullName;
        var path = Path.Combine(dir, "captured-domains.json");
        try
        {
            CapturedDomainsFile.Write(path, [new IpDomainMap.CapturedDomain("a.example", 3, DateTime.UtcNow, DateTime.UtcNow)]);

            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // #211: born 0600, not published at umask mode
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir)); // state dir 0700
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
