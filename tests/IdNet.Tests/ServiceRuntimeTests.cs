using System.Runtime.InteropServices;
using IdNet.Client.App;
using IdNet.Client.Windows;
using Xunit;

namespace IdNet.Tests;

/// <summary>plan windows-client-real-service: the SCM glue's testable surface. The live dispatch —
/// StartServiceCtrlDispatcher and the ServiceMain state machine running on real SCM threads — cannot run in this
/// sandbox (the process is not an SCM child, and on Linux advapi32 does not even load), so that is deployment-time.
/// Pinned here is the process-side contract: the dispatcher-failure verdict, the payload's args-file resolution
/// (a missing/broken service-args.json must fail with a clear, path-naming error BEFORE anything else happens),
/// and the SERVICE_STATUS / SERVICE_TABLE_ENTRY layouts per the Win32 headers.</summary>
public class ServiceRuntimeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"idnet-service-runtime-{Guid.NewGuid():N}");

    public ServiceRuntimeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        ServiceRuntime.ArgsPathProvider = null; // the seam is process-global state — restore it for the other tests
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ---- the dispatcher-failure verdict (pure, works off-Windows) -----------------------------------------

    [Fact]
    public void Not_An_Scm_Process_Maps_To_The_Clear_Refusal_And_Exit_1()
    {
        var (message, exit) = ServiceRuntime.DispatcherFailure(1063); // ERROR_FAILED_SERVICE_CONTROLLER_CONNECT

        Assert.Contains("--service is only meaningful when started by the service control manager", message);
        Assert.Equal(1, exit);
    }

    [Fact]
    public void Any_Other_Dispatcher_Failure_Also_Exits_1_With_A_Line()
    {
        var (message, exit) = ServiceRuntime.DispatcherFailure(5); // ERROR_ACCESS_DENIED

        Assert.Contains("SCM dispatcher failed", message);
        Assert.Contains("5", message);
        Assert.Equal(1, exit);
    }

    // ---- the payload's args-file resolution (the seam the off-Windows tests drive) ------------------------

    [Fact]
    public async Task Args_Default_To_The_Exe_Directory_Via_AppContext()
    {
        ServiceRuntime.ArgsPathProvider = null; // production resolution: beside the exe (PublishSingleFile-safe — Assembly.Location is empty there)

        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "service-args.json"), ServiceRuntime.ArgsPath());
        await Task.CompletedTask; // keep the async shape of the class' payload test below
    }

    [Fact]
    public async Task Payload_With_Missing_Args_File_Fails_Clearly_Before_Anything_Else()
    {
        ServiceRuntime.ArgsPathProvider = () => Path.Combine(_dir, "absent.json");

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ServiceRuntime.PayloadAsync("usage"));

        // ServiceMain turns this into a logged failure + STOPPED nonzero — never a running service.
        Assert.Contains("service args file is missing", ex.Message);
        Assert.Contains("absent.json", ex.Message);
    }

    [Fact]
    public async Task Payload_With_Broken_Args_Json_Fails_Clearly_Too()
    {
        var path = Path.Combine(_dir, "service-args.json");
        File.WriteAllText(path, "{\"--web\":");
        ServiceRuntime.ArgsPathProvider = () => path;

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ServiceRuntime.PayloadAsync("usage"));

        Assert.Contains("not valid JSON", ex.Message);
        Assert.Contains(path, ex.Message);
    }

    // ---- layout discipline (SERVICE_STATUS per winsvc.h — WinNetConfigTests pins its rows the same way) ----

    [Theory]
    [InlineData(typeof(ServiceRuntime.ServiceStatus), 28)]     // seven DWORDs
    [InlineData(typeof(ServiceRuntime.ServiceTableEntry), 16)] // name (LPWSTR) + ServiceMain (pointer)
    public void Scm_Structs_Marshal_To_The_Native_Size(Type type, int size) => Assert.Equal(size, Marshal.SizeOf(type));

    [Theory]
    [InlineData("ServiceType", 0)]              // dwServiceType
    [InlineData("CurrentState", 4)]             // dwCurrentState
    [InlineData("ControlsAccepted", 8)]         // dwControlsAccepted
    [InlineData("Win32ExitCode", 12)]           // dwWin32ExitCode
    [InlineData("ServiceSpecificExitCode", 16)] // dwServiceSpecificExitCode
    [InlineData("CheckPoint", 20)]              // dwCheckPoint
    [InlineData("WaitHint", 24)]                // dwWaitHint
    public void ServiceStatus_Fields_Sit_At_The_Native_Offsets(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<ServiceRuntime.ServiceStatus>(field));

    [Fact]
    public void ServiceTableEntry_Carries_The_Service_Name_Pointer_First()
    {
        Assert.Equal(0, (int)Marshal.OffsetOf<ServiceRuntime.ServiceTableEntry>("ServiceName"));
        Assert.Equal(8, (int)Marshal.OffsetOf<ServiceRuntime.ServiceTableEntry>("ServiceMain"));
    }

    // ---- the off-SCM refusal, for real (Windows only — advapi32.dll does not exist elsewhere) ---------------

    /// <summary>This process is a test runner, not an SCM child, so the dispatcher fails immediately with
    /// ERROR_FAILED_SERVICE_CONTROLLER_CONNECT — exactly the deployment-independent half of the design (a real
    /// SCM start is deployment-time). Fails fast; never blocks.</summary>
    [Fact]
    public void Service_Outside_The_Scm_Exits_1()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // advapi32.dll cannot be loaded off-Windows — the verdict above pins the logic
        }

        Assert.Equal(1, ServiceRuntime.Run([], "usage"));
    }
}
