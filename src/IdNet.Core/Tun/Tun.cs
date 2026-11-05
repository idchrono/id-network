using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace IdNet.Core.Tun;

/// <summary>A virtual network interface that carries raw IPv4/IPv6 packets (layer 3, no Ethernet header).</summary>
public interface ITun : IDisposable
{
    string Name { get; }

    /// <summary>Read IP packets from the device until cancelled or closed. The callback receives a fresh buffer.</summary>
    Task RunAsync(Func<byte[], int /*length*/, CancellationToken, ValueTask> onPacket, CancellationToken ct);

    /// <summary>Write one IP packet to the device (delivered into the local network stack).</summary>
    void Write(ReadOnlySpan<byte> ipPacket);
}

/// <summary>In-memory TUN pair for tests and single-host experiments — no root required. Writing to one
/// end makes the packet readable on the other, exactly like a real point-to-point link.</summary>
public sealed class LoopbackTun : ITun
{
    private readonly Channel<byte[]> _inbound = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private Channel<byte[]>? _peer;

    public string Name { get; }
    internal LoopbackTun(string name) => Name = name;

    public static (LoopbackTun A, LoopbackTun B) CreatePair()
    {
        var a = new LoopbackTun("idnet-a");
        var b = new LoopbackTun("idnet-b");
        a._peer = b._inbound;
        b._peer = a._inbound;
        return (a, b);
    }

    public void Write(ReadOnlySpan<byte> ipPacket) => _peer?.Writer.TryWrite(ipPacket.ToArray());

    public async Task RunAsync(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct)
    {
        try
        {
            await foreach (var pkt in _inbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await onPacket(pkt, pkt.Length, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* normal shutdown */ }
    }

    public void Dispose() => _inbound.Writer.TryComplete();
}

/// <summary>Real Linux TUN device via /dev/net/tun + the TUNSETIFF ioctl. Requires CAP_NET_ADMIN.</summary>
public sealed class LinuxTun : ITun
{
    private const int O_RDWR = 0x2;
    private const int O_CLOEXEC = 0x200_000;        // octal 02000000 on glibc (x86_64/aarch64)
    private static readonly nuint TUNSETIFF = 0x400454CA;   // _IOW('T', 202, int)
    private const ushort IFF_TUN = 0x0001;
    private const ushort IFF_NO_PI = 0x1000;        // raw IP packets only (no extra protocol-info header)
    private const int MtuMax = 65_535;              // upper bound for a single IP packet handed up by the stack: read-buffer cap and sysfs-unreadable fallback size

    [DllImport("libc", SetLastError = true)] private static extern int open(string pathname, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, nuint request, byte[] ifr);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, byte[] buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte[] buf, nuint count);

    public string Name { get; }
    private int _fd;                 // -1 once disposed (Interlocked-guarded)
    private readonly object _writeLock = new();
    private readonly Action<string>? _diag; // optional diag sink (wired to AppLog.Debug by hosts; null = silent)

    /// <param name="desiredName">Interface name (kernel assigns an index if it ends in %d).</param>
    /// <param name="diag">Receives diagnostic lines (e.g. read-buffer resizes); hosts log them at debug level.</param>
    public LinuxTun(string desiredName = "idnet%d", Action<string>? diag = null)
    {
        _diag = diag;
        // O_RDWR only. We deliberately omit O_CLOEXEC (its value is arch-specific and easy to get wrong;
        // leaking the fd across exec is irrelevant here) so an incorrect flag bit can't corrupt open().
        int fd = open("/dev/net/tun", O_RDWR);
        if (fd < 0)
        {
            int err = Marshal.GetLastWin32Error();
            throw new TunException(err, $"open /dev/net/tun failed ({Describe(err)})");
        }

        var ifr = new byte[40]; // struct ifreq: char ifr_name[16] @0, short ifr_flags @16
        var nameBytes = System.Text.Encoding.ASCII.GetBytes(desiredName);
        Buffer.BlockCopy(nameBytes, 0, ifr, 0, Math.Min(nameBytes.Length, 15));

        ushort flags = IFF_TUN | IFF_NO_PI;
        ifr[16] = (byte)(flags & 0xFF);
        ifr[17] = (byte)(flags >> 8);

        int rc = ioctl(fd, TUNSETIFF, ifr);
        if (rc < 0)
        {
            // Capture errno BEFORE close() — a successful close overwrites it with 0.
            int err = Marshal.GetLastWin32Error();
            close(fd);
            throw new TunException(err, $"TUNSETIFF ioctl failed on fd={fd} ({Describe(err)})");
        }

        int nul = Array.IndexOf(ifr, (byte)0, 0, 16);
        Name = System.Text.Encoding.ASCII.GetString(ifr, 0, nul < 0 ? 16 : nul);
        _fd = fd;
    }

    /// <summary>Translate common TUN open/TUNSETIFF errno values into an actionable hint.</summary>
    internal static string Describe(int err) => err switch
    {
        1 => "EPERM — not permitted: need root or CAP_NET_ADMIN",
        2 => "ENOENT — /dev/net/tun missing (try: sudo modprobe tun)",
        9 => "EBADF — bad device handle",
        13 => "EACCES — permission denied on the tun device node",
        19 => "ENODEV — 'tun' kernel module not loaded (try: sudo modprobe tun)",
        22 => "EINVAL — invalid interface name/flags for TUNSETIFF",
        _ => $"errno={err}",
    };

    public Task RunAsync(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct) =>
        // Blocking read() needs a dedicated OS thread so it never starves the ThreadPool.
        Task.Factory.StartNew(() => ReaderLoop(onPacket, ct), CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

    private void ReaderLoop(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct)
    {
        // Size the buffer from the interface's actual MTU (+4 B headroom); fall back to the full 65 535 when sysfs is unreadable.
        var buf = new byte[TryReadInterfaceMtu(Name, out var mtu) ? BufferSizeForMtu(mtu) : MtuMax];
        var warnedFullBuffer = false;
        while (!ct.IsCancellationRequested && Volatile.Read(ref _fd) >= 0)
        {
            int n = (int)read(_fd, buf, (nuint)buf.Length);
            if (n < 0)
            {
                const int EINTR = 4;
                if (Marshal.GetLastWin32Error() == EINTR && !ct.IsCancellationRequested && Volatile.Read(ref _fd) >= 0)
                {
                    continue;
                }

                break; // device closed -> exit cleanly
            }
            if (n == 0) { Thread.Sleep(1); continue; }

            var copy = new byte[n];
            Buffer.BlockCopy(buf, 0, copy, 0, n);
            try { onPacket(copy, n, ct).AsTask().GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { break; }

            if (n == buf.Length)
            {
                // A full-buffer read may mean the datagram was truncated: re-query sysfs once and grow if the MTU outgrew the buffer.
                if (TryReadInterfaceMtu(Name, out var newMtu))
                {
                    int newSize = BufferSizeForMtu(newMtu);
                    if (newSize > buf.Length)
                    {
                        _diag?.Invoke($"tun read buffer resized {buf.Length} -> {newSize}");
                        buf = new byte[newSize]; // subsequent packets arrive whole; the delivered one was already handed up
                    }
                }
                else if (!warnedFullBuffer)
                {
                    warnedFullBuffer = true; // sysfs unreadable: keep the current buffer, warn once
                    _diag?.Invoke($"tun read filled the whole {buf.Length}-byte buffer but the interface MTU is unreadable — packets may be truncated");
                }
            }
        }
    }

    /// <summary>Read-buffer size for an interface MTU: +4 B headroom, clamped to [128, <see cref="MtuMax"/>].</summary>
    internal static int BufferSizeForMtu(int mtu) => Math.Clamp(mtu + 4, 128, MtuMax);

    /// <summary>Reads and parses <c>/sys/class/net/&lt;name&gt;/mtu</c> (plain text, no ioctl). Any read/parse failure → false.</summary>
    internal static bool TryReadInterfaceMtu(string name, out int mtu) => TryReadMtuFile($"/sys/class/net/{name}/mtu", out mtu);

    /// <summary>Parse half of <see cref="TryReadInterfaceMtu"/> against an explicit path (internal seam for tests without root).</summary>
    internal static bool TryReadMtuFile(string path, out int mtu)
    {
        mtu = 0;
        try
        {
            var text = File.ReadAllText(path).Trim();
            if (!int.TryParse(text, out var parsed) || parsed <= 0)
            {
                return false;
            }

            mtu = parsed;
            return true;
        }
        catch
        {
            return false; // missing file, permissions, garbage content — all mean "unknown MTU"
        }
    }

    public void Write(ReadOnlySpan<byte> ipPacket)
    {
        var arr = ipPacket.ToArray(); // P/Invoke needs a managed array here
        lock (_writeLock)
        {
            if (Volatile.Read(ref _fd) < 0)
            {
                throw new ObjectDisposedException(nameof(LinuxTun));
            }

            if ((int)write(_fd, arr, (nuint)arr.Length) != arr.Length)
            {
                throw new TunException(Marshal.GetLastWin32Error(), "tun write failed");
            }
        }
    }

    public void Dispose()
    {
        int fd = Interlocked.Exchange(ref _fd, -1); // closing unblocks the reader's read() with EBADF
        if (fd >= 0)
        {
            close(fd);
        }
    }
}

public sealed class TunException(int errno, string message) : Exception($"{message}: errno={errno}");

/// <summary>An ITun stand-in usable before the real device exists: packets written to it are buffered (bounded), and
/// reads block until a real inner ITun is attached — then everything flows through. Solves Android's chicken-and-egg:
/// VpnService.Builder needs the overlay IP, but MeshNode only receives that after registering with its TUN in place.
/// Also supports hot-swapping the inner device (e.g. Android tunnel DNS reconfiguration) via <see cref="Swap"/>: the old
/// device is disposed, writes route to the new one immediately, and the reader loop picks up the new device automatically.</summary>
public sealed class DeferredTun : ITun
{
    private readonly object _gate = new();
    private readonly Queue<byte[]> _buffered = new(); // packets written before attach (bounded below)
    private const int MaxBufferedPackets = 1024;      // drop-oldest cap so a never-established tunnel can't grow memory

    private ITun? _inner;
    private TaskCompletionSource<ITun> _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;
    private int _generation; // bumped on every Swap so the reader loop detects a new inner

    public string Name { get; }
    public DeferredTun(string name) => Name = name;

    /// <summary>The real device is live: flush buffered packets into it and start forwarding. Takes ownership — Dispose() closes it.</summary>
    public void Attach(ITun inner)
    {
        lock (_gate)
        {
            if (_disposed || _inner is not null)
            {
                throw new InvalidOperationException("DeferredTun already attached or disposed");
            }

            _inner = inner;
            while (_buffered.Count > 0)
            {
                inner.Write(_buffered.Dequeue()); // preserve order of anything that arrived early
            }

            _attached.SetResult(inner);
        }
    }

    /// <summary>Hot-swap the inner device: disposes the old one, installs the new one. Writes route to the new device
    /// immediately. The reader loop in <see cref="RunAsync"/> detects the generation bump and restarts on the new inner.</summary>
    public void Swap(ITun newInner)
    {
        ITun? old;
        lock (_gate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(DeferredTun));
            }

            old = _inner;
            _inner = newInner;
            _generation++;
            _attached = new TaskCompletionSource<ITun>(TaskCreationOptions.RunContinuationsAsynchronously);
            _attached.SetResult(newInner);
        }
        try { old?.Dispose(); } catch { /* best effort */ }
    }

    public async Task RunAsync(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            int gen;
            ITun inner;
            lock (_gate) { gen = _generation; inner = _inner!; }
            if (inner is null)
            {
                inner = await _attached.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            try { await inner.RunAsync(onPacket, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch { /* inner disposed or errored — check for swap */ }
            lock (_gate)
            {
                if (_generation == gen || _disposed)
                {
                    return;
                }
            } // no swap happened → permanent exit
        }
    }

    public void Write(ReadOnlySpan<byte> ipPacket)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(DeferredTun));
            }

            if (_inner is null)
            {
                if (_buffered.Count >= MaxBufferedPackets)
                {
                    _buffered.Dequeue(); // tunnel not up yet: drop oldest rather than grow unbounded
                }

                _buffered.Enqueue(ipPacket.ToArray());
            }
            else
            {
                _inner.Write(ipPacket);
            }
        }
    }

    public void Dispose()
    {
        ITun? inner;
        lock (_gate) { if (_disposed) { return; } _disposed = true; inner = _inner; _buffered.Clear(); }
        try { inner?.Dispose(); } catch { /* best effort */ } // closing the real device unblocks its reader (and ours via delegation)
    }
}

