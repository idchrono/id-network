namespace IdNet.Core.Logging;

/// <summary>Severity of a log entry, ordered least to most severe so callers can filter with "at least Warn". The wire/file
/// token is the lowercase enum name (<see cref="LogEntry.Render"/>), which keeps render/parse stable across process versions.</summary>
public enum LogLevel
{
    Info,
    Warn,
    Error,
}
