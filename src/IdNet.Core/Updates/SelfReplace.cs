namespace IdNet.Core.Updates;

/// <summary>The shared in-place binary replace of a self-update (spec #461 moved it here from the client's
/// <c>SelfInstall</c>, so the clients and the server's own self-update run ONE implementation): copy the verified
/// artifact next to the target as <c>&lt;target&gt;.new</c>, give it 0755 and rename it over — atomic on one filesystem,
/// so a crash never leaves a half-written binary at the install path — plus the startup cleanup of what a crashed
/// attempt leaves behind. The actionable error texts name a manual fallback the caller supplies (the client keeps its
/// own wording byte-for-byte).</summary>
public static class SelfReplace
{
    /// <summary>Deletes leftovers from a crashed previous update attempt: <c>&lt;exe&gt;.new</c> (Unix write-new + rename)
    /// and <c>&lt;exe&gt;.old</c> (Windows rename-aside). Best effort — absence is the normal case and stays quiet; a null
    /// path (an exotic host without a resolvable executable) does nothing.</summary>
    public static void CleanupLeftovers(string? executablePath)
    {
        if (executablePath is null)
        {
            return; // nothing to clean, and startup must not fail on it
        }

        string[] leftovers = [executablePath + ".new", executablePath + ".old"]; // a crashed attempt leaves at most one of these behind — deleting both covers every platform's pattern
        foreach (var leftover in leftovers)
        {
            try { File.Delete(leftover); } catch { /* best effort: absence is the normal case */ }
        }
    }

    /// <summary>Copies <paramref name="stagedFile"/> to <c>&lt;target&gt;.new</c>, sets 0755 on Unix and renames it over
    /// <paramref name="target"/>. Null on success; otherwise a human-readable actionable error naming
    /// <paramref name="manualFallback"/> (where the operator can fetch the artifact by hand) — never an exception.</summary>
    public static string? ReplaceExecutable(string stagedFile, string target, string manualFallback)
    {
        if (!File.Exists(stagedFile))
        {
            return $"the staged update artifact '{stagedFile}' is missing — download it again, or fetch it manually from {manualFallback}";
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
            return CannotWriteError(target, ex, manualFallback);
        }

        return null;
    }

    /// <summary>The actionable "cannot write the install path" error: names what is missing and points at
    /// <paramref name="manualFallback"/> — never an exception crash.</summary>
    public static string CannotWriteError(string target, Exception ex, string manualFallback) =>
        $"cannot write {target}: {(ex is UnauthorizedAccessException ? "the install path is not writable by this user" : ex.Message)} — run as root (or an administrator) and retry, or download manually from {manualFallback}";

    private static readonly UnixFileMode Executable0755 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute; // 0rwx-0r-x-0r-x — the mode the installers give the binary
}
