using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace IdNet.Tests;

/// <summary>Guard over every libc P/Invoke of the client (issue #417): Unix symbol lookup is case-sensitive, so an
/// import whose method name is not the real export (the old `Raise` against libc's lowercase `raise`) only surfaces
/// as an EntryPointNotFoundException mid-self-update — after the new binary is already on disk and the press answers
/// 500. One test pins the effective entry point of every libc import to the lowercase C symbol shape; the second half
/// resolves them against this host's libc through the same resolution DllImport uses.
/// Spec #621: the scan logic lives here, parameterized by the owning assembly — each owning project's test invokes
/// <see cref="Assert_AllImportsResolveToRealExports"/> with its own libc-importing type (LinuxPlatform, MacPlatform,
/// OpenWrtPlatform, SelfInstall, SocketMarking), the per-type shape WinNetConfigTests already uses. The platform
/// assemblies' other libc imports ride along too (LinuxAppScopeWatcher's inotify family, StartupWarnings'
/// geteuid/syscall, Tun's device ioctls).</summary>
internal static class LibcImportGuard
{
    public static void Assert_AllImportsResolveToRealExports(params Type[] owners)
    {
        var imports = owners
            .SelectMany(owner => owner.Assembly.GetTypes())
            .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Select(method => (Method: method, Import: method.GetCustomAttributes(typeof(DllImportAttribute), false).Cast<DllImportAttribute>().SingleOrDefault()))
            .Where(x => x.Import is not null && x.Import.Value == "libc")
            .ToList();

        Assert.NotEmpty(imports); // the guard must actually see imports — an empty scan would pass vacuously

        // The old `Raise` import failed only at runtime, in the re-exec branch after the rename-over: the effective entry
        // point (EntryPoint ?? method name) must be the lowercase C symbol libc actually exports — glibc, musl and the
        // macOS libc have no uppercase names, and every other libc import in the repo already is one.
        var bad = imports
            .Where(x => !Regex.IsMatch(x.Import!.EntryPoint ?? x.Method.Name, "^[a-z_][a-z0-9_]*$"))
            .Select(x => $"{x.Import!.Value}!{x.Import.EntryPoint ?? x.Method.Name}");
        Assert.Empty(bad);

        // The same resolution DllImport uses, against this host's libc: every effective entry point must be a real export
        // (the old `Raise` import failed here with libc!Raise — an EntryPointNotFoundException mid-self-update).
        if (!OperatingSystem.IsLinux())
        {
            return; // the exports only exist on a libc host (house style, cf. WinNetConfigTests.Every_System_PInvoke_Resolves_To_A_Real_Export)
        }

        foreach (var owner in owners)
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
