using System.Net;
using System.Runtime.InteropServices;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The default-route row filter of the Windows network-change watch (#407): <c>WinNetConfig.IsDefaultRouteChange</c>
/// reads a marshalled <see cref="WinNetConfig.MibIpForwardRow2"/> and signals only default-route changes, so idnet's own
/// /1, /32 escape and /32 host-route writes never drop a healthy control link. Runs on any OS (pure marshaling + filter —
/// the <c>NotifyRouteChange2</c> arming side that consumes it stays in IdNet.Client.Windows.Tests). Spec #624: the filter
/// is Core's <c>WinNetConfig</c> code, so the row-filter tests moved here from WinNetworkMonitorTests with the rest of
/// the marshaled-layout coverage.</summary>
public class WinNetConfigRowFilterTests
{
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
