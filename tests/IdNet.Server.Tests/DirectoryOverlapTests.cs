using IdNet.Server.Maintenance;
using Xunit;

namespace IdNet.Tests;

/// <summary>The spec #315 directory rule between the data and backup dirs (<see cref="DirectoryOverlap"/>): the boot
/// check names the forbidden overlap and stays silent on the installer's own layout. Spec #461 removed the downloads dir
/// and its rules with the server's release hosting.</summary>
public class DirectoryOverlapTests
{
    // Paths only — the rules compare full paths and never touch the disk.
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "idnet-overlap-fixture");
    private static readonly string Data = Path.Combine(Root, "idnet");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Installer_Layout_Is_Disjoint()
    {
        Assert.Null(DirectoryOverlap.Describe(Data, Path.Combine(Data, "backups")));     // default backup dir <data>/backups (inside the data dir is allowed)
        Assert.Null(DirectoryOverlap.Describe(Data, Path.Combine(Root, "idnet-backups"))); // a backup dir on another disk
        Assert.Null(DirectoryOverlap.Describe(Data, null));                               // backups not wired
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Shared_String_Prefix_Is_Not_Containment_But_A_Trailing_Separator_Is_The_Same_Dir()
    {
        var sibling = Path.Combine(Root, "idnet-backups");
        Assert.False(DirectoryOverlap.IsSameOrAncestor(Data, sibling)); // "…/idnet" vs "…/idnet-backups"
        Assert.False(DirectoryOverlap.Overlaps(Data, sibling));
        Assert.True(DirectoryOverlap.IsSameOrAncestor(Data + Path.DirectorySeparatorChar, Data));
        Assert.True(DirectoryOverlap.IsSameOrAncestor(Root, Path.Combine(Data, "backups")));
        Assert.False(DirectoryOverlap.IsSameOrAncestor(Path.Combine(Data, "backups"), Data));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Paths_Compare_Case_Insensitively_Only_On_Windows()
    {
        var upper = Data.ToUpperInvariant();
        Assert.Equal(OperatingSystem.IsWindows(), DirectoryOverlap.IsSameOrAncestor(upper, Path.Combine(Data, "backups")));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(false)] // the data dir itself
    [InlineData(true)]  // one of its parents
    public void A_Backup_Dir_Covering_The_Data_Dir_Is_Named(bool parent)
    {
        var message = DirectoryOverlap.Describe(Data, parent ? Root : Data);
        Assert.NotNull(message);
        Assert.Contains("is the data dir or one of its parents", message);
        Assert.Equal(message, DirectoryOverlap.CheckBackupDir(Data, parent ? Root : Data)); // the PATCH/create check and the boot check say the same
    }
}
