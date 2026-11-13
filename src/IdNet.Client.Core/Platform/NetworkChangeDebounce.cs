namespace IdNet.Client.Platform;

/// <summary>Trailing-edge debouncer for OS network-change events (plan #177): a Wi-Fi handover bursts several reachability
/// notifications; one debounced control re-dial is wanted, not five. Every <see cref="Trigger"/> restarts the quiet window;
/// exactly one <c>onFired</c> lands after the burst goes silent. Thread-safe (OS callbacks arrive on platform threads);
/// a throwing consumer is swallowed — this class never keeps an error alive across callbacks.</summary>
public sealed class NetworkChangeDebounce : IDisposable
{
    private readonly TimeSpan _quietWindow;
    private readonly Action _onFired;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _gate = new();
    private CancellationTokenSource? _pending;
    private bool _disposed;

    public NetworkChangeDebounce(TimeSpan quietWindow, Action onFired) : this(quietWindow, onFired, static (t, ct) => Task.Delay(t, ct))
    {
    }

    /// <summary>Scripted-<paramref name="delay"/> twin for tests: the fake completes when the test says so, so burst
    /// collapsing is pinned without waiting on real clocks.</summary>
    internal NetworkChangeDebounce(TimeSpan quietWindow, Action onFired, Func<TimeSpan, CancellationToken, Task> delay)
    {
        _quietWindow = quietWindow;
        _onFired = onFired;
        _delay = delay;
    }

    /// <summary>One OS event: (re)starts the quiet window. Returns immediately — the firing runs on the delay's continuation.</summary>
    public void Trigger()
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed)
            {
                return; // teardown: late platform events die here quietly
            }

            _pending?.Cancel(); // this trigger supersedes any waiting window — only the LAST one fires
            cts = _pending = new CancellationTokenSource();
        }

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await _delay(_quietWindow, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // a newer trigger owns the window now — it will report the burst
            }

            var latest = false;
            lock (_gate)
            {
                if (!_disposed && ReferenceEquals(_pending, cts))
                {
                    _pending.Dispose();
                    _pending = null;
                    latest = true;
                }
            }

            if (latest)
            {
                try
                {
                    _onFired();
                }
                catch
                {
                    // the consumer's failure is the consumer's; the next burst starts fresh (nothing here to reset)
                }
            }
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _pending?.Cancel();
            _pending = null;
        }
    }
}
