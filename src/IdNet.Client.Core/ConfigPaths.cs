namespace IdNet.Client;

/// <summary>The OS-aware home of all per-machine client state: <c>%LOCALAPPDATA%\idnet</c> on Windows,
/// <c>~/.config/idnet</c> elsewhere (honoring XDG_CONFIG_HOME). Every store and the single-instance control
/// channel resolve their default file through here — one place to look when debugging a machine.</summary>
public static class ConfigPaths
{
    /// <summary>The directory holding profiles.json, routing.json, access-rules.json, stats.json and the
    /// instance-control socket. Not created here (a reference must not leave an empty folder behind) — each store
    /// creates it on first write.</summary>
    public static string Directory => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "idnet")
        : UnixConfigDirectory();

    /// <summary><c>$XDG_CONFIG_HOME/idnet</c>, or <c>~/.config/idnet</c> when unset (the XDG base-directory convention).</summary>
    internal static string UnixConfigDirectory()
    {
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var baseDir = string.IsNullOrWhiteSpace(configHome)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
            : configHome;
        return Path.Combine(baseDir, "idnet");
    }

    /// <summary>A file inside the client state directory.</summary>
    public static string File(string name) => Path.Combine(Directory, name);
}
