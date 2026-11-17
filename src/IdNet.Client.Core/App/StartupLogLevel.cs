using IdNet.Core.Logging;

namespace IdNet.Client.App;

/// <summary>Startup precedence of the effective log level on the desktop clients (plan sqlite-storage-and-server-dashboard task 13,
/// mirroring the server's <c>StartupLogLevel</c> from task 06): an explicit <c>--log-level</c> beats <c>IDNET_LOG_LEVEL</c>, both beat
/// settings.json written by PUT /api/logs/level, which beats the built-in default — while a present flag/env is also a HARD override for
/// the whole process: PUT persists its value but can never undo this boot's choice; it only seeds the next start without them. A
/// present-but-invalid flag/env value never reaches here (CliOptions.Parse exits 2 on it after IdNetLogging.ResolveLevel); such a source
/// falls through like an absent one so resolution can never fail. The source token answers GET /api/logs/level verbatim. Internal so
/// tests pin the rules directly.</summary>
internal static class StartupLogLevel
{
    internal const string SourceFlag = "flag";
    internal const string SourceEnv = "env";
    internal const string SourceSettings = "settings";
    internal const string SourceDefault = "default";

    internal static (LogLevel Level, string Source) Resolve(string? flagValue, string? envValue, string? settingsValue)
    {
        if (flagValue is not null && IdNetLogging.TryParseLevel(flagValue, out var fromFlag))
        {
            return (fromFlag, SourceFlag);
        }

        if (!string.IsNullOrWhiteSpace(envValue) && IdNetLogging.TryParseLevel(envValue, out var fromEnv))
        {
            return (fromEnv, SourceEnv);
        }

        if (IdNetLogging.TryParseLevel(settingsValue, out var fromSettings)) // garbage in settings.json reads as unset — SettingsStore.LogLevel's own stance
        {
            return (fromSettings, SourceSettings);
        }

        return (AppLog.ClientDefaultLevel, SourceDefault); // client default stays debug (spec #236 flipped only the server's shared constant).
    }
}
