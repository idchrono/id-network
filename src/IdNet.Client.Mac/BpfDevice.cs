using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace IdNet.Client.Mac;

/// <summary>Which way an Ethernet frame captured by <see cref="BpfDevice"/> came from, as tagged by the
/// reader loop: <see cref="Outbound"/> is a copy of a frame this machine transmitted (the tap on the
/// WAN sees our own writes — measured, spike #2 leg (b); the caller drops those by tuple), anything
/// else is <see cref="Inbound"/>. <see cref="Unknown"/> only when the device could not resolve its own
/// interface MAC (then no frame can be recognised as ours).</summary>
internal enum BpfFrameDirection
{
    Inbound,
    Outbound,
    Unknown,
}

/// <summary>A raw Ethernet tap on one interface — the routing-bypass egress issue #19 chose after spike
/// #2 leg (b): traffic written here leaves through the NIC without consulting the routing table, so
/// the app-mode <c>/1</c> split cannot trap it, and replies come back through the same tap.
/// <para/>
/// Construction opens the first free <c>/dev/bpf{N}</c> (<c>O_RDWR | O_NONBLOCK</c> — the unbound-
/// device trick: any unit opens, <c>BIOCSETIF</c> decides where it lives), attaches it to the named
/// interface, sets <c>BIOCIMMEDIATE</c> (a read returns as soon as anything arrives) and
/// <c>BIOCSSEESENT</c> (the tap keeps seeing our own transmitted frames — explicit, not left to the
/// kernel default), and takes the read size from <c>BIOCGBLEN</c>: <em>reads must ask for exactly that
/// many bytes — a larger read fails with EINVAL on macOS 26 (measured).</em> Requires root; off macOS
/// and on any failure the constructor throws (it is not on a packet path).
/// <para/>
/// A record's payload starts at the record's own <c>bh_hdrlen</c> — <c>struct bpf_hdr</c> is 18 bytes
/// on this kernel (not the classic 26; see <see cref="TryReadRecord"/>) — and the reader loop hands
/// frames out with a <see cref="BpfFrameDirection"/> tagged against the interface's own MAC
/// (<see cref="BpfFraming.IsFrom"/>); matching flows by tuple remains the caller's job.
/// <para/>
/// Hot-path contract like <see cref="MacLocalRelay.Handle"/>: <see cref="TryTransmit"/> and
/// <see cref="RunReadLoop"/> never throw out. <see cref="Dispose"/> closes the fd — that also ends the
/// read loop ("no BPF descriptors after cleanup"). Thread-safe.</summary>
internal sealed partial class BpfDevice : IDisposable
{
    // ---- Darwin constants (net/bpf.h + machine/ioccom.h; the ioctl encoding is the spike's bpftap.py, verified there) ----
    private const int MaxDeviceUnit = 64;      // /dev/bpf0..bpf255 exist; 64 units of headroom
    private const int IfNameSize = 16;         // IFNAMSIZ
    private const int IfReqSize = 32;          // struct ifreq on macOS: ifr_name[16] + union, padded
    private const int OpenReadWrite = 0x2;     // O_RDWR
    private const int OpenNonBlock = 0x4;      // O_NONBLOCK — the read loop polls instead of sleeping in read
    private const int EINTR = 4;
    private const int EAGAIN = 35;
    private const short PollIn = 0x1;          // POLLIN
    private const uint DltEn10Mb = 0x1;        // BIOCGDLT's answer for Ethernet

    // ioctl numbers, _IOWR('B', n, size) per <net/bpf.h>:
    private const nuint BiocGbLen = 0x40044266;     // _IOR('B', 102, u_int)   — the exact read size to use
    private const nuint BiocGdlt = 0x4004426A;      // _IOR('B', 106, u_int)   — link-layer type
    private const nuint BiocSetIf = 0x8020426C;     // _IOW('B', 108, struct ifreq)
    private const nuint BiocImmediate = 0x80044270; // _IOW('B', 112, u_int)
    private const nuint BiocSeeSent = 0x80044277;   // _IOW('B', 119, u_int)

    /// <summary>The fixed part of <c>struct bpf_hdr</c> as this kernel emits it: timeval 8 (4+4) +
    /// caplen 4 + datalen 4 + hdrlen 2 = <strong>18 bytes on macOS 26</strong> (measured, spike #2 —
    /// not the classic 26). caplen sits at +8, hdrlen at +16, little-endian.</summary>
    private const int BpfHeaderFixedLen = 18;
    private const int BpfAlignment = 4; // BPF_ALIGNMENT: records advance by BPF_WORDALIGN

    private readonly Action<string> _warn;
    private readonly byte[] _interfaceMac;
    private int _fd = -1; // closed once disposed (Interlocked-guarded)

    /// <summary>Opens and attaches a <c>/dev/bpf</c> to <paramref name="interfaceName"/> (e.g. <c>en0</c>).
    /// Requires root (the opens answer EACCES without it); throws when no unit attaches to the name,
    /// when an ioctl the data path depends on fails, or when the interface is not Ethernet.
    /// <paramref name="warn"/> receives the read loop's exit reasons (default <see cref="AppLog.Warn"/>).</summary>
    internal unsafe BpfDevice(string interfaceName, Action<string>? warn = null)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("/dev/bpf is Darwin-only");
        }

        _warn = warn ?? (message => AppLog.Warn(message));
        InterfaceName = interfaceName;
        _interfaceMac = BpfFraming.LookupInterfaceAddress(interfaceName).Mac; // empty: direction stays Unknown

        Span<byte> ifreq = stackalloc byte[IfReqSize]; // zeroed; ASCII name, NUL-padded
        if (!Encoding.ASCII.TryGetBytes(interfaceName, ifreq.Slice(0, IfNameSize - 1), out _))
        {
            throw new ArgumentException($"interface name \"{interfaceName}\" does not fit IFNAMSIZ", nameof(interfaceName));
        }

        var lastErrno = 0;
        for (var unit = 0; unit < MaxDeviceUnit; unit++)
        {
            var path = $"/dev/bpf{unit}";
            var fd = Darwin.open(path, OpenReadWrite | OpenNonBlock);
            if (fd < 0)
            {
                lastErrno = Marshal.GetLastPInvokeError();
                continue;
            }

            fixed (byte* p = ifreq)
            {
                if (Darwin.ioctl(fd, BiocSetIf, (nint)p) == 0)
                {
                    _fd = fd;
                    DevicePath = path;
                    break;
                }
            }

            lastErrno = Marshal.GetLastPInvokeError();
            Darwin.close(fd);
        }

        if (_fd < 0)
        {
            throw new IOException(
                $"bpf egress: no /dev/bpf unit attached to \"{interfaceName}\" (last errno {lastErrno}; this process needs root)");
        }

        try
        {
            SetOption(BiocImmediate, 1); // reads return as soon as a packet waits (rx loop latency)
            SetOption(BiocSeeSent, 1);   // keep seeing our own transmissions: the tap covers both directions
            var bufferLength = Query(BiocGbLen);
            if (bufferLength == 0)
            {
                throw new IOException("bpf egress: BIOCGBLEN answered 0");
            }

            ReadBufferLength = unchecked((int)bufferLength);
            var dlt = Query(BiocGdlt);
            if (dlt != DltEn10Mb)
            {
                throw new IOException($"bpf egress: \"{interfaceName}\" is not Ethernet (DLT {dlt})");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The interface this tap is attached to.</summary>
    internal string InterfaceName { get; }

    /// <summary>The <c>/dev/bpf</c> unit opened (e.g. <c>/dev/bpf3</c>).</summary>
    internal string DevicePath { get; private init; } = string.Empty;

    /// <summary>The <c>BIOCGBLEN</c> buffer size — a read must ask for exactly this many bytes (a
    /// larger read is EINVAL on macOS 26, measured).</summary>
    internal int ReadBufferLength { get; private init; }

    /// <summary>This interface's own MAC, empty when it could not be resolved — the reader loop tags
    /// frames with it and callers use it with <see cref="BpfFraming.IsFrom"/>.</summary>
    internal ReadOnlyMemory<byte> InterfaceMac => _interfaceMac;

    /// <summary>Writes one complete Ethernet frame out the tap (<c>write(2)</c> on the fd). Never
    /// throws: false when the device is disposed, the frame is empty, or the kernel refused it.</summary>
    internal unsafe bool TryTransmit(ReadOnlySpan<byte> frame)
    {
        var fd = Volatile.Read(ref _fd);
        if (fd < 0 || frame.Length == 0)
        {
            return false;
        }

        try
        {
            fixed (byte* p = frame)
            {
                return Darwin.write(fd, (nint)p, (nuint)frame.Length) == frame.Length;
            }
        }
        catch
        {
            return false; // never into the packet path
        }
    }

    /// <summary>Runs the rx loop until <paramref name="cancellation"/> asks to stop or the device dies:
    /// one reader task's body, the thread is the caller's. Each BPF record's payload (a raw Ethernet
    /// frame, valid only until the callback returns — copy what you keep) goes to
    /// <paramref name="onFrame"/> with its direction tagged against this interface's MAC. Never throws
    /// out: a fault — including a callback exception — is warned and ends the loop, and so does
    /// <see cref="Dispose"/> (the blocked poll takes ≤ one timeout to take the EBADF).</summary>
    internal void RunReadLoop(CancellationToken cancellation, Action<ReadOnlySpan<byte>, BpfFrameDirection> onFrame)
    {
        try
        {
            var buffer = new byte[ReadBufferLength];
            var ownMac = _interfaceMac.AsSpan();
            while (!cancellation.IsCancellationRequested)
            {
                var arrived = ReadOnce(buffer, pollTimeoutMs: 100);
                if (arrived < 0)
                {
                    if (!cancellation.IsCancellationRequested)
                    {
                        _warn($"bpf egress: reader on {DevicePath} ended (fd closed or device fault)");
                    }

                    return;
                }

                if (arrived == 0)
                {
                    continue; // poll timeout / transient signal — loop back over the cancellation check
                }

                for (var at = 0; TryReadRecord(buffer.AsSpan(0, arrived), ref at, out var frame);)
                {
                    var direction = ownMac.Length == 0
                        ? BpfFrameDirection.Unknown
                        : BpfFraming.IsFrom(frame, ownMac) ? BpfFrameDirection.Outbound : BpfFrameDirection.Inbound;
                    onFrame(frame, direction);
                }
            }
        }
        catch (Exception ex)
        {
            _warn($"bpf egress: reader on {DevicePath} stopped: {ex.Message}");
        }
    }

    /// <summary>Waits up to <paramref name="pollTimeoutMs"/> and reads exactly <c>buffer.Length</c>
    /// bytes (which must be <see cref="ReadBufferLength"/>): positive is the byte count of whole
    /// records that arrived, 0 is "nothing yet" (timeout or a signal), −1 is terminal for this loop
    /// (disposed, an fd error, a kernel error other than EAGAIN/EINTR). The O_NONBLOCK fd is why the
    /// loop polls — a bare read would busy-spin, and this shape is what makes cancellation cheap.</summary>
    internal unsafe int ReadOnce(Span<byte> buffer, int pollTimeoutMs)
    {
        var fd = Volatile.Read(ref _fd);
        if (fd < 0 || buffer.Length != ReadBufferLength)
        {
            return -1;
        }

        PollFd input = new() { Fd = fd, Events = PollIn, Revents = 0 }; // the kernel writes revents back
        var ready = Darwin.poll((nint)(&input), 1, pollTimeoutMs);
        if (ready < 0)
        {
            return Marshal.GetLastPInvokeError() == EINTR ? 0 : -1;
        }

        if (ready == 0)
        {
            return 0;
        }

        nint n;
        fixed (byte* p = buffer)
        {
            n = Darwin.read(fd, (nint)p, (nuint)buffer.Length); // exactly BIOCGBLEN — never more (EINVAL)
        }

        if (n > 0)
        {
            return (int)n;
        }

        var errno = Marshal.GetLastPInvokeError();
        return n == 0 || errno is EAGAIN or EINTR ? 0 : -1;
    }

    /// <summary>Reads the next BPF record of a read buffer: returns its payload (which starts at the
    /// record's own <c>bh_hdrlen</c> — this kernel reports 18, an older one 26; honour the header,
    /// never a constant) and advances <paramref name="offset"/> past the record by
    /// <c>BPF_WORDALIGN(bh_hdrlen + bh_caplen)</c>, or false at the end of the buffer. A record whose
    /// header or payload does not fit the captured bytes is treated as end-of-buffer (the tail was cut
    /// — skipping it would desynchronise).</summary>
    internal static bool TryReadRecord(ReadOnlySpan<byte> buffer, ref int offset, out ReadOnlySpan<byte> frame)
    {
        frame = default;
        if (offset < 0 || offset + BpfHeaderFixedLen > buffer.Length)
        {
            return false;
        }

        var capLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 8, 4));
        var headerLen = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset + 16, 2));
        if (headerLen < BpfHeaderFixedLen || capLen < 0 || offset + headerLen + capLen > buffer.Length)
        {
            return false; // desynchronised or truncated tail — never emit garbage
        }

        frame = buffer.Slice(offset + headerLen, capLen);
        offset = (offset + headerLen + capLen + BpfAlignment - 1) & ~(BpfAlignment - 1);
        return true;
    }

    /// <summary>Closes the fd (once, idempotent) — an in-flight <see cref="RunReadLoop"/> ends at its
    /// next poll. After this, <see cref="TryTransmit"/> answers false.</summary>
    public void Dispose()
    {
        var fd = Interlocked.Exchange(ref _fd, -1);
        if (fd >= 0)
        {
            Darwin.close(fd);
        }
    }

    private unsafe void SetOption(nuint request, uint value)
    {
        if (Darwin.ioctl(_fd, request, (nint)(&value)) != 0)
        {
            throw new IOException($"bpf egress: ioctl 0x{request:x8} on {DevicePath} failed (errno {Marshal.GetLastPInvokeError()})");
        }
    }

    private unsafe uint Query(nuint request)
    {
        uint value;
        if (Darwin.ioctl(_fd, request, (nint)(&value)) != 0)
        {
            throw new IOException($"bpf egress: ioctl 0x{request:x8} on {DevicePath} failed (errno {Marshal.GetLastPInvokeError()})");
        }

        return value;
    }

    /// <summary>struct pollfd on Darwin: int fd; short events; short revents (8 bytes).</summary>
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    /// <summary>The libSystem exports this file needs, through the source-generated interop like
    /// <see cref="MacSocketOwner"/> — including its <c>__ioctl</c> entry point: the exported
    /// <c>ioctl</c> is variadic and a fixed-arity stub corrupts the pointer argument on arm64 (the
    /// measured note in <c>IdNet.Core.Tun.DarwinSys</c>). Resolved at first call, so this compiles and
    /// loads on any host.</summary>
    private static partial class Darwin
    {
        // int open(const char *path, int flags); — the mode argument is only consulted for O_CREAT
        [LibraryImport("libSystem.B.dylib", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int open(string path, int flags);

        // int close(int fd);
        [LibraryImport("libSystem.B.dylib", SetLastError = true)]
        internal static partial int close(int fd);

        // ssize_t read(int fd, void *buf, size_t count);
        [LibraryImport("libSystem.B.dylib", SetLastError = true)]
        internal static partial nint read(int fd, nint buffer, nuint count);

        // ssize_t write(int fd, const void *buf, size_t count);
        [LibraryImport("libSystem.B.dylib", SetLastError = true)]
        internal static partial nint write(int fd, nint buffer, nuint count);

        // int poll(struct pollfd *fds, nfds_t nfds, int timeout);
        [LibraryImport("libSystem.B.dylib", SetLastError = true)]
        internal static partial int poll(nint fds, nuint nfds, int timeout);

        // int __ioctl(int fd, u_long request, void *arg); — the fixed-arity implementation the
        // variadic ioctl wrapper delegates to (same kernel path, SYS_ioctl).
        [LibraryImport("libSystem.B.dylib", EntryPoint = "__ioctl", SetLastError = true)]
        internal static partial int ioctl(int fd, nuint request, nint arg);
    }
}
