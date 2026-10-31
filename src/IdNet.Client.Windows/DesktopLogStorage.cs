using IdNet.Core.Logging;
using IdNet.Storage;

namespace IdNet.Client.Windows;

/// <summary>plan sqlite-storage-and-server-dashboard task 12: opens the desktop SQLite log store at
/// `<ConfigPaths.Directory>/idnet.db` for BOTH Windows entry points (interactive <c>Program.cs</c> and the service's
/// <see cref="ServiceRuntime.PayloadAsync"/>). Opening must never be fatal: on failure the client keeps running ring-only
/// (one warning line says so) because broken logging storage may not kill the tunnel.</summary>
internal static class DesktopLogStorage
{
    /// <summary>The opened store, or null when opening failed (ring-only fallback).</summary>
    internal static ILogStore? TryOpen()
    {
        try
        {
            return new SqliteLogStore(Path.Combine(ConfigPaths.Directory, "idnet.db"));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"log storage unavailable ({ex.Message}) — keeping this run's logs in memory + stderr only");
            return null;
        }
    }
}
