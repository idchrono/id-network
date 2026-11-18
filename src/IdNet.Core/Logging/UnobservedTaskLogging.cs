namespace IdNet.Core.Logging;

/// <summary>Spec #243: the one global observer for faulted fire-and-forget tasks. Without a
/// <see cref="TaskScheduler.UnobservedTaskException"/> subscriber such a fault vanishes — the finalizer thread surfaces it long
/// after the throw and nothing is kept. <see cref="Install"/> subscribes ONCE (idempotent: repeated calls — an in-process listener
/// restart, a second host, tests — keep the first sink) and logs every fault as a single <see cref="LogLevel.Warn"/> line prefixed
/// with <c>task:</c> (greppable) carrying the type + message of each inner exception, then calls <c>SetObserved()</c> so the fault
/// never resurfaces. The sink call is swallowed on failure: a throw from this handler would kill the finalizer thread and the
/// process over one lost log line. Installed at server startup (Program.cs → ServerLog) and client startup
/// (ClientHost.RunAsync → AppLog), covering the Linux, macOS and Windows hosts.</summary>
public static class UnobservedTaskLogging
{
    private static readonly object Gate = new();

    private static Action<LogLevel, string>? _sink;

    /// <summary>Subscribes the hook, wiring faults to <paramref name="log"/> (the host's leveled logger). Idempotent: the first
    /// call installs, every later call is a no-op — the first sink is never replaced and never subscribed twice.</summary>
    public static void Install(Action<LogLevel, string> log)
    {
        lock (Gate)
        {
            if (_sink is not null)
            {
                return;
            }

            TaskScheduler.UnobservedTaskException += OnUnobserved;
            _sink = log;
        }
    }

    /// <summary>Test seam: unsubscribes the hook and drops the sink so a capture installed by a test cannot leak into the rest of
    /// the suite; a no-op when nothing is installed. Production hosts never call it — the hook lives for the process.</summary>
    internal static void Uninstall()
    {
        lock (Gate)
        {
            if (_sink is null)
            {
                return;
            }

            TaskScheduler.UnobservedTaskException -= OnUnobserved;
            _sink = null;
        }
    }

    private static void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            Volatile.Read(ref _sink)?.Invoke(LogLevel.Warn, Format(e.Exception));
        }
        catch
        {
            // The fault is already lost — losing the line too beats throwing on the finalizer thread and taking the process down.
        }

        e.SetObserved();
    }

    private static string Format(AggregateException fault)
    {
        var inners = fault.Flatten().InnerExceptions;
        var parts = inners.Count > 0
            ? inners.Select(ex => $"{ex.GetType().Name}: {ex.Message}")
            : new[] { $"{fault.GetType().Name}: {fault.Message}" }; // defensive: the event never fires with an empty aggregate
        return "task: unobserved task fault — " + string.Join(" | ", parts);
    }
}
