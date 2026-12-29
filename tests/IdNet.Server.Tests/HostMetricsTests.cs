using IdNet.Server.Metrics;
using IdNet.Storage;
using Microsoft.Data.Sqlite;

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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MemInfo_Yields_Total_And_Used_Minus_MemAvailable_In_Bytes()
    {
        var sample = Sampler(mem: MemFixture).Sample();
        Assert.Equal(16384256L * 1024, sample.RamTotalBytes);
        Assert.Equal((16384256L - 8192128L) * 1024, sample.RamUsedBytes);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MemInfo_Missing_MemAvailable_Keeps_Total_But_Omits_Used()
    {
        var sample = Sampler(mem: "MemTotal:   16384256 kB\nMemFree:     123456 kB\n").Sample();
        Assert.Equal(16384256L * 1024, sample.RamTotalBytes);
        Assert.Null(sample.RamUsedBytes); // used is defined as total − available only
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MemInfo_Swap_Yields_Total_And_Used_Minus_SwapFree_In_Bytes()
    {
        var sample = Sampler(mem: "MemTotal:   16384256 kB\nMemAvailable: 8192128 kB\nSwapCached:     1024 kB\nSwapTotal:   4194300 kB\nSwapFree:    3145724 kB\n").Sample();
        Assert.Equal(4194300L * 1024, sample.SwapTotalBytes);
        Assert.Equal((4194300L - 3145724L) * 1024, sample.SwapUsedBytes); // SwapCached must not be mistaken for a swap key
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MemInfo_Zero_Swap_Is_Zero_Over_Zero_Not_Null()
    {
        var sample = Sampler(mem: MemFixture + "\nSwapFree:              0 kB\n").Sample();
        Assert.Equal(0L, sample.SwapTotalBytes);
        Assert.Equal(0L, sample.SwapUsedBytes); // no swap configured is a real 0/0, distinct from "unreadable"
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("SwapFree:    3145724 kB\n")]  // SwapTotal missing
    [InlineData("SwapTotal:   4194300 kB\n")]  // SwapFree missing
    public void MemInfo_Missing_Swap_Key_Omits_Swap_But_Keeps_Ram(string swapLines)
    {
        var sample = Sampler(mem: "MemTotal:   16384256 kB\nMemAvailable: 8192128 kB\n" + swapLines).Sample();
        Assert.Null(sample.SwapUsedBytes);
        Assert.Equal(16384256L * 1024, sample.RamTotalBytes);
        Assert.Equal((16384256L - 8192128L) * 1024, sample.RamUsedBytes);
        if (swapLines.StartsWith("SwapTotal:", StringComparison.Ordinal))
        {
            Assert.Equal(4194300L * 1024, sample.SwapTotalBytes); // total alone is still known
        }
        else
        {
            Assert.Null(sample.SwapTotalBytes);
        }
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("SwapTotal:   lots kB\nSwapFree:    3145724 kB\n", true)]  // malformed total → both null
    [InlineData("SwapTotal:   4194300 MB\nSwapFree:    3145724 kB\n", true)] // unexpected unit → both null
    [InlineData("SwapTotal:   4194300 kB\nSwapFree:    -12 kB\n", false)]   // malformed free → used null, total kept
    public void MemInfo_Malformed_Swap_Value_Omits_Swap_And_Keeps_Ram(string swapLines, bool totalMalformed)
    {
        var sample = Sampler(mem: "MemTotal:   16384256 kB\nMemAvailable: 8192128 kB\n" + swapLines).Sample();
        Assert.Null(sample.SwapUsedBytes);
        if (totalMalformed)
        {
            Assert.Null(sample.SwapTotalBytes);
        }
        else
        {
            Assert.Equal(4194300L * 1024, sample.SwapTotalBytes);
        }

        Assert.Equal(16384256L * 1024, sample.RamTotalBytes);
        Assert.Equal((16384256L - 8192128L) * 1024, sample.RamUsedBytes);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MemInfo_SwapFree_Above_SwapTotal_Omits_Used_Keeps_Total()
    {
        var sample = Sampler(mem: "SwapTotal:   1000 kB\nSwapFree:    2000 kB\n").Sample();
        Assert.Equal(1000L * 1024, sample.SwapTotalBytes);
        Assert.Null(sample.SwapUsedBytes); // never report a negative used figure
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LoadAvg_Parses_First_Three_Columns()
    {
        var sample = Sampler(load: "0.52 0.58 0.79 1/1583 12345\n").Sample();
        Assert.NotNull(sample.LoadAvg);
        Assert.Equal(3, sample.LoadAvg!.Count);
        Assert.Equal(0.52, sample.LoadAvg![0], precision: 9);
        Assert.Equal(0.58, sample.LoadAvg[1], precision: 9);
        Assert.Equal(0.79, sample.LoadAvg[2], precision: 9);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("")]                                   // empty file
    [InlineData("garbage goes here ok\n")]              // right column count, unparseable numbers
    [InlineData("0.5 0.6\n")]                           // too few columns
    [InlineData("-nan x y\n")]                          // parses as NaN → rejected like garbage
    public void Malformed_Loadavg_Omits_Field(string text)
    {
        Assert.Null(Sampler(load: text).Sample().LoadAvg);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Throwing_Providers_And_Bad_Meminfo_Degrade_To_Nulls_Not_Exceptions()
    {
        var boom = new Func<string?>(() => throw new IOException("proc vanished"));
        var sample = Sampler(boom, "MemTotal:   lots kB\n", "-nan - -");

        var s = sample.Sample(); // must not throw end-to-end
        Assert.Null(s.CpuPct);
        Assert.Null(s.RamTotalBytes);
        Assert.Null(s.RamUsedBytes);
        Assert.Null(s.SwapTotalBytes);
        Assert.Null(s.SwapUsedBytes);
        Assert.Null(s.LoadAvg);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Non_Linux_Path_Returns_Empty_Sample_Object_Even_With_Data_Available()
    {
        var sampler = new HostMetricsSampler(TestTempDir.Create("hostmetrics"), () => MemFixture, () => MemFixture, () => "0.1 0.2 0.3 1/1 1", osIsLinux: false);
        var s = sampler.Sample();
        Assert.Null(s.CpuPct);
        Assert.Null(s.RamUsedBytes);
        Assert.Null(s.RamTotalBytes);
        Assert.Null(s.DiskFreeBytes);
        Assert.Null(s.DiskTotalBytes);
        Assert.Null(s.DiskPath);
        Assert.Null(s.LoadAvg);
        Assert.Null(s.SwapUsedBytes);
        Assert.Null(s.SwapTotalBytes);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
        => new(dataDir ?? TestTempDir.Create("hostmetrics"),
            stat ?? (() => null),
            () => mem,
            () => load,
            osIsLinux: true);
}

/// <summary>A real sampler tick on this Linux box (task 08 AC): default /proc + DriveInfo plumbing produces values in
/// plausible ranges rather than fixture math — cpu within [0,100], ramUsed ≤ ramTotal, disk free &lt; total.</summary>
public class HostMetricsRealBoxTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

/// <summary>Raw read-back of every host_samples row (oldest → newest) straight from the database file — the test-side
/// inspection seam now that the store exposes only aggregated <see cref="HostSampleStore.Buckets"/> and
/// <see cref="HostSampleStore.Latest"/> (plan #6 removed the raw-window Recent query).</summary>
internal static class HostSampleRows
{
    public static IReadOnlyList<HostSampleStore.Sample> All(string dbPath)
    {
        var result = new List<HostSampleStore.Sample>();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ts_utc, cpu_pct, ram_used, ram_total, disk_free, disk_total, swap_used, swap_total FROM host_samples ORDER BY ts_utc ASC;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new HostSampleStore.Sample(
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)).UtcDateTime,
                reader.IsDBNull(1) ? null : reader.GetDouble(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetInt64(5),
                reader.IsDBNull(6) ? null : reader.GetInt64(6),
                reader.IsDBNull(7) ? null : reader.GetInt64(7)));
        }

        return result;
    }
}

/// <summary><see cref="HostSampleStore"/> (task 08 + plan #6): the exactly-7-days prune boundary under an injected
/// clock, NULL round-trips, reopen persistence, coexistence with SqliteLogStore + MetricsStore on one idnet.db — same
/// file discipline as their own tests — plus per-minute Buckets and Latest.</summary>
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Prune_Boundary_Is_Exactly_Seven_Days_And_Reopen_Keeps_Fresh_Rows()
    {
        var path = Path.Combine(_dir, "idnet.db");
        var store = new HostSampleStore(path, clock: () => FrozenNow);
        store.Insert(Row(FrozenNow.AddDays(-7)));           // exactly at the boundary → survives (strictly older is pruned)
        store.Insert(Row(FrozenNow.AddDays(-7).AddMilliseconds(-1))); // one ms past it → goes
        store.Insert(Row(FrozenNow.AddDays(-6).AddHours(-23)));       // comfortably fresh
        store.Insert(Row(FrozenNow));                                // this very tick

        Assert.Equal(1, store.Prune(TimeSpan.FromDays(7)));
        Assert.Equal(3, HostSampleRows.All(path).Count);

        // Reopen with a real wall clock near FrozenNow's era irrelevant — read back through an equal-clock instance.
        var reopened = new HostSampleStore(path, clock: () => FrozenNow);
        Assert.NotNull(reopened.Latest());
        var kept = HostSampleRows.All(path);
        Assert.Equal(3, kept.Count); // schema re-creation on open is IF-NOT-EXISTS idempotent and data survived
        Assert.Equal(new[] { FrozenNow.AddDays(-7), FrozenNow.AddDays(-6).AddHours(-23), FrozenNow }, kept.Select(r => r.TimestampUtc).ToArray());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Null_Metric_Columns_Round_Trip_As_Nulls()
    {
        var store = OpenStore();
        store.Insert(new HostSampleStore.Sample(FrozenNow, null, null, null, null, null));
        store.Insert(new HostSampleStore.Sample(FrozenNow.AddSeconds(1), 42.5, null, 99, null, 88));

        var rows = HostSampleRows.All(Path.Combine(_dir, "idnet.db"));
        Assert.Equal(2, rows.Count);
        Assert.Null(rows[0].CpuPct);
        Assert.Null(rows[0].RamUsedBytes);
        Assert.Equal(42.5, rows[1].CpuPct!.Value, precision: 9);
        Assert.Null(rows[1].RamUsedBytes);
        Assert.Equal(99L, rows[1].RamTotalBytes);
        Assert.Null(rows[1].DiskFreeBytes);
        Assert.Equal(88L, rows[1].DiskTotalBytes);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
        Assert.Single(HostSampleRows.All(path));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Buckets_Group_Two_Minutes_With_Avg_Max_Cpu_And_Avg_Ram_Oldest_To_Newest()
    {
        var store = OpenStore();
        var m1 = FrozenNow.AddMinutes(-2); // 11:58:00, minute-aligned
        var m2 = FrozenNow.AddMinutes(-1); // 11:59:00
        store.Insert(new HostSampleStore.Sample(m2.AddSeconds(10), 50, 3000, 8000, null, null)); // inserted out of order on purpose
        store.Insert(new HostSampleStore.Sample(m1.AddSeconds(5), 10, 1000, 8000, null, null));
        store.Insert(new HostSampleStore.Sample(m1.AddSeconds(35), 30, 2000, 8000, null, null));
        store.Insert(new HostSampleStore.Sample(m2.AddSeconds(55), 70, 5000, 8000, null, null));

        var buckets = store.Buckets(m1, TimeSpan.FromMinutes(1));

        Assert.Equal(2, buckets.Count);
        Assert.Equal(m1, buckets[0].StartUtc);
        Assert.Equal(DateTimeKind.Utc, buckets[0].StartUtc.Kind);
        Assert.Equal(20.0, buckets[0].CpuAvgPct!.Value, precision: 9);
        Assert.Equal(30.0, buckets[0].CpuMaxPct!.Value, precision: 9);
        Assert.Equal(1500.0, buckets[0].RamUsedAvgBytes!.Value, precision: 9);
        Assert.Equal(m2, buckets[1].StartUtc);
        Assert.Equal(60.0, buckets[1].CpuAvgPct!.Value, precision: 9);
        Assert.Equal(70.0, buckets[1].CpuMaxPct!.Value, precision: 9);
        Assert.Equal(4000.0, buckets[1].RamUsedAvgBytes!.Value, precision: 9);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Buckets_All_Null_Cpu_Rows_Yield_Null_Avg_And_Max_Not_Zero()
    {
        var store = OpenStore();
        var minute = FrozenNow.AddMinutes(-1);
        store.Insert(new HostSampleStore.Sample(minute.AddSeconds(5), null, 1000, 8000, null, null));
        store.Insert(new HostSampleStore.Sample(minute.AddSeconds(10), null, 3000, 8000, null, null));

        var bucket = Assert.Single(store.Buckets(minute, TimeSpan.FromMinutes(1)));

        Assert.Null(bucket.CpuAvgPct);
        Assert.Null(bucket.CpuMaxPct);
        Assert.Equal(2000.0, bucket.RamUsedAvgBytes!.Value, precision: 9);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Buckets_Floor_Mid_Minute_From_To_The_Minute_Start()
    {
        var store = OpenStore();
        var minute = FrozenNow.AddMinutes(-1); // 11:59:00
        store.Insert(Row(minute.AddSeconds(-1), cpuPct: 99)); // 11:58:59 — previous minute → excluded
        store.Insert(Row(minute.AddSeconds(5), cpuPct: 10));  // 11:59:05 — before fromUtc but same minute → included
        store.Insert(Row(minute.AddSeconds(50), cpuPct: 30)); // 11:59:50 — after fromUtc → included

        var bucket = Assert.Single(store.Buckets(minute.AddSeconds(30), TimeSpan.FromMinutes(1)));

        Assert.Equal(minute, bucket.StartUtc);
        Assert.Equal(20.0, bucket.CpuAvgPct!.Value, precision: 9);
        Assert.Equal(30.0, bucket.CpuMaxPct!.Value, precision: 9);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Latest_Returns_Newest_Row_And_Null_On_Empty_Table()
    {
        var store = OpenStore();
        Assert.Null(store.Latest());

        store.Insert(new HostSampleStore.Sample(FrozenNow.AddSeconds(-10), 10, 100, 200, 300, 400));
        store.Insert(new HostSampleStore.Sample(FrozenNow, 42.5, 1000, 2000, null, 4000)); // newest
        store.Insert(new HostSampleStore.Sample(FrozenNow.AddSeconds(-5), 20, 500, 600, 700, 800)); // inserted last, older

        var latest = store.Latest();

        Assert.NotNull(latest);
        Assert.Equal(new HostSampleStore.Sample(FrozenNow, 42.5, 1000, 2000, null, 4000), latest.Value);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Insert_And_Latest_Round_Trip_Swap_Values_And_Nulls()
    {
        var store = OpenStore();
        var path = Path.Combine(_dir, "idnet.db");

        store.Insert(new HostSampleStore.Sample(FrozenNow.AddSeconds(-1), 10, 100, 200, 300, 400, 1024, 4096));
        Assert.Equal(new HostSampleStore.Sample(FrozenNow.AddSeconds(-1), 10, 100, 200, 300, 400, 1024, 4096), store.Latest());

        store.Insert(new HostSampleStore.Sample(FrozenNow, 20, 100, 200, 300, 400, null, null)); // unreadable swap → NULLs
        var latest = store.Latest();
        Assert.NotNull(latest);
        Assert.Null(latest.Value.SwapUsedBytes);
        Assert.Null(latest.Value.SwapTotalBytes);

        var rows = HostSampleRows.All(path);
        Assert.Equal(1024L, rows[0].SwapUsedBytes);
        Assert.Equal(4096L, rows[0].SwapTotalBytes);
        Assert.Null(rows[1].SwapUsedBytes);
        Assert.Null(rows[1].SwapTotalBytes);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Buckets_Average_Swap_Used_Over_Non_Null_Rows_And_Null_When_All_Swap_Rows_Are_Null()
    {
        var store = OpenStore();
        var m1 = FrozenNow.AddMinutes(-2); // 11:58:00
        var m2 = FrozenNow.AddMinutes(-1); // 11:59:00
        store.Insert(new HostSampleStore.Sample(m1.AddSeconds(5), 10, 1000, 8000, null, null, 1000, 4000));
        store.Insert(new HostSampleStore.Sample(m1.AddSeconds(10), 10, 1000, 8000, null, null, null, null)); // ignored by AVG
        store.Insert(new HostSampleStore.Sample(m1.AddSeconds(15), 10, 1000, 8000, null, null, 3000, 4000));
        store.Insert(new HostSampleStore.Sample(m2.AddSeconds(5), 10, 1000, 8000, null, null, null, null));
        store.Insert(new HostSampleStore.Sample(m2.AddSeconds(10), 10, 1000, 8000, null, null, null, null));

        var buckets = store.Buckets(m1, TimeSpan.FromMinutes(1));

        Assert.Equal(2, buckets.Count);
        Assert.Equal(2000.0, buckets[0].SwapUsedAvgBytes!.Value, precision: 9);
        Assert.Null(buckets[1].SwapUsedAvgBytes); // all-NULL swap bucket → null, not a fabricated zero
        Assert.Equal(1000.0, buckets[1].RamUsedAvgBytes!.Value, precision: 9);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Open_Drops_And_Recreates_An_Old_Schema_Table_Without_Swap_Columns()
    {
        var path = Path.Combine(_dir, "idnet.db");
        ExecuteRaw(path, """
            CREATE TABLE host_samples (
                ts_utc    INTEGER NOT NULL,
                cpu_pct   REAL    NULL,
                ram_used  INTEGER NULL,
                ram_total INTEGER NULL,
                disk_free INTEGER NULL,
                disk_total INTEGER NULL
            );
            CREATE INDEX host_samples_ts ON host_samples(ts_utc);
            INSERT INTO host_samples (ts_utc, cpu_pct, ram_used, ram_total, disk_free, disk_total) VALUES (1, 5, 1, 2, 3, 4);
            """);
        Assert.DoesNotContain("swap_used", ColumnNames(path)); // precondition: genuinely the old schema
        Assert.Equal(1L, RowCount(path)); // counted raw: HostSampleRows.All reads the swap columns this table lacks

        _ = OpenStore();

        var columns = ColumnNames(path);
        Assert.Contains("swap_used", columns);
        Assert.Contains("swap_total", columns);
        Assert.Empty(HostSampleRows.All(path)); // old row went with the dropped table
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Fresh_Db_Gets_Swap_Columns_And_Reopening_A_Current_Db_Keeps_Its_Rows()
    {
        var path = Path.Combine(_dir, "idnet.db");
        var store = OpenStore();
        var columns = ColumnNames(path);
        Assert.Contains("swap_used", columns);
        Assert.Contains("swap_total", columns);
        store.Insert(Row(FrozenNow, cpuPct: 7));

        _ = OpenStore(); // second open on an already-current schema: no drop

        Assert.Equal(FrozenNow, Assert.Single(HostSampleRows.All(path)).TimestampUtc);
    }

    private static void ExecuteRaw(string dbPath, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long RowCount(string dbPath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM host_samples;";
        return (long)command.ExecuteScalar()!;
    }

    private static List<string> ColumnNames(string dbPath)
    {
        var result = new List<string>();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info('host_samples');";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    private static HostSampleStore.Sample Row(DateTime tsUtc, double? cpuPct = null) => new(tsUtc, cpuPct, 1, 2, 3, 4);
}

/// <summary><see cref="HostMetricsReporter"/> (task 08): a tick maps sampler → clock-stamped store row and prunes the
/// retention window at most once per minute (plan #6); the default cadence is 5 s; the loop starts and stops with its
/// lifetime token; nothing throws through the tick.</summary>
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
        var sampler = new HostMetricsSampler(TestTempDir.Create("hostmetrics"), () => ticks.Count > 0 ? ticks.Dequeue() : null, () => null, () => null, osIsLinux: true);
        var tickNumber = 0; // advancing injected clock so the two rows cannot tie on ts_utc
        var reporter = new HostMetricsReporter("unused-dir", store, clock: () => FrozenNow.AddMinutes(++tickNumber), sampler: sampler);

        reporter.Tick(); // seeds CPU baseline; row lands with the injected clock's stamp
        reporter.Tick();

        var rows = HostSampleRows.All(path);
        Assert.Equal(2, rows.Count);                    // both fresh ticks… (the -8 d seed was pruned on the first tick)
        Assert.Equal(FrozenNow.AddMinutes(1), rows[0].TimestampUtc); // oldest → newest, stamped by the reporter clock
        Assert.Equal(FrozenNow.AddMinutes(2), rows[1].TimestampUtc);
        Assert.Null(rows[0].CpuPct);                    // first tick has no delta yet
        Assert.Equal(25.0, rows[1].CpuPct!.Value, precision: 9);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tick_Persists_Swap_Used_And_Total_From_The_Meminfo_Fixture()
    {
        var path = Path.Combine(_dir, "idnet.db");
        var store = new HostSampleStore(path, clock: () => FrozenNow);
        const string mem = "MemTotal:   16384256 kB\nMemAvailable: 8192128 kB\nSwapTotal:   4194300 kB\nSwapFree:    3145724 kB\n";
        var sampler = new HostMetricsSampler(TestTempDir.Create("hostmetrics"), () => null, () => mem, () => null, osIsLinux: true);
        var reporter = new HostMetricsReporter("unused-dir", store, clock: () => FrozenNow, sampler: sampler);

        reporter.Tick();

        var row = Assert.Single(HostSampleRows.All(path));
        Assert.Equal(4194300L * 1024, row.SwapTotalBytes);
        Assert.Equal((4194300L - 3145724L) * 1024, row.SwapUsedBytes);
        Assert.Equal(16384256L * 1024, row.RamTotalBytes); // swap rides alongside RAM, not instead of it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Default_Cadence_Is_Five_Seconds_With_Minute_Prune_Throttle_And_Seven_Day_Retention()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), HostMetricsReporter.DefaultCadence);
        Assert.Equal(TimeSpan.FromSeconds(60), HostMetricsReporter.PruneInterval);
        Assert.Equal(TimeSpan.FromDays(7), HostMetricsReporter.Retention);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Prune_Runs_On_First_Tick_Then_Only_Once_Sixty_Seconds_Have_Passed()
    {
        // Store clock is frozen, so the retention cutoff stays FrozenNow − 7 d; the reporter clock alone drives the
        // throttle. A stale row re-seeded before each tick shows whether that tick pruned.
        var path = Path.Combine(_dir, "idnet.db");
        var store = new HostSampleStore(path, clock: () => FrozenNow);
        var sampler = new HostMetricsSampler(TestTempDir.Create("hostmetrics"), () => null, () => null, () => null, osIsLinux: true);
        var now = FrozenNow;
        var reporter = new HostMetricsReporter("unused-dir", store, clock: () => now, sampler: sampler);
        var seed = 0;

        bool TickPruned(TimeSpan offset)
        {
            store.Insert(new HostSampleStore.Sample(FrozenNow.AddDays(-8).AddSeconds(++seed), 99, null, null, null, null));
            now = FrozenNow + offset;
            reporter.Tick();
            return !HostSampleRows.All(path).Any(r => r.TimestampUtc < FrozenNow.AddDays(-7));
        }

        Assert.True(TickPruned(TimeSpan.Zero), "the very first tick prunes");
        Assert.False(TickPruned(TimeSpan.FromSeconds(5)), "5 s after the last prune: throttled");
        Assert.False(TickPruned(TimeSpan.FromSeconds(55)), "55 s after: still throttled");
        Assert.False(TickPruned(TimeSpan.FromSeconds(59.999)), "just under 60 s: still throttled");
        Assert.True(TickPruned(TimeSpan.FromSeconds(60)), "exactly 60 s after the last prune: prunes again");
        Assert.False(TickPruned(TimeSpan.FromSeconds(65)), "throttle restarts from the latest prune");
        Assert.True(TickPruned(TimeSpan.FromSeconds(125)), ">= 60 s after the latest prune: prunes again");

        Assert.Equal(7, HostSampleRows.All(path).Count(r => r.TimestampUtc >= FrozenNow.AddDays(-1))); // every tick still inserted its own fresh row
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tick_With_All_Null_Sample_Still_Lands_As_A_Heartbeat_Row_And_Never_Throws()
    {
        var path = Path.Combine(_dir, "idnet.db");
        var store = new HostSampleStore(path, clock: () => FrozenNow);
        var boom = new Func<string?>(() => throw new IOException("proc gone"));
        var sampler = new HostMetricsSampler(TestTempDir.Create("hostmetrics"), boom, boom, boom, osIsLinux: true);
        var warnings = new List<string>();
        var reporter = new HostMetricsReporter("unused-dir", store, warn: warnings.Add, clock: () => FrozenNow, sampler: sampler);

        reporter.Tick(); // all sources unreadable → all-null row, zero warnings (sampling itself cannot fail)

        var row = Assert.Single(HostSampleRows.All(path));
        Assert.Null(row.CpuPct);
        Assert.Empty(warnings);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Start_Runs_On_Cadence_And_Stops_With_The_Lifetime_Token()
    {
        var path = Path.Combine(_dir, "idnet.db");
        var store = new HostSampleStore(path, clock: () => FrozenNow);
        var reporter = new HostMetricsReporter(TestTempDir.Create("hostmetrics"), store, cadence: TimeSpan.FromMilliseconds(40), clock: () => FrozenNow);

        using var cts = new CancellationTokenSource();
        var loop = reporter.Start(cts.Token);
        // Issue #628: wait for the second row to land instead of assuming 150 ms of wall time fits ≥2 ticks — a
        // full-suite run's thread-pool contention lagged the cadence loop's continuations once (observed: one row
        // in 150 ms at a 40 ms cadence). The wait exits the moment two rows land (the idle path is if anything
        // faster than the old fixed delay); the budget only bounds how long a broken cadence takes to surface.
        await Wait.UntilAsync(() => HostSampleRows.All(path).Count >= 2, TimingBudget.Beat(500), cts.Token);
        cts.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(5)); // prompt exit, no swallowed cancellation

        Assert.InRange(HostSampleRows.All(path).Count, 2, int.MaxValue); // several cadence ticks landed
    }
}
