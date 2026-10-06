using Android.Net;
using Android.OS;
using IdNet.Core.Tun;
using IOException = System.IO.IOException;
using OperationCanceledException = System.OperationCanceledException;

namespace IdNet.Client.Droid;

/// <summary>An ITun backed by the file descriptor VpnService.Builder.Establish() hands us — Android's equivalent of
/// /dev/net/tun, except already configured and bound to this app (no root needed). Reads block until a packet from any
/// app arrives; writes deliver decrypted mesh packets into the phone's network stack.</summary>
public sealed class AndroidTun : ITun
{
    private readonly ParcelFileDescriptor _fd;
    private readonly Java.IO.FileInputStream _input;
    private readonly Java.IO.FileOutputStream _output;
    private readonly object _writeLock = new();

    public string Name { get; }

    public AndroidTun(ParcelFileDescriptor fd, string name = "idnet")
    {
        _fd = fd ?? throw new ArgumentNullException(nameof(fd));
        Name = name;
        _input = new Java.IO.FileInputStream(_fd.FileDescriptor);
        _output = new Java.IO.FileOutputStream(_fd.FileDescriptor);
    }

    public Task RunAsync(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct) => Task.Run(() =>
    {
        var buf = new byte[65536]; // one full IP packet per read; real MTU is 1400-1500 — blocking reads on a dedicated thread
        while (!ct.IsCancellationRequested)
        {
            int n;
            try { n = _input.Read(buf, 0, buf.Length); }
            catch (Exception e) when (e is IOException or Java.IO.IOException or ObjectDisposedException || e is OperationCanceledException) { return; } // fd closed on teardown
            if (n <= 0) return;                                        // EOF: the tunnel went away
            try { onPacket(buf, n, ct).AsTask().GetAwaiter().GetResult(); } catch (OperationCanceledException) { return; }
        }
    }, CancellationToken.None);

    public void Write(ReadOnlySpan<byte> ipPacket)
    {
        lock (_writeLock)
        {
            var arr = ipPacket.ToArray();
            _output.Write(arr, 0, arr.Length); // throws once the fd is closed -> reader loop exits
        }
    }

    public void Dispose()
    {

        // Close the ParcelFileDescriptor FIRST — VpnService's InterfaceController watches exactly that close to tear the
        // interface down; closing only the stream dups leaves the tunnel registered with a live fd inside our process.
        try { _fd.Close(); } catch (Exception e) { Log("pfd close", e); }
        try { _input.Close(); } catch (Exception e) { Log("input close", e); }
        try { _output.Close(); } catch (Exception e) { Log("output close", e); }
    }

    private static void Log(string what, Exception e) => Android.Util.Log.Info("idnet", $"AndroidTun.{what} threw: {e.GetType().Name}: {e.Message}");

}
