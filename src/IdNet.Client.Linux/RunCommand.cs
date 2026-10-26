using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace IdNet.Client.Linux;

/// <summary>The one-shot <c>run &lt;desktop-id&gt; [-- cmd args]</c> command (plan linux-per-app-split-tunnel step 9): the fallback
/// launcher for apps started outside the desktop's launcher (terminal, scripts). It starts the app's command — the entry's
/// <c>Exec</c> with field codes stripped, or the explicit command after <c>--</c> — in its own transient systemd user scope
/// <c>app-idnet-&lt;escaped id&gt;-&lt;random&gt;.scope</c>, which <see cref="AppScopeName.TryParse"/> maps back to the desktop-id, so the
/// scope watcher tags its connections like a menu-launched instance. No root and no IPC to the running client: it only needs the
/// invoking user's systemd manager. The exit code of the command is passed through (<c>systemd-run --scope</c> execs it).</summary>
internal static class RunCommand
{
    private const string UnitPrefix = "app-idnet-";
    private const string UnitSuffix = ".scope";
    private const int UnitNameMax = 255; // systemd's UNIT_NAME_MAX (256 incl. the NUL)
    private const string FieldCodes = "fFuUickdDnNvm"; // spec codes + the deprecated ones (%d %D %n %N %v %m) — all dropped

    /// <summary>The OS seams: the desktop entry lookup, environment, file-existence probe and the process runner (argv → exit
    /// code) — so tests never spawn <c>systemd-run</c>.</summary>
    internal sealed record Seams(
        Func<string, LinuxDesktopEntry?> FindEntry,
        Func<string, string?> GetEnv,
        Func<string, bool> PathExists,
        Func<IReadOnlyList<string>, int> Execute);

    public static int Run(string[] args, string binary) => Run(args, binary, new Seams(
        id => new LinuxDesktopAppInventory().Find(id),
        Environment.GetEnvironmentVariable,
        Path.Exists, // the bus/private entries are sockets — Path.Exists covers any file type
        Execute), Console.Out, Console.Error);

    internal static int Run(string[] args, string binary, Seams seams, TextWriter stdout, TextWriter stderr)
    {
        var usage = $"usage: {binary} run <desktop-id> [-- command args…] — start an app in its own systemd user scope so per-app tunnel selection catches it (run as your desktop user, not via sudo)";
        if (args.Length >= 2 && args[1] is "-h" or "--help") { stdout.WriteLine(usage); return 0; }

        var (desktopId, command, parseError) = ParseArgs(args);
        if (parseError is not null) { stderr.WriteLine(parseError); stderr.WriteLine(usage); return 2; }

        if (command is null)
        {
            var entry = seams.FindEntry(desktopId!);
            if (entry is null) { stderr.WriteLine($"error: no visible application with desktop-id '{desktopId}' (see the app list in the web ui, or give the command explicitly: {binary} run <desktop-id> -- <command>)"); return 1; }
            if (string.IsNullOrWhiteSpace(entry.Exec)) { stderr.WriteLine($"error: '{entry.DesktopId}' ({entry.FilePath}) has no Exec line — give the command explicitly: {binary} run {entry.DesktopId} -- <command>"); return 1; }

            command = SplitExec(entry.Exec);
            if (command.Count == 0) { stderr.WriteLine($"error: the Exec line of '{entry.DesktopId}' ({entry.FilePath}) is empty after stripping field codes: {entry.Exec}"); return 1; }
            desktopId = entry.DesktopId; // the canonical id (Find tolerates a trailing ".desktop")
        }

        string unit;
        try { unit = UnitName(desktopId!, RandomSuffix()); }
        catch (ArgumentException ex) { stderr.WriteLine($"error: {ex.Message}"); return 2; }

        // No user manager → fail with a clear message before systemd-run prints a bus error. systemd-run --user reaches the
        // manager through $XDG_RUNTIME_DIR (its private socket or the user bus); sudo / su without a login session drop it.
        var runtimeDir = seams.GetEnv("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(runtimeDir))
        {
            stderr.WriteLine($"error: XDG_RUNTIME_DIR is not set — no systemd user manager to start the app scope in. Run '{binary} run' as your logged-in desktop user (not via sudo/su).");
            return 1;
        }

        if (!seams.PathExists(Path.Combine(runtimeDir, "systemd", "private")) && !seams.PathExists(Path.Combine(runtimeDir, "bus")))
        {
            stderr.WriteLine($"error: no systemd user manager reachable under {runtimeDir} (neither systemd/private nor bus exists) — '{binary} run' needs a logged-in session with 'systemctl --user' working.");
            return 1;
        }

        try
        {
            return seams.Execute(SystemdRunArgv(unit, command));
        }
        catch (Win32Exception ex)
        {
            stderr.WriteLine($"error: could not start systemd-run ({ex.Message}) — '{binary} run' needs systemd.");
            return 1;
        }
    }

    /// <summary><c>run &lt;id&gt;</c> or <c>run &lt;id&gt; -- &lt;cmd&gt; [args…]</c>; anything else is a usage error.</summary>
    internal static (string? DesktopId, IReadOnlyList<string>? Command, string? Error) ParseArgs(string[] args)
    {
        if (args.Length < 2 || args[1] == "--" || string.IsNullOrWhiteSpace(args[1])) { return (null, null, "error: missing <desktop-id>"); }
        if (args[1].StartsWith('-')) { return (null, null, $"error: unknown option '{args[1]}'"); }
        if (args.Length == 2) { return (args[1], null, null); }
        if (args[2] != "--") { return (null, null, $"error: unexpected '{args[2]}' — put the command after '--'"); }
        if (args.Length == 3) { return (null, null, "error: no command after '--'"); }
        return (args[1], args[3..], null);
    }

    /// <summary>The <c>systemd-run</c> argv (program first) that starts <paramref name="command"/> in scope <paramref name="unit"/>.</summary>
    internal static IReadOnlyList<string> SystemdRunArgv(string unit, IReadOnlyList<string> command) =>
        ["systemd-run", "--user", "--scope", "--quiet", $"--unit={unit}", "--", .. command];

    /// <summary><c>app-idnet-&lt;escaped id&gt;-&lt;suffix&gt;.scope</c>. Spike finding 6: systemd keeps <c>--unit</c> verbatim, so the
    /// id is escaped here (<see cref="EscapeId"/>) and the suffix is always appended — the parser strips the LAST <c>-…</c>.</summary>
    internal static string UnitName(string desktopId, string suffix)
    {
        if (string.IsNullOrEmpty(desktopId) || desktopId.Any(char.IsControl)) { throw new ArgumentException($"invalid desktop-id '{desktopId}'"); }
        if (suffix.Length == 0 || suffix.Any(c => !char.IsAsciiLetterOrDigit(c))) { throw new ArgumentException($"invalid unit suffix '{suffix}'"); }

        var name = $"{UnitPrefix}{EscapeId(desktopId)}-{suffix}{UnitSuffix}";
        return name.Length <= UnitNameMax ? name : throw new ArgumentException($"desktop-id '{desktopId}' is too long for a systemd unit name ({name.Length} > {UnitNameMax} chars escaped)");
    }

    /// <summary>systemd-escape's string escaping in pure C#: <c>[A-Za-z0-9:_.]</c> kept, every other UTF-8 byte (notably <c>-</c>,
    /// so it cannot be confused with the separators) → lowercase <c>\xNN</c>, a leading <c>.</c> escaped too. Deviation: <c>/</c>
    /// becomes <c>\x2f</c> (systemd-escape maps it to <c>-</c>, which would not round-trip; desktop-ids never contain it anyway).</summary>
    internal static string EscapeId(string id)
    {
        var sb = new StringBuilder(id.Length);
        var bytes = Encoding.UTF8.GetBytes(id);
        for (int i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            bool keep = b < 0x80 && (char.IsAsciiLetterOrDigit((char)b) || b is (byte)':' or (byte)'_' || (b == (byte)'.' && i > 0));
            if (keep)
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append("\\x").Append(b.ToString("x2"));
            }
        }

        return sb.ToString();
    }

    /// <summary>Splits a desktop-entry <c>Exec</c> value into argv and strips field codes. Documented subset of the Desktop Entry
    /// spec: (1) the string-value escapes <c>\s \n \t \r \\</c> are decoded first; (2) arguments are separated by unquoted
    /// whitespace; a <c>"…"</c> part is literal except that <c>\"</c> <c>\`</c> <c>\$</c> <c>\\</c> yield the escaped char; (3) field
    /// codes <c>%f %F %u %U %i %c %k</c> (and the deprecated <c>%d %D %n %N %v %m</c>) are dropped — we never pass files/URLs, icon
    /// or name — <c>%%</c> becomes <c>%</c>, any other <c>%X</c> is kept literally; an argument that consisted only of dropped field
    /// codes disappears instead of becoming an empty argument.</summary>
    internal static IReadOnlyList<string> SplitExec(string exec)
    {
        var value = DecodeStringEscapes(exec);
        var argv = new List<string>();
        var current = new StringBuilder();
        bool inArg = false, quoted = false, inQuotes = false, droppedCode = false;

        void EndArg()
        {
            if (inArg && (current.Length > 0 || (quoted && !droppedCode)))
            {
                argv.Add(current.ToString());
            }

            current.Clear();
            inArg = quoted = droppedCode = false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    inQuotes = false;
                }
                else if (c == '\\' && i + 1 < value.Length && value[i + 1] is '"' or '`' or '$' or '\\')
                {
                    current.Append(value[++i]);
                }
                else if (c == '%')
                {
                    i = AppendPercent(value, i, current, ref droppedCode);
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                EndArg();
                continue;
            }

            inArg = true;
            if (c == '"')
            {
                inQuotes = quoted = true;
            }
            else if (c == '%')
            {
                i = AppendPercent(value, i, current, ref droppedCode);
            }
            else
            {
                current.Append(c);
            }
        }

        EndArg(); // an unterminated quote simply ends with the value
        return argv;
    }

    /// <summary>Handles the <c>%</c> at <paramref name="i"/>; returns the index of the last char consumed.</summary>
    private static int AppendPercent(string value, int i, StringBuilder current, ref bool droppedCode)
    {
        if (i + 1 >= value.Length)
        {
            current.Append('%'); // a trailing lone '%' is kept literally
            return i;
        }

        var code = value[i + 1];
        if (code == '%')
        {
            current.Append('%');
        }
        else if (FieldCodes.Contains(code))
        {
            droppedCode = true;
        }
        else
        {
            current.Append('%').Append(code);
        }

        return i + 1;
    }

    /// <summary>The Desktop Entry string-value escapes (<c>\s \n \t \r \\</c>); applied before the quoting rules, per the spec. Any
    /// other backslash is left for the quoting layer.</summary>
    private static string DecodeStringEscapes(string s)
    {
        if (!s.Contains('\\'))
        {
            return s;
        }

        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char? decoded = s[i + 1] switch { 's' => ' ', 'n' => '\n', 't' => '\t', 'r' => '\r', '\\' => '\\', _ => null };
                if (decoded is not null)
                {
                    sb.Append(decoded.Value);
                    i++;
                    continue;
                }
            }

            sb.Append(s[i]);
        }

        return sb.ToString();
    }

    /// <summary>8 lowercase hex chars — no <c>-</c>, so the parser's "last <c>-</c>" split stays unambiguous.</summary>
    private static string RandomSuffix() => RandomNumberGenerator.GetHexString(8, lowercase: true);

    /// <summary>Runs argv with the terminal inherited and waits; Ctrl+C reaches the app (same process group) while this process
    /// keeps waiting, so the app's own exit code is still passed through.</summary>
    private static int Execute(IReadOnlyList<string> argv)
    {
        var psi = new ProcessStartInfo(argv[0]) { UseShellExecute = false };
        foreach (var a in argv.Skip(1))
        {
            psi.ArgumentList.Add(a);
        }

        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => ctx.Cancel = true);
        using var process = Process.Start(psi) ?? throw new Win32Exception("Process.Start returned null");
        process.WaitForExit();
        return process.ExitCode;
    }
}
