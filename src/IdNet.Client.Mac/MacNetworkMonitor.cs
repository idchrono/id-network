using System.Runtime.InteropServices;

namespace IdNet.Client.Mac;

/// <summary>macOS network-change source for #177: <c>SCNetworkReachability</c> on the default-route address (0.0.0.0) —
/// the SystemConfiguration callback fires on interface flap, gateway swap and Wi-Fi↔Ethernet handover, which is exactly
/// the event the engine needs to re-dial its control link through a freshly re-carved escape route (Android gets this
/// for free from its VpnService callbacks; desktop has no VpnService).
/// The callback runs on a dedicated background run-loop thread; events are DELIVERED RAW — the host debounces them
/// (bursts are the norm during a handover).
/// Honest about its test surface: the OS binding below is unreachable off macOS (it lives in this assembly and needs
/// a real SystemConfiguration framework), so the pure logic this task owns — the escape refresh commands and the
/// debounce — is unit-tested, while the Wi-Fi-switch scenario is the documented on-host manual check. Construction is
/// all-or-nothing and every entry point is throw-free by contract: a monitor that cannot start simply never fires,
/// leaving the dead-link deadline as the fallback (the pre-#177 behavior).</summary>
internal sealed class MacNetworkMonitor : IDisposable
{
    private const int AfInet = 2; // AF_INET — and BSD sin_len counts the whole sockaddr_in: 16 bytes
    private const uint Utf8Encoding = 0x08000100; // kCFStringEncodingUTF8

    [StructLayout(LayoutKind.Sequential)]
    private struct SockaddrIn
    {
        public byte SinLen;
        public byte SinFamily;
        public ushort SinPort;
        public uint SinAddr;
        private readonly ulong _zero; // 1+1+2+4+8 = the 16 bytes of struct sockaddr_in
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Context
    {
        public int Version; // kSCNetworkReachabilityContextMenuCurrentVersion == 0
        public IntPtr Info; // GCHandle to this — how the C callback finds its managed listener
        public IntPtr Retain;
        public IntPtr Release;
        public IntPtr CopyDescription;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReachabilityCallback(IntPtr target, int flags, IntPtr info);

    [DllImport("SystemConfiguration")]
    private static extern IntPtr SCNetworkReachabilityCreateWithAddress(IntPtr allocator, ref SockaddrIn address);

    [DllImport("SystemConfiguration")]
    private static extern bool SCNetworkReachabilitySetCallback(IntPtr target, ReachabilityCallback callback, ref Context context);

    [DllImport("SystemConfiguration")]
    private static extern bool SCNetworkReachabilityScheduleWithRunLoop(IntPtr target, IntPtr runLoop, IntPtr runLoopMode);

    [DllImport("SystemConfiguration")]
    private static extern bool SCNetworkReachabilityUnscheduleFromRunLoop(IntPtr target, IntPtr runLoop, IntPtr runLoopMode);

    [DllImport("CoreFoundation")]
    private static extern IntPtr CFRunLoopGetCurrent();

    [DllImport("CoreFoundation")]
    private static extern void CFRunLoopRun();

    [DllImport("CoreFoundation")]
    private static extern void CFRunLoopStop(IntPtr runLoop);

    [DllImport("CoreFoundation")]
    private static extern void CFRelease(IntPtr cf);

    [DllImport("CoreFoundation")]
    private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, byte[] cStr, uint encoding);

    private readonly Action _onChange;
    private readonly ReachabilityCallback _callback; // GC anchor: the C side holds a raw function pointer, the delegate must outlive the scheduling
    private readonly IntPtr _reachability; // +1 from Create — released on Dispose
    private readonly GCHandle _self;
    private IntPtr _runLoop; // written by the monitor thread before it starts calling back
    private IntPtr _runLoopMode; // the CFString kCFRunLoopDefaultMode, allocated once in Run (schedule and unschedule must name the same ref)
    private Thread? _thread;

    private MacNetworkMonitor(Action onChange)
    {
        _onChange = onChange;
        _callback = OnReachability; // anchor before any native call takes its address
        _self = GCHandle.Alloc(this);
        var addr = new SockaddrIn { SinLen = 16, SinFamily = AfInet }; // 0.0.0.0:0 — the default route's reachability IS the machine's networking
        _reachability = SCNetworkReachabilityCreateWithAddress(IntPtr.Zero, ref addr);
        if (_reachability == IntPtr.Zero)
        {
            _self.Free();
            throw new InvalidOperationException("SCNetworkReachabilityCreateWithAddress failed");
        }
    }

    /// <summary>Start watching; returns null (never throws) when the OS API refuses anything — the caller keeps the
    /// pre-#177 fallback (dead-link deadline) by simply having no monitor.</summary>
    public static MacNetworkMonitor? TryStart(Action onChange)
    {
        try
        {
            var monitor = new MacNetworkMonitor(onChange);
            monitor._thread = new Thread(monitor.Run) { IsBackground = true, Name = "idnet-network-watch" };
            monitor._thread.Start();
            return monitor;
        }
        catch
        {
            return null; // no watch is a valid state; the reconnect deadline covers the gap
        }
    }

    private void Run()
    {
        try
        {
            _runLoop = CFRunLoopGetCurrent();
            _runLoopMode = CFStringCreateWithCString(IntPtr.Zero, "kCFRunLoopDefaultMode\0"u8.ToArray(), Utf8Encoding);
            var context = new Context { Version = 0, Info = GCHandle.ToIntPtr(_self) };
            if (!SCNetworkReachabilitySetCallback(_reachability, _callback, ref context)
                || !SCNetworkReachabilityScheduleWithRunLoop(_reachability, _runLoop, _runLoopMode))
            {
                return; // nothing scheduled: the loop below still runs — the thread parks harmlessly until Dispose stops it
            }

            CFRunLoopRun(); // until CFRunLoopStop from Dispose
        }
        catch
        {
            // a dying monitor must never take the process with it
        }
    }

    private void OnReachability(IntPtr target, int flags, IntPtr info)
    {
        try
        {
            // Any reachability change is reported — flag subtleties (transient vs stable) are the debouncer's problem.
            // SCNetworkReachability also fires once when scheduled: at start the engine is idle and ForceReconnect is a no-op.
            ((MacNetworkMonitor)GCHandle.FromIntPtr(info).Target!)._onChange();
        }
        catch
        {
            // the callback boundary swallows everything (managed throw into native frames = abort)
        }
    }

    public void Dispose()
    {
        try
        {
            var loop = _runLoop;
            if (loop != IntPtr.Zero)
            {
                if (_runLoopMode != IntPtr.Zero)
                {
                    SCNetworkReachabilityUnscheduleFromRunLoop(_reachability, loop, _runLoopMode);
                }

                CFRunLoopStop(loop);
            }

            _thread?.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // best effort by contract
        }
        finally
        {
            if (_runLoopMode != IntPtr.Zero)
            {
                CFRelease(_runLoopMode);
            }

            if (_reachability != IntPtr.Zero)
            {
                CFRelease(_reachability);
            }

            if (_self.IsAllocated)
            {
                _self.Free();
            }
        }
    }
}
