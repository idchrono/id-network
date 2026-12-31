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

    /// <summary>Spec #642's literal invariant: <c>IdNet.Core</c>'s internals are visible to its own pair — and to no
    /// other test project. The grant set is pinned here so a re-grant, a newly reachable Core internal, or a grant that
    /// a resolved site no longer needs is a visible red test rather than a silent csproj edit. <para/>
    /// #624's interim set kept three cross-project grants for sites with no relocation-clean path; #642 replaced every
    /// one of them with a narrow guarded public test-support seam in IdNet.Core — DohTestSupport (the Engine DNS-egress
    /// tests' handler-injected DohClient), MeshNodeTestSupport (the Engine-shaped local-egress fixtures'
    /// stats/fragment reads), CoordinationServerTestSupport (the missing-tun proof's accepted-connection count) and
    /// PfAnchorTestSupport (the root-pin test's pf-temp-dir consumer assertion) — each refusing callers outside a
    /// <c>*.Tests</c> assembly. The set is therefore exactly {IdNet.Core.Tests}: growing it is a regression.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IdNet_Core_Internals_Visible_To_Only_The_Pinned_Test_Assemblies()
    {
        var csproj = Path.Combine(RepositoryRoot(), "src", "IdNet.Core", "IdNet.Core.csproj");
        Assert.True(File.Exists(csproj), $"{csproj} not found — the guard reads IdNet.Core's grant set from the repo tree");

        var grants = XDocument.Load(csproj).Descendants("InternalsVisibleTo")
            .Select(e => (string?)e.Attribute("Include"))
            .Where(include => include is not null)
            .Select(include => include!)
            .OrderBy(g => g, StringComparer.Ordinal)
            .ToList();

        // Sorted, so a re-ordering alone does not go red — the SET is what is pinned.
        Assert.Equal(new[] { "IdNet.Core.Tests" }, grants);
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
