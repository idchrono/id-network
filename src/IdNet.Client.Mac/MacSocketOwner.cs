using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using IdNet.Core.Mesh;

namespace IdNet.Client.Mac;

/// <summary>One IPv4 socket of the kernel's PCB list as <see cref="MacSocketOwner.ParsePcbList"/> reads it: the local and foreign
/// address (big-endian <see cref="uint"/>, the <see cref="FlowKey"/> form; 0 = <c>INADDR_ANY</c> / unconnected) and port
/// (host order), and the socket's two owner pids — <c>so_last_pid</c> (the last process that used it) and <c>so_e_pid</c> (the
/// "effective" process a daemon delegated the socket to, 0 when none).</summary>
internal readonly record struct PcbEntry(uint LocalIp, int LocalPort, uint ForeignIp, int ForeignPort, int LastPid, int EffectivePid)
{
    /// <summary>The pid the socket is attributed to (plan macos-app-groups): <c>so_e_pid</c> when it is set and differs from
    /// <c>so_last_pid</c> (a delegated socket — e.g. opened by a system daemon on an app's behalf), else <c>so_last_pid</c>.</summary>
    public int OwnerPid => EffectivePid != 0 && EffectivePid != LastPid ? EffectivePid : LastPid;
}

/// <summary>A <c>pcblist_n</c> blob that does not follow the layout <see cref="MacSocketOwner.ParsePcbList"/> expects (truncated, a
/// record length out of range, a missing trailer) — the caller answers "no opinion" (the flow resolver catches it and warns at most
/// once a minute) instead of guessing an owner from misread bytes.</summary>
internal sealed class PcbListFormatException(string message) : FormatException(message);

/// <summary>Per-flow app identity on macOS (plan macos-app-groups steps 2–3): which process owns the socket behind a packet that
/// reached the utun, and which app that process is. Darwin has no per-socket owner query by 4-tuple, so the kernel's whole PCB list
/// is read (<c>sysctlbyname("net.inet.tcp.pcblist_n" / "net.inet.udp.pcblist_n")</c> — what <c>netstat</c> and <c>lsof</c> read),
/// parsed by the pure <see cref="ParsePcbList"/>, and the socket bound to the flow's source address and port names the pid
/// (<see cref="OwnerPid"/>). The pid becomes an app id by <see cref="AppsOf"/>: <c>proc_pidpath</c> → the real path → the outermost
/// <c>.app</c> bundle's <c>CFBundleIdentifier</c>, or the executable path itself outside a bundle (<see cref="AppIdForExecutable"/>).
/// <para/>
/// A burst of new flows costs one sysctl: each protocol's parsed snapshot is reused for <see cref="SnapshotReuseMs"/>; a flow NOT
/// found in a reused snapshot triggers one fresh read (its socket may be younger than the snapshot — and the resolver caches a
/// "no owner" answer for the flow's lifetime). Not wired into <see cref="MacPlatform"/> yet (task 03). The Darwin calls run only on
/// macOS; elsewhere the default readers throw <see cref="PlatformNotSupportedException"/>, which the resolver turns into "no opinion".
/// The constructor's seams let tests feed recorded blobs, a clock and fake process paths. Thread-safe.</summary>
internal sealed partial class MacSocketOwner
{
    /// <summary>The TCP PCB list sysctl (xnu <c>tcp_pcblist_n</c>).</summary>
    internal const string TcpPcbListSysctl = "net.inet.tcp.pcblist_n";

    /// <summary>The UDP PCB list sysctl (xnu <c>udp_pcblist_n</c>).</summary>
    internal const string UdpPcbListSysctl = "net.inet.udp.pcblist_n";

    /// <summary>How long a parsed PCB-list snapshot answers further lookups (50 ms), in milliseconds.</summary>
    internal const long SnapshotReuseMs = 50;

    private const byte IpProtoTcp = 6;
    private const byte IpProtoUdp = 17;

    // ---- the pcblist_n layout -----------------------------------------------------------------------------------------------
    // Source: apple-oss-distributions/xnu @ main (f6217f8, 2025-10), the emitter bsd/netinet/in_pcblist.c get_pcblist_n() and the
    // structs it copies out. Every struct below sits inside `#pragma pack(4)` (in_pcb.h line ~371, socketvar.h line ~425), so a
    // u64 is 4-byte aligned; integers are native-endian = little-endian on both x86_64 and arm64; ports and addresses are kept in
    // NETWORK order, exactly as in the inpcb.
    //
    //   blob   = xinpgen, { item }*, xinpgen          (when xig_count == 0 the kernel stops after the first xinpgen)
    //   item   = xinpcb_n, xsocket_n, xsockbuf_n (rcv), xsockbuf_n (snd), xsockstat_n [, xtcpcb_n for TCP]
    //            each record starts at ROUNDUP64(previous length) — 8-byte aligned — and begins with `u32 len; u32 kind`.
    //   kinds  = socketvar.h XSO_SOCKET 0x001, XSO_RCVBUF 0x002, XSO_SNDBUF 0x004, XSO_STATS 0x008, XSO_INPCB 0x010,
    //            XSO_TCPCB 0x020 (tcp_var.h struct xtcpcb_n); with SKYWALK, userland-stack flows follow in the same shape.
    //
    // in_pcb.h struct xinpgen (24 bytes): u32 xig_len @0, u32 xig_count @4, u64 xig_gen @8, u64 xig_sogen @16. A record whose
    //   length is <= sizeof(xinpgen) is the trailing xinpgen (netstat's own end-of-list test).
    // in_pcb.h struct xinpcb_n (104 bytes): u32 xi_len @0, u32 xi_kind @4, u64 xi_inpp @8, u16 inp_fport @16, u16 inp_lport @18,
    //   u64 inp_ppcb @20, u64 inp_gencnt @28, int inp_flags @36, u32 inp_flow @40, u8 inp_vflag @44 (INP_IPV4 0x1, INP_IPV6 0x2),
    //   u8 inp_ip_ttl @45, u8 inp_ip_p @46, inp_dependfaddr @48 (16 bytes: struct in_addr_4in6 = u32 pad[3] + in_addr, so the
    //   IPv4 foreign address is @60), inp_dependladdr @64 (IPv4 local address @76), inp_depend4 @80, inp_depend6 @84,
    //   u32 inp_flowhash @96, u32 inp_flags2 @100.
    // socketvar.h struct xsocket_n (104 bytes): u32 xso_len @0, u32 xso_kind @4, u64 xso_so @8, short so_type @16,
    //   u32 so_options @20, short so_linger @24, short so_state @26, u64 so_pcb @28, int xso_protocol @36, int xso_family @40,
    //   short so_qlen/so_incqlen/so_qlimit/so_timeo @44..50, u16 so_error @52, pid_t so_pgid @56, u32 so_oobmark @60,
    //   uid_t so_uid @64, pid_t so_last_pid @68, pid_t so_e_pid @72, u64 so_gencnt @76, … xso_filter_flags @100.
    // These offsets agree with independent readers of the same sysctl (e.g. Clash's process_darwin.go: lport @18, vflag @44,
    // laddr @76, so_last_pid at xsocket_n+68). They are verified against sanitized real macOS 26.6.2 dumps recorded on a host
    // (tests/IdNet.Client.Mac.Tests/Fixtures, parsed by MacSocketOwnerTests).
    internal const int XinpgenLen = 24;
    internal const uint XsoSocket = 0x001;
    internal const uint XsoInpcb = 0x010;
    internal const int InpFportOffset = 16;
    internal const int InpLportOffset = 18;
    internal const int InpVflagOffset = 44;
    internal const int InpFaddr4Offset = 60;
    internal const int InpLaddr4Offset = 76;
    internal const int InpMinLen = InpLaddr4Offset + 4;
    internal const int SoLastPidOffset = 68;
    internal const int SoEPidOffset = 72;
    internal const int SoMinLen = SoEPidOffset + 4;
    internal const byte InpIpv4 = 0x1;

    private readonly Func<string, byte[]> _readSysctl;
    private readonly Func<long> _nowMs;
    private readonly Func<int, string?> _executableOf;
    private readonly Func<string, string?> _bundleIdOf;
    private readonly Snapshot _tcp = new(TcpPcbListSysctl);
    private readonly Snapshot _udp = new(UdpPcbListSysctl);
    private readonly ConcurrentDictionary<string, string?> _bundleIds = new(StringComparer.Ordinal);

    /// <summary>One protocol's last parsed PCB list and when it was read (guarded by itself).</summary>
    private sealed class Snapshot(string sysctl)
    {
        public readonly string Sysctl = sysctl;
        public IReadOnlyList<PcbEntry>? Entries;
        public long TakenMs;
    }

    /// <param name="readSysctl">Reads a sysctl's raw bytes by name (default: <c>sysctlbyname</c>; test seam for recorded blobs).</param>
    /// <param name="nowMs">Monotonic clock in milliseconds (default <see cref="Environment.TickCount64"/>; test seam).</param>
    /// <param name="executableOf">A pid's real (symlink-resolved) executable path, or null (default: <c>proc_pidpath</c> +
    /// <c>realpath</c>; test seam).</param>
    /// <param name="bundleIdOf">A bundle directory's <c>CFBundleIdentifier</c>, or null (default
    /// <see cref="MacAppInventory.ReadBundleId"/>); cached per bundle path.</param>
    internal MacSocketOwner(Func<string, byte[]>? readSysctl = null, Func<long>? nowMs = null,
        Func<int, string?>? executableOf = null, Func<string, string?>? bundleIdOf = null)
    {
        _readSysctl = readSysctl ?? ReadSysctl;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _executableOf = executableOf ?? ExecutableOf;
        _bundleIdOf = bundleIdOf ?? MacAppInventory.ReadBundleId;
    }

    /// <summary>The pid owning the socket behind <paramref name="flow"/> (an IPv4 TCP / UDP packet that reached the utun), or null
    /// when no socket matches. Match: the local port equals the flow's source port and the local address equals the flow's source
    /// address — for UDP an <c>INADDR_ANY</c>-bound socket also matches; a connected socket (non-zero foreign address) must also
    /// name the flow's destination, which keeps a TIME_WAIT predecessor on a reused port from answering. An exact local address
    /// beats <c>INADDR_ANY</c>, a matching foreign address beats an unconnected socket. Throws <see cref="PcbListFormatException"/>
    /// on a malformed list and whatever the sysctl read throws — the caller turns both into "no opinion".</summary>
    internal int? OwnerPid(FlowKey flow)
    {
        var snapshot = flow.Protocol switch
        {
            IpProtoTcp => _tcp,
            IpProtoUdp => _udp,
            _ => null,
        };
        if (snapshot is null)
        {
            return null;
        }

        lock (snapshot)
        {
            var now = _nowMs();
            var fresh = false;
            if (snapshot.Entries is null || now - snapshot.TakenMs > SnapshotReuseMs)
            {
                Refresh(snapshot, now);
                fresh = true;
            }

            var match = Find(snapshot.Entries!, flow);
            if (match is null && !fresh)
            {
                Refresh(snapshot, now); // the socket may be younger than the reused snapshot
                match = Find(snapshot.Entries!, flow);
            }

            return match is { OwnerPid: > 0 } entry ? entry.OwnerPid : null; // pid 0 = the kernel itself
        }
    }

    /// <summary>The app ids of <paramref name="pid"/> for the flow resolver: <c>[bundleId]</c> when its executable lies inside a
    /// <c>.app</c> bundle that names one, <c>[realPath]</c> otherwise, <c>[]</c> when the process is gone or its path cannot be
    /// read. Bundle ids are cached per bundle path.</summary>
    internal IReadOnlyList<string> AppsOf(int pid)
    {
        try
        {
            return _executableOf(pid) is { Length: > 0 } path ? [AppIdForExecutable(path, CachedBundleId)] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return [];
        }
    }

    /// <summary>The app id of the executable at <paramref name="realPath"/> (absolute, symlinks already resolved): the
    /// <c>CFBundleIdentifier</c> of the OUTERMOST <c>.app</c> directory on the path — so a helper nested inside an app
    /// (<c>Google Chrome.app/…/Google Chrome Helper.app/Contents/MacOS/Google Chrome Helper</c>) counts as that app — or the path
    /// itself when it is in no bundle (<c>/usr/bin/curl</c>) or the bundle names no id. The file name itself is never taken for a
    /// bundle. Pure apart from <paramref name="bundleIdOf"/>.</summary>
    internal static string AppIdForExecutable(string realPath, Func<string, string?> bundleIdOf)
    {
        var parts = realPath.Split('/');
        for (var i = 1; i < parts.Length - 1; i++) // parts[0] is "" (the root), the last part is the executable file
        {
            if (parts[i].Length > 4 && parts[i].EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                var bundle = string.Join('/', parts, 0, i + 1);
                return bundleIdOf(bundle) ?? realPath;
            }
        }

        return realPath;
    }

    /// <summary>Parses a <c>net.inet.{tcp,udp}.pcblist_n</c> blob (layout above) into its IPv4 sockets, in kernel order. Records are
    /// walked by their length prefix: an <c>XSO_INPCB</c> record opens a socket, the <c>XSO_SOCKET</c> record after it supplies the
    /// pids, every other kind (buffers, stats, tcpcb, kinds a later macOS adds) is skipped by length. Sockets without the IPv4 flag
    /// (pure IPv6) or without a socket record are left out. Throws <see cref="PcbListFormatException"/> when the blob is shorter than
    /// a header, a record overruns the blob or is too short for the fields read, or the trailing <c>xinpgen</c> is missing.</summary>
    internal static IReadOnlyList<PcbEntry> ParsePcbList(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < XinpgenLen)
        {
            throw new PcbListFormatException($"pcblist: {blob.Length} bytes is shorter than the xinpgen header");
        }

        var headerLen = BinaryPrimitives.ReadUInt32LittleEndian(blob);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(blob[4..]);
        if (headerLen < XinpgenLen || headerLen > blob.Length)
        {
            throw new PcbListFormatException($"pcblist: bad xinpgen length {headerLen}");
        }

        var entries = new List<PcbEntry>();
        long pos = RoundUp8(headerLen);
        PcbEntry? open = null; // the inpcb waiting for its socket record
        var hasSocket = false;
        while (true)
        {
            if (pos == blob.Length && count == 0)
            {
                return entries; // an empty list: the kernel writes the header only
            }

            if (pos + 8 > blob.Length)
            {
                throw new PcbListFormatException($"pcblist: truncated at offset {pos} (no trailing xinpgen)");
            }

            var record = blob[(int)pos..];
            var len = BinaryPrimitives.ReadUInt32LittleEndian(record);
            var kind = BinaryPrimitives.ReadUInt32LittleEndian(record[4..]);
            if (len <= XinpgenLen)
            {
                if (len != XinpgenLen || record.Length < XinpgenLen)
                {
                    throw new PcbListFormatException($"pcblist: bad record length {len} at offset {pos}");
                }

                Flush(entries, open, hasSocket);
                return entries; // the trailing xinpgen
            }

            if (len > record.Length)
            {
                throw new PcbListFormatException($"pcblist: record of {len} bytes at offset {pos} overruns the {blob.Length}-byte blob");
            }

            if (kind == XsoInpcb)
            {
                Flush(entries, open, hasSocket);
                open = ReadInpcb(record[..(int)len], pos);
                hasSocket = false;
            }
            else if (kind == XsoSocket && open is { } inp && !hasSocket)
            {
                if (len < SoMinLen)
                {
                    throw new PcbListFormatException($"pcblist: xsocket_n of {len} bytes at offset {pos} is too short");
                }

                open = inp with
                {
                    LastPid = BinaryPrimitives.ReadInt32LittleEndian(record[SoLastPidOffset..]),
                    EffectivePid = BinaryPrimitives.ReadInt32LittleEndian(record[SoEPidOffset..]),
                };
                hasSocket = true;
            }

            pos += RoundUp8(len);
        }
    }

    /// <summary>The address part of an <c>xinpcb_n</c> record, or null for a socket without the IPv4 flag.</summary>
    private static PcbEntry? ReadInpcb(ReadOnlySpan<byte> record, long pos)
    {
        if (record.Length < InpMinLen)
        {
            throw new PcbListFormatException($"pcblist: xinpcb_n of {record.Length} bytes at offset {pos} is too short");
        }

        if ((record[InpVflagOffset] & InpIpv4) == 0)
        {
            return null; // IPv6-only: the macOS full tunnel is IPv4
        }

        return new PcbEntry(
            LocalIp: BinaryPrimitives.ReadUInt32BigEndian(record[InpLaddr4Offset..]),
            LocalPort: BinaryPrimitives.ReadUInt16BigEndian(record[InpLportOffset..]),
            ForeignIp: BinaryPrimitives.ReadUInt32BigEndian(record[InpFaddr4Offset..]),
            ForeignPort: BinaryPrimitives.ReadUInt16BigEndian(record[InpFportOffset..]),
            LastPid: 0,
            EffectivePid: 0);
    }

    private static void Flush(List<PcbEntry> entries, PcbEntry? open, bool hasSocket)
    {
        if (open is { } entry && hasSocket)
        {
            entries.Add(entry);
        }
    }

    private static long RoundUp8(long n) => (n + 7) & ~7L;

    /// <summary>The best socket for <paramref name="flow"/> in <paramref name="entries"/> (see <see cref="OwnerPid"/>), or null.</summary>
    private static PcbEntry? Find(IReadOnlyList<PcbEntry> entries, FlowKey flow)
    {
        PcbEntry? best = null;
        var bestScore = -1;
        foreach (var e in entries)
        {
            if (e.LocalPort != flow.SrcPort)
            {
                continue;
            }

            var exactLocal = e.LocalIp == flow.SrcIp;
            if (!exactLocal && !(flow.Protocol == IpProtoUdp && e.LocalIp == 0))
            {
                continue;
            }

            var exactForeign = e.ForeignIp == flow.DstIp && e.ForeignPort == flow.DstPort;
            if (e.ForeignIp != 0 && !exactForeign)
            {
                continue; // connected to someone else — not this flow's socket
            }

            var score = (exactLocal ? 2 : 0) + (exactForeign ? 1 : 0);
            if (score > bestScore)
            {
                best = e;
                bestScore = score;
            }
        }

        return best;
    }

    private void Refresh(Snapshot snapshot, long now)
    {
        snapshot.Entries = ParsePcbList(_readSysctl(snapshot.Sysctl));
        snapshot.TakenMs = now;
    }

    private string? CachedBundleId(string bundleDir) => _bundleIds.GetOrAdd(bundleDir, _bundleIdOf);

    // ---- Darwin calls (macOS only) -----------------------------------------------------------------------------------------------

    private const int ENOMEM = 12;
    private const int ProcPidPathInfoMaxSize = 4 * 1024; // PROC_PIDPATHINFO_MAXSIZE = 4 * MAXPATHLEN (libproc.h)
    private const int PathMax = 1024;                    // PATH_MAX (sys/syslimits.h) — realpath's output buffer

    /// <summary>The raw bytes of sysctl <paramref name="name"/>: a size query, then a read into that size plus slack; a list that grew
    /// in between (ENOMEM) is retried a few times.</summary>
    private static unsafe byte[] ReadSysctl(string name)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException($"{name} is a Darwin sysctl");
        }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            nuint size = 0;
            if (Darwin.sysctlbyname(name, 0, ref size, 0, 0) != 0)
            {
                throw new IOException($"sysctlbyname({name}) size query failed (errno={Marshal.GetLastPInvokeError()})");
            }

            var buffer = new byte[(int)size + (int)size / 4 + 4096];
            nuint length = (nuint)buffer.Length;
            int rc;
            fixed (byte* p = buffer)
            {
                rc = Darwin.sysctlbyname(name, (nint)p, ref length, 0, 0);
            }

            if (rc == 0)
            {
                return buffer[..(int)length];
            }

            var errno = Marshal.GetLastPInvokeError();
            if (errno != ENOMEM)
            {
                throw new IOException($"sysctlbyname({name}) failed (errno={errno})");
            }
        }

        throw new IOException($"sysctlbyname({name}) kept growing (ENOMEM)");
    }

    /// <summary>The real executable path of <paramref name="pid"/> (<c>proc_pidpath</c>, then <c>realpath</c> — the vnode path is
    /// normally symlink-free already, so a failing <c>realpath</c> keeps it), or null when the process is gone.</summary>
    private static unsafe string? ExecutableOf(int pid)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("proc_pidpath is Darwin-only");
        }

        var buffer = stackalloc byte[ProcPidPathInfoMaxSize];
        var n = Darwin.proc_pidpath(pid, (nint)buffer, ProcPidPathInfoMaxSize);
        if (n <= 0)
        {
            return null;
        }

        var path = Marshal.PtrToStringUTF8((nint)buffer, n);
        var resolved = stackalloc byte[PathMax];
        return Darwin.realpath(path, (nint)resolved) != 0 ? Marshal.PtrToStringUTF8((nint)resolved) : path;
    }

    /// <summary>The libSystem exports this file needs, through the source-generated interop (<c>[LibraryImport]</c>) like
    /// <c>IdNet.Core.Tun.DarwinSys</c> — on macOS 26 hand-rolled stubs were untrustworthy (see its note). All three are fixed-arity C
    /// functions (no variadic <c>ioctl</c> trap). Resolved at first call, so this compiles and loads on any host.</summary>
    private static partial class Darwin
    {
        // int sysctlbyname(const char *name, void *oldp, size_t *oldlenp, void *newp, size_t newlen);
        [LibraryImport("libSystem.B.dylib", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int sysctlbyname(string name, nint oldp, ref nuint oldlenp, nint newp, nuint newlen);

        // int proc_pidpath(int pid, void *buffer, uint32_t buffersize); — libproc, re-exported by libSystem (libsystem_kernel)
        [LibraryImport("libSystem.B.dylib", SetLastError = true)]
        internal static partial int proc_pidpath(int pid, nint buffer, uint buffersize);

        // char *realpath(const char *path, char *resolved_path); — resolved_path is a caller buffer of PATH_MAX bytes
        [LibraryImport("libSystem.B.dylib", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial nint realpath(string path, nint resolvedPath);
    }
}
