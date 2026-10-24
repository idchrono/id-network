using IdNet.Core.Logging;
using IdNet.Server.Logging;

namespace IdNet.Tests;

/// <summary>The server file-logging helper (plan file-logging-incident-analysis task 03): Info/Warn/Error mirror to stdout EXACTLY the
/// message text a raw Console.WriteLine would have written — no prefix ever leaks, journald output unchanged — while entries land in the
/// live ring AND the shared Serilog daily file log (`server-YYYYMMDD.log` under `<data>/logs`) whose lines round-trip through LogEntry's
/// parser with their levels. Before Initialize and after Shutdown there is no sink: mirror + ring only, never a write to any directory.
/// One class on purpose: it mutates the process-wide ServerLog state AND swaps Console.Out briefly (captured text filtered by GUID
/// markers against foreign output), so its tests run serialized; every test resets before and after via ctor/Dispose.</summary>
[Collection("server-log")] // ServerLog is a process-wide static — LogsWebApiTests drives the same ring/sink through HTTP, so both classes share this collection instead of racing it under xunit's class-parallel default.
public class ServerLogTests : IDisposable
{
    public ServerLogTests() => ServerLog.ResetForTests(); // clean ring/sink even if a previous test died mid-swap.

    public void Dispose() => ServerLog.ResetForTests();   // never leave an attached sink or buffered lines behind for other suites.

    [Fact]
    public void Info_Warn_Error_Mirror_Identical_Text_To_Stdout_And_Round_Trip_Through_The_Day_File()
    {
        var root = TempRoot("file");
        ServerLog.Initialize(root); // production layout: the sink lives at <root>/logs.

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

        ServerLog.Shutdown(); // flush-and-stop so everything enqueued is on disk when we read below — the ring stays intact for the merge-parity check.

        try
        {
            var path = Path.Combine(root, "logs", $"server-{DateTime.UtcNow:yyyyMMdd}.log"); // the core sink's UTC-day naming under our prefix.
            Assert.True(File.Exists(path), $"expected day file {path} after initialize + flush");
            var entries = ParsedLines(path).Where(e => e.Message.Contains(mark, StringComparison.Ordinal)).ToList();

            Assert.Equal(3, entries.Count); // exactly the three lines — no mirror/file duplication, every line parseable (no corrupt output).
            for (var i = 0; i < msgs.Length; i++)
            {
                var expectedLevel = i switch { 1 => LogLevel.Warn, 2 => LogLevel.Error, _ => LogLevel.Info };
                Assert.Equal(msgs[i], entries[i].Message);              // chronological order preserved into the file…
                Assert.Equal(expectedLevel, entries[i].Level);          // …with levels round-tripping through LogEntry.TryParse.
                Assert.Equal(DateTimeKind.Utc, entries[i].TimestampUtc.Kind);
            }

            var ring = ServerLog.Recent().Where(e => e.Message.Contains(mark, StringComparison.Ordinal)).ToList();
            Assert.Equal(entries.Select(e => e.Render()), ring.Select(e => e.Render())); // buffer and file hold the identical structured lines task 04 dedupes on.
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Recent_Keeps_A_Bounded_Ring_Oldest_First_For_Task04_Merging()
    {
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

    [Fact]
    public void Before_Initialize_And_After_Shutdown_No_File_Is_Written_But_Mirror_And_Ring_Work()
    {
        var mark = Guid.NewGuid().ToString("N")[..8];
        Assert.Null(ServerLog.LogDirectory); // uninitialized: task 04 has nothing to read yet.

        ServerLog.Info($"pre-init-{mark}"); // Program's CLI/error paths run here — mirror + ring only, no data dir exists yet.
        Assert.Contains(ServerLog.Recent(), e => e.Message == $"pre-init-{mark}" && e.Level == LogLevel.Info); // buffered with its level even without a sink (stdout mirroring is proven by the levels test).

        var root = TempRoot("nofile");
        ServerLog.Initialize(root); // Initialize is itself the test seam: any directory works (Program passes <data>).
        Assert.Equal(Path.GetFullPath(Path.Combine(root, "logs")), ServerLog.LogDirectory); // task 04's query dir; files are server-YYYYMMDD.log under it.

        var path = Path.Combine(root, "logs", $"server-{DateTime.UtcNow:yyyyMMdd}.log");
        try
        {
            Assert.False(File.Exists(path));      // attach alone opens nothing — day files open on first append.
            ServerLog.Info($"attached-{mark}");    // buffered through the sink's channel…

            ServerLog.Shutdown();                  // …flush-and-stop is the sync point: everything enqueued is on disk when it returns.
            var lines = ParsedLines(path);         // (tail-while-open is FileShare behavior, covered by task 01's own suite.)
            Assert.Contains(lines, e => e.Message == $"attached-{mark}" && e.Level == LogLevel.Info); // level round-trips through LogEntry.TryParse.
            Assert.DoesNotContain(lines, e => e.Message == $"pre-init-{mark}"); // buffer-only: never reached a file.

            ServerLog.Info($"after-shutdown-{mark}"); // detached again → mirror + ring only…

            Assert.DoesNotContain(ParsedLines(path), e => e.Message == $"after-shutdown-{mark}"); // the closed sink wrote nothing more,
            Assert.Contains(ServerLog.Recent(), e => e.Message == $"after-shutdown-{mark}");      // but the live line is still in the ring for /api/logs.
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Console_Minimum_Info_Keeps_Debug_Off_Stdout_But_In_Ring_And_File_At_The_Default_Level()
    {
        Assert.Equal(LogLevel.Debug, ServerLog.MinimumLevel); // default while stabilizing: everything is kept.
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
            Assert.Equal([$"inf-{mark}"], mirrored); // journald never sees debug (console minimum = max(info, debug) = info)…

            Assert.Contains(ServerLog.Recent(), e => e.Message == $"dbg-{mark}" && e.Level == LogLevel.Debug); // …the ring does…
            var path = Path.Combine(root, "logs", $"server-{DateTime.UtcNow:yyyyMMdd}.log");
            Assert.Contains(ParsedLines(path), e => e.Message == $"dbg-{mark}" && e.Level == LogLevel.Debug);  // …and so does the file.
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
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

            var path = Path.Combine(root, "logs", $"server-{DateTime.UtcNow:yyyyMMdd}.log");
            var file = ParsedLines(path).Where(e => e.Message.Contains(mark, StringComparison.Ordinal)).Select(e => e.Message).ToList();
            Assert.Equal([$"lv-warn-{mark}", $"lv-error-{mark}"], file); // …and not written.

            var mirrored = capture.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.Contains(mark, StringComparison.Ordinal)).ToList();
            Assert.Equal([$"lv-warn-{mark}", $"lv-error-{mark}"], mirrored); // console minimum = max(info, warn): no info on journald either.
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Size_Cap_Keeps_The_Ring_Filling_After_The_Day_File_Is_Full()
    {
        var root = TempRoot("cap");
        ServerLog.Initialize(root, sizeCapBytes: 2_000);

        var mark = Guid.NewGuid().ToString("N")[..8];
        var originalOut = Console.Out;
        try
        {
            Console.SetOut(TextWriter.Null);
            for (var i = 0; i < 200; i++)
            {
                ServerLog.Debug($"cap-{mark}-{i:D3}");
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

            var path = Path.Combine(root, "logs", $"server-{DateTime.UtcNow:yyyyMMdd}.log");
            var file = ParsedLines(path);
            Assert.InRange(file.Count(e => e.Message.Contains(mark, StringComparison.Ordinal)), 1, 199); // …the file only up to the cap…
            Assert.Single(file, e => e.Level == LogLevel.Warn && e.Message.StartsWith("log writer: daily size cap of 2000 bytes reached", StringComparison.Ordinal));
            Assert.InRange(new FileInfo(path).Length, 2_000, 2_300); // …± one line plus the marker.
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static int MaxEntries => ServerLog.MaxEntries; // read through the seam so retuning the cap never silently breaks this test.

    private static string TempRoot(string tag) => Path.Combine(Path.GetTempPath(), $"idnet-serverlog-{tag}-{Guid.NewGuid():N}");

    private static List<LogEntry> ParsedLines(string path)
    {
        var lines = new List<LogEntry>();
        foreach (var line in File.ReadAllLines(path))
        {
            if (LogEntry.TryParse(line, out var entry) && entry is not null) // corrupt/foreign lines skipped exactly like the query reader does.
            {
                lines.Add(entry);
            }
        }

        return lines;
    }
}
