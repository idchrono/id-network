namespace IdNet.Tests;

/// <summary>One self-created owned subdirectory under the temp root per test or fixture (#504): the state stores
/// chmod the directory that holds their state file, so a state file placed directly under the temp root makes that
/// chmod target the temp root itself — denied whenever the root is owned by someone else (the very reason CI pins
/// TMPDIR). Every caller gets its own unique subdirectory, so the chmod lands on a directory the test owns and the
/// suite passes whether or not TMPDIR is pinned.</summary>
internal static class TestTempDir
{
    /// <summary>Every subdirectory created during the run, so the process-exit sweep can remove the ones a test
    /// leaves behind empty — a test deletes its state file but not the directory that holds it (#504 review F2).
    /// Guarded because xunit runs test collections in parallel.</summary>
    private static readonly List<string> _dirs = [];
    private static readonly object _gate = new();

    static TestTempDir()
    {
        // The sweep rides the process exit so every created dir is removed at the end of a completed run —
        // including the ones a fixture forgot to clean up — without each fixture having to track its own.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Sweep();
    }

    /// <summary>Creates and returns the unique, self-owned subdirectory <c>idnet-test-{tag}-{guid}</c> under
    /// <see cref="Path.GetTempPath"/>; callers place their state files inside it.</summary>
    internal static string Create(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-test-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        lock (_gate)
        {
            _dirs.Add(dir);
        }
        return dir;
    }

    private static void Sweep()
    {
        List<string> dirs;
        lock (_gate)
        {
            dirs = [.. _dirs];
            _dirs.Clear();
        }
        foreach (var dir in dirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort temp cleanup */ }
        }
    }
}
