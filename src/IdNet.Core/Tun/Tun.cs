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
    // libc (Linux; values identical on x86_64 and arm64, as LinuxAppScopeWatcher relies on)
    private const int O_RDWR = 0x2;
    private const int O_CLOEXEC = 0x80000;          // octal 02000000
    private const int EFD_NONBLOCK = 0x800;         // O_NONBLOCK
    private const int EFD_CLOEXEC = 0x80000;        // O_CLOEXEC
    private const short POLLIN = 0x1;
    private const short POLLERR = 0x8;
    private const short POLLHUP = 0x10;
    private const short POLLNVAL = 0x20;
    private const int EINTR = 4;
    private static readonly nuint TUNSETIFF = 0x400454CA;   // _IOW('T', 202, int)
    private const ushort IFF_TUN = 0x0001;
    private const ushort IFF_NO_PI = 0x1000;        // raw IP packets only (no extra protocol-info header)
    private const int MtuMax = 65_535;              // upper bound for a single IP packet handed up by the stack: read-buffer cap and sysfs-unreadable fallback size
    private static readonly TimeSpan ReaderJoinTimeout = TimeSpan.FromSeconds(2);
    private static readonly byte[] WakeValue = BitConverter.GetBytes(1UL); // the eventfd counter increment, native byte order

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", SetLastError = true)] private static extern int open(string pathname, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, nuint request, byte[] ifr);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, byte[] buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte[] buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern int eventfd(uint initval, int flags);
    [DllImport("libc", SetLastError = true)] private static extern unsafe int poll(PollFd* fds, nuint nfds, int timeout);

    public string Name { get; }
    private int _fd;                 // -1 once closed (set under _writeLock by CloseDescriptors)
    private int _wakeFd;             // eventfd polled next to _fd: Wake() interrupts the reader's poll; -1 once closed
    private int _stopping;           // 1 once Dispose started: the reader leaves and closing is due
    private int _disposed;           // Dispose runs once
    private int _closed;             // CloseDescriptors runs once
    private Task? _reader;           // the reader Dispose joins before closing the descriptors
    private int _readerThreadId;     // the reader's managed thread, 0 once it stops (ids are recycled): a Dispose from inside onPacket must not join itself
    private readonly object _writeLock = new();
    private readonly Action<string>? _diag; // optional diag sink (wired to AppLog.Debug by hosts; null = silent)

    /// <summary>Test seam (spec #408): a device over an already-open descriptor (e.g. a pipe's read end) — no
    /// /dev/net/tun, no root. Takes ownership of <paramref name="fd"/> and creates its own wake eventfd.</summary>
    internal LinuxTun(int fd, string name, Action<string>? diag = null)
    {
        _diag = diag;
        Name = name;
        _wakeFd = CreateWakeFd(fd);
        _fd = fd;
    }

    /// <param name="desiredName">Interface name (kernel assigns an index if it ends in %d).</param>
    /// <param name="diag">Receives diagnostic lines (e.g. read-buffer resizes); hosts log them at debug level.</param>
    public LinuxTun(string desiredName = "idnet%d", Action<string>? diag = null)
    {
        _diag = diag;
        // Close-on-exec: a process spawned while the device is open (the non-service self-update starts its successor
        // before this instance tears down) must not inherit the descriptor and keep the device alive.
        int fd = open("/dev/net/tun", O_RDWR | O_CLOEXEC);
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
        _wakeFd = CreateWakeFd(fd);
        _fd = fd;
    }

    /// <summary>The wake eventfd for the reader's poll. The reader never runs without a way to wake it: on failure the
    /// device descriptor is closed and the open fails.</summary>
    private static int CreateWakeFd(int fd)
    {
        int wakeFd = eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC);
        if (wakeFd < 0)
        {
            // Capture errno BEFORE close() — a successful close overwrites it with 0.
            int err = Marshal.GetLastWin32Error();
            close(fd);
            throw new TunException(err, $"eventfd for the tun reader's wakeup failed ({Describe(err)})");
        }

        return wakeFd;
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

    public Task RunAsync(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct)
    {
        // Blocking poll()/read() needs a dedicated OS thread so it never starves the ThreadPool. The task is published
        // before it starts, so a Dispose that runs while the reader may already poll always sees it and joins it.
        var reader = new Task(() => ReaderLoop(onPacket, ct), CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach);
        Interlocked.Exchange(ref _reader, reader);
        reader.Start(TaskScheduler.Default);
        return reader;
    }

    private void ReaderLoop(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct)
    {
        int myThreadId = Environment.CurrentManagedThreadId;
        Volatile.Write(ref _readerThreadId, myThreadId);
        try
        {
            // Spec #408: a close() from another thread does not abort a read() already blocked on the descriptor (the
            // parked call keeps the device attached), so the reader polls the device next to a wake eventfd instead.
            // Disposed before the finally below closes the descriptors, so no late callback writes into a closed one.
            using var wakeOnCancel = ct.Register(Wake);
            ReadUntilStopped(onPacket, ct);
        }
        finally
        {
            // The runtime recycles managed thread ids: clear only our own (a newer reader may already have published
            // its own), so a stale id can never make a Dispose skip the join of a fresh reader.
            Interlocked.CompareExchange(ref _readerThreadId, 0, myThreadId);
            if (Volatile.Read(ref _stopping) != 0)
            {
                CloseDescriptors(); // Dispose gave up waiting for us (or ran before we started): the descriptors close here
            }
        }
    }

    private void ReadUntilStopped(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct)
    {
        // Size the buffer from the interface's actual MTU (+4 B headroom); fall back to the full 65 535 when sysfs is unreadable.
        var buf = new byte[TryReadInterfaceMtu(Name, out var mtu) ? BufferSizeForMtu(mtu) : MtuMax];
        var drain = new byte[sizeof(ulong)];
        var warnedFullBuffer = false;
        while (Volatile.Read(ref _stopping) == 0 && !ct.IsCancellationRequested)
        {
            int fd = Volatile.Read(ref _fd);
            int wakeFd = Volatile.Read(ref _wakeFd);
            if (fd < 0 || wakeFd < 0)
            {
                break;
            }

            if (PollTwo(fd, wakeFd, out short tunEvents, out short wakeEvents) < 0)
            {
                if (Marshal.GetLastWin32Error() == EINTR)
                {
                    continue;
                }

                break; // poll itself failed -> exit cleanly
            }

            if ((wakeEvents & (POLLERR | POLLHUP | POLLNVAL)) != 0)
            {
                break; // the wake descriptor itself is unusable -> never spin on it
            }

            if (wakeEvents != 0)
            {
                // Woken by Dispose or the token: the loop condition ends the reader. A stale wake (a token cancelled
                // under an earlier RunAsync) is drained and the reader polls on.
                _ = read(wakeFd, drain, (nuint)drain.Length);
                continue;
            }

            if ((tunEvents & (POLLERR | POLLHUP | POLLNVAL)) != 0)
            {
                break; // device deleted or hung up -> RunAsync completes and the engine's tunnel-death watcher reconnects
            }

            if ((tunEvents & POLLIN) == 0)
            {
                continue;
            }

            // The reader is the only consumer, so this read returns at once; the descriptor stays blocking for Write.
            int n = (int)read(fd, buf, (nuint)buf.Length);
            if (n < 0)
            {
                if (Marshal.GetLastWin32Error() == EINTR)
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

    /// <summary>Wakes, joins (2 s) and only then closes: the last close of a non-persistent TUN descriptor makes the
    /// kernel remove the interface. Idempotent.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _stopping, 1); // full fence: a reader published after this sees it before its first poll
        Wake();

        // Join the reader unless this is its own thread (a Dispose from inside onPacket would wait for itself; that
        // thread is not in poll/read, so closing here is safe). Bounded — a callback stuck past 2 s keeps the reader.
        var readerEnded = true;
        if (Volatile.Read(ref _reader) is { } reader && Volatile.Read(ref _readerThreadId) != Environment.CurrentManagedThreadId)
        {
            try { readerEnded = reader.Wait(ReaderJoinTimeout); } catch { /* it ended with a fault — the pump watcher's to report */ }
        }

        if (readerEnded)
        {
            CloseDescriptors();
        }
        else
        {
            _diag?.Invoke("tun: reader still busy after 2 s — the device closes when it returns");
        }
    }

    /// <summary>Interrupts the reader's poll. Under <see cref="_writeLock"/> and only while the eventfd is open, so a late
    /// cancellation callback never writes into a closed (or reused) descriptor number.</summary>
    private void Wake()
    {
        lock (_writeLock)
        {
            int fd = Volatile.Read(ref _wakeFd);
            if (fd >= 0)
            {
                _ = write(fd, WakeValue, (nuint)WakeValue.Length);
            }
        }
    }

    /// <summary>Closes the device and the wake eventfd, once. Under <see cref="_writeLock"/>, so a concurrent
    /// <see cref="Write"/> never touches a closed or reused descriptor number.</summary>
    private void CloseDescriptors()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        lock (_writeLock)
        {
            int fd = Interlocked.Exchange(ref _fd, -1);
            if (fd >= 0)
            {
                close(fd);
            }

            int wakeFd = Interlocked.Exchange(ref _wakeFd, -1);
            if (wakeFd >= 0)
            {
                close(wakeFd);
            }
        }
    }

    private static unsafe int PollTwo(int fd, int wakeFd, out short tunEvents, out short wakeEvents)
    {
        var fds = stackalloc PollFd[2];
        fds[0] = new PollFd { Fd = fd, Events = POLLIN };
        fds[1] = new PollFd { Fd = wakeFd, Events = POLLIN };
        int rc = poll(fds, 2, -1); // no timeout: the eventfd wakes it; nfds_t is unsigned long
        tunEvents = fds[0].Revents;
        wakeEvents = fds[1].Revents;
        return rc;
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

