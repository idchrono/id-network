using System.Runtime.InteropServices;

namespace IdNet.Client.Windows;

/// <summary>Windows network-change source for #177: <c>NotifyRouteChange2</c> (IP Helper) on AF_INET — the callback fires
/// on every forward-table change (adapter up/down, gateway swap, Wi-Fi↔LTE), exactly the event the engine needs to re-dial
/// its control link through a freshly re-carved escape row (Android gets this from its VpnService callbacks; desktop has
/// no service). Events are DELIVERED RAW — the host debounces them — and the escape refresh converges to a no-op on an
/// already-current row, so re-carving cannot re-trigger this watch forever.
/// Honest about its test surface: the Win32 binding needs a real route table (off-host it cannot arm), so the pure
/// refresh decision and the shared debounce are unit-tested and the Wi-Fi-switch scenario is the documented on-host
/// manual check. <see cref="TryStart"/> is all-or-nothing and throw-free: no monitor = today's dead-link fallback.</summary>
internal sealed class WinNetworkMonitor : IDisposable
{
    private const uint AfInet = 2; // AF_INET — the v4 forward table, the one our /1 split + escape live in

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void RoutesChangedCallback(IntPtr context, uint eventType, uint interfaceIndex);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint NotifyRouteChange2(uint addressFamily, RoutesChangedCallback callback, IntPtr context, int waitForDeletedNetwork, out IntPtr handle);

    [DllImport("iphlpapi.dll")]
    private static extern void NotifyRouteChangeCancel(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds); // WAIT_OBJECT_0 = 0, WAIT_TIMEOUT = 258

    private readonly Action _onChange;
    private readonly RoutesChangedCallback _callback; // GC anchor: the C side holds a raw function pointer, the delegate must outlive the registration
    private readonly IntPtr _handle; // the change event the wait loop parks on
    private Thread? _waiter;
    private volatile bool _stop;

    private WinNetworkMonitor(Action onChange)
    {
        _onChange = onChange;
        _callback = OnRouteChange; // anchor before any native call takes its address
        var status = NotifyRouteChange2(AfInet, _callback, IntPtr.Zero, 0, out _handle);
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
            var monitor = new WinNetworkMonitor(onChange);
            monitor._waiter = new Thread(monitor.Wait) { IsBackground = true, Name = "idnet-route-watch" };
            monitor._waiter!.Start();
            return monitor;
        }
        catch
        {
            return null; // no watch is a valid state; the reconnect deadline covers the gap
        }
    }

    private void Wait()
    {
        try
        {
            // The callback is the event source (IP Helper invokes it itself); the handle just parks the thread
            // cheaply between changes. Timeout keeps Dispose responsive without a second signal object.
            while (!_stop)
            {
                WaitForSingleObject(_handle, 500);
            }
        }
        catch
        {
            // a dying monitor must never take the process with it
        }
    }

    private void OnRouteChange(IntPtr context, uint eventType, uint interfaceIndex)
    {
        try
        {
            _onChange(); // every forward-table change is reported — the debouncer coalesces, the refresh converges
        }
        catch
        {
            // the callback boundary swallows everything (managed throw into native frames = crash)
        }
    }

    public void Dispose()
    {
        _stop = true;
        try
        {
            NotifyRouteChangeCancel(_handle); // releases the wait loop
            _waiter?.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // best effort by contract
        }
    }
}
