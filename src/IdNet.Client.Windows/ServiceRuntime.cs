using System.Runtime.InteropServices;
using IdNet.Client.App;

namespace IdNet.Client.Windows;

/// <summary>plan windows-client-real-service: the exe's Win32 SCM glue — the ONLY place in the client that touches
/// advapi32's service API, mirroring <c>WinNetConfig</c>'s struct-layout discipline (plain net10.0, declarations +
/// logic only, so the Linux-CI build compiles it unchanged; the live dispatch itself is deployment-time, it needs a
/// real SCM process context). Started with <c>--service</c> (the installer's binPath), <see cref="Run"/> hands the
/// process to the SCM: ServiceMain reports START_PENDING → RUNNING → STOP_PENDING → STOPPED and the control handler
/// turns STOP/PRESHUTDOWN/SHUTDOWN into a cancellation of the payload's stop token — which
/// <see cref="ClientHost.RunAsync"/> runs the exact existing graceful teardown on. The client's arguments never
/// travel in binPath: they are loaded from the installer-generated <c>service-args.json</c> beside the exe.</summary>
public static class ServiceRuntime
{
    // ---- Win32 constants, values straight from the headers (winnt.h / winsvc.h) ---------------------------------

    private const uint ServiceWin32OwnProcess = 0x00000010; // SERVICE_WIN32_OWN_PROCESS
    private const uint ServiceStartPending = 0x00000002;    // SERVICE_START_PENDING
    private const uint ServiceStopPending = 0x00000003;     // SERVICE_STOP_PENDING
    private const uint ServiceRunning = 0x00000004;         // SERVICE_RUNNING
    private const uint ServiceStopped = 0x00000001;         // SERVICE_STOPPED

    private const uint ServiceControlStop = 0x00000001;         // SERVICE_CONTROL_STOP
    private const uint ServiceControlShutdown = 0x00000005;     // SERVICE_CONTROL_SHUTDOWN
    private const uint ServiceControlInterrogate = 0x00000004;  // SERVICE_CONTROL_INTERROGATE
    private const uint ServiceControlPreshutdown = 0x0000000F;  // SERVICE_CONTROL_PRESHUTDOWN

    private const uint ServiceAcceptStop = 0x00000001;        // SERVICE_ACCEPT_STOP
    private const uint ServiceAcceptShutdown = 0x00000002;    // SERVICE_ACCEPT_SHUTDOWN
    private const uint ServiceAcceptPreshutdown = 0x00000100; // SERVICE_ACCEPT_PRESHUTDOWN

    private const uint NoError = 0;                        // NO_ERROR — the control handler's success return
    private const uint ErrorCallNotImplemented = 120;      // ERROR_CALL_NOT_IMPLEMENTED
    private const int ErrorFailedServiceControllerConnect = 1063; // ERROR_FAILED_SERVICE_CONTROLLER_CONNECT — the process was NOT started by the SCM

    private const uint StartPendingCheckPoint = 1000;
    private const uint StartPendingWaitHint = 10000; // ms — the SCM grants patience before judging a stalled START_PENDING

    // ---- the SCM thread state (the handler and ServiceMain run on different SCM threads, hence the gate) --------

    private static readonly object StatusGate = new();
    private static readonly CancellationTokenSource StopCts = new();
    private static readonly ServiceMainProc MainThunk = ServiceMain;                       // rooted forever: the SCM keeps raw function pointers across threads long after the marshalled call returned — a collected delegate would be a corrupted SCM callback
    private static readonly ServiceControlHandlerProc HandlerThunk = Handler;
    private static ServiceStatus _status = new() { CurrentState = ServiceStartPending };   // pre-seeded so an ultra-early INTERROGATE still reports a legal state
    private static IntPtr _statusHandle;
    private static string _usage = "";   // set by Run before the dispatcher spawns the ServiceMain thread
    private static int _exitCode;

    /// <summary>plan windows-client-real-service: the <c>--service</c> entrypoint (Program.cs routes here). The
    /// process arguments are deliberately ignored — the real args live in service-args.json beside the exe, binPath
    /// carries nothing but <c>&lt;exe&gt; --service</c>. Builds the one-entry dispatch table and calls
    /// StartServiceCtrlDispatcher, which BLOCKS the main thread until ServiceMain has reported STOPPED; that is the
    /// design. Not started by the SCM (ERROR_FAILED_SERVICE_CONTROLLER_CONNECT 1063 — e.g. someone typed it in a
    /// terminal) → no fallback behavior: the clear refusal line on stderr and exit 1.</summary>
    public static int Run(string[] rawArgs, string usage)
    {
        _usage = usage;
        var entry = new ServiceTableEntry { ServiceName = WinPlatform.ServiceName, ServiceMain = Marshal.GetFunctionPointerForDelegate(MainThunk) };
        // The native side walks the table until a NULL-terminated entry — the second, all-default entry is the required terminator.
        if (!StartServiceCtrlDispatcherW([entry, default]))
        {
            var (message, exit) = DispatcherFailure(Marshal.GetLastWin32Error());
            Console.Error.WriteLine(message);
            return exit;
        }

        return _exitCode; // ServiceMain's verdict: 0 after a graceful stop, nonzero on a payload failure (SCM recovery counts it)
    }

    /// <summary>The dispatcher-failure verdict, extracted so it stays inspectable off-Windows (ServiceRuntimeTests):
    /// the not-an-SCM-process case gets the clear refusal and exit 1, everything else a plain dispatcher-failed
    /// line and exit 1 — no fallback behavior either way.</summary>
    internal static (string Message, int Exit) DispatcherFailure(int win32Error) =>
        win32Error == ErrorFailedServiceControllerConnect
            ? ("--service is only meaningful when started by the service control manager (scripts/install-service-windows.ps1 installs the service)", 1)
            : ($"--service: the SCM dispatcher failed (Win32 error {win32Error})", 1);

    /// <summary>Resolves the service args file beside the exe — overridable for the off-Windows tests (house
    /// test-seam style, cf. WinPlatform's ExecutablePathProvider). AppContext.BaseDirectory is the exe directory
    /// under PublishSingleFile (Assembly.Location is empty there, which is exactly why this must not use it).</summary>
    internal static Func<string>? ArgsPathProvider { get; set; }

    internal static string ArgsPath() => ArgsPathProvider?.Invoke() ?? Path.Combine(AppContext.BaseDirectory, "service-args.json");

    /// <summary>The SCM-thread payload: load service-args.json beside the exe, report RUNNING once it parsed (the
    /// service is up and its args are known — a bad file fails BEFORE this, never reporting a running service), then
    /// hand the args verbatim to the shared host and block until the stop token (SCM STOP/PRESHUTDOWN) runs the
    /// graceful teardown. internal so the off-Windows tests can drive the args-file failure path; throws with the
    /// clear, path-naming error from <see cref="ServiceArgs.Load"/> — ServiceMain turns any payload exception into a
    /// logged failure + STOPPED with a nonzero exit code (SCM recovery counts it, intended).</summary>
    internal static async Task<int> PayloadAsync(string usage)
    {
        var args = ServiceArgs.Load(ArgsPath());
        Report(ServiceRunning, ServiceAcceptStop | ServiceAcceptShutdown | ServiceAcceptPreshutdown);
        return await ClientHost.RunAsync(args, new ClientHostOptions(WinPlatform.ServiceName, usage, new WinPlatform())
        {
            TokenFile = Path.Combine(AppContext.BaseDirectory, "web-token.txt"), // the operator retrieves the auto-generated web token from beside the exe (plan windows-client-real-service)
        }, StopCts.Token);
    }

    private static void ServiceMain(uint argc, IntPtr argv)
    {
        var handle = RegisterServiceCtrlHandlerExW(WinPlatform.ServiceName, HandlerThunk, IntPtr.Zero);
        if (handle == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            AppLog.Add($"--service: registering with the SCM failed (Win32 error {error})");
            Console.Error.WriteLine($"--service: registering with the SCM failed (Win32 error {error})");
            _exitCode = 1;
            return; // no status handle → nothing can be reported to the SCM; the process ends nonzero
        }

        lock (StatusGate) { _statusHandle = handle; }

        // START_PENDING while the payload comes up, with STOP/PRESHUTDOWN/SHUTDOWN accepted from the very start so a
        // stop during startup cancels the payload instead of timing out (checkpoint/waitHint per the plan).
        Report(ServiceStartPending, ServiceAcceptStop | ServiceAcceptShutdown | ServiceAcceptPreshutdown, checkPoint: StartPendingCheckPoint, waitHint: StartPendingWaitHint);

        try
        {
            _exitCode = PayloadAsync(_usage).GetAwaiter().GetResult(); // blocks this SCM thread until the payload is done — the dispatcher's blocking design
        }
        catch (Exception ex)
        {
            // A payload failure (unusable service-args.json, engine crash, …) is a REAL failure: log it (the web log
            // tail + stderr) and report STOPPED nonzero so the SCM's recovery actions count it (intended).
            AppLog.Add($"--service: {ex.Message}");
            Console.Error.WriteLine($"--service: {ex.Message}");
            _exitCode = 1;
        }

        Report(ServiceStopPending, waitHint: StartPendingWaitHint); // controls no longer accepted once stopping; the teardown (routes, stats flush) is underway
        Report(ServiceStopped, win32ExitCode: (uint)_exitCode);
    }

    private static uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ServiceControlStop:
            case ServiceControlPreshutdown:
            case ServiceControlShutdown:
                // The SCM's stop reaches the payload as a token cancellation — ClientHost.RunAsync then runs the
                // exact existing teardown; THIS thread only cancels and returns NO_ERROR (the main path reports
                // STOP_PENDING/STOPPED once the payload unwinds).
                StopCts.Cancel();
                return NoError;

            case ServiceControlInterrogate:
                lock (StatusGate) { SetServiceStatus(_statusHandle, ref _status); } // just re-report the current status
                return NoError;

            default:
                return ErrorCallNotImplemented;
        }
    }

    /// <summary>Reports the service status to the SCM under the gate. Best-effort: a failed report is logged,
    /// never fatal (the SCM's default pacing takes over).</summary>
    private static void Report(uint currentState, uint controlsAccepted = 0, uint checkPoint = 0, uint waitHint = 0, uint win32ExitCode = 0)
    {
        lock (StatusGate)
        {
            _status.ServiceType = ServiceWin32OwnProcess;
            _status.CurrentState = currentState;
            _status.ControlsAccepted = controlsAccepted;
            _status.Win32ExitCode = win32ExitCode;
            _status.ServiceSpecificExitCode = 0;
            _status.CheckPoint = checkPoint;
            _status.WaitHint = waitHint;
            if (!SetServiceStatus(_statusHandle, ref _status))
            {
                AppLog.Add($"--service: SetServiceStatus({currentState}) failed (Win32 error {Marshal.GetLastWin32Error()})");
            }
        }
    }

    // ---- advapi32 marshalling (layouts per winsvc.h; ServiceRuntimeTests pins the sizes/offsets) ----------------

    /// <summary>SERVICE_STATUS — seven DWORDs, 28 bytes, no padding.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ServiceStatus
    {
        public uint ServiceType;             // dwServiceType
        public uint CurrentState;            // dwCurrentState
        public uint ControlsAccepted;        // dwControlsAccepted
        public uint Win32ExitCode;           // dwWin32ExitCode
        public uint ServiceSpecificExitCode; // dwServiceSpecificExitCode
        public uint CheckPoint;              // dwCheckPoint
        public uint WaitHint;                // dwWaitHint
    }

    /// <summary>SERVICE_TABLE_ENTRYW — the service name (LPWSTR) + ServiceMain's entry point; two pointers, 16 bytes on x64/arm64.
    /// StartServiceCtrlDispatcher's lpServiceStartTable requires the LAST entry to have NULL members designating the
    /// table's end ("The members of the last entry in the table must have NULL values to designate the end of the
    /// table") — .NET's own ServiceBase allocates the same terminator entry.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct ServiceTableEntry
    {
        public string ServiceName;
        public IntPtr ServiceMain;
    }

    private delegate void ServiceMainProc(uint argc, IntPtr argv); // LPSERVICE_MAIN_FUNCTIONW
    private delegate uint ServiceControlHandlerProc(uint control, uint eventType, IntPtr eventData, IntPtr context); // LPHANDLER_FUNCTION_EX

    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool StartServiceCtrlDispatcherW([MarshalAs(UnmanagedType.LPArray, SizeConst = 2)] ServiceTableEntry[] serviceTable);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr RegisterServiceCtrlHandlerExW(string serviceName, ServiceControlHandlerProc handler, IntPtr context);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SetServiceStatus(IntPtr statusHandle, ref ServiceStatus status);
}
