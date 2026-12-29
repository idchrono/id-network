using System.Runtime.InteropServices;
using Xunit;
using IdNet.Client.Windows;

namespace IdNet.Tests;

/// <summary>The IdNet.Client.Windows half of the P/Invoke export check: the two types whose code lives in this
/// product project (<c>ServiceRuntime</c>'s SCM trio, <c>WinNetworkMonitor</c>'s NotifyRouteChange2 /
/// CancelMibChangeNotify2 — #407: the old NotifyRouteChangeCancel import was never an export). The
/// IdNet.Core-owned types (WinNetConfig, WinTun, WinDnsOverride) are checked in IdNet.Core.Tests'
/// <c>WinNetConfigTests</c> — spec #624 moved the Core-code tests to where the code lives.</summary>
public class WinPInvokeExportTests
{
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(typeof(ServiceRuntime))] // plan windows-client-real-service: the SCM trio (StartServiceCtrlDispatcherW / RegisterServiceCtrlHandlerExW / SetServiceStatus)
    [InlineData(typeof(WinNetworkMonitor))] // #407: NotifyRouteChange2 / CancelMibChangeNotify2 (the old NotifyRouteChangeCancel import was never an export)
    public void Every_System_PInvoke_Resolves_To_A_Real_Export(Type owner)
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the exports only exist on Windows
        }

        var imports = owner.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            .Select(m => (Method: m, Import: m.GetCustomAttributes(typeof(DllImportAttribute), false).Cast<DllImportAttribute>().SingleOrDefault()))
            .Where(x => x.Import is not null && x.Import.Value != "wintun.dll")
            .ToList();
        Assert.NotEmpty(imports);

        var missing = imports
            .Where(x => !NativeLibrary.TryGetExport(NativeLibrary.Load(x.Import!.Value), x.Import.EntryPoint ?? x.Method.Name, out _))
            .Select(x => $"{x.Import!.Value}!{x.Import.EntryPoint ?? x.Method.Name}");
        Assert.Empty(missing);
    }
}
