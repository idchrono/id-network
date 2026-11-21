using System.IO;
using IdNet.Client.App;

namespace IdNet.Client.Linux;

/// <summary>One visible application entry as <see cref="LinuxDesktopAppInventory"/> resolved it: the desktop-id (the identity stored
/// in an <c>app</c> row of the ONE routing table (<c>RoutingSettings.Rules</c>, plan one-routing-table #283) and matched
/// against systemd app scopes), the unlocalized <c>Name</c>, the raw <c>Exec</c>
/// line (field codes NOT stripped — the <c>run</c> helper does that) and the file it came from.</summary>
public sealed record LinuxDesktopEntry(string DesktopId, string Label, string? Exec, string FilePath);

/// <summary>The Linux <see cref="IAppInventory"/> (plan linux-per-app-split-tunnel step 8): every visible <c>.desktop</c>
/// application of the host — system (<c>$XDG_DATA_DIRS</c>), Flatpak, Snap and every user's <c>~/.local/share</c> — because the
/// client runs as root and the picker is machine-wide. Rules (freedesktop Desktop Entry / Menu specs, trimmed to what the picker
/// needs): only the <c>[Desktop Entry]</c> group is read; <c>Type=Application</c> only; desktop-id = the path relative to the
/// <c>applications/</c> dir with <c>/</c>→<c>-</c> minus <c>.desktop</c>; the FIRST data dir that has an id wins (user dirs come
/// before system dirs), and a winner marked <c>NoDisplay=true</c>/<c>Hidden=true</c> hides the id (XDG's "deleted at this
/// level"); ordered by label (case-insensitive) then id. Missing or unreadable dirs/files are skipped silently. Read fresh on
/// every call — installs and removals show up without a restart.</summary>
public sealed class LinuxDesktopAppInventory : IAppInventory
{
    private const string GroupHeader = "[Desktop Entry]";
    private const string Suffix = ".desktop";

    /// <summary>The production inventory over <see cref="DefaultDataDirs()"/>.</summary>
    public LinuxDesktopAppInventory() : this(DefaultDataDirs()) { }

    /// <summary>An inventory over explicit XDG data dirs (each is scanned under its <c>applications/</c> subdir), highest precedence
    /// first — the test seam (temp-dir fixtures) and the production constructor's target.</summary>
    public LinuxDesktopAppInventory(IReadOnlyList<string> dataDirs) => DataDirs = dataDirs;

    /// <summary>The data dirs scanned, highest precedence first.</summary>
    public IReadOnlyList<string> DataDirs { get; }

    public IReadOnlyList<LaunchableApp> ListApps() => [.. Entries().Select(e => new LaunchableApp(e.Label, e.DesktopId))];

    /// <summary>The visible entry for <paramref name="desktopId"/>, or null when no visible application has that id — how the
    /// <c>run</c> helper resolves the command to launch. An exact id wins; otherwise a trailing <c>.desktop</c> is tolerated (ids
    /// may themselves end in ".desktop", e.g. <c>org.telegram.desktop</c>, hence exact first).</summary>
    public LinuxDesktopEntry? Find(string desktopId)
    {
        var entries = Entries();
        return entries.FirstOrDefault(e => e.DesktopId == desktopId)
            ?? (desktopId.EndsWith(Suffix, StringComparison.Ordinal) ? entries.FirstOrDefault(e => e.DesktopId == desktopId[..^Suffix.Length]) : null);
    }

    /// <summary>Every visible application entry, resolved and ordered exactly like <see cref="ListApps"/>.</summary>
    public IReadOnlyList<LinuxDesktopEntry> Entries()
    {
        var winners = new Dictionary<string, ParsedEntry?>(StringComparer.Ordinal); // null value = the winner was not a usable application (Type≠Application / no Name)
        foreach (var dir in DataDirs)
        {
            var apps = Path.Combine(dir, "applications");
            foreach (var file in DesktopFiles(apps))
            {
                var id = DesktopIdFor(apps, file);
                if (winners.ContainsKey(id))
                {
                    continue; // a higher-precedence dir already decided this id
                }

                winners[id] = Parse(file, ReadLines(file));
            }
        }

        return [.. winners
            .Where(w => w.Value is { Visible: true })
            .Select(w => new LinuxDesktopEntry(w.Key, w.Value!.Name, w.Value.Exec, w.Value.FilePath))
            .OrderBy(e => e.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.DesktopId, StringComparer.Ordinal)];
    }

    /// <summary>The production data dirs, highest precedence first: this process's own data home (root's <c>~/.local/share</c> for
    /// the service), every <c>/home/*/.local/share</c> and its Flatpak exports, then <c>$XDG_DATA_DIRS</c> (default
    /// <c>/usr/local/share:/usr/share</c>), the system Flatpak exports and <c>/var/lib/snapd/desktop</c>.</summary>
    public static IReadOnlyList<string> DefaultDataDirs()
    {
        string[] homes;
        try { homes = Directory.Exists("/home") ? Directory.GetDirectories("/home") : []; }
        catch { homes = []; } // unreadable /home: system entries still list
        var ownHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var ownDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x ? x
            : ownHome.Length > 0 ? Path.Combine(ownHome, ".local", "share") : null;
        return DefaultDataDirs(Environment.GetEnvironmentVariable("XDG_DATA_DIRS"), ownDataHome, homes);
    }

    /// <summary>Pure half of <see cref="DefaultDataDirs()"/>: the precedence list from its inputs, duplicates dropped (first kept) —
    /// <c>$XDG_DATA_DIRS</c> often already names the Flatpak exports.</summary>
    internal static IReadOnlyList<string> DefaultDataDirs(string? xdgDataDirs, string? ownDataHome, IEnumerable<string> homeDirs)
    {
        var dirs = new List<string>();
        if (ownDataHome is not null)
        {
            dirs.Add(ownDataHome);
        }

        foreach (var home in homeDirs.Order(StringComparer.Ordinal))
        {
            dirs.Add(Path.Combine(home, ".local", "share"));
        }

        foreach (var home in homeDirs.Order(StringComparer.Ordinal))
        {
            dirs.Add(Path.Combine(home, ".local", "share", "flatpak", "exports", "share"));
        }

        var xdg = string.IsNullOrWhiteSpace(xdgDataDirs) ? "/usr/local/share:/usr/share" : xdgDataDirs;
        dirs.AddRange(xdg.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        dirs.Add("/var/lib/flatpak/exports/share");
        dirs.Add("/var/lib/snapd/desktop");
        return [.. dirs.Select(d => d.TrimEnd('/')).Where(d => d.Length > 0).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The desktop-id of <paramref name="file"/> under <paramref name="applicationsDir"/>: relative path, <c>/</c>→<c>-</c>,
    /// minus <c>.desktop</c> (<c>kde/foo.desktop</c> → <c>kde-foo</c>).</summary>
    internal static string DesktopIdFor(string applicationsDir, string file)
    {
        var rel = Path.GetRelativePath(applicationsDir, file).Replace(Path.DirectorySeparatorChar, '/'); // no-op on Linux (a backslash is a legal file-name char there); keeps ids right on a Windows test host
        return rel[..^Suffix.Length].Replace('/', '-');
    }

    private sealed record ParsedEntry(string Name, string? Exec, bool Visible, string FilePath);

    /// <summary>Reads the <c>[Desktop Entry]</c> group only: null unless <c>Type=Application</c> with a non-empty unlocalized
    /// <c>Name</c>; <c>NoDisplay</c>/<c>Hidden</c> = true makes it invisible (still the winner of its id).</summary>
    private static ParsedEntry? Parse(string file, IEnumerable<string> lines)
    {
        bool inGroup = false;
        string? type = null, name = null, exec = null;
        bool hidden = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (line[0] == '[')
            {
                if (inGroup)
                {
                    break; // the next group (e.g. [Desktop Action new-window]) — its keys must not leak into the entry
                }

                inGroup = line == GroupHeader;
                continue;
            }

            if (!inGroup)
            {
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].TrimEnd();
            var value = line[(eq + 1)..].TrimStart();
            switch (key)
            {
                case "Type": type ??= value; break; // first occurrence wins, like the spec's "keys must not repeat"
                case "Name": name ??= value; break;  // exact key only — Name[de] etc. are the localized variants
                case "Exec": exec ??= value; break;
                case "NoDisplay" or "Hidden" when IsTrue(value): hidden = true; break;
            }
        }

        return type == "Application" && !string.IsNullOrWhiteSpace(name) ? new ParsedEntry(name, exec, !hidden, file) : null;
    }

    private static bool IsTrue(string value) => value.Equals("true", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> DesktopFiles(string applicationsDir)
    {
        if (!Directory.Exists(applicationsDir))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(applicationsDir, "*" + Suffix, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(f => f.EndsWith(Suffix, StringComparison.Ordinal)) // the pattern also matches e.g. "x.desktop~" on some platforms
                .Order(StringComparer.Ordinal)
                .ToList(); // materialized inside the try: enumeration errors surface here, not in the caller
        }
        catch (Exception) { return []; } // vanished / unreadable dir — the other dirs still list
    }

    private static IEnumerable<string> ReadLines(string file)
    {
        try { return File.ReadAllLines(file); }
        catch (Exception) { return []; } // unreadable / dangling symlink (common in flatpak exports after an uninstall) → not an app
    }
}
