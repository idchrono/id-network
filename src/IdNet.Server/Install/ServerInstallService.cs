using System.IO;
using IdNet.Core.Install;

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

    /// <summary>Service account (<c>root</c> keeps the old <c>--run-as root</c> escape hatch).</summary>
    public string RunAs { get; init; } = "idnet";

    public int TcpPort { get; init; } = 7443;
    public int UdpPort { get; init; } = 7443;

    /// <summary>Server state directory (server key, networks, clients, logs).</summary>
    public string DataDir { get; init; } = "/var/lib/idnet";

    /// <summary>Embedded web UI port; null = the UI is off (no <c>--web</c> argument, like the old installer).</summary>
    public int? WebPort { get; init; } = 8787;

    public string? WebHost { get; init; }

    /// <summary>Trusted reverse-proxy addresses (<c>--web-trust-proxy</c>, repeatable).</summary>
    public IReadOnlyList<string> TrustProxy { get; init; } = [];

    /// <summary>Client downloads (<c>--dl</c>, on by default; requires the web UI).</summary>
    public bool DownloadsEnabled { get; init; } = true;

    public string DownloadsDir { get; init; } = "/var/lib/idnet-downloads";

    /// <summary>The admin token to persist into <c>/etc/idnet/web.env</c>; null = none supplied (the server generates and masks one).</summary>
    public string? WebToken { get; init; }

    public bool Force { get; init; }
    public bool DryRun { get; init; }
}

/// <summary>What <c>uninstall-service</c> removes.</summary>
public sealed record ServerUninstallOptions
{
    public string Prefix { get; init; } = "/usr/local/bin";
    public string Unit { get; init; } = "idnet-server";
    public string DataDir { get; init; } = "/var/lib/idnet";
    public bool PurgeData { get; init; }
    public bool DryRun { get; init; }
}

/// <summary>The server's self-installer (spec #215): the product owns what the deleted shell installer did — the
/// service account, the data/downloads directories, the 0600 <c>web.env</c>, the systemd unit (rendered by the shared
/// <see cref="SystemdUnit"/>) and the enable/start/restart cycle. Re-running it updates the binary and restarts the
/// service while keeping state and the env file intact — the unit too, apart from gaining the missing
/// <c>CAP_NET_BIND_SERVICE</c> (#233) or being rewritten from the flags on <c>--force</c>. Every outside call goes
/// through <see cref="IProcessRunner"/>, so the whole matrix is testable off a systemd host.</summary>
public sealed class ServerInstallService
{
    /// <summary>The canonical installed binary name (the unit's <c>ExecStart</c> target).</summary>
    public const string BinaryName = "idnet-server";

    /// <summary>Where the unit file goes (a temp dir in tests).</summary>
    public string UnitDirectory { get; set; } = "/etc/systemd/system";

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

    /// <summary>The capability the built-in TLS host binds :443/:80 with (#233). On an update re-run an existing unit is
    /// checked for it: a unit written before #233 does not carry it, and the TLS card names "re-run
    /// <c>install-service</c>" as the repair for a refused bind — so re-running must grant it.</summary>
    internal const string BindServiceCapability = "CAP_NET_BIND_SERVICE";

    private static bool GrantsBindService(string unitText) => unitText.Contains(BindServiceCapability, StringComparison.Ordinal);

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
                case "--web":
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                    {
                        var value = args[++i];
                        if (value == "off") { o = o with { WebPort = null }; }
                        else if (int.TryParse(value, out var port) && port is > 0 and <= 65535) { o = o with { WebPort = port }; }
                        else { return (null, $"bad --web value '{value}'"); }
                    }

                    break;
                case "--web-host": if (!Next(args, ref i, out var host)) { return (null, "--web-host needs a HOST"); } o = o with { WebHost = host! }; break;
                case "--trust-proxy": if (!Next(args, ref i, out var proxy)) { return (null, "--trust-proxy needs an IP or CIDR"); } o = o with { TrustProxy = [.. o.TrustProxy, proxy!] }; break;
                case "--dl": o = o with { DownloadsEnabled = true }; break;
                case "--no-dl": o = o with { DownloadsEnabled = false }; break;
                case "--dl-dir": if (!Next(args, ref i, out var dl)) { return (null, "--dl-dir needs a DIRECTORY"); } o = o with { DownloadsDir = dl! }; break;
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
                case "--data": if (!Next(args, ref i, out var data)) { return (null, "--data needs a DIRECTORY"); } o = o with { DataDir = data! }; break;
                case "--purge-data": o = o with { PurgeData = true }; break;
                case "--dry-run": o = o with { DryRun = true }; break;
                case "-h":
                case "--help": return (null, UninstallHelp());
                default: return (null, $"unknown option '{args[i]}'\n{UninstallHelp()}");
            }
        }

        return (o, null);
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
                                            [--web [PORT]|off] [--web-host HOST] [--trust-proxy IP|CIDR]...
                                            [--dl|--no-dl] [--dl-dir DIR]
                                            [--web-token-stdin | --web-token-file PATH] [--force] [--dry-run]
        install this server as a systemd service, or update the installed one in place.
        The admin token is read from stdin or a file — never from argv. A re-run keeps the
        unit (a unit predating CAP_NET_BIND_SERVICE is rewritten to grant it); --force
        rewrites it from the flags given (the supported way to change --web,
        --dl, --web-host or --trust-proxy). A supplied token always replaces web.env.
        """;

    private static string UninstallHelp() => """
        usage: idnet-server uninstall-service [--prefix DIR] [--unit NAME] [--data DIR] [--purge-data] [--dry-run]
        remove the service and binary; --purge-data also deletes /etc/idnet and the state directory (the server key).
        """;

    /// <summary>Installs or updates the service. Returns 0 on success, 1 on a refusal/failure (the reason on <paramref name="stderr"/>).</summary>
    public async Task<int> InstallAsync(ServerInstallOptions o, TextWriter stdout, TextWriter stderr)
    {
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
            }
            else
            {
                stdout.WriteLine($"+ useradd --system --no-create-home --shell /usr/sbin/nologin {o.RunAs}");
                stdout.WriteLine($"+ mkdir -p '{o.DataDir}' '{o.DownloadsDir}' && chown -R {o.RunAs}:{o.RunAs} '{o.DataDir}' '{o.DownloadsDir}'");
            }

            stdout.WriteLine(o.WebToken is null ? $"+ keep {WebEnvFile} (no token supplied)" : $"+ write {WebEnvFile} (0600) with IDNET_WEB_TOKEN=***");
            stdout.WriteLine($"+ write {unitPath}:");
            foreach (var line in unitText.TrimEnd('\n').Split('\n'))
            {
                stdout.WriteLine("    " + line);
            }

            stdout.WriteLine($"+ systemctl daemon-reload && systemctl enable --now {unitFile}");
            stdout.WriteLine(o.Force
                ? "+ --force: an existing unit is rewritten from these flags"
                : "+ an existing unit is kept (pass --force to rewrite it; one predating CAP_NET_BIND_SERVICE is rewritten to grant it)");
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
                // the supported way to change --web/--dl/--web-host/--trust-proxy on an existing install) — with one
                // deliberate exception (#233): a unit written before CAP_NET_BIND_SERVICE existed is rewritten so the
                // re-run grants it, which is exactly the repair the TLS card names for a refused :443 bind. A supplied
                // token always replaces /etc/idnet/web.env, exactly like the retired installer did.
                if (o.Force || !GrantsBindService(File.ReadAllText(unitPath)))
                {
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
                    ServiceFiles.WriteSecretFile(WebEnvFile, $"IDNET_WEB_TOKEN={o.WebToken}\n");
                }

                ReplaceBinary(source, target);
                var restartError = Run("systemctl", ["restart", unitFile]);
                if (restartError is not null)
                {
                    stderr.WriteLine(restartError);
                    return 1;
                }

                await WaitActive(unitFile);
                stdout.WriteLine($"updated {target} and restarted {unitFile}.");
                return 0;
            }

            EnsureUser(o.RunAs);
            ServiceFiles.CopyExecutable(source, target);
            EnsureServerDirectories(o);
            ServiceFiles.EnsureDirectory(EtcIdnetDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (o.WebToken is not null)
            {
                ServiceFiles.WriteSecretFile(WebEnvFile, $"IDNET_WEB_TOKEN={o.WebToken}\n");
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

            await WaitActive(unitFile);
            stdout.WriteLine($"installed {target} and started {unitFile} as {o.RunAs}.");
            stdout.WriteLine($"status : sudo systemctl status {unitFile}");
            stdout.WriteLine($"logs   : sudo journalctl -u {unitFile} -f");
            stdout.WriteLine(o.WebPort is { } port
                ? $"web ui : http://127.0.0.1:{port}/ — {(o.WebToken is null ? "the admin code is generated and logged MASKED; pin one with --web-token-stdin" : "the pinned admin code lives in /etc/idnet/web.env (0600)")}"
                : "web ui : disabled (--web off)");
            stdout.WriteLine("publish: sudo idnet-server publish-release <release-dir>");
            return 0;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"install failed: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Removes the service/binary; <c>--purge-data</c> also removes <c>/etc/idnet</c> and the state dir.</summary>
    public async Task<int> UninstallAsync(ServerUninstallOptions o, TextWriter stdout, TextWriter stderr)
    {
        var unitFile = UnitFileFor(o.Unit);
        var unitPath = Path.Combine(UnitDirectory, unitFile);
        var target = Path.Combine(o.Prefix, BinaryName);

        if (o.DryRun)
        {
            stdout.WriteLine($"+ systemctl disable --now {unitFile}");
            stdout.WriteLine($"+ rm -f {unitPath} && systemctl daemon-reload");
            stdout.WriteLine($"+ rm -f {target}");
            stdout.WriteLine(o.PurgeData ? $"+ rm -rf {EtcIdnetDirectory} {o.DataDir}" : $"+ keep {EtcIdnetDirectory} and {o.DataDir} (pass --purge-data to delete them)");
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
                TryDeleteDirectory(EtcIdnetDirectory);
                TryDeleteDirectory(o.DataDir);
                stdout.WriteLine($"purged {EtcIdnetDirectory} and {o.DataDir} (the server key is gone).");
            }
            else
            {
                stdout.WriteLine($"kept {EtcIdnetDirectory} and {o.DataDir} — pass --purge-data to delete them.");
            }

            return 0;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"uninstall failed: {ex.Message}");
            return 1;
        }
    }

    private ServiceDescriptor Descriptor(ServerInstallOptions o, string unitName, string target)
    {
        var args = new List<string> { "--tcp", o.TcpPort.ToString(), "--udp", o.UdpPort.ToString(), "--data", o.DataDir };
        if (o.WebPort is { } webPort)
        {
            args.Add("--web");
            args.Add(webPort.ToString());
            if (!string.IsNullOrWhiteSpace(o.WebHost))
            {
                args.Add("--web-host");
                args.Add(o.WebHost!);
            }

            foreach (var proxy in o.TrustProxy)
            {
                args.Add("--web-trust-proxy");
                args.Add(proxy);
            }
        }

        if (o.DownloadsEnabled && o.WebPort is not null)
        {
            args.Add("--dl");
            args.Add("--dl-dir");
            args.Add(o.DownloadsDir);
        }

        var env = new List<string> { $"DOTNET_BUNDLE_EXTRACT_BASE_DIR={Path.Combine(o.DataDir, "bundle-extract")}" };
        if (o.DownloadsEnabled && o.WebPort is not null)
        {
            env.Add("IDNET_DL=1");
            env.Add($"IDNET_DL_DIR={o.DownloadsDir}");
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
            // CAP_NET_ADMIN + /dev/net/tun: the embedded mesh node. CAP_NET_BIND_SERVICE (#233): the built-in
            // Let's Encrypt host binds the public :443/:80 while the service runs as the unprivileged `idnet`
            // user, so the unit grants it unconditionally — enabling TLS from the Web UI needs no flag and no
            // re-install. The bounding set carries the same pair: ambient capabilities outside it are dropped.
            AmbientCapabilities = "CAP_NET_ADMIN CAP_NET_BIND_SERVICE",
            CapabilityBoundingSet = "CAP_NET_ADMIN CAP_NET_BIND_SERVICE",
            DeviceAllow = "/dev/net/tun rw",
            NoNewPrivileges = true,
            ProtectSystemFull = true,
            ProtectHome = true,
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
        if (o.DownloadsEnabled && o.WebPort is not null)
        {
            ServiceFiles.EnsureDirectory(o.DownloadsDir);
        }

        if (o.RunAs == "root")
        {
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

        if (Directory.Exists(o.DownloadsDir))
        {
            var dlError = Run("chown", ["-R", $"{o.RunAs}:{group}", o.DownloadsDir]);
            if (dlError is not null)
            {
                throw new InvalidOperationException(dlError);
            }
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

    /// <summary>Waits (bounded) until systemd reports the unit active. A REAL probe: <c>is-active --quiet</c> exits 0
    /// only when the unit is up, so a best-effort <c>Run</c> (which answers null on failure too) would return at once.</summary>
    private async Task WaitActive(string unitFile)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (Succeeds("systemctl", ["is-active", "--quiet", unitFile]))
            {
                return;
            }

            await (WaitPause ?? (() => Task.Delay(200)))();
        }
    }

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

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // best effort — the printed line names what remains
        }
    }
}
