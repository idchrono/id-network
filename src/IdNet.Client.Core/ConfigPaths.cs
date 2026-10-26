namespace IdNet.Client;

/// <summary>The OS-aware home of all per-machine client state: <c>%LOCALAPPDATA%\idnet</c> on Windows,
/// <c>~/.config/idnet</c> elsewhere (honoring XDG_CONFIG_HOME). Every store and the single-instance control
/// channel resolve their default file through here — one place to look when debugging a machine.</summary>
public static class ConfigPaths
{
    /// <summary>An explicit state directory assigned once at app start by a host whose OS has no conventional
    /// config home — the Android app shell points this at its private files dir (<c>$HOME/.config</c> does not exist
    /// there, plan android-web-ui-parity task 01). When set it wins over every platform default and <see cref="Directory"/>
    /// returns it verbatim; null (every desktop run, and every test that does not set it) keeps today's resolution.</summary>
    public static string? OverrideDirectory { get; set; }

    /// <summary>The directory holding profiles.json, routing.json, access-rules.json, stats.json and the
    /// instance-control socket. Not created here (a reference must not leave an empty folder behind) — each store
    /// creates it on first write.</summary>
    public static string Directory => OverrideDirectory ?? (OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "idnet")
        : UnixConfigDirectory());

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
