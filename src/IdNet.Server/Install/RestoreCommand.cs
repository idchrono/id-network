using System.IO;
using IdNet.Core.Install;
using IdNet.Server.Backup;

namespace IdNet.Server.Install;

/// <summary>The <c>idnet-server restore</c> arguments (spec #215): a host-side restore of a web-UI backup archive.</summary>
public sealed record RestoreOptions
{
    /// <summary>The backup archive (<c>idnet-backup-*.tar.gz</c>).</summary>
    public required string Archive { get; init; }

    /// <summary>The data directory to restore into (default <c>/var/lib/idnet</c>).</summary>
    public string DataDir { get; init; } = "/var/lib/idnet";

    /// <summary>True when <c>--data</c> was given explicitly — a manual restore then needs no installed unit.</summary>
    public bool DataDirExplicit { get; init; }

    /// <summary>systemd unit name.</summary>
    public string UnitName { get; init; } = "idnet-server";

    public bool DryRun { get; init; }
}

/// <summary><c>idnet-server restore &lt;archive&gt;</c> (spec #215): the product replacement for
/// the retired deploy script's restore step. It stops the service, keeps a full safety copy of the current data dir, extracts the
/// archive in place, restores ownership to the unit's <c>User=</c> and starts the service again. The archive is a complete
/// credential dump: it is never echoed, only its path is printed with the safety-copy location.</summary>
public sealed class RestoreCommand
{
    /// <summary>Where the unit files live (a temp dir in tests).</summary>
    public string UnitDirectory { get; set; } = "/etc/systemd/system";

    /// <summary>Whether this process runs as root (production: <see cref="Environment.IsPrivilegedProcess"/>).</summary>
    public Func<bool>? IsRootProbe { get; set; }

    /// <summary>The runner behind <c>tar</c>/<c>systemctl</c>/<c>cp</c>/<c>chown</c>/<c>id</c>.</summary>
    public IProcessRunner? Runner { get; set; }

    /// <summary>Clock seam for the safety-copy stamp (tests pin it).</summary>
    public Func<DateTime>? Clock { get; set; }

    private IProcessRunner Process => Runner ??= new ProcessRunner();

    /// <summary>#245 bound for the restore's data-moving commands (<c>tar -tzf</c> probe, <c>cp -a</c> safety copy,
    /// <c>tar -xzf</c> extract): a large backup on slow storage would be killed mid-extract by the 30 s default, and
    /// restore is unattended with the data-safety copy taken first. The systemctl/chown/id probes keep the default
    /// (the unit's stop/start carry their own <see cref="ProcessRunner.ServiceLifecycleTimeout"/>).</summary>
    private static readonly TimeSpan DataMoveTimeout = TimeSpan.FromMinutes(10);

    /// <summary><c>restore</c> entry point: parse, restore, return the process exit code.</summary>
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var (options, error) = Parse(args);
        if (options is null)
        {
            stderr.WriteLine(error);
            return 2;
        }

        return new RestoreCommand().RestoreAsync(options, stdout, stderr).GetAwaiter().GetResult();
    }

    /// <summary>Parses <c>restore &lt;archive&gt; [--data DIR] [--unit NAME] [--dry-run]</c>.</summary>
    public static (RestoreOptions? Options, string? Error) Parse(string[] args)
    {
        string? archive = null;
        var data = "/var/lib/idnet";
        var dataExplicit = false;
        var unit = "idnet-server";
        var dryRun = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--data":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-')) { return (null, "--data needs a DIRECTORY"); }
                    data = args[++i];
                    dataExplicit = true;
                    break;
                case "--unit":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-')) { return (null, "--unit needs a NAME"); }
                    unit = args[++i];
                    break;
                case "--dry-run": dryRun = true; break;
                case "-h":
                case "--help": return (null, Help());
                default:
                    if (args[i].StartsWith('-')) { return (null, $"unknown option '{args[i]}'\n{Help()}"); }
                    if (archive is not null) { return (null, "restore takes exactly one archive"); }
                    archive = args[i];
                    break;
            }
        }

        if (archive is null) { return (null, Help()); }
        return (new RestoreOptions { Archive = archive, DataDir = data, DataDirExplicit = dataExplicit, UnitName = unit, DryRun = dryRun }, null);
    }

    private static string Help() => """
        usage: idnet-server restore <archive.tar.gz> [--data DIR] [--unit NAME] [--dry-run]
        restores a web-UI backup on this host: stops the service, keeps <data>.pre-restore-<stamp>,
        extracts the archive, restores ownership and starts the service. The archive is a full
        credential dump — handle it as a secret. A sealed archive (.tar.gz.idnetenc) must be
        decrypted with its passphrase first — restore consumes the plaintext .tar.gz.
        """;

    /// <summary>Restores the archive. Returns 0 on success, 1 on refusal/failure, 2 on usage.</summary>
    public async Task<int> RestoreAsync(RestoreOptions o, TextWriter stdout, TextWriter stderr)
    {
        var unitFile = o.UnitName.EndsWith(".service", StringComparison.Ordinal) ? o.UnitName : o.UnitName + ".service";
        var unitPath = Path.Combine(UnitDirectory, unitFile);
        if (!File.Exists(o.Archive))
        {
            stderr.WriteLine($"archive '{o.Archive}' does not exist.");
            return 2;
        }

        if (!(IsRootProbe?.Invoke() ?? Environment.IsPrivilegedProcess))
        {
            stderr.WriteLine("must run as root (use sudo), or --dry-run to preview.");
            return 1;
        }

        var unitInstalled = File.Exists(unitPath);
        if (!unitInstalled && !o.DataDirExplicit)
        {
            stderr.WriteLine($"no {unitFile} on this host — deploy the server first, or pass --data DIR for a manual restore.");
            return 1;
        }

        // Validate before touching anything: a corrupt/renamed archive must fail on a read-only probe, and every member
        // must stay inside the data dir — extraction runs as root, so a crafted `../` / absolute member would otherwise
        // write anywhere on the host.
        ProcessResult listing;
        try
        {
            listing = Process.Run("tar", ["-tzf", o.Archive], DataMoveTimeout);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"could not inspect '{o.Archive}': {ex.Message}");
            return 1;
        }

        if (listing.ExitCode != 0)
        {
            stderr.WriteLine($"'{o.Archive}' is not a readable tar.gz archive.");
            return 1;
        }

        var unsafeMember = listing.StandardOutput
            .Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .FirstOrDefault(line => line.Length > 0 && !IsSafeArchiveMember(line));
        if (unsafeMember is not null)
        {
            stderr.WriteLine($"refusing to restore: the archive member '{unsafeMember}' would escape {o.DataDir} — nothing was changed.");
            return 1;
        }

        // #277: the same probe also reads member TYPES from the -tvzf listing (first char = type letter). Names alone
        // cannot protect a root extraction: a name-safe symlink/hardlink/device member is a write primitive pointing
        // outside the data dir, and the chown -R below would hand whatever it injects to the service tree. Placed
        // before the dry-run branch so even --dry-run reports a hostile archive instead of previewing it.
        ProcessResult typeListing;
        try
        {
            typeListing = Process.Run("tar", ["-tvzf", o.Archive], DataMoveTimeout);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"could not inspect '{o.Archive}': {ex.Message}");
            return 1;
        }

        if (typeListing.ExitCode != 0)
        {
            stderr.WriteLine($"'{o.Archive}' is not a readable tar.gz archive.");
            return 1;
        }

        var hostileMember = typeListing.StandardOutput
            .Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .FirstOrDefault(line => line.Length > 0 && !IsOrdinaryMemberListing(line));
        if (hostileMember is not null)
        {
            stderr.WriteLine($"refusing to restore: the archive member '{hostileMember}' is not a plain file or directory (symlinks, hardlinks and device members are never extracted) — nothing was changed.");
            return 1;
        }

        var now = (Clock ?? (() => DateTime.Now))();
        var safetyCopy = $"{o.DataDir}.pre-restore-{now:yyyy.MM.dd-HHmmss}";

        if (o.DryRun)
        {
            stdout.WriteLine($"+ systemctl stop {unitFile}");
            stdout.WriteLine($"+ cp -a '{o.DataDir}' '{safetyCopy}' (safety copy)");
            stdout.WriteLine($"+ mkdir -p '{o.DataDir}' (mode 0700) && tar -xzf '{o.Archive}' -C '{o.DataDir}' --no-same-owner --no-same-permissions");
            stdout.WriteLine($"+ chmod 600 '{o.DataDir}'/{string.Join(' ', BackupService.SecretFileNames)}");
            stdout.WriteLine($"+ chown -R <unit User=> '{o.DataDir}'");
            stdout.WriteLine($"+ systemctl start {unitFile}");
            return 0;
        }

        try
        {
            if (unitInstalled)
            {
                Run("systemctl", ["stop", unitFile], bestEffort: true, timeout: ProcessRunner.ServiceLifecycleTimeout);
            }

            if (Directory.Exists(o.DataDir))
            {
                var copyError = Run("cp", ["-a", o.DataDir, safetyCopy], timeout: DataMoveTimeout);
                if (copyError is not null)
                {
                    stderr.WriteLine($"could not keep a safety copy: {copyError}");
                    RestartIfInstalled(unitFile, unitInstalled);
                    return 1;
                }
            }

            Directory.CreateDirectory(o.DataDir);
            EnsureDataDirMode(o.DataDir); // #277: a fresh umask-born --data dir is born 0755 — never world-readable territory
            var extractError = Run("tar", ["-xzf", o.Archive, "-C", o.DataDir, "--no-same-owner", "--no-same-permissions"], timeout: DataMoveTimeout); // #277: the archive's owner/mode never wins against the host
            if (extractError is not null)
            {
                stderr.WriteLine($"restore failed: {extractError} — the previous state is in '{safetyCopy}'");
                RestartIfInstalled(unitFile, unitInstalled);
                return 1;
            }

            EnsureDataDirMode(o.DataDir); // a "." archive member carries its own directory mode — the restore re-imposes 0700 after it (#277)
            foreach (var note in TightenRestoredSecrets(o.DataDir))
            {
                stdout.WriteLine(note); // Warn-and-succeed, like the chown note (#277)
            }

            var user = ResolveUnitUser(unitFile) ?? "idnet";
            var group = ResolveGroup(user);
            var chownNote = ChownDataDir(o.DataDir, user, group);
            if (chownNote is not null)
            {
                stdout.WriteLine(chownNote);
            }

            if (unitInstalled)
            {
                // #444: the success-path start is no longer best effort — a unit that fails to start, or that does not
                // stay running across the settle window, fails the restore (the data landed, but the service is not up).
                var startError = Run("systemctl", ["start", unitFile], timeout: ProcessRunner.ServiceLifecycleTimeout);
                var healthFailure = startError ?? await CheckUnitRunning(unitFile);
                if (healthFailure is not null)
                {
                    stderr.WriteLine($"restored '{o.Archive}' into {o.DataDir}, but {healthFailure} — the previous state is in '{safetyCopy}'");
                    return 1;
                }
            }

            stdout.WriteLine($"restored '{o.Archive}' into {o.DataDir}.");
            stdout.WriteLine($"previous state kept as: {safetyCopy}");
            stdout.WriteLine(unitInstalled ? $"status : sudo systemctl status {unitFile}" : $"the archive was extracted into {o.DataDir} (no unit on this host)");
            return 0;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"restore failed: {ex.Message} — the previous state is in '{safetyCopy}'");
            RestartIfInstalled(unitFile, unitInstalled);
            return 1;
        }
    }

    private void RestartIfInstalled(string unitFile, bool installed)
    {
        if (installed)
        {
            Run("systemctl", ["start", unitFile], bestEffort: true, timeout: ProcessRunner.ServiceLifecycleTimeout);
        }
    }

    private string? ResolveUnitUser(string unitFile)
    {
        try
        {
            var cat = Process.Run("systemctl", ["cat", unitFile]);
            if (cat.ExitCode == 0)
            {
                foreach (var line in cat.StandardOutput.Split('\n'))
                {
                    if (line.StartsWith("User=", StringComparison.Ordinal) && line.Length > 5)
                    {
                        return line[5..].Trim();
                    }
                }
            }
        }
        catch
        {
            // fall back to the unit file itself / default
        }

        try
        {
            var path = Path.Combine(UnitDirectory, unitFile);
            if (File.Exists(path))
            {
                foreach (var line in File.ReadAllLines(path))
                {
                    if (line.StartsWith("User=", StringComparison.Ordinal) && line.Length > 5)
                    {
                        return line[5..].Trim();
                    }
                }
            }
        }
        catch
        {
            // default below
        }

        return null;
    }

    private string ResolveGroup(string user)
    {
        try
        {
            var id = Process.Run("id", ["-gn", user]);
            if (id.ExitCode == 0 && !string.IsNullOrWhiteSpace(id.StandardOutput))
            {
                return id.StandardOutput.Trim();
            }
        }
        catch
        {
            // default below
        }

        return user;
    }

    /// <summary>The pause between active polls — a completed task in tests (the production default is 200 ms).</summary>
    internal Func<Task>? WaitPause { get; set; }

    /// <summary>The settle window between the health check's two <c>systemctl show</c> samples — a completed task in
    /// tests (the production default is 5 s, longer than the unit's <c>RestartSec=2</c>; #444).</summary>
    internal Func<Task>? SettleWait { get; set; }

    /// <summary>#444: the post-start health check (active, then still running across the settle window) — null when the
    /// unit is healthy, else the stderr text the restore prints (with the safety copy) and exits 1 on.</summary>
    private Task<string?> CheckUnitRunning(string unitFile) =>
        ServiceHealth.CheckRunningAsync(
            Process,
            unitFile,
            WaitPause ?? (() => Task.Delay(200)),
            SettleWait ?? (() => Task.Delay(TimeSpan.FromSeconds(5))));

    /// <summary>An archive member is safe when it is relative and has no <c>..</c> component (POSIX or Windows
    /// separators) — the traversal guard the root extraction depends on.</summary>
    internal static bool IsSafeArchiveMember(string member)
    {
        if (string.IsNullOrWhiteSpace(member) || Path.IsPathRooted(member) || member.StartsWith('/') || member.StartsWith('\\'))
        {
            return false;
        }

        return !member.Split('/', '\\').Any(segment => segment == "..");
    }

    /// <summary>#277: one <c>tar -tvzf</c> listing line — the first character is the type/mode letter, and only a
    /// regular file (<c>-</c>) or directory (<c>d</c>) may be extracted as root: symlink (<c>l</c>), hardlink
    /// (<c>h</c>), character (<c>c</c>), block (<c>b</c>) and fifo (<c>p</c>) members are write or device primitives
    /// the name check cannot see. A line carrying a printed link target (<c> -&gt; </c> for symlinks,
    /// <c> link to </c> for hardlinks) gets that target through the containment check too — defence in depth,
    /// though the type gate already refuses every link.</summary>
    internal static bool IsOrdinaryMemberListing(string line)
    {
        if (line.Length == 0)
        {
            return true;
        }

        if (line[0] is not ('-' or 'd'))
        {
            return false;
        }

        var arrow = line.IndexOf(" -> ", StringComparison.Ordinal);
        if (arrow >= 0)
        {
            return IsSafeArchiveMember(line[(arrow + " -> ".Length)..]);
        }

        var linkTo = line.IndexOf(" link to ", StringComparison.Ordinal);
        if (linkTo >= 0)
        {
            return IsSafeArchiveMember(line[(linkTo + " link to ".Length)..]);
        }

        return true;
    }

    /// <summary>#277: the data dir holds nothing but credentials — 0700, whatever its umask-born or restored mode was
    /// (a fresh <c>--data</c> dir is born 0755 otherwise). Best effort; a dir owned by someone else reports through
    /// the chown note instead. No-op on Windows, where modes do not exist.</summary>
    private static void EnsureDataDirMode(string dataDir)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch
        {
            // best effort — the loaders also tighten each secret on read
        }
    }

    /// <summary>#277: after a restore the known secret files end 0600 no matter what the archive headers claimed
    /// (old archives carry a fixed 0644) — a failed chmod is a note line, not a failed restore (the server tightens
    /// every one of them again on its first load).</summary>
    private static IEnumerable<string> TightenRestoredSecrets(string dataDir)
    {
        if (OperatingSystem.IsWindows())
        {
            yield break;
        }

        foreach (var name in BackupService.SecretFileNames)
        {
            var path = Path.Combine(dataDir, name);
            string? note = null;
            try
            {
                if (File.Exists(path))
                {
                    File.SetUnixFileMode(path, ServiceFiles.Secret0600);
                }
            }
            catch (Exception ex)
            {
                note = $"note: could not tighten {path} to 0600 ({ex.Message}) — it stays readable as restored.";
            }

            if (note is not null)
            {
                yield return note; // Warn-and-succeed, like the chown note (#277)
            }
        }
    }

    /// <summary>Restores ownership of the extracted data dir to the unit's user; returns a warning line when it fails
    /// (a silent failure would leave the service unable to write and still report a successful restore).</summary>
    private string? ChownDataDir(string dataDir, string user, string group)
    {
        try
        {
            var chown = Process.Run("chown", ["-R", $"{user}:{group}", dataDir]);
            if (chown.ExitCode == 0)
            {
                return null;
            }

            var detail = string.IsNullOrWhiteSpace(chown.StandardError) ? chown.StandardOutput.Trim() : chown.StandardError.Trim();
            return $"note: could not chown {dataDir} to {user}:{group} ({detail}) — the service may be unable to write it.";
        }
        catch (Exception ex)
        {
            return $"note: could not chown {dataDir} to {user}:{group} ({ex.Message}) — the service may be unable to write it.";
        }
    }

    private string? Run(string fileName, IReadOnlyList<string> args, bool bestEffort = false, TimeSpan? timeout = null)
    {
        try
        {
            var result = timeout is { } bound ? Process.Run(fileName, args, bound) : Process.Run(fileName, args);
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
}
