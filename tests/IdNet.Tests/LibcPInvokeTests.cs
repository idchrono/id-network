using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using IdNet.Client.Linux;
using IdNet.Client.Mac;
using IdNet.Client.OpenWrt;
using IdNet.Client.Updates;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Guard over every libc P/Invoke of the client (issue #417): Unix symbol lookup is case-sensitive, so an
/// import whose method name is not the real export (the old `Raise` against libc's lowercase `raise`) only surfaces
/// as an EntryPointNotFoundException mid-self-update — after the new binary is already on disk and the press answers
/// 500. One test pins the effective entry point of every libc import to the lowercase C symbol shape; the second
/// resolves them against this host's libc through the same resolution DllImport uses. The enumeration mirrors
/// WinNetConfigTests.Every_System_PInvoke_Resolves_To_A_Real_Export, per assembly instead of per type.</summary>
public class LibcPInvokeTests
{
    // The five assemblies whose libc imports this guard covers: the three Unix platform binaries' self-update
    // restarts, the shared SelfInstall helper (IdNet.Client.Core) and IdNet.Core's socket marking. The scan is per
    // assembly, so the platform assemblies' other libc imports ride along too (LinuxAppScopeWatcher's inotify family,
    // StartupWarnings' geteuid/syscall, Tun's device ioctls).
    private static readonly Type[] LibcImportOwners =
    [
        typeof(LinuxPlatform), typeof(MacPlatform), typeof(OpenWrtPlatform), typeof(SelfInstall), typeof(SocketMarking),
    ];

    private static List<(MethodInfo Method, DllImportAttribute? Import)> LibcImports() =>
        LibcImportOwners
            .SelectMany(owner => owner.Assembly.GetTypes())
            .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Select(method => (Method: method, Import: method.GetCustomAttributes(typeof(DllImportAttribute), false).Cast<DllImportAttribute>().SingleOrDefault()))
            .Where(x => x.Import is not null && x.Import.Value == "libc")
            .ToList();

    // The old `Raise` import failed only at runtime, in the re-exec branch after the rename-over: the effective entry
    // point (EntryPoint ?? method name) must be the lowercase C symbol libc actually exports — glibc, musl and the
    // macOS libc have no uppercase names, and every other libc import in the repo already is one.
    [Fact]
    public void Every_Libc_Import_Names_A_Lowercase_C_Symbol()
    {
        var imports = LibcImports();
        Assert.NotEmpty(imports); // the guard must actually see imports — an empty scan would pass vacuously

        var bad = imports
            .Where(x => !Regex.IsMatch(x.Import!.EntryPoint ?? x.Method.Name, "^[a-z_][a-z0-9_]*$"))
            .Select(x => $"{x.Import!.Value}!{x.Import.EntryPoint ?? x.Method.Name}");
        Assert.Empty(bad);
    }

    // The same resolution DllImport uses, against this host's libc: every effective entry point must be a real export
    // (the old `Raise` import failed here with libc!Raise — an EntryPointNotFoundException mid-self-update).
    [Fact]
    public void Every_Libc_Import_Resolves_In_This_Hosts_Libc()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // the exports only exist on a libc host (house style, cf. WinNetConfigTests.Every_System_PInvoke_Resolves_To_A_Real_Export)
        }

        var imports = LibcImports();
        Assert.NotEmpty(imports);

        foreach (var owner in LibcImportOwners)
        {
            var owned = imports.Where(x => x.Method.DeclaringType!.Assembly == owner.Assembly).ToList();
            if (owned.Count == 0) { continue; }

            Assert.True(NativeLibrary.TryLoad("libc", owner.Assembly, null, out var handle), $"cannot load libc for {owner.Assembly}");
            foreach (var (method, import) in owned)
            {
                var name = import!.EntryPoint ?? method.Name;
                Assert.True(NativeLibrary.TryGetExport(handle, name, out _), $"libc!{name} ({owner.Assembly.GetName().Name}) is not an export");
            }
        }
    }
}
