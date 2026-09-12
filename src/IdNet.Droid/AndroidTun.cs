using IdNet.Core;
using Java.IO;
using Android.OS;
using Android.Net.Vpn;

namespace IdNet.Droid;

/// <summary>An ITun backed by the file descriptor VpnService.establish() hands us — Android's equivalent of /dev/net/tun,
/// except the device is already configured and bound to this app (no root needed). Reads block until a packet from any
/// app arrives; writes deliver decrypted mesh packets into the phone's network stack.</summary>
public sealed class AndroidTun : ITun
{
    private readonly ParcelFileDescriptor _fd;
    private readonly FileInputStream _input;
    private readonly FileOutputStream _output;
    private readonly object _writeLock = new();

    public string Name { get; }

    public AndroidTun(ParcelFileDescriptor fd, string name = "idnet")
    {
        _fd = fd ?? throw new ArgumentNullException(nameof(fd));
        Name = name;
        _input = new FileInputStream(_fd.FileDescriptor);
        _output = new FileOutputStream(_fd.FileDescriptor);
    }

    /// <summary>Opens the system tunnel. Returns null when the platform refuses (another VPN owns the slot / consent missing).</summary>
    public static AndroidTun? Create(VpnService vpn)
    {
        var pfd = vpn.Establish(); // must be called on a Builder-configured service instance
        return pfd is null ? null : new AndroidTun(pfd);
    }

    public async Task RunAsync(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct)
    {
        var buf = new byte[65536]; // one full IP packet per read; real MTU is 1400-1500
        while (!ct.IsCancellationRequested)
        {
            int n;
            try { n = await _input.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or ObjectDisposedException || e is OperationCanceledException) { return; } // fd closed on teardown
            if (n <= 0) return;                                        // EOF: the tunnel went away
            await onPacket(buf, n, ct).ConfigureAwait(false);
        }
    }

    public void Write(ReadOnlySpan<byte> ipPacket)
    {
        lock (_writeLock)
        {
            var arr = ipPacket.ToArray();
            _output.Write(arr, 0, arr.Length); // throws IOException once the fd is closed -> caller's loop exits
        }
    }

    public void Dispose()
    {
        try { _input.Close(); } catch { /* already gone */ }
        try { _output.Close(); } catch { /* already gone */ }
        try { _fd.Dispose(); } catch { /* already gone */ }
    }
}
