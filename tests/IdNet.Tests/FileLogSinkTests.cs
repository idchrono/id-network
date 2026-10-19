using System.Diagnostics;
using IdNet.Core.Logging;

namespace IdNet.Tests;

/// <summary>The shared file-log core (<see cref="FileLogSink"/>, <see cref="LogEntry"/>): canonical line format round-trips, the writer
/// rotates at UTC midnight via a fake clock, retention prunes expired day files, and neither channel overflow nor persistent IO failure can
/// block or throw into Enqueue — drops are counted instead. Tests use the internal sink seam (fake clock, small capacity, deferred start)
/// so every assertion is deterministic.</summary>
public class FileLogSinkTests : IDisposable
{
    private static readonly DateTime BaseUtc = new(2026, 10, 19, 8, 0, 0, DateTimeKind.Utc);

    private readonly string _dir;

    public FileLogSinkTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "idnet-log-sink-" + Guid.NewGuid().ToString("N"));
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
            // Best-effort temp cleanup; a locked leftover file is not a test failure.
        }
    }

    [Fact]
    public void Render_Produces_Canonical_Format()
    {
        var entry = new LogEntry(new DateTime(2026, 10, 19, 12, 33, 5, 123, DateTimeKind.Utc), LogLevel.Warn, "message");

        Assert.Equal("[2026-10-19T12:33:05.123Z] [warn] message", entry.Render());
    }

    [Fact]
    public void Render_Parse_RoundTrips_Every_Level_And_Empty_Message()
    {
        foreach (var level in new[] { LogLevel.Info, LogLevel.Warn, LogLevel.Error })
        {
            var original = new LogEntry(new DateTime(2026, 10, 19, 12, 33, 5, 7, DateTimeKind.Utc), level, "handshake timeout [peer]");

            Assert.True(LogEntry.TryParse(original.Render(), out var parsed));
            Assert.Equal(original, parsed); // record equality: timestamp + level + message all survive.
        }

        // Empty messages round-trip too (the canonical line keeps its trailing space).
        var empty = new LogEntry(BaseUtc, LogLevel.Info, "");
        Assert.True(LogEntry.TryParse(empty.Render(), out var parsedEmpty));
        Assert.Equal("", parsedEmpty!.Message);
    }

    [Fact]
    public void Parse_Rejects_Corrupt_Lines()
    {
        string[] garbage =
        [
            "",
            "not a line",
            "[2026-10-19 12:33:05.123Z] [warn] wrong separator between date and time", // no 'T'
            "[yyyy-MM-ddTHH:mm:ss.fffZ] [info] literal placeholder timestamp",
            "[2026-10-19T12:33:05.123Z][warn] missing space after first bracket group",
            "[2026-10-19T12:33:05.123Z] [debug] unknown level token",
            "prefix noise [2026-10-19T12:33:05.123Z] [info] leading garbage",
        ];

        foreach (var line in garbage)
        {
            Assert.False(LogEntry.TryParse(line, out var entry)); // and no half-parsed leak either...
            Assert.Null(entry);
        }
    }

    [Fact]
    public void Writer_Rotates_At_Midnight_Utc_Into_New_Dated_File()
    {
        var now = BaseUtc;
        var sink = new FileLogSink(_dir, "t", () => now); // internal seam: fake clock, loop not started yet.

        try
        {
            sink.Start();
            sink.Enqueue(new LogEntry(now, LogLevel.Info, "before midnight"));
            now = BaseUtc.Date.AddDays(1).AddSeconds(5);
            sink.Enqueue(new LogEntry(now, LogLevel.Warn, "after rollover")); // entry's own UTC date drives the rotation.

            sink.Dispose(); // flush-and-stop drains both entries through the writer task.
        }
        finally
        {
            sink.Dispose();
        }

        var dayOne = File.ReadAllText(Path.Combine(_dir, "t-20261019.log"));
        var dayTwo = File.ReadAllText(Path.Combine(_dir, "t-20261020.log"));
        Assert.Equal("[2026-10-19T08:00:00.000Z] [info] before midnight", dayOne.TrimEnd('\r', '\n'));
        Assert.Equal("[2026-10-20T00:00:05.000Z] [warn] after rollover", dayTwo.TrimEnd('\r', '\n'));
    }

    [Fact]
    public void Prune_Removes_Eight_Day_Old_File_And_Keeps_Seven_And_Six()
    {
        WriteDayFile("t-20261013.log", "six days old");   // inside retention → kept.
        WriteDayFile("t-20261012.log", "seven days old"); // exactly seven days back — "older than 7" is strict, so it stays too.

        var stale = Path.Combine(_dir, "t-20261011.log"); // eight days old → gone.
        File.WriteAllText(stale, "[2026-10-11T00:00:00.000Z] [info] ancient\n");

        var sink = new FileLogSink(_dir, "t", () => BaseUtc); // startup prune runs when the loop starts...
        try
        {
            sink.Start();
            sink.Enqueue(new LogEntry(BaseUtc, LogLevel.Info, "first line"));
            sink.Dispose(); // ...and Dispose waits for that to have happened.

            Assert.False(File.Exists(stale));
            Assert.True(File.Exists(Path.Combine(_dir, "t-20261013.log")));
            Assert.True(File.Exists(Path.Combine(_dir, "t-20261012.log")));
        }
        finally
        {
            sink.Dispose(); // idempotent; ensures the task is stopped even if an assert above throws.
        }
    }

    [Fact]
    public void Enqueue_Never_Blocks_And_Counts_Drops_When_Channel_Full()
    {
        var sink = new FileLogSink(_dir, "t", () => BaseUtc, capacity: 4); // not started — no consumer exists to drain.

        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < 10_000; i++)
        {
            sink.Enqueue(new LogEntry(BaseUtc, LogLevel.Info, $"line {i}")); // must return immediately once the bounded channel is full...
        }

        stopwatch.Stop();
        Assert.True(stopwatch.ElapsedMilliseconds < 5_000, $"Enqueue blocked: flooded 10k entries in {stopwatch.ElapsedMilliseconds} ms");
        Assert.Equal(9_996, sink.TotalDroppedLines); // exactly the overflow was discarded (the first four filled the channel).

        sink.Start();
        sink.Dispose(); // drain what survived into the file...

        var content = File.ReadAllText(Path.Combine(_dir, "t-20261019.log"));
        Assert.Contains("log writer: dropped 9996 line(s)…", content); // ...and announce them once on drain.
        Assert.Equal(9_996, sink.TotalDroppedLines);                    // cumulative counter unchanged by the marker itself.
    }

    [Fact]
    public void Persistent_Write_Failure_Never_Throws_And_Counts_Drops()
    {
        var blocked = Path.Combine(_dir, "blocked");
        Directory.CreateDirectory(blocked);

        // A directory squatting on the day-file path makes every open throw — a stand-in for disk/permission failure.
        Directory.CreateDirectory(Path.Combine(blocked, "t-20261019.log"));

        var sink = new FileLogSink(blocked, "t", () => BaseUtc);
        try
        {
            sink.Start();

            for (var i = 0; i < 50; i++)
            {
                sink.Enqueue(new LogEntry(BaseUtc, LogLevel.Error, $"unwritable {i}")); // must not throw...
            }

            sink.Dispose(); // ...and shutdown of the broken writer must not either.
        }
        finally
        {
            sink.Dispose();
        }

        Assert.Equal(50, sink.TotalDroppedLines); // every entry was consumed and counted as dropped on write failure.
    }

    [Fact]
    public void Enqueue_After_Dispose_Counts_As_Drop_Without_Throwing()
    {
        var sink = new FileLogSink(_dir, "t"); // production constructor: starts the writer immediately.
        sink.Dispose();

        for (var i = 0; i < 3; i++)
        {
            sink.Enqueue(new LogEntry(BaseUtc, LogLevel.Info, $"late {i}")); // completed channel: counted, never thrown...
        }

        Assert.Equal(3, sink.TotalDroppedLines);
    }

    private void WriteDayFile(string name, string message) =>
        File.WriteAllText(Path.Combine(_dir, name), new LogEntry(BaseUtc, LogLevel.Info, message).Render() + "\n");
}
