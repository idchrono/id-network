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

    /// <summary>Ordering of two build stamps — negative if left is older than right, zero if equal, positive otherwise. Stamps are
    /// YYYY.MM.DD.HHMMSS (scripts/build.sh): fixed-width and dot-separated, so plain ordinal string order IS chronological; no parsing needed. The unstamped dev fallback "dev" (see Current), like null or empty input, sorts OLDER than any real stamp — a client without a known version is always offered an update.</summary>
    public static int Compare(string? left, string? right) => string.CompareOrdinal(Key(left), Key(right));

    private static string Key(string? stamp)
    {
        // "dev" (the Current fallback for unstamped builds), null and empty all mean "no version known": they sort before any real stamp.
        return string.IsNullOrWhiteSpace(stamp) || stamp == "dev" ? "" : stamp;
    }

}
