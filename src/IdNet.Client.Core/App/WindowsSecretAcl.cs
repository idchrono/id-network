using System.Runtime.InteropServices;

namespace IdNet.Client.App;

/// <summary>The one invariant the retired PowerShell installer enforced with
/// <c>icacls /inheritance:r /grant:r *S-1-5-18:F *S-1-5-32-544:F</c> and the C# port lost (#277): a secret file in
/// <c>C:\Program Files\idnet</c> is born with the directory's <c>BUILTIN\Users:R</c> inherited ACE, so the helper is
/// called after EVERY write of <c>service-args.json</c> and <c>web-token.txt</c> — a protected DACL (inherited ACEs
/// stripped) granting FullAccess to SYSTEM and BUILTIN\Administrators only. Re-applied on every rewrite because the
/// atomic tmp+rename (#211) publishes the file with the ACL it was created with, which on Windows comes from the
/// parent directory. Best-effort by contract: never throws; false means "a Warn was logged, the file is kept" — an
/// ACL failure must never lose the live web token.</summary>
public static class WindowsSecretAcl
{
    /// <summary>The exact grant: protected DACL (<c>P</c>) with FullAccess (<c>FA</c>) for SYSTEM (<c>SY</c> =
    /// S-1-5-18) and BUILTIN\Administrators (<c>BA</c> = S-1-5-32-544) — no owner-User ACE, no inherited ACEs.
    /// Pinned by a test against the retired installer's grant.</summary>
    public const string Sddl = "D:P(A;;FA;;;SY)(A;;FA;;;BA)";

    /// <summary>The install directory's grant (#319): protected DACL — FullAccess for SYSTEM and BUILTIN\Administrators
    /// (<c>BA</c>), ReadAndExecute (<c>RX</c>) for BUILTIN\Users (<c>BU</c>) so everyone can RUN the client, all three
    /// with <c>OICI</c> = inheritable by child files AND child directories. <c>install-service --prefix C:\x</c> used to
    /// inherit Authenticated-Users <c>M</c> from the parent — a standard user swapping a LocalSystem binary
    /// (escalation). Pinned by a test; the real-<c>icacls</c> check stays a Windows-host manual.</summary>
    public const string InstallDirSddl = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;RX;;;BU)";

    /// <summary>Test seam replacing the Win32 body — the suite runs on Linux, where there are no ACLs to set:
    /// tests record the paths and simulate failure. Production: null (the P/Invoke body below).</summary>
    internal static Func<string, bool>? ApplierOverride;

    /// <summary>Test seam for <see cref="ApplyInstallDirectory"/>'s Win32 body — tests record the directory and
    /// simulate failure; production is null (the P/Invoke body below, shared with <see cref="Apply"/>).</summary>
    internal static Func<string, bool>? InstallDirApplierOverride;

    /// <summary>Applies <see cref="Sddl"/> to <paramref name="path"/>. True when the file is restricted afterwards
    /// — including on non-Windows platforms, which have no ACLs to strip (their 0600 writers cover the invariant).</summary>
    public static bool Apply(string path)
    {
        try
        {
            if (ApplierOverride is { } seam)
            {
                return seam(path);
            }

            if (!OperatingSystem.IsWindows())
            {
                return true;
            }

            return ApplyWindows(Sddl, path);
        }
        catch (Exception ex)
        {
            // The file stands regardless — the token is never lost over an ACL (AC #277/1), the operator sees the line.
            AppLog.Warn($"secret file {path}: could not restrict the ACL ({ex.Message}) — it stays readable per the current ACL; run 'icacls \"{path}\" /inheritance:r /grant:r *S-1-5-18:F *S-1-5-32-544:F' as Administrator");
            return false;
        }
    }

    /// <summary>Applies <see cref="InstallDirSddl"/> to <paramref name="dir"/> (#319). True when the directory carries
    /// the protected grant afterwards — including on non-Windows platforms, which have no ACLs to set. Unlike
    /// <see cref="Apply"/>'s best-effort-by-contract role, the CALLER must fail the install on false: spec #319's
    /// decision is that an escalation-exposed install is worse than none — which is also why the grant runs before
    /// every exe copy / <c>ReplaceExecutable</c>, not just once per install.</summary>
    public static bool ApplyInstallDirectory(string dir)
    {
        try
        {
            if (InstallDirApplierOverride is { } seam)
            {
                return seam(dir);
            }

            if (!OperatingSystem.IsWindows())
            {
                return true;
            }

            return ApplyWindows(InstallDirSddl, dir);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"install directory {dir}: could not restrict the ACL ({ex.Message})"); // the installer's Fail carries the actionable manual grant
            return false;
        }
    }

    private const uint DaclSecurityInformation = 0x00000004; // DACL_SECURITY_INFORMATION
    private const uint ProtectedDaclSecurityInformation = 0x80000000; // PROTECTED_DACL_SECURITY_INFORMATION — belt and braces with the SDDL 'P'
    private const uint SddlRevision1 = 1; // SDDL_REVISION_1

    // The repo reaches Win32 through P/Invoke on plain net10.0 (no Windows targeting pack — see IdNet.Client.Windows.csproj),
    // so the SDDL is converted and applied through advapi32 (kernel32 only frees the converted descriptor) rather than
    // a System.AccessControl reference.
    private static bool ApplyWindows(string sddl, string path)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision1, out var securityDescriptor, IntPtr.Zero))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            if (!SetFileSecurityW(path, DaclSecurityInformation | ProtectedDaclSecurityInformation, securityDescriptor))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        finally
        {
            LocalFree(securityDescriptor); // allocated by the conversion above
        }

        return true;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor, uint revision, out IntPtr securityDescriptor, IntPtr length);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetFileSecurityW(string fileName, uint securityInformation, IntPtr securityDescriptor);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr handle);
}
