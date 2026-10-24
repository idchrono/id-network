using System.Globalization;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Parsing;

namespace IdNet.Core.Logging;

/// <summary>Renders a Serilog event as exactly <see cref="LogEntry.Render"/> plus `\n`: `[2026-10-19T12:33:05.123Z] [warn] message`
/// (UTC ms timestamp, lowercase level token). Messages are text, never message templates: events built by <see cref="ToEvent"/> carry a
/// single literal <see cref="TextToken"/>, so `{x}` in a message stays `{x}`. Also owns the one level mapping both ways —
/// Verbose/Debug → debug, Information → info, Warning → warn, Error/Fatal → error.</summary>
public sealed class CanonicalLogFormatter : ITextFormatter
{
    public void Format(LogEvent logEvent, TextWriter output)
    {
        var message = logEvent.RenderMessage(CultureInfo.InvariantCulture);
        output.Write(new LogEntry(logEvent.Timestamp.UtcDateTime, ToLogLevel(logEvent.Level), message).Render());
        output.Write('\n'); // LF on every OS, as the previous writer did on Linux; the reader tolerates CRLF either way.
    }

    /// <summary>Serilog level → canonical level (the coarser of the two scales: Verbose folds into debug, Fatal into error).</summary>
    public static LogLevel ToLogLevel(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose or LogEventLevel.Debug => LogLevel.Debug,
        LogEventLevel.Information => LogLevel.Info,
        LogEventLevel.Warning => LogLevel.Warn,
        _ => LogLevel.Error,
    };

    /// <summary>Canonical level → Serilog level (exact inverse of <see cref="ToLogLevel"/> on the levels we emit).</summary>
    public static LogEventLevel ToSerilogLevel(LogLevel level) => level switch
    {
        LogLevel.Debug => LogEventLevel.Debug,
        LogLevel.Info => LogEventLevel.Information,
        LogLevel.Warn => LogEventLevel.Warning,
        _ => LogEventLevel.Error,
    };

    /// <summary>The Serilog event for one entry: same UTC instant and level, message as one literal text token (never parsed).</summary>
    public static LogEvent ToEvent(LogEntry entry) =>
        new(new DateTimeOffset(entry.TimestampUtc, TimeSpan.Zero), ToSerilogLevel(entry.Level), null,
            new MessageTemplate([new TextToken(entry.Message)]), []);
}
