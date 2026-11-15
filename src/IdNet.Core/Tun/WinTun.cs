using System.Runtime.InteropServices;

namespace IdNet.Core.Tun;

/// <summary>The Wintun C exports (wintun.dll, WireGuard's pre-signed TUN driver — API as of wintun 0.14.x). The DLL
/// must sit next to the executable (the default DllImport search path covers that); it also carries the driver .sys
/// in its resources and installs it on first adapter creation, so no separate driver file is needed.</summary>
internal static class WintunSys
{
    private const string Lib = "wintun.dll";

    // Adapter lifecycle. Names are wide strings (LPCWSTR) — hence CharSet.Unicode: the DllImport default is ANSI, which
    // hands wintun single-byte text it then reads as UTF-16 garbage. Closing a handle obtained from CreateAdapter
    // REMOVES the adapter; closing one from OpenAdapter only releases it — so an existing "idnet" adapter survives clean shutdowns.
    [DllImport(Lib, SetLastError = true, CharSet = CharSet.Unicode)] internal static extern IntPtr WintunCreateAdapter(string name, string tunnelType, IntPtr requestedGuid);

    [DllImport(Lib, SetLastError = true, CharSet = CharSet.Unicode)] internal static extern IntPtr WintunOpenAdapter(string name);

    [DllImport(Lib)] internal static extern void WintunCloseAdapter(IntPtr adapter);

    // Fills the LUID of a live adapter (no error return — call it only on handles that opened/created successfully).
    [DllImport(Lib)] internal static extern void WintunGetAdapterLUID(IntPtr adapter, out NetLuid luid);

    // Session lifecycle. Capacity must be a power of two in [WINTUN_MIN_RING_CAPACITY 0x20000 .. WINTUN_MAX_RING_CAPACITY 0x4000000].
    [DllImport(Lib, SetLastError = true)] internal static extern IntPtr WintunStartSession(IntPtr adapter, uint capacity);

    [DllImport(Lib)] internal static extern void WintunEndSession(IntPtr session);

    // The receive event: signaled while packets are queued. OWNED BY THE SESSION — never CloseHandle it (wintun.h).
    [DllImport(Lib)] internal static extern IntPtr WintunGetReadWaitEvent(IntPtr session);

    // Receive ring: returns a pointer into the driver's buffer, valid until released; NULL on error with GetLastError() =
    // ERROR_NO_MORE_ITEMS(259) exhausted / ERROR_HANDLE_EOF(38) adapter terminating / ERROR_INVALID_DATA(13) corrupt.
    [DllImport(Lib, SetLastError = true)] internal static extern IntPtr WintunReceivePacket(IntPtr session, out uint packetSize);

    [DllImport(Lib)] internal static extern void WintunReleaseReceivePacket(IntPtr session, IntPtr packet);

    // Send ring: reserves a slot of EXACTLY the given size; NULL on error with GetLastError() =
    // ERROR_BUFFER_OVERFLOW(111) ring full / ERROR_HANDLE_EOF(38). Allocate order defines send order.
    [DllImport(Lib, SetLastError = true)] internal static extern IntPtr WintunAllocateSendPacket(IntPtr session, uint packetSize);

    [DllImport(Lib)] internal static extern void WintunSendPacket(IntPtr session, IntPtr packet);
}

/// <summary>A NET_LUID (the kernel's interface identifier): two 32-bit halves, opaque to us — we only pass it between
/// the IP Helper APIs. Layout per iphlpapi.h: { ULONG LowPart; LONG HighPart; }.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NetLuid : IEquatable<NetLuid>
{
    public uint LowPart;
    public int HighPart;

    /// <summary>The LUID as one opaque 64-bit value (NET_LUID's union carries a UINT64 member). Needed when the field
    /// sits inside a larger marshalled struct: that u64 forces alignment 8 on LP64, which this {u32,i32} layout alone would not.</summary>
    public ulong AsUlong => ((ulong)(uint)HighPart << 32) | LowPart;

    /// <summary>The inverse of <see cref="AsUlong"/> — for tests and diagnostics (all target architectures are little-endian).</summary>
    public static NetLuid FromUlong(ulong value) => new() { LowPart = (uint)value, HighPart = unchecked((int)(value >> 32)) };

    public bool Equals(NetLuid other) => LowPart == other.LowPart && HighPart == other.HighPart;
}

/// <summary>A real Windows TUN device: a Wintun adapter (the pre-signed driver from the WireGuard project — no kernel
/// development, installs itself through wintun.dll on first use). The data path is the session ring buffer exactly as
/// wireguard-go drives it: ReceivePacket/ReleaseReceivePacket for reads, AllocateSendPacket/SendPacket for writes.
/// Windows-only (guarded by <see cref="OperatingSystem.IsWindows"/>) — a non-Windows host gets a clear error instead of
/// a missing-DLL crash.</summary>
public sealed class WinTun : ITun
{
    // ---- wintun constants (wintun.h 0.14.x + winerror.h) -------------------------------------------
    private const uint RingCapacity = 0x80_0000;   // 8 MiB session ring — wireguard-go's value; power of two, in range
    private const int ErrorFileNotFound = 2;       // ERROR_FILE_NOT_FOUND: no adapter with that name yet -> create one
    private const int ErrorNotFound = 1168;        // ERROR_NOT_FOUND: what wintun 0.14's WintunOpenAdapter actually returns for a missing adapter
    private const int ErrorAccessDenied = 5;       // not elevated (or the driver install was blocked)
    private const int ErrorNoMoreItems = 259;      // receive ring exhausted — wait on the read event and retry
    private const int ErrorHandleEof = 38;         // adapter terminating -> exit cleanly
    private const int ErrorInvalidData = 13;       // corrupt buffer state -> treat as fatal for this session

    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    public string Name { get; }

    /// <summary>The adapter's LUID (for the IP Helper routing/addressing calls) — set once at construction.</summary>
    public NetLuid Luid { get; }

    private IntPtr _adapter = IntPtr.Zero; // -1-free: Zero means "none"; Interlocked-guarded in Dispose
    private IntPtr _session = IntPtr.Zero;
    private IntPtr _readWait = IntPtr.Zero; // owned by the session — never closed here (wintun.h)
    private int _live = 1;                  // flipped to 0 on dispose: unblocks/exits the reader loop
    private readonly object _writeLock = new();

    /// <param name="name">Adapter name. An existing adapter with this name is REUSED (leftover from a previous session,
    /// e.g. after a crash — its stale routes/addresses are flushed by WinNetConfig before use); otherwise it is created.</param>
    public WinTun(string name = "idnet", string tunnelType = "IdNet Mesh")
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new Exception("Wintun adapters are Windows-only (is this running on Windows?)");
        }

        // Fail fast with an actionable message instead of a DllNotFoundException from deep in the P/Invoke layer.
        // Probe the exe directory AND the single-file extraction directories: a published one-file build embeds the DLL
        // and extracts it outside the app directory, which a bare NativeLibrary.TryLoad("wintun.dll") does not search
        // (spec #215 follow-up — a fresh installed service failed here although wintun.dll was inside the exe).
        var candidates = WintunLocator.Candidates(AppContext.BaseDirectory, WintunLocator.DefaultNativeSearchDirectories());
        if (!candidates.Any(path => NativeLibrary.TryLoad(path, out _)) && !NativeLibrary.TryLoad(WintunLocator.FileName, out _))
        {
            throw new Exception(
                $"wintun.dll not found — looked in the app directory and the single-file extraction directories ({string.Join("; ", candidates)}). " +
                "A local build has it next to idnet-client-win.exe (scripts/build.ps1); install-service copies it into the install dir, " +
                "or take wintun-<arch>.dll from a Wintun 0.14.x release.");
        }

        // Reuse-first: WintunOpenAdapter leaves the adapter in place when closed; a created one is removed by close.
        var adapter = WintunSys.WintunOpenAdapter(name);
        if (adapter == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            if (err != ErrorNotFound && err != ErrorFileNotFound && err != ErrorAccessDenied)
            {
                throw new TunException(err, $"cannot open the '{name}' Wintun adapter: {Describe(err)}");
            }
            // Not there yet (or not elevated enough to even enumerate it): create. This installs wintun.sys from the
            // DLL's resources on first use — a one-time device-install prompt may appear; admin is required.
            adapter = WintunSys.WintunCreateAdapter(name, tunnelType, IntPtr.Zero); // RequestedGUID NULL -> system picks (fresh NLA entry per create)
        }
        if (adapter == IntPtr.Zero)
        {
            throw new TunException(Marshal.GetLastWin32Error(), $"cannot open/create the '{name}' Wintun adapter: {Describe(Marshal.GetLastWin32Error())}");
        }

        try
        {
            var session = WintunSys.WintunStartSession(adapter, RingCapacity);
            if (session == IntPtr.Zero)
            {
                throw new TunException(Marshal.GetLastWin32Error(), "WintunStartSession failed: the ring could not be started");
            }

            _readWait = WintunSys.WintunGetReadWaitEvent(session); // session-owned event — do NOT CloseHandle it

            var luid = default(NetLuid);
            WintunSys.WintunGetAdapterLUID(adapter, out luid);
            Luid = luid;
            Name = name;
            _adapter = adapter;
            _session = session;
        }
        catch
        {
            // Roll back: closing a created handle removes the half-initialized adapter again.
            WintunSys.WintunCloseAdapter(adapter);
            throw;
        }
    }

    /// <summary>Translate common wintun/kernel error codes into an actionable hint.</summary>
    private static string Describe(int err) => err switch
    {
        ErrorAccessDenied => "access denied — run as administrator (creating/opening a Wintun adapter needs elevation; AV/EDR may also block the driver install)",
        _ => $"error={err}",
    };

    public Task RunAsync(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct) =>
        // Blocking ring waits need a dedicated OS thread so they never starve the ThreadPool (same pattern as LinuxTun/MacTun).
        Task.Factory.StartNew(() => ReaderLoop(onPacket, ct), CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

    private void ReaderLoop(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && Volatile.Read(ref _live) == 1)
        {
            IntPtr ptr = WintunSys.WintunReceivePacket(_session, out uint size);
            if (ptr == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                switch (err)
                {
                    case ErrorNoMoreItems: // ring empty — wait for data (bounded so dispose/cancel stay prompt; SetEvent on the session event unblocks this too at shutdown)
                        WaitForSingleObject(_readWait, 100);
                        continue;
                    case ErrorHandleEof: goto done; // adapter terminating -> exit cleanly
                    default:
                        if (ct.IsCancellationRequested || Volatile.Read(ref _live) == 0)
                        {
                            goto done;
                        }

                        throw new TunException(err, $"WintunReceivePacket failed ({(err == ErrorInvalidData ? "corrupt ring state" : "unexpected error")})"); // the engine's pump watcher logs + reconnects on an uncaught exit
                }
            }

            var copy = new byte[size];
            Marshal.Copy(ptr, copy, 0, (int)size);
            WintunSys.WintunReleaseReceivePacket(_session, ptr); // release BEFORE handing up: the callback may run async and the slot must not be pinned meanwhile
            try { onPacket(copy, (int)size, ct).AsTask().GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { break; }
        }
    done:;
    }

    public void Write(ReadOnlySpan<byte> ipPacket)
    {
        if (ipPacket.Length > 0xFFFF)
        {
            throw new ArgumentException($"packet is too large for the Wintun ring ({ipPacket.Length} bytes)", nameof(ipPacket));
        }

        var arr = ipPacket.ToArray(); // P/Invoke needs a managed array here
        lock (_writeLock)
        {
            if (Volatile.Read(ref _live) == 0)
            {
                throw new ObjectDisposedException(nameof(WinTun));
            }

            IntPtr ptr = WintunSys.WintunAllocateSendPacket(_session, (uint)arr.Length);
            if (ptr == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                // Ring full: drop the packet rather than block — wireguard-go does exactly this on its data plane; mesh
                // keepalives/retransmits recover from individual losses. Anything else is a real failure.
                if (err != 111 /* ERROR_BUFFER_OVERFLOW */)
                {
                    throw new TunException(err, "wintun send failed");
                }

                return;
            }
            Marshal.Copy(arr, 0, ptr, arr.Length); // fill the reserved slot in place — no second copy on the driver side
            WintunSys.WintunSendPacket(_session, ptr);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _live, 0) == 0)
        {
            return; // idempotent
        }

        try { SetEvent(_readWait); } catch { /* best effort */ } // unblock the reader's WaitForSingleObject immediately (wireguard-go does this too)

        IntPtr session = Interlocked.Exchange(ref _session, IntPtr.Zero);
        if (session != IntPtr.Zero)
        {
            WintunSys.WintunEndSession(session);
        }

        IntPtr adapter = Interlocked.Exchange(ref _adapter, IntPtr.Zero);
        if (adapter != IntPtr.Zero)
        {
            WintunSys.WintunCloseAdapter(adapter); // removes the adapter only when WE created it; an opened one stays for reuse
        }
    }

    [DllImport("kernel32.dll")] private static extern bool SetEvent(IntPtr handle);
}
