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
/// travel in binPath: they are loaded from the installer-generated <c>service-args.json</c> beside the exe.
/// plan windows-service-self-update-restart: the service can also stop ITSELF — <see cref="RequestRestart"/> rides
/// the same graceful teardown, the STOPPED report takes a distinctive failure shape so the SCM's configured recovery
/// actions restart the (already replaced) binary, and a watchdog turns a hung teardown into a FailFast that recovery
/// restarts all the same.</summary>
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
    private const uint ServiceAcceptPauseContinue = 0x00000002; // SERVICE_ACCEPT_PAUSE_CONTINUE — never accepted by this service; the constant exists only so the wrong value below can't silently come back
    private const uint ServiceAcceptShutdown = 0x00000004;    // SERVICE_ACCEPT_SHUTDOWN — was 0x2 (= PAUSE_CONTINUE) until the 2026-10-18 live capture: the SCM's sc-query showed "PAUSABLE" and no SHUTDOWN, exposing the constant
    private const uint ServiceAcceptPreshutdown = 0x00000100; // SERVICE_ACCEPT_PRESHUTDOWN

    private const uint NoError = 0;                        // NO_ERROR — the control handler's success return
    private const uint ErrorCallNotImplemented = 120;      // ERROR_CALL_NOT_IMPLEMENTED
    private const int ErrorFailedServiceControllerConnect = 1063; // ERROR_FAILED_SERVICE_CONTROLLER_CONNECT — the process was NOT started by the SCM

    private const uint StartPendingCheckPoint = 1000;
    private const uint StartPendingWaitHint = 10000; // ms — the SCM grants patience before judging a stalled START_PENDING

    private const int ErrorServiceSpecificError = 1066; // ERROR_SERVICE_SPECIFIC_ERROR — the exit code whose presence makes dwServiceSpecificExitCode meaningful; the update-restart request carries it and resolves to the (1066, specific 1) STOPPED shape
    private const uint UpdateRestartSpecificExitCode = 1; // dwServiceSpecificExitCode of the update-restart shape — "the new build is installed; this stop is the planned restart"

    // ---- the SCM thread state (the handler and ServiceMain run on different SCM threads, hence the gate) --------

    private static readonly object StatusGate = new();
    private static CancellationTokenSource StopCts = new();   // not readonly: ResetForTests swaps in a fresh token per test (the static outlives any single test)
    private static volatile bool _restartRequested;           // plan windows-service-self-update-restart: RequestRestart's "a self-stop was requested" mark — the update API's worker races ServiceMain's unwind, so visibility must not depend on luck
    private static int _requestedExitCode;                    // the exit code RequestRestart recorded — read through Volatile.Read only after the flag above was seen
    private static readonly object WatchdogGate = new();      // Handler (SCM threads), RequestRestart (the update API's worker) and ServiceMain (the SCM main thread) race the arm/disarm — one watchdog, always
    private static Thread? _watchdogThread;                   // the production watchdog: a DEDICATED thread, not a pool timer — its whole job is to fire when everything else (including the threadpool) is stuck
    private static int _watchdogEpoch;                        // bumped on every arm/disarm and once when a fire commits — a callback whose captured epoch went stale was disarmed mid-flight and must not FailFast a cleanly stopped service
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
        IsServiceMode = true; // the process was routed here as the service — the self-update's restart-plan decision reads this instead of probing (see the property's docs)
        _usage = usage;
        var entry = new ServiceTableEntry { ServiceName = WinPlatform.ServiceName, ServiceMain = Marshal.GetFunctionPointerForDelegate(MainThunk) };
        // The native side walks the table until a NULL-terminated entry — the second, all-default entry is the required terminator.
        if (!StartServiceCtrlDispatcherW([entry, default]))
        {
            var (message, exit) = DispatcherFailure(Marshal.GetLastWin32Error());
            Console.Error.WriteLine(message);
            return exit;
        }

        return _exitCode; // ServiceMain's verdict: 0 after a graceful stop, nonzero on a payload failure or a self-requested restart (SCM recovery counts it)
    }

    /// <summary>The dispatcher-failure verdict, extracted so it stays inspectable off-Windows (ServiceRuntimeTests):
    /// the not-an-SCM-process case gets the clear refusal and exit 1, everything else a plain dispatcher-failed
    /// line and exit 1 — no fallback behavior either way.</summary>
    internal static (string Message, int Exit) DispatcherFailure(int win32Error) =>
        win32Error == ErrorFailedServiceControllerConnect
            ? ("--service is only meaningful when started by the service control manager (idnet-client-win.exe install-service registers the service)", 1)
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
        _ = Task.Run(async () => // debug: the SCM-delivery probe: the reports channel is proven to work at start — this keeps re-asserting RUNNING+accepts every minute, both refreshing the SCM's accepted-controls record and marking the report channel alive mid-life
        {
            while (true)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(60), StopCts.Token); }
                catch (OperationCanceledException) { return; }
                Report(ServiceRunning, ServiceAcceptStop | ServiceAcceptShutdown | ServiceAcceptPreshutdown);
                AppLog.Debug("status re-report sent (RUNNING, stop/shutdown/preshutdown accepted)");
            }
        });
        return await ClientHost.RunAsync(args, new ClientHostOptions(WinPlatform.ServiceName, usage, new WinPlatform())
        {
            TokenFile = Path.Combine(AppContext.BaseDirectory, "web-token.txt"), // the operator retrieves the auto-generated web token from beside the exe (plan windows-client-real-service)
            LogStore = DesktopLogStorage.TryOpen(),                             // plan sqlite-storage-and-server-dashboard task 12: same idnet.db persistence as interactive runs; failure → ring-only, never fatal.
        }, StopCts.Token);
    }

    private static void ServiceMain(uint argc, IntPtr argv)
    {
        var handle = RegisterServiceCtrlHandlerExW(WinPlatform.ServiceName, HandlerThunk, IntPtr.Zero);
        if (handle == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            AppLog.Error($"--service: registering with the SCM failed (Win32 error {error})");
            Console.Error.WriteLine($"--service: registering with the SCM failed (Win32 error {error})");
            _exitCode = 1;
            return; // no status handle → nothing can be reported to the SCM; the process ends nonzero
        }

        lock (StatusGate) { _statusHandle = handle; }
        AppLog.Info($"--service: control handler registered (handle {handle})"); // the delivery investigation needs to know the registration itself took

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
            AppLog.Error($"--service: {ex.Message}");
            Console.Error.WriteLine($"--service: {ex.Message}");
            _exitCode = 1;
        }

        AppLog.Info($"--service: payload completed (exit {_exitCode})"); // the second fact of any stop investigation (after the control-arrival line): did the payload EVER unwind
        DisarmWatchdog(); // plan windows-service-self-update-restart: the payload completed — the FailFast fallback is no longer wanted (the STOPPED report is next)

        // plan windows-service-self-update-restart: a self-requested restart wins over the payload's own verdict —
        // the requested exit code (a volatile read; RequestRestart races this unwind from a worker) becomes the
        // process's verdict, and the STOPPED report takes the distinctive 1066/specific-1 failure shape so the SCM's
        // configured recovery actions restart the new binary.
        var requestedExit = RequestedExitCode();
        if (requestedExit is not null)
        {
            _exitCode = requestedExit.Value;
        }

        var (stoppedWin32ExitCode, stoppedSpecificExitCode) = ResolveStoppedExit(_exitCode, requestedExit);
        Report(ServiceStopPending, waitHint: StartPendingWaitHint); // controls no longer accepted once stopping; the teardown (routes, stats flush) is underway
        Report(ServiceStopped, win32ExitCode: stoppedWin32ExitCode, serviceSpecificExitCode: stoppedSpecificExitCode);
    }

    /// <summary>The SCM's control callback (LPHANDLER_FUNCTION_EX, bound through <see cref="HandlerThunk"/>).
    /// internal so the off-Windows tests can drive the stop case's watchdog decision; the INTERROGATE case still
    /// touches real SCM state and stays deployment-time.</summary>
    internal static uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ServiceControlStop:
            case ServiceControlPreshutdown:
            case ServiceControlShutdown:
                // The SCM's stop reaches the payload as a token cancellation — ClientHost.RunAsync then runs the
                // exact existing teardown; THIS thread only cancels and returns NO_ERROR (the main path reports
                // STOP_PENDING/STOPPED once the payload unwinds). plan windows-service-self-update-restart: the
                // watchdog is armed here too — a teardown that never unwinds FailFasts the process so the recovery
                // actions restart the service.
                // The arrival log goes FIRST, before anything that could block: the live 2026-10-18 capture showed
                // SCM stops that never produced a single in-process line — knowing whether the control ARRIVED at
                // all is the first fact any stop investigation needs.
                AppLog.Info($"--service: SCM stop control received (type {control})");
                ArmWatchdog(WatchdogTimeout);
                StopCts.Cancel(); // the registered Shutdown() callback runs inline on this thread — its "shutting down…" log line is the confirmation it started
                return NoError;

            case ServiceControlInterrogate:
                AppLog.Info("--service: SCM interrogate received"); // the no-rights probe: `sc control <name> interrogate` needs no admin and proves whether ANY control reaches this handler
                lock (StatusGate) { SetServiceStatus(_statusHandle, ref _status); } // just re-report the current status
                return NoError;

            default:
                AppLog.Warn($"--service: unexpected SCM control {control} (ignored)"); // rare — but if the SCM ever sends one we were not told about, the log must say so
                return ErrorCallNotImplemented;
        }
    }

    // ---- the self-stop machinery (plan windows-service-self-update-restart) --------------------------------------
    // The update API stops the service ITSELF once the new binary is installed: the request rides the same graceful
    // teardown as an SCM stop, the final STOPPED report takes a distinctive failure shape (the SCM counts a
    // self-initiated nonzero stop as a failure — 7034 — and the configured recovery actions restart the new binary),
    // and a watchdog turns a hung teardown into a FailFast recovery also restarts. No child processes, no console
    // semantics, no Environment.Exit — the incident class this plan exists for.

    /// <summary>plan windows-service-self-update-restart: the watchdog's budget — one named value the deployment
    /// check may raise (the normal teardown is ~1–3 s: route deletes + one powershell spawn per adapter + node
    /// dispose; 20 s is generous headroom without making a stuck SCM wait feel eternal).</summary>
    internal static readonly TimeSpan WatchdogTimeout = TimeSpan.FromSeconds(WatchdogTimeoutSeconds);

    private const int WatchdogTimeoutSeconds = 20;

    /// <summary>plan windows-service-self-update-restart: the exit code the update path passes to
    /// <see cref="RequestRestart"/> — ERROR_SERVICE_SPECIFIC_ERROR (1066). internal so WinPlatform's restart branch
    /// and the tests share the one value; <see cref="ResolveStoppedExit"/> resolves it to the distinctive
    /// (1066, specific 1) STOPPED shape.</summary>
    internal const int UpdateRestartExitCode = ErrorServiceSpecificError;

    /// <summary>plan windows-service-self-update-restart (follow-up): whether THIS process entered the service through
    /// <see cref="Run"/> — i.e. it IS the SCM service. The self-update's restart-plan decision reads it: a service
    /// process knows what it is, so its restart always takes the SCM self-stop branch there; the `sc.exe` probe stays
    /// for interactive runs only, because the probe's child spawn can fail under AV pressure at the worst moment and
    /// read as "not running" (the 2026-10-18 press: a running service was sent down the interactive branch, whose
    /// console-less ctrlc "exit" turned out to be a silent no-op — the process stayed alive and the restart never
    /// happened). Set once by <see cref="Run"/>; tests flip it directly and <see cref="ResetForTests"/> clears it.</summary>
    internal static bool IsServiceMode { get; set; }

    /// <summary>plan windows-service-self-update-restart: the watchdog's arming seam — the off-Windows tests install
    /// a recorder here to pin WHO arms and WHEN, never touching real timers (house test-seam style, cf.
    /// ArgsPathProvider). Production (null) arms the real one-shot timer.</summary>
    internal static Action<TimeSpan>? WatchdogArmer { get; set; }

    /// <summary>The disarm counterpart of <see cref="WatchdogArmer"/> — ServiceMain's completion calls through it in
    /// the tests; production (null) disposes the real timer.</summary>
    internal static Action? WatchdogDisarmer { get; set; }

    /// <summary>The payload's stop token — the surface the off-Windows tests observe <see cref="RequestRestart"/>'s
    /// worker cancel through (the static CTS itself stays private; ResetForTests swaps it between tests).</summary>
    internal static CancellationToken StopToken => StopCts.Token;

    /// <summary>plan windows-service-self-update-restart: the service's SELF-stop — the update API (a Kestrel request
    /// thread) calls this once the new binary is installed. Records the requested exit code (the final STOPPED report
    /// resolves its shape with <see cref="ResolveStoppedExit"/>), arms the watchdog, then cancels the stop token from
    /// a WORKER (<see cref="Task.Run"/>) so the caller's request thread gets a beat to answer before the web host
    /// dies — the response is best-effort either way (the UI already tolerates the SSE drop and refetches). The
    /// cancel runs the registered <c>Shutdown()</c> on that worker and is idempotent — racing a real SCM STOP is
    /// fine: the same token, the same teardown, <c>ShutdownGuard</c> makes it single-shot, and ServiceMain reports
    /// STOPPED with the requested shape either way.</summary>
    internal static void RequestRestart(int exitCode)
    {
        Volatile.Write(ref _requestedExitCode, exitCode);
        _restartRequested = true; // raised after the code (a volatile write) — RequestedExitCode's readers see the pair atomically
        ArmWatchdog(WatchdogTimeout);
        // The cancel rides a DEDICATED thread, not the threadpool: the 2026-10-18 04:04 press died exactly because its
        // queued Task.Run cancel never got a pool thread in a wedged process — a thread the pool forgot is a thread
        // that never stops the service. Same immunity the watchdog thread has.
        new Thread(() => StopCts.Cancel()) { IsBackground = true, Name = "idnet-stop-request" }.Start();
    }

    /// <summary>The exit code <see cref="RequestRestart"/> recorded, null when no self-stop was requested (the
    /// volatile flag gates the code's read — RequestRestart writes the code before raising the flag). internal so
    /// the off-Windows tests pin the record step; ServiceMain is the production consumer.</summary>
    internal static int? RequestedExitCode() => _restartRequested ? Volatile.Read(ref _requestedExitCode) : null;

    /// <summary>plan windows-service-self-update-restart: the final STOPPED report's exit-code shape. An update
    /// restart (a SELF-initiated stop — no SCM stop request came in) must read as a failure so the configured
    /// recovery actions restart the new binary: win32 = ERROR_SERVICE_SPECIFIC_ERROR (1066) + specific = 1 —
    /// distinctive in <c>sc query</c> output (an update restart is not a payload crash), and any nonzero counts for
    /// recovery. Any other requested code reports plainly; with no request the payload's own exit code passes
    /// through unchanged (its nonzero failures keep counting for recovery exactly as they always did, 0 stays a
    /// clean stop). Extracted pure so the shape stays inspectable off-Windows (ServiceRuntimeTests).</summary>
    internal static (uint Win32ExitCode, uint ServiceSpecificExitCode) ResolveStoppedExit(int payloadExit, int? requestedExit) =>
        requestedExit switch
        {
            null => ((uint)payloadExit, 0),
            ErrorServiceSpecificError => ((uint)ErrorServiceSpecificError, UpdateRestartSpecificExitCode),
            var requested => ((uint)requested, 0),
        };

    /// <summary>Arms (or restarts) the watchdog countdown — the Handler's stop cases and <see cref="RequestRestart"/>
    /// both call this. Through <see cref="WatchdogArmer"/> the off-Windows tests observe the decision; production
    /// starts a fresh DEDICATED background thread per arm under the gate — never a threadpool timer, because the
    /// watchdog's whole job is to fire when everything else is stuck: a pool-timer callback is queued behind exactly
    /// the threads whose being stuck is what the watchdog exists for (the 2026-10-18 04:04 press: the timer never
    /// ran in a process whose update had just wedged). An in-flight stale thread is fenced by the epoch: it sleeps
    /// out its countdown, finds the epoch moved on, and exits without firing.</summary>
    internal static void ArmWatchdog(TimeSpan timeout)
    {
        var armer = WatchdogArmer;
        if (armer is not null) { armer(timeout); return; }

        lock (WatchdogGate)
        {
            _watchdogEpoch++;
            var epoch = _watchdogEpoch;
            _watchdogThread = new Thread(() => { Thread.Sleep(timeout); WatchdogFired(epoch); }) // one-shot: fires once, a re-arm replaces the thread (a stale one self-exits via the epoch)
            {
                IsBackground = true, // must never keep a dying process alive on its own account
                Name = "idnet-stop-watchdog",
            };
            _watchdogThread.Start();
        }
    }

    /// <summary>Disarms the watchdog — ServiceMain calls it when the payload completed (a completed teardown needs no
    /// FailFast fallback). Through <see cref="WatchdogDisarmer"/> the off-Windows tests observe the decision;
    /// production bumps the epoch under the gate so an in-flight watchdog thread no-ops when it wakes.</summary>
    internal static void DisarmWatchdog()
    {
        var disarmer = WatchdogDisarmer;
        if (disarmer is not null) { disarmer(); return; }

        lock (WatchdogGate)
        {
            _watchdogEpoch++;
            _watchdogThread = null;
        }
    }

    /// <summary>The watchdog's hard fallback: a hung teardown FailFasts the process — deliberate, per the plan:
    /// FailFast skips finalizers entirely (the observed hang class dies with it), the SCM counts the death, and the
    /// recovery actions restart the service either way. The epoch check under the gate makes the arm/disarm race
    /// airtight: a callback that was disarmed (or re-armed) before it got to run returns silently.</summary>
    private static void WatchdogFired(int epoch)
    {
        lock (WatchdogGate)
        {
            if (epoch != _watchdogEpoch) { return; } // the teardown completed (or a fresh arm took over) while this fired callback was in flight
            _watchdogEpoch++; // commit the fire — a concurrent disarm can no longer cancel it
        }

        var message = $"--service: the teardown exceeded {WatchdogTimeoutSeconds}s — failing fast so the SCM's recovery actions restart the service";
        AppLog.Error(message);
        Console.Error.WriteLine(message);
        Environment.FailFast(message);
    }

    /// <summary>Test-only reset of the process-global self-stop state — the stop token, the requested-exit-code
    /// record and a production watchdog timer all outlive a single test; the suite restores a clean slate in its
    /// Dispose (the ArgsPathProvider discipline, extended for the new machinery).</summary>
    internal static void ResetForTests()
    {
        StopCts = new CancellationTokenSource();
        _restartRequested = false;
        _requestedExitCode = 0;
        IsServiceMode = false; // a test that flipped the service-mode mark must not leak it into the next test's restart-plan decision
        lock (WatchdogGate)
        {
            _watchdogEpoch++; // any watchdog thread still sleeping from a previous test wakes into a stale epoch and exits silently
            _watchdogThread = null;
        }
    }

    /// <summary>Reports the service status to the SCM under the gate. Best-effort: a failed report is logged,
    /// never fatal (the SCM's default pacing takes over). The exit-code pair only matters on the final STOPPED
    /// report (see <see cref="ResolveStoppedExit"/>); ServiceSpecificExitCode stays zeroed otherwise — the field
    /// must be zero unless Win32ExitCode is ERROR_SERVICE_SPECIFIC_ERROR.</summary>
    private static void Report(uint currentState, uint controlsAccepted = 0, uint checkPoint = 0, uint waitHint = 0, uint win32ExitCode = 0, uint serviceSpecificExitCode = 0)
    {
        lock (StatusGate)
        {
            _status.ServiceType = ServiceWin32OwnProcess;
            _status.CurrentState = currentState;
            _status.ControlsAccepted = controlsAccepted;
            _status.Win32ExitCode = win32ExitCode;
            _status.ServiceSpecificExitCode = serviceSpecificExitCode;
            _status.CheckPoint = checkPoint;
            _status.WaitHint = waitHint;
            if (!SetServiceStatus(_statusHandle, ref _status))
            {
                AppLog.Warn($"--service: SetServiceStatus({currentState}) failed (Win32 error {Marshal.GetLastWin32Error()})");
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
