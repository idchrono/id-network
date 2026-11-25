using System.IO;
using IdNet.Core.Maintenance;

namespace IdNet.Client.Updates;

/// <summary>The restart half of a self-update (plan client-auto-update): either the service manager brings this machine's unit back up after killing this process, or the new binary is spawned with exactly the args that started this one and this process exits itself. Pure data — each platform builds it in its own planner (<c>PlanSelfRestart</c>) and executes it through an injectable runner seam, so tests assert both branches without ever restarting anything.</summary>
public sealed record SelfRestart(string Executable, bool ViaService, string? ServiceName, IReadOnlyList<string> Args)
{
    /// <summary>The service manager restarts the named unit/daemon/service (systemd / launchd / SCM).</summary>
    public static SelfRestart Service(string executable, string serviceName) => new(executable, true, serviceName, []);

    /// <summary>No service manages this process: re-exec/relaunch the new binary with exactly these args — the environment is inherited by any child a runner spawns.</summary>
    public static SelfRestart Reexec(string executable, IReadOnlyList<string> args) => new(executable, false, null, args);
}

/// <summary>The OS-agnostic parts of a self-update (plan client-auto-update): where this process's own executable lives, the startup cleanup that removes leftovers from a crashed update attempt, and the write-new + rename replace Linux/macOS share. The platform-specific restart lives in each <see cref="IdNet.Client.Platform.IClientPlatform.InstallSelfUpdateAsync"/>.</summary>
public static class SelfInstall
{
    /// <summary>The actionable "this OS cannot self-update in place" reason (null everywhere it can): on Android
    /// there is no writable executable to rename over — the app binary is an APK owned by the package manager, so
    /// replacement goes through the install-prompt flow (<c>ApkInstaller</c>, plan android-web-ui-parity) and every
    /// caller here refuses with this message instead of attempting file surgery. Pure + parameterized so tests pin
    /// both branches without a device; <see cref="UnsupportedReason"/> applies it to the current OS.</summary>
    public static string? UnsupportedReasonFor(bool isAndroid) => isAndroid
        ? "self-update by replacing the executable is not supported on Android — APK updates go through the system package manager"
        : null;

    /// <summary><see cref="UnsupportedReasonFor"/> for the OS this process runs on — the check each update path makes before touching any file.</summary>
    public static string? UnsupportedReason => UnsupportedReasonFor(OperatingSystem.IsAndroid());

    /// <summary>This process's own executable — the self-update install target (Linux/macOS rename over it, Windows renames it aside). <see cref="Environment.ProcessPath"/> is correct for single-file publishes: it IS the apphost. <c>AppContext.BaseDirectory</c> would be the temp extraction dir a single file unpacks into and must never be treated as an install path. Null only in exotic hosts (some test runners) — callers refuse with an actionable error.</summary>
    public static string? CurrentExecutablePath() => Environment.ProcessPath;

    /// <summary>The args that started this process, without the executable itself at index 0 — what a re-exec/relaunch passes to the new binary so it comes back doing exactly what this one was told to do (the environment is inherited by any child).</summary>
    public static string[] OwnArguments() => Environment.GetCommandLineArgs().Skip(1).ToArray();

    /// <summary>Delete leftovers from a crashed previous update attempt at startup: `<exe>.new` (Linux/macOS write-new + rename) and/or `<exe>.old` (Windows rename-aside), plan client-auto-update. Best effort — absence is the normal case and must stay quiet; each binary calls it early, before anything else that could fail.</summary>
    public static void CleanupLeftovers(string? executablePath = null)
    {
        var exe = executablePath ?? CurrentExecutablePath();
        if (exe is null)
        {
            return; // exotic host without a resolvable exe — nothing to clean, and startup must not fail on it
        }

        string[] leftovers = [exe + ".new", exe + ".old"]; // a crashed attempt leaves at most one of these behind — deleting both covers every platform's pattern
        foreach (var leftover in leftovers)
        {
            try { File.Delete(leftover); } catch { /* best effort: absence is the normal case */ }
        }
    }

    /// <summary>Start sweep (spec #237 S2): reclaim the OS-temp artifacts of abandoned update downloads — the file a killed
    /// or crashed run leaves behind, and the one whose delete raced a successful install's restart. It is the shared
    /// <see cref="TempFiles.Clean"/> path over the artifact name the owner publishes (<see cref="UpdateService.ArtifactPatterns"/>
    /// in the effective temp dir), so sweep and the storage panel (S3) can never disagree about what is debris. The stale
    /// window carries <see cref="UpdateService.ArtifactStaleAfter"/> as its FLOOR — a caller can widen it, never shrink it,
    /// because an instance still streaming its download (which only ever produces files younger than the download timeout)
    /// must never be swept out from under; the return carries what went, so each entry point logs it. Best effort by
    /// construction: unreadable roots and undeletable entries are swallowed/reported inside <see cref="TempFiles"/>, never
    /// thrown at start.</summary>
    public static TempFilesCleanResult SweepUpdateArtifacts(TimeSpan? staleAfter = null, string? tempDirectory = null)
    {
        var window = staleAfter is { } requested && requested > UpdateService.ArtifactStaleAfter ? requested : UpdateService.ArtifactStaleAfter;
        var root = tempDirectory ?? Path.GetTempPath();
        return TempFiles.Clean([new TempFilesSource("update-downloads", "downloaded updates", root, UpdateService.ArtifactPatterns, Directories: false, StaleAfter: window)]);
    }

    /// <summary>The exe-dir debris source (spec #237 S3): a crashed in-place replace's `<exe>.new` (Unix write-new + rename)
    /// and/or `<exe>.old` (Windows rename-aside) — the very files <see cref="CleanupLeftovers"/> deletes at start, declared
    /// for the storage panel as an inventory row over the install directory's top level. Null when the host cannot name its
    /// own executable (an exotic process without a resolvable path — no names, no root, no row). The same age floor as the
    /// downloaded artifacts protects a replace mid-flight, and the risk list's parked image — Windows' running `<exe>.old` —
    /// simply refuses deletion and lands in the clean's failed list instead of throwing.</summary>
    public static TempFilesSource? ExeLeftoverTempFiles(string? executablePath)
    {
        if (executablePath is not { Length: > 0 } exe)
        {
            return null;
        }

        var root = Path.GetDirectoryName(exe);
        var name = Path.GetFileName(exe);
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(name))
        {
            return null; // an exe directly on a volume root has no install-directory siblings to scan
        }

        return new TempFilesSource("exe-leftovers", "crashed-update binaries", root, [name + ".new", name + ".old"], Directories: false, StaleAfter: UpdateService.ArtifactStaleAfter);
    }

    /// <summary>The Unix half of an in-place self-update (plan client-auto-update): copy the verified artifact next to the install path as `<target>.new`, give it 0755 and rename it over — atomic on one filesystem, so a crash never leaves a half-written binary at the install path. Returns null on success or a human-readable actionable error when the install path cannot be written (a non-root install must get an error, not a crash).</summary>
    public static string? ReplaceExecutable(string stagedFile, string target)
    {
        var unsupported = UnsupportedReason; // Android: refuse cleanly instead of attempting rename-over-an-APK-less path (plan android-web-ui-parity task 01)
        if (unsupported is not null)
        {
            return unsupported;
        }

        if (!File.Exists(stagedFile))
        {
            return $"the staged update artifact '{stagedFile}' is missing — download it again, or fetch it manually from your idnet server's /downloads page";
        }

        var stagedNew = target + ".new"; // a leftover from a crashed attempt is overwritten here and cleaned up at every start (CleanupLeftovers)
        try
        {
            File.Copy(stagedFile, stagedNew, overwrite: true);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) { File.SetUnixFileMode(stagedNew, Executable0755); } // the installer's mode — a non-executable update would be worse than none (SetUnixFileMode is Unix-only)
            File.Move(stagedNew, target, overwrite: true); // rename(2): atomic replace of the running binary (the OS allows renaming an executing file)
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            try { File.Delete(stagedNew); } catch { /* best effort */ } // a failed attempt leaves no partial artifact behind
            return CannotWriteError(target, ex);
        }

        return null;
    }

    /// <summary>The actionable error every platform returns when it cannot write the install path (plan client-auto-update): names what is missing and points at the manual fallback — never an exception crash.</summary>
    public static string CannotWriteError(string target, Exception ex) =>
        $"cannot write {target}: {(ex is UnauthorizedAccessException ? "the install path is not writable by this user" : ex.Message)} — run as root (or an administrator) and retry, or download manually from your idnet server's /downloads page";

    private static readonly UnixFileMode Executable0755 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute; // 0rwx-0r-x-0r-x — the mode scripts/install-service-*.{sh,ps1} install the binary with
}
