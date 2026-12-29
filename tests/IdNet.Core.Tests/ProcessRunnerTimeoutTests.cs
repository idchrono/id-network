using System.Diagnostics;
using System.IO;
using IdNet.Core.Install;
using Xunit;

namespace IdNet.Tests;

/// <summary>#245: the production process runner must bound every wait. A hung host command (an <c>iptables -w</c>
/// parked on the xtables lock) becomes a diagnosable <see cref="ProcessTimeoutException"/> with the whole process tree
/// killed — not an orphaned child holding a lock, and not an installer/Connect thread parked forever. Real child
/// processes, per the <c>ServiceInstallCoreTests</c> precedent.</summary>
public class ProcessRunnerTimeoutTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Never_exiting_child_times_out_and_its_process_tree_is_killed()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // the kill-proof below is util-linux flock; this host's CI is Linux (mac/Windows runners: manual)
        }

        var lockPath = Path.Combine(TestTempDir.Create("runner"), $"idnet-runner-{Guid.NewGuid():N}.lock");
        File.WriteAllBytes(lockPath, Array.Empty<byte>());
        var runner = new ProcessRunner();
        var timeout = TimeSpan.FromMilliseconds(500);
        try
        {
            // flock -w forks, so the child tree is sh → flock → sleep; the lock lives as long as the tree does.
            var start = Stopwatch.GetTimestamp();
            var error = Assert.Throws<ProcessTimeoutException>(
                () => runner.Run("/bin/sh", ["-c", $"flock -w 600 '{lockPath}' sleep 300"], timeout));
            var elapsed = Stopwatch.GetElapsedTime(start);

            Assert.True(elapsed < TimeSpan.FromSeconds(30), $"the timeout took {elapsed}, not the bounded wait");
            Assert.Contains("/bin/sh", error.Message, StringComparison.Ordinal); // names the command…
            Assert.Contains("flock", error.Message, StringComparison.Ordinal); // …its args…
            Assert.Contains("00:00:00.5", error.Message, StringComparison.Ordinal); // …and the timeout
        }
        finally
        {
            File.Delete(lockPath);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reacquiring_the_killed_childs_lock_proves_the_tree_died()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // util-linux flock; see the test above
        }

        var lockPath = Path.Combine(TestTempDir.Create("runner"), $"idnet-runner-{Guid.NewGuid():N}.lock");
        File.WriteAllBytes(lockPath, Array.Empty<byte>());
        var runner = new ProcessRunner();
        try
        {
            Assert.Throws<ProcessTimeoutException>(
                () => runner.Run("/bin/sh", ["-c", $"flock -w 600 '{lockPath}' sleep 300"], TimeSpan.FromMilliseconds(500)));

            // The timed-out child held this lock for its whole life; waiting up to 5 s to acquire it succeeds only if
            // the timeout killed every process that inherited the fd — a child-only kill would leave the grandchild
            // sleep holding it and this would exit 1.
            // Issue #628: the witness rides a raw process run, not ProcessRunner — the witness is SILENT (it proves
            // the lock; it never prints), and the runner's success-path drain wait (two bounded 10 s Task.WaitAll
            // over its ReadToEndAsync drains) is not load-invariant under the full-suite storm: on this very command
            // it threw "exited with code 0 but kept stdout/stderr open" while the lock evidence (exit 0 — the tree
            // died) was already real. No redirection = no pipes = no drain wait; the claim (exit 0) and the bound
            // (30 s — the runner's DefaultTimeout, on a command that self-bounds at 5 s) are unchanged.
            using var witness = Process.Start(new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                ArgumentList = { "-c", $"flock -w 5 '{lockPath}' true" },
            })!;
            Assert.True(witness.WaitForExit(TimeSpan.FromSeconds(30)), "the lock-reacquisition witness did not exit within 30 s");
            Assert.Equal(0, witness.ExitCode);
        }
        finally
        {
            File.Delete(lockPath);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Chatty_child_with_over_64kb_on_both_streams_completes_without_deadlock()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // POSIX shell child; the drain contract itself is OS-agnostic
        }

        // One writer interleaving 128 KB per stream — past the 64 KB Linux pipe buffer, so the child ends up blocked
        // on a full pipe on the very stream a sequential reader is NOT watching. The concurrent drains must carry both
        // to the end; the explicit timeout turns any deadlock into a failure instead of a hung test.
        var write = "i=0; while [ $i -lt 4096 ]; do printf 0123456789abcdef0123456789abcdef; printf 0123456789abcdef0123456789abcdef >&2; i=$((i+1)); done";
        var result = new ProcessRunner().Run("/bin/sh", ["-c", write], TimeSpan.FromSeconds(60));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(4096 * 32, result.StandardOutput.Length);
        Assert.Equal(4096 * 32, result.StandardError.Length);
    }
}
