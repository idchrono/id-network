using IdNet.Server.Metrics;
using IdNet.Storage;

namespace IdNet.Tests;

/// <summary><see cref="HostMetricsSampler"/> (plan sqlite-storage-and-server-dashboard task 08): fixture-driven
/// /proc/stat two-tick CPU delta math with idle accounting, meminfo subtraction, loadavg parsing, malformed input
/// degrading to nulls without throwing, and the non-Linux gate returning an all-null sample object.</summary>
public class HostMetricsSamplerTests
{
    private const string MemFixture = """
        MemTotal:       16384256 kB
        MemFree:          123456 kB
        Buffers:           45678 kB
        MemAvailable:    8192128 kB
        SwapTotal:             0 kB
        """;

    [Fact]
    public void First_Sample_Seeds_Baseline_With_Null_Cpu_And_Second_Ticks_Delta()
    {
        // tick1 total = 1097 jiffies, idle+iowait = 900. The bogus fat cpu0 line must be ignored — only the aggregate
        // "cpu" line counts. tick2 deltas: dTotal = 450, dIdle = 250 → busy = (450−250)/450 ≈ 44.44 %.
        var ticks = new Queue<string>(new[]
        {
            "cpu  100 50 25 800 100 5 10 7 0 0\ncpu0 9000 0 0 100 0 0 0 0 0 0\nintr 12345 0 0\nctxt 999\n",
            "cpu  300 50 25 1000 150 5 10 7 0 0\ncpu0 9000 0 0 100 0 0 0 0 0 0\nintr 12346 0 0\nctxt 999\n",
        });
        var sampler = Sampler(() => ticks.Count > 0 ? ticks.Dequeue() : null);

        var first = sampler.Sample();
        Assert.Null(first.CpuPct); // no previous read to diff against — by construction

        var second = sampler.Sample();
        Assert.NotNull(second.CpuPct);
        Assert.Equal(100.0 * (450 - 250) / 450, second.CpuPct!.Value, precision: 9);
    }

    [Fact]
    public void Cpu_Delta_All_Idle_Is_Zero_Percent_And_No_Progress_Omits_Pct()
    {
        var ticks = new Queue<string>(new[]
        {
            "cpu  0 0 0 100 0 0 0 0\n",   // total 100, idle 100
            "cpu  0 0 0 200 0 0 0 0\n",   // +100 all idle → 0 % busy
            "cpu  0 0 0 200 0 0 0 0\n",   // identical counters → dTotal 0 → omit rather than divide by zero
        });
        var sampler = Sampler(() => ticks.Count > 0 ? ticks.Dequeue() : null);

        sampler.Sample();
        Assert.Equal(0.0, sampler.Sample().CpuPct!.Value, precision: 9);
        Assert.Null(sampler.Sample().CpuPct);
    }

    [Fact]
    public void Cpu_Counter_Regression_Rebases_With_Null_Then_Resumes_From_New_Baseline()
    {
        // Host rebooted between ticks: cumulative counters went backwards → this tick omits CpuPct and re-bases; the
        // NEXT delta is measured from the post-reboot baseline only.
        var ticks = new Queue<string>(new[]
        {
            "cpu  5000 0 0 4000 1000 0 0 0\n", // total 10000, idle 5000
            "cpu  100 0 0 80 10 0 0 0\n",      // total 190 < 10000 → regression
            "cpu  200 0 0 160 20 0 0 0\n",     // total 380, idle 180 → dTotal 190, dIdle 90 → busy ≈ 52.63 %
        });
        var sampler = Sampler(() => ticks.Count > 0 ? ticks.Dequeue() : null);

        sampler.Sample();
        Assert.Null(sampler.Sample().CpuPct);
        Assert.Equal(100.0 * (190 - 90) / 190, sampler.Sample().CpuPct!.Value, precision: 9);
    }

    [Fact]
    public void MemInfo_Yields_Total_And_Used_Minus_MemAvailable_In_Bytes()
    {
        var sample = Sampler(mem: MemFixture).Sample();
        Assert.Equal(16384256L * 1024, sample.RamTotalBytes);
        Assert.Equal((16384256L - 8192128L) * 1024, sample.RamUsedBytes);
    }

    [Fact]
    public void MemInfo_Missing_MemAvailable_Keeps_Total_But_Omits_Used()
    {
        var sample = Sampler(mem: "MemTotal:   16384256 kB\nMemFree:     123456 kB\n").Sample();
        Assert.Equal(16384256L * 1024, sample.RamTotalBytes);
        Assert.Null(sample.RamUsedBytes); // used is defined as total − available only
    }

    [Fact]
    public void LoadAvg_Parses_First_Three_Columns()
    {
        var sample = Sampler(load: "0.52 0.58 0.79 1/1583 12345\n").Sample();
        Assert.NotNull(sample.LoadAvg);
        Assert.Equal(3, sample.LoadAvg!.Count);
        Assert.Equal(0.52, sample.LoadAvg![0], precision: 9);
        Assert.Equal(0.58, sample.LoadAvg[1], precision: 9);
        Assert.Equal(0.79, sample.LoadAvg[2], precision: 9);
    }

    [Theory]
    [InlineData("")]                                   // empty file
    [InlineData("garbage goes here ok\n")]              // right column count, unparseable numbers
    [InlineData("0.5 0.6\n")]                           // too few columns
    [InlineData("-nan x y\n")]                          // parses as NaN → rejected like garbage
    public void Malformed_Loadavg_Omits_Field(string text)
    {
        Assert.Null(Sampler(load: text).Sample().LoadAvg);
    }

    [Theory]
    [InlineData(null)]           // unreadable (provider returned null)
    [InlineData("\n\n")]         // blank content — no cpu line at all
    [InlineData("cpu abc def ghi jkl mno\n")] // non-numeric counters
    [InlineData("cpu 1 2 3\n")]  // fewer than user nice system idle
    public void Malformed_Stat_Line_Omits_Cpu_Without_Throwing(string? stat)
    {
        var sampler = Sampler(() => stat);
        Assert.Null(sampler.Sample().CpuPct);
        Assert.Null(sampler.Sample().CpuPct); // still null on a second tick — malformed reads never fabricate a delta
    }

    [Fact]
    public void Throwing_Providers_And_Bad_Meminfo_Degrade_To_Nulls_Not_Exceptions()
    {
        var boom = new Func<string?>(() => throw new IOException("proc vanished"));
        var sample = Sampler(boom, "MemTotal:   lots kB\n", "-nan - -");

        var s = sample.Sample(); // must not throw end-to-end
        Assert.Null(s.CpuPct);
        Assert.Null(s.RamTotalBytes);
        Assert.Null(s.RamUsedBytes);
        Assert.Null(s.LoadAvg);
    }

    [Fact]
    public void Non_Linux_Path_Returns_Empty_Sample_Object_Even_With_Data_Available()
    {
        var sampler = new HostMetricsSampler(Path.GetTempPath(), () => MemFixture, () => MemFixture, () => "0.1 0.2 0.3 1/1 1", osIsLinux: false);
        var s = sampler.Sample();
        Assert.Null(s.CpuPct);
        Assert.Null(s.RamUsedBytes);
        Assert.Null(s.RamTotalBytes);
        Assert.Null(s.DiskFreeBytes);
        Assert.Null(s.DiskTotalBytes);
        Assert.Null(s.DiskPath);
        Assert.Null(s.LoadAvg);
    }

    [Fact]
    public void Disk_Fields_Come_From_The_Mount_Covering_The_Data_Dir()
    {
        // Real DriveInfo resolution on this box (proc sources stay fixture-null): the data dir's mount reports sane
        // numbers and its path is an absolute prefix of the data dir.
        if (!OperatingSystem.IsLinux())
        {
            return; // DriveInfo mount-set semantics differ per OS — the resolution logic targets Linux servers
        }

        var sample = Sampler(dataDir: AppContext.BaseDirectory).Sample();
        Assert.NotNull(sample.DiskTotalBytes);
        Assert.NotNull(sample.DiskFreeBytes);
        Assert.NotNull(sample.DiskPath);
        Assert.True(AppContext.BaseDirectory.StartsWith(sample.DiskPath!, StringComparison.Ordinal) || sample.DiskPath == "/",
            $"mount {sample.DiskPath} should cover {AppContext.BaseDirectory}");
        Assert.InRange(sample.DiskFreeBytes!.Value, 0, sample.DiskTotalBytes!.Value);
    }

    private static HostMetricsSampler Sampler(Func<string?>? stat = null, string? mem = null, string? load = null, string? dataDir = null)
        => new(dataDir ?? Path.GetTempPath(),
            stat ?? (() => null),
            () => mem,
            () => load,
            osIsLinux: true);
}

/// <summary>A real sampler tick on this Linux box (task 08 AC): default /proc + DriveInfo plumbing produces values in
/// plausible ranges rather than fixture math — cpu within [0,100], ramUsed ≤ ramTotal, disk free &lt; total.</summary>
public class HostMetricsRealBoxTests
{
    [Fact]
    public void Real_Sampler_Tick_Produces_Sane_Ranges()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // /proc is the whole subject of this test
        }

        var dir = Path.Combine(Path.GetTempPath(), "idnet-host-metrics-real-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var sampler = new HostMetricsSampler(dir);
            Assert.Null(sampler.Sample().CpuPct); // first tick only seeds the baseline

            Thread.Sleep(150); // a short busy-ish interval so the delta denominator moves
            var s = sampler.Sample();

            Assert.NotNull(s.CpuPct);
            Assert.InRange(s.CpuPct!.Value, 0.0, 100.0);

            Assert.NotNull(s.RamTotalBytes);
            Assert.NotNull(s.RamUsedBytes);
            Assert.True(s.RamTotalBytes > 0, $"ram total: {s.RamTotalBytes}");
            Assert.True(s.RamUsedBytes <= s.RamTotalBytes, $"used {s.RamUsedBytes} must not exceed total {s.RamTotalBytes}");

            Assert.NotNull(s.DiskTotalBytes);
            Assert.NotNull(s.DiskFreeBytes);
            Assert.True(s.DiskFreeBytes < s.DiskTotalBytes, $"free {s.DiskFreeBytes} should be below total {s.DiskTotalBytes} on this box");

            Assert.NotNull(s.LoadAvg);
            Assert.Equal(3, s.LoadAvg!.Count);
            Assert.All(s.LoadAvg!, v => Assert.True(v >= 0));
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }
    }
}

/// <summary><see cref="HostSampleStore"/> (task 08): insert/Recent window ordering oldest→newest, the exactly-7-days
/// prune boundary under an injected clock, NULL round-trips, reopen persistence, and coexistence with SqliteLogStore +
/// MetricsStore on one idnet.db — same file discipline as their own tests.</summary>
public class HostSampleStoreTests : IDisposable
{
    private static readonly DateTime FrozenNow = new(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _dir;

    public HostSampleStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "idnet-host-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true); // includes -wal/-shm siblings once connections are pooled-closed.
        }
        catch (IOException)
        {
            // Best-effort temp cleanup; a locked leftover file is not a test failure.
        }
    }

    private HostSampleStore OpenStore(Func<DateTime>? clock = null) => new(Path.Combine(_dir, "idnet.db"), clock ?? (() => FrozenNow));

    [Fact]
    public void Insert_Then_Recent_Returns_Window_Rows_Oldest_To_Newest()
    {
        var store = OpenStore();
        store.Insert(Row(FrozenNow.AddMinutes(-3), cpuPct: 10));
        store.Insert(Row(FrozenNow.AddMinutes(-1), cpuPct: 30));
        store.Insert(Row(FrozenNow.AddMinutes(-2), cpuPct: 20)); // inserted out of order on purpose
        store.Insert(Row(FrozenNow.AddMinutes(-90), cpuPct: 1)); // outside the window below
        store.Insert(Row(FrozenNow, cpuPct: 4));                 // exactly at "now"

        var recent = store.Recent(TimeSpan.FromMinutes(5));
        Assert.Equal(new[] { 10.0, 20.0, 30.0, 4.0 }, recent.Select(r => r.CpuPct!.Value).ToArray());
        Assert.Equal(4.0, Assert.Single(store.Recent(TimeSpan.Zero)).CpuPct!.Value); // zero window keeps only the boundary-inclusive cutoff row
    }

    [Fact]
    public void Prune_Boundary_Is_Exactly_Seven_Days_And_Reopen_Keeps_Fresh_Rows()
    {
        var path = Path.Combine(_dir, "idnet.db");
        var store = new HostSampleStore(path, clock: () => FrozenNow);
        store.Insert(Row(FrozenNow.AddDays(-7)));           // exactly at the boundary → survives (strictly older is pruned)
        store.Insert(Row(FrozenNow.AddDays(-7).AddMilliseconds(-1))); // one ms past it → goes
        store.Insert(Row(FrozenNow.AddDays(-6).AddHours(-23)));       // comfortably fresh
        store.Insert(Row(FrozenNow));                                // this very tick

        Assert.Equal(1, store.Prune(TimeSpan.FromDays(7)));
        Assert.Equal(3, store.Recent(TimeSpan.FromDays(30)).Count);

        // Reopen with a real wall clock near FrozenNow's era irrelevant — read back through an equal-clock instance.
        var reopened = new HostSampleStore(path, clock: () => FrozenNow);
        var kept = reopened.Recent(TimeSpan.FromDays(30));
        Assert.Equal(3, kept.Count); // schema re-creation on open is IF-NOT-EXISTS idempotent and data survived
        Assert.Equal(new[] { FrozenNow.AddDays(-7), FrozenNow.AddDays(-6).AddHours(-23), FrozenNow }, kept.Select(r => r.TimestampUtc).ToArray());
    }

    [Fact]
    public void Null_Metric_Columns_Round_Trip_As_Nulls()
    {
        var store = OpenStore();
        store.Insert(new HostSampleStore.Sample(FrozenNow, null, null, null, null, null));
        store.Insert(new HostSampleStore.Sample(FrozenNow.AddSeconds(1), 42.5, null, 99, null, 88));

        var rows = store.Recent(TimeSpan.FromMinutes(1));
        Assert.Equal(2, rows.Count);
        Assert.Null(rows[0].CpuPct);
        Assert.Null(rows[0].RamUsedBytes);
        Assert.Equal(42.5, rows[1].CpuPct!.Value, precision: 9);
        Assert.Null(rows[1].RamUsedBytes);
        Assert.Equal(99L, rows[1].RamTotalBytes);
        Assert.Null(rows[1].DiskFreeBytes);
        Assert.Equal(88L, rows[1].DiskTotalBytes);
    }

    [Fact]
    public void Coexists_With_Log_And_Traffic_Stores_On_One_Database_File() // Program opens all three on <data>/idnet.db
    {
        var path = Path.Combine(_dir, "idnet.db");
        var logs = new SqliteLogStore(path);
        var traffic = new MetricsStore(path);
        var host = OpenStore();

        logs.Write(new Core.Logging.LogEntry(DateTime.UtcNow, Core.Logging.LogLevel.Info, "hello"));
        traffic.AddDelta("node-h", "2026-10", 7, 7, 0, 0);
        host.Insert(Row(FrozenNow, cpuPct: 5));

        Assert.NotEmpty(logs.Query());
        Assert.Equal(7L, Assert.Single(traffic.GetTrafficByMonths(["2026-10"])["2026-10"]).Tx);
        Assert.Single(host.Recent(TimeSpan.FromDays(30)));
    }

    private static HostSampleStore.Sample Row(DateTime tsUtc, double? cpuPct = null) => new(tsUtc, cpuPct, 1, 2, 3, 4);
}

/// <summary><see cref="HostMetricsReporter"/> (task 08): a tick maps sampler → clock-stamped store row and prunes the
/// retention window; the loop starts and stops with its lifetime token; nothing throws through the tick.</summary>
public class HostMetricsReporterTests : IDisposable
{
    private static readonly DateTime FrozenNow = new(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _dir;

    public HostMetricsReporterTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "idnet-host-reporter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void Tick_Persists_Clock_Stamped_Row_And_Prunes_Rows_Older_Than_Seven_Days()
    {
        var path = Path.Combine(_dir, "idnet.db");
        var store = new HostSampleStore(path, clock: () => FrozenNow);
        store.Insert(new HostSampleStore.Sample(FrozenNow.AddDays(-8), 99, null, null, null, null)); // stale seed

        var ticks = new Queue<string>(new[]
        {
            "cpu  100 0 0 800 100 0 0 0\n",         // total 1000, idle+iowait 900
            "cpu  200 0 0 1000 200 0 0 0\n",        // dTotal 400, dIdle 300 → busy 25 %
        });
        var sampler = new HostMetricsSampler(Path.GetTempPath(), () => ticks.Count > 0 ? ticks.Dequeue() : null, () => null, () => null, osIsLinux: true);
        var tickNumber = 0; // advancing injected clock so the two rows cannot tie on ts_utc
        var reporter = new HostMetricsReporter("unused-dir", store, clock: () => FrozenNow.AddMinutes(++tickNumber), sampler: sampler);

        reporter.Tick(); // seeds CPU baseline; row lands with the injected clock's stamp
        reporter.Tick();

        var rows = store.Recent(TimeSpan.FromDays(30));
        Assert.Equal(2, rows.Count);                    // both fresh ticks… (the -8 d seed was pruned every tick)
        Assert.Equal(FrozenNow.AddMinutes(1), rows[0].TimestampUtc); // oldest → newest, stamped by the reporter clock
        Assert.Equal(FrozenNow.AddMinutes(2), rows[1].TimestampUtc);
        Assert.Null(rows[0].CpuPct);                    // first tick has no delta yet
        Assert.Equal(25.0, rows[1].CpuPct!.Value, precision: 9);
    }

    [Fact]
    public void Tick_With_All_Null_Sample_Still_Lands_As_A_Heartbeat_Row_And_Never_Throws()
    {
        var store = new HostSampleStore(Path.Combine(_dir, "idnet.db"), clock: () => FrozenNow);
        var boom = new Func<string?>(() => throw new IOException("proc gone"));
        var sampler = new HostMetricsSampler(Path.GetTempPath(), boom, boom, boom, osIsLinux: true);
        var warnings = new List<string>();
        var reporter = new HostMetricsReporter("unused-dir", store, warn: warnings.Add, clock: () => FrozenNow, sampler: sampler);

        reporter.Tick(); // all sources unreadable → all-null row, zero warnings (sampling itself cannot fail)

        var row = Assert.Single(store.Recent(TimeSpan.FromDays(1)));
        Assert.Null(row.CpuPct);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task Start_Runs_On_Cadence_And_Stops_With_The_Lifetime_Token()
    {
        var store = new HostSampleStore(Path.Combine(_dir, "idnet.db"), clock: () => FrozenNow);
        var reporter = new HostMetricsReporter(Path.GetTempPath(), store, cadence: TimeSpan.FromMilliseconds(40), clock: () => FrozenNow);

        using var cts = new CancellationTokenSource();
        var loop = reporter.Start(cts.Token);
        await Task.Delay(150); // a few ticks at real time — default /proc reads on this box are fine either way
        cts.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(5)); // prompt exit, no swallowed cancellation

        Assert.InRange(store.Recent(TimeSpan.FromDays(365)).Count, 2, int.MaxValue); // several cadence ticks landed (never fewer than two in 150 ms)
    }
}
