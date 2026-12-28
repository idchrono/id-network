using System.Runtime.InteropServices;
using System.Security.Cryptography;
using IdNet.Core.Coordination;
using IdNet.Core.Logging;
using IdNet.Core.Net;
using IdNet.Client.Cli;
using IdNet.Client.Platform;
using IdNet.Client.Updates;
using IdNet.Client.Web;
using IdNet.Core;
using IdNet.Core.Install;
using IdNet.Core.Settings;

namespace IdNet.Client.App;

/// <summary>What a platform binary tells <see cref="ClientHost"/> about itself: its name (used in the one-shot
/// commands' messages), its own usage text, the OS layer the tunnel engine drives — and the file the web token
/// persists to and is read back from (plan windows-client-real-service: the Windows service's operator has no
/// console, so the installer pre-creates an ACL-restricted file beside the exe; plan manage-running-client task 04:
/// Linux and macOS always pass <c>~/.config/idnet/web-token</c> — an auto token lands there 0600 and the next
/// start reuses it; an operator token never does. null only where neither applies, e.g. Android).
/// <paramref name="LogStore"/> is the desktop SQLite log store the host opened at its entry point (plan
/// sqlite-storage-and-server-dashboard task 12; `<ConfigPaths.Directory>/idnet.db`) — ClientHost attaches/detaches it around
/// the run; null (Android hosts, or a host whose store failed to open) keeps AppLog ring-only.</summary>
public sealed record ClientHostOptions(string Binary, string Usage, IClientPlatform Platform, string? TokenFile = null, ILogStore? LogStore = null);

/// <summary>The client binary itself, minus the operating system: one-shot commands, the single-instance control
/// channel (<see cref="InstanceChannels"/>) and its <c>idnet://</c> hand-off, service mode (<c>--config FILE|URL</c>),
/// the embedded web UI, signal handling and shutdown. Every platform client (<c>idnet-client-linux</c>,
/// <c>idnet-client-mac</c>, <c>idnet-client-win</c>) is a <see cref="IClientPlatform"/> implementation plus a
/// <c>Program.cs</c> that calls this — so the binaries cannot drift in anything but the OS layer.</summary>
public static class ClientHost
{
    // Issue #241: grace window for the route/DNS/leak-guard teardown Engine.Shutdown() runs. It must stay under
    // the Windows SCM's ~30 s stop timeout — the SCM KILLs a service whose stop runs long, and a killed process
    // is exactly the half-configured host this wait exists to prevent — while leaving room inside it for the
    // dispose + final flush + log detach and the SCM round-trip; 20 s is that balance. On expiry the shutdown
    // proceeds anyway (loudly logged): never hang, and on the service path ExecStopPost/cleanup-routing
    // (Linux) or the start-time drain retry what a wedge left behind.
    internal static readonly TimeSpan TeardownGrace = TimeSpan.FromSeconds(20);

    /// <summary>Runs the client until signalled. <paramref name="stopRequest"/> is the external stop seam
    /// (plan windows-client-real-service): the Windows service runtime cancels it on SCM STOP/PRESHUTDOWN so a
    /// session-0 process — which has no console signals — still runs the exact existing teardown.</summary>
    public static async Task<int> RunAsync(string[] args, ClientHostOptions o, CancellationToken? stopRequest = null)
    {
        // Spec #243: the global fire-and-forget fault observer at the top of the run path — every platform client and the
        // Windows service enter here, so one line covers them all. Warn rides AppLog (kept at the default level; ring +
        // stderr mirror); idempotent, so a repeated in-process start never double-subscribes.
        UnobservedTaskLogging.Install((_, message) => AppLog.Warn(message));

        // Plan silent-state-traps task 04: a bare run is the plain `start` every platform's usage text promises — the old
        // early "print Usage, exit 0" is gone, so no args fall through to CliOptions.Parse's defaults (exactly the `--web`
        // desktop path) and start the host. The one-shot commands, -h/--help and -v/--version below are unchanged and
        // reachable with any first argument; Usage is still exactly what -h/--help print.
        if (args.Length > 0)
        {
            switch (args[0])
            {
                case "cleanup-routing":
                    // Spec #319: the command is drain + guard lift — CleanupRouting() itself never touches the guard
                    // anymore (the service stop hook and the start-time drain call ONLY that half), so the guard's
                    // debris removal is this command's own second call. --keep-leak-guard skips it: the standing block
                    // belongs to a still-wanted connection, only the routing/DNS debris goes.
                    // Spec #337: the sequence itself (drain, guard lift, exit-node NAT, leftover probe) is the one shared
                    // NetworkReset.Run the web action calls too — the two surfaces cannot drift. The exit-node NAT now
                    // leaves in BOTH modes: it is crash debris, not routing state a standing desire owns.
                    var keepLeakGuard = args.Length > 1 && args[1..].Contains("--keep-leak-guard", StringComparer.Ordinal);
                    var reset = NetworkReset.Run(o.Platform, keepLeakGuard);

                    // Task 04: the teardown is best-effort — verify it actually drained what idnet owns, so an
                    // unprivileged run says so (exit 1 + the sudo hint) instead of claiming "removed.". The guard
                    // chains are markers only when this run was allowed to lift them (#319).
                    if (!reset.Ok)
                    {
                        Console.Error.WriteLine($"error: idnet routing rules are still present — the best-effort teardown was not permitted; re-run with sudo: sudo {o.Binary} cleanup-routing");
                        Console.Error.WriteLine(reset.Detail); // spec #337 F2: the drain's own message (e.g. the exception) must not vanish behind the sudo hint
                        return 1;
                    }

                    Console.WriteLine(keepLeakGuard
                        ? "full-tunnel routing rules and any system-DNS redirection left behind removed (the leak guard was kept — --keep-leak-guard)."
                        : "full-tunnel routing rules and any system-DNS redirection left behind removed.");
                    return 0;

                // ---- mesh peers (#361: the per-peer access control left with the rules) ----------------------
                // One-shot commands: `peers` reads the RUNNING instance's web API (the `access-rules` editor
                // retired with #361 — every port to every peer is open, there is no rule file left to edit).

                case "peers": return await PeersCommand.RunAsync(args, o.Binary);
                // Diagnostics (plan diagnostics-doctor-page): one-shot checklist through the running instance's POST /api/diag/run.
                case "doctor": return await DiagCommand.RunAsync(args, o.Binary);
                // Plan manage-running-client task 03: manage the RUNNING instance from the terminal — `status` echoes GET /api/state,
                // `connect [name]` / `disconnect` drive POST /api/connect|/api/disconnect (OneShotClient: the same plumbing as peers/doctor).
                case "status": return await StatusCommand.RunAsync(args, o.Binary);
                case "connect": return await ConnectCommand.RunAsync(args, o.Binary);
                case "disconnect": return await DisconnectCommand.RunAsync(args, o.Binary);
                // The one routing table (plan one-routing-table #283): edits the shared routing file — a running instance hot-reloads it; verdicts flip on the next packet.
                case "rules": return RulesCommand.Run(args, o.Binary, o.Platform.AppBlockUnsupported); // the platform's block gate travels to `add` (plan refuse-app-block-on-linux #285)

                // spec #215: install this binary as the OS service / update the installed one in place, and remove it.
                // Dispatched before the host starts: the installer must work on a machine where nothing is running, with
                // no web UI, no instance lock and no config.
                case "install-service": return await ServiceCommand.InstallAsync(o.Platform, o.Binary, args, Console.Out, Console.Error);
                case "uninstall-service": return await ServiceCommand.UninstallAsync(o.Platform, o.Binary, args, Console.Out, Console.Error);

                case "-h":
                case "--help":
                    Console.WriteLine(o.Usage);
                    return 0;
                case "-v":
                case "--version":
                    // plan manage-running-client task 06: an optional trailing --verbose adds the environment block
                    // (version, config dir, uid, cgroup v2, routing.json transport); bare -v/--version stays the one
                    // line it has always printed, byte-identical.
                    if (args.Length == 2 && args[1] == "--verbose")
                    {
                        foreach (var line in VersionInfo.CurrentRun(o.Binary))
                        {
                            Console.WriteLine(line);
                        }
                    }
                    else
                    {
                        Console.WriteLine($"{o.Binary} v{AppVersion.Current}");
                    }

                    return 0;
            }
        }

        var (opts, parseError) = CliOptions.Parse(args, o.Usage);
        if (parseError is not null || opts is null) { Console.Error.WriteLine(parseError!); return 2; }

        // plan log-levels-serilog + sqlite-storage-and-server-dashboard task 13: startup level precedence mirrors the server (task 06) —
        // explicit --log-level beats IDNET_LOG_LEVEL, both beat <config dir>/settings.json (PUT /api/logs/level persists there), which
        // beats the built-in default. A present flag/env is a HARD override for this process: a UI change survives restarts without ever
        // clobbering operator intent at the CLI. The stderr mirror shows max(info, the effective level).
        var settings = ClientSettings.OpenDefault();
        var (seedLevel, seedSource) = StartupLogLevel.Resolve(opts.LogLevelFlag, Environment.GetEnvironmentVariable(IdNetLogging.LevelEnvVar),
            settings.Get<string?>(SettingsStore.LogLevelKey, null));
        AppLog.MinimumLevel = seedLevel;
        AppLog.LevelSource = seedSource;
        if (settings.RecoveredFromCorruptFile) // surface once what Open did silently: the file was reset, forensics moved aside.
        {
            AppLog.Warn("settings.json was unreadable — moved aside to settings.json.corrupt, defaults in effect");
        }

        // ---- single instance (plan join-links) ---------------------------------------------------------------
        // The idnet:// URL-scheme handler spawns a second process, so exactly one process may own the app: the owner
        // binds its control channel (AF_UNIX socket on Unix, named pipe + mutex on Windows — InstanceChannels picks).
        // A second process that carries a URL (deep link / --config URL) hands it off over the channel and exits 0
        // (the running instance imports it — never auto-connects, it must not yank a live session); a second process
        // without a URL exits with a clear error instead of an adapter/port clash.
        // Issue #417: a self-update re-exec announces the old PID via IDNET_REEXEC_PARENT_PID — wait (bounded: the
        // old process bounds its own teardown by TeardownGrace, +10 s of slack for its dispose/flush tail) for it to
        // release the channel before we bind, or we would find a live owner and exit "already running" while the old
        // process is still tearing down, leaving no client at all. A start without the variable behaves exactly as before.
        SelfInstall.WaitForReexecParent(TeardownGrace + TimeSpan.FromSeconds(10));
        var instance = InstanceChannels.Create();
        instance.TryBind();
        if (!instance.OwnsInstance)
        {
            if (opts.ConfigPath is not null && CliOptions.IsConfigUrl(opts.ConfigPath))
            {
                try
                {
                    instance.SendUrl(opts.ConfigPath);
                    Console.WriteLine($"profile import handed to the running {o.Binary} instance (it shows up in that web ui's log)");
                    return 0;
                }
                catch (Exception ex)
                { Console.Error.WriteLine($"error: the running {o.Binary} instance did not accept the import: {ex.Message}"); return 1; }
            }
            Console.Error.WriteLine($"error: {o.Binary} is already running — one instance per machine (open its web ui, or stop it and start again)");
            return 1;
        }

        // Plan silent-state-traps task 04: a bare idnet:// deep link that reached this point means NO running instance was
        // reachable on this user's control channel — the scheme handler's click while the client is down (or while it runs
        // as another user; the desktop service installs as root and ctl.sock is per-user). Starting now would reach TUN/port
        // bind and die far from here, visually "nothing happened" — so stop honestly, before anything is opened. An explicit
        // --config run is NOT a deep link (it IS the instance): unchanged below.
        if (opts.ConfigFromDeepLink)
        {
            Console.Error.WriteLine($"error: no running client instance — start it first (an idnet:// link imports its profile into the running {o.Binary}; there is nothing to import into until one is up)");
            return 2;
        }

        // plan sqlite-storage-and-server-dashboard task 12: desktop processes persist every log line into the host-supplied SQLite
        // store (`<config dir>/idnet.db`) through an async writer (never blocks the caller). This is THE attach point — every platform
        // binary and service mode runs through here; Android's IdNetVpnService has its own buffer-only AppLog and never does. A null
        // LogStore (the host's store failed to open — clients must not die over logging storage) stays ring-only.
        if (o.LogStore is { } logStore)
        {
            AppLog.AttachStore(logStore);
        }

        AppLog.Info($"{o.Binary} v{AppVersion.Current} starting on {o.Platform.Name}");
        var app = new DesktopApp(platform: o.Platform);
        app.Settings = settings; // plan sqlite-storage-and-server-dashboard task 13: PUT /api/logs/level persists through this document.
        app.ExitNode = opts.ExitNode || Environment.GetEnvironmentVariable("IDNET_EXIT_NODE") == "1";

        WireAppSplitTunnel(app, o.Platform); // plan linux-per-app-split-tunnel: GET /api/apps + platform.apps where the OS can split by app
        WireNetworkChanges(app.Engine.ForceReconnect, o.Platform.WatchNetworkChanges); // plan #177: OS network event → debounced immediate control re-dial (Android gets this from VpnService callbacks; desktop watches reachability/route notifications)

        // Plan client-auto-update: the CLI/env autoUpdate override (CliOptions already resolved flag > env IDNET_AUTO_UPDATE);
        // null here means neither was set and ~/.config/idnet/update-settings.json decides.
        app.AutoUpdateOverride = opts.AutoUpdate;

        // Plan tcp-data-transport: --transport wins over routing.json for this run (null = the file decides at each connect).
        app.TransportOverride = opts.Transport;

        // Plan lan-direct #178: --direct wins over routing.json for this run (null = the file decides at each connect).
        app.DirectOverride = opts.Direct;

        // The running instance's side of a deep link: fetch + import only (no auto-connect), and the AppLog line is
        // visible live in the web ui's log tail over SSE.
        instance.UrlReceived += url => _ = Task.Run(async () =>
        {
            try
            {
                if (InsecureConfigFetchWarning(opts, url) is { } insecureWarn)
                {
                    AppLog.Warn(insecureWarn); // #220: one Warn per fetch the hatch lets through
                }

                var cfg = await ClientConfig.FetchAsync(url, allowInsecureHttp: opts.AllowInsecureConfigUrl);
                var profile = app.ImportConfig(cfg.ToJson());
                AppLog.Info($"deep link: imported '{profile.Name}' (a running instance only imports — press Connect in the web ui to switch)");
            }
            catch (Exception e) { AppLog.Error($"deep link: import failed: {e.Message}"); }
        });

        // Plan leak-guard-yields-this-device (#172): the OS egress block survives process death (on Windows even the
        // reboot), and before this change only the --config drain below touched it — an interactive start whose
        // unmatched-traffic target is "this device" could therefore hold a dead predecessor's block forever. Drain the
        // guard leftovers HERE — unconditionally at every start but TARGET-GATED: with "this device" any standing block
        // is debris by definition and goes; with a tunnel intent standing NOTHING is touched (the #148 posture — the
        // block is that desire's own, only Disconnect / cleanup-routing may lift it). Best-effort, never throws, runs
        // before the service connect below and before the desire restore can dial.
        app.ReconcileLeakGuardForLocalTarget();

        // ---- service mode: --config FILE|URL — bootstrap-only import + connect (plan #205) -----------------------
        // A URL (plan join-links) is the server's one-time join link — the config is fetched over HTTP (the server
        // burns the link on this fetch); a FILE path keeps the offline / old-server fallback. The import happens ONLY
        // into an EMPTY profile store: after the first boot profiles.json is authoritative — re-importing on every
        // start would resurrect a profile the user deleted (and burn a one-time join link again) on every restart,
        // self-update or reboot. Reconnect on later starts is the desired-state restore below.
        var configBootstrapped = false; // this start imported --config and requested its connect — the restore must not dial a second one
        if (opts.ConfigPath is not null || o.Platform.IsServiceProcess)
        {
            // Plan service-start-cleanup-drain (#148) under spec #319: the docs (deploy-run §cleanup-routing, leak-guard
            // debris table) promise that cleanup-routing runs on EVERY service start before connecting — routing debris
            // a killed previous run left (a stale prio-100 catch-all included) must never be connected on top of. It used
            // to key on --config, but #277 scrubs that argument after the first boot, so the service shape is what counts:
            // --config still present (first boot), the Windows SCM entry, or a Unix service parent — see IClientPlatform.IsServiceProcess.
            // The single-instance guard has already run, so whatever is here is debris, never a live interactive session's rules.
            // Every platform's CleanupRouting is best-effort by contract (never throws), so a start can never fail over the drain —
            // and it never lifts the leak guard (#319): a standing block belongs to the connect desire the restore below re-dials.
            o.Platform.ConvergeServiceArtifacts(); // #319: the installed unit/plist/service-args converge onto this binary's contract (Linux migrates legacy ExecStopPost lines) — best effort, never throws, default no-op
            o.Platform.CleanupRouting();
            AppLog.Info("service start: drained any routing leftovers a previous run left (best effort)");
        }

        if (opts.ConfigPath is not null)
        {
            if (app.HasStoredProfiles)
            {
                AppLog.Info("--config present but the profile store is not empty — bootstrap already done, profiles.json is authoritative; skipping re-import");
            }
            else
            {
                ClientConfig cfg;
                var isUrl = CliOptions.IsConfigUrl(opts.ConfigPath);
                try
                {
                    if (isUrl && InsecureConfigFetchWarning(opts, opts.ConfigPath) is { } insecureWarn)
                    {
                        AppLog.Warn(insecureWarn); // #220: one Warn per insecure fetch the hatch lets through
                    }

                    cfg = isUrl ? await ClientConfig.FetchAsync(opts.ConfigPath, allowInsecureHttp: opts.AllowInsecureConfigUrl) : ClientConfig.LoadFile(opts.ConfigPath);
                }
                catch (Exception ex) { Console.Error.WriteLine($"error: bad --config '{opts.ConfigPath}': {ex.Message}"); return 2; }

                var profile = app.ImportConfig(cfg.ToJson());

                // #277: this import consumed the one-time join token the unit/plist/service-args carried — the artifact
                // was already created root/Admin-only; now the burned argument goes as well (best effort, never fatal).
                try
                {
                    o.Platform.ScrubBootstrapArgs();
                    AppLog.Info("one-time --config bootstrap scrub attempted (best effort — silent no-op unless the artifact carries the pair)");
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"--config scrub failed ({ex.Message}) — the artifact stays root-restricted and the token is already consumed");
                }

                var err = app.RequestConnect(profile);
                if (err is not null)
                {
                    // Stay up: the web UI can fix the profile (re-import a config with a bad host or server key) and retry without restarting the service.
                    AppLog.Warn($"initial connect failed: {err} (staying up — fix it in the web ui)");
                    Console.Error.WriteLine($"initial connect failed: {err} (staying up — fix it in the web ui)");
                }

                configBootstrapped = true; // the connect was requested (whatever its later outcome) — no second dial from the restore
            }
        }

        // ---- restore the desired connection state (plan client-desired-state-reconnect) --------------------------
        // "The user WANTED to be connected with profile X" is persisted by every successful connect request and survives
        // crashes, updates, reboots and redeploys alike; an explicit disconnect (or deleting the desired profile) cleared
        // it, so an idle last state is a no-op. Service mode restores too (plan #205): the profile store is authoritative
        // there, so a standing desire is the service's reconnect mechanism — suppressed only on a first boot that just
        // dialed the freshly imported --config profile.
        app.TryRestoreConnection(configBootstrapped);

        // ---- web control plane (same pattern as the server's admin UI) -------------------------
        ClientWebServer? web = null;
        string url = "";
        // plan manage-running-client task 04: token precedence — flag > env IDNET_WEB_TOKEN (CliOptions folds both
        // into opts.WebToken) > the token file > a fresh generate. Reusing the file's token keeps every one-shot
        // command's auth and any open browser session valid across restarts instead of minting a new secret.
        var webToken = opts.WebToken;
        if (WebTokenArgvWarning(opts.WebTokenFromArgs) is { } argvWarn)
        {
            AppLog.Warn(argvWarn); // #211: one Warn per process for the token carried in argv (visible to ps/proc)
        }
        // plan manage-running-client task 06: one TUN-capability probe per start, asked before the web plane comes
        // up — a "no" with the UI serving prints one advisory line beside the banner (StartupWarnings) and the run
        // keeps going; the connect path keeps its own EPERM message. --web off: nothing would read it.
        var canGetTun = true;
        if (!opts.WebOff)
        {
            canGetTun = StartupWarnings.ProbeTunCapability();
            webToken = ResolveWebToken(opts.WebToken, ReadTokenFileContents(o.TokenFile));
            webToken ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            try
            {
                web = new ClientWebServer(new WebOptions(opts.WebHost, opts.WebPort, webToken!, app, o.Platform.WebCorsOrigins));
                web.Start();
                url = web.BaseUrl;
                // stdout honesty: this run's own secret (generated now or reused from the file, about to be
                // persisted to TokenFile below) is never printed — an operator-supplied token is their own value
                // and keeps the ready-to-open lines (pure helper FormatWebUiBanner, pinned by UnixTokenFileTests).
                foreach (var line in FormatWebUiBanner(url, webToken!, opts.WebToken is null ? o.TokenFile : null))
                {
                    Console.WriteLine(line);
                }

                // plan manage-running-client task 06: the two once-per-start lines beside the banner — the
                // capability line (the probe said no TUN here) and the exposure line (non-loopback bind). Started
                // web plane by definition, so the webRunning input is true; the token itself still never reaches
                // stdout (task 04's honesty stands).
                if (StartupWarnings.CapabilityWarningFor(canGetTun, webRunning: true) is { } capWarning)
                {
                    Console.Error.WriteLine(capWarning);
                }

                if (StartupWarnings.ExposureWarningFor(opts.WebHost) is { } exposureWarning)
                {
                    Console.Error.WriteLine(exposureWarning);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error($"web ui failed to start: {ex.Message}");
                Console.Error.WriteLine($"web ui failed to start: {ex.Message}");
            }
        }

        // plan windows-client-real-service: the service's operator has no console to read the token from — when the
        // token was auto-generated and the web ui actually came up it is persisted to the TokenFile (the installer
        // pre-creates it ACL-restricted beside the exe). --web off, a user-supplied token or a failed web start must
        // never leave the previous auto token behind, so the file is cleared instead (best effort both ways).
        if (o.TokenFile is not null)
        {
            if (TokenFileActionFor(opts.WebOff, opts.WebToken is not null, web is not null) == TokenFileAction.Write)
            {
                WriteTokenFile(o.TokenFile, url, webToken!);
            }
            else
            {
                DeleteTokenFile(o.TokenFile);
            }
        }

        // ---- run until signalled (declared early: the desktop integration closes over Shutdown) --------
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // #619 item 5: the hang watchdog — a dedicated monitor thread samples the live session's resolver query
        // counter (Engine.DnsProgressSampler; 0 while idle) and posts thread-pool latency probes. A sustained stall
        // (the counter frozen for 60 s while the pool fails its probes) is logged with its reason to the ring + log
        // store and then exits the process, so the service supervisor (procd/systemd) restarts it in ~5 s instead of
        // the starved process sitting half-open — the field evidence had procd SIGKILLing it twice. Stopped at the
        // top of Shutdown: nothing acts mid-teardown.
        var watchdog = new HangWatchdog(app.Engine.DnsProgressSampler);
        watchdog.Start();

        // plan windows-client-real-service: the external stop token and a console signal can both fire, so the
        // teardown must be idempotent — the first caller runs it, later calls (racing on different threads) are no-ops.
        var shutdownOnce = new ShutdownGuard();

        void Shutdown()
        {
            if (!shutdownOnce.TryBegin())
            {
                return;
            }

            watchdog.Stop(); // #619: the watchdog stands down for the teardown — a stall mid-shutdown is the exit's business, not a restart's
            AppLog.Info("shutting down…");
            app.Engine.Shutdown();
            // Issue #241: wait for the teardown to COMPLETE before the stats writer, the app and the log store go
            // away — the route/DNS/leak-guard removal runs inside it and its child ip/iptables/netsh processes die
            // with the exit, mid-list, leaving the host half-configured. Bounded by TeardownGrace: a teardown that
            // cannot finish is announced and the exit proceeds rather than hanging shutdown forever.
            if (!app.Engine.WaitForShutdownCompletion(TeardownGrace))
            {
                AppLog.Error($"teardown did not complete within {TeardownGrace.TotalSeconds:0}s — exiting with the route/DNS/leak-guard teardown still running (its unfinished kernel changes outlive this process; a service start routing drain or manual cleanup-routing will retry them)");
            }
            app.Stats.FinalFlush(); // the session-end flush races the async teardown; the force-write is the backstop
            app.Dispose();          // stop the routing file watcher (plan exit-node-domain-rules)
            instance.Dispose();     // stop the control listener + unlink the socket (the next start re-probes either way)
            AppLog.DetachStore(); // drain + close the store writer so every line up to here is persisted before exit.
            done.TrySetResult();
        }

        // plan windows-client-real-service: the service runtime's STOP/PRESHUTDOWN handler cancels this token, so a
        // service stop runs the EXACT existing teardown (Engine.Shutdown → stats FinalFlush → app.Dispose →
        // instance.Dispose → done). Disposed with the same lifetime discipline as the signal registrations below.
        using var stop = stopRequest?.Register(_ => Shutdown(), null);

        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; AppLog.Info("SIGINT received"); Shutdown(); });
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; AppLog.Info("SIGTERM received"); Shutdown(); });
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Shutdown(); };

        await done.Task;

        try { web?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* shutting down anyway */ }
        Console.WriteLine("stopped.");
        return 0;
    }

    /// <summary>Quiet window between a burst of OS network-change notifications and the single debounced control
    /// re-dial (plan #177): a Wi-Fi handover emits several reachability flips inside a second; one re-dial, through
    /// the freshly re-carved escape route, is what heals it.</summary>
    internal static readonly TimeSpan NetworkChangeQuietWindow = TimeSpan.FromMilliseconds(1500);

    /// <summary>Plan #177: wire the platform's network-change source to an immediate control re-dial, debounced so a
    /// handover burst re-dials once. The engine hook chain is then: dial → <c>OnBeforeControlReconnect</c> →
    /// <c>IClientPlatform.RefreshControlEscape</c> → the escape leaves via the CURRENT physical gateway. Returns the
    /// debouncer (caller keeps it alive for the process; nothing tears it down today).</summary>
    internal static NetworkChangeDebounce WireNetworkChanges(Action onChange, Action<Action> watch)
    {
        var debounce = new NetworkChangeDebounce(NetworkChangeQuietWindow, onChange);
        watch(() => debounce.Trigger());
        return debounce;
    }

    /// <summary>Plan linux-per-app-split-tunnel: an OS layer that can route by app (<see cref="IAppSplitTunnel"/>, usable right now)
    /// publishes its inventory as <see cref="DesktopApp.Apps"/> (GET /api/apps answers, <c>/api/state.platform.apps</c> turns true)
    /// and gets a fresh reader of the app groups' routes, gated on the session's role (<see cref="DesktopApp.SessionAppRoutes()"/>,
    /// plan traffic-rules-app-groups); every session start then logs the connect note (<see cref="AppGroupsConnectNote"/>).
    /// Unsupported (cgroup v1) or a platform without the capability → Apps stays null: 404 + the Routing page explains itself.
    /// Android does not come through here (its AppHost wires its own inventory and tunnel membership).</summary>
    internal static void WireAppSplitTunnel(DesktopApp app, IClientPlatform platform)
    {
        if (platform is not IAppSplitTunnel split)
        {
            return;
        }

        if (split.AppSplitUnsupported is { } reason)
        {
            AppLog.Info($"per-app tunnel selection unavailable: {reason}");
            app.AppsUnsupported = reason; // plan route-mode-selector: why the app list is unavailable (/api/state.platform.appsReason — the Routing → Apps sub-tab, plan full-tunnel-app-domain-rules)
            return;
        }

        app.Apps = split.Inventory;
        split.AppRoutesProvider = () => app.SessionAppRoutes(); // plan traffic-rules-app-groups: the groups' routes only while the live session runs full tunnel
        app.Engine.SessionStarted += _ => LogAppGroupsConnectNote(app); // right after the engine's "connect: profile …" line
    }

    /// <summary>The connect note (plan one-routing-table #283): how the ONE table's app rows route the session that just
    /// started — nothing for a session without app routes (exit node, no app rows). Runs inside the engine's connect, so it never throws.</summary>
    internal static void LogAppGroupsConnectNote(DesktopApp app)
    {
        try
        {
            if (AppGroupsConnectNote(app.SessionAppRoutes()) is { } note)
            {
                AppLog.Info(note);
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"app routes: connect note skipped ({ex.Message})");
        }
    }

    /// <summary>The connect note's text: the tunnel apps counted per gateway row's node — in row order, the first row per app
    /// winning — then the "this device" apps counted separately; null when <paramref name="routes"/> is empty.</summary>
    internal static string? AppGroupsConnectNote(AppRoutes routes)
    {
        if (routes.IsEmpty)
        {
            return null;
        }

        static string Apps(int n) => n == 1 ? "1 app" : $"{n} apps";
        var tunnel = string.Join(", ", routes.TunnelApps.Values
            .GroupBy(gateway => gateway, StringComparer.Ordinal)
            .Select(g => $"{Apps(g.Count())} via {(g.Key.Length == 0 ? "the Connection page target (no node chosen)" : $"node {g.Key}")}"));
        var local = routes.LocalApps.Count > 0 ? $"{Apps(routes.LocalApps.Count)} on this device" : "";
        return "app routes: " + string.Join(" · ", new[] { tunnel, local }.Where(part => part.Length > 0));
    }

    /// <summary>What the web-setup block must do with <see cref="ClientHostOptions.TokenFile"/> (pure + tested
    /// off-Windows — running the web plane itself is deployment-time, cf. ShutdownGuardTests): an auto-generated
    /// token on a STARTED web ui is persisted for the service's operator; --web off, a user-supplied token or a
    /// failed web start clears the file instead (this run's token is either already known to the operator or dead,
    /// and any lingering file would name a token that no longer works).</summary>
    public enum TokenFileAction { Write, Clear }

    internal static TokenFileAction TokenFileActionFor(bool webOff, bool userSuppliedToken, bool webStarted) =>
        webOff || userSuppliedToken || !webStarted ? TokenFileAction.Clear : TokenFileAction.Write;

    /// <summary>Web-token precedence at start (plan manage-running-client task 04, pure + unit-tested): the
    /// operator's token — <c>--web-token</c> or env IDNET_WEB_TOKEN, folded together by CliOptions — beats the
    /// token file, which beats generating: a null return tells the caller to mint a fresh token. Pure over the
    /// file's CONTENTS so the precedence tests never touch a filesystem.</summary>
    internal static string? ResolveWebToken(string? operatorToken, string? tokenFileContents) =>
        string.IsNullOrWhiteSpace(operatorToken) ? TokenFileToken(tokenFileContents) : operatorToken;

    /// <summary>#211: the one Warn line for a web token supplied via the <c>--web-token</c> flag (env/file supply never sees it) —
    /// pure and value-free BY CONSTRUCTION (it takes only the origin flag), so the token itself can never reach a log line.</summary>
    internal static string? WebTokenArgvWarning(bool fromArgs) =>
        fromArgs ? "--web-token: the web token passed in the command line is visible to every local process (ps, /proc) — prefer IDNET_WEB_TOKEN or the 0600 token file; the value itself is never logged." : null;

    /// <summary>#220: the one Warn line when <c>--allow-insecure-config-url</c> lets a fetch through that the transport
    /// guard would have refused — pure and token-free BY CONSTRUCTION (it reads only the url's scheme + host shape through
    /// <see cref="ClientConfig.IsInsecureConfigUrl"/>), so the join token can never ride a log line.</summary>
    internal static string? InsecureConfigFetchWarning(StartOptions opts, string url) =>
        opts.AllowInsecureConfigUrl && ClientConfig.IsInsecureConfigUrl(url)
            ? "insecure config transport: --allow-insecure-config-url let a plain http:// join link to a public address through — the device key and the server key cross this network unencrypted; an https:// url (or a LAN/mesh-overlay address) needs no override."
            : null;

    /// <summary>The ONE token-file content contract (plan manage-running-client task 04; shared with
    /// <see cref="Cli.OneShotClient"/> so reader and writer cannot drift): the token is the file's LAST non-empty
    /// line — the <c>{url}\n{token}</c> shape <see cref="WriteTokenFile"/> persists and a token-only file read
    /// identically, and the per-line trim eats Windows line endings. Every read failure is the caller's unset
    /// (null): a missing, empty or unreadable file means "no token from the file", never an error.</summary>
    internal static string? TokenFileToken(string? contents)
    {
        if (string.IsNullOrWhiteSpace(contents))
        {
            return null;
        }

        var lines = contents.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length > 0)
            {
                return line;
            }
        }

        return null;
    }

    // The read-if-absent read of TokenFile — the same best-effort contract as the writes beside it: absent,
    // unreadable or empty all read as unset (null) and fall through to generating.
    internal static string? ReadTokenFileContents(string? path)
    {
        try
        {
            if (path is null || !File.Exists(path))
            {
                return null;
            }

            var contents = File.ReadAllText(path);

            // #211 self-heal: a 0644 token file from an older build stays readable forever otherwise — ResolveWebToken
            // reuses it without rewriting. Tighten on load, best-effort: never let the chmod turn a good read into null.
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
            {
                try
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch
                {
                    // best effort — the read stands regardless
                }
            }

            return contents;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The web-ui start banner (plan manage-running-client task 04, pure so the honesty is unit-asserted
    /// without hosting the web plane): an operator-supplied token (null <paramref name="tokenFile"/>) keeps the
    /// ready-to-open lines verbatim — it is their own secret and no file was written. A token this run made its
    /// own is persisted 0600 at <paramref name="tokenFile"/> and NEVER printed: URL without token plus the file
    /// path, so journals and scrollback carry no secret.</summary>
    internal static string[] FormatWebUiBanner(string url, string token, string? tokenFile) =>
        tokenFile is null
            ? new[]
            {
                $"web ui    : {url}   token: {token}",
                $"open      : {url}/?token={token}   (SSH-tunnel in from another machine, like the server ui)",
            }
            : new[]
            {
                $"web ui    : {url}   token file: {tokenFile} (0600) — this run generated the token, so it lives there instead of on stdout",
                $"open      : {url}/?token=<token read from {tokenFile}>   (SSH-tunnel in from another machine, like the server ui)",
            };

    // plan windows-client-real-service: the persistence behind TokenFile — best-effort by contract, never fatal;
    // the success and the failure both land in the web log tail an operator can still reach in service mode.
    // #211: through the shared secret writer — the file is BORN 0600 and published atomically (the old
    // write-final-path-then-chmod order left a 0644 crash leftover that ResolveWebToken then reused forever).
    internal static void WriteTokenFile(string path, string url, string token)
    {
        try
        {
            // File.SetUnixFileMode is NOT a Windows no-op (the net10.0 File.Windows.cs throws PlatformNotSupportedException,
            // verified against dotnet/runtime release/10.0) — WriteSecretFile's !IsWindows guard keeps Unix/Android on the
            // 0600 creation mode, and #277 re-restricts the Windows file right after the publish: the tmp+rename lands with
            // the parent directory's inherited ACL, so without this the live web token is BUILTIN\Users-readable again.
            ServiceFiles.EnsureDirectory(Path.GetDirectoryName(path)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); // #211: the state dir is 0700, never umask mode
            ServiceFiles.WriteSecretFile(path, $"{url}\n{token}");
            WindowsSecretAcl.Apply(path); // best-effort (Warn, never lose the token) — no-op true off Windows

            AppLog.Info($"web token persisted to {path}");
        }
        catch (Exception ex) { AppLog.Warn($"web token file not written ({path}): {ex.Message}"); }
    }

    internal static void DeleteTokenFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            File.Delete(path);
            AppLog.Info($"stale web token file removed ({path})");
        }
        catch (Exception ex) { AppLog.Warn($"stale web token file not removed ({path}): {ex.Message}"); }
    }
}
