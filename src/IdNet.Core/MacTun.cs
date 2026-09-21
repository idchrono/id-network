using System.Runtime.InteropServices;

namespace IdNet.Core;

/// <summary>The 4-byte header the macOS utun control socket prepends to every packet: <c>[0,0,0,AF]</c>,
/// <c>AF</c> = AF_INET(2)/AF_INET6(30). Pure logic (no syscalls) so it is unit-testable off-macOS.</summary>
internal static class UtunFraming
{
    public const int HeaderLen = 4;
    public const int AF_INET = 2;
    public const int AF_INET6 = 30;

    public static int FamilyFor(byte[] ipPacket) => (ipPacket[0] >> 4) == 6 ? AF_INET6 : AF_INET;

    /// <summary>Prepend the 4-byte header; the family byte is derived from the packet's IP version nibble.</summary>
    public static byte[] Prepend(byte[] ipPacket)
    {
        var framed = new byte[ipPacket.Length + HeaderLen];
        framed[3] = (byte)FamilyFor(ipPacket);
        Buffer.BlockCopy(ipPacket, 0, framed, HeaderLen, ipPacket.Length);
        return framed;
    }

    /// <summary>Strip the 4-byte header from a read; <c>Valid</c> is false when fewer than 4 bytes arrived (short/closing).</summary>
    public static (byte[] Packet, bool Valid) Strip(byte[] buf, int n)
    {
        if (n < HeaderLen) return ([], false);
        var packet = new byte[n - HeaderLen];
        Buffer.BlockCopy(buf, HeaderLen, packet, 0, n - HeaderLen);
        return (packet, true);
    }
}

/// <summary>A real macOS TUN device: a <c>utun</c> unit created through the BSD system control socket
/// (<c>com.apple.net.utun_control</c>) — the same data path wireguard-go, OpenVPN and ziti use. No
/// NetworkExtension, no kext: a root process holds one socket whose <c>fd</c> is the tunnel. Compiled
/// everywhere but only runs on Darwin (the control socket does not exist off-macOS; it throws a clear
/// error so a non-macOS host degrades to "cannot create TUN" instead of crashing).</summary>
public sealed class MacTun : ITun
{
    // ---- Darwin constants (apple/darwin-xnu bsd/net/if_utun.h + sys/sockio.h) ----
    private const int AF_SYSTEM = 14;
    private const int SOCK_DGRAM = 2;
    private const int SYSPROTO_CONTROL = 2;      // the control socket's protocol AND its getsockopt level
    private const int UTUN_OPT_IFNAME = 2;
    private const nuint CTLIOCGINFO = 0xC0404106; // _IOWR('A', 6, struct ctl_info)
    private const string UtunControlName = "com.apple.net.utun_control";
    private const int CtlNameMax = 256;           // struct ctl_info = char[256] + int id = 260 bytes
    private const int SockaddrCtlLen = 24;        // struct sockaddr_ctl
    private const int ReadMtu = 65_535;           // max IPv4 packet; +4 header in the read buffer

    // ---- C ABI (resolved by name so the library name can vary across libc/libSystem — same pattern as the tray) ----
    private delegate int SocketFn(int domain, int type, int protocol);
    private delegate int ConnectFn(int fd, nint sockaddr, int addrlen);
    private delegate int GetSockoptFn(int fd, int level, int optname, nint optval, nint optlen);
    private delegate int ReadFn(int fd, nint buf, nuint count);
    private delegate int WriteFn(int fd, nint buf, nuint count);
    private delegate int CloseFn(int fd);
    private delegate int IoctlFn(int fd, nuint request, nint arg);
    private delegate nint ErrnoFn(); // __error() on macOS -> int* (the errno location)

    private static readonly string[] LibCandidates = ["libc", "libSystem", "libSystem.B.dylib"];

    private readonly SocketFn _socket;
    private readonly ConnectFn _connect;
    private readonly GetSockoptFn _getsockopt;
    private readonly ReadFn _read;
    private readonly WriteFn _write;
    private readonly CloseFn _close;
    private readonly IoctlFn _ioctl;
    private readonly ErrnoFn? _errno;   // null off-Darwin (no __error export) — error text then carries no errno

    public string Name { get; }
    private int _fd;                 // -1 once disposed (Interlocked-guarded)
    private readonly object _writeLock = new();

    public MacTun()
    {
        var lib = LoadLib();
        _socket = Get<SocketFn>(lib, "socket");
        _connect = Get<ConnectFn>(lib, "connect");
        _getsockopt = Get<GetSockoptFn>(lib, "getsockopt");
        _read = Get<ReadFn>(lib, "read");
        _write = Get<WriteFn>(lib, "write");
        _close = Get<CloseFn>(lib, "close");
        _ioctl = Get<IoctlFn>(lib, "ioctl");
        _errno = TryGet<ErrnoFn>(lib, "__error"); // best effort: the export only exists on Darwin

        // 1. open the utun control socket
        int fd = _socket(AF_SYSTEM, SOCK_DGRAM, SYSPROTO_CONTROL);
        if (fd < 0) throw new Exception($"cannot create utun control socket (errno={Errno()}; macOS-only, is this running on Darwin?)");

        try
        {
            // 2. discover the control's numeric id
            int ctlId;
            nint info = Marshal.AllocHGlobal(CtlNameMax + 4);
            try
            {
                var nameBytes = System.Text.Encoding.ASCII.GetBytes(UtunControlName);
                Marshal.Copy(nameBytes, 0, info, nameBytes.Length);
                if (_ioctl(fd, CTLIOCGINFO, info) < 0)
                    throw new Exception($"CTLIOCGINFO on the utun control failed (errno={Errno()}; need root, or not on macOS)");
                ctlId = Marshal.ReadInt32(info, CtlNameMax); // little-endian on x86_64 and arm64
            }
            finally { Marshal.FreeHGlobal(info); }

            // 3. connect with sc_unit 0 -> the kernel allocates a free utunN; this fd becomes the data path
            var sa = new byte[SockaddrCtlLen];
            sa[0] = (byte)SockaddrCtlLen;         // sc_len
            sa[1] = (byte)AF_SYSTEM;              // sc_family
            sa[2] = (byte)(AF_SYSTEM & 0xFF);     // ss_sysaddr (little-endian u16)
            sa[3] = (byte)((AF_SYSTEM >> 8) & 0xFF);
            sa[4] = (byte)ctlId; sa[5] = (byte)(ctlId >> 8); sa[6] = (byte)(ctlId >> 16); sa[7] = (byte)(ctlId >> 24); // sc_id
            // sc_unit (bytes 8..11) = 0 -> auto-allocate; sc_reserved (12..23) = 0
            var saHandle = GCHandle.Alloc(sa);
            try
            {
                if (_connect(fd, saHandle.AddrOfPinnedObject(), SockaddrCtlLen) < 0)
                    throw new Exception($"connect() to the utun control failed (errno={Errno()}; need root to create a utun)");
            }
            finally { saHandle.Free(); }

            Name = ReadIfName(fd);
            _fd = fd;
        }
        catch
        {
            _close(fd);
            throw;
        }
    }

    private string ReadIfName(int fd)
    {
        nint buf = Marshal.AllocHGlobal(64);
        nint len = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.WriteInt32(len, 64);
            if (_getsockopt(fd, SYSPROTO_CONTROL, UTUN_OPT_IFNAME, buf, len) < 0)
                throw new Exception($"cannot read the utun interface name (errno={Errno()}; getsockopt UTUN_OPT_IFNAME failed)");
            return Marshal.PtrToStringAnsi(buf) ?? "";
        }
        finally { Marshal.FreeHGlobal(buf); Marshal.FreeHGlobal(len); }
    }

    public Task RunAsync(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct) =>
        // Blocking read() needs a dedicated OS thread so it never starves the ThreadPool.
        Task.Factory.StartNew(() => ReaderLoop(onPacket, ct), CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

    private void ReaderLoop(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct)
    {
        var buf = new byte[ReadMtu + UtunFraming.HeaderLen];
        var pinned = GCHandle.Alloc(buf); // pin once: every read lands in the same buffer
        var ptr = pinned.AddrOfPinnedObject();
        try
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _fd) >= 0)
            {
                int n = _read(_fd, ptr, (nuint)buf.Length);
                if (n < 0)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _fd) < 0) break; // device closed -> exit
                    Thread.Sleep(1); // EINTR / transient — keep going until the fd is closed
                    continue;
                }
                var (packet, valid) = UtunFraming.Strip(buf, n);
                if (!valid) { Thread.Sleep(1); continue; } // 0-byte / short read
                try { onPacket(packet, packet.Length, ct).AsTask().GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally { pinned.Free(); }
    }

    public void Write(ReadOnlySpan<byte> ipPacket)
    {
        var framed = UtunFraming.Prepend(ipPacket.ToArray());
        var pinned = GCHandle.Alloc(framed);
        try
        {
            lock (_writeLock)
            {
                if (Volatile.Read(ref _fd) < 0) throw new ObjectDisposedException(nameof(MacTun));
                if (_write(_fd, pinned.AddrOfPinnedObject(), (nuint)framed.Length) != framed.Length)
                    throw new Exception("utun write failed (device closed or queue full)");
            }
        }
        finally { pinned.Free(); }
    }

    public void Dispose()
    {
        int fd = Interlocked.Exchange(ref _fd, -1); // closing unblocks the reader's read()
        if (fd >= 0) _close(fd);
    }

    private static IntPtr LoadLib()
    {
        foreach (var name in LibCandidates)
            if (NativeLibrary.TryLoad(name, out var h)) return h;
        throw new Exception("cannot load the C library to drive a utun (tried: " + string.Join(", ", LibCandidates) + ")");
    }

    private static T Get<T>(IntPtr lib, string exportName) where T : class
    {
        var ptr = NativeLibrary.GetExport(lib, exportName);
        if (ptr == 0) throw new Exception($"'{exportName}' not found in the C library");
        return Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }

    private static T? TryGet<T>(IntPtr lib, string exportName) where T : class
    {
        var ptr = NativeLibrary.GetExport(lib, exportName);
        return ptr == 0 ? null : Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }

    /// <summary>The last native error code (0 = none / unavailable) — turns "the syscall failed" into WHICH error.</summary>
    private string Errno()
    {
        var e = _errno;
        if (e is null) return "?";
        nint p = e();
        return p == 0 ? "?" : Marshal.ReadInt32(p).ToString();
    }
}
