using IdNet.Core.Logging;

namespace IdNet.Tests;

/// <summary>The query reader over day files (<see cref="LogFileReader.Query"/>): inclusive UTC from/to windows (with whole-day file skipping),
/// level floor and exact-level filters, ordinal substring matching, chronological order across days with a hard cap — all while staying mute
/// about corrupt lines and missing directories instead of throwing.</summary>
public class LogFileReaderTests : IDisposable
{
    private static readonly DateTime Day19 = new(2026, 10, 19, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _dir;

    public LogFileReaderTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "idnet-log-query-" + Guid.NewGuid().ToString("N"));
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
    public void Time_Window_Is_Inclusive_At_Both_Utc_Boundaries()
    {
        Write("t-20261019.log", new LogEntry(Day19.AddHours(8), LogLevel.Info, "before window"));
        Write("t-20261019.log", new LogEntry(Day19.AddHours(9).AddMilliseconds(500), LogLevel.Warn, "first in window"));
        Write("t-20261019.log", new LogEntry(Day19.AddHours(10), LogLevel.Error, "last in window"));
        Write("t-20261019.log", new LogEntry(Day19.AddHours(11), LogLevel.Info, "after window"));

        var hits = LogFileReader.Query(_dir, "t", Day19.AddHours(9).AddMilliseconds(500), Day19.AddHours(10));

        Assert.Equal(new[] { "first in window", "last in window" }, hits.Select(e => e.Message));
    }

    [Fact]
    public void Window_Skips_Day_Files_Outside_The_Range()
    {
        Write("t-20261019.log", new LogEntry(Day19.AddHours(8), LogLevel.Error, "day nineteen"));
        Write("t-20261020.log", new LogEntry(Day19.AddDays(1).AddHours(3), LogLevel.Warn, "day twenty"));

        var wholeNineteenth = new DateTime(2026, 10, 19, 23, 59, 59, DateTimeKind.Utc); // toUtc is inclusive — take the last second of the day.

        var hits = LogFileReader.Query(_dir, "t", Day19.Date, wholeNineteenth); // window ends on the 19th → only that file is opened.
        Assert.Equal(new[] { "day nineteen" }, hits.Select(e => e.Message));

        Assert.Empty(LogFileReader.Query(_dir, "t", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), null)); // future window: nothing.
    }

    [Fact]
    public void Debug_Entries_Are_Read_And_Filtered_By_Floor_And_Exact_Level()
    {
        Write("t-20261019.log", new LogEntry(Day19.AddHours(1), LogLevel.Debug, "debug line"));
        Write("t-20261019.log", new LogEntry(Day19.AddHours(2), LogLevel.Info, "info line"));
        Write("t-20261019.log", new LogEntry(Day19.AddHours(3), LogLevel.Error, "error line"));

        Assert.Equal(new[] { "debug line", "info line", "error line" }, LogFileReader.Query(_dir, "t").Select(e => e.Message)); // no filter -> debug included.
        Assert.Equal(new[] { "debug line", "info line", "error line" }, LogFileReader.Query(_dir, "t", minLevel: LogLevel.Debug).Select(e => e.Message)); // debug floor = all.
        Assert.Equal(new[] { "info line", "error line" }, LogFileReader.Query(_dir, "t", minLevel: LogLevel.Info).Select(e => e.Message)); // info floor excludes debug.
        Assert.Equal(new[] { "debug line" }, LogFileReader.Query(_dir, "t", exactLevel: LogLevel.Debug).Select(e => e.Message));
    }

    [Fact]
    public void Level_Floor_And_Exact_Match_Filter()
    {
        Write("t-20261019.log", new LogEntry(Day19.AddHours(1), LogLevel.Info, "info line"));
        Write("t-20261019.log", new LogEntry(Day19.AddHours(2), LogLevel.Warn, "warn line"));
        Write("t-20261019.log", new LogEntry(Day19.AddHours(3), LogLevel.Error, "error line"));

        var floor = LogFileReader.Query(_dir, "t", minLevel: LogLevel.Warn);
        Assert.Equal(new[] { "warn line", "error line" }, floor.Select(e => e.Message)); // Warn and above.

        var exact = LogFileReader.Query(_dir, "t", exactLevel: LogLevel.Error);
        Assert.Equal(new[] { "error line" }, exact.Select(e => e.Message));              // only Error.

        Assert.Equal(3, LogFileReader.Query(_dir, "t").Count);                            // no level filter → everything.
    }

    [Fact]
    public void Substring_Query_Is_Ordinal_Case_Sensitive()
    {
        Write("t-20261019.log", new LogEntry(Day19.AddHours(1), LogLevel.Error, "handshake timeout"));
        Write("t-20261019.log", new LogEntry(Day19.AddHours(2), LogLevel.Info, "HANDSHAKE ok"));

        Assert.Equal(new[] { "handshake timeout" }, LogFileReader.Query(_dir, "t", contains: "handshake").Select(e => e.Message));
        Assert.Equal(new[] { "HANDSHAKE ok" }, LogFileReader.Query(_dir, "t", contains: "HANDSHAKE").Select(e => e.Message));
    }

    [Fact]
    public void Corrupt_Lines_Are_Skipped_And_Good_Stay_In_Order()
    {
        var path = Path.Combine(_dir, "t-20261019.log");
        File.WriteAllLines(path, new[]
        {
            new LogEntry(Day19.AddHours(1), LogLevel.Info, "one").Render(),
            "", // blank line from a torn write.
            "totally not a log line",
            "[2026-13-45T99:99:99.999Z] [info] impossible timestamp",
            new LogEntry(Day19.AddHours(2), LogLevel.Warn, "two").Render(), // survives its corrupt neighbours.
        });

        var hits = LogFileReader.Query(_dir, "t");
        Assert.Equal(new[] { "one", "two" }, hits.Select(e => e.Message));
    }

    [Fact]
    public void Missing_Directory_Returns_Empty()
    {
        var missing = Path.Combine(_dir, "does-not-exist");
        Assert.Empty(LogFileReader.Query(missing, "t"));
        Assert.Empty(LogFileReader.Query(missing, "t", Day19.Date, Day19.AddDays(3), minLevel: LogLevel.Warn)); // with filters too.
    }

    [Fact]
    public void Results_Are_Chronological_And_Capped()
    {
        // Files created newest-first on purpose — the reader must still return oldest entry first...
        Write("t-20261021.log", new LogEntry(Day19.AddDays(2).AddHours(5), LogLevel.Info, "day twenty-one"));
        Write("t-20261019.log", new LogEntry(Day19.AddHours(3), LogLevel.Warn, "first overall"), new LogEntry(Day19.AddHours(4), LogLevel.Error, "second on nineteen"));
        Write("t-20261020.log", new LogEntry(Day19.AddDays(1).AddHours(5), LogLevel.Info, "day twenty"));

        var all = LogFileReader.Query(_dir, "t");
        Assert.Equal(new[] { "first overall", "second on nineteen", "day twenty", "day twenty-one" }, all.Select(e => e.Message));

        Assert.Equal(new[] { "first overall", "second on nineteen" }, LogFileReader.Query(_dir, "t", maxEntries: 2).Select(e => e.Message));
    }

    [Fact]
    public void Default_Cap_Is_Five_Thousand()
    {
        // One day file just over the cap → exactly maxEntries come back, oldest first.
        var lines = Enumerable.Range(0, 5100).Select(i => new LogEntry(Day19.AddSeconds(i), LogLevel.Info, $"line {i}").Render());
        File.WriteAllLines(Path.Combine(_dir, "t-20261019.log"), lines);

        var hits = LogFileReader.Query(_dir, "t");
        Assert.Equal(LogFileReader.DefaultMaxEntries, hits.Count); // the ~5000 hard cap.
        Assert.Equal("line 0", hits[0].Message);                   // oldest matches survive truncation…
        Assert.Equal($"line {LogFileReader.DefaultMaxEntries - 1}", hits[^1].Message); // …the newest overflow does not.
    }

    private void Write(string fileName, params LogEntry[] entries) => File.AppendAllLines(Path.Combine(_dir, fileName), entries.Select(e => e.Render()));
}
