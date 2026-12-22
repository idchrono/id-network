using System.Runtime.InteropServices;
using IdNet.Core.Net;

namespace IdNet.Client.Windows;

/// <summary>Windows network-change source for #177: <c>NotifyRouteChange2</c> (IP Helper) on AF_INET — the event the engine
/// needs to re-dial its control link through a freshly re-carved escape row after a handover (adapter up/down, gateway
/// swap, Wi-Fi↔LTE; Android gets this from its VpnService callbacks, desktop has no service).
/// Documented callback contract, no thread: IP Helper invokes the callback on its own threads; the registration handle
/// only identifies the registration for <c>CancelMibChangeNotify2</c> (it is NOT a waitable object — #407: parking a
/// thread on it spun one core at 100%). Only DEFAULT-ROUTE changes are reported (<see cref="WinNetConfig.IsDefaultRouteChange"/>):
/// a handover always adds, removes or re-metrics a <c>0.0.0.0/0</c>, while idnet's own runtime writes (the /1 halves, the
/// /32 escape, per-destination /32 host routes) never touch one — so they can neither drop a healthy control link nor
/// re-trigger this watch. Events are DELIVERED RAW — the host debounces them — and the escape refresh still converges to
/// a no-op on an already-current row as the second terminator.
/// <see cref="Dispose"/> calls <c>CancelMibChangeNotify2</c>, which WAITS for running callbacks — so it is never called
/// from inside the callback. Honest about its test surface: arming, idling and cancelling are pinned on Windows hosts
/// (WinNetworkMonitorTests), the default-route filter everywhere, and the Wi-Fi-switch scenario is the documented
/// on-host manual check. <see cref="TryStart"/> is all-or-nothing and throw-free: no monitor = the dead-link fallback.</summary>
internal sealed class WinNetworkMonitor : IDisposable
{
    private const ushort AfInet = 2; // AF_INET (ADDRESS_FAMILY) — the v4 forward table, the one our /1 split + escape live in

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void RouteChangeCallback(IntPtr callerContext, IntPtr row, int notificationType); // row = PMIB_IPFORWARD_ROW2 (may be null), type = MIB_NOTIFICATION_TYPE

    [DllImport("iphlpapi.dll")]
    private static extern uint NotifyRouteChange2(ushort family, RouteChangeCallback callback, IntPtr callerContext, [MarshalAs(UnmanagedType.U1)] bool initialNotification, out IntPtr notificationHandle);

    [DllImport("iphlpapi.dll")]
    private static extern uint CancelMibChangeNotify2(IntPtr notificationHandle);

    private readonly Action _onChange;
    private readonly RouteChangeCallback _callback; // GC anchor: the C side holds a raw function pointer, the delegate must outlive the registration
    private IntPtr _handle; // the registration (not a waitable object); swapped to Zero exactly once by Dispose

    private WinNetworkMonitor(Action onChange)
    {
        _onChange = onChange;
        _callback = OnRouteChange; // anchor before any native call takes its address
        var status = NotifyRouteChange2(AfInet, _callback, IntPtr.Zero, initialNotification: false, out _handle);
        if (status != 0)
        {
            throw new InvalidOperationException($"NotifyRouteChange2 failed: Win32 error={status}");
        }
    }

    /// <summary>Start watching; returns null (never throws) when the OS API refuses — the caller keeps the pre-#177
    /// fallback (dead-link deadline) by simply having no monitor.</summary>
    public static WinNetworkMonitor? TryStart(Action onChange)
    {
        try
        {
            return new WinNetworkMonitor(onChange);
        }
        catch
        {
            return null; // no watch is a valid state; the reconnect deadline covers the gap
        }
    }

    private void OnRouteChange(IntPtr callerContext, IntPtr row, int notificationType)
    {
        try
        {
            if (WinNetConfig.IsDefaultRouteChange(row))
            {
                _onChange(); // the debouncer coalesces, the refresh converges
            }
        }
        catch
        {
            // the callback boundary swallows everything (managed throw into native frames = crash)
        }
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle == IntPtr.Zero)
        {
            return; // already cancelled (or never registered) — idempotent
        }

        try
        {
            CancelMibChangeNotify2(handle); // waits for in-flight callbacks — never call Dispose from OnRouteChange
        }
        catch
        {
            // best effort by contract
        }

        GC.KeepAlive(_callback); // the delegate stays reachable until the registration is gone
    }
}
