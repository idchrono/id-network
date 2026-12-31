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
/// the SERVICE_STATUS / SERVICE_TABLE_ENTRY layouts per the Win32 headers — and, plan
/// windows-service-self-update-restart: the self-stop machinery (the update-restart exit-code shape, the watchdog's
/// arm/disarm decisions through the seams, RequestRestart's worker cancel), all off-Windows.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class ServiceRuntimeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"idnet-service-runtime-{Guid.NewGuid():N}");

    public ServiceRuntimeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        ServiceRuntime.ArgsPathProvider = null; // the seam is process-global state — restore it for the other tests
        ServiceRuntime.WatchdogArmer = null;    // the self-stop seams are process-global too — restore them for the other tests
        ServiceRuntime.WatchdogDisarmer = null;
        ServiceRuntime.ResetForTests();         // fresh stop token + cleared request record + no armed watchdog for the next test
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ---- the dispatcher-failure verdict (pure, works off-Windows) -----------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Not_An_Scm_Process_Maps_To_The_Clear_Refusal_And_Exit_1()
    {
        var (message, exit) = ServiceRuntime.DispatcherFailure(1063); // ERROR_FAILED_SERVICE_CONTROLLER_CONNECT

        Assert.Contains("--service is only meaningful when started by the service control manager", message);
        Assert.Equal(1, exit);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Any_Other_Dispatcher_Failure_Also_Exits_1_With_A_Line()
    {
        var (message, exit) = ServiceRuntime.DispatcherFailure(5); // ERROR_ACCESS_DENIED

        Assert.Contains("SCM dispatcher failed", message);
        Assert.Contains("5", message);
        Assert.Equal(1, exit);
    }

    // ---- the payload's args-file resolution (the seam the off-Windows tests drive) ------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Args_Default_To_The_Exe_Directory_Via_AppContext()
    {
        ServiceRuntime.ArgsPathProvider = null; // production resolution: beside the exe (PublishSingleFile-safe — Assembly.Location is empty there)

        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "service-args.json"), ServiceRuntime.ArgsPath());
        await Task.CompletedTask; // keep the async shape of the class' payload test below
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Payload_With_Missing_Args_File_Fails_Clearly_Before_Anything_Else()
    {
        ServiceRuntime.ArgsPathProvider = () => Path.Combine(_dir, "absent.json");

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ServiceRuntime.PayloadAsync("usage"));

        // ServiceMain turns this into a logged failure + STOPPED nonzero — never a running service.
        Assert.Contains("service args file is missing", ex.Message);
        Assert.Contains("absent.json", ex.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Payload_With_Broken_Args_Json_Fails_Clearly_Too()
    {
        var path = Path.Combine(_dir, "service-args.json");
        File.WriteAllText(path, "{\"--web\":");
        ServiceRuntime.ArgsPathProvider = () => path;

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ServiceRuntime.PayloadAsync("usage"));

        Assert.Contains("not valid JSON", ex.Message);
        Assert.Contains(path, ex.Message);
    }

    // ---- the self-stop machinery (plan windows-service-self-update-restart — all decisions through the seams) ----

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Requested_Update_Restart_Code_Resolves_To_The_Distinctive_1066_Shape()
    {
        var (win32, specific) = ServiceRuntime.ResolveStoppedExit(payloadExit: 0, requestedExit: ServiceRuntime.UpdateRestartExitCode);

        Assert.Equal(1066u, win32); // ERROR_SERVICE_SPECIFIC_ERROR — the SCM counts the self-initiated stop as a failure
        Assert.Equal(1u, specific);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0)]    // a graceful SCM stop stays a clean stop
    [InlineData(1)]    // a payload's own failure keeps its plain shape (counts for recovery exactly as it always did)
    [InlineData(7034)] // …and so does any other nonzero verdict
    public void Without_A_Request_The_Payload_Exit_Passes_Through_Plainly(int payloadExit)
    {
        var (win32, specific) = ServiceRuntime.ResolveStoppedExit(payloadExit, requestedExit: null);

        Assert.Equal((uint)payloadExit, win32);
        Assert.Equal(0u, specific);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Non_Special_Requested_Code_Reports_Plainly()
    {
        var (win32, specific) = ServiceRuntime.ResolveStoppedExit(payloadExit: 0, requestedExit: 42);

        Assert.Equal(42u, win32);
        Assert.Equal(0u, specific);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void RequestRestart_Records_The_Code_Arms_The_Watchdog_And_Cancels_The_Stop_Token()
    {
        var armed = new List<TimeSpan>();
        ServiceRuntime.WatchdogArmer = armed.Add;

        Assert.Null(ServiceRuntime.RequestedExitCode()); // a fresh slate records nothing
        ServiceRuntime.RequestRestart(ServiceRuntime.UpdateRestartExitCode);

        // the recorded request, resolved exactly as ServiceMain resolves it for the final STOPPED report:
        Assert.Equal(ServiceRuntime.UpdateRestartExitCode, ServiceRuntime.RequestedExitCode());
        var (win32, specific) = ServiceRuntime.ResolveStoppedExit(payloadExit: 0, requestedExit: ServiceRuntime.RequestedExitCode());
        Assert.Equal(1066u, win32);
        Assert.Equal(1u, specific);

        Assert.Equal([ServiceRuntime.WatchdogTimeout], armed); // the watchdog is armed for the teardown it is about to guard

        // the stop token is cancelled FROM A WORKER — the update API's request thread gets its beat to answer
        Assert.True(ServiceRuntime.StopToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)), "the worker's cancel never landed");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Handler_Stop_Case_Arms_The_Watchdog_Without_Disarming_It()
    {
        var armed = new List<TimeSpan>();
        var disarms = 0;
        ServiceRuntime.WatchdogArmer = armed.Add;
        ServiceRuntime.WatchdogDisarmer = () => disarms++;

        Assert.Equal(0u, ServiceRuntime.Handler(1, 0, IntPtr.Zero, IntPtr.Zero)); // 1 = SERVICE_CONTROL_STOP — NO_ERROR

        Assert.Equal([ServiceRuntime.WatchdogTimeout], armed); // the stop case arms the watchdog…
        Assert.Equal(0, disarms);                              // …and must not disarm it — only the payload's completion does
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void DisarmWatchdog_Goes_Through_The_Seam()
    {
        var disarms = 0;
        ServiceRuntime.WatchdogDisarmer = () => disarms++;

        ServiceRuntime.DisarmWatchdog(); // ServiceMain calls this once the payload completed (before the STOP_PENDING report)

        Assert.Equal(1, disarms);
    }

    /// <summary>The production arming branch (seams null) creates and disposes the real one-shot timer without ever
    /// letting it fire — a disarmed watchdog must never FailFast the test runner, which is why the budget here is
    /// minutes and the disarm is in the finally.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Production_Watchdog_Arm_Then_Disarm_Never_Fires_The_Fallback() // meaningfulness: the assertion is the absence of a throw — production watchdog arm/disarm completes without firing the fallback (the 10-minute timer cannot elapse inside the test)
    {
        try
        {
            ServiceRuntime.ArmWatchdog(TimeSpan.FromMinutes(10)); // a real timer under the gate — it can never fire within the test
        }
        finally
        {
            ServiceRuntime.DisarmWatchdog();
        }
    }

    // ---- layout discipline (SERVICE_STATUS per winsvc.h — WinNetConfigTests pins its rows the same way) ----

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(typeof(ServiceRuntime.ServiceStatus), 28)]     // seven DWORDs
    [InlineData(typeof(ServiceRuntime.ServiceTableEntry), 16)] // name (LPWSTR) + ServiceMain (pointer)
    public void Scm_Structs_Marshal_To_The_Native_Size(Type type, int size) => Assert.Equal(size, Marshal.SizeOf(type));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("ServiceType", 0)]              // dwServiceType
    [InlineData("CurrentState", 4)]             // dwCurrentState
    [InlineData("ControlsAccepted", 8)]         // dwControlsAccepted
    [InlineData("Win32ExitCode", 12)]           // dwWin32ExitCode
    [InlineData("ServiceSpecificExitCode", 16)] // dwServiceSpecificExitCode
    [InlineData("CheckPoint", 20)]              // dwCheckPoint
    [InlineData("WaitHint", 24)]                // dwWaitHint
    public void ServiceStatus_Fields_Sit_At_The_Native_Offsets(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<ServiceRuntime.ServiceStatus>(field));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ServiceTableEntry_Carries_The_Service_Name_Pointer_First()
    {
        Assert.Equal(0, (int)Marshal.OffsetOf<ServiceRuntime.ServiceTableEntry>("ServiceName"));
        Assert.Equal(8, (int)Marshal.OffsetOf<ServiceRuntime.ServiceTableEntry>("ServiceMain"));
    }

    // ---- the off-SCM refusal, for real (Windows only — advapi32.dll does not exist elsewhere) ---------------

    /// <summary>This process is a test runner, not an SCM child, so the dispatcher fails immediately with
    /// ERROR_FAILED_SERVICE_CONTROLLER_CONNECT — exactly the deployment-independent half of the design (a real
    /// SCM start is deployment-time). Fails fast; never blocks.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Service_Outside_The_Scm_Exits_1()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // advapi32.dll cannot be loaded off-Windows — the verdict above pins the logic
        }

        Assert.Equal(1, ServiceRuntime.Run([], "usage"));
    }
}
