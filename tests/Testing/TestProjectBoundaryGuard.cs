using System.Xml.Linq;

namespace IdNet.Tests;

/// <summary>Spec #621's mechanical boundary: every test project is paired with exactly one product project, and the
/// pairing is the ONLY project reference it may carry — a test project that silently gains a neighbour stops being
/// "tests <its own project>" and the per-pair InternalsVisibleTo story stops being the whole access story. Linked into
/// every test project (tests/Testing carries no assembly of its own), so each assembly's run re-verifies the whole
/// tree: the guard fails on a planted extra ProjectReference in ANY test project and passes on the migrated tree.
/// IdNet.Client.Droid.Tests is the one documented exception's exception: it references nothing Android-related
/// (IdNet.Client.Droid is net10.0-android and is never referenced); its single ProjectReference is IdNet.Core, which
/// the five linked Android-free pure sources need to compile (ApkUpdate.cs, JoinErrors.cs use Core's public types).</summary>
public sealed class TestProjectBoundaryGuard
{
    /// <summary>The settled pairing: test project -> the product project csproj it may reference (repo-relative).
    /// Droid.Tests links pure sources instead of referencing its own product project; Core is what those sources need.</summary>
    private static readonly Dictionary<string, string> Expected = new(StringComparer.Ordinal)
    {
        ["IdNet.Core.Tests"] = "src/IdNet.Core/IdNet.Core.csproj",
        ["IdNet.Storage.Tests"] = "src/IdNet.Storage/IdNet.Storage.csproj",
        ["IdNet.Server.Tests"] = "src/IdNet.Server/IdNet.Server.csproj",
        ["IdNet.Client.Core.Tests"] = "src/IdNet.Client.Core/IdNet.Client.Core.csproj",
        ["IdNet.Client.Linux.Tests"] = "src/IdNet.Client.Linux/IdNet.Client.Linux.csproj",
        ["IdNet.Client.Mac.Tests"] = "src/IdNet.Client.Mac/IdNet.Client.Mac.csproj",
        ["IdNet.Client.Windows.Tests"] = "src/IdNet.Client.Windows/IdNet.Client.Windows.csproj",
        ["IdNet.Client.OpenWrt.Tests"] = "src/IdNet.Client.OpenWrt/IdNet.Client.OpenWrt.csproj",
        ["IdNet.Client.Droid.Tests"] = "src/IdNet.Core/IdNet.Core.csproj",
        ["IdNet.ReleaseManifest.Tests"] = "tools/IdNet.ReleaseManifest/IdNet.ReleaseManifest.csproj",
    };

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Every_Test_Project_References_Exactly_Its_Own_Product_Project()
    {
        var testsRoot = Path.Combine(RepositoryRoot(), "tests");
        var csprojs = Directory.EnumerateFiles(testsRoot, "*.Tests.csproj", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(testsRoot, f).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(seg => seg is "bin" or "obj"))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(Expected.Count, csprojs.Count); // ten projects, no stray *.Tests.csproj anywhere under tests/

        foreach (var csproj in csprojs)
        {
            var name = Path.GetFileNameWithoutExtension(csproj);
            Assert.True(Expected.ContainsKey(name), $"{name} is not a known test project — add its pairing to TestProjectBoundaryGuard.Expected or move it out of tests/");

            var dir = Path.GetDirectoryName(csproj)!;
            var refs = XDocument.Load(csproj).Descendants("ProjectReference")
                .Select(e => (string?)e.Attribute("Include"))
                .Where(include => include is not null)
                .Select(include => Path.GetRelativePath(RepositoryRoot(), Path.GetFullPath(Path.Combine(dir, include!.Replace('\\', Path.DirectorySeparatorChar)))).Replace(Path.DirectorySeparatorChar, '/'))
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();

            Assert.Equal(new[] { Expected[name] }, refs);
        }
    }

    /// <summary>The repository root: the first ancestor of the test binary holding <c>IdNet.slnx</c>.</summary>
    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IdNet.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
