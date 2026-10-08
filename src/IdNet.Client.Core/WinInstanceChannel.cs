using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace IdNet.Client;

/// <summary>The Windows half of the single-instance control channel (<see cref="IInstanceChannel"/>): a per-session
/// named pipe <c>\\.\pipe\idnet-ctl</c> plus a same-named kernel mutex used as a liveness marker. The owner creates
/// it (bInitialOwner=false — only the open handle matters: while any process holds one, every other start gets
/// ERROR_ALREADY_EXISTS) and keeps it for its whole life; because the kernel releases handles when their process
/// dies, there is no stale state to probe (unlike Unix socket files): a crashed owner self-heals on the next start.
/// Cross-session hand-off (an interactive double-start against a session-0 service) is out of scope by design — both
/// endpoints live in the per-user <c>Local\</c> namespace, which matches the per-user state dir.</summary>
public sealed class WinInstanceChannel : IInstanceChannel
{
    /// <summary>The pipe name (resolved to <c>\\.\pipe\idnet-ctl</c> in the current session).</summary>
    public const string PipeName = "idnet-ctl";

    private const int ErrorAlreadyExists = 183; // ERROR_ALREADY_EXISTS — another process holds the mutex handle

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateMutexW(IntPtr mutexAttributes, bool initiallyOwned, string name);

    private readonly object _gate = new();
    private SafeFileHandle? _mutex; // open for as long as this process owns the instance (released on Dispose / crash)
    private CancellationTokenSource? _cts;
    private bool _disposed;

    /// <inheritdoc />
    public bool OwnsInstance { get; private set; }

    /// <inheritdoc />
    public event Action<string>? UrlReceived;

    /// <inheritdoc />
    public void TryBind()
    {
        lock (_gate)
        {
            if (_disposed || _mutex is not null)
            {
                return; // idempotent
            }

            var h = CreateMutexW(IntPtr.Zero, false, PipeName);
            if (h.IsInvalid)
            {
                throw new Exception($"cannot create the single-instance mutex '{PipeName}': error={Marshal.GetLastWin32Error()}");
            }

            if (Marshal.GetLastWin32Error() == ErrorAlreadyExists) // a live instance holds it — kernel objects die with their owner process, so no stale probe is needed
            {
                h.Dispose();
                return;
            }

            _mutex = h;
            _cts = new CancellationTokenSource();
            OwnsInstance = true;
            var ct = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(ct));
        }
    }

    /// <inheritdoc />
    public void SendUrl(string url)
    {
        if (url.Length > InstanceChannels.MaxUrlBytes)
        {
            throw new ArgumentException($"url is too long to hand off (max {InstanceChannels.MaxUrlBytes} chars)");
        }

        try
        {
            // "." resolves the pipe in THIS session's namespace. Connect retries while no server instance exists yet,
            // so an owner that is still starting up is found rather than raced past.
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            client.Connect(5000); // ms; throws TimeoutException when nothing accepts in time
            var payload = Encoding.UTF8.GetBytes(url + "\n");
            using var writeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            client.WriteAsync(payload, writeCts.Token).GetAwaiter().GetResult(); // PipeStream writes fully before returning
        }
        catch (TimeoutException ex) { throw new Exception("no running instance accepted the hand-off", ex); }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // One server instance per connection (max instances defaults to 1 here): it handles exactly one client, then the next.
                await using var pipe = new NamedPipeServerStream(PipeName);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested)
                {
                    await HandlePipeAsync(pipe, ct).ConfigureAwait(false); // sequential on purpose — hand-offs are rare and short; a concurrent one simply waits for its turn (its Connect retries meanwhile)
                }
            }
            catch (OperationCanceledException) { break; } // shutdown
            catch (IOException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false); // transient pipe failure — back off instead of hot-looping
            }
        }
    }

    private async Task HandlePipeAsync(PipeStream pipe, CancellationToken ct)
    {
        try
        {
            var buf = new byte[InstanceChannels.MaxUrlBytes];
            var n = await pipe.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (n is <= 0 or > InstanceChannels.MaxUrlBytes)
            {
                return;
            }

            var url = Encoding.UTF8.GetString(buf, 0, n).Trim('\r', '\n');
            if (url.Length > 0)
            {
                UrlReceived?.Invoke(url);
            }
        }
        catch { /* peer vanished mid-handshake — nothing to do */ }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }
        try { _cts?.Cancel(); } catch { /* shutting down anyway */ }
        // Give the accept loop a moment to notice (its pipe is disposed via await using on cancellation), so a new
        // owner's server cannot be shadowed by ours while it still exists.
        Thread.Sleep(50);
        try { _mutex?.Dispose(); } catch { /* best effort */ } // closing our handle frees the mutex for the next start (a crash would release it just as well)
    }
}
