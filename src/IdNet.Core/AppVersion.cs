using System.Reflection;

namespace IdNet.Core;

/// <summary>The build stamp shared by server and clients: scripts/build.sh stamps InformationalVersion identically into
/// every artifact of a release, so any side can verify version parity against another. The entry assembly is used —
/// that's the CLI binary on Linux and the APK's main assembly on Android.</summary>
public static class AppVersion
{
    public static string Current { get; } = Resolve();

    private static string Resolve()
    {
        // GetEntryAssembly returns null under the Android runtime (no managed Main), so fall back to this assembly —
        // build.sh stamps InformationalVersion as a global property, which flows into every project of the graph.
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppVersion).Assembly;
        var v = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        int plus = v.IndexOf('+'); // optional source-revision suffix (disabled in release builds)
        if (plus >= 0)
        {
            v = v[..plus];
        }

        return string.IsNullOrWhiteSpace(v) ? "dev" : v.Trim();
    }

}
