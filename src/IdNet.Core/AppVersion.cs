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
        if (plus >= 0) v = v[..plus];
        return string.IsNullOrWhiteSpace(v) ? "dev" : v.Trim();
    }

    /// <summary>Ordering of two version stamps (the build stamp "YYYY.MM.DD.HHMMSS", or any dotted scheme):
    /// dot-split, then segment by segment — all-digit segments compare NUMERICALLY (so 1.10 &gt; 1.2, and a longer
    /// stamp of the same prefix is newer), the rest lexicographically. Empty/unknown versions are the OLDEST, so a
    /// client that omits its version is always offered an update. Negative/zero/positive like <c>Comparer&lt;int&gt;</c>.</summary>
    public static int Compare(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) && string.IsNullOrWhiteSpace(b)) return 0;
        if (string.IsNullOrWhiteSpace(a)) return -1;
        if (string.IsNullOrWhiteSpace(b)) return 1;

        var sa = a!.Split('.');
        var sb = b!.Split('.');
        for (int i = 0; i < Math.Max(sa.Length, sb.Length); i++)
        {
            string x = i < sa.Length ? sa[i] : "";
            string y = i < sb.Length ? sb[i] : "";
            if (AllDigits(x) && AllDigits(y))
            {
                var cx = x.Length == 0 ? 0 : long.Parse(x);
                var cy = y.Length == 0 ? 0 : long.Parse(y);
                if (cx != cy) return cx < cy ? -1 : 1;
                continue;
            }
            int c = string.CompareOrdinal(x, y);
            if (c != 0) return c < 0 ? -1 : 1;
        }
        return 0;
    }

    private static bool AllDigits(string s)
    {
        if (s.Length == 0 || s.Length > 18) return false; // beyond 18 digits long.Parse overflows
        for (int i = 0; i < s.Length; i++) if (s[i] < '0' || s[i] > '9') return false;
        return true;
    }
}
