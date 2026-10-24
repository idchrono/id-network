using System.Diagnostics;
using IdNet.Core.Logging;
using Serilog.Core;
using Serilog.Events;

namespace IdNet.Tests;

/// <summary>The shared file-log core on the Serilog engine (<see cref="IdNetLogging"/>, <see cref="DailyFileLog"/>, <see cref="UtcDailyFileSink"/>,
/// <see cref="CanonicalLogFormatter"/>, <see cref="LogEntry"/>): canonical line format round-trips, day files are named by the entry's UTC
/// date and rotate at UTC midnight, retention prunes expired day files, the async buffer never blocks a caller and announces its drops
/// with one marker, persistent IO failure is contained and counted, the level switch filters, and a day file the engine still holds
/// open reads back through <see cref="LogFileReader"/> (the Windows share-mode fix). Tests use the internal factory seam (fake clock,
/// writer-thread hook, small buffer) so every assertion is deterministic.</summary>
public class DailyFileLogTests : IDisposable
{
    private static readonly DateTime BaseUtc = new(2026, 10, 19, 8, 0, 0, DateTimeKind.Utc);

    private readonly string _dir;

    public DailyFileLogTests()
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
        foreach (var level in new[] { LogLevel.Debug, LogLevel.Info, LogLevel.Warn, LogLevel.Error })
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
    public void Debug_Renders_Lowest_Token_And_Parses_Back_Exactly()
    {
        const string line = "[2026-10-19T12:33:05.123Z] [debug] diag: probe [peer] ok";

        Assert.True(LogEntry.TryParse(line, out var parsed));
        Assert.Equal(LogLevel.Debug, parsed!.Level);
        Assert.Equal("diag: probe [peer] ok", parsed.Message);
        Assert.Equal(line, parsed.Render()); // exact byte round-trip: parse -> render reproduces the line.
        Assert.True(LogLevel.Debug < LogLevel.Info); // ordering: debug is below every existing level, so "at least info" floors exclude it.
        Assert.False(LogEntry.TryParse("[2026-10-19T12:33:05.123Z] [DEBUG] upper", out _)); // the on-disk token is lowercase only, like the others.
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
            "[2026-10-19T12:33:05.123Z] [trace] unknown level token",
            "prefix noise [2026-10-19T12:33:05.123Z] [info] leading garbage",
        ];

        foreach (var line in garbage)
        {
            Assert.False(LogEntry.TryParse(line, out var entry)); // and no half-parsed leak either...
            Assert.Null(entry);
        }
    }

    [Fact]
    public void Formatter_Renders_Exactly_LogEntry_Render_And_Never_Parses_Braces_As_Template_Holes()
    {
        var entry = new LogEntry(new DateTime(2026, 10, 19, 12, 33, 5, 123, DateTimeKind.Utc), LogLevel.Warn, "x {notAHole} [y] {0}");
        var output = new StringWriter();

        new CanonicalLogFormatter().Format(CanonicalLogFormatter.ToEvent(entry), output);

        Assert.Equal("[2026-10-19T12:33:05.123Z] [warn] x {notAHole} [y] {0}\n", output.ToString());
    }

    [Fact]
    public void Level_Mapping_Folds_Serilog_Levels_Onto_The_Four_Canonical_Ones_And_Round_Trips()
    {
        Assert.Equal(LogLevel.Debug, CanonicalLogFormatter.ToLogLevel(LogEventLevel.Verbose));
        Assert.Equal(LogLevel.Debug, CanonicalLogFormatter.ToLogLevel(LogEventLevel.Debug));
        Assert.Equal(LogLevel.Info, CanonicalLogFormatter.ToLogLevel(LogEventLevel.Information));
        Assert.Equal(LogLevel.Warn, CanonicalLogFormatter.ToLogLevel(LogEventLevel.Warning));
        Assert.Equal(LogLevel.Error, CanonicalLogFormatter.ToLogLevel(LogEventLevel.Error));
        Assert.Equal(LogLevel.Error, CanonicalLogFormatter.ToLogLevel(LogEventLevel.Fatal));

        foreach (var level in Enum.GetValues<LogLevel>())
        {
            Assert.Equal(level, CanonicalLogFormatter.ToLogLevel(CanonicalLogFormatter.ToSerilogLevel(level)));
        }
    }

    [Fact]
    public void Writer_Rotates_At_Midnight_Utc_Into_New_Dated_File()
    {
        var now = BaseUtc;
        var log = Create(() => now);

        log.Write(new LogEntry(now, LogLevel.Info, "before midnight"));
        now = BaseUtc.Date.AddDays(1).AddSeconds(5);
        log.Write(new LogEntry(now, LogLevel.Warn, "after rollover")); // entry's own UTC date drives the rotation.
        log.Dispose(); // flush + close drains both entries through the writer.

        var dayOne = File.ReadAllText(Path.Combine(_dir, "t-20261019.log"));
        var dayTwo = File.ReadAllText(Path.Combine(_dir, "t-20261020.log"));
        Assert.Equal("[2026-10-19T08:00:00.000Z] [info] before midnight\n", dayOne);
        Assert.Equal("[2026-10-20T00:00:05.000Z] [warn] after rollover\n", dayTwo);
        Assert.Equal(2, Directory.GetFiles(_dir).Length); // no `_NNN` sequence files, nothing else.
    }

    [Fact]
    public void Day_File_Follows_The_Entry_Utc_Date_Not_The_Host_Local_Date()
    {
        // 23:30Z given as a +03:00 local instant (02:30 next day locally) still belongs to the 19th; 00:00Z given as -05:00 to the 20th.
        var lateUtc = new DateTimeOffset(2026, 10, 20, 2, 30, 0, TimeSpan.FromHours(3)).UtcDateTime;
        var midnightUtc = new DateTimeOffset(2026, 10, 19, 19, 0, 0, TimeSpan.FromHours(-5)).UtcDateTime;
        var log = Create(() => BaseUtc);

        log.Write(new LogEntry(lateUtc, LogLevel.Info, "late on the 19th"));
        log.Write(new LogEntry(midnightUtc, LogLevel.Info, "first of the 20th"));
        log.Dispose();

        Assert.Equal("[2026-10-19T23:30:00.000Z] [info] late on the 19th\n", File.ReadAllText(Path.Combine(_dir, "t-20261019.log")));
        Assert.Equal("[2026-10-20T00:00:00.000Z] [info] first of the 20th\n", File.ReadAllText(Path.Combine(_dir, "t-20261020.log")));
    }

    [Fact]
    public void Production_Factory_Writes_Prefix_Utc_Date_File_That_Round_Trips_Exactly_Through_LogFileReader()
    {
        var start = DateTime.UtcNow;
        var now = new DateTime(start.Ticks - start.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
        LogEntry[] written =
        [
            new(now, LogLevel.Debug, "debug {braces} stay text"),
            new(now.AddMilliseconds(1), LogLevel.Info, "info [bracketed] line"),
            new(now.AddMilliseconds(2), LogLevel.Warn, "warn line"),
            new(now.AddMilliseconds(3), LogLevel.Error, "error line"),
        ];

        var log = IdNetLogging.CreateDailyFileLog(_dir, "t"); // production path: real clock, default buffer, no level switch.
        foreach (var e in written)
        {
            log.Write(e);
        }

        log.Dispose();

        var expectedName = $"t-{now:yyyyMMdd}.log";
        Assert.Equal([expectedName], Directory.GetFiles(_dir).Select(Path.GetFileName));
        Assert.Equal(written, LogFileReader.Query(_dir, "t")); // record equality: every timestamp, level and message survives exactly.
    }

    [Fact]
    public void Live_Day_File_Reads_Back_While_The_Engine_Still_Holds_It_Open()
    {
        var log = Create(() => BaseUtc);
        try
        {
            for (var i = 0; i < 50; i++)
            {
                log.Write(new LogEntry(BaseUtc.AddMilliseconds(i), i % 10 == 0 ? LogLevel.Warn : LogLevel.Info, $"live {i} {{braces}} ok"));
            }

            // The writer flushes per event; wait (bounded) until the reader sees all of it — without the FileShare.ReadWrite reader fix
            // Windows refuses the open while the writer holds its handle and this stays at 0.
            var deadline = Stopwatch.StartNew();
            IReadOnlyList<LogEntry> all = [];
            while (deadline.ElapsedMilliseconds < 10_000 && (all = LogFileReader.Query(_dir, "t")).Count < 50)
            {
                Thread.Sleep(20);
            }

            Assert.Equal(50, all.Count);
            Assert.Equal(5, LogFileReader.Query(_dir, "t", minLevel: LogLevel.Warn).Count);

            var (page, cursor, _) = LogFileReader.QueryBackward(_dir, "t", new LogPageQuery(Limit: 20));
            Assert.Equal(20, page.Count);
            Assert.Equal("live 49 {braces} ok", page[0].Message); // newest first.
            Assert.NotNull(cursor);
        }
        finally
        {
            log.Dispose();
        }
    }

    [Fact]
    public void Prune_Removes_Eight_Day_Old_File_And_Keeps_Seven_And_Six()
    {
        WriteDayFile("t-20261013.log", "six days old");   // inside retention → kept.
        WriteDayFile("t-20261012.log", "seven days old"); // exactly seven days back — "older than 7" is strict, so it stays too.
        WriteDayFile("other-20200101.log", "foreign prefix"); // another prefix is never touched.

        var stale = Path.Combine(_dir, "t-20261011.log"); // eight days old → gone.
        File.WriteAllText(stale, "[2026-10-11T00:00:00.000Z] [info] ancient\n");

        var log = Create(() => BaseUtc); // startup prune runs when the log is created...
        log.Write(new LogEntry(BaseUtc, LogLevel.Info, "first line"));
        log.Dispose();

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(Path.Combine(_dir, "t-20261013.log")));
        Assert.True(File.Exists(Path.Combine(_dir, "t-20261012.log")));
        Assert.True(File.Exists(Path.Combine(_dir, "other-20200101.log")));
    }

    [Fact]
    public void Rotation_Prunes_Again_On_A_Long_Running_Process()
    {
        WriteDayFile("t-20261012.log", "seven days old at start, eight after the rollover");
        var now = BaseUtc;
        var log = Create(() => now);

        log.Write(new LogEntry(now, LogLevel.Info, "day one"));
        now = BaseUtc.Date.AddDays(1).AddHours(1);
        log.Write(new LogEntry(now, LogLevel.Info, "day two")); // rotation → prune against the new date.
        log.Dispose();

        Assert.False(File.Exists(Path.Combine(_dir, "t-20261012.log")));
        Assert.True(File.Exists(Path.Combine(_dir, "t-20261019.log")));
        Assert.True(File.Exists(Path.Combine(_dir, "t-20261020.log")));
    }

    [Fact]
    public void Write_Never_Blocks_And_Counts_Drops_When_The_Buffer_Is_Full_Then_Marks_Them_Once()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = 1;
        var log = IdNetLogging.CreateDailyFileLog(_dir, "t", null, () => BaseUtc, beforeAppend: () =>
        {
            if (Interlocked.Exchange(ref first, 0) == 1)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30)); // park the writer inside its first append: nothing drains meanwhile.
            }
        }, bufferSize: 4);

        try
        {
            log.Write(new LogEntry(BaseUtc, LogLevel.Info, "line parked"));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "writer never picked up the first line");

            var stopwatch = Stopwatch.StartNew();
            for (var i = 0; i < 10_000; i++)
            {
                log.Write(new LogEntry(BaseUtc, LogLevel.Info, $"line {i}")); // must return immediately once the buffer is full...
            }

            stopwatch.Stop();
            Assert.True(stopwatch.ElapsedMilliseconds < 5_000, $"Write blocked: flooded 10k entries in {stopwatch.ElapsedMilliseconds} ms");
            Assert.Equal(9_996, log.TotalDroppedLines); // exactly the overflow was discarded (four filled the buffer).
        }
        finally
        {
            release.Set();
        }

        log.Dispose(); // drain what survived into the file...

        var lines = File.ReadAllLines(Path.Combine(_dir, "t-20261019.log"));
        Assert.Equal(6, lines.Length); // parked line + 4 buffered + the marker.
        Assert.Single(lines, l => l.Contains("log writer: dropped 9996 line(s)…")); // ...and announce them once on drain.
        Assert.EndsWith("[warn] log writer: dropped 9996 line(s)…", lines[^1]);
        Assert.Equal(9_996, log.TotalDroppedLines); // cumulative counter unchanged by the marker itself.
    }

    [Fact]
    public void Persistent_Write_Failure_Never_Throws_And_Counts_Drops()
    {
        var blocked = Path.Combine(_dir, "blocked");
        Directory.CreateDirectory(blocked);

        // A directory squatting on the day-file path makes every open throw — a stand-in for disk/permission failure.
        Directory.CreateDirectory(Path.Combine(blocked, "t-20261019.log"));

        var log = IdNetLogging.CreateDailyFileLog(blocked, "t", null, () => BaseUtc, null, IdNetLogging.BufferSize);
        for (var i = 0; i < 50; i++)
        {
            log.Write(new LogEntry(BaseUtc, LogLevel.Error, $"unwritable {i}")); // must not throw...
        }

        log.Dispose(); // ...and shutdown of the broken writer must not either.
        log.Dispose(); // idempotent.

        Assert.Equal(50, log.TotalDroppedLines); // every entry was consumed and counted as dropped (the failed markers are not).
    }

    [Fact]
    public void Write_After_Dispose_Counts_As_Drop_Without_Throwing()
    {
        var log = IdNetLogging.CreateDailyFileLog(_dir, "t"); // production factory.
        log.Dispose();

        for (var i = 0; i < 3; i++)
        {
            log.Write(new LogEntry(BaseUtc, LogLevel.Info, $"late {i}")); // closed: counted, never thrown...
        }

        Assert.Equal(3, log.TotalDroppedLines);
    }

    [Fact]
    public void Level_Switch_Filters_The_File_And_Can_Move_At_Runtime()
    {
        var levelSwitch = new LoggingLevelSwitch(LogEventLevel.Warning);
        var log = IdNetLogging.CreateDailyFileLog(_dir, "t", levelSwitch, () => BaseUtc, null, IdNetLogging.BufferSize);

        foreach (var level in Enum.GetValues<LogLevel>())
        {
            log.Write(new LogEntry(BaseUtc, level, $"at warn: {level}"));
        }

        levelSwitch.MinimumLevel = CanonicalLogFormatter.ToSerilogLevel(LogLevel.Debug);
        log.Write(new LogEntry(BaseUtc.AddSeconds(1), LogLevel.Debug, "debug after lowering"));
        log.Dispose();

        var messages = LogFileReader.Query(_dir, "t").Select(e => e.Message).ToArray();
        Assert.Equal(["at warn: Warn", "at warn: Error", "debug after lowering"], messages);
    }

    [Fact]
    public void Daily_Size_Cap_Is_256_MiB_For_Both_Pipelines()
    {
        Assert.Equal(256L * 1024 * 1024, IdNetLogging.DailySizeCapBytes); // the public factory (AppLog, ServerLog) defaults to it.
        Assert.Equal(UtcDailyFileSink.DailySizeCapBytes, IdNetLogging.DailySizeCapBytes);
    }

    [Fact]
    public void Size_Cap_Stops_The_Day_File_With_One_Marker_No_Sequence_Files_And_The_Next_Day_Writes_Again()
    {
        const long cap = 1_000;
        var log = IdNetLogging.CreateDailyFileLog(_dir, "t", null, () => BaseUtc, null, IdNetLogging.BufferSize, sizeCapBytes: cap);
        var line = new LogEntry(BaseUtc, LogLevel.Debug, "storm 000").Render().Length + 1; // every storm line has the same width.

        for (var i = 0; i < 200; i++)
        {
            log.Write(new LogEntry(BaseUtc.AddMilliseconds(i), LogLevel.Debug, $"storm {i:D3}"));
        }

        var nextDay = BaseUtc.AddDays(1);
        log.Write(new LogEntry(nextDay, LogLevel.Info, "next day line"));
        log.Dispose();

        var dayPath = Path.Combine(_dir, "t-20261019.log");
        var lines = File.ReadAllLines(dayPath);
        var markerText = "[warn] log writer: daily size cap of 1000 bytes reached — further lines today go to the live buffer only";
        var length = new FileInfo(dayPath).Length;
        var storm = lines.Count(l => l.Contains("storm ", StringComparison.Ordinal));

        Assert.True(length >= cap, $"file stopped early: {length} bytes");
        Assert.True(length - (storm * line) < markerText.Length + 40, $"only the marker may follow the storm lines ({length} bytes)");
        Assert.True(storm * line - cap < line, $"at most one storm line may cross the cap ({storm} lines × {line} bytes, cap {cap})");
        Assert.Single(lines, l => l.Contains("daily size cap", StringComparison.Ordinal)); // exactly one marker…
        Assert.EndsWith(markerText, lines[^1]);                                             // …right at the cap, the last line of the day.
        Assert.Equal(200 - storm, log.TotalCappedLines); // the rest were kept out of the file (callers' ring/UI still have them)…
        Assert.Equal(0, log.TotalDroppedLines);          // …which is not a buffer/IO loss.

        Assert.Equal(["t-20261019.log", "t-20261020.log"], Directory.GetFiles(_dir).Select(Path.GetFileName).Order()); // never `_NNN` files.
        Assert.Equal(["next day line"], LogFileReader.Query(_dir, "t", fromUtc: nextDay.Date).Select(e => e.Message)); // the next UTC day writes again.
    }

    [Fact]
    public void A_Day_File_Already_At_The_Cap_Stays_Capped_After_A_Restart_Without_A_Second_Marker()
    {
        const long cap = 500;
        var first = IdNetLogging.CreateDailyFileLog(_dir, "t", null, () => BaseUtc, null, IdNetLogging.BufferSize, sizeCapBytes: cap);
        for (var i = 0; i < 50; i++)
        {
            first.Write(new LogEntry(BaseUtc, LogLevel.Info, $"before restart {i}"));
        }

        first.Dispose();
        var path = Path.Combine(_dir, "t-20261019.log");
        var lengthAtRestart = new FileInfo(path).Length;

        var second = IdNetLogging.CreateDailyFileLog(_dir, "t", null, () => BaseUtc, null, IdNetLogging.BufferSize, sizeCapBytes: cap);
        for (var i = 0; i < 10; i++)
        {
            second.Write(new LogEntry(BaseUtc.AddHours(1), LogLevel.Error, $"after restart {i}"));
        }

        second.Dispose();

        Assert.Equal(lengthAtRestart, new FileInfo(path).Length); // the restarted process counts from the existing length…
        Assert.Single(File.ReadAllLines(path), l => l.Contains("daily size cap", StringComparison.Ordinal)); // …and does not mark again.
        Assert.Equal(10, second.TotalCappedLines);
    }

    [Theory]
    [InlineData(null, null, LogLevel.Debug)]       // nothing set → default debug
    [InlineData(null, "  ", LogLevel.Debug)]       // blank env = unset
    [InlineData(null, "warn", LogLevel.Warn)]      // env alone
    [InlineData(null, "INFO", LogLevel.Info)]      // case-insensitive
    [InlineData("error", "debug", LogLevel.Error)] // flag beats env
    [InlineData("debug", "bogus", LogLevel.Debug)] // a bad env is irrelevant when the flag decides
    public void ResolveLevel_Precedence_Flag_Env_Default(string? flag, string? env, LogLevel expected)
    {
        var (level, error) = IdNetLogging.ResolveLevel(flag, env);

        Assert.Null(error);
        Assert.Equal(expected, level);
    }

    [Fact]
    public void ResolveLevel_Rejects_Invalid_Values_From_The_Deciding_Source()
    {
        Assert.Equal("error: --log-level 'verbose' is not one of debug|info|warn|error", IdNetLogging.ResolveLevel("verbose", "info").Error);
        Assert.Equal("error: IDNET_LOG_LEVEL 'trace' is not one of debug|info|warn|error", IdNetLogging.ResolveLevel(null, "trace").Error);
        Assert.Equal("error: --log-level '' is not one of debug|info|warn|error", IdNetLogging.ResolveLevel("", null).Error);
    }

    private DailyFileLog Create(Func<DateTime> clockUtc) =>
        IdNetLogging.CreateDailyFileLog(_dir, "t", null, clockUtc, null, IdNetLogging.BufferSize);

    private void WriteDayFile(string name, string message) =>
        File.WriteAllText(Path.Combine(_dir, name), new LogEntry(BaseUtc, LogLevel.Info, message).Render() + "\n");
}
