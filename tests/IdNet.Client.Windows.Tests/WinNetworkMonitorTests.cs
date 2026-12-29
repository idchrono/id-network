using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using IdNet.Client.Windows;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Serializes the CPU-budget fact with every other collection: it measures the whole test process's
/// <see cref="Process.TotalProcessorTime"/>, so a concurrently running collection would be billed to the monitor.</summary>
[CollectionDefinition("win-network-monitor", DisableParallelization = true)]
public sealed class WinNetworkMonitorCollection { }

/// <summary>The Windows network-change watch (#407): <see cref="WinNetworkMonitor"/> rides the documented
/// <c>NotifyRouteChange2</c> callback contract (no thread parked on the registration handle — that spun a core at 100%),
/// cancels through <c>CancelMibChangeNotify2</c>, and reports only default-route changes
/// (<see cref="WinNetConfig.IsDefaultRouteChange"/>), so idnet's own /1, /32 escape and /32 host-route writes never drop
/// a healthy control link. Arming tests are Windows-only; the row filter runs on any OS.</summary>
[Collection("win-network-monitor")]
public class WinNetworkMonitorTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Armed_Monitor_Idles_Without_Burning_Cpu()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // NotifyRouteChange2 only exists on Windows
        }

        using var self = Process.GetCurrentProcess();
        // The testhost's own first seconds (runner start-up, tiered JIT) burn ~250-300 ms on their own: wait (bounded)
        // for a quiet second BEFORE arming, so the measured second bills only the armed monitor. The last unarmed
        // reading goes into the failure message: a noisy host shows a high baseline, a spinning monitor a low one.
        var baseline = TimeSpan.Zero;
        for (var i = 0; i < 10; i++)
        {
            baseline = CpuUsedOver(self, TimeSpan.FromSeconds(1));
            if (baseline < TimeSpan.FromMilliseconds(50))
            {
                break;
            }
        }

        using var monitor = WinNetworkMonitor.TryStart(() => { });
        Assert.NotNull(monitor);
        Thread.Sleep(200); // settle: the registration is armed, nothing else of this test runs

        var used = CpuUsedOver(self, TimeSpan.FromSeconds(1));

        Assert.True(used < TimeSpan.FromMilliseconds(250),
            $"the armed monitor's process burned {used.TotalMilliseconds:F0} ms of CPU in a 1 s idle window "
            + $"(last unarmed 1 s before arming: {baseline.TotalMilliseconds:F0} ms; a baseline near the armed figure means host noise, not the monitor)");
    }

    private static TimeSpan CpuUsedOver(Process self, TimeSpan window)
    {
        self.Refresh();
        var before = self.TotalProcessorTime;
        Thread.Sleep(window);
        self.Refresh();
        return self.TotalProcessorTime - before;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Dispose_Is_Idempotent()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // NotifyRouteChange2 only exists on Windows
        }

        var monitor = WinNetworkMonitor.TryStart(() => { });
        Assert.NotNull(monitor);

        Assert.Null(Record.Exception(monitor.Dispose)); // cancels the registration
        Assert.Null(Record.Exception(monitor.Dispose)); // the handle is already gone — a no-op
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("0.0.0.0", 0, true)]       // a default route added / removed / re-metricked: a handover
    [InlineData("0.0.0.0", 1, false)]      // idnet's /1 halves
    [InlineData("128.0.0.0", 1, false)]
    [InlineData("203.0.113.10", 32, false)] // the server escape and per-destination host routes
    public void Only_A_Default_Route_Row_Signals(string dest, int prefixLength, bool signals)
    {
        var row = new WinNetConfig.MibIpForwardRow2
        {
            DestinationPrefix = new WinNetConfig.IpAddressPrefix { Prefix = new WinNetConfig.SockaddrInet(), PrefixLength = (byte)prefixLength },
            NextHop = new WinNetConfig.SockaddrInet(),
        };
        row.DestinationPrefix.Prefix.SetAddress(IPAddress.Parse(dest));
        row.NextHop.SetAddress(IPAddress.Parse("192.168.1.1"));

        var mem = Marshal.AllocHGlobal(Marshal.SizeOf<WinNetConfig.MibIpForwardRow2>());
        try
        {
            Marshal.StructureToPtr(row, mem, false);
            Assert.Equal(signals, WinNetConfig.IsDefaultRouteChange(mem));
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Callback_Without_Row_Data_Signals() =>
        Assert.True(WinNetConfig.IsDefaultRouteChange(IntPtr.Zero)); // nothing to rule the change out with
}
