using System.IO;
using IdNet.Client;
using IdNet.Client.App;
using Xunit;

namespace IdNet.Tests;

/// <summary>#277/1 — the Windows secret-file ACL helper, proved off-Windows: the pinned SDDL grant (SYSTEM +
/// Administrators only, inherited ACEs stripped), the no-op honesty on Unix, and the call sites that must re-apply
/// it after every rewrite of <c>service-args.json</c> / <c>web-token.txt</c> — the real-ACL check lives on the
/// manual list (Windows host). Runs in the serialized <c>engine-shared</c> collection: these seam swaps are
/// process-wide, and <c>ServiceInstallWindowsTests</c> (#319, now in the same collection — it redirects
/// <see cref="ConfigPaths.OverrideDirectory"/>) swaps them too.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class WindowsSecretAclTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-acl-").FullName;

    public void Dispose()
    {
        WindowsSecretAcl.ApplierOverride = null; // a fact that threw must not leave the process-wide seam swapped
        WindowsSecretAcl.InstallDirApplierOverride = null;
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Grant_Is_System_Plus_Administrators_With_Inheritance_Stripped() =>
        // Pinned against the retired PowerShell installer: icacls /inheritance:r /grant:r *S-1-5-18:F *S-1-5-32-544:F
        Assert.Equal("D:P(A;;FA;;;SY)(A;;FA;;;BA)", WindowsSecretAcl.Sddl);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Install_Directory_Grant_Adds_Inheritable_Users_ReadExecute() =>
        // #319: the --prefix dir of a LocalSystem service must not inherit Authenticated-Users Modify — the pinned
        // grant is SYSTEM + Administrators FullAccess, BUILTIN\Users ReadAndExecute, all OICI (child files AND dirs
        // inherit), inherited ACEs stripped (the leading P). The icacls check on a real host stays manual.
        Assert.Equal("D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;RX;;;BU)", WindowsSecretAcl.InstallDirSddl);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Off_Windows_ApplyInstallDirectory_Succeeds_Because_There_Are_No_Acls_To_Set()
    {
        Assert.True(WindowsSecretAcl.ApplyInstallDirectory(_dir)); // production body on the Linux runner — install paths stay green here
        Assert.True(Directory.Exists(_dir)); // it never touches the directory itself off Windows
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Off_Windows_Apply_Succeeds_And_Keeps_The_File()
    {
        var path = Path.Combine(_dir, "web-token.txt");
        File.WriteAllText(path, "token");
        Assert.True(WindowsSecretAcl.Apply(path)); // production body on the Linux runner: no ACLs to strip
        Assert.Equal("token", File.ReadAllText(path));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ServiceArgs_Save_Restricts_The_File_It_Wrote()
    {
        var seen = new List<string>();
        WindowsSecretAcl.ApplierOverride = p => { seen.Add(p); return true; };
        var path = Path.Combine(_dir, "service-args.json");

        ServiceArgs.Save(path, ["--config", "https://example.invalid/j/abc", "--web", "8788"]);

        Assert.Contains(path, seen); // the join URL the args can carry must never sit behind the inherited Users ACE
        Assert.True(File.Exists(path));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void WriteTokenFile_Applies_The_Acl_After_The_Write()
    {
        var seen = new List<string>();
        var path = Path.Combine(_dir, "state", "web-token.txt");
        WindowsSecretAcl.ApplierOverride = p => { seen.Add(p); return File.Exists(p); };

        ClientHost.WriteTokenFile(path, "http://127.0.0.1:8788", "0123456789abcdef");

        Assert.Contains(path, seen);
        Assert.NotNull(ClientHost.TokenFileToken(File.ReadAllText(path))); // the token file itself stands
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Failed_Acl_Application_Warns_But_Never_Loses_The_Token()
    {
        var path = Path.Combine(_dir, "web-token.txt");
        WindowsSecretAcl.ApplierOverride = _ => throw new IOException("mock SetFileSecurityW failure");

        ClientHost.WriteTokenFile(path, "http://127.0.0.1:8788", "0123456789abcdef"); // must not throw

        Assert.Equal("0123456789abcdef", ClientHost.TokenFileToken(File.ReadAllText(path)));
        Assert.Contains("could not restrict the ACL", AppLog.Snapshot()); // the Warn the AC demands — the file stays
    }
}
