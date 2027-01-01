

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using IdNet.Core;
using IdNet.Core.Coordination;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using IdNet.Core.Protocol;
using IdNet.Core.Settings;
using IdNet.Core.Updates;
using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Trace;
using IdNet.Client.Maintenance;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Client.Updates;

namespace IdNet.Client.App;

/// <summary>The desktop client's orchestrator: owns the profile store, the local routing settings and the tunnel
/// <see cref="Engine"/>, and is the single surface the web API (and tests) drive. #351: ONE profile per device — imports
/// replace it, there is no selection/rename/delete surface. Store writes persist immediately (0600 file — the imported
/// one-time configs carry the device's private key); connect requests resolve the profile into engine params.</summary>
public sealed class DesktopApp
{
    private readonly object _gate = new();
    private readonly object _resetGate = new(); // spec #337 F1: serializes a network-settings reset against every connect press — a connect waits for the drain (then dials a clean host), a reset that loses the race sees Connecting/Connected or the desire and refuses
    private readonly string _profilesPath;
    private readonly string _meshCachePath; // plan lan-direct #178: mesh-cache.json next to routing.json — the outage directory cache
    private List<Profile> _profiles; // #351: at most ONE profile (the list shape is the store's file history)
    private string? _activeId; // the one profile's id (#351 — kept for the wire shape and the persisted desire)

    // plan android-notification-tap-shows-disconnected task 03: capture-time stamp for EVERY producer of the /api/state shape.
    // Both the GET handler and the SSE/bridge "state" frames render through GetState(), so one counter orders them all: the SPA
    // reducer drops an incoming StateFrame whose seq is LOWER than the applied one — a GET that snapshotted the Engine before a
    // transition can no longer resolve after (and clobber) the fresher live push it raced with.
    private long _stateSeq;

    // #339: the control-link flap must reach the card the SPA renders. A session whose control link died still reports Connected,
    // so without an overlay the hero keeps claiming "connected — <ip>" while the link has been gone for minutes — and no state frame
    // is emitted at all (measured: 121 s of complete silence after the server died). One volatile int carries both halves of the fact
    // for GetState()'s lock-free read: 0 = the link is up, N>0 = down and its redial ladder is at attempt N of THIS outage.
    private volatile int _linkReconnectAttempt;
    private int _linkAttemptBase; // what the link loop's own lifetime counter read when this outage began — its numbers restart per outage on the card

    // ---- plan startup-connect-self-heal: desired-state supervisor -------------------------------------------------
    // One long-lived task keeps retrying a standing desire while failures are transient — no busy polling. It acts ONLY when
    // the engine is Idle AND not owned by an in-session auto-reconnect loop, so it never fights ArmReconnect mid-budget and takes
    // over exactly where that bounded loop gives up (budget exhaustion) or was never armed (a first connect that failed).

    private readonly Func<int, TimeSpan> _desiredBackoff;   // set in the ctor — DesiredReconnectBackoff by default (2^(n−1) s, cap 300 s, #339); tests inject ~ms schedules
    private readonly CancellationTokenSource _desiredCts = new();
    private readonly object _desiredGate = new();           // guards everything below: engine worker threads write it from event handlers, the supervisor task reads/acts on it

    private TaskCompletionSource? _wakeTcs;                 // this cycle's one-shot wake-up (RunContinuationsAsynchronously — its continuation must never run inside an engine event handler)
    private bool _pendingWake;                              // a state-relevant event arrived while the loop was NOT waiting on a live TCS (evaluating, acting or between cycles). The delivery to that old TCS is lost by construction, so this flag carries it across: the next cycle re-evaluates immediately instead of arming a wait nothing can fire. Cleared only under _desiredGate at take-time
    private long _desireGeneration;                         // bumped by every successful connect request, explicit disconnect and deletion of the desired profile: a pending retry for an older generation is superseded intent and dies silently
    private int _supervisorAttempts;                        // attempts THIS supervisor made in the current generation (0 = fresh) — reset on bump AND when a session reaches Connected, so each failure sequence paces from its first second again
    private bool _retryScheduled;                           // one backoff wait is pending for _scheduledGeneration at _retryAtUtc
    private long _scheduledGeneration;                      // which desire generation owns the pending retry (mismatch = superseded — discard without acting)
    private DateTime? _retryAtUtc;                          // when it fires
    private Engine.ConnectFailureInfo? _lastConnectFailure;  // most recent typed failure from ANY source: consumed by an action, a one-time fatal report or a Connected reset, so stale wake-ups no-op instead of re-acting

    public Engine Engine { get; }

    /// <summary>Traffic/drop statistics: live 6-second speeds, session + lifetime totals, control-link drops,
    /// persisted to <c>~/.config/idnet/stats.json</c> (see <see cref="StatsStore"/>).</summary>
    public StatsStore Stats { get; }

    /// <summary>The machine-local routing settings (LAN-bypass subnets + exit-node rules/default, plan
    /// exit-node-domain-rules) — not part of a profile, because they have no server-side meaning. File-backed and
    /// hot-reloaded; the engine shares its policy object so edits apply to the live session without reconnect.</summary>
    public RoutingSettings Routing { get; }

    /// <summary>The client self-update service (plan client-auto-update): offers come only from the update source's manifest
    /// (plan client-update-sources #38), checked by this app's update-check loop. The web UI layer reads its state and runs downloads through it.</summary>
    public UpdateService Updates { get; }

    /// <summary>The temporary-file inventory behind the Diagnostics → Storage panel (spec #237 S3): built over the same
    /// state directory every store resolved (the profiles.json directory — an Android override travels with it) and this
    /// process's own executable (null on exotic hosts, where that debris class simply has no row). The internal setter is
    /// the house test seam: fixtures replace it with a service over throwaway directories so CI never scans the real
    /// install path or OS temp.</summary>
    public TempFilesService TempFiles { get; internal set; }

    /// <summary>The persisted auto-update switch (~/.config/idnet/update-settings.json, plan client-auto-update) — written ONLY by the web-UI toggle (POST /api/update/settings); a CLI/env override still wins at runtime so a service install can pin it at deploy time without fighting the UI.</summary>
    public UpdateSettings UpdateSettings { get; }

    /// <summary>The persisted desired connection state (plan client-desired-state-reconnect): "the user WANTED to be connected
    /// with profile X". Written by every successful connect request, cleared by an explicit disconnect (and by deleting the
    /// desired profile); ClientHost restores the desire on every start while it stands — interactive and service mode alike,
    /// across crashes, updates, reboots and redeploys. In service mode the profile store is authoritative and --config is a
    /// first-boot bootstrap only (plan #205), so this desire is the service's reconnect mechanism.</summary>
    public ConnectionStateStore ConnectionState { get; }

    /// <summary>The doctor's single-flight diagnostics runner (plan diagnostics-doctor-page task 06): one instance per app so an API
    /// run started from the SPA and one from the CLI can never overlap (probes ride the connection they diagnose). The suite comes
    /// from <see cref="DiagSuite"/>; each run carries its own freshly projected <see cref="DiagContext"/> built by the diag API.</summary>
    public DiagRunner Diagnostics { get; } = new(DiagSuite.Create(DiagContext.Empty));

    /// <summary>The route trace (spec #300): single flight, keeps only the last trace, reads the live engine through
    /// <see cref="AppRouteTraceHost"/>. The internal setter is the test seam (fake engine + probe, no network).</summary>
    public RouteTracer RouteTracer { get; internal set; }

    /// <summary>Host capability for the per-app allowlist surface (plan android-web-ui-parity task 09): Android sets this to a
    /// PackageManager-backed inventory at startup; Linux sets its <c>.desktop</c> inventory when it can split by app (cgroup v2,
    /// <see cref="IAppSplitTunnel"/>, plan linux-per-app-split-tunnel); everyone else registers none, which keeps <c>GET /api/apps</c>
    /// answering 404 there. Mirrored to the UI as <c>/api/state.platform.apps</c>.</summary>
    public IAppInventory? Apps { get; set; }

    /// <summary>Why this host cannot split by app although its OS layer has the capability (plan route-mode-selector): the
    /// <see cref="IAppSplitTunnel.AppSplitUnsupported"/> text (Linux on a cgroup v1/hybrid host) — null when the capability is
    /// there or the platform has none at all. Mirrored to the UI as <c>/api/state.platform.appsReason</c> (the Routing page's Apps
    /// sub-tab explains itself with it, plan full-tunnel-app-domain-rules).</summary>
    public string? AppsUnsupported { get; set; }

    /// <summary>The app routes the platform applies right now (plan traffic-rules-app-groups) — what both hosts read (Linux
    /// <see cref="IAppSplitTunnel.AppRoutesProvider"/>, Android's tunnel membership through <see cref="AppVpnMembership"/>):
    /// the app rows of the one table while the LIVE session is no exit node (plan full-tunnel-app-domain-rules: every
    /// desktop connection is full tunnel and the apps apply inside it), otherwise <see cref="AppRoutes.Empty"/> — an exit-node
    /// session ignores apps. Plan one-routing-table #283: only ENABLED rows count (the per-row switch replaced the group
    /// switches), so a disabled app row routes its app as if it were in no group; the existing live / next-connect timing
    /// is unchanged.</summary>
    public AppRoutes SessionAppRoutes() =>
        SessionAppRoutes(Engine.ExitNode, Routing.Rules);

    /// <summary>Pure half of <see cref="SessionAppRoutes()"/>: the app rows of <paramref name="rules"/> when the live session is
    /// no exit node (<paramref name="exitNode"/>, false while idle), otherwise <see cref="AppRoutes.Empty"/>.</summary>
    internal static AppRoutes SessionAppRoutes(bool exitNode, IReadOnlyList<RoutingSettings.RuleRecord> rules) =>
        !exitNode ? AppRoutes.FromRules(rules) : AppRoutes.Empty;

    /// <summary>Whether the LIVE session runs a per-app tunnel (plan full-tunnel-app-domain-rules): on a platform without
    /// per-destination routing (Android) a full-tunnel session whose unmatched-traffic target is this device (<c>local</c>) can
    /// only honour it by restricting the tunnel to the tunnel apps — everything else goes direct. Computed at connect
    /// (<see cref="ConnectAppsOnlyVpn"/>) and carried by the session, so a mid-session edit applies at the next connect; false
    /// while idle. Android's tunnel membership (<see cref="AppVpnMembership"/>) admits only the tunnel apps while this holds; otherwise
    /// every app but the "this device" ones is in the tunnel (plan traffic-rules-app-groups).</summary>
    public bool AppsOnlyVpn => Engine.AppsOnlyVpn;

    /// <summary>Host capability replacing the desktop self-update pipeline behind /api/update* when the OS cannot replace its own
    /// executable (Android's APK installer flow, plan android-web-ui-parity task 09). Null = today's desktop pipeline, unchanged.</summary>
    public IClientUpdateHost? UpdateHost { get; set; }

    /// <summary>Platform replacement for the update check this app's trigger loop drives (plan #28 task 06): Android sets it so the
    /// shared triggers (start, ~6 h periodic, manual press) run its APK manifest check INSTEAD of
    /// <see cref="UpdateService.CheckAsync"/> — under the identical rules (checks never stack, silence is the contract). Null = desktop:
    /// the trigger calls UpdateService's own RID-based check, unchanged.</summary>
    public Func<Task>? OffMeshChecker { get; set; }

    /// <param name="platform">The OS layer the tunnel engine drives. Defaults to <see cref="NoClientPlatform"/> —
    /// enough for the profile/web surface (and the tests), and it refuses by name on the first connect, so a
    /// platform binary that forgot to pass its own layer fails loudly instead of half-working.</param>
    /// <param name="desiredReconnectBackoff">The desired-state supervisor's retry curve: attempt number → wait before the next try.
    /// Defaults to <see cref="DesiredReconnectBackoff"/> (2^(n−1) s, cap 300 s — #339); tests inject a ~ms schedule.</param>
    /// <param name="updateCheckInterval">Cadence of the update-check trigger loop (plan #28): defaults to <see cref="DefaultUpdateCheckInterval"/>
    /// (~6 h); tests inject a tiny interval so periodic re-checks are observable without waiting for production's cadence.</param>
    /// <param name="manifestFetcher">Test seam wired straight into <c>Updates.ManifestFetcher</c> BEFORE the trigger task starts,
    /// so the start-of-life check is already observed; null = the production bounded http(s) GET default.</param>
    /// <param name="offMeshChecker">Test seam for the <see cref="OffMeshChecker"/> property, assigned BEFORE the trigger task
    /// starts (same discipline as <paramref name="manifestFetcher"/>) so the start-of-life check already runs the host's checker;
    /// null = the property stays as wired after construction (Android sets it in <c>AppHost.Init</c>).</param>
    public DesktopApp(string? profilesPath = null, string? statsPath = null,
        string? routingPath = null, IClientPlatform? platform = null,
        string? updateSettingsPath = null, string? connectionStatePath = null, Func<int, TimeSpan>? desiredReconnectBackoff = null,
        TimeSpan? updateCheckInterval = null, Func<string, Task<string?>>? manifestFetcher = null,
        Func<Task>? offMeshChecker = null)
        : this(profilesPath, statsPath, routingPath, platform, updateSettingsPath, connectionStatePath, desiredReconnectBackoff,
            updateCheckInterval, manifestFetcher, offMeshChecker, IdNet.Client.Tunnel.Engine.LocalDnsPort)
    {
    }

    /// <summary>Test seam (see <see cref="CreateForTests"/>): builds the app with a constructor-owned requested resolver
    /// bind port — the Engine is constructed with it BEFORE any event subscription or background task starts, so no
    /// restore/reconnect can observe a different port.</summary>
    private DesktopApp(string? profilesPath, string? statsPath,
        string? routingPath, IClientPlatform? platform,
        string? updateSettingsPath, string? connectionStatePath, Func<int, TimeSpan>? desiredReconnectBackoff,
        TimeSpan? updateCheckInterval, Func<string, Task<string?>>? manifestFetcher,
        Func<Task>? offMeshChecker, int resolverBindPort)
    {
        Engine = new Engine(platform ?? NoClientPlatform.Instance, resolverBindPort);
        _profilesPath = profilesPath ?? ProfileStore.DefaultPath;
        (_profiles, _activeId) = ProfileStore.Load(_profilesPath);
        Routing = new RoutingSettings(routingPath ?? RoutingSettings.DefaultPath);
        _meshCachePath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(routingPath ?? RoutingSettings.DefaultPath) ?? ".", "mesh-cache.json"); // plan lan-direct #178: the outage directory cache lives next to routing.json — the Android files-dir relocation (ConfigPaths override / routingPath seam) carries it without a second switch
        Engine.ExitRouting = Routing.Policy; // same pattern (plan exit-node-domain-rules, the ONE table since one-routing-table #283): hot reloads reach the live session, incl. DNS-plumbing re-apply — block rows ride the same object's verdict
        RouteTracer = new RouteTracer(new AppRouteTraceHost(this)); // spec #300: reads Engine + Routing lazily per trace

        Engine.StateChanged += () => StateChanged?.Invoke();
        Engine.PresenceChanged += p => PresenceChanged?.Invoke(p);

        Stats = new StatsStore(statsPath);
        Stats.SetCounterSource(() => Engine.Traffic);
        Stats.SetDnsSource(() => Engine.DnsStatus); // DNS-observation verification indicators ride the 1 Hz stats frame (plan exit-node-domain-rules)
        Stats.SetPingSource(() => Engine.ControlRtt); // the heartbeat RTT to the server rides it as well (plan client-web-ui-server-ping)
        Stats.SetExitPingSource(() => Engine.ExitRtt); // …and the ICMP RTT to the effective exit node (plan exit-node-ping #190)
        Engine.SessionStarted += Stats.BeginSession;
        Engine.SessionEnded += e => Stats.EndSession(e.Reason, e.Traffic);
        Engine.LinkLost += d => Stats.RecordLinkLost(d.At, d.Reason, d.Detail, d.LinkUptime.TotalSeconds, d.ReconnectAttempt);
        Engine.LinkRestored += d => Stats.RecordLinkRestored(d.At, d.Downtime.TotalSeconds);

        // #339: the same two link edges plus the redial-attempt announcement also drive the main card, and each one raises StateChanged
        // so a "state" frame really goes out — the loss, every later attempt, and the restore (whose frame is the re-baseline the
        // frozen UI never got). The stats store keeps its own subscriptions untouched above.
        Engine.LinkLost += OnEngineLinkLost;
        Engine.ControlLinkReconnecting += OnEngineLinkReconnecting;
        Engine.LinkRestored += _ => OnEngineLinkRestored();
        Engine.SessionStarted += _ => ClearLinkLossOverlay(); // #339 F1: a session torn down while its link is down never sees LinkRestored (the redial loop leaves by cancellation, the next registration is "a fresh start, not a restore") — so the outage is cleared at the NEXT session's start instead of freezing onto it

        Updates = new UpdateService(); // plan client-auto-update; spec #461: the official feed's manifest is its only offer feed
        // spec #237 S3: the storage panel's inventory over this machine's debris — the state directory the stores resolve
        // (profiles.json's own directory, so the Android ConfigPaths override travels through the profilesPath seam) and
        // this process's executable as the replace-debris owner (null answer = that class has no row, never a scan of a guessed path).
        TempFiles = new TempFilesService(Updates, System.IO.Path.GetDirectoryName(_profilesPath) ?? ".", SelfInstall.CurrentExecutablePath());
        UpdateSettings = new UpdateSettings(updateSettingsPath);  // plan client-auto-update: persisted autoUpdate switch, default OFF (file absent); spec #461: its feedEpoch 2 migration drops a stored server source — every check reads the official feed
        Updates.AutoUpdateEnabled = () => IsAutoUpdateEnabled;    // the service's auto-enable decision reads the EFFECTIVE value — CLI/env override > file (task 12 consumes it for the unattended path)
        Updates.Installer = ApplyStagedUpdateAsync;               // task 12: the unattended pipeline installs through THIS step too — platform install, identical to the manual button's path (no reconnect bookkeeping: restart restoration is desired state's job, plan client-desired-state-reconnect)

        ConnectionState = new ConnectionStateStore(connectionStatePath); // plan client-desired-state-reconnect: the persisted "wanted connected with profile X" desire, restored by ClientHost on every interactive start

        _updateCheckInterval = updateCheckInterval ?? DefaultUpdateCheckInterval;
        if (manifestFetcher is not null)
        {
            Updates.ManifestFetcher = manifestFetcher; // test seam wired BEFORE the trigger task starts — see ctor param
        }

        if (offMeshChecker is not null)
        {
            OffMeshChecker = offMeshChecker; // test seam wired BEFORE the trigger task starts — same discipline as manifestFetcher (see ctor param)
        }

        _ = Task.Run(() => RunUpdateCheckLoopAsync(_updateCheckCts.Token));   // long-lived with this app; cancelled silently in Dispose (same teardown discipline as the desired-state supervisor below)

        _desiredBackoff = desiredReconnectBackoff ?? DesiredReconnectBackoff; // plan startup-connect-self-heal: production keeps one curve for every failure this supervisor paces; #339 raised its ceiling to 300 s
        Engine.ConnectFailed += OnDesiredConnectFailure;   // typed outcome of any failed async connect attempt — supervisor's own, a user's or an in-session reconnect pump's (the latter only matters at budget exhaustion)
        Engine.StateChanged += () => DesiredWakeUp();      // the other half of that wake-up pair: state settling at Idle after a failure — and every auto-reconnect loop end fires one too
        Engine.StateChanged += ReevaluateLeakGuard;        // plan leak-guard-desktop: a settled session REFRESHES the guard (the live TUN interface + DoH pins materialize at Connected), and a live gateway/mode switch that moves the effective target off the tunnel path removes it (the engine fires this event when such a change settles)
        Routing.Changed += ReevaluateLeakGuard;            // plan leak-guard-yields-this-device #172: the exit target can also move with NO session to fire an engine event (the idle picker persists routing.json) — every settled routing change re-checks the guard; the removal is latched-idempotent, the install half only rides the session edge
        _ = Task.Run(() => RunDesiredSupervisorAsync(_desiredCts.Token));       // long-lived with this app; cancelled silently in Dispose, race-free against Engine.Shutdown (ClientHost tears the engine down first)
    }

    /// <summary>Test factory: constructs the app with the requested resolver bind port fixed at construction
    /// (<c>0</c> = OS-assigned ephemeral port). Production callers use the public constructor, which requests
    /// <see cref="Engine.LocalDnsPort"/>.</summary>
    internal static DesktopApp CreateForTests(string? profilesPath = null, string? statsPath = null,
        string? routingPath = null, IClientPlatform? platform = null,
        string? updateSettingsPath = null, string? connectionStatePath = null, Func<int, TimeSpan>? desiredReconnectBackoff = null,
        TimeSpan? updateCheckInterval = null, Func<string, Task<string?>>? manifestFetcher = null,
        Func<Task>? offMeshChecker = null, int resolverBindPort = 0) =>
        new(profilesPath, statsPath, routingPath, platform, updateSettingsPath, connectionStatePath, desiredReconnectBackoff,
            updateCheckInterval, manifestFetcher, offMeshChecker, resolverBindPort);

    /// <summary>The single update install path (plan client-auto-update), shared by the web "Update" button and the
    /// unattended auto-apply: hand the verified artifact to the platform installer (service manager or re-exec —
    /// null = installed + restart triggered, non-null is actionable text surfaced verbatim). No reconnect bookkeeping
    /// here: whether the install succeeds and replaces this process or fails and keeps it running, restart restoration
    /// is desired state's job (plan client-desired-state-reconnect) — the desire is already on disk from the connect
    /// request. Spec #237 S2: on success the downloaded artifact has served its purpose and is deleted right here (a
    /// failed install keeps it — the retry must stay possible without a re-fetch); the delete races the restart, and
    /// whatever the exit wins the race against, the start sweep reclaims.</summary>
    public async Task<string?> ApplyStagedUpdateAsync(string stagedFile)
    {
        var err = await Engine.Platform.InstallSelfUpdateAsync(stagedFile, CancellationToken.None).ConfigureAwait(false);
        if (err is null)
        {
            try { System.IO.File.Delete(stagedFile); } catch (Exception) { /* best effort: the start sweep (SelfInstall.SweepUpdateArtifacts) reclaims what a restart-race or a locked file leaves */ }
        }

        return err;
    }

    /// <summary>Run this device as an exit node for the mesh (advertise gateway + enable NAT/forwarding) —
    /// set from the CLI's <c>--exit-node</c> flag; applies to every connection started for its lifetime.</summary>
    public bool ExitNode { get; set; }

    /// <summary>The CLI's <c>--transport udp|tcp</c> override (plan tcp-data-transport); null = routing.json's machine-wide
    /// <see cref="RoutingSettings.Transport"/> decides at each connect. Set once at start-up by ClientHost.</summary>
    public DataTransport? TransportOverride { get; set; }

    /// <summary>The CLI's <c>--direct off|lan</c> override (plan lan-direct #178); null = routing.json's machine-wide
    /// <see cref="RoutingSettings.Direct"/> decides at each connect. Set once at start-up by ClientHost.</summary>
    public bool? DirectOverride { get; set; }

    /// <summary>The persisted settings document behind PUT /api/logs/level (plan sqlite-storage-and-server-dashboard task 13):
    /// ClientHost opens <see cref="ClientSettings.OpenDefault"/> once at start-up and assigns it here. Null on hosts wired without one
    /// (bare test apps, Android's WebView dispatcher) — the level switch still moves but persistence is skipped, exactly like the
    /// server's unwired WebOptions.Settings stance.</summary>
    public SettingsStore? Settings { get; set; }

    // ---- plan client-auto-update: autoUpdate switch -------------------------------------------------

    /// <summary>The CLI/env override of the auto-update switch (plan client-auto-update): CliOptions resolves explicit
    /// <c>--auto-update on|off</c> over env <c>IDNET_AUTO_UPDATE</c>; null = neither set, so the persisted file decides.
    /// Set once at start-up by ClientHost — a service install pins it at deploy time without fighting the web-UI toggle.</summary>
    public bool? AutoUpdateOverride { get; set; }

    /// <summary>The EFFECTIVE auto-update value (precedence: CLI flag > env > update-settings.json, default OFF): what the
    /// UpdateService's auto-enable decision and GET /api/update report. The web toggle writes only the file — while an
    /// override stands it wins, so a card flip cannot outvote a service deploy.</summary>
    public bool IsAutoUpdateEnabled => AutoUpdateOverride ?? UpdateSettings.AutoUpdate;

    /// <summary>Raised on every tunnel state/status transition (marshalled from the engine's threads).</summary>
    public event Action? StateChanged;

    /// <summary>Peers joining/leaving the mesh.</summary>
    public event Action<MeshPresence>? PresenceChanged;

    /// <summary>Raised once per doctor check reaching a terminal status while a run started through POST /api/diag/run progresses
    /// (plan diagnostics-doctor-page task 06): <c>Web/Api/EventStreams</c> bridges these onto the SSE channel as tiny "diag-progress"
    /// frames ({ runId, checkId, status } — issue #459: the run id lets the SPA drop the frames of a run whose report it already
    /// rendered) so the SPA flips rows live. Emitted on runner threads; subscribers must not assume any particular thread.</summary>
    public event Action<DiagProgress>? DiagProgressChanged;

    /// <summary>Fires one <see cref="DiagProgressChanged"/> frame — handed to <c>DiagRunner.TryStart</c> as its progress callback by
    /// the diag API. Best-effort by contract: the runner already swallows subscriber exceptions.</summary>
    internal void ReportDiagProgress(DiagProgress p) => DiagProgressChanged?.Invoke(p);

    /// <summary>Raised once per route-trace step change while POST /api/diag/trace runs (spec #300): (step, status) — steps
    /// <c>dns</c> / <c>route</c> / <c>probe</c> / <c>verdict</c>, statuses <c>running</c> / <c>pass</c> / <c>warn</c> / <c>fail</c> /
    /// <c>skip</c>. <c>Web/Api/EventStreams</c> bridges it onto SSE as "trace-progress" frames.</summary>
    public event Action<string, string>? TraceProgressChanged;

    /// <summary>Fires one <see cref="TraceProgressChanged"/> frame — the progress callback the diag API hands the tracer.</summary>
    internal void ReportTraceProgress(string step, string status) => TraceProgressChanged?.Invoke(step, status);

    /// <summary>#339: the control link died inside a live session — the card starts counting THIS outage at attempt 1. The link loop's
    /// own counter runs across the node's life (the <see cref="ControlLinkLost.ReconnectAttempt"/> it just reported is that number), so
    /// the card keeps its own base rather than showing "attempt 7" for the first retry after a second flap.</summary>
    private void OnEngineLinkLost(ControlLinkLost d)
    {
        lock (_gate)
        {
            _linkAttemptBase = Math.Max(0, d.ReconnectAttempt - 1); // what the loop had already dialled before this outage began
            _linkReconnectAttempt = 1;                              // …and its very next dial is this outage's first
        }
        StateChanged?.Invoke(); // the frame the frozen UI never got: the hero stops promising a healthy connection
    }

    /// <summary>#339: another redial started while the link stayed down — the card re-renders with the higher attempt number of this outage.</summary>
    private void OnEngineLinkReconnecting(int loopAttempt)
    {
        lock (_gate) { _linkReconnectAttempt = Math.Max(1, loopAttempt - _linkAttemptBase); }
        StateChanged?.Invoke();
    }

    /// <summary>#339: the link re-registered — the overlay is gone, and this very frame is the re-baseline the incident was missing
    /// (peers and ping start moving again, the hero returns to "connected — <ip>" on its own).</summary>
    private void OnEngineLinkRestored()
    {
        lock (_gate) { _linkReconnectAttempt = 0; _linkAttemptBase = 0; }
        StateChanged?.Invoke();
    }

    /// <summary>#339 F1: an outage belongs to the session it happened in. When that session is torn down with the link still down —
    /// Disconnect during a flap (the hero's Disconnect is always clickable, #196), or any other session death — no LinkRestored ever
    /// fires, so the card clears the overlay at the next session's start (Engine.SessionStarted fires at connect START, before any
    /// Connected frame can render). No StateChanged here: the engine fires its own for the Connecting edge this rides.</summary>
    private void ClearLinkLossOverlay()
    {
        lock (_gate) { _linkReconnectAttempt = 0; _linkAttemptBase = 0; }
    }

    /// <summary>The /api/state payload: everything the UI shows on the main card.</summary>
    public object GetState()
    {
        var e = Engine;
        var appExitNodesUnsupported = e.Platform.AppExitNodesUnsupported; // plan traffic-rules-app-groups: read once (Linux probes the cgroup tree)
        var appLocalUnsupported = e.Platform.AppLocalUnsupported; // plan macos-app-groups: read once, like the line above
        var networkResetUnavailable = e.Platform.NetworkResetUnavailableReason; // spec #337: read once, like the lines above (the reason probe may cost an elevation check)
        bool guardArmed, guardBlockStands;
        lock (_guardLock) // #445: NARROWLY around the two lifecycle reads into locals — never across the whole method (a parked Install must not hold the UI's frame behind it)
        {
            guardArmed = _guardArmed;
            guardBlockStands = _guardBlockStands;
        }

        return new
        {
            stateSeq = Interlocked.Increment(ref _stateSeq), // monotonic per-process capture order shared by every producer (see _stateSeq); the SPA's staleness guard compares it
            state = e.State.ToString().ToLowerInvariant(),
            // plan leak-guard-desktop: the block's truth rides the state frame (lifecycle state; the doctor probes reality).
            // While it stands and no session holds, the projected status stops promising "press Connect" — the engine's
            // exhausted-budget string stays true for guard-less hosts, the overlay tells THIS host's truth.
            // #339: the other overlay is the control link inside a live session — the session's own line still says "connected — <ip>"
            // while the link has been dead for minutes, so the card says what the link is doing instead. The two never overlap:
            // this one needs State == Connected, the guard one needs it not Connected.
            status = e.State == TunnelState.Connected && _linkReconnectAttempt > 0
                ? $"control link lost — reconnecting (attempt {_linkReconnectAttempt})…"
                : guardArmed && e.State != TunnelState.Connected && e.Status.Contains("press Connect", StringComparison.Ordinal)
                    ? "leak guard active — internet blocked, retrying"
                    : e.Status,
            leakGuard = guardArmed || guardBlockStands, // spec #349: the intent OR a verified standing block — a removal that did not verify never reads as restoration
            profile = e.ProfileLabel,
            exitNode = ExitNode, // #181: the PROCESS role (the --exit-node launch flag ClientHost stamped) — an idle exit process reports true too, and the value survives connect/disconnect. (platform.exitNode below stays the OS capability.)
            exitNat = e.ExitNat is { } nat ? new { ok = nat.Ok, reason = nat.Reason } : null, // #181: last exit-role session's platform NAT outcome; null (omitted) while none ran or the last session was full tunnel
            transport = e.ActiveTransport,           // plan tcp-data-transport: the data plane IN USE ("udp" | "tcp", null while idle) — what the connection indicator shows
            requestedTransport = e.RequestedTransport, // …and what this session asked for; a mismatch means TCP fell back to UDP (the server offers no data-link)
            overlayIp = e.OverlayIp?.ToString(),
            overlayIpv6 = e.OverlayIpv6?.ToString(), // spec #639: the session's /128 overlay IPv6 — null (omitted) while idle or against an old v4-only server
            subnet = e.Subnet,
            subnetIpv6 = e.SubnetIpv6, // spec #639: the joined network's UULA /48 — null (omitted) against an old server
            serverVersion = e.ServerVersion,
            nodeId = e.NodeIdHex.Length > 0 ? e.NodeIdHex : null,
            appVersion = AppVersion.Current,
            // What this OS can do: the SPA is shared by every client binary, so it asks rather than assumes.
            platform = new
            {
                name = e.Platform.Name,
                leakGuard = !e.Platform.LeakGuardAlwaysOn, // issue #490: the SPA hides the Leak-guard toggle where the block is the VPN itself (Android always-on); desktops/OpenWrt answer true (toggle renders)
                leakGuardReason = e.Platform.LeakGuardAlwaysOn ? "the VPN itself is the block on this device" : null, // …and says why the toggle is absent there; null (omitted) where it renders
                exitNode = e.Platform.ExitNodeUnsupported is null,
                exitNodeReason = e.Platform.ExitNodeUnsupported,
                localExit = e.Platform.LocalExitUnsupported is null, // plan local-exit-node: can this OS do per-destination routing? The UI hides/explains the "local" option accordingly.
                localExitReason = e.Platform.LocalExitUnsupported,
                filterDomains = e.Platform.FilterDomainsUnsupported is null, // plan internet-filter #161: can this OS match DNS names at all? The SPA locks the domain lists (CIDR side stays usable) with the reason while it cannot.
                filterDomainsReason = e.Platform.FilterDomainsUnsupported,
                apps = Apps is not null, // plan linux-per-app-split-tunnel: GET /api/apps answers (Android; Linux on cgroup v2) — the SPA's gate for the per-app card
                appsReason = Apps is null ? AppsUnsupported : null, // plan route-mode-selector: why the app list is unavailable, when the host knows (Linux cgroup v1); null = no specific reason (the SPA shows a generic text) — plan full-tunnel-app-domain-rules: explains the Routing → Apps sub-tab
                appExitNodes = Apps is not null && appExitNodesUnsupported is null, // plan traffic-rules-app-groups: can an app group name its own exit node (Linux cgroup v2, Android 10+)?
                appExitNodesReason = Apps is not null ? appExitNodesUnsupported : null, // …why not while the app list itself works (Android 8–9); null otherwise
                appExitNodeSlots = Apps is not null ? e.Platform.AppExitNodeSlots : null, // spec #370: how many port slots this host gives one app session (Linux cgroup v2: 15); null = no slot mechanism — the SPA's capacity advisory stays away
                appLocal = Apps is not null && appLocalUnsupported is null, // plan macos-app-groups: can an app group take "this device" (not on macOS phase 1)?
                appLocalReason = Apps is not null ? appLocalUnsupported : null, // …why not while the app list itself works; null otherwise
                appPaths = Apps is not null && e.Platform.AppPaths, // plan macos-app-groups: may an app id be an absolute executable path (macOS CLI tools)?
                routeTrace = e.Platform is IClientDiagnostics, // spec #300: the Diagnostics → Route trace sub-tab (desktops only — Android implements no diagnostics seam)
                routeTraceReason = e.Platform is IClientDiagnostics ? null : AppRouteTraceHost.DesktopOnly,
                networkReset = networkResetUnavailable is null, // spec #337: the Diagnostics → Network reset action (the manual cleanup-routing remedy, same sequence)
                networkResetReason = networkResetUnavailable,   // …and why not on a phone or an unprivileged/unwired host
            },
            peers = e.Peers.Select(PeerView).ToList(),
            gateways = e.AvailableGateways.Select(g => new
            {
                nodeId = g.NodeIdHex,
                name = g.Name,
                overlayIp = g.OverlayIp,
                overlayIpv6 = g.OverlayIpv6, // spec #639: the gateway's /128 overlay IPv6 — null (omitted) on a v4-only member
                g.Version,
            }),
            activeGateway = e.ActiveGatewayNodeId,
            appSlotOverflow = e.Platform.AppFlowSlotOverflow, // spec #370: node ids that got no port slot in the LIVE app session (hand-edited routing.json) — null when idle; the Traffic page's overflow banner + row markers
        };
    }

    /// <summary>The /api/peers payload (plan mesh-inter-device-access): every connected mesh member with its DNS name
    /// and liveness — the same projection embedded in /api/state.</summary>
    public object GetPeers() => new { peers = Engine.Peers.Select(PeerView).ToList() };

    internal static object PeerView(MeshPeer p) => new // internal for tests (plan lan-direct #178): the /api/peers and peers-SSE row shape, pinned without a live session
    {
        nodeId = p.NodeIdHex,
        name = p.Name,
        overlayIp = p.OverlayIp,
        overlayIpv6 = p.OverlayIpv6, // spec #639: the peer's /128 overlay IPv6 — null (omitted) on a v4-only member
        dnsName = p.DnsName,
        online = p.Online,
        lastSeenUtc = p.LastSeenUtc,
        gateway = p.Gateway,
        version = p.Version,
        sameSubnet = p.SameSubnet, // plan lan-direct #178: a peer on one of this host's subnets (LAN badge consumes it in the ui — flow-through here)
        directActive = p.DirectActive, // and whether frames to it really bypass the server right now (the badge's tooltip)
        directEligible = p.DirectEligible, // plan tcp-badge #186: a direct path is possible at all (both sides UDP) — the badge goes grey when it isn't
    };

    internal static object GatewayView(MeshPeer g) => new // internal for tests (spec #660): the /api/gateways row shape, pinned without a live session — the route maps Engine.AvailableGateways through it
    {
        nodeIdHex = g.NodeIdHex,
        name = g.Name,
        overlayIp = g.OverlayIp,
        overlayIpv6 = g.OverlayIpv6, // spec #639: the gateway's /128 overlay IPv6 — null (omitted) on a v4-only member
        version = g.Version,
    };

    public object GetProfiles()
    {
        lock (_gate)
        {
            return new { profiles = _profiles.Select(ProfileView.From).ToList(), activeId = _activeId }; // no secrets on the wire (plan per-client-keys)
        }
    }

    /// <summary>Whether the profile store holds at least one profile (plan #205): ClientHost's service-mode bootstrap check —
    /// --config is imported only into an EMPTY store; once anything is stored, profiles.json is authoritative and the bootstrap
    /// config is never read again, so a deleted profile stays deleted across restarts and self-updates.</summary>
    internal bool HasStoredProfiles
    {
        get
        {
            lock (_gate)
            {
                return _profiles.Count > 0;
            }
        }
    }

    /// <summary>The one stored profile — what a connect without an explicit id would use (null only when the store is
    /// empty). The diag API resolves the server control endpoint from it (plan diagnostics-doctor-page check #1).</summary>
    public Profile? ActiveProfile
    {
        get
        {
            lock (_gate)
            {
                return _profiles.FirstOrDefault(p => p.Id == _activeId) ?? _profiles.FirstOrDefault(); // #351: the one profile, whatever id the file carries
            }
        }
    }

    /// <summary>Store <paramref name="p"/> as THE profile (test fixtures — the public way in is <see cref="ImportConfig"/>).
    /// #351: one profile per device — a stored profile is REPLACED, never joined; the replacement becomes the active one.</summary>
    internal Profile AddProfile(Profile p)
    {
        lock (_gate)
        {
            _profiles.Clear();
            _profiles.Add(p);
            _activeId = p.Id;
            ProfileStore.Save(_profiles, _activeId, _profilesPath);
            return p;
        }
    }

    /// <summary>Import a server-generated one-time config (the web UI's "Add device" JSON). #351: one device,
    /// ONE profile — the import REPLACES the stored profile: the same device (same client id or same node key)
    /// keeps its Id and only refreshes its fields (an existing path — a standing connect desire for it stays
    /// valid), a different identity replaces the profile wholesale. The imported profile becomes the active one
    /// — that is the profile the user just got.</summary>
    public Profile ImportConfig(string configJson)
    {
        var cfg = ClientConfig.Parse(configJson); // validates keys/ports/network — human-readable errors
        var imported = ProfileStore.FromClientConfig(cfg);
        Profile result;
        bool staleDesire = false; // #351 Q5: a desire keyed to the REPLACED identity must not auto-connect with an unknown profile
        lock (_gate)
        {
            var existing = _profiles.FirstOrDefault(x => x.ClientId == cfg.ClientId)
                ?? _profiles.FirstOrDefault(x => x.NodeKeyHex == cfg.NodeKeyHex);
            if (existing is not null)
            {
                result = existing with // same device — in-place update, Id stable (records compare by value; the copy is a NEW profile, not the stored one)
                {
                    Name = imported.Name,
                    Host = imported.Host,
                    TcpPort = imported.TcpPort,
                    UdpPort = imported.UdpPort,
                    ServerPubHex = imported.ServerPubHex,
                    NodeKeyHex = imported.NodeKeyHex,
                    ClientId = imported.ClientId,
                    Network = imported.Network,
                    DeviceName = imported.DeviceName,
                };
            }
            else
            {
                // different device — the one profile is replaced; a desire for the old identity dies with it
                result = imported;
                staleDesire = ConnectionState.ConnectOnStart && ConnectionState.ProfileId != result.Id;
            }

            _profiles.Clear(); // #351: at most ONE profile, whatever the store held before
            _profiles.Add(result);
            _activeId = result.Id;
            ProfileStore.Save(_profiles, _activeId, _profilesPath);

            if (staleDesire)
            {
                ConnectionState.Clear(); // plan client-desired-state-reconnect: the replaced profile can no longer be the restore target — the pending desire dies with it, and any in-flight supervisor retry for it must die too ("no longer wanted" until the next user Connect)
            }
        }
        if (staleDesire) { BumpDesireGeneration(); } // outside _gate — the supervisor's evaluation nests gate inside its own (one lock order everywhere, no deadlock)
        AppLog.Info($"imported config '{result.Name}' (server {cfg.Server}, network '{cfg.Network}')");
        return result;
    }

    /// <summary>Imports a one-time join link (plan join-links): fetches the config over HTTP from the server
    /// (the link IS the credential — the server burns it on this fetch) and imports it with the same
    /// re-import-updates-in-place semantics as <see cref="ImportConfig"/>. Throws with a human-readable reason on
    /// fetch failure (expired/used/unknown link, unreachable server) — the web API maps it to a 400.</summary>
    public async Task<Profile> ImportFromUrlAsync(string url) => await ImportFromUrlAsync(url, CancellationToken.None).ConfigureAwait(false);

    /// <summary>Cancellable overload (#106, the Android join deep-link): <paramref name="ct"/> passes straight through to
    /// <see cref="ClientConfig.FetchAsync(string, TimeSpan?, CancellationToken)"/>. The one-time token is burned ONLY by a
    /// successful <c>/config</c> response, so cancelling mid-fetch leaves the link unconsumed — "tap the link again" is
    /// always the honest retry. Callers that cannot cancel keep the single-argument form.</summary>
    public async Task<Profile> ImportFromUrlAsync(string url, CancellationToken ct)
    {
        var cfg = await ClientConfig.FetchAsync(url, ct: ct).ConfigureAwait(false);
        return ImportConfig(cfg.ToJson());
    }

    /// <summary>The connect refusal when the store has no profiles to connect with (profiles come only from an import);
    /// <c>POST /api/connect</c> maps it to 400.</summary>
    public const string NoProfileError = "no profile — import a config first";

    /// <summary>Connect using the ONE stored profile (#351). <paramref name="profileId"/> is a compatibility seam —
    /// older clients (the Android bridge, stale UI bookmarks) may still send an id, and a missing/unknown/stale id
    /// all resolve to the one profile; only an EMPTY store refuses (profiles come only from an import).</summary>
    public string? RequestConnect(string? profileId = null)
    {
        var p = ActiveProfile; // #351: the one profile, whatever id the request carries — Q3/AC4
        return p is null ? NoProfileError : RequestConnect(p);
    }

    /// <summary>Connect using the given profile. #351: the store holds ONE profile, so the stored profile is what
    /// every connect rides (the `active` id is the store's answer to "the profile", not a user selection). Returns an
    /// error message or null when connecting.</summary>
    public string? RequestConnect(Profile p) => RequestConnect(p, expectedDesireGeneration: null);

    /// <summary>The connect body with the desire-generation guard (#589): <paramref name="expectedDesireGeneration"/>
    /// names the desire generation the caller acted on — the desired-state supervisor's retry passes the generation it
    /// read under the gate. When the generation has moved by the time the dial is handed off (an explicit disconnect,
    /// a #351 profile replacement or a fresh user Connect superseded this intent), the success branch neither re-marks
    /// the desire nor bumps the generation: a superseded act must not resurrect the desire it came to retry — before
    /// #589 the mark was unconditional, so a disconnect landing between the supervisor's final re-check and this
    /// branch was overwritten and the supervisor kept retrying after the user said stop (the same shape as #414's
    /// stop epoch, one layer up: the desire mark must refuse a stale actor). <c>null</c> = mark unconditionally —
    /// every user-facing entry point, where the press itself IS the latest intent.</summary>
    internal string? RequestConnect(Profile p, long? expectedDesireGeneration)
    {
        if (string.IsNullOrWhiteSpace(p.Host))
        {
            return $"profile '{p.Name}' has no server host — import a fresh config from the server's web ui";
        }

        byte[] serverPub;
        try { serverPub = Convert.FromHexString(p.ServerPubHex.Trim()); }
        catch (FormatException) { serverPub = []; }
        if (serverPub.Length != 32)
        {
            return $"profile '{p.Name}': missing or malformed server key — import a fresh config from the server's web ui";
        }

        if (string.IsNullOrWhiteSpace(p.NodeKeyHex) || string.IsNullOrWhiteSpace(p.Network))
        {
            return $"profile '{p.Name}': missing node key or network — import a fresh config from the server's web ui";
        }

        // Spec #337 F1: the reset and a connect press share ONE gate, so their state-touching bodies never interleave —
        // a reset's drain cannot remove routing a session installed between its gate check and the drain.
        lock (_resetGate)
        {
            ArmLeakGuard(p); // plan leak-guard-desktop: armed at the CONNECT PRESS, before the dial — no window ever hands the host a plain route again; a throw is logged, never fails the connect (the desire stands, the doctor reports the gap)
            var err = Engine.Connect(new ConnectParams(
                p.Name, p.Host.Trim(), p.TcpPort, p.UdpPort, serverPub,
                p.NodeKeyHex, p.Network,
                string.IsNullOrEmpty(p.DeviceName) ? null : p.DeviceName,
                ExitNode: ExitNode, LocalSubnets: Routing.Policy.Plan().DirectCidrs, // plan one-routing-table #283: the LEADING local rows are the kernel carve-outs
                                                                                     // #352: DNS egress is FIXED — Routing's fixed projections read dns-forwarding + the system-only chain;
                DnsMode: Routing.DnsMode, DohProviders: [.. Routing.DnsProviders], // every non-exit session forwards foreign names through this device's detected resolver (expanded at connect)
                                                                                   // Plan tcp-data-transport: the data-plane transport — CLI --transport wins, else routing.json (never set → udp).
                Transport: TransportOverride ?? Routing.Transport,
                // Plan lan-direct #178: the LAN direct policy — CLI --direct wins, else routing.json (never set → on).
                Direct: DirectOverride ?? Routing.Direct,
                DirectoryCachePath: _meshCachePath, // plan lan-direct #178: persist the directory for outage handshakes
                                                    // Plan full-tunnel-app-domain-rules: a per-app tunnel session (Android, direct target, tunnel apps) — read by AppHost's tunnel membership provider.
                AppsOnlyVpn: ConnectAppsOnlyVpn(),
                // Plan macos-app-groups: app mode (macOS) — TUN base, no carve-outs, direct verdicts reflected; baked at connect like AppsOnlyVpn.
                AppMode: ConnectAppMode()));
            if (err is null)
            {
                PersistSelection(p.Id);
                lock (_desiredGate) // #589: the generation check, the mark and the bump are ONE critical section — no disconnect (or profile replacement) can interleave between them and have its bump overwritten by this act's mark
                {
                    if (expectedDesireGeneration is null || _desireGeneration == expectedDesireGeneration)
                    {
                        ConnectionState.MarkConnected(p.Id); // plan client-desired-state-reconnect: record "wanted connected with THIS profile" — a synchronous write at REQUEST time, deliberately independent of Engine.SessionStarted, so a connect that passed validation but fails later during the handshake still leaves the desire standing (retry on the next restart)
                        BumpDesireGeneration();              // plan startup-connect-self-heal: this request IS the first attempt of a fresh generation — any pending retry for an older one is superseded intent and dies, backoff paces from its first second again. Interactive restore, manual Connect and service-mode --config all funnel through here, so ONE condition covers every entry point. A SUPERSEDED act (#589 — the generation moved between the supervisor's re-check and here) skips both: the desire stays cleared and no retry sequence resurrects behind the user's stop
                    }
                }
            }

            return err;
        }
    }

    /// <summary>Whether a connect starting NOW runs a per-app tunnel (plan full-tunnel-app-domain-rules under plan
    /// one-routing-table #283 AC11 — the Android <c>Plan()</c> apps-only-membership criterion, see <see cref="AppsOnlyVpn"/>): a full-tunnel, non-exit-node session on a platform
    /// without per-destination routing whose unmatched-traffic target is this device and where the table's plan sends at
    /// least one app through the tunnel (a disabled row is no app — the plan reads the APPLIED rows).</summary>
    internal bool ConnectAppsOnlyVpn() =>
        !ExitNode && UnmatchedGoesDirectWithoutPerDestinationRouting() && Routing.Policy.Plan().TunnelApps.Count > 0;

    /// <summary>Whether a connect starting NOW runs app mode (plan macos-app-groups, <see cref="ConnectParams.AppMode"/>): a full-tunnel,
    /// non-exit-node session on a platform that reflects direct verdicts (<see cref="IAppLocalEgress"/>) and allows "this device" for
    /// app groups (<see cref="IClientPlatform.AppLocalUnsupported"/> null), whose ACTIVE app groups (plan traffic-rules-switches) route at least one app — the routes
    /// <see cref="SessionAppRoutes()"/> hands the platform once the session is live. Without app routes the session runs today's
    /// LOCAL / TUN base with carve-outs; entering or leaving app mode applies at the next connect.</summary>
    internal bool ConnectAppMode() =>
        !ExitNode && Engine.Platform is IAppLocalEgress && Engine.Platform.AppLocalUnsupported is null
        && !AppRoutes.FromRules(Routing.Rules).IsEmpty;

    /// <summary>The platform cannot route per destination (<see cref="IClientPlatform.LocalExitUnsupported"/>) and the effective
    /// unmatched-traffic target is this device: the stored <c>ExitNodes.Default</c> is <c>local</c> (missing = auto; the desktop
    /// connect never passes a preferred exit node, so the stored default IS the effective target).</summary>
    private bool UnmatchedGoesDirectWithoutPerDestinationRouting() =>
        Engine.Platform.LocalExitUnsupported is not null && Routing.Default == Gateway.Local;

    /// <summary>Issue #662: the read-only reason GET /api/routing answers as <c>appRowsInertReason</c> (the
    /// <c>appBlockReason</c> pattern — never a PUT key, the editor never sends it): present ⟺ this platform cannot run
    /// app groups under "this device" (<see cref="IClientPlatform.AppLocalUnsupported"/> set — macOS until its relay is
    /// verified), the EFFECTIVE target is this device and the compiled table carries at least one ENABLED
    /// <c>app → gateway</c> row. The effective target reads the #347 frozen slot — idle → the stored
    /// <see cref="RoutingSettings.Default"/>, a live session → <see cref="Engine.ConnectTarget"/> (the same reading
    /// <see cref="LeakGuardQualifies"/> uses) — so a saved Default moving mid-session does not move the reason. Null =
    /// not applicable; the Traffic page renders nothing then.</summary>
    public string? AppRowsInertReason()
    {
        var platform = Engine.Platform;
        if (platform.AppLocalUnsupported is null)
        {
            return null; // the platform honours "this device" for app groups (or has no app list): nothing inert to say
        }

        var target = Engine.State is TunnelState.Idle ? Routing.Default : Engine.ConnectTarget;
        if (target != Gateway.Local)
        {
            return null; // the effective target is auto / a node / block: the app rows steer as stored
        }

        return Engine.HasEnabledAppGatewayRow(Routing.Policy) ? Engine.AppRowsInertSentence(platform.Name) : null;
    }

    // ---- leak guard (plan leak-guard-desktop) ---------------------------------------------------------------------
    // The OS-persistent block on the host's internet egress while the tunnel is the intended path: armed at the Connect
    // press, refreshed at every session start (the TUN interface and DoH pins materialize there), removed only by an
    // explicit Disconnect or a live switch of the effective target off the tunnel — NEVER by a session failure (a dead
    // tunnel with a standing desire must leave the block, not a physical route) and never by process death. Platforms
    // without the seam (the CI fakes) skip every line silently.

    // #445: ONE lock serializes EVERY guard-lifecycle transition — the press's arm, the Connected-edge refresh, the
    // lift and the Disconnect's removal — so a Disconnect can never interleave with an arm, a refresh or a lift. The
    // race it closes: a refresh parked inside the seam's Install (a slow pfctl, in production) had its post-Install
    // field writes overwrite a removal that landed meanwhile, leaving the block standing with the session gone and
    // the desire cleared. Lock order, highest first: _resetGate → _guardLock (the connect press and the network
    // reset), routing's and the engine's own gates → _guardLock (their Changed/StateChanged events run the
    // re-evaluation), and _guardLock → {the guard seam, the router's applied set, RoutePolicy's lock-free plan,
    // platform calls} — NEVER the engine's _dnsGate/_gate, _resetGate, routing's _gate or the desired-state gate
    // under _guardLock: every read of those is hoisted OUT of the lock into the decision snapshot the transition
    // runs on (they are exactly the gates that fire these events, so taking one from under _guardLock would
    // complete a cycle).
    private readonly object _guardLock = new();

    private ILeakGuard? Guard => Engine.Platform as ILeakGuard;
    private Profile? _guardProfile; // what the current arm was dialed against — the session-refresh rebuilds its policy from it
    private GuardPolicy? _guardPolicy; // the exact policy last handed to Install — the doctor's "stale?" question compares kernel reality against THIS
    private bool _guardArmed; // the lifecycle truth /api/state mirrors (the OS-state probe the doctor refines into a verdict)
    private string? _guardArmError; // #177: the failed Install message of a STILL-STANDING connect desire — the doctor must report the gap, silence here is what hid the pfctl bug
    private bool _guardLive; // previous-Connected memory: the refresh rides the edge INTO a session, not every settle
    private bool _guardBlockMayStand = true; // plan leak-guard-yields-this-device #172: the OS may hold an idnet block (true at process start — a predecessor's debris is possible; true after an Install, false only after a lift VERIFIED — spec #349). Converges repeated events (every routing save fires the changed event at least once) into ONE best-effort Remove, keeping the lift idempotent and silent on a clean seam.
    private bool _guardBlockStands; // spec #349: the DISPLAY truth /api/state mirrors — false at start, true on a verified Install, converging from the VERIFIED removal result (a lift that does not verify keeps it standing; the doctor probes reality)
    private bool _guardEnabledAtConnect; // issue #490: the opt-in as it stood at the CONNECT PRESS — the block freezes at connect (#347 pattern), so a mid-session toggle-off never lifts the running session's guard and a mid-session toggle-on never arms it

    /// <summary>Does a connect starting NOW need the guard: this platform implements the seam, the process is NOT in the
    /// exit-node role and the effective unmatched-traffic target is the tunnel. #416: the exit role NEVER guards — it runs
    /// no full tunnel, and its own and its peers' forwarded egress leave the physical interface by design. The "this
    /// device" target never guards either (its internet is not the tunnel's job to carry). #347: a LIVE full-tunnel
    /// session answers with the target FROZEN at its connect — a saved Default moved mid-session does not lift the block
    /// (the session still runs the base it connected with; a frozen auto is the tunnel base and keeps qualifying). Idle
    /// sessions: the saved Default decides. #490: the opt-in gate sits right after the role check — a disabled guard
    /// flows into the existing not-qualified → <see cref="LiftLeakGuardBlock"/> convergence (no new lift machinery).
    /// #445: <paramref name="enabledOverride"/> carries the value a caller ABOUT to freeze the opt-in (the connect
    /// press) qualifies with — the freeze itself rides <see cref="_guardLock"/>, but this decision's routing/engine
    /// reads must happen OUTSIDE that lock (see _guardLock's order note).</summary>
    internal bool LeakGuardQualifies(bool? enabledOverride = null)
    {
        if (Guard is null || ExitNode)
        {
            return false; // #416: the exit-node role never guards — the press/start/re-evaluation lift any standing block instead
        }

        if (!(enabledOverride ?? GuardEnabledForSession()))
        {
            return false; // issue #490: the opt-in is off (or was off at this session's connect) — "disabled" converges through the not-qualified lift below
        }

        if (Engine.State is not TunnelState.Idle)
        {
            return Engine.ConnectTarget != Gateway.Local;
        }

        return Routing.Default != Gateway.Local;
    }

    /// <summary>Issue #490: whether the user's SETTING asks for the guard right now — the always-on platform capability
    /// (Android: the block is the VPN itself) OR the routing.json opt-in. Read once at the connect press (frozen) and
    /// again on every idle settle (a standing block with the setting off is debris).</summary>
    private bool GuardEnabledBySetting() => Engine.Platform.LeakGuardAlwaysOn || Routing.LeakGuard;

    /// <summary>Issue #490: the effective enablement for the CURRENT session — while idle the live setting decides, but a
    /// session reads the value FROZEN at its connect press (#347 pattern), so a mid-session toggle never lifts (or arms)
    /// the running session's block.</summary>
    private bool GuardEnabledForSession() => Engine.State is TunnelState.Idle ? GuardEnabledBySetting() : _guardEnabledAtConnect;

    /// <summary>The reason a guard decision yields, named in the three lift lines so the log says the REAL cause — the
    /// process runs in the exit-node role (#416: the role never guards), the opt-in is off (issue #490: the disabled leak
    /// guard), or the effective target is "this device" (#172). #445: <paramref name="enabledOverride"/> is the same
    /// freeze-value <see cref="LeakGuardQualifies(bool?)"/> takes, so the press's reason line reads the value the press
    /// itself freezes (the read happens OUTSIDE <see cref="_guardLock"/>, like the qualification's).</summary>
    private string LeakGuardYieldReason(bool? enabledOverride = null) =>
        ExitNode ? "the exit-node role"
        : !(enabledOverride ?? GuardEnabledForSession()) ? "the disabled leak guard"
        : "the 'this device' target";

    /// <summary>Plan leak-guard-yields-this-device #172: the ONE lift decision — the effective target is off the tunnel
    /// path, so any standing block must go. Best-effort and latched: nothing happens once a lift has VERIFIED since the
    /// last Install — spec #349 closes the latch on the VERIFIED removal result, so a removal that does not verify keeps
    /// it open and a later event retries (the seam contract makes Remove converge a quiet state, the latch keeps
    /// per-event noise at zero). Resets the lifecycle fields either way. Never throws (runs on platform-event and
    /// routing-event paths). #445: the lift IS a lifecycle transition — its field writes and the seam's Remove ride
    /// <see cref="_guardLock"/>, so a lift can never interleave with an arm, a refresh or a Disconnect's removal.</summary>
    private void LiftLeakGuardBlock(string restoredLine)
    {
        lock (_guardLock)
        {
            _guardProfile = null;
            _guardPolicy = null;
            _guardArmed = false;
            _guardArmError = null; // the connect desire left with the lift (#177)
            var guard = Guard;
            if (guard is null || !_guardBlockMayStand)
            {
                return;
            }

            try
            {
                if (guard.Remove())
                {
                    _guardBlockMayStand = false;
                    _guardBlockStands = false;
                    AppLog.Info($"leak guard: {restoredLine} — block lifted, internet restored");
                    return;
                }

                // spec #349: the removal did not verify — the OS may still hold the block. The latch STAYS OPEN (a later
                // event retries), the display truth keeps the block standing, and one honest Warn names the remedy: no
                // silent success.
                _guardBlockStands = true;
                AppLog.Warn("leak guard: the lift did not verify — the block may still stand; cleanup-routing or Diagnostics → Network settings drains it");
            }
            catch (Exception ex)
            {
                _guardBlockStands = true; // spec #349: an unverified lift reads as standing until the kernel says otherwise
                AppLog.Warn($"leak guard: removal reported: {ex.Message} — cleanup-routing drains anything left");
            }
        }
    }

    /// <summary>The doctor's leak-guard intent (plan leak-guard-desktop): the lifecycle truth plus the VERY policy last
    /// handed to the platform — a probe finding a different installed set means drift, not a different intent. Null on
    /// guard-less hosts (the CI fake): the check Skips rather than guessing. #445: the three reads ride <see cref="_guardLock"/>
    /// NARROWLY (a snapshot, never held across the caller) so the intent can never mix a transition's halves.</summary>
    public DiagLeakGuardWanted? LeakGuardIntent()
    {
        if (Guard is null)
        {
            return null;
        }

        lock (_guardLock)
        {
            return new(_guardArmed, _guardPolicy, _guardArmError);
        }
    }

    /// <summary>Plan leak-guard-yields-this-device #172 under spec #319: the client-start entry — the OS block survives
    /// process death (Windows survives reboot), and only the <c>--config</c> service start drained anything before (plan #148).
    /// A standing block belongs to a standing connect DESIRE, so the start lifts it when the desire says it is debris: the
    /// effective unmatched-traffic target is "this device" (the target never guards), or no connect is wanted at all
    /// (<see cref="ConnectionStateStore.ConnectOnStart"/> false — the desire was cleared around a crash, or the desired
    /// profile deleted, and the block outlived it). The exit-node role is the one exception (#416): its role check precedes
    /// the desire gate in <see cref="LeakGuardQualifies"/>, so an exit-role start lifts a standing block even with a wanted
    /// tunnel-target desire. With a wanted connection on the tunnel target OUTSIDE the exit role NOTHING is touched —
    /// the block is that desire's own, and only Disconnect / cleanup-routing may lift it. Never throws.
    /// #445: the decision reads (qualification, yield reason, the standing desire) happen OUTSIDE <see cref="_guardLock"/>
    /// — they cross the routing/engine/desire gates, and the lift itself is the serialized transition.</summary>
    public void ReconcileLeakGuardForLocalTarget()
    {
        if (Guard is null)
        {
            return; // no seam on this platform
        }

        if (!LeakGuardQualifies())
        {
            LiftLeakGuardBlock($"start with {LeakGuardYieldReason()} found a standing block");
            return;
        }

        if (!ConnectionState.ConnectOnStart)
        {
            // #319: a tunnel target with NO standing desire — nothing wants the tunnel, yet a block stands (a cleared
            // desire that outlived its removal, a deleted desired profile): it holds the host's internet for no intent,
            // so it is debris and goes.
            LiftLeakGuardBlock("start with no standing connect desire found a standing block");
        }
    }

    /// <summary>Arm the block at the Connect press, before the dial (the decision record: NOT first-Connected — between
    /// the press and the first packet there is already no honest route to keep open). Best-effort: a throw is logged as
    /// an error and the connect proceeds — the desire stands, the doctor's leak-guard check reports the gap.
    /// #445: the press rides <see cref="_resetGate"/> ABOVE <see cref="_guardLock"/>, and the freeze value plus the
    /// qualification decision are computed OUTSIDE the guard lock — they cross the routing/engine gates, which the lock
    /// must never take (see _guardLock's order note). The frozen value is handed to the qualification as the override,
    /// reproducing the original freeze-then-qualify order exactly.</summary>
    private void ArmLeakGuard(Profile p)
    {
        var enabled = GuardEnabledBySetting();      // issue #490: the opt-in as it stands at the press
        var qualifies = LeakGuardQualifies(enabled); // the decision snapshot — role, enablement (frozen value included) and target reads
        var yieldReason = qualifies ? null : LeakGuardYieldReason(enabled);

        lock (_guardLock)
        {
            _guardEnabledAtConnect = enabled; // issue #490: FREEZE the opt-in at the press, before qualification — the #347 "frozen at connect" pattern, so a mid-session toggle never changes the running session's block
            _guardProfile = null;
            _guardArmed = false;
            _guardArmError = null; // each press starts a clean arm verdict (#177)
            var guard = Guard;
            if (guard is null)
            {
                return;
            }

            if (!qualifies)
            {
                // Plan leak-guard-yields-this-device #172 (+ #416): the press CONVERGES, it does not merely skip — a block armed
                // under an earlier tunnel-target desire (or left by a dead predecessor) is debris the moment the intent says
                // "this device" OR the process runs in the exit-node role (#416: the role never guards), and every
                // desired-state retry funnels here, so the orphaned-flag window is closed.
                LiftLeakGuardBlock($"the press yields to {yieldReason} while a block stood");
                return;
            }

            try
            {
                _guardProfile = p;
                _guardPolicy = BuildGuardPolicy(p, tunnelInterface: null, liveDoh: null);
                guard.Install(_guardPolicy);
                _guardArmed = true;
                _guardBlockMayStand = true;
                _guardBlockStands = true; // spec #349: the verified Install puts the block on the record — /api/state mirrors it until a VERIFIED removal clears it
                AppLog.Info("leak guard armed: internet blocked, LAN stays reachable — until Disconnect (the tunnel is the exception)");
                ResyncCarveOuts(); // spec #373: after the success record — its own failure path must never rewrite the arm verdict
            }
            catch (PartialGuardInstallException ex)
            {
                // #449: the IPv4 half was published before the IPv6 half threw — the arm KEEPS (the profile and policy
                // stay, /api/state reads the block standing), the error rides the intent for the doctor, and the
                // Connected edge's refresh re-installs with the live tunnel interface, retrying the v6 half. Dropping
                // the arm here (the generic catch's shape) would strand the arm-time chain — no tunnel allow — with no
                // refresh ever coming.
                _guardArmed = true;
                _guardBlockMayStand = true;
                _guardBlockStands = true;
                _guardArmError = ex.Message;
                AppLog.Error($"leak guard: armed only in part: {ex.Message} — the session start retries the rest; the doctor reports it");
                ResyncCarveOuts(); // spec #373: like the success path — after the record, its own failure path never rewrites the arm verdict
            }
            catch (Exception ex)
            {
                _guardProfile = null;
                _guardPolicy = null;
                _guardArmError = ex.Message; // #177: the desire still stands — the doctor's leak-guard check FAILS on this, the quiet idle pass used to hide the pfctl-bug leak
                AppLog.Error($"leak guard: could not arm: {ex.Message} — connect proceeds UNPROTECTED (the doctor reports this)");
            }
        }
    }

    /// <summary>The one intent that restores plain internet: an explicit Disconnect. Removal is attempted even when this
    /// process never armed anything (a crashed predecessor's block, a service-mode arm) — best effort, never throws.
    /// Spec #349: the #172 latch and the display truth converge from the VERIFIED removal result — a removal that does
    /// not verify keeps the latch open (a later event retries), keeps /api/state reading the guard as standing, and says
    /// so in one Warn naming the remedy; no silent success.
    /// #445: the removal IS a lifecycle transition — it rides <see cref="_guardLock"/>, so it can never interleave with
    /// an arm, a refresh or a lift (the race: a removal landing during a parked refresh's Install was overwritten by
    /// the refresh's post-Install field writes, leaving the block standing with the session gone).</summary>
    private void RemoveLeakGuard()
    {
        lock (_guardLock)
        {
            _guardProfile = null;
            _guardPolicy = null;
            _guardArmed = false;
            _guardArmError = null; // an explicit Disconnect IS the intent — any failed-arm story dies with it (#177)
            try
            {
                var removed = Guard?.Remove(); // null on a guard-less host — there is nothing there to verify
                if (removed == false)
                {
                    _guardBlockStands = true; // the OS may still hold the block — the honest reading until it verifies gone
                    AppLog.Warn("leak guard: the removal did not verify — the block may still stand; run cleanup-routing or use Diagnostics → Network settings");
                    return; // the #172 latch stays OPEN: a later event retries the lift
                }

                _guardBlockMayStand = false; // verified gone (or no seam): the latch closes and the display truth clears — an explicit Disconnect ALWAYS attempts the removal (pre-#172 semantics kept — the user's own "restore my internet" intent), and only the VERIFIED result converges the seam
                _guardBlockStands = false;
            }
            catch (Exception ex)
            {
                _guardBlockStands = true; // spec #349: an unverified lift reads as standing until the kernel says otherwise
                AppLog.Warn($"leak guard: removal reported: {ex.Message} — cleanup-routing drains anything left");
            }
        }
    }

    /// <summary>The <see cref="Engine.StateChanged"/> half (plan leak-guard-desktop) AND the <see cref="RoutingSettings.Changed"/>
    /// half (plan leak-guard-yields-this-device #172): the edge INTO a Connected session re-converges the guard with the
    /// now-known TUN interface and live DoH pins; any settle that finds the effective target off the tunnel path lifts a
    /// standing block — armed by this process or orphaned before it — without needing a session event, so flipping the
    /// exit target to "this device" while idle restores the internet at once. A session LEAVING Connected never removes
    /// it — the whole point is surviving the drop. Never throws: it runs on engine and routing event paths.
    /// #445: the decision (liveness, qualification, yield reason) is computed OUTSIDE <see cref="_guardLock"/> — this
    /// runs on RoutingSettings.Changed, which fires UNDER routing's own gate, and on Engine.StateChanged, which fires
    /// under the engine's gates; reading either gate from under the guard lock would complete a lock-order cycle (see
    /// _guardLock's order note). INSIDE the lock the intent is re-checked against the guard's own fields (the profile
    /// the arm dialed, the armed flag, the live edge) and the transition — policy build, seam Install, carve re-sync —
    /// runs to completion, so a Disconnect's removal can never interleave with a parked Install. A qualification that
    /// moves between the snapshot and the lock converges through the change's OWN event (the lift waits for the lock).</summary>
    internal void ReevaluateLeakGuard() // internal: the state events that drive it are exercised end-to-end by the lifecycle tests' fakes, which can also drive this seam directly
    {
        var guard = Guard;
        if (guard is null)
        {
            return;
        }

        var live = Engine.State == TunnelState.Connected;
        var qualifies = LeakGuardQualifies();
        var yieldReason = qualifies ? null : LeakGuardYieldReason();

        lock (_guardLock)
        {
            var wasLive = _guardLive;
            _guardLive = live;
            try
            {
                if (!qualifies)
                {
                    // the target moved (or was found) off the tunnel path — or the process is in the exit-node role, which
                    // never guards (#416) — lift whatever may stand, latched so the repeated routing events one save produces
                    // cost at most one Remove (the idle picker persist and the reconnect that lands a stored "this device"
                    // both reach here; a MID-session save does not — #347 froze the target)
                    LiftLeakGuardBlock($"{yieldReason} keeps the guard off now");
                    return;
                }

                if (live && _guardProfile is { } p && (!_guardArmed || !wasLive))
                {
                    // the edge INTO a session refreshes the guard with the now-live TUN interface + DoH pins; a block that
                    // came off while the target moved away re-arms the moment the tunnel path is back under a live session.
                    // The session's live reads (interface name, DoH/plain addresses) are lock-free session-field reads —
                    // safe under the guard lock by _guardLock's order note.
                    _guardPolicy = BuildGuardPolicy(p, Engine.TunInterfaceName, Engine.DohProviderAddresses, Engine.PlainDnsEntries);
                    try
                    {
                        guard.Install(_guardPolicy); // idempotent converge
                        _guardArmed = true;
                        _guardBlockMayStand = true;
                        _guardBlockStands = true; // spec #349: the refresh re-confirms the standing block on the record
                        _guardArmError = null;    // #449: a clean install clears the partial-arm story — the block is whole again
                        ResyncCarveOuts();        // spec #373: the refresh re-syncs the carve surface from the router's applied set
                    }
                    catch (PartialGuardInstallException ex)
                    {
                        // #449: the refresh's v6 half failed after its v4 half was published — the arm KEEPS (the v4
                        // block stands and the intent stays armed), the error rides the intent for the doctor, and a
                        // later press or session edge retries the rest. The generic catch below stays for every other
                        // throw (the old chain keeps standing, fail-closed, as before).
                        _guardArmed = true;
                        _guardBlockMayStand = true;
                        _guardBlockStands = true;
                        _guardArmError = ex.Message;
                        AppLog.Error($"leak guard: re-evaluated only in part: {ex.Message} — the doctor reports it; the next press or session edge retries the rest");
                        ResyncCarveOuts(); // spec #373: like the success path — the carve surface re-syncs either way
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"leak guard: re-evaluation failed: {ex.Message} (the doctor reports the gap)");
            }
        }
    }

    /// <summary>Spec #373: the guard's arm/refresh re-syncs the platform's dynamic carve-out surface — the pf runtime
    /// table on macOS, whose membership across an anchor reload is not guaranteed — to the router's applied direct
    /// set, so the allows equal the routes at every stable point. The Linux carve-out chains outlive their own
    /// rotation, so the seam is a no-op there. Never throws — it runs on the arm/refresh event paths; a failed
    /// re-sync leaves the surface stale until the next change, and the pf table's contents are invisible to the
    /// doctor, so this Warn is the only trace.</summary>
    private void ResyncCarveOuts()
    {
        try
        {
            Engine.Platform.ResyncCarveAllows(Engine.AppliedCarveOuts);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"leak guard: carve-out re-sync failed: {ex.Message} — carved destinations may stay blocked until the next routing change");
        }
    }

    /// <summary>The policy for one arm/refresh: server addresses resolved NUMERIC (no hostname ever reaches a rule;
    /// resolution failure keeps the guard on its own-socket exemption alone), LAN = directly-connected ∪ configured
    /// LocalSubnets, live session inputs join at refresh time.</summary>
    private GuardPolicy BuildGuardPolicy(Profile p, string? tunnelInterface, IReadOnlyList<string>? liveDoh, IReadOnlyList<(string Address, int Port)>? livePlain = null)
    {
        var servers = new List<string>();
        try
        {
            servers.AddRange(Dns.GetHostAddresses(p.Host).Select(a => a.ToString())); // sync like Engine's own resolve moments later; literals short-circuit
        }
        catch (Exception ex)
        {
            AppLog.Warn($"leak guard: server host '{p.Host}' did not resolve: {ex.Message} — idnet's own path rides the mark/program exemption regardless");
        }

        var lan = DirectlyConnectedCidrs();
        foreach (var subnet in Routing.Policy.Plan().DirectCidrs) // plan one-routing-table #283: the local rows join the directly-connected prefixes the guard must never block
        {
            if (!lan.Contains(subnet))
            {
                lan.Add(subnet);
            }
        }

        // A plain forwarder's address (plan dns-forwarding #135) rides the transport-aware pair list — NOT the DoH
        // tcp/443 exemption: a mixed list feeds both shapes, and the union surface must not double-exempt the same IP as https.
        var plainSet = (livePlain ?? []).Select(x => x.Address).ToHashSet();
        var dohOnly = liveDoh?.Where(a => !plainSet.Contains(a)).ToList();
        return new GuardPolicy(tunnelInterface, servers, p.TcpPort, p.UdpPort, dohOnly is { Count: > 0 } ? dohOnly : null, lan, PlainDnsAddresses: livePlain is { Count: > 0 } ? livePlain : null);
    }

    /// <summary>The host's directly-connected v4/v6 subnets from its own interface table — the LAN half of the allow-list,
    /// computed by the caller as the seam promises. The tunnel's own addresses are the guard's INTERFACE exemption already,
    /// and an unreadable table reads as "only the configured LocalSubnets", never as "block the LAN".</summary>
    private static List<string> DirectlyConnectedCidrs()
    {
        var cidrs = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!MacProbe.IsPhysicalLanInterface(ni.Name, ni.NetworkInterfaceType, ni.OperationalStatus))
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    var a = ua.Address;
                    if (a.AddressFamily == AddressFamily.InterNetwork && ua.IPv4Mask is { } mask)
                    {
                        var bytes = a.GetAddressBytes();
                        var maskBytes = mask.GetAddressBytes();
                        var net = new byte[4];
                        var prefix = 0;
                        for (var i = 0; i < 4; i++)
                        {
                            net[i] = (byte)(bytes[i] & maskBytes[i]);
                            prefix += BitOperations.PopCount(maskBytes[i]);
                        }

                        if (prefix is > 0 and <= 32)
                        {
                            cidrs.Add($"{new IPAddress(net)}/{prefix}");
                        }
                    }
                    else if (a.AddressFamily == AddressFamily.InterNetworkV6 && !IsLinkLocalV6(a) && ua.PrefixLength > 0)
                    {
                        cidrs.Add($"{a}/{ua.PrefixLength}"); // link-local v6 never needs a rule — the chains pass fe80::/10 anyway
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"leak guard: interface table unreadable: {ex.Message} — LAN truth falls back to the configured LocalSubnets");
        }

        return cidrs;
    }

    /// <summary>fe80::/10 by bytes — every stack's link-local space, exempt on every guard platform without a rule.</summary>
    private static bool IsLinkLocalV6(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b.Length == 16 && b[0] == 0xfe && (b[1] & 0xc0) == 0x80;
    }

    /// <summary>Self-heal sync of the store's ONE profile id — the active field follows the stored profile (#351: there is no selection to restore). A no-op when nothing changed.</summary>
    private void PersistSelection(string targetId)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_activeId, targetId))
            {
                return;
            }

            _activeId = targetId;
            ProfileStore.Save(_profiles, _activeId, _profilesPath);
        }
    }

    /// <summary>An explicit Disconnect: the one intent that restores plain internet. The reconnect banner's drop half passes
    /// <paramref name="keepLeakGuard"/> — the user never said "stop", the connect press follows in seconds — so the OS block
    /// STANDS through the gap (a window handing the host a plain route is exactly what this guard exists to close) and that
    /// press re-installs it (idempotent converge). Both halves else identical: the desire clears, pending retries die, the
    /// engine tears down — and one state frame reports the new truth BEFORE the async teardown rides (spec #349: the UI
    /// follows state via SSE; the frozen hero was the frame that never arrived).</summary>
    public void RequestDisconnect(bool keepLeakGuard = false)
    {
        ConnectionState.Clear(); // plan client-desired-state-reconnect: an explicit disconnect IS the user saying "no longer wanted" — the intent is recorded before/regardless of the teardown's outcome (task 02's restore must honor exactly this)
        BumpDesireGeneration();   // plan startup-connect-self-heal: …and it cancels any pending supervisor retry IMMEDIATELY, synchronously — no backoff wait may outlive user intent; a later Connect starts a fresh generation on its own
        if (!keepLeakGuard)
        {
            RemoveLeakGuard();    // plan leak-guard-desktop: THIS is the moment internet returns — the user said stop; removal rides the seam even when this process never armed the guard (a restored/crashed predecessor's block is cleared by the same explicit intent), and it goes BEFORE the async engine teardown
        }

        StateChanged?.Invoke();   // spec #349: the new truth — desire cleared, guard lifted or honestly unverified — reaches the UI at once, unconditionally (both halves clear the desire); the SPA's stateSeq staleness guard makes the extra frames harmless

        Task.Run(async () =>
        {
            try { await Engine.DisconnectAsync(); }
            catch (Exception e) { AppLog.Warn($"disconnect: {e.Message}"); }
        });
    }

    /// <summary>Spec #337: the manual network-settings reset behind the web action — the same ONE sequence the CLI's
    /// <c>cleanup-routing</c> runs (<see cref="NetworkReset.Run"/>). Refused while the tunnel is up (state must be Idle) or
    /// while a connect desire stands (<see cref="ConnectionStateStore.ConnectOnStart"/>): both mean a session is wanted, and a
    /// drain under a wanted connection would tear down routing the desire still owns. A platform that cannot reset at all
    /// answers its own reason verbatim. On success the leak guard goes too (an explicit user remedy IS the "restore my
    /// internet" intent, exactly like Disconnect), and one state frame reports the new truth. Returns the run's verified
    /// verdict, or null plus the refusal sentence.</summary>
    public (NetworkResetResult? Result, string? Refused) ResetNetworkSettings()
    {
        // Spec #337 F1: the same gate a connect press takes — the gate check, the blocking drain and the guard
        // convergence are one critical section, so nothing can start a session under the drain.
        lock (_resetGate)
        {
            if (Engine.State != TunnelState.Idle)
            {
                return (null, "disconnect first — network settings are reset only while the tunnel is down");
            }

            if (ConnectionState.ConnectOnStart)
            {
                return (null, "the client is set to reconnect — press Disconnect first");
            }

            if (Engine.Platform.NetworkResetUnavailableReason is { } unavailable)
            {
                return (null, unavailable);
            }

            var result = NetworkReset.Run(Engine.Platform);
            RemoveLeakGuard(); // spec #349: the latch and the display converge from the VERIFIED removal result alone — an unverified removal here keeps the #172 latch open so a later event retries
            StateChanged?.Invoke();
            return (result, null);
        }
    }

    /// <summary>The start-up restore (plan client-desired-state-reconnect): ClientHost calls this once per process start,
    /// BEFORE the web server — so the first UI state poll already shows connecting/connected. A standing desire reconnects
    /// with its profile (across crashes, updates, reboots and redeploys alike); no desire is the normal idle start. The restore
    /// runs in every mode — interactive and service alike: in service mode the profile store is authoritative and --config is a
    /// first-boot bootstrap only (plan #205), so the standing desire is the service's reconnect mechanism.
    /// <paramref name="connectAlreadyRequested"/> suppresses the restore only when THIS start already requested a connect (a
    /// first-boot --config import) — dialing a second one would race the first. A --config connect that passes validation marks
    /// the SAME desire this method reads (RequestConnect's success branch), so when it fails later during registration the desired-state
    /// supervisor retries it within this process lifetime too, no mode flag needed. A refused request keeps any earlier-standing desire for
    /// the next start; a request that passed validation but dies in the handshake self-heals via the same supervisor (plan startup-connect-self-heal).
    /// This process stays up either way. Returns the connect error or null.</summary>
    public string? TryRestoreConnection(bool connectAlreadyRequested)
    {
        if (connectAlreadyRequested)
        {
            return null; // log nothing, change nothing — this start already dialed (first-boot --config); a second connect would race it
        }

        if (!ConnectionState.ConnectOnStart)
        {
            return null; // idle start is the normal case
        }

        Profile? desired;
        lock (_gate)
        {
            var id = ConnectionState.ProfileId;
            desired = _profiles.FirstOrDefault(p => p.Id == id); // resolve under _gate
            if (desired is null)
            {
                ConnectionState.Clear(); // the desired profile is gone — the desire dies with it
                AppLog.Warn("restart: desired profile is gone — desired connect cleared");
                return null;
            }
        }

        var err = RequestConnect(desired);
        // A SYNCHRONOUS refusal only marks no new desire; an accepted request that fails later during registration self-heals via the supervisor while its standing desire holds.
        if (err is null)
        {
            AppLog.Info("restart: restoring the previously active profile (desired connection state)");
        }
        else
        {
            AppLog.Warn($"restart: desired connect failed: {err} (staying up — fix it in the web ui)");
        }

        return err;
    }

    // ---- plan startup-connect-self-heal: desired-state supervisor -------------------------------------------------

    /// <summary>Test seam (plan startup-connect-self-heal): true once Dispose has cancelled the supervisor's token — from then on no retry can fire, whatever events still arrive.</summary>
    internal bool DesiredSupervisorStopped => _desiredCts.IsCancellationRequested;

    /// <summary>The supervisor's production retry curve (#339): attempt n waits 2^(n−1) s, capped at 300 s. It is deliberately NOT
    /// <see cref="MeshNode.ReconnectBackoff"/> (cap 30 s): that curve still paces the Engine's bounded in-session reconnect loop,
    /// whose 10 attempts must stay quick. A dead server used to be re-dialled every 30 s forever AND (with the storm bug below) every
    /// second — the supervisor now backs away to one attempt every 5 minutes, and user intent (Connect / WakeReconnect /
    /// ForceReconnect / a network change) still resets the ladder to its first second.</summary>
    internal static TimeSpan DesiredReconnectBackoff(int attempt) => TimeSpan.FromSeconds(Math.Min(300d, Math.Pow(2, attempt - 1)));

    /// <summary>The typed connect-failure outcome lands here from an engine worker thread. It only RECORDS and wakes: all decisions happen in the supervisor task, because at this moment the session may still be tearing down (state not yet Idle) — acting inline would race our own teardown.</summary>
    private void OnDesiredConnectFailure(Engine.ConnectFailureInfo info)
    {
        TaskCompletionSource? wake; lock (_desiredGate) { _lastConnectFailure = info; _pendingWake = true; wake = _wakeTcs; } // the flag covers delivery loss: if this lands between two cycles, its TCS is already consumed and only the persistent data + flag remain — the next cycle re-evaluates on them
        wake?.TrySetResult(); // outside the gate: completing a TCS is cheap from any thread, and RunContinuationsAsynchronously keeps its continuation off this engine stack
    }

    /// <summary>Any state/status transition wakes the supervisor task. Most are no-ops for it (Connecting/Connected = stand down — an in-session ArmReconnect owns those); the ones that matter settle at Idle after a failure, or fire when an auto-reconnect loop ends and hands off.</summary>
    private void DesiredWakeUp()
    {
        TaskCompletionSource? wake; lock (_desiredGate) { _pendingWake = true; wake = _wakeTcs; } // same delivery-loss cover as OnDesiredConnectFailure — a StateChanged between cycles must not be dropped either (it is how the loop learns an attempt it fired has settled at Idle)
        wake?.TrySetResult();
    }

    /// <summary>Bumps the desire generation, resets this supervisor's attempt counter and kills any pending retry. Called synchronously from the three user-intent sites — a successful connect request (new intent re-targets naturally: the next wake-up reads current state), an explicit disconnect and deletion of the desired profile ("no longer wanted") — so no backoff wait can ever outlive what the user last asked for.</summary>
    private void BumpDesireGeneration()
    {
        lock (_desiredGate)
        {
            _desireGeneration++;
            _supervisorAttempts = 0; // a new generation is a fresh failure sequence — backoff paces from its first second again, not on where the old one died
            _retryScheduled = false; _scheduledGeneration = 0; _retryAtUtc = null;
        }
    }

    /// <summary>The long-lived desired-state supervisor: while the persisted desire stands and failures are transient it keeps retrying with capped backoff — event-driven, no busy polling. It acts ONLY when the engine is Idle AND not owned by an in-session auto-reconnect loop (which keeps owning mid-session deaths exactly as before); every other state means someone else owns re-establishment or nothing failed.</summary>
    private async Task RunDesiredSupervisorAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // Take this cycle's wait set under the gate: a one-shot wake-up TCS plus, when a retry is already scheduled for the CURRENT generation, its deadline. A state-relevant event landing while we were evaluating/acting last cycle cannot be lost — it left persistent data (_lastConnectFailure / engine state) AND raised _pendingWake before this take, so hadPending skips straight to re-evaluation instead of arming a wait nothing can fire (the delivery to the previous TCS was already consumed).
            var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); // the continuation must never run inside an engine event handler (the session may still be tearing down on that stack)
            bool hasDue; DateTime dueAt; long scheduledGen; bool hadPending;
            lock (_desiredGate)
            {
                _wakeTcs = wake;
                if (_retryScheduled && _scheduledGeneration == _desireGeneration) { (hasDue, dueAt, scheduledGen) = (true, _retryAtUtc!.Value, _scheduledGeneration); } else { hasDue = false; dueAt = default; scheduledGen = 0; }
                hadPending = _pendingWake; _pendingWake = false; // consumed by this cycle's evaluation below — an event arriving AFTER the take sets it again and also completes our live TCS, so nothing is ever dropped in either order
            }

            if (!hadPending)   // a pending wake-up means "evaluate NOW on fresh data" — arming waiters first would only add latency (or, with no deadline scheduled, an unbounded one: the lost-delivery case this flag exists for)
            {
                // The cancellation sentinel is the loop's ONLY unblock path besides wake-ups and deadlines — so Dispose always ends it promptly even when nothing else can fire. It (and a plain, token-less delay) means no waiter here can ever fault: an abandoned deadline simply completes later on its own and is GC'd, nothing to observe
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var reg = ct.Register(() => { try { cancelled.TrySetResult(); } catch (ObjectDisposedException) { /* already gone */ } });

                Task[] waiters = hasDue ? [wake.Task, Task.Delay(Math.Max(0, (int)(dueAt - DateTime.UtcNow).TotalMilliseconds)), cancelled.Task] : [wake.Task, cancelled.Task];
                await Task.WhenAny(waiters);   // never throws — cancellation surfaces as the sentinel completing; the ct check below ends us silently
            }

            if (ct.IsCancellationRequested) { return; } // Dispose/teardown owns everything now — silent exit, nothing to clean up (the token is ours alone)
            EvaluateDesiredRetry(ct);   // one decision per wake-up or deadline; may schedule a retry for later or act right now
        }
    }

    /// <summary>One supervisor decision. Every condition is read fresh under _desiredGate — desire, engine state, loop ownership, last failure — so a stale wake-up can never re-act on superseded intent (the plan's race mitigation: generation counter + State gating). The act itself runs OUTSIDE the gate with a final generation re-check in case user intent moved between read and call.</summary>
    private void EvaluateDesiredRetry(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) { return; }

        Profile? target = null;      // the resolved desired profile for this decision
        int attemptNumber = 0;       // what number of supervisor attempt we are about to make, for its log line
        bool doAct = false;          // fire RequestConnect(target) right after releasing the gate
        long genAtRead = 0;

        lock (_desiredGate)
        {
            if (Engine.State == TunnelState.Connected)   // a session reached Connected: this failure sequence is over — pace any future one from scratch again and forget what failed before it held. NOTE: Engine.SessionStarted fires at connect START (state Connecting), not here, so the reset rides StateChanged observation instead of that event
            {
                _supervisorAttempts = 0;
                _lastConnectFailure = null;
            }

            if (Engine.State != TunnelState.Idle || Engine.AutoReconnectActive)   // Connecting/Connected: a live session or its in-session ArmReconnect owns re-establishment — the supervisor never fights it, whatever stale events arrive. AutoReconnectActive also covers the loop's brief Idle windows between attempts; once it ends (budget exhausted / user intent), one more StateChanged fires with the flag clear and we take over there
            {
                return; // stand down for this wake-up — nothing to schedule while someone else owns re-establishment
            }

            if (!ConnectionState.ConnectOnStart)   // no desire stands (never wanted, explicit disconnect, profile replaced by a #351 import): nothing to keep alive until the next user Connect bumps a fresh generation and its own failure events re-arm us
            {
                _retryScheduled = false; _scheduledGeneration = 0; _retryAtUtc = null; // drop any stale schedule defensively — a bump should already have
                return;
            }

            lock (_gate) { target = _profiles.FirstOrDefault(p => p.Id == ConnectionState.ProfileId); }   // resolve under the profile gate, same as TryRestoreConnection (lock order is always desiredGate → gate here and nowhere reversed)
            if (target is null)   // desire names a profile that vanished mid-process — same rule as the start-up restore: the desire dies with it, logged once; clearing makes this self-limiting
            {
                ConnectionState.Clear();
                AppLog.Warn("desired connect stopped — its profile is gone (desire cleared)");
                _retryScheduled = false; _scheduledGeneration = 0; _retryAtUtc = null;
                return;
            }

            var failure = _lastConnectFailure;
            if (failure is null)   // no failed attempt to react to in this generation yet — the first attempt always comes from a user request or the start-up restore, never from this loop
            {
                return;
            }

            if (failure.Fatal)   // the server refused our handshake (revoked device / outdated config or server key): only importing a new config helps. Log the reason ONCE for this generation and stop pacing until a new user Connect starts one — the engine's status line already carries it verbatim ("error: " + MeshNode.HandshakeRefusedMessage)
            {
                AppLog.Error($"desired connect will not retry (fatal): {failure.Reason}");
                _lastConnectFailure = null; // consumed — later wake-ups no-op instead of re-reporting the same rejection
                return;
            }

            genAtRead = _desireGeneration;
            if (_retryScheduled && _scheduledGeneration == _desireGeneration)   // already pacing one for this generation: repeated wake-ups from the same failure must not stack schedules or reset its backoff clock
            {
                var due = _retryAtUtc!.Value;
                if (DateTime.UtcNow < due) { return; } // still inside its backoff — wait it out instead of double-scheduling
                doAct = true; attemptNumber = ++_supervisorAttempts;   // the deadline arrived: this decision IS the next attempt. Incremented under the gate because only THIS task ever evaluates (single-threaded decisions); a superseding bump resets the counter anyway, so an aborted act below can never skew pacing
                _retryScheduled = false; _scheduledGeneration = 0; _retryAtUtc = null; // consumed by this decision even if the re-check aborts it — intent moved on and owns its own retries now
            }
            else   // a fresh transient failure with nothing pending: schedule ONE retry after backoff(attempts+1) — first wait is backoff(1), same pacing as the in-session loop's attempt n waiting 2^(n−1)s
            {
                _retryScheduled = true; _scheduledGeneration = _desireGeneration; _retryAtUtc = DateTime.UtcNow.Add(_desiredBackoff(_supervisorAttempts + 1));
            }
        }

        if (doAct && target is not null)
        {
            long genNow; lock (_desiredGate) { genNow = _desireGeneration; }   // final re-check: user intent may have moved between the read above and this call — a superseded decision dies silently here, no half-fired connect against an abandoned desire
            if (genNow != genAtRead || ct.IsCancellationRequested) { return; }

            AppLog.Info($"desired connect retry {attemptNumber} after backoff — attempting");   // one line per supervisor attempt, stable wording for journal greps (the status line itself stays engine-owned: Engine.Status has no host-writable seam)
            var err = RequestConnect(target, genAtRead);    // the act carries the generation it acted on: if an explicit disconnect (or a profile replacement) superseded it between the re-check above and here, the success branch skips the desire mark instead of resurrecting it (#589). Success branch bumps the generation + marks the desire again — a new failure sequence starts on its own events; validation refusals return an error string instead of throwing
            if (err is null)
            {
                // #339 (the retry storm): that success branch also zeroes _supervisorAttempts, but here the request was OURS — it only
                // means the dial was handed to the engine, whose failure lands a moment later as a fresh ConnectFailed. Without re-claiming
                // the number, every self-initiated retry paced from 1 s again and the loop ran the whole OS sequence (guard rebuild, TUN
                // recreate, DNS) once per second for as long as the server stayed down. Restore the counter only when the generation we
                // acted on is still current AND its desire still stands — i.e. the single bump came from this very request and no explicit
                // stop cleared the desire behind it (#589): user intent that moved in between owns its own fresh pacing and keeps the reset.
                lock (_desiredGate) { if (_desireGeneration == genAtRead + 1 && ConnectionState.ConnectOnStart) { _supervisorAttempts = attemptNumber; } }
            }
            else   // treated as fatal-stop for this generation per the plan's decision record: log once, stop pacing until a fresh user Connect. Self-correcting even in the "already connected or connecting" race — that session's own outcome re-emits events and re-arms us
            {
                AppLog.Warn($"desired connect stopped (request refused): {err}");
                lock (_desiredGate) { _lastConnectFailure = null; } // consumed for this generation
            }
        }
    }

    // ---- the update-check trigger loop (plan #28; the official feed only since spec #461) ----------------------------
    // A second long-lived task drives UpdateService.CheckAsync (or the platform's OffMeshChecker override, task 06): once at start
    // and on a periodic cadence (spec #461: a connected server announces nothing any more, so nothing else wakes it). Checks run
    // whether or not a session is live. They never stack — they run sequentially on this one task, and _updateCheckRun also
    // serializes manual POST /api/update/check presses against them. Silence is the contract: CheckAsync swallows its own failures.

    /// <summary>The production cadence of the update re-check (~6 h): a client notices a published release within a workday without
    /// hammering the source.</summary>
    private static readonly TimeSpan DefaultUpdateCheckInterval = TimeSpan.FromHours(6);

    private readonly TimeSpan _updateCheckInterval;       // ctor seam — tests inject a tiny interval so periodic re-fires are observable
    private readonly CancellationTokenSource _updateCheckCts = new();
    private readonly object _updateCheckGate = new();     // guards _updateCheckRun: the trigger task and manual presses both read/write it
    private UpdateCheckRun? _updateCheckRun;              // the latest check (guarded by _updateCheckGate) — never two in flight (trigger task vs manual press); repeats are skipped, not queued behind each other

    /// <summary>One started check: its completion is the in-flight guard — TryRunUpdateCheckAsync checks it before starting and completes it on every exit.</summary>
    private sealed class UpdateCheckRun
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The manual "check now" entry (POST /api/update/check): runs one immediate check of the official feed unless one is
    /// already running (no stacking — then this is a no-op, NOT an error: callers answer with the current snapshot either way).
    /// Completes once the check (if any) finished, so the caller's snapshot already reflects its offer.</summary>
    public Task CheckForUpdatesNowAsync() => TryRunUpdateCheckAsync();

    /// <summary>One check unless another runs — never stack, and the service serializes internally anyway. Whatever happens, this never
    /// throws: it drives both the long-lived task and the API routes. True when this call ran the check, false when it was skipped.</summary>
    private async Task<bool> TryRunUpdateCheckAsync()
    {
        UpdateCheckRun run;
        lock (_updateCheckGate)
        {
            if (_updateCheckRun is { Done.Task.IsCompleted: false })
            {
                return false; // one in flight — skipped, not queued
            }

            run = _updateCheckRun = new UpdateCheckRun();
        }

        try
        {
            var checker = OffMeshChecker; // set on platforms whose update application isn't UpdateService's self-replace pipeline (Android → APK flow): same trigger loop, different check
            if (checker is not null)
            {
                await checker().ConfigureAwait(false); // carries its own silence contract, mirroring CheckAsync's
            }
            else
            {
                await Updates.CheckAsync().ConfigureAwait(false); // desktop default: its silence rule covers unreachable origins / malformed manifests; only caller cancellation propagates — none passed here
            }
        }
        catch (Exception e) // defensive: an unexpected throw must end THIS check, not the long-lived trigger task with it
        {
            AppLog.Debug($"update: check aborted — {e.Message}");
        }
        finally
        {
            run.Done.TrySetResult(); // frees the slot for the next check
        }

        return true;
    }

    /// <summary>The long-lived trigger task: start check immediately, then per cycle wait for the periodic deadline and run one check.
    /// The cancellation sentinel follows RunDesiredSupervisorAsync's waiter shape (no busy polling, Dispose ends it promptly, nothing
    /// can fault this loop).</summary>
    private async Task RunUpdateCheckLoopAsync(CancellationToken ct)
    {
        var firstCycle = true; // the start-of-life check runs without waiting…
        while (!ct.IsCancellationRequested)
        {
            if (!firstCycle)
            {
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var reg = ct.Register(() => { try { cancelled.TrySetResult(); } catch (ObjectDisposedException) { /* already gone */ } });
                await Task.WhenAny(Task.Delay(_updateCheckInterval), cancelled.Task); // never throws; an abandoned deadline from a cancelled cycle just completes later on its own and is GC'd
            }

            firstCycle = false;
            if (ct.IsCancellationRequested) { return; } // Dispose owns everything now — silent exit
            await TryRunUpdateCheckAsync().ConfigureAwait(false); // periodic timing restarts from here
        }
    }

    /// <summary>Cancels the desired-state supervisor and the update-check trigger (plan startup-connect-self-heal, plan #28) — silently, before anything else: their tokens are ours alone and cancelled loops exit at their next check without logging or acting. ClientHost's teardown runs Engine.Shutdown first, so any racing wake-up dies on those same checks; no retry can outlive this process.</summary>
    public void Dispose() { _desiredCts.Cancel(); _updateCheckCts.Cancel(); Routing.Dispose(); }
}
