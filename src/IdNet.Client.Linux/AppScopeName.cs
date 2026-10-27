using System.Text;
using System.Text.RegularExpressions;

namespace IdNet.Client.Linux;

/// <summary>Maps a systemd unit name (= its cgroup directory name) to the desktop-id of the application it runs (plan
/// linux-per-app-split-tunnel step 7). Recognised: the systemd XDG desktop-app convention
/// <c>app[-&lt;launcher&gt;]-&lt;ApplicationID&gt;-&lt;RANDOM&gt;.scope</c> and
/// <c>app[-&lt;launcher&gt;]-&lt;ApplicationID&gt;[@&lt;RANDOM&gt;].service</c> with the launchers <c>gnome</c>, <c>kde</c>,
/// <c>flatpak</c>, <c>idnet</c> (our <c>run</c> helper) or none, and Snap's <c>snap.&lt;snap&gt;.&lt;app&gt;-&lt;uuid&gt;.scope</c>
/// (→ <c>&lt;snap&gt;_&lt;app&gt;</c>, the id of the <c>.desktop</c> file snapd exports). Order per spike finding 6: strip
/// <c>app-</c>, a known launcher and the last <c>-&lt;suffix&gt;</c> (or <c>@&lt;suffix&gt;.service</c>) on the ESCAPED name, then
/// unescape <c>\xNN</c> — so <c>my\x2dapp</c> stays one id, while raw dashes a foreign launcher left unescaped are taken as-is.
/// Everything else (<c>session-2.scope</c>, <c>dbus.service</c>, slices, <c>run-r….scope</c>) is not an app → null.</summary>
public static partial class AppScopeName
{
    private const string AppPrefix = "app-";
    private const string ScopeSuffix = ".scope";
    private const string ServiceSuffix = ".service";
    private const string DesktopSuffix = ".desktop";

    private static readonly string[] Launchers = ["gnome-", "kde-", "flatpak-", "idnet-"];

    /// <summary>Snapd's transient scope: <c>snap.&lt;snap[_instance]&gt;.&lt;app&gt;-&lt;uuid&gt;.scope</c> (older snapd: <c>.&lt;uuid&gt;</c>).
    /// Hooks (<c>snap.x.hook.configure-…</c>) have a dotted app part and do not match.</summary>
    [GeneratedRegex(@"^snap\.([a-z0-9-]+(?:_[a-z0-9]+)?)\.([A-Za-z0-9-]+)[-.][0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.scope$")]
    private static partial Regex SnapScope();

    /// <summary>The desktop-id of the app a unit runs, or null when the name follows no recognised app convention.</summary>
    public static string? TryParse(string? unitName)
    {
        if (string.IsNullOrEmpty(unitName))
        {
            return null;
        }

        if (unitName.StartsWith("snap.", StringComparison.Ordinal))
        {
            var m = SnapScope().Match(unitName);
            return m.Success ? $"{m.Groups[1].Value}_{m.Groups[2].Value}" : null;
        }

        if (!unitName.StartsWith(AppPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        string? escaped;
        if (unitName.EndsWith(ScopeSuffix, StringComparison.Ordinal))
        {
            // scopes always carry a random suffix (XDG convention; our run helper always appends one)
            var body = StripLauncher(unitName[AppPrefix.Length..^ScopeSuffix.Length]);
            int dash = body.LastIndexOf('-');
            escaped = dash > 0 && dash < body.Length - 1 ? body[..dash] : null;
        }
        else if (unitName.EndsWith(ServiceSuffix, StringComparison.Ordinal))
        {
            var body = StripLauncher(unitName[AppPrefix.Length..^ServiceSuffix.Length]);
            int at = body.IndexOf('@');
            escaped = at < 0 ? body : at > 0 && at < body.Length - 1 ? body[..at] : null; // "@<RANDOM>" is optional for services
        }
        else
        {
            return null; // slices (app-gnome-x.slice) are containers, not apps
        }

        if (string.IsNullOrEmpty(escaped))
        {
            return null;
        }

        var id = Unescape(escaped);
        return id.Length == 0 || id.Any(char.IsControl) ? null : id;
    }

    /// <summary>True when <paramref name="desktopId"/> is in <paramref name="allowedApps"/>, an optional trailing <c>.desktop</c>
    /// stripped on either side (UI/API entries may carry it; ids like <c>org.telegram.desktop</c> end in it legitimately).</summary>
    public static bool IsAllowed(string desktopId, IEnumerable<string> allowedApps) => IsAllowed(desktopId, AllowSet(allowedApps));

    /// <summary><see cref="IsAllowed(string, IEnumerable{string})"/> against a set prepared once by <see cref="AllowSet"/>.</summary>
    public static bool IsAllowed(string desktopId, IReadOnlySet<string> allowSet) =>
        allowSet.Contains(desktopId) || allowSet.Contains(StripDesktop(desktopId));

    /// <summary>The allowlist as a lookup set holding each entry both as given and without a trailing <c>.desktop</c>.</summary>
    public static IReadOnlySet<string> AllowSet(IEnumerable<string> allowedApps)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in allowedApps)
        {
            var id = raw?.Trim();
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            set.Add(id);
            set.Add(StripDesktop(id));
        }

        return set;
    }

    /// <summary>The id without one trailing <c>.desktop</c> (kept as is when nothing else would be left) — the tolerance every
    /// app-id match here applies on both sides.</summary>
    internal static string StripDesktop(string id) =>
        id.Length > DesktopSuffix.Length && id.EndsWith(DesktopSuffix, StringComparison.Ordinal) ? id[..^DesktopSuffix.Length] : id;

    private static string StripLauncher(string body)
    {
        foreach (var launcher in Launchers)
        {
            if (body.StartsWith(launcher, StringComparison.Ordinal))
            {
                return body[launcher.Length..];
            }
        }

        return body;
    }

    /// <summary>systemd's <c>\xNN</c> unescaping (each escape is one byte; multi-byte UTF-8 sequences decode together). A
    /// backslash not followed by two hex digits is kept literally.</summary>
    private static string Unescape(string s)
    {
        if (!s.Contains('\\'))
        {
            return s;
        }

        var sb = new StringBuilder(s.Length);
        var pending = new List<byte>(); // consecutive escaped bytes, decoded together
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 3 < s.Length && s[i + 1] == 'x' && char.IsAsciiHexDigit(s[i + 2]) && char.IsAsciiHexDigit(s[i + 3]))
            {
                pending.Add(Convert.ToByte(s.Substring(i + 2, 2), 16));
                i += 3;
                continue;
            }

            Flush(sb, pending);
            sb.Append(s[i]);
        }

        Flush(sb, pending);
        return sb.ToString();
    }

    private static void Flush(StringBuilder sb, List<byte> pending)
    {
        if (pending.Count > 0)
        {
            sb.Append(Encoding.UTF8.GetString([.. pending]));
            pending.Clear();
        }
    }
}
