using System.IO;
using System.Text.Json;
using IdNet.Core.Install;
using IdNet.Core.Net;
using IdNet.Server.Backup;
using IdNet.Server.Maintenance;

namespace IdNet.Server.Install;

/// <summary>What <c>idnet-server install-service</c> installs (spec #215): the knobs the retired shell installer took.
/// The admin token arrives through <see cref="WebToken"/> (read from stdin or a 0600 file by the parser) — never from
/// argv (#211).</summary>
public sealed record ServerInstallOptions
{
    /// <summary>Directory the binary is installed into.</summary>
    public string Prefix { get; init; } = "/usr/local/bin";

    /// <summary>systemd unit name (with or without <c>.service</c>).</summary>
    public string Unit { get; init; } = "idnet-server";

    /// <summary>Service account. Spec #461: <c>root</c> by default — the confined root unit (bounding set
    /// <c>CAP_NET_ADMIN</c>, <c>NoNewPrivileges</c>, <c>ProtectSystem=full</c> with one <c>ReadWritePaths=</c> for the binary's
    /// directory) lets the server replace its own binary from the web UI; <c>--run-as USER</c> keeps the unprivileged mode,
    /// where the Server updates card checks but cannot install.</summary>
    public string RunAs { get; init; } = "root";

    public int TcpPort { get; init; } = 7443;
    public int UdpPort { get; init; } = 7443;

    /// <summary>Server state directory (server key, networks, clients, logs).</summary>
    public string DataDir { get; init; } = "/var/lib/idnet";

    /// <summary>Embedded web UI port; null = the UI is off (no <c>--web-port</c> argument, like the old installer).</summary>
    public int? WebPort { get; init; } = 8787;

    /// <summary>Trusted reverse-proxy addresses (<c>--trust-proxy</c>, repeatable) — rendered as the
    /// <c>IDNET_WEB_TRUST_PROXY</c> env, never as per-entry ExecStart arguments (spec #236).</summary>
    public IReadOnlyList<string> TrustProxy { get; init; } = [];

    /// <summary>The admin token to persist into <c>/etc/idnet/web.env</c>; null = none supplied (the server generates and masks one).</summary>
    public string? WebToken { get; init; }

    public bool Force { get; init; }
    public bool DryRun { get; init; }

    /// <summary>Legacy flags accepted and ignored (spec #461: <c>--dl</c>, <c>--no-dl</c>, <c>--dl-dir DIR</c>) — one warning
    /// line each, printed on stderr by the install before anything else.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>What <c>uninstall-service</c> removes.</summary>
public sealed record ServerUninstallOptions
{
    public string Prefix { get; init; } = "/usr/local/bin";
    public string Unit { get; init; } = "idnet-server";

    /// <summary>The state directory — the option default, or the <c>--data</c> value.</summary>
    public string DataDir { get; init; } = "/var/lib/idnet";

    /// <summary>True when <c>--data</c> was given explicitly. Spec #443: when it is NOT explicit, <c>--purge-data</c>
    /// resolves the data dir from the installed unit's <c>ExecStart</c> (read before the unit file goes away) — the
    /// unit may run a data dir the option default never names.</summary>
    public bool DataDirExplicit { get; init; }

    public bool PurgeData { get; init; }
    public bool DryRun { get; init; }
}

/// <summary>The server's self-installer (spec #215): the product owns what the deleted shell installer did — the
/// service account, the data directory, the 0600 <c>web.env</c>, the systemd unit (rendered by the shared
/// <see cref="SystemdUnit"/>) and the enable/start/restart cycle. Since spec #334 it also persists IPv4 forwarding for
/// the always-on built-in exit in its OWN <c>/etc/sysctl.d/90-idnet-server.conf</c> (never the client's
/// <c>90-idnet.conf</c>) and drains that file, the <c>ip_forward</c> runtime value and the exit-NAT chains on uninstall
/// (#247). Re-running it updates the binary and restarts the service while keeping state and the env file intact — the
/// unit too, apart from being rewritten from the flags on <c>--force</c>. Every outside call goes through
/// <see cref="IProcessRunner"/>, so the whole matrix is testable off a systemd host.</summary>
public sealed class ServerInstallService
{
    /// <summary>The canonical installed binary name (the unit's <c>ExecStart</c> target).</summary>
    public const string BinaryName = "idnet-server";

    /// <summary>The SERVER's forwarding drop-in — deliberately not the client's <c>90-idnet.conf</c>, whose uninstall
    /// removes it: a host running both must not lose the server's forwarding persistence to a client uninstall (#334).</summary>
    public const string SysctlDropInFileName = "90-idnet-server.conf";

    /// <summary>The drop-in's exact content (the installer test pins it verbatim).</summary>
    public const string ForwardingDropInContent = "net.ipv4.ip_forward=1\n";

    /// <summary>Where the unit file goes (a temp dir in tests).</summary>
    public string UnitDirectory { get; set; } = "/etc/systemd/system";

    /// <summary>Where the server's forwarding drop-in goes (a temp dir in tests).</summary>
    public string SysctlDropInDirectory { get; set; } = "/etc/sysctl.d";

    /// <summary>The full path of the server-owned <c>/etc/sysctl.d/90-idnet-server.conf</c>.</summary>
    public string SysctlDropInPath => Path.Combine(SysctlDropInDirectory, SysctlDropInFileName);

    /// <summary>The shared <c>/etc/idnet</c> directory (the optional <c>web.env</c> lives here).</summary>
    public string EtcIdnetDirectory { get; set; } = "/etc/idnet";

    /// <summary>The optional admin-token env file.</summary>
    public string WebEnvFile { get; set; } = "/etc/idnet/web.env";

    /// <summary>Whether this process runs as root (production: <see cref="Environment.IsPrivilegedProcess"/>).</summary>
    public Func<bool>? IsRootProbe { get; set; }

    /// <summary>This process's executable (a fake in tests).</summary>
    public Func<string?>? ExecutablePathProvider { get; set; }

    /// <summary>The runner behind every <c>systemctl</c>/<c>useradd</c>/<c>chown</c>/<c>id</c> call.</summary>
    public IProcessRunner? Runner { get; set; }

    private IProcessRunner Process => Runner ??= new ProcessRunner();

    private string UnitFileFor(string unit) => unit.EndsWith(".service", StringComparison.Ordinal) ? unit : unit + ".service";

    /// <summary><c>install-service</c> entry point: parse, install/update, return the process exit code.</summary>
    public static int RunInstall(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr)
    {
        var (options, error) = ParseInstall(args, () => stdin.ReadLine());
        if (options is null)
        {
            stderr.WriteLine(error);
            return 2;
        }

        return new ServerInstallService().InstallAsync(options, stdout, stderr).GetAwaiter().GetResult();
    }

    /// <summary><c>uninstall-service</c> entry point.</summary>
    public static int RunUninstall(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var (options, error) = ParseUninstall(args);
        if (options is null)
        {
            stderr.WriteLine(error);
            return 2;
        }

        return new ServerInstallService().UninstallAsync(options, stdout, stderr).GetAwaiter().GetResult();
    }

    /// <summary>Parses the <c>install-service</c> flags. <paramref name="readStdin"/> supplies the token for
    /// <c>--web-token-stdin</c> (the deploy procedure pipes it, so it never reaches argv).</summary>
    public static (ServerInstallOptions? Options, string? Error) ParseInstall(string[] args, Func<string?> readStdin)
    {
        var o = new ServerInstallOptions();
        string? tokenStdin = null;
        string? tokenFile = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--prefix": if (!Next(args, ref i, out var prefix)) { return (null, "--prefix needs a DIRECTORY"); } o = o with { Prefix = prefix! }; break;
                case "--unit": if (!Next(args, ref i, out var unit)) { return (null, "--unit needs a NAME"); } o = o with { Unit = unit! }; break;
                case "--run-as": if (!Next(args, ref i, out var user)) { return (null, "--run-as needs a USER"); } o = o with { RunAs = user! }; break;
                case "--tcp": if (!Next(args, ref i, out var tcp) || !int.TryParse(tcp, out var tcpPort)) { return (null, "--tcp needs a PORT"); } o = o with { TcpPort = tcpPort }; break;
                case "--udp": if (!Next(args, ref i, out var udp) || !int.TryParse(udp, out var udpPort)) { return (null, "--udp needs a PORT"); } o = o with { UdpPort = udpPort }; break;
                case "--data": if (!Next(args, ref i, out var data)) { return (null, "--data needs a DIRECTORY"); } o = o with { DataDir = data! }; break;
                case "--web-port":
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                    {
                        var value = args[++i];
                        if (value == "off") { o = o with { WebPort = null }; }
                        else if (int.TryParse(value, out var port) && port is > 0 and <= 65535) { o = o with { WebPort = port }; }
                        else { return (null, $"bad --web-port value '{value}'"); }
                    }

                    break;
                case "--trust-proxy": if (!Next(args, ref i, out var proxy)) { return (null, "--trust-proxy needs an IP or CIDR"); } o = o with { TrustProxy = [.. o.TrustProxy, proxy!] }; break;
                case "--dl":
                case "--no-dl":
                    o = o with { Warnings = [.. o.Warnings, LegacyFlagWarning(args[i])] };
                    break;
                case "--dl-dir":
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                    {
                        i++; // the value is consumed and dropped with the flag
                    }

                    o = o with { Warnings = [.. o.Warnings, LegacyFlagWarning("--dl-dir")] };
                    break;
                case "--web-token-stdin": tokenStdin = "stdin"; break;
                case "--web-token-file": if (!Next(args, ref i, out var file)) { return (null, "--web-token-file needs a PATH"); } tokenFile = file; break;
                case "--force": o = o with { Force = true }; break;
                case "--dry-run": o = o with { DryRun = true }; break;
                case "-h":
                case "--help": return (null, Help());
                default: return (null, $"unknown option '{args[i]}'\n{Help()}");
            }
        }

        if (tokenStdin is not null && tokenFile is not null)
        {
            return (null, "--web-token-stdin and --web-token-file are mutually exclusive");
        }

        if (tokenStdin is not null)
        {
            var token = readStdin();
            if (string.IsNullOrWhiteSpace(token)) { return (null, "--web-token-stdin: no token on stdin"); }
            o = o with { WebToken = token.Trim() };
        }
        else if (tokenFile is not null)
        {
            try
            {
                o = o with { WebToken = File.ReadAllText(tokenFile).Trim() };
            }
            catch (Exception ex)
            {
                return (null, $"--web-token-file '{tokenFile}' is unreadable: {ex.Message}");
            }
        }

        // #441: a control character in an option would split the unit's Environment= line or the web.env assignment
        // systemd reads, so the parse refuses it with exit 2 before anything is written.
        var refusal = ControlCharRefusal(o, tokenStdin is not null ? "--web-token-stdin" : "--web-token-file");
        if (refusal is not null)
        {
            return (null, refusal);
        }

        return (o, null);
    }

    /// <summary>Parses the <c>uninstall-service</c> flags.</summary>
    public static (ServerUninstallOptions? Options, string? Error) ParseUninstall(string[] args)
    {
        var o = new ServerUninstallOptions();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--prefix": if (!Next(args, ref i, out var prefix)) { return (null, "--prefix needs a DIRECTORY"); } o = o with { Prefix = prefix! }; break;
                case "--unit": if (!Next(args, ref i, out var unit)) { return (null, "--unit needs a NAME"); } o = o with { Unit = unit! }; break;
                case "--data": if (!Next(args, ref i, out var data)) { return (null, "--data needs a DIRECTORY"); } o = o with { DataDir = data!, DataDirExplicit = true }; break;
                case "--purge-data": o = o with { PurgeData = true }; break;
                case "--dry-run": o = o with { DryRun = true }; break;
                case "-h":
                case "--help": return (null, UninstallHelp());
                default: return (null, $"unknown option '{args[i]}'\n{UninstallHelp()}");
            }
        }

        return (o, null);
    }

    /// <summary>Spec #461: the one warning a retired downloads flag earns — accepted so an existing deploy command keeps working.</summary>
    internal static string LegacyFlagWarning(string flag) =>
        $"warning: {flag} is ignored — the server no longer hosts client downloads (clients update from GitHub Releases)";

    /// <summary>#441: the <c>web.env</c> line for a pinned admin token. systemd's env-file parser drops a backslash in
    /// an unquoted value and reads a leading quote as a quote start, so a token holding whitespace, a quote, a
    /// backslash, a backtick or a dollar is written double-quoted with exactly the escapes the parser unescapes inside
    /// double quotes (<c>\"</c>, <c>\\</c>, `` \` `` and <c>\$</c> — systemd's own SHELL_NEED_ESCAPE set); a plain token
    /// stays byte-identical to the unquoted form every install wrote before.</summary>
    internal static string WebEnvLine(string token)
    {
        if (token.IndexOfAny([' ', '\t', '"', '\'', '\\', '`', '$']) < 0)
        {
            return $"IDNET_WEB_TOKEN={token}\n";
        }

        var escaped = token
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal);
        return $"IDNET_WEB_TOKEN=\"{escaped}\"\n";
    }

    /// <summary>#441: refuses a control character (below 0x20 or 0x7F) in an install option whose value lands in the
    /// rendered unit or <c>web.env</c> — a CR/LF would split the <c>Environment=</c> line or the env-file assignment and
    /// inject the rest as directives. Null when every value is a clean single line, else the refusal naming the first
    /// offending option (the retired <c>--dl-dir</c> is exempt: its value is consumed and dropped, never written).</summary>
    private static string? ControlCharRefusal(ServerInstallOptions o, string tokenOption)
    {
        foreach (var (option, value) in new[] { ("--prefix", o.Prefix), ("--unit", o.Unit), ("--run-as", o.RunAs), ("--data", o.DataDir) })
        {
            if (SystemdUnit.HasControlChar(value))
            {
                return $"{option} must be a single line without control characters";
            }
        }

        foreach (var proxy in o.TrustProxy)
        {
            if (SystemdUnit.HasControlChar(proxy))
            {
                return "--trust-proxy must be a single line without control characters";
            }
        }

        if (o.WebToken is { } token && SystemdUnit.HasControlChar(token))
        {
            return $"{tokenOption} must be a single line without control characters";
        }

        return null;
    }

    private static bool Next(string[] args, ref int i, out string? value)
    {
        if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
        {
            value = null;
            return false;
        }

        value = args[++i];
        return true;
    }

    private static string Help() => """
        usage: idnet-server install-service [--prefix DIR] [--unit NAME] [--run-as USER]
                                            [--tcp PORT] [--udp PORT] [--data DIR]
                                            [--web-port [PORT]|off] [--trust-proxy IP|CIDR]...
                                            [--web-token-stdin | --web-token-file PATH] [--force] [--dry-run]
        install this server as a systemd service, or update the installed one in place.
        The embedded mesh node is the mesh's built-in internet exit — always on; approve this
        server's device in Devices to make the exit effective. IPv4 forwarding is persisted in
        /etc/sysctl.d/90-idnet-server.conf, which install writes and uninstall removes.
        The service runs as root by default, confined by its unit (bounding set CAP_NET_ADMIN,
        NoNewPrivileges, ProtectSystem=full with ReadWritePaths= for --prefix only), so the web UI's
        Server updates card can install a new release; --run-as USER keeps an unprivileged service
        (updates are then checked but installed with install-server.sh). The admin token is read
        from stdin or a file — never from argv. A re-run keeps the unit; --force rewrites it from
        the flags given (the supported way to change --web-port, --trust-proxy or --run-as) and
        re-owns the data directory for the service user. A supplied token always replaces web.env.
        --dl, --no-dl and --dl-dir are accepted and ignored (the server no longer hosts downloads).
        """;

    private static string UninstallHelp() => """
        usage: idnet-server uninstall-service [--prefix DIR] [--unit NAME] [--data DIR] [--purge-data] [--dry-run]
        remove the service and binary, the built-in exit's forwarding drop-in and its NAT state.
        --purge-data also deletes /etc/idnet, the state directory (the installed unit's --data unless --data is
        given), every <data>.pre-restore-* restore safety copy — including one kept as a manual rollback point —
        and every .<name>.restore-* staging leftover; backup archives in an external backup dir are kept and
        named. Any path that cannot be deleted is reported and the command exits 1; --dry-run lists the plan.
        """;

    /// <summary>Installs or updates the service. Returns 0 on success, 1 on a refusal/failure (the reason on <paramref name="stderr"/>).</summary>
    public async Task<int> InstallAsync(ServerInstallOptions o, TextWriter stdout, TextWriter stderr)
    {
        foreach (var warning in o.Warnings)
        {
            stderr.WriteLine(warning); // spec #461: a retired flag is named once, never fatal
        }

        var unitFile = UnitFileFor(o.Unit);
        var unitName = Path.GetFileNameWithoutExtension(unitFile);
        var unitPath = Path.Combine(UnitDirectory, unitFile);
        var target = Path.Combine(o.Prefix, BinaryName);
        var descriptor = Descriptor(o, unitName, target);
        var unitText = SystemdUnit.Render(descriptor);
        var source = ExecutablePathProvider?.Invoke() ?? Environment.ProcessPath;
        if (source is null || !File.Exists(source))
        {
            stderr.WriteLine("cannot determine this process's executable path — download idnet-server again");
            return 1;
        }

        if (o.DryRun)
        {
            stdout.WriteLine($"+ install -m 0755 '{source}' '{target}'");
            if (o.RunAs == "root")
            {
                stdout.WriteLine("+ run as root (no service account)");
                stdout.WriteLine($"+ mkdir -p '{o.DataDir}' && chown -R root:root '{o.DataDir}'");
                var backupDir = ExternalBackupDirectory(o.DataDir, out var backupNote);
                if (backupDir is not null)
                {
                    stdout.WriteLine($"+ chown root:root '{backupDir}' (the configured backup dir outside the data dir, if it exists — not recursive)");
                    foreach (var archive in BackupArchivesIn(backupDir))
                    {
                        stdout.WriteLine($"+ chown -h root:root '{archive}'");
                    }
                }
                else if (backupNote is not null)
                {
                    stdout.WriteLine($"+ note: {backupNote}");
                }
            }
            else
            {
                stdout.WriteLine($"+ useradd --system --no-create-home --shell /usr/sbin/nologin {o.RunAs}");
                stdout.WriteLine($"+ mkdir -p '{o.DataDir}' && chown -R {o.RunAs}:{o.RunAs} '{o.DataDir}'");
            }

            stdout.WriteLine(o.WebToken is null ? $"+ keep {WebEnvFile} (no token supplied)" : $"+ write {WebEnvFile} (0600) with IDNET_WEB_TOKEN=***");
            stdout.WriteLine($"+ write {SysctlDropInPath} (0644) -> {ForwardingDropInContent.TrimEnd('\n')} (built-in exit forwarding)");
            stdout.WriteLine("+ sysctl -w net.ipv4.ip_forward=1 (best effort, before the unit starts)");
            stdout.WriteLine($"+ write {unitPath}:");
            foreach (var line in unitText.TrimEnd('\n').Split('\n'))
            {
                stdout.WriteLine("    " + line);
            }

            stdout.WriteLine($"+ systemctl daemon-reload && systemctl enable --now {unitFile}");
            stdout.WriteLine(o.Force
                ? "+ --force: an existing unit is rewritten from these flags and the data directory re-owned for its user"
                : "+ an existing unit is kept (pass --force to rewrite it)");
            return 0;
        }

        if (!(IsRootProbe?.Invoke() ?? Environment.IsPrivilegedProcess))
        {
            stderr.WriteLine("must run as root (use sudo), or --dry-run to preview.");
            return 1;
        }

        try
        {
            if (File.Exists(unitPath))
            {
                // UPDATE IN PLACE: state and the unit stay untouched (the unit is rewritten only on --force, which is
                // the supported way to change --web-port/--trust-proxy/--run-as on an existing install). A supplied token
                // always replaces /etc/idnet/web.env, exactly like the retired installer did.
                if (o.Force)
                {
                    // Spec #461: the rewritten unit may switch the service user (an `idnet` host moving to the root default).
                    // Without CAP_DAC_OVERRIDE in the bounding set root cannot read an idnet-owned 0600 file, so the data dir
                    // is re-owned for the unit's user BEFORE the unit that runs as it is written.
                    EnsureUser(o.RunAs);
                    EnsureServerDirectories(o);
                    File.WriteAllText(unitPath, unitText);
                    var forceReload = Run("systemctl", ["daemon-reload"]);
                    if (forceReload is not null)
                    {
                        stderr.WriteLine(forceReload);
                        return 1;
                    }
                }

                if (o.WebToken is not null)
                {
                    ServiceFiles.EnsureDirectory(EtcIdnetDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    ServiceFiles.WriteSecretFile(WebEnvFile, WebEnvLine(o.WebToken));
                }

                // The built-in exit always runs: an existing install gains/keeps its forwarding persistence BEFORE the
                // restart, so the restarted node's NAT has ip_forward when it re-converges. A write failure is a note —
                // the update itself (binary + restart) still succeeds.
                var forwardError = EnsureForwardingPersistence();
                if (forwardError is not null)
                {
                    stderr.WriteLine($"note: {forwardError} — forwarding may not survive a reboot");
                }

                ReplaceBinary(source, target);
                var restartError = Run("systemctl", ["restart", unitFile]);
                if (restartError is not null)
                {
                    stderr.WriteLine(restartError);
                    return 1;
                }

                var healthFailure = await CheckUnitRunning(unitFile);
                if (healthFailure is not null)
                {
                    stderr.WriteLine(healthFailure); // #444: a unit that did not stay running fails the update, no success line
                    return 1;
                }

                stdout.WriteLine($"updated {target} and restarted {unitFile}.");
                return 0;
            }

            EnsureUser(o.RunAs);
            ServiceFiles.CopyExecutable(source, target);
            EnsureServerDirectories(o);
            ServiceFiles.EnsureDirectory(EtcIdnetDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (o.WebToken is not null)
            {
                ServiceFiles.WriteSecretFile(WebEnvFile, WebEnvLine(o.WebToken));
            }

            var forwardingError = EnsureForwardingPersistence();
            if (forwardingError is not null)
            {
                stderr.WriteLine(forwardingError);
                return 1;
            }

            ServiceFiles.EnsureDirectory(UnitDirectory);
            File.WriteAllText(unitPath, unitText);
            var reloadError = Run("systemctl", ["daemon-reload"]);
            if (reloadError is not null)
            {
                stderr.WriteLine(reloadError);
                return 1;
            }

            var enableError = Run("systemctl", ["enable", "--now", unitFile]);
            if (enableError is not null)
            {
                stderr.WriteLine(enableError);
                return 1;
            }

            var unitHealthFailure = await CheckUnitRunning(unitFile);
            if (unitHealthFailure is not null)
            {
                stderr.WriteLine(unitHealthFailure); // #444: a unit that did not stay running fails the install, no success line
                return 1;
            }

            stdout.WriteLine($"installed {target} and started {unitFile} as {o.RunAs}.");
            stdout.WriteLine($"status : sudo systemctl status {unitFile}");
            stdout.WriteLine($"logs   : sudo journalctl -u {unitFile} -f");
            stdout.WriteLine(o.WebPort is { } port
                ? $"web ui : http://127.0.0.1:{port}/ — {(o.WebToken is null ? "the admin code is generated and logged MASKED; pin one with --web-token-stdin" : "the pinned admin code lives in /etc/idnet/web.env (0600)")}"
                : "web ui : disabled (--web-port off)");
            stdout.WriteLine("exit   : embedded mesh exit — always on; approve this server's device in Devices to make it effective");
            stdout.WriteLine($"forward: {SysctlDropInPath} ({ForwardingDropInContent.TrimEnd('\n')})");
            stdout.WriteLine(o.RunAs == "root"
                ? "update : the web ui's Server updates card (Maintenance) installs new releases"
                : $"update : runs as {o.RunAs} — the web ui checks for releases; install them with INSTALL.md's install-server.sh");
            return 0;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"install failed: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Removes the service/binary; <c>--purge-data</c> also removes <c>/etc/idnet</c>, the state dir, every
    /// <c>&lt;data&gt;.pre-restore-*</c> restore safety copy and every <c>&lt;parent&gt;/.&lt;name&gt;.restore-*</c> staging
    /// leftover (#443). The purge target is the installed unit's data dir unless <c>--data</c> is explicit; the plan is
    /// built before anything is deleted, every deletion is reported, external backup archives are kept and named, and a
    /// path that could not be deleted fails the command with exit 1 — the "server key is gone" claim is printed only
    /// when it is true.</summary>
    public async Task<int> UninstallAsync(ServerUninstallOptions o, TextWriter stdout, TextWriter stderr)
    {
        var unitFile = UnitFileFor(o.Unit);
        var unitPath = Path.Combine(UnitDirectory, unitFile);
        var target = Path.Combine(o.Prefix, BinaryName);

        // #443: the purge target — an explicit --data wins; otherwise the installed unit's own --data, read from the
        // unit text while the unit file still exists (systemctl disable and the unit deletion come after); otherwise
        // the option default. Resolved before the dry-run branch so the preview lists the very same plan.
        var dataDir = o.DataDir;
        if (o.PurgeData && !o.DataDirExplicit)
        {
            dataDir = InstalledUnitDataDir(unitFile) ?? o.DataDir;
        }

        if (o.DryRun)
        {
            stdout.WriteLine($"+ systemctl disable --now {unitFile}");
            stdout.WriteLine($"+ rm -f {SysctlDropInPath} (when present — the server-owned forwarding drop-in)");
            stdout.WriteLine("+ sysctl -w net.ipv4.ip_forward=0 (only when that drop-in existed: its presence is the ownership proof)");
            if (OperatingSystem.IsLinux()) // the teardown is Linux-only (iptables) — a no-op host gets no line claiming it
            {
                stdout.WriteLine("+ iptables: remove the built-in exit's IDNET/IDFWD jump rules and chains (when present, best effort)");
            }
            stdout.WriteLine($"+ rm -f {unitPath} && systemctl daemon-reload");
            stdout.WriteLine($"+ rm -f {target}");
            if (o.PurgeData)
            {
                var plan = BuildPurgePlan(dataDir);
                foreach (var path in plan.Delete)
                {
                    stdout.WriteLine($"+ rm -rf {path}");
                }

                if (plan.ManifestNote is not null)
                {
                    stdout.WriteLine($"+ note: {plan.ManifestNote}");
                }

                if (plan.KeptDir is not null && plan.KeptArchives > 0)
                {
                    stdout.WriteLine($"+ {KeptArchivesLine(plan.KeptArchives, plan.KeptDir)}");
                }
            }
            else
            {
                stdout.WriteLine($"+ keep {EtcIdnetDirectory} and {o.DataDir} (pass --purge-data to delete them)");
            }

            return 0;
        }

        if (!(IsRootProbe?.Invoke() ?? Environment.IsPrivilegedProcess))
        {
            stderr.WriteLine("must run as root (use sudo), or --dry-run to preview.");
            return 1;
        }

        try
        {
            Run("systemctl", ["disable", "--now", unitFile], bestEffort: true);

            // #334: the built-in exit's host state goes with the product, once the service is down. The SERVER's own
            // drop-in (never the client's 90-idnet.conf) is the ownership proof for the revert — exactly the #247 rule
            // the client's exit-role uninstall follows; then the NAT chains a crashed exit left behind (#247 teardown,
            // idempotent: a never-set-up host holds nothing).
            var dropIn = SysctlDropInPath;
            if (File.Exists(dropIn))
            {
                File.Delete(dropIn);
                Run("sysctl", ["-w", "net.ipv4.ip_forward=0"], bestEffort: true);
                stdout.WriteLine($"removed {dropIn} and reverted net.ipv4.ip_forward.");
            }

            // The teardown applies on Linux only (iptables): elsewhere it is a no-op, so no line claims it ran.
            if (OperatingSystem.IsLinux())
            {
                TeardownExitNat();
                stdout.WriteLine("removed the exit-NAT state (IDNET/IDFWD jump rules and chains) when present.");
            }

            if (File.Exists(unitPath))
            {
                File.Delete(unitPath);
            }

            Run("systemctl", ["daemon-reload"], bestEffort: true);
            if (File.Exists(target))
            {
                File.Delete(target);
            }

            stdout.WriteLine($"removed {unitFile} and {target}.");
            if (o.PurgeData)
            {
                return PurgeDataDirectories(dataDir, stdout, stderr);
            }

            stdout.WriteLine($"kept {EtcIdnetDirectory} and {o.DataDir} — pass --purge-data to delete them.");
            return 0;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"uninstall failed: {ex.Message}");
            return 1;
        }
    }

    /// <summary>#443: the purge itself — the plan was built before anything was deleted (the unit text and
    /// <c>backups.json</c> are read while they still exist); each planned path is removed and named, the external
    /// backup archives are kept and named, and every path that could not be deleted goes to stderr with exit 1. The
    /// "the server key is gone from this host" line is printed only when nothing remained and no credential copy was
    /// kept or hidden behind an unreadable backup manifest.</summary>
    private int PurgeDataDirectories(string dataDir, TextWriter stdout, TextWriter stderr)
    {
        var plan = BuildPurgePlan(dataDir);
        var removed = new List<string>();
        var failures = new List<(string Path, string Reason)>();
        foreach (var path in plan.Delete.Distinct(StringComparer.Ordinal))
        {
            if (!Directory.Exists(path))
            {
                continue; // already gone — nothing remains, nothing to report
            }

            var reason = RemoveDirectory(path);
            if (reason is null)
            {
                removed.Add(path);
                stdout.WriteLine($"removed {path}");
            }
            else
            {
                failures.Add((path, reason));
            }
        }

        if (plan.ManifestNote is not null)
        {
            stdout.WriteLine($"note: {plan.ManifestNote}");
        }

        var keptArchives = plan.KeptDir is not null && plan.KeptArchives > 0;
        if (keptArchives)
        {
            stdout.WriteLine(KeptArchivesLine(plan.KeptArchives, plan.KeptDir!));
        }

        if (failures.Count > 0)
        {
            stderr.WriteLine($"purge incomplete — {failures.Count} path(s) could not be deleted:");
            foreach (var (path, reason) in failures)
            {
                stderr.WriteLine($"  {path} ({reason})");
            }

            return 1;
        }

        if (keptArchives)
        {
            return 0; // the kept archives ARE credential copies of the server key — no "key is gone" claim over them
        }

        if (plan.ManifestNote is not null)
        {
            // an unreadable manifest can hide an external backup dir full of archives — the claim waits for the check
            stdout.WriteLine(removed.Count > 0
                ? $"purged {string.Join(", ", removed)} — the backup manifest was unreadable; check the backup disk by hand before concluding the server key is gone."
                : "nothing to purge — the backup manifest was unreadable; check the backup disk by hand before concluding the server key is gone.");
            return 0;
        }

        stdout.WriteLine(removed.Count > 0
            ? $"purged {string.Join(", ", removed)} — the server key is gone from this host."
            : "nothing to purge — the server key is gone from this host.");
        return 0;
    }

    /// <summary>#443: the kept-archives line — an external backup dir's archives are full credential dumps the purge
    /// deliberately keeps (they are the operator's recovery path), so the count and the dir are named.</summary>
    private static string KeptArchivesLine(int count, string dir) =>
        $"kept {count} backup archive(s) in {dir} — full credential dumps (server key included); delete them yourself if this server is retired.";

    /// <summary>#443: the --purge-data plan, built BEFORE anything is deleted: every directory the purge removes
    /// (<c>/etc/idnet</c>, the data dir, every <c>&lt;data&gt;.pre-restore-*</c> restore safety copy — a full credential
    /// dump each — and every <c>&lt;parent&gt;/.&lt;name&gt;.restore-*</c> staging leftover), plus what it keeps and names
    /// instead: the archives of the external backup dir <c>&lt;data&gt;/backups.json</c> configures (when it names one
    /// outside the data dir), and a note when that manifest exists but cannot be read — the purge cannot see past an
    /// unreadable manifest, so the operator checks the backup disk by hand.</summary>
    private PurgePlan BuildPurgePlan(string dataDir)
    {
        // Inherited looseness (#443 review F2): a unit's RELATIVE --data resolves against the uninstall-time CWD
        // here, while the unit itself ran with CWD=/ — ParseInstall never validated --data as absolute, and the base
        // purged the option default just as wrongly. Install-side validation is the real fix and stays outside #443.
        var full = Path.GetFullPath(dataDir);
        var delete = new List<string> { EtcIdnetDirectory, full };
        var name = Path.GetFileName(full);
        var parent = Path.GetDirectoryName(full);
        if (name.Length > 0 && !string.IsNullOrEmpty(parent))
        {
            try
            {
                // every restore's safety copy and every staged-restore leftover a past restore left beside the data dir
                delete.AddRange(Directory.GetDirectories(parent, name + ".pre-restore-*").OrderBy(p => p, StringComparer.Ordinal));
                delete.AddRange(Directory.GetDirectories(parent, "." + name + ".restore-*").OrderBy(p => p, StringComparer.Ordinal));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // an unlistable parent hides the siblings — the data dir itself is still purged as asked
            }
        }

        string? keptDir = null;
        var keptArchives = 0;
        string? manifestNote = null;
        var manifest = Path.Combine(full, "backups.json");
        try
        {
            if (File.Exists(manifest))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("directory", out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    var configured = value.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(configured) && Path.IsPathRooted(configured))
                    {
                        var external = Path.GetFullPath(configured);
                        // the installer's resolution (#315/#461): a dir inside the data dir rides the data-dir purge,
                        // and one that contains the data dir or is a filesystem root is not a backup dir at all —
                        // only a dir OUTSIDE the data dir holds archives the purge keeps and names.
                        if (!DirectoryOverlap.IsSameOrAncestor(full, external)
                            && !DirectoryOverlap.IsSameOrAncestor(external, full)
                            && !(Path.GetPathRoot(external) is { } root && Path.TrimEndingDirectorySeparator(external) == Path.TrimEndingDirectorySeparator(root)))
                        {
                            keptDir = external;
                            keptArchives = BackupArchivesIn(external).Count;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            manifestNote = $"could not read {manifest} ({ex.Message}) — check the backup dir by hand: a purge cannot see past an unreadable manifest";
        }

        return new PurgePlan(delete, keptDir, keptArchives, manifestNote);
    }

    /// <summary>#443: one built purge plan — the directories the purge deletes and the external backup dir whose
    /// archives it keeps and names instead (with the note when <c>backups.json</c> could not be read).</summary>
    private sealed record PurgePlan(IReadOnlyList<string> Delete, string? KeptDir, int KeptArchives, string? ManifestNote);

    /// <summary>#443: the data dir the installed unit actually runs — read from the unit text BEFORE the unit file is
    /// deleted: <c>systemctl cat &lt;unit&gt;</c>, else the unit file in <see cref="UnitDirectory"/>; the first
    /// <c>--data</c> value found on any <c>ExecStart=</c> line. Null when no unit text is readable or none carries
    /// <c>--data</c> — the caller then keeps the option/default data dir.</summary>
    private string? InstalledUnitDataDir(string unitFile)
    {
        string? text = null;
        try
        {
            var cat = Process.Run("systemctl", ["cat", unitFile]);
            if (cat.ExitCode == 0)
            {
                text = cat.StandardOutput;
            }
        }
        catch
        {
            // no systemctl on this host (or it failed) — fall back to the unit file itself
        }

        if (DataDirFromUnitText(text) is { } fromUnit)
        {
            return fromUnit;
        }

        try
        {
            var path = Path.Combine(UnitDirectory, unitFile);
            if (File.Exists(path))
            {
                return DataDirFromUnitText(File.ReadAllText(path));
            }
        }
        catch
        {
            // an unreadable unit file — the caller keeps the option/default
        }

        return null;
    }

    /// <summary>#443: the first <c>--data</c> value found on any <c>ExecStart=</c> line — <c>--data DIR</c> or
    /// <c>--data=DIR</c>, the token unquoted with <see cref="SystemdUnit.UnquoteExecToken"/> after
    /// <see cref="SystemdUnit.SplitExecTokens"/>, so a data dir with a space survives the unit's quoting. Null when no
    /// ExecStart line carries the flag.</summary>
    internal static string? DataDirFromUnitText(string? unitText)
    {
        if (string.IsNullOrEmpty(unitText))
        {
            return null;
        }

        foreach (var line in unitText.Split('\n'))
        {
            if (!line.StartsWith("ExecStart=", StringComparison.Ordinal))
            {
                continue;
            }

            var tokens = SystemdUnit.SplitExecTokens(line["ExecStart=".Length..]);
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i] == "--data" && i + 1 < tokens.Count)
                {
                    return SystemdUnit.UnquoteExecToken(tokens[i + 1]);
                }

                if (tokens[i].StartsWith("--data=", StringComparison.Ordinal))
                {
                    return SystemdUnit.UnquoteExecToken(tokens[i]["--data=".Length..]);
                }
            }
        }

        return null;
    }

    private ServiceDescriptor Descriptor(ServerInstallOptions o, string unitName, string target)
    {
        var args = new List<string> { "--tcp", o.TcpPort.ToString(), "--udp", o.UdpPort.ToString(), "--data", o.DataDir };
        if (o.WebPort is { } webPort)
        {
            args.Add("--web-port");
            args.Add(webPort.ToString());
        }

        // Env only (spec #236): the server reads the trust list from IDNET_WEB_TRUST_PROXY — the deleted per-entry
        // --web-trust-proxy ExecStart arguments are gone (and spec #461 removed the IDNET_DL* downloads env with the feature).
        var env = new List<string> { $"DOTNET_BUNDLE_EXTRACT_BASE_DIR={Path.Combine(o.DataDir, "bundle-extract")}" };

        if (o.TrustProxy.Count > 0)
        {
            env.Add($"IDNET_WEB_TRUST_PROXY={string.Join(',', o.TrustProxy)}");
        }

        return new ServiceDescriptor
        {
            Name = unitName,
            Description = "idnet coordination + relay server",
            ExecPath = target,
            ExecArgs = args,
            User = o.RunAs,
            Group = o.RunAs,
            Environment = env,
            EnvironmentFile = WebEnvFile,
            RestartSec = 2,
            // CAP_NET_ADMIN + /dev/net/tun: the embedded mesh node. The bounding set carries the same capability:
            // ambient capabilities outside it are dropped.
            AmbientCapabilities = "CAP_NET_ADMIN",
            CapabilityBoundingSet = "CAP_NET_ADMIN",
            DeviceAllow = "/dev/net/tun rw",
            NoNewPrivileges = true,
            ProtectSystemFull = true,
            ProtectHome = true,
            // Spec #461: the root unit may write exactly one system path — the binary's directory — so the Server updates
            // card can rename a new binary over the running one; ProtectSystem=full keeps everything else read-only. The
            // unprivileged unit could not write there anyway, so it carries no exception.
            ReadWritePaths = o.RunAs == "root" ? o.Prefix : null,
            KillSignal = "SIGINT",
            TimeoutStopSec = 10,
        };
    }

    private void EnsureUser(string runAs)
    {
        if (runAs == "root")
        {
            return;
        }

        if (Succeeds("id", ["-u", runAs]))
        {
            return; // already exists
        }

        var error = Run("useradd", ["--system", "--no-create-home", "--shell", "/usr/sbin/nologin", runAs]);
        if (error is not null)
        {
            throw new InvalidOperationException(error);
        }
    }

    private void EnsureServerDirectories(ServerInstallOptions o)
    {
        ServiceFiles.EnsureDirectory(o.DataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        ServiceFiles.EnsureDirectory(Path.Combine(o.DataDir, "bundle-extract"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (o.RunAs == "root")
        {
            // Spec #461: the root unit's bounding set carries no CAP_DAC_OVERRIDE, so root must OWN its state — a host that
            // ran as `idnet` before is migrated here (its 0600 files would otherwise be unreadable to the new unit).
            var rootChown = Run("chown", ["-R", "root:root", o.DataDir]);
            if (rootChown is not null)
            {
                throw new InvalidOperationException(rootChown);
            }

            // A backup dir configured OUTSIDE the data dir was created by the old service user — root without
            // CAP_DAC_OVERRIDE could not write its archives there, so it is re-owned too, but never recursively (it is an
            // operator-chosen dir): the dir itself and the backup archives directly in it, nothing else. One that does not
            // exist yet is created root-owned by the server itself; an unreadable config or a dir overlapping the data
            // dir is skipped (the data dir is what matters). The archives go through `chown -h` and a symlinked one is never
            // listed: the old service user could write this dir, so a planted idnet-backup-*.tar.gz link must not make the
            // root installer re-own whatever it points at.
            if (ExternalBackupDirectory(o.DataDir, out _) is { } backupDir && Directory.Exists(backupDir))
            {
                var steps = BackupArchivesIn(backupDir).Select(a => (string[])["-h", "root:root", a]).Prepend(["root:root", backupDir]);
                foreach (var args in steps)
                {
                    var backupChown = Run("chown", args);
                    if (backupChown is not null)
                    {
                        throw new InvalidOperationException(backupChown);
                    }
                }
            }

            return;
        }

        var group = o.RunAs;
        try
        {
            var id = Process.Run("id", ["-gn", o.RunAs]);
            if (id.ExitCode == 0 && !string.IsNullOrWhiteSpace(id.StandardOutput))
            {
                group = id.StandardOutput.Trim();
            }
        }
        catch
        {
            // best effort: fall back to the user name as the group
        }

        var chownError = Run("chown", ["-R", $"{o.RunAs}:{group}", o.DataDir]);
        if (chownError is not null)
        {
            throw new InvalidOperationException(chownError);
        }
    }

    /// <summary>Spec #461: the backup directory the server would use, read the way it resolves it — the <c>directory</c>
    /// of <c>&lt;data&gt;/backups.json</c> — when it is configured and lies OUTSIDE the data dir without overlapping it (the
    /// recursive data-dir chown already covers the default <c>&lt;data&gt;/backups</c> and any dir inside it; a dir that
    /// contains the data dir, or a filesystem root, is never re-owned). Null otherwise; <paramref name="note"/> says why
    /// when a present config could not be read or its dir contains the data dir (the --dry-run plan prints it).</summary>
    internal static string? ExternalBackupDirectory(string dataDir, out string? note)
    {
        note = null;
        var manifest = Path.Combine(dataDir, "backups.json");
        try
        {
            if (!File.Exists(manifest))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("directory", out var value)
                || value.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var configured = value.GetString()?.Trim();
            if (string.IsNullOrEmpty(configured) || !Path.IsPathRooted(configured))
            {
                return null;
            }

            var full = Path.GetFullPath(configured);
            if (DirectoryOverlap.IsSameOrAncestor(dataDir, full))
            {
                return null;
            }

            var root = Path.GetPathRoot(full);
            if (DirectoryOverlap.Overlaps(dataDir, full)
                || (root is not null && Path.TrimEndingDirectorySeparator(full) == Path.TrimEndingDirectorySeparator(root)))
            {
                note = $"the backup dir '{full}' contains the data dir or is a filesystem root — it is not re-owned";
                return null;
            }

            return full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            note = $"could not read the backup dir from {manifest} ({ex.Message}) — a backup dir outside the data dir is not re-owned";
            return null;
        }
    }

    /// <summary>Spec #461: the backup archives directly in <paramref name="backupDir"/> (<c>idnet-backup-*.tar.gz</c> and
    /// the spec #638 sealed <c>….tar.gz.idnetenc</c>, not recursive, ordinal order) — the only files of an
    /// operator-chosen external backup dir the root migration re-owns. Both shapes are keyed off the backup service's
    /// own name constants, so the selection never drifts from the names the service writes (and adopts like them); a
    /// future format extends this selection beside the backup service's adoption. A symbolic link is never listed (the
    /// dir was writable by the old service user). None when the dir does not exist or cannot be listed.</summary>
    internal static IReadOnlyList<string> BackupArchivesIn(string backupDir)
    {
        try
        {
            if (!Directory.Exists(backupDir))
            {
                return [];
            }

            var archives = Directory.GetFiles(backupDir, $"{BackupService.DefaultFileNamePrefix}*.tar.gz", SearchOption.TopDirectoryOnly)
                .Concat(Directory.GetFiles(backupDir, $"{BackupService.DefaultFileNamePrefix}*.tar.gz{EncryptedBackupArchive.FileSuffix}", SearchOption.TopDirectoryOnly)) // spec #655: sealed archives are re-owned like plaintext ones
                .Where(a => new FileInfo(a).LinkTarget is null)
                .ToArray();
            Array.Sort(archives, StringComparer.Ordinal);
            return archives;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>#334: persists IPv4 forwarding for the always-on built-in exit — the drop-in (0644, exact content, written
    /// only when it differs so a re-run is a no-op) survives reboots, then the runtime value is applied best effort
    /// through the runner. A failed write is returned as an actionable one-liner; a failed <c>sysctl</c> never is
    /// (best effort, like the client exit role's installer).</summary>
    private string? EnsureForwardingPersistence()
    {
        string? error = null;
        try
        {
            ServiceFiles.EnsureDirectory(SysctlDropInDirectory);
            var path = SysctlDropInPath;
            if (!File.Exists(path) || File.ReadAllText(path) != ForwardingDropInContent)
            {
                File.WriteAllText(path, ForwardingDropInContent);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    UnixFileMode.GroupRead | UnixFileMode.OtherRead); // 0644 — a drop-in is world-readable, nothing secret
            }
        }
        catch (Exception ex)
        {
            error = $"could not persist ip forwarding in {SysctlDropInPath}: {ex.Message}";
        }

        Run("sysctl", ["-w", "net.ipv4.ip_forward=1"], bestEffort: true);
        return error;
    }

    /// <summary>#334: drops the exit-NAT <c>IDNET</c>/<c>IDFWD</c> chains a crashed built-in exit left behind — best
    /// effort by contract (the seam never throws, the guard keeps a runner failure from aborting the uninstall). Off
    /// Linux it is a no-op: the server is Linux-only.</summary>
    private void TeardownExitNat()
    {
        try
        {
            ExitNode.TeardownNat(Process);
        }
        catch
        {
            // best effort — routing state must not keep a uninstalled product on the host
        }
    }

    private void ReplaceBinary(string source, string target)
    {
        var staged = target + ".new";
        File.Copy(source, staged, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        File.Move(staged, target, overwrite: true);
    }

    /// <summary>The pause between active polls — a completed task in tests (the production default is 200 ms).</summary>
    internal Func<Task>? WaitPause { get; set; }

    /// <summary>The settle window between the health check's two <c>systemctl show</c> samples — a completed task in
    /// tests (the production default is 5 s, longer than the unit's <c>RestartSec=2</c>, so a crash-loop's restart is
    /// observed before the unit is called healthy; #444).</summary>
    internal Func<Task>? SettleWait { get; set; }

    /// <summary>#444: the post-start health check (active, then still running across the settle window) — null when the
    /// unit is healthy, else the stderr text the callers print and exit 1 on instead of their success lines.</summary>
    private Task<string?> CheckUnitRunning(string unitFile) =>
        ServiceHealth.CheckRunningAsync(
            Process,
            unitFile,
            WaitPause ?? (() => Task.Delay(200)),
            SettleWait ?? (() => Task.Delay(TimeSpan.FromSeconds(5))));

    /// <summary>Whether one helper exits 0 (used for id/user existence probes).</summary>
    private bool Succeeds(string fileName, IReadOnlyList<string> args)
    {
        try
        {
            return Process.Run(fileName, args).ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Runs one helper; null on success, an actionable one-liner otherwise (best effort swallows failures into null).</summary>
    private string? Run(string fileName, IReadOnlyList<string> args, bool bestEffort = false)
    {
        try
        {
            var result = Process.Run(fileName, args);
            if (result.ExitCode == 0)
            {
                return null;
            }

            if (bestEffort)
            {
                return null;
            }

            var detail = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput.Trim() : result.StandardError.Trim();
            return $"{fileName} {string.Join(' ', args)} failed: {detail}";
        }
        catch (Exception ex)
        {
            return bestEffort ? null : $"{fileName} failed: {ex.Message}";
        }
    }

    /// <summary>#443: removes one planned purge directory recursively. Null when the path is gone afterwards
    /// (deleted, or already absent — nothing remains either way); the failure reason otherwise. The old best-effort
    /// swallow is what let a purge print "the server key is gone" over credential copies that were still on the
    /// host — the purge now names every reason and exits 1.</summary>
    private static string? RemoveDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
