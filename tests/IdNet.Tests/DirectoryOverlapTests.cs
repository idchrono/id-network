using IdNet.Server.Maintenance;
using Xunit;

namespace IdNet.Tests;

/// <summary>The spec #315 directory rules between the data, downloads and backup dirs (<see cref="DirectoryOverlap"/>):
/// the boot check names every forbidden overlap and stays silent on the installer's own layout — whose downloads dir
/// (<c>&lt;parent&gt;/idnet-downloads</c>) shares a string prefix with the data dir (<c>&lt;parent&gt;/idnet</c>) without
/// being inside it.</summary>
public class DirectoryOverlapTests
{
    // Paths only — the rules compare full paths and never touch the disk.
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "idnet-overlap-fixture");
    private static readonly string Data = Path.Combine(Root, "idnet");
    private static readonly string Downloads = Path.Combine(Root, "idnet-downloads");

    [Fact]
    public void The_Installer_Layout_Is_Disjoint()
    {
        // default backup dir <data>/backups (inside the data dir is allowed), downloads beside the data dir
        Assert.Null(DirectoryOverlap.Describe(Data, Downloads, Path.Combine(Data, "backups")));
        // a backup dir on another disk, and a host that serves no downloads at all
        Assert.Null(DirectoryOverlap.Describe(Data, Downloads, Path.Combine(Root, "idnet-backups")));
        Assert.Null(DirectoryOverlap.Describe(Data, null, Path.Combine(Data, "backups")));
    }

    [Fact]
    public void A_Shared_String_Prefix_Is_Not_Containment_But_A_Trailing_Separator_Is_The_Same_Dir()
    {
        Assert.False(DirectoryOverlap.IsSameOrAncestor(Data, Downloads)); // "…/idnet" vs "…/idnet-downloads"
        Assert.False(DirectoryOverlap.Overlaps(Data, Downloads));
        Assert.True(DirectoryOverlap.IsSameOrAncestor(Data + Path.DirectorySeparatorChar, Data));
        Assert.True(DirectoryOverlap.IsSameOrAncestor(Root, Path.Combine(Data, "backups")));
        Assert.False(DirectoryOverlap.IsSameOrAncestor(Path.Combine(Data, "backups"), Data));
    }

    [Fact]
    public void Paths_Compare_Case_Insensitively_Only_On_Windows()
    {
        var upper = Data.ToUpperInvariant();
        Assert.Equal(OperatingSystem.IsWindows(), DirectoryOverlap.IsSameOrAncestor(upper, Path.Combine(Data, "backups")));
    }

    public static TheoryData<string, string?, string?, string> ForbiddenLayouts() => new()
    {
        // data, downloads, backup → a fragment the message must carry
        { Data, Downloads, Data, "is the data dir or one of its parents" },
        { Data, Downloads, Root, "is the data dir or one of its parents" },
        { Data, Downloads, Downloads, "overlaps the downloads dir" },
        { Data, Downloads, Path.Combine(Downloads, "backups"), "overlaps the downloads dir" },
        { Data, Path.Combine(Root, "idnet-backups", "dl"), Path.Combine(Root, "idnet-backups"), "overlaps the downloads dir" },
        { Data, Path.Combine(Data, "dl"), Path.Combine(Root, "idnet-backups"), "overlaps the data dir" },
        { Data, Root, Path.Combine(Data, "backups"), "overlaps the data dir" },
    };

    [Theory]
    [MemberData(nameof(ForbiddenLayouts))]
    public void Each_Forbidden_Overlap_Is_Named(string data, string? downloads, string? backup, string fragment)
    {
        var message = DirectoryOverlap.Describe(data, downloads, backup);
        Assert.NotNull(message);
        Assert.Contains(fragment, message);
    }

    [Fact]
    public void Every_Overlap_Of_One_Layout_Is_Reported_Once()
    {
        // downloads = the data dir, backups = the data dir too: all three rules break at once
        var message = DirectoryOverlap.Describe(Data, Data, Data)!;
        Assert.Equal(3, message.Split("; ").Length);
        Assert.Contains("is the data dir or one of its parents", message);
        Assert.Contains("overlaps the downloads dir", message);
        Assert.Contains("overlaps the data dir", message);
    }
}
