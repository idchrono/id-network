using System.Runtime.InteropServices;

namespace IdNet.Core.Tun;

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
        if (n < HeaderLen)
        {
            return ([], false);
        }

        var packet = new byte[n - HeaderLen];
        Buffer.BlockCopy(buf, HeaderLen, packet, 0, n - HeaderLen);
        return (packet, true);
    }
}

/// <summary>Darwin C exports for the utun data path, resolved with the standard source-generated interop
/// (<c>[LibraryImport]</c>) — NOT manual <c>NativeLibrary</c> + <c>GetDelegateForFunctionPointer</c>: on macOS 26 the
/// hand-rolled stubs were untrustworthy (<c>socket()</c> reported a failure with errno still 0, i.e. the stub
/// misread the result, and the process later crashed with a memory access violation), while the runtime's own
/// DllImport path (Kestrel's sockets) worked fine. Callable on Darwin only — <see cref="MacTun"/> guards with
/// <see cref="OperatingSystem.IsMacOS"/>.</summary>
internal static partial class DarwinSys
{
    [LibraryImport("libSystem.B.dylib")]
    internal static partial int socket(int domain, int type, int protocol);

    [LibraryImport("libSystem.B.dylib")]
    internal static partial int connect(int fd, nint address, nuint addressLength);

    [LibraryImport("libSystem.B.dylib")]
    internal static partial int getsockopt(int fd, int level, int optname, nint optval, nint optlen);

    [LibraryImport("libSystem.B.dylib")]
    internal static partial long read(int fd, nint buffer, nuint count);

    [LibraryImport("libSystem.B.dylib")]
    internal static partial long write(int fd, nint buffer, nuint count);

    [LibraryImport("libSystem.B.dylib")]
    internal static partial int close(int fd);

    // `ioctl` in libSystem is VARIADIC (`int ioctl(int, u_long, ...)`), and the source-generated
    // interop stub cannot call variadic C functions: it emits a fixed-arity call, so on arm64 the
    // callee's va_list comes out misaligned and the `...` pointer argument arrives corrupted (the
    // kernel then looks up a garbage kext-control name and fails with ENOENT). `__ioctl` is the
    // fixed-arity implementation the variadic wrapper delegates to (same kernel path, SYS_ioctl) —
    // verified on macOS 26: `ioctl` via [LibraryImport] -> ENOENT, `__ioctl` -> OK.
    [LibraryImport("libSystem.B.dylib", EntryPoint = "__ioctl")]
    internal static partial int ioctl(int fd, nuint request, nint arg);

    // __error() -> the address of the thread's errno cell
    [LibraryImport("libSystem.B.dylib")]
    internal static partial nint __error();
}

/// <summary>A real macOS TUN device: a <c>utun</c> unit created through the BSD system control socket
/// (<c>com.apple.net.utun_control</c>) — the same data path wireguard-go, OpenVPN and ziti use. No
/// NetworkExtension, no kext: a root process holds one socket whose <c>fd</c> is the tunnel. Darwin-only
/// (guarded by <see cref="OperatingSystem.IsMacOS"/>): the control socket does not exist off-macOS, so a
/// non-macOS host gets a clear "cannot create TUN" error instead of crashing.</summary>
public sealed class MacTun : ITun
{
    // ---- Darwin constants (apple/darwin-xnu bsd/net/if_utun.h + bsd/sys/kern_control.h) ----
    // AF_SYSTEM is 32 on every macOS (the 14 in the classic table is AF_LAT — never a socket domain,
    // the kernel rejects it with EAFNOSUPPORT(47)). The legacy 14 probe is kept only as a belt-and-
    // braces fallback in case a future macOS actually moves the value.
    private const int AF_SYSTEM_CURRENT = 32;
    private const int AF_SYSTEM_LEGACY = 14;
    private const int SOCK_DGRAM = 2;
    private const int SYSPROTO_CONTROL = 2;      // the control socket's protocol AND its getsockopt level
    private const int UTUN_OPT_IFNAME = 2;
    private const nuint CTLIOCGINFO = 0xC0644E03; // _IOWR('N', 3, struct ctl_info)
    private const string UtunControlName = "com.apple.net.utun_control";
    private const int CtlNameMax = 96;           // MAX_KCTL_NAME
    private const int CtlInfoSize = 4 + CtlNameMax; // struct ctl_info = { u32 ctl_id; char ctl_name[96]; }
    // sizeof(struct sockaddr_ctl) on current macOS: sc_len(1)+sc_family(1)+ss_sysaddr(2)+sc_id(4)+sc_unit(4)+sc_reserved[5](20) = 32.
    // (The classic 24-byte layout with sc_reserved[3] is rejected by connect() with EINVAL — the kernel checks sc_len.)
    private const int SockaddrCtlLen = 32;        // struct sockaddr_ctl
    private const int ReadMtu = 65_535;           // max IPv4 packet; +4 header in the read buffer

    public string Name { get; }
    private int _fd;                 // -1 once disposed (Interlocked-guarded)
    private readonly object _writeLock = new();

    public MacTun()
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new Exception("utun is macOS-only (is this running on Darwin?)");
        }

        // 1. open the utun control socket — AF_SYSTEM is 32 on all macOS; the 14 probe is a fallback
        //    for a hypothetical future renumbering (14 = AF_LAT today, and fails with EAFNOSUPPORT).
        int fd = -1, af = AF_SYSTEM_CURRENT;
        foreach (var candidate in new[] { AF_SYSTEM_CURRENT, AF_SYSTEM_LEGACY })
        {
            fd = DarwinSys.socket(candidate, SOCK_DGRAM, SYSPROTO_CONTROL);
            if (fd >= 0) { af = candidate; break; }
        }
        if (fd < 0)
        {
            throw new Exception($"cannot create utun control socket (errno={Errno()}; tried AF_SYSTEM {AF_SYSTEM_CURRENT} and {AF_SYSTEM_LEGACY})");
        }

        try
        {
            // 2. discover the control's numeric id — struct ctl_info is { u32 ctl_id; char ctl_name[96]; }:
            //    the name goes at offset 4 (zeroed by AllocHGlobal), the id comes back at offset 0.
            int ctlId;
            nint info = Marshal.AllocHGlobal(CtlInfoSize);
            try
            {
                var nameBytes = System.Text.Encoding.ASCII.GetBytes(UtunControlName);
                if (nameBytes.Length >= CtlNameMax)
                {
                    throw new Exception("utun control name is longer than MAX_KCTL_NAME");
                }

                Marshal.Copy(nameBytes, 0, info + 4, nameBytes.Length);
                if (DarwinSys.ioctl(fd, CTLIOCGINFO, info) < 0)
                {
                    throw new Exception($"CTLIOCGINFO on the utun control failed (errno={Errno()}; need root, or not on macOS)");
                }

                ctlId = Marshal.ReadInt32(info); // little-endian on x86_64 and arm64
            }
            finally { Marshal.FreeHGlobal(info); }

            // 3. connect with sc_unit 0 -> the kernel allocates a free utunN; this fd becomes the data path
            var sa = new byte[SockaddrCtlLen];
            sa[0] = (byte)SockaddrCtlLen;         // sc_len
            sa[1] = (byte)af;                     // sc_family (the value the kernel accepted above)
            sa[2] = (byte)(af & 0xFF);            // ss_sysaddr (little-endian u16)
            sa[3] = (byte)((af >> 8) & 0xFF);
            sa[4] = (byte)ctlId; sa[5] = (byte)(ctlId >> 8); sa[6] = (byte)(ctlId >> 16); sa[7] = (byte)(ctlId >> 24); // sc_id
            // sc_unit (bytes 8..11) = 0 -> auto-allocate; sc_reserved (12..31) = 0
            var saHandle = GCHandle.Alloc(sa, GCHandleType.Pinned);
            try
            {
                if (DarwinSys.connect(fd, saHandle.AddrOfPinnedObject(), (nuint)SockaddrCtlLen) < 0)
                {
                    throw new Exception($"connect() to the utun control failed (errno={Errno()}; need root to create a utun)");
                }
            }
            finally { saHandle.Free(); }

            Name = ReadIfName(fd);
            _fd = fd;
        }
        catch
        {
            DarwinSys.close(fd);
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
            if (DarwinSys.getsockopt(fd, SYSPROTO_CONTROL, UTUN_OPT_IFNAME, buf, len) < 0)
            {
                throw new Exception($"cannot read the utun interface name (errno={Errno()}; getsockopt UTUN_OPT_IFNAME failed)");
            }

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
        var pinned = GCHandle.Alloc(buf, GCHandleType.Pinned); // pin once: every read lands in the same buffer (a Normal handle makes AddrOfPinnedObject throw)
        var ptr = pinned.AddrOfPinnedObject();
        try
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _fd) >= 0)
            {
                long n = DarwinSys.read(_fd, ptr, (nuint)buf.Length);
                if (n < 0)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _fd) < 0)
                    {
                        break; // device closed -> exit
                    }

                    Thread.Sleep(1); // EINTR / transient — keep going until the fd is closed
                    continue;
                }
                var (packet, valid) = UtunFraming.Strip(buf, (int)n);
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
        var pinned = GCHandle.Alloc(framed, GCHandleType.Pinned); // a Normal handle makes AddrOfPinnedObject throw on every write
        try
        {
            lock (_writeLock)
            {
                if (Volatile.Read(ref _fd) < 0)
                {
                    throw new ObjectDisposedException(nameof(MacTun));
                }

                if (DarwinSys.write(_fd, pinned.AddrOfPinnedObject(), (nuint)framed.Length) != framed.Length)
                {
                    throw new Exception("utun write failed (device closed or queue full)");
                }
            }
        }
        finally { pinned.Free(); }
    }

    public void Dispose()
    {
        int fd = Interlocked.Exchange(ref _fd, -1); // closing unblocks the reader's read()
        if (fd >= 0)
        {
            DarwinSys.close(fd);
        }
    }

    /// <summary>The last native error code ("?" when unreadable) — turns "the syscall failed" into WHICH error.</summary>
    private static string Errno()
    {
        nint p = DarwinSys.__error();
        return p == 0 ? "?" : Marshal.ReadInt32(p).ToString();
    }
}
