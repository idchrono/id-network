using IdNet.Core.Logging;
using IdNet.Server.Backup;
using Xunit;

namespace IdNet.Tests;

/// <summary>BackupService runs (plan container-deploy): the single-flight CreateAsync and the run's log levels —
/// split out of the former BackupServiceTests so the heavy in-flight run parallelizes with the rest of the suite
/// (spec #617 step 4).</summary>
public class BackupServiceRunTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task CreateAsync_While_A_Run_Is_In_Flight_Throws()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        // a large incompressible update artifact makes the run take long enough to observe the in-flight state
        var big = System.IO.Path.Combine(td.Path, "updates", "u-big_idnet-desktop");
        var data = new byte[1536 * 1024 * 1024];
        Random.Shared.NextBytes(data); // random = incompressible, so the archive stays ~1.5 GB
        await File.WriteAllBytesAsync(big, data);

        var svc = new BackupService(td.Path);
        var run = svc.CreateAsync();
        await Wait.UntilAsync(() => svc.Running, TimingBudget.Beat(3000)); // the run is in flight (the old 60 s deadline as a ratio of the 20 ms sampling beat)

        Assert.True(svc.Running, "the run should still be in flight with a 1.5 GB artifact");

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.CreateAsync());

        var info = await run;
        Assert.True(info.SizeBytes > 1500 * 1024 * 1024, $"archive {info.SizeBytes} bytes");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Log_Levels_Created_Is_Info_And_A_Failed_Run_Is_Error()
    {
        using var td = new BackupServiceTestSupport.TempDataDir();
        BackupServiceTestSupport.SeedDataDir(td.Path);
        var lines = new List<(LogLevel Level, string Message)>();

        var ok = new BackupService(td.Path, log: (l, m) => lines.Add((l, m)));
        var info = await ok.CreateAsync();
        Assert.Contains(lines, e => e.Level == LogLevel.Info && e.Message == $"[backup] created {info.FileName} ({info.SizeBytes} bytes)"); // lifecycle → Info

        lines.Clear();
        var failing = new FailingBackupService(td.Path, (l, m) => lines.Add((l, m)));
        await Assert.ThrowsAsync<IOException>(() => failing.CreateAsync());
        var (level, message) = Assert.Single(lines);
        Assert.Equal(LogLevel.Error, level); // the backup did not happen and will not heal by itself → Error
        Assert.Equal("[backup] backup failed: simulated disk full", message);
    }

    /// <summary>A run that always fails — pins the failure path's log level without filling a real disk.</summary>
    private sealed class FailingBackupService(string dataDir, Action<LogLevel, string> log) : BackupService(dataDir, log)
    {
        protected override Task<BackupInfo> CreateCoreAsync(CancellationToken ct) => Task.FromException<BackupInfo>(new IOException("simulated disk full"));
    }
}
