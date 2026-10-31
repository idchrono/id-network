using IdNet.Core.Settings;

namespace IdNet.Client.App;

/// <summary>The client's persisted-settings seam (plan sqlite-storage-and-server-dashboard task 13): one shared settings document per
/// machine at <c>&lt;ConfigPaths.Directory&gt;/settings.json</c> — the same format and key names the server uses under its data dir —
/// opened once at start-up by ClientHost and carried on <see cref="DesktopApp.Settings"/> so PUT /api/logs/level persists through it.
/// Android hosts never open one (their WebView dispatcher answers from memory), exactly like the store-less log posture.</summary>
internal static class ClientSettings
{
    /// <summary>The document name inside the client state directory, identical to the server's file name.</summary>
    public const string FileName = "settings.json";

    /// <summary>Opens the machine-wide settings document (<see cref="SettingsStore.Open"/>'s load-tolerant contract: a missing or corrupt
    /// file yields defaults, never a throw).</summary>
    public static SettingsStore OpenDefault() => SettingsStore.Open(ConfigPaths.File(FileName));
}
