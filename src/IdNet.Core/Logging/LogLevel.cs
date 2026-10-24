namespace IdNet.Core.Logging;

/// <summary>Severity of a log entry, ordered least to most severe (Debug &lt; Info &lt; Warn &lt; Error) so callers can filter with "at least Warn". The wire/file
/// token is the lowercase enum name (<see cref="LogEntry.Render"/>), which keeps render/parse stable across process versions.</summary>
public enum LogLevel
{
    Debug, // lowest: diagnostic detail, excluded by any `level=info` floor.
    Info,
    Warn,
    Error,
}
