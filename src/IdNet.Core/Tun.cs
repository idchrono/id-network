using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace IdNet.Core;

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
                await onPacket(pkt, pkt.Length, ct).ConfigureAwait(false);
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

    [DllImport("libc", SetLastError = true)] private static extern int open(string pathname, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, nuint request, byte[] ifr);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, byte[] buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte[] buf, nuint count);

    public string Name { get; }
    private int _fd;                 // -1 once disposed (Interlocked-guarded)
    private readonly object _writeLock = new();

    /// <param name="desiredName">Interface name (kernel assigns an index if it ends in %d).</param>
    public LinuxTun(string desiredName = "idnet%d")
    {
        // O_RDWR only. We deliberately omit O_CLOEXEC (its value is arch-specific and easy to get wrong;
        // leaking the fd across exec is irrelevant here) so an incorrect flag bit can't corrupt open().
        int fd = open("/dev/net/tun", O_RDWR);
        if (fd < 0) throw new TunException(Marshal.GetLastWin32Error(), "open /dev/net/tun failed (need root/CAP_NET_ADMIN?)");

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

    /// <summary>Translate common TUNSETIFF errno values into an actionable hint.</summary>
    private static string Describe(int err) => err switch
    {
        1 => "EPERM — not permitted: need root or CAP_NET_ADMIN (a container must run with --cap-add=NET_ADMIN)",
        2 => "ENOENT — /dev/net/tun missing",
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
        const int Mtu = 65_535; // upper bound for a single IP packet handed up by the stack
        var buf = new byte[Mtu];
        while (!ct.IsCancellationRequested && Volatile.Read(ref _fd) >= 0)
        {
            int n = (int)read(_fd, buf, Mtu);
            if (n < 0)
            {
                const int EINTR = 4;
                if (Marshal.GetLastWin32Error() == EINTR && !ct.IsCancellationRequested && Volatile.Read(ref _fd) >= 0) continue;
                break; // device closed -> exit cleanly
            }
            if (n == 0) { Thread.Sleep(1); continue; }

            var copy = new byte[n];
            Buffer.BlockCopy(buf, 0, copy, 0, n);
            try { onPacket(copy, n, ct).AsTask().GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { break; }
        }
    }

    public void Write(ReadOnlySpan<byte> ipPacket)
    {
        var arr = ipPacket.ToArray(); // P/Invoke needs a managed array here
        lock (_writeLock)
        {
            if (Volatile.Read(ref _fd) < 0) throw new ObjectDisposedException(nameof(LinuxTun));
            if ((int)write(_fd, arr, (nuint)arr.Length) != arr.Length)
                throw new TunException(Marshal.GetLastWin32Error(), "tun write failed");
        }
    }

    public void Dispose()
    {
        int fd = Interlocked.Exchange(ref _fd, -1); // closing unblocks the reader's read() with EBADF
        if (fd >= 0) close(fd);
    }
}

public sealed class TunException(int errno, string message) : Exception($"{message}: errno={errno}");
