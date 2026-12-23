using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using IdNet.Core.Maintenance;
using IdNet.Core.Updates;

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

    // ---- the interactive re-exec hand-over (issue #417) ----------------------------------------------------------------

    /// <summary>The environment variable the relaunched binary reads to learn the PID of the process that spawned it: the child waits (bounded) for that process to finish its teardown and release the single-instance channel before it binds, so the hand-over never loses the race for the channel. Set by <see cref="ReexecStartInfo"/>, consumed by <see cref="WaitForReexecParent(TimeSpan)"/> — a start without the variable behaves exactly as before.</summary>
    public const string ReexecParentPidVariable = "IDNET_REEXEC_PARENT_PID";

    private const int Sigterm = 15; // SIGTERM (signal.h)

    [DllImport("libc", EntryPoint = "raise", SetLastError = true)] private static extern int RaiseNative(int signal); // raise(2) under its REAL export name — Unix symbol lookup is case-sensitive and glibc/musl/Darwin libc export only lowercase `raise` (an import named `Raise` throws EntryPointNotFoundException after the new binary is already on disk — issue #417); the signal reaches our own PosixSignalRegistration handler, which does graceful teardown + exit

    /// <summary>The self-exit of the interactive self-update re-exec (Linux/macOS/OpenWrt): raise SIGTERM on this process — our own handler (ClientHost) does the graceful teardown and exits, while the spawned child keeps running (it waits for our exit via <see cref="ReexecParentPidVariable"/> before it binds the channel). A non-zero return or a failed import takes the existing hard-exit fallback.</summary>
    public static void RaiseSigterm()
    {
        try
        {
            if (RaiseNative(Sigterm) == 0)
            {
                return; // delivered — the handler owns the exit from here
            }
        }
        catch
        {
            // no libc to deliver through (or the import is unavailable) — the hard exit below is the fallback
        }

        Environment.Exit(Sigterm); // delivery impossible: exit hard — as after any hard exit, a service start's routing drain or cleanup-routing removes what the skipped teardown leaves
    }

    /// <summary>The ProcessStartInfo of the re-exec branch (issue #417): the new binary with exactly the plan's args (ArgumentList — no quoting surprises), no shell, and the old process's PID announced through <see cref="ReexecParentPidVariable"/> so the child waits for this process to exit before it binds the single-instance channel. The environment is otherwise inherited — the re-exec keeps exactly what started this process. The caller keeps its platform-specific flags (Windows: CreateNoWindow).</summary>
    public static ProcessStartInfo ReexecStartInfo(SelfRestart plan)
    {
        var psi = new ProcessStartInfo(plan.Executable) { UseShellExecute = false };
        foreach (var a in plan.Args) { psi.ArgumentList.Add(a); }
        psi.EnvironmentVariables[ReexecParentPidVariable] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        return psi;
    }

    /// <summary>The relaunch hand-over (issue #417), called right before the single-instance bind: when this process is the child of a self-update re-exec, the announcement names the old PID — wait (bounded) for it to finish its teardown and release the channel, or the child finds a live owner and exits "already running" while the old process is still tearing down and no client is left. The announcement is consumed here (the variable is cleared from this process's environment), so a browser or tool this client launches later does not inherit it. The bound covers the old process's own bounded teardown wait (ClientHost.TeardownGrace) plus slack for its dispose/flush tail; on expiry the child starts anyway and binds normally.</summary>
    public static void WaitForReexecParent(TimeSpan bound) =>
        WaitForReexecParent(Environment.GetEnvironmentVariable(ReexecParentPidVariable), Environment.ProcessId, bound, WaitForPidExited);

    /// <summary>The pure core of <see cref="WaitForReexecParent(TimeSpan)"/> (the test seam): consume the announcement, then wait ONLY for a positive PID other than this process's own; <paramref name="waitForExit"/> answers whether the process exited within <paramref name="bound"/> (tests inject it — no real process is ever waited on).</summary>
    internal static void WaitForReexecParent(string? value, int selfPid, TimeSpan bound, Func<int, TimeSpan, bool> waitForExit)
    {
        if (value is not null)
        {
            Environment.SetEnvironmentVariable(ReexecParentPidVariable, null); // consume the announcement — a later child must not inherit it
        }

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) || pid <= 0 || pid == selfPid)
        {
            return; // absent, not a PID, not positive, or this process itself — nothing to wait for
        }

        AppLog.Info($"self-update: waiting for the previous instance (pid {pid}) to exit");
        if (!waitForExit(pid, bound))
        {
            AppLog.Warn($"self-update: the previous instance (pid {pid}) is still running after {bound.TotalSeconds:0} s — starting anyway");
        }
    }

    private static bool WaitForPidExited(int pid, TimeSpan bound)
    {
        try
        {
            using var parent = Process.GetProcessById(pid);
            return parent.WaitForExit((int)bound.TotalMilliseconds); // true = exited within the bound
        }
        catch (ArgumentException) { return true; } // no such process — the old instance is already gone
    }

    /// <summary>Delete leftovers from a crashed previous update attempt at startup: `<exe>.new` (Linux/macOS write-new + rename) and/or `<exe>.old` (Windows rename-aside), plan client-auto-update. Best effort — absence is the normal case and must stay quiet; each binary calls it early, before anything else that could fail.</summary>
    public static void CleanupLeftovers(string? executablePath = null) =>
        SelfReplace.CleanupLeftovers(executablePath ?? CurrentExecutablePath()); // spec #461: the one implementation in IdNet.Core, shared with the server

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

    /// <summary>Where every client error text sends the user for a manual download.</summary>
    private const string ManualFallback = "the latest release at https://github.com/idchrono/id-network/releases/latest";

    /// <summary>The Unix half of an in-place self-update (plan client-auto-update): copy the verified artifact next to the install path as `<target>.new`, give it 0755 and rename it over — atomic on one filesystem, so a crash never leaves a half-written binary at the install path. Returns null on success or a human-readable actionable error when the install path cannot be written (a non-root install must get an error, not a crash). Spec #461: the replace itself is <see cref="SelfReplace.ReplaceExecutable"/> in IdNet.Core, shared with the server.</summary>
    public static string? ReplaceExecutable(string stagedFile, string target)
    {
        var unsupported = UnsupportedReason; // Android: refuse cleanly instead of attempting rename-over-an-APK-less path (plan android-web-ui-parity task 01)
        if (unsupported is not null)
        {
            return unsupported;
        }

        return SelfReplace.ReplaceExecutable(stagedFile, target, ManualFallback);
    }

    /// <summary>The actionable error every platform returns when it cannot write the install path (plan client-auto-update): names what is missing and points at the manual fallback — never an exception crash.</summary>
    public static string CannotWriteError(string target, Exception ex) => SelfReplace.CannotWriteError(target, ex, ManualFallback);
}
