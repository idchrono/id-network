using System.Runtime.InteropServices;

namespace IdNet.Client.Mac;

/// <summary>macOS network-change source for #177: <c>SCNetworkReachability</c> on the default-route address (0.0.0.0) —
/// the SystemConfiguration callback fires on interface flap, gateway swap and Wi-Fi↔Ethernet handover, which is exactly
/// the event the engine needs to re-dial its control link through a freshly re-carved escape route (Android gets this
/// for free from its VpnService callbacks; desktop has no VpnService).
/// The callback runs on a dedicated background run-loop thread; events are DELIVERED RAW — the host debounces them
/// (bursts are the norm during a handover).
/// Honest about its test surface: the native binding below cannot resolve off macOS (it lives in this assembly and
/// needs a real SystemConfiguration framework), so `TryStart` answers null there and logs one Warn — a path
/// `MacNetworkMonitorTests.TryStart_Off_MacOs_Answers_Null_And_Logs_Why` unit-tests on every CI run, and the
/// imports' absolute framework paths are guarded on any OS by `MacNetworkMonitorTests.Framework_Imports_Use_Absolute_Paths`.
/// The pure logic this task owns — the escape refresh commands and the debounce — is unit-tested too, while the
/// Wi-Fi-switch scenario is the documented on-host manual check. Construction is all-or-nothing and every entry
/// point is throw-free by contract: a monitor that cannot start simply never fires, leaving the dead-link deadline
/// as the fallback (the pre-#177 behavior).</summary>
internal sealed class MacNetworkMonitor : IDisposable
{
    private const int AfInet = 2; // AF_INET — and BSD sin_len counts the whole sockaddr_in: 16 bytes
    private const uint Utf8Encoding = 0x08000100; // kCFStringEncodingUTF8

    // dyld resolves a bare leaf name ("SystemConfiguration") only through DYLD_LIBRARY_PATH, the working directory
    // and the /usr/local/lib:/usr/lib fallback — never through /System/Library/Frameworks — so a framework import
    // must carry the absolute path (the convention dotnet/runtime itself uses; spec #421).
    private const string SystemConfigurationLib = "/System/Library/Frameworks/SystemConfiguration.framework/SystemConfiguration";
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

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
        public nint Version; // CFIndex (long) in the C struct — kSCNetworkReachabilityContextMenuCurrentVersion == 0
        public IntPtr Info; // GCHandle to this — how the C callback finds its managed listener
        public IntPtr Retain;
        public IntPtr Release;
        public IntPtr CopyDescription;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReachabilityCallback(IntPtr target, int flags, IntPtr info);

    [DllImport(SystemConfigurationLib)]
    private static extern IntPtr SCNetworkReachabilityCreateWithAddress(IntPtr allocator, ref SockaddrIn address);

    // CF/SC `Boolean` is an unsigned char — the default 4-byte bool marshalling would read the wrong byte back.
    [DllImport(SystemConfigurationLib)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SCNetworkReachabilitySetCallback(IntPtr target, ReachabilityCallback callback, ref Context context);

    [DllImport(SystemConfigurationLib)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SCNetworkReachabilityScheduleWithRunLoop(IntPtr target, IntPtr runLoop, IntPtr runLoopMode);

    [DllImport(SystemConfigurationLib)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SCNetworkReachabilityUnscheduleFromRunLoop(IntPtr target, IntPtr runLoop, IntPtr runLoopMode);

    [DllImport(CoreFoundationLib)]
    private static extern IntPtr CFRunLoopGetCurrent();

    [DllImport(CoreFoundationLib)]
    private static extern void CFRunLoopRun();

    [DllImport(CoreFoundationLib)]
    private static extern void CFRunLoopStop(IntPtr runLoop);

    [DllImport(CoreFoundationLib)]
    private static extern void CFRelease(IntPtr cf);

    [DllImport(CoreFoundationLib)]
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
        try
        {
            _reachability = SCNetworkReachabilityCreateWithAddress(IntPtr.Zero, ref addr);
        }
        catch
        {
            // a throwing first native call (off macOS: DllNotFoundException) must not root the discarded monitor
            _self.Free();
            throw;
        }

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
        MacNetworkMonitor? monitor = null;
        try
        {
            monitor = new MacNetworkMonitor(onChange);
            monitor._thread = new Thread(monitor.Run) { IsBackground = true, Name = "idnet-network-watch" };
            monitor._thread.Start();
            return monitor;
        }
        catch (Exception ex)
        {
            // no watch is a valid state; the reconnect deadline covers the gap — but the failure has to be visible,
            // or the client silently falls back to the dead-link deadline after every network change (spec #421).
            AppLog.Warn($"network watch: could not start ({ex.GetType().Name}: {ex.Message}) — network changes are noticed only by the dead-link deadline");
            // a monitor that got as far as construction still pins _self and holds the reachability +1 — release it
            // through the best-effort Dispose, or every MacPlatform ??= retry leaks one pinned monitor plus one ref.
            try
            {
                monitor?.Dispose();
            }
            catch
            {
                // best effort by contract — TryStart stays throw-free even if the release itself trips
            }
            return null;
        }
    }

    private void Run()
    {
        try
        {
            _runLoop = CFRunLoopGetCurrent();
            _runLoopMode = CFStringCreateWithCString(IntPtr.Zero, "kCFRunLoopDefaultMode\0"u8.ToArray(), Utf8Encoding);
            var context = new Context { Version = 0, Info = GCHandle.ToIntPtr(_self) };
            if (!SCNetworkReachabilitySetCallback(_reachability, _callback, ref context))
            {
                AppLog.Warn("network watch: SCNetworkReachabilitySetCallback refused — network changes are noticed only by the dead-link deadline");
                return; // the thread exits: no callback was scheduled, so there is nothing for a run loop to deliver
            }

            if (!SCNetworkReachabilityScheduleWithRunLoop(_reachability, _runLoop, _runLoopMode))
            {
                AppLog.Warn("network watch: SCNetworkReachabilityScheduleWithRunLoop refused — network changes are noticed only by the dead-link deadline");
                return; // the thread exits: nothing was scheduled on the run loop
            }

            AppLog.Info("network watch: SCNetworkReachability scheduled on 0.0.0.0 — a network change re-dials the control link");
            CFRunLoopRun(); // until CFRunLoopStop from Dispose
        }
        catch (Exception ex)
        {
            // a dying monitor must never take the process with it — but the failure has to be visible, or the watch silently never fires (spec #421)
            AppLog.Warn($"network watch: run loop failed ({ex.GetType().Name}: {ex.Message}) — network changes are noticed only by the dead-link deadline");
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
