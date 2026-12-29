using System.IO;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>The wintun.dll probe order (spec #215 follow-up): the app directory first, then the single-file extraction
/// directories, de-duplicated. A published one-file client embeds the DLL and extracts it outside the app directory,
/// which the OS default native search does not cover — the candidate list is what makes both layouts work.</summary>
public class WintunLocatorTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Candidates_put_the_app_directory_first_then_each_extraction_directory()
    {
        var candidates = WintunLocator.Candidates("/app", ["/tmp/.net/extract", "/app", "", "  "]);

        Assert.Equal([Path.Combine("/app", "wintun.dll"), Path.Combine("/tmp/.net/extract", "wintun.dll")], candidates);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Candidates_are_case_insensitive_deduplicated_and_keep_nonexistent_paths()
    {
        var candidates = WintunLocator.Candidates("/App", ["/app", "/missing"]);

        Assert.Equal([Path.Combine("/App", "wintun.dll"), Path.Combine("/missing", "wintun.dll")], candidates);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Default_directories_come_from_the_single_file_host_data()
    {
        var previous = AppContext.GetData(WintunLocator.NativeSearchDirectoriesKey);
        try
        {
            AppContext.SetData(WintunLocator.NativeSearchDirectoriesKey, "/one" + Path.PathSeparator + "/two");
            Assert.Equal(["/one", "/two"], WintunLocator.DefaultNativeSearchDirectories());

            AppContext.SetData(WintunLocator.NativeSearchDirectoriesKey, null);
            Assert.Empty(WintunLocator.DefaultNativeSearchDirectories());
        }
        finally
        {
            AppContext.SetData(WintunLocator.NativeSearchDirectoriesKey, previous);
        }
    }
}
