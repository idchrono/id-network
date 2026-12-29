using IdNet.Core.Logging;
using IdNet.Server.Logging;
using IdNet.Storage;

namespace IdNet.Tests;

/// <summary>The server logging helper (plan file-logging-incident-analysis task 03, SQLite cutover plan
/// sqlite-storage-and-server-dashboard task 05): Info/Warn/Error mirror to stdout EXACTLY the
/// message text a raw Console.WriteLine would have written — no prefix ever leaks, journald output unchanged — while entries land in the
/// live ring AND the shared SQLite store log (`<data>/idnet.db`) whose rows round-trip with their levels and create NO day files anymore.
/// Before Initialize and after Shutdown there is no writer: mirror + ring only, never a write to any directory. Spec #236 moved the
/// shipped default floor to warn, so fixtures that log at Info/Debug lower <c>ServerLog.MinimumLevel</c> themselves; one test pins the
/// warn default itself.
/// One class on purpose: it mutates the process-wide ServerLog state AND swaps Console.Out briefly (captured text filtered by GUID
/// markers against foreign output), so its tests run serialized; every test resets before and after via ctor/Dispose.</summary>
[Collection("server-log")] // ServerLog is a process-wide static — LogsWebApiTests drives the same ring/sink through HTTP, so both classes share this collection instead of racing it under xunit's class-parallel default.
public class ServerLogTests : IDisposable
{
    public ServerLogTests() => ServerLog.ResetForTests(); // clean ring/sink even if a previous test died mid-swap.

    public void Dispose() => ServerLog.ResetForTests();   // never leave an attached sink or buffered lines behind for other suites.

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Info_Warn_Error_Mirror_Identical_Text_To_Stdout_And_Round_Trip_Through_The_Store()
    {
        ServerLog.MinimumLevel = LogLevel.Debug; // spec #236 moved the default floor to warn — this fixture mirrors/round-trips Info too.
        var root = TempRoot("store");
        ServerLog.Initialize(root); // production layout: the store lives at <root>/idnet.db.

        var mark = Guid.NewGuid().ToString("N")[..8];
        var msgs = new[] { $"svr-info-{mark}", $"svr-warn-{mark}", $"svr-error-{mark}" };
        var capture = new StringWriter();
        var originalOut = Console.Out;
        try
        {
            Console.SetOut(capture); // AC: mirror captured via SetOut — proves every level, Error included (stderr sites merged here), goes through Console.Out.
            ServerLog.Info(msgs[0]);
            ServerLog.Warn(msgs[1]);
            ServerLog.Error(msgs[2]);
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        // Mirror: each message alone on its own line, byte-for-byte — no timestamp/level prefix reaches stdout (journald output unchanged).
        var mirrored = capture.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.Contains(mark, StringComparison.Ordinal)) // foreign lines from parallel suites cannot carry our marker.
            .ToList();
        Assert.Equal(msgs, mirrored);

        ServerLog.Shutdown(); // drain-and-stop so everything enqueued is persisted when we read below — the ring stays intact for the merge-parity check.

        try
        {
            Assert.Empty(Directory.GetFiles(root, "server-*.log", SearchOption.AllDirectories)); // task 05 cutover: this path never creates a day file.
            var entries = ServerLog.Store!.Query(contains: mark).ToList(); // Store stays readable after Shutdown (the old LogDirectory posture).

            Assert.Equal(3, entries.Count); // exactly the three lines — no mirror/store duplication, every row round-tripped.
            for (var i = 0; i < msgs.Length; i++)
            {
                var expectedLevel = i switch { 1 => LogLevel.Warn, 2 => LogLevel.Error, _ => LogLevel.Info };
                Assert.Equal(msgs[i], entries[i].Message);              // chronological order preserved into the store…
                Assert.Equal(expectedLevel, entries[i].Level);          // …with levels surviving the SQLite round-trip.
                Assert.Equal(DateTimeKind.Utc, entries[i].TimestampUtc.Kind);
            }

            var ring = ServerLog.Recent().Where(e => e.Message.Contains(mark, StringComparison.Ordinal)).ToList();
            Assert.Equal(entries.Select(e => e.Render()), ring.Select(e => e.Render())); // buffer and store hold the identical structured lines /api/logs dedupes on.
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Recent_Keeps_A_Bounded_Ring_Oldest_First_For_Task04_Merging()
    {
        ServerLog.MinimumLevel = LogLevel.Debug; // spec #236 moved the default floor to warn — this fixture fills the ring at Info.
        const int fill = 610; // > the ring cap: proves eviction keeps only the newest MaxEntries.
        var originalOut = Console.Out;
        try
        {
            Console.SetOut(TextWriter.Null); // keep the test output readable while filling — mirror path exercised by the other tests.
            for (var i = 0; i < fill; i++)
            {
                ServerLog.Info($"ring-{i:D4}");
            }
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        var recent = ServerLog.Recent(); // no sink attached: the ring records regardless.
        Assert.Equal(Math.Min(fill, MaxEntries), recent.Count);                                    // bounded…
        Assert.Equal($"ring-{Math.Max(0, fill - MaxEntries):D4}", recent[0].Message);               // …oldest surviving first…
        Assert.Equal($"ring-{fill - 1:D4}", recent[^1].Message);                                    // …newest last.

        var messages = recent.Select(e => e.Message).ToList();                                      // zero-padded seq ⇒ ordinal order == chronological;
        Assert.Equal(messages.OrderBy(x => x, StringComparer.Ordinal), messages);                   // guards the oldest-first contract task 04 merges against.
        Assert.All(recent, e => { Assert.Equal(LogLevel.Info, e.Level); Assert.Equal(DateTimeKind.Utc, e.TimestampUtc.Kind); }); // every entry a structured UTC line.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Before_Initialize_And_After_Shutdown_No_File_Is_Written_But_Mirror_And_Ring_Work()
    {
        ServerLog.MinimumLevel = LogLevel.Debug; // spec #236 moved the default floor to warn — this fixture buffers/persists Info lines.
        var mark = Guid.NewGuid().ToString("N")[..8];
        Assert.Null(ServerLog.Store); // uninitialized: /api/logs has nothing persisted to read yet.

        ServerLog.Info($"pre-init-{mark}"); // Program's CLI/error paths run here — mirror + ring only, no data dir exists yet.
        Assert.Contains(ServerLog.Recent(), e => e.Message == $"pre-init-{mark}" && e.Level == LogLevel.Info); // buffered with its level even without a writer (stdout mirroring is proven by the levels test).

        var root = TempRoot("nofile");
        try
        {
            Assert.False(Directory.Exists(root)); // nothing logged before Initialize created anything.
            ServerLog.Initialize(root); // Initialize is itself the test seam: any directory works (Program passes <data>).
            Assert.NotNull(ServerLog.Store);  // task 05's query handle; rows live in idnet.db under it.

            var dbPath = Path.Combine(root, "idnet.db");
            Assert.True(File.Exists(dbPath)); // unlike the lazy day file, the SQLite store opens (creating schema) at attach.

            ServerLog.Info($"attached-{mark}");   // buffered through the writer's channel…

            ServerLog.Shutdown();                  // …drain-and-stop is the sync point: everything enqueued is committed when it returns.
            var rows = ServerLog.Store!.Query();   // Store stays readable after Shutdown for /api/logs.
            Assert.Contains(rows, e => e.Message == $"attached-{mark}" && e.Level == LogLevel.Info); // level round-trips through the store.
            Assert.DoesNotContain(rows, e => e.Message == $"pre-init-{mark}"); // buffer-only: never reached persistence.
            Assert.Empty(Directory.GetFiles(root, "server-*.log", SearchOption.AllDirectories)); // and no day file was ever written.

            ServerLog.Info($"after-shutdown-{mark}"); // detached again → mirror + ring only…

            Assert.DoesNotContain(ServerLog.Store!.Query(), e => e.Message == $"after-shutdown-{mark}"); // the closed writer persisted nothing more,
            Assert.Contains(ServerLog.Recent(), e => e.Message == $"after-shutdown-{mark}");              // but the live line is still in the ring for /api/logs.
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Initialize_over_an_unopenable_store_degrades_to_ring_only_and_warns()
    {
        // Spec #411: a store that cannot open must never take the process down (systemd would restart into the same failure
        // forever) — Initialize is total: it leaves the pre-Initialize posture (no writer, Store null, mirror + ring) and
        // emits ONE Warn naming the file and the cause. Fails on f4a65376, where the SqliteLogStore ctor threw out of here.
        var root = TempRoot("unopenable");
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "idnet.db"), new string('x', 4096)); // non-zero non-SQLite bytes: SQLite answers "file is not a database" at the WAL pragma.

            var mark = Guid.NewGuid().ToString("N")[..8];
            var capture = new StringWriter();
            var originalOut = Console.Out;
            try
            {
                Console.SetOut(capture);
                ServerLog.Initialize(root); // must return without throwing — the whole point of this test.
                ServerLog.Warn($"after-degrade-{mark}"); // logging continues: a following Warn still reaches ring + stdout mirror.
            }
            finally
            {
                Console.SetOut(originalOut);
            }

            Assert.Null(ServerLog.Store); // pre-Initialize posture: /api/logs answers ring-only, never touching storage.

            var ring = ServerLog.Recent();
            var degraded = ring.Where(e => e.Message.Contains("idnet.db", StringComparison.Ordinal)).ToList();
            var warn = Assert.Single(degraded); // exactly one Warn — no crash, no retry storm.
            Assert.Equal(LogLevel.Warn, warn.Level);
            Assert.Contains("could not be opened", warn.Message, StringComparison.Ordinal);
            Assert.Contains("file is not a database", warn.Message, StringComparison.Ordinal); // the cause is named, not just swallowed.

            var mirrored = capture.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.Contains(mark, StringComparison.Ordinal)).ToList();
            Assert.Equal([$"after-degrade-{mark}"], mirrored); // the mirror keeps working after the degraded attach…
            Assert.Contains(ring, e => e.Message == $"after-degrade-{mark}" && e.Level == LogLevel.Warn); // …and so does the ring.
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Debug_And_Info_Stay_Out_Of_Stdout_Ring_And_Store_At_The_Warn_Default_Level()
    {
        // Spec #236 ships the server quiet: the default is warn, so the console minimum is max(info, warn) = warn AND debug/info
        // lines leave the ring and the store too — they come back only via --log-level / IDNET_LOG_LEVEL / settings (task 06).
        Assert.Equal(LogLevel.Warn, IdNetLogging.DefaultLevel);
        Assert.Equal(LogLevel.Warn, ServerLog.MinimumLevel); // a fresh ServerLog starts at that default (ResetForTests restores it).
        var root = TempRoot("console-min");
        ServerLog.Initialize(root);

        var mark = Guid.NewGuid().ToString("N")[..8];
        var capture = new StringWriter();
        var originalOut = Console.Out;
        try
        {
            Console.SetOut(capture);
            ServerLog.Debug($"dbg-{mark}");
            ServerLog.Info($"inf-{mark}");
            ServerLog.Warn($"wn-{mark}");
            ServerLog.Error($"err-{mark}");
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        ServerLog.Shutdown();
        try
        {
            var mirrored = capture.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.Contains(mark, StringComparison.Ordinal)).ToList();
            Assert.Equal([$"wn-{mark}", $"err-{mark}"], mirrored); // console minimum = max(info, warn) = warn: journald sees neither debug nor info…

            var ring = ServerLog.Recent().Where(e => e.Message.Contains(mark, StringComparison.Ordinal)).Select(e => e.Message).ToList();
            Assert.Equal([$"wn-{mark}", $"err-{mark}"], ring); // …at the default the ring keeps only warn and above…

            var stored = ServerLog.Store!.Query(contains: mark).Select(e => e.Message).ToList();
            Assert.Equal([$"wn-{mark}", $"err-{mark}"], stored); // …and so does the store: quiet by default, opt-in for detail.
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Level_Switch_At_Warn_Filters_Ring_File_And_The_Console_Mirror()
    {
        var root = TempRoot("level");
        ServerLog.MinimumLevel = LogLevel.Warn; // what `--log-level warn` / IDNET_LOG_LEVEL=warn sets before Initialize.
        ServerLog.Initialize(root);

        var mark = Guid.NewGuid().ToString("N")[..8];
        var capture = new StringWriter();
        var originalOut = Console.Out;
        try
        {
            Console.SetOut(capture);
            ServerLog.Debug($"lv-debug-{mark}");
            ServerLog.Info($"lv-info-{mark}");
            ServerLog.Warn($"lv-warn-{mark}");
            ServerLog.Error($"lv-error-{mark}");
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        ServerLog.Shutdown();
        try
        {
            var ring = ServerLog.Recent().Where(e => e.Message.Contains(mark, StringComparison.Ordinal)).Select(e => e.Message).ToList();
            Assert.Equal([$"lv-warn-{mark}", $"lv-error-{mark}"], ring); // below the switch: not buffered for the web ui…

            var stored = ServerLog.Store!.Query().Where(e => e.Message.Contains(mark, StringComparison.Ordinal)).Select(e => e.Message).ToList();
            Assert.Equal([$"lv-warn-{mark}", $"lv-error-{mark}"], stored); // …and not persisted.

            var mirrored = capture.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.Contains(mark, StringComparison.Ordinal)).ToList();
            Assert.Equal([$"lv-warn-{mark}", $"lv-error-{mark}"], mirrored); // console minimum = max(info, warn): no info on journald either.
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Info_Writes_Store_Rows_And_Creates_No_Day_File()
    {
        // Task 05 cutover AC: logging through ServerLog lands rows in <data>/idnet.db and NEVER produces a server-YYYYMMDD.log day file.
        ServerLog.MinimumLevel = LogLevel.Debug; // spec #236 moved the default floor to warn — this fixture writes an Info row.
        var root = TempRoot("dbonly");
        try
        {
            ServerLog.Initialize(root);
            var mark = Guid.NewGuid().ToString("N")[..8];
            ServerLog.Info($"sqlite-row-{mark}");
            ServerLog.Warn($"sqlite-row-warn-{mark}");
            ServerLog.Shutdown(); // drain: both lines are committed when it returns.

            Assert.True(File.Exists(Path.Combine(root, "idnet.db")));
            Assert.False(Directory.Exists(Path.Combine(root, "logs"))); // the old <data>/logs layout is not created on this path anymore…
            Assert.Empty(Directory.GetFiles(root, "server-*.log", SearchOption.AllDirectories)); // …and no day file appears anywhere under data.

            var rows = new SqliteLogStore(Path.Combine(root, "idnet.db")).Query(contains: mark); // own store instance proves durability through the file.
            Assert.Equal(2, rows.Count);                                                       // chronological…
            Assert.Equal($"sqlite-row-{mark}", rows[0].Message);
            Assert.Equal(LogLevel.Info, rows[0].Level);
            Assert.Equal($"sqlite-row-warn-{mark}", rows[1].Message);
            Assert.Equal(LogLevel.Warn, rows[1].Level);
            Assert.Equal(DateTimeKind.Utc, rows[0].TimestampUtc.Kind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Store_Backend_Keeps_Every_Line_Regardless_Of_Daily_Volume()
    {
        // Replaces the day-file size-cap test (task 05): SQLite has no per-day byte cap — retention prunes by age instead — so a debug
        // burst that would have capped a day file must land COMPLETELY while the ring keeps filling too.
        ServerLog.MinimumLevel = LogLevel.Debug; // spec #236 moved the default floor to warn — this fixture bursts at Debug.
        var root = TempRoot("volume");
        ServerLog.Initialize(root);

        var mark = Guid.NewGuid().ToString("N")[..8];
        var originalOut = Console.Out;
        try
        {
            Console.SetOut(TextWriter.Null);
            for (var i = 0; i < 200; i++)
            {
                ServerLog.Debug($"vol-{mark}-{i:D3}");
            }
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        ServerLog.Shutdown();
        try
        {
            var ring = ServerLog.Recent().Where(e => e.Message.Contains(mark, StringComparison.Ordinal)).ToList();
            Assert.Equal(200, ring.Count); // every line still reaches the live ring (/api/logs, UI)…

            var stored = ServerLog.Store!.Query(contains: mark);
            Assert.Equal(200, stored.Count); // …and all of it persists — no size-cap marker or kept-out lines on this backend.
            Assert.DoesNotContain(stored, e => e.Message.StartsWith("log writer: daily size cap", StringComparison.Ordinal));
            Assert.Empty(Directory.GetFiles(root, "server-*.log", SearchOption.AllDirectories)); // and nothing wrote a day file.
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static int MaxEntries => ServerLog.MaxEntries; // read through the seam so retuning the cap never silently breaks this test.

    private static string TempRoot(string tag) => Path.Combine(Path.GetTempPath(), $"idnet-serverlog-{tag}-{Guid.NewGuid():N}");
}
