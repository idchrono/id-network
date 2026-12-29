using System.Reflection;
using System.Runtime.InteropServices;
using IdNet.Client;
using IdNet.Client.Mac;
using IdNet.Core.Logging;
using Xunit;

namespace IdNet.Tests;

/// <summary>Guards over the macOS network-change watch (spec #421). The watch imports SystemConfiguration and
/// CoreFoundation, the only frameworks in the repo — dyld resolves a bare leaf name only through
/// DYLD_LIBRARY_PATH, the working directory and the /usr/local/lib:/usr/lib fallback, never through
/// /System/Library/Frameworks, so the bare names threw DllNotFoundException on the first call and the monitor
/// silently never started (the client fell back to the dead-link deadline after every network change). The first
/// test pins the import convention on any OS; the second pins the failure log off macOS; the third resolves the
/// imports against the real frameworks on a Mac developer host (the device handover check stays manual — no macOS
/// CI runner). The enumeration mirrors LibcPInvokeTests / WinNetConfigTests.Every_System_PInvoke_Resolves_To_A_Real_Export.
/// [Collection("engine-shared")]: the off-macOS test flips the process-wide AppLog.MinimumLevel and asserts on the
/// shared ring — serialized with every other class touching the AppLog statics (house pattern, cf.
/// ClientLogLevelCleanArchiveTests / AppLogFileLoggingTests).</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class MacNetworkMonitorTests
{
    private static List<(MethodInfo Method, DllImportAttribute Import)> ImportsOf(Type owner) =>
        owner.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Select(method => (Method: method, Import: method.GetCustomAttributes(typeof(DllImportAttribute), false).Cast<DllImportAttribute>().SingleOrDefault()))
            .Where(x => x.Import is not null)
            .Select(x => (x.Method, x.Import!))
            .ToList();

    // Every P/Invoke library name in the Mac assembly — bare leaf names included — must be a rooted path or a
    // lib* leaf name dyld's default fallback serves. The bare "SystemConfiguration"/"CoreFoundation" names fail
    // this and fail at runtime with DllNotFoundException.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Framework_Imports_Use_Absolute_Paths()
    {
        var imports = typeof(MacPlatform).Assembly.GetTypes()
            .SelectMany(type => ImportsOf(type))
            .ToList();
        Assert.NotEmpty(imports); // the guard must actually see imports — an empty scan would pass vacuously

        // The scan covers EVERY P/Invoke library name, the [LibraryImport] stubs included (spec #421 AC1): the
        // source generator emits those nine libSystem.B.dylib imports as synthesized DllImport stubs
        // (<name>g____PInvoke|N_0), which is how they reach this enumeration — pin that they really do, or a
        // generator/runtime change that stops carrying the attribute would drop them from the guard silently.
        var libraries = imports.Select(x => x.Import.Value).Distinct(StringComparer.Ordinal).ToList();
        Assert.Contains("/System/Library/Frameworks/SystemConfiguration.framework/SystemConfiguration", libraries);
        Assert.Contains("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", libraries);
        Assert.Contains("libSystem.B.dylib", libraries);

        var bad = imports
            .Where(x => !Path.IsPathRooted(x.Import.Value) && !x.Import.Value.StartsWith("lib", StringComparison.Ordinal))
            .Select(x => $"{x.Import.Value} ({x.Method.DeclaringType!.Name}.{x.Method.Name})");
        Assert.Empty(bad);
    }

    // Off macOS the frameworks do not exist: TryStart answers null (never throws, by contract) and says WHY —
    // the silent catch pre-#421 left the 60 s dead-link fallback invisible in the log.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryStart_Off_MacOs_Answers_Null_And_Logs_Why()
    {
        if (OperatingSystem.IsMacOS())
        {
            return; // on a real Mac the frameworks exist and the watch starts — the on-host manual checks cover it
        }

        var savedLevel = AppLog.MinimumLevel;
        try
        {
            AppLog.MinimumLevel = LogLevel.Debug; // the Warn must reach the ring whatever level an earlier lane left behind

            Assert.Null(MacNetworkMonitor.TryStart(() => { }));

            // whole-ring Contains, not a mark+Skip: the ring caps at 500 lines, so by the time the suite reaches
            // this test the count may already be at the cap (Skip would then skip the new line too) — and only
            // this test ever logs the message, so a stale match is impossible.
            Assert.Contains(AppLog.Entries(), e => e.Level == LogLevel.Warn
                && e.Message.StartsWith("network watch: could not start (DllNotFoundException:", StringComparison.Ordinal));
        }
        finally
        {
            AppLog.MinimumLevel = savedLevel; // leave the lane as found (cf. ClientHostCliTests)
        }
    }

    // On a Mac developer host every import must resolve the same way DllImport does: the absolute framework path
    // loads and the entry point is a real export. Off macOS the test returns early (house style, cf.
    // WinNetConfigTests.Every_System_PInvoke_Resolves_To_A_Real_Export).
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Every_Framework_Import_Resolves_On_MacOs()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return; // the frameworks only exist on macOS
        }

        var imports = ImportsOf(typeof(MacNetworkMonitor));
        Assert.NotEmpty(imports); // the watch must actually import something — an empty scan would pass vacuously

        foreach (var (method, import) in imports)
        {
            Assert.True(NativeLibrary.TryLoad(import.Value, typeof(MacNetworkMonitor).Assembly, null, out var handle),
                $"cannot load {import.Value}");
            Assert.True(NativeLibrary.TryGetExport(handle, import.EntryPoint ?? method.Name, out _),
                $"{import.Value}!{import.EntryPoint ?? method.Name} is not an export");
        }
    }
}
