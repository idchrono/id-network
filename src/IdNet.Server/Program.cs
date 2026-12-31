using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using IdNet.Core.Coordination;
using IdNet.Core.Install;
using IdNet.Core.Logging;
using IdNet.Core.Protocol;
using IdNet.Core.Settings;
using IdNet.Server.Backup;
using IdNet.Server.Logging;
using IdNet.Server.Net;
using IdNet.Core;

// idnet-server — the coordination + relay server (Linux, VPS). Clients are managed ONLY through the embedded web
// UI (plan SPLIT): "Add device" mints a per-client node keypair (the device's identity), stores the record in
// clients.json and hands the operator the one-time client config (node key + the server's public key). The client
// binaries are separate: `idnet-client-linux` (src/IdNet.Client.Linux — the Linux client, also a headless service)
// and Android (src/IdNet.Client.Droid).

const string Usage = """
    idnet-server — self-hosted Home Lab Network, server side (Linux)

      idnet-server [--tcp PORT] [--udp PORT]
                    [--data DIR] [--log-level LEVEL] [--web-port [PORT]] [--web-totp-reset]

        --tcp PORT             control TCP port (env IDNET_TCP_PORT, default 7443)
        --udp PORT             data UDP port (env IDNET_UDP_PORT, default 7443)
        --data DIR             data directory holding networks.json, clients.json + server-key.json (env IDNET_DATA_DIR, default ./data)
        --web-port [PORT]      embedded admin UI (default port 8787). Binds 127.0.0.1 — admin access from outside
                               normally goes through ssh -L. The admin code is shown MASKED in every log line (first 4 chars + …) — a
                               generated code is never printed: it is persisted 0600 to <data>/web-token, which an operator code
                               from env IDNET_WEB_TOKEN overrides (that one is never written to disk); rotate it when going public
                               (see the web-admin guide). Clients are added/revoked here.
        --web-totp-reset       recovery for a lost authenticator (plan server-web-2fa-totp): before anything starts, disables two-factor
                               authentication and erases the TOTP secret stored in <data>/security.json, logs one line, then serves
                               normally — web access falls back to the token alone until 2FA is enrolled again. No backup codes exist.
        --log-level LEVEL      minimum level kept in <data>/logs + the web ui log: debug|info|warn|error (env IDNET_LOG_LEVEL;
                               the flag wins; default warn). stdout (journald) always gets info and above only.

        Service installs and manual runs are env-driven too: IDNET_TCP_PORT, IDNET_UDP_PORT (7443), IDNET_DATA_DIR,
        IDNET_WEB (0/1), IDNET_WEB_PORT (8787), IDNET_WEB_TOKEN (the admin code override — env only, argv never),
        IDNET_BACKUP_PASSPHRASE (the opt-in backup-encryption passphrase — env only, argv never, never logged; the
        web ui's Backups-card create field is the other channel, and a request's field wins when both are supplied),
        IDNET_WEB_TRUST_PROXY (comma-separated IP/CIDR list: run behind a reverse proxy (e.g. Nginx Proxy Manager)? Its
        X-Forwarded-For / X-Forwarded-Proto headers are trusted ONLY when the request's TCP peer matches this list —
        login lockout and join-link URLs then key on the REAL client address; headers from peers outside the list are
        ignored entirely; unset ⇒ forwarded headers are never trusted), IDNET_PUBLIC_IP (pin the WAN address stamped
        into new client configs + join links; auto-detection runs regardless, a pin always wins), IDNET_LOG_LEVEL.

        Clients and this server update from GitHub Releases (the official update feed); the server hosts no client
        downloads. The retired --public-url URL flag and the IDNET_DL, IDNET_DL_DIR, IDNET_PUBLIC_URL and IDNET_DL_PORT
        env vars are accepted and ignored with one warning each, so an older unit keeps starting. The web ui's Server
        updates card (Maintenance) checks the feed for this server's own build and installs it when the service runs
        as root under systemd (the install-service default).

        The server always joins its own mesh as its own node (device `server`) — a full mesh node with its own
        TUN and the overlay host of the web ui. It is the mesh's built-in internet exit, always on: the gateway claim
        is advertised on every registration and this host forwards + MASQUERADEs the mesh's internet traffic, but the
        role is only effective after the operator approves the `server` device as a gateway in the web ui (Devices).
        Forwarding persistence (net.ipv4.ip_forward=1) is written by `install-service` and removed by
        `uninstall-service`. No flag changes this.
    """;

// This is the SERVER binary: with no arguments it just serves (service installs may be env-driven instead). The bare flags
// form below is the only invocation. -h/--help and -v/--version are the other entries.
if (args.Length == 0)
{
    return Serve(args);
}

switch (args[0])
{
    case "--tcp":
    case "--udp":
    case "--data":
    case "--web-port":
    case "--public-url":
    case "--web-totp-reset":
    case "--log-level": return Serve(args);
    case "install-service": return IdNet.Server.Install.ServerInstallService.RunInstall(args, Console.In, Console.Out, Console.Error);
    case "restore": return IdNet.Server.Install.RestoreCommand.Run(args, Console.Out, Console.Error);
    case "uninstall-service": return IdNet.Server.Install.ServerInstallService.RunUninstall(args, Console.Out, Console.Error);
    case "-h":
    case "--help": Console.WriteLine(Usage); return 0;
    case "-v":
    case "--version": Console.WriteLine($"idnet-server v{AppVersion.Current}"); return 0;
    default:
        if (args[0].StartsWith('-') && args[0].Length > 1) { Console.Error.WriteLine($"unknown option '{args[0]}'\n"); Console.Error.WriteLine(Usage); return 2; }
        Console.Error.WriteLine($"unknown command '{args[0]}' (clients are added through the web ui, not the CLI)\n");
        Console.Error.WriteLine(Usage); return 2;
}

// ---- serve -------------------------------------------------------------------------
int Serve(string[] a)
{
    // The process clock behind /api/auth/status's uptimeSeconds (#437): starts the moment serving begins, so the field
    // counts from THIS server's start — Environment.TickCount64 counts from the host's boot, which survives restarts and
    // showed days of host uptime after a systemctl restart. Handed to the web host below (WebOptions.Uptime).
    var processClock = System.Diagnostics.Stopwatch.StartNew();

    // Removed built-in TLS deploy pins (spec #252): the subsystem is gone, so a unit or script still passing them must not
    // boot silently without TLS. Reject the flag wherever it appears in this invocation — the generic unknown-option arm
    // above only inspects args[0], while a unit's ExecStart carries the pin after --tcp/--udp/--data/--web-port (the
    // exposure guide's removal note promises exactly this exit 2 for a unit still passing them).
    foreach (var arg in a)
    {
        if (arg is "--tls-domain" or "--tls-email" or "--tls-ca-staging")
        {
            Console.Error.WriteLine($"unknown option '{arg}'\n");
            Console.Error.WriteLine(Usage);
            return 2;
        }
    }

    // Spec #461: a crashed self-update leaves <binary>.new beside the binary — deleted first thing, as the clients do.
    IdNet.Core.Updates.SelfReplace.CleanupLeftovers(Environment.ProcessPath);

    // Log level (plan log-levels-serilog): --log-level beats IDNET_LOG_LEVEL, default warn (spec #236); gates <data>/logs + the ring (web ui), never
    // the stdout mirror (constant info minimum). Resolved first so a typo fails before anything starts — exit 2 with usage, like other bad options.
    var logLevelFlag = GetVal(a, "--log-level");
    if (HasFlag(a, "--log-level") && logLevelFlag is null) { Console.Error.WriteLine($"error: --log-level needs {IdNetLogging.LevelTokens}\n" + Usage); return 2; }
    var (logLevel, logLevelError) = IdNetLogging.ResolveLevel(logLevelFlag, Environment.GetEnvironmentVariable(IdNetLogging.LevelEnvVar));
    if (logLevelError is not null) { Console.Error.WriteLine(logLevelError + "\n" + Usage); return 2; }
    ServerLog.MinimumLevel = logLevel;

    // Spec #243: the global fire-and-forget fault observer, wired like the CoordinationServer's `log:` channel below — Warn
    // lands in journald, the ring and the store. Without it an unobserved task fault vanishes silently; idempotent, so an
    // in-process listener restart never double-subscribes.
    UnobservedTaskLogging.Install(ServerLog.Log);

    // --web-port [PORT] wins; else the env var IDNET_WEB=1 enables it (port from IDNET_WEB_PORT, default 8787).
    int? webPort = GetPortFlag(a, "--web-port");
    if (webPort is null && IsTruthyEnv("IDNET_WEB"))
    {
        webPort = EnvInt("IDNET_WEB_PORT", IdNet.Server.ServerCli.DefaultWebPort);
    }

    // Flags win; service installs and manual runs can set IDNET_* env vars instead.
    int tcp = GetInt(a, "--tcp", EnvInt("IDNET_TCP_PORT", 7443));
    int udp = GetInt(a, "--udp", EnvInt("IDNET_UDP_PORT", 7443));
    // Data directory: networks.json + clients.json live here (plan SPLIT). --data / IDNET_DATA_DIR, default ./data.
    var dataDir = GetVal(a, "--data") ?? Environment.GetEnvironmentVariable("IDNET_DATA_DIR") ?? "./data";
    // #211: the data dir holds the admin token, the node key and the credential backups — created and kept 0700, not umask mode.
    try { ServiceFiles.EnsureDirectory(dataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    catch (Exception ex) { Console.Error.WriteLine($"cannot create data directory '{dataDir}': {ex.Message}\n"); return 2; }

    // Persisted settings + startup level precedence (plan sqlite-storage-and-server-dashboard task 06): <data>/settings.json carries the
    // realtime log level written by PUT /api/logs/level. An explicit --log-level/IDNET_LOG_LEVEL is a HARD override for this process —
    // settings only seed when neither was given — so a UI change survives restarts without ever clobbering operator intent at the CLI.
    // Seeded HERE, before ServerLog.Initialize and before anything logs through it.
    var settings = SettingsStore.Open(Path.Combine(dataDir, "settings.json"));
    var (seedLevel, seedSource) = StartupLogLevel.Resolve(logLevelFlag, Environment.GetEnvironmentVariable(IdNetLogging.LevelEnvVar),
        settings.Get<string?>(SettingsStore.LogLevelKey, null));
    ServerLog.MinimumLevel = seedLevel;
    ServerLog.LevelSource = seedSource;

    // Admin bind address (spec #236 task 02): settings.json webHost decides — the --web-host flag / IDNET_WEB_HOST env are
    // gone, the Web UI bind card (GET/PUT /api/settings/bind) writes the key; a Kestrel listener cannot rebind, so PUT
    // reports restartRequired and only this read moves the socket. Default loopback — the safe posture (outside access
    // goes through ssh -L); a garbage setting reads as UNSET (warned once the log sink is up), never a brick. The Warn
    // shape below and the mesh listener speak "any configured address" already.
    var webBind = IPAddress.Loopback;
    var webBindSettingBad = false;
    if (settings.Get<string?>(SettingsStore.WebHostKey, null) is { Length: > 0 } webBindRaw && webBindRaw.Trim().Length > 0)
    {
        if (IPAddress.TryParse(webBindRaw.Trim(), out var bindIp))
        {
            webBind = bindIp;
        }
        else
        {
            webBindSettingBad = true;
        }
    }

    // File logging (plan file-logging-incident-analysis task 03): one shared sink under <data>/logs + the live ring every ServerLog
    // call feeds. Initialized HERE, before anything logs through it — the CLI/error paths above stay raw stdout/stderr: they run with
    // no usable data dir and their output IS the product (--help/--version, usage echoes).
    ServerLog.Initialize(dataDir);

    if (settings.RecoveredFromCorruptFile) // surface once what Open did silently: the file was reset, forensics moved aside (plan task 03 contract).
    {
        ServerLog.Warn($"settings.json was unreadable — moved aside to settings.json.corrupt, defaults in effect");
    }

    // Spec #461: the server no longer hosts client downloads. Every retired input is accepted and ignored with ONE Warn naming
    // it (the IDNET_DL_PORT precedent) — an existing unit that still carries them must keep starting, never crash-loop — and
    // the retired settings.json keys are forgotten, so the next save drops them.
    foreach (var legacy in LegacyDownloadsInputs(a))
    {
        ServerLog.Warn($"{legacy} is ignored: the server no longer hosts client downloads — clients update from GitHub Releases (remove it from the unit, or re-run install-service --force)");
    }

    foreach (var retiredKey in SettingsStore.RetiredServerKeys)
    {
        settings.Forget(retiredKey);
    }

    if (webBindSettingBad) // a hand-edited webHost typo must not silently widen OR narrow the bind — say what actually got bound
    {
        ServerLog.Warn("settings.json: webHost is not an IP literal — ignored, the admin UI binds 127.0.0.1 until PUT /api/settings/bind fixes it");
    }

    // Built-in admin TLS (spec #640): the tls.enabled / tls.certPath / tls.keyPath settings — restart-applied like
    // webHost, written by the Access page's TLS card. Resolved HERE, before anything serves: with the setting on the
    // operator's PEM pair is loaded and validated (exists, parses, unexpired — TlsSettings.Load), and a bad pair
    // FAILS CLOSED with one Error naming the class (the security.json pattern), never a silent plain-http fallback —
    // systemd then restart-loops until the operator fixes the pair on the host and restarts. The web ui off ⇒ TLS has
    // nothing to serve: one Warn, ignored (the IDNET_WEB_TRUST_PROXY posture). The loaded certificate and the resolved
    // paths ride into WebOptions.Tls below — the paths ride even while the setting is off, so the card reports them.
    var tlsEnabled = settings.Get(SettingsStore.TlsEnabledKey, false);
    var (tlsCertPath, tlsKeyPath) = IdNet.Server.Web.TlsSettings.ResolvePaths(settings, dataDir);
    System.Security.Cryptography.X509Certificates.X509Certificate2? tlsCert = null;
    if (tlsEnabled)
    {
        if (webPort is null)
        {
            ServerLog.Warn("settings.json: tls.enabled is on but the web ui is off (start it with --web-port [PORT] / IDNET_WEB) — TLS has nothing to serve; ignored this run");
        }
        else
        {
            var loaded = IdNet.Server.Web.TlsSettings.Load(tlsCertPath, tlsKeyPath, out var tlsFailure);
            if (tlsFailure is not null)
            {
                ServerLog.Error(tlsFailure.Message); // the one Error naming the failure class + the recovery
                ServerLog.Shutdown(); // flush whatever warned before the fatal config error, then exit
                return 1; // fail closed — the admin ui never falls back to plain http
            }

            tlsCert = loaded;
        }
    }

    var clientsPath = Path.Combine(dataDir, "clients.json");

    // Recovery flag (plan server-web-2fa-totp task 04): erase the stored 2FA state BEFORE the SecurityService below reads
    // security.json, so this very boot comes up token-only; then continue normal startup untouched. Host access IS the
    // recovery path — there are deliberately no backup codes.
    if (HasFlag(a, "--web-totp-reset"))
    {
        if (IdNet.Server.SecurityService.ResetTotpState(Path.Combine(dataDir, "security.json")))
        {
            ServerLog.Info("TOTP disabled and secret erased by --web-totp-reset");
        }
        else
        {
            ServerLog.Warn("--web-totp-reset: no security.json here — two-factor authentication was not configured in this data directory");
        }
    }

    // Web-admin 2FA state (plan server-web-2fa-totp): enabled flag + TOTP secret persisted in <data>/security.json; sessions
    // and per-source login lockout are RAM-only by design. Always constructed — the web gate consults Enabled per request,
    // and with no security.json the service simply starts disabled (today's behavior).
    var security = new IdNet.Server.SecurityService(Path.Combine(dataDir, "security.json"), log: ServerLog.Log);

    // Hosted network: the store is always present; without an existing file the default network's row (id / name /
    // subnet) appears at first boot; the store always lives at <data>/networks.json (the --networks flag is gone, spec #236). The server hosts exactly one network.
    NetworkStore store;
    HostedNetwork network;
    try
    {
        var networksPath = Path.Combine(dataDir, "networks.json"); // spec #236: the --networks flag is gone — the store always lives in <data>
        store = new NetworkStore(networksPath);
        network = store.Snapshot();
    }
    catch (Exception ex) { ServerLog.Shutdown(); Console.Error.WriteLine($"networks store: {ex.Message}\n" + Usage); return 2; } // flush whatever warned before the fatal config error, then keep the raw usage echo on stderr.

    // Server static key (plan per-client-keys #17): the Noise IK responder key whose public half every client config
    // carries. Minted once into <data>/server-key.json (0600, part of every backup), loaded on later boots; a corrupt
    // file is fatal — re-minting would silently invalidate every issued config.
    IdNet.Core.Crypto.KeyPair serverKey;
    bool serverKeyMinted;
    try { serverKey = ServerKeyStore.LoadOrMint(Path.Combine(dataDir, ServerKeyStore.FileName), out serverKeyMinted); }
    catch (Exception ex) { ServerLog.Shutdown(); Console.Error.WriteLine($"server key: {ex.Message}"); return 2; }

    // Configured clients (plan SPLIT T1/T6, revised): created ONLY through the web UI. A client's identity is its
    // node key (a server-generated X25519 pair), proven by the Noise IK session handshake against the server's static key,
    // whose public half (serverPubHex) is stamped into every generated config.
    var clients = new ClientStore(clientsPath, serverKey.Public, tcp, udp);

    // Handshake replay floor (spec #637): the per-node TAI64N replay table persists to <data>/replay-floor.json
    // (0600, atomic), loaded HERE — before the control port accepts — and flushed on a 30 s throttle plus at clean
    // shutdown, so a restart no longer reopens the replay window. Self-heal: a corrupt or unreadable file is
    // quarantined to .corrupt and Warned once (the coordination server says so through its log channel), never fatal.
    var replayFloor = ReplayFloorStore.Open(Path.Combine(dataDir, ReplayFloorStore.FileName));

    // In-server backups (plan container-deploy): the server snapshots its own data directory on a schedule —
    // a tar.gz of the whole dir (the server static key + all client records). The web UI (when up) is the
    // management surface; the same binary serves the plain deploy, so the feature is always constructed.
    var backups = new BackupService(dataDir, log: ServerLog.Log); // leveled [backup] lines: created Info, failed run Error, skipped scheduled run Warn.


    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    // SIGTERM (#438) — what `kill <pid>`, `systemctl kill` and container runtimes send — takes the SAME orderly path as
    // Ctrl+C: with the web UI up, each Kestrel host's ConsoleLifetime used to swallow SIGTERM (StopApplication that nobody
    // observes), so the process ran on until the supervisor SIGKILLed it and the finally below never ran (no clean PeerLeft,
    // no exit-NAT teardown, no final flush/drain). PosixSignalRegistration is the client's cross-platform pattern
    // (ClientHost) — registration is supported on Windows too (console control events), no OS guard; SIGINT/SIGQUIT stay
    // on CancelKeyPress. ctx.Cancel keeps the runtime's default termination away so the wait below wakes on the cts instead.
    using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; ServerLog.Info("SIGTERM received — shutting down"); cts.Cancel(); });

    IdNet.Server.Web.WebServer? web = null;

    // Every diag channel below is wired to ServerLog.Debug unconditionally; --log-level / IDNET_LOG_LEVEL decides whether
    // those lines are kept.
    // The server's own WAN address (plan auto-server-address): boot pin precedence env IDNET_PUBLIC_IP > settings.json
    // publicIpPin (the Web UI card's saved value, spec #236 task 02 — a garbage setting reads as UNSET, never a brick) >
    // nothing; then http echo; null = the request's Host header (the pre-feature fallback, warned about in the ui and by
    // one startup Warn after the first refresh pass — client traffic is never a source, #315). A runtime PUT can even
    // replace an ENV pin for this process (PublicAddress.SetPin) — the env only re-seeds at the next boot; a malformed
    // env pin stays the pre-#236 hard error (exit 2, Create throws).
    var publicIpPin = Environment.GetEnvironmentVariable("IDNET_PUBLIC_IP");
    if (publicIpPin is null && settings.Get<string?>(SettingsStore.PublicIpPinKey, null) is { Length: > 0 } publicIpSetting
        && IPAddress.TryParse(publicIpSetting.Trim(), out var publicIpSettingIp)
        && publicIpSettingIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
    {
        publicIpPin = publicIpSettingIp.ToString();
    }

    PublicAddress publicAddress;
    try { publicAddress = PublicAddress.Create(publicIpPin, diag: ServerLog.Debug); }
    catch (ArgumentException ex) { ServerLog.Shutdown(); Console.Error.WriteLine(ex.Message + "\n" + Usage); return 2; } // flush anything queued, then keep the raw usage echo on stderr — argument-validation surface next to --help.
    publicAddress.Changed += () => ServerLog.Info($"[net] server ip: {publicAddress.Current} (source: {publicAddress.Source}) — stamped into new client configs and join links");
    publicAddress.StartRefreshLoop(cts.Token, warn: ServerLog.Warn);

    // Directory rule (spec #315): the backup dir may not be the data dir or a parent of it. The API refuses new violations; one
    // already persisted only warns here — boot never fails over a settings mistake (a backup run then fails with a 409 / logged error instead).
    try
    {
        if (IdNet.Server.Maintenance.DirectoryOverlap.Describe(dataDir, backups.EffectiveDirectoryPath) is { } overlap)
        {
            ServerLog.Warn($"[config] directory overlap: {overlap}");
        }
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
    {
        ServerLog.Warn($"[config] directory overlap check skipped: {ex.Message}"); // an unnameable path — never a boot failure
    }

    // The server's own self-update (spec #461): checks the official feed for this server's artifact and, on the admin's press,
    // replaces the binary and shuts down in order — systemd's Restart=always starts the new one. Built with the web host (the
    // Server updates card is its only trigger surface besides the periodic check).
    IdNet.Server.Updates.ServerUpdateService? serverUpdate = webPort is not null
        ? new IdNet.Server.Updates.ServerUpdateService(dataDir, log: ServerLog.Log) { RequestShutdown = () => cts.Cancel() }
        : null;

    // Per-client identity (plan SPLIT T2, revised): the server admits web-UI clients by their record — not revoked,
    // pubkey matches the static key the session handshake proved; each client gets its own session keys. Revoking one
    // evicts its live session (R7); its next handshake is dropped silently.
    IdNet.Server.EmbeddedServerNode? serverNode = null; // assigned by the launch below

    // Traffic rollup (plan sqlite-storage-and-server-dashboard task 07): a per-node byte ledger tapped from both relay
    // paths, flushed monthly by TrafficPersister into <data>/idnet.db — the SAME file ServerLog opened (own store
    // instance; disjoint tables, WAL + busy timeout arbitrate). A store that cannot open must never take coordination
    // down: warn and run with the tap disabled (traffic: null ⇒ zero added per-frame work).
    IdNet.Storage.MetricsStore? metrics = null;
    try { metrics = new IdNet.Storage.MetricsStore(Path.Combine(dataDir, "idnet.db")); }
    catch (Exception ex) { ServerLog.Warn($"[traffic] monthly traffic store unavailable — per-device accounting disabled this run: {ex.Message}"); }
    var trafficLedger = metrics is null ? null : new TrafficLedger();
    IdNet.Server.Metrics.TrafficPersister? trafficPersister = null;

    // Host vitals sampling (plan sqlite-storage-and-server-dashboard task 08): CPU/RAM/disk sampled every 60 s into
    // <data>/idnet.db (own host_samples table + store instance; coexists with logs and traffic via WAL/busy timeout),
    // pruned to a rolling 7 days for the Dashboard's history chart. Same degradation posture as above: an unopenable
    // store warns once and runs without host metrics — coordination never depends on it.
    IdNet.Storage.HostSampleStore? hostSamples = null;
    try { hostSamples = new IdNet.Storage.HostSampleStore(Path.Combine(dataDir, "idnet.db")); }
    catch (Exception ex) { ServerLog.Warn($"[metrics] host sample store unavailable — host vitals disabled this run: {ex.Message}"); }
    IdNet.Server.Metrics.HostMetricsReporter? hostMetrics = null;

    var server = new CoordinationServer(network, serverKey, tcp, udp,
        diag: ServerLog.Debug, // per-connection + UDP counter diagnostics — always on at the debug level (--log-level decides whether it is kept); lifecycle/fault lines ride the leveled channel below (incident 2026-10-20)
        clientLookup: clients.FindByNodeId,
        persistAssignedIp: clients.SetAssignedIp,
        assignedIps: clients.GetAssignedIps(),
        traffic: trafficLedger, // task 07 additive tap (null-safe in the loops when the store failed to open)
                                // #213: the admission budget in front of the coordination ports — unconditional since spec #236 (production defaults).
        replayFloor: replayFloor, // #637: the persisted replay floor — a restart no longer reopens the replay window
        log: (level, message) => // always-on connection lifecycle + fault lines; ServerLog mirrors to journal AND the daily file like every other line
            {
                switch (level)
                {
                    case LogLevel.Debug: ServerLog.Debug(message); break;
                    case LogLevel.Info: ServerLog.Info(message); break;
                    case LogLevel.Warn: ServerLog.Warn(message); break;
                    default: ServerLog.Error(message); break; // any future level maps loudly rather than silently
                }
            });
    server.PresenceChanged += p =>
    {
        ServerLog.Info(p.Joined ? $"[mesh] + {Lbl(p)} joined  ({p.OverlayIp}){(string.IsNullOrEmpty(p.Version) ? "" : $" v{p.Version}")}" : $"[mesh] - {Lbl(p)} left");
    };
    server.RegistrationRefused += r => ServerLog.Warn( // refusals are security-relevant events, not Info noise — task 04 filters them with level>=warn.
        $"[mesh] ! refused from {r.RemoteAddress} node={Short(r.NodeIdHex)} host='{Name(r.Hostname, r.NodeIdHex)}' net='{r.NetworkId}': {r.Reason}");

    clients.ClientRevoked += e =>
    {
        server.EvictMember(e.NodeIdHex); // drop the live session (R7); the next (re)register is refused as revoked
        ServerLog.Warn($"[mesh] ! client {e.ClientId} ({e.NodeIdHex[..Math.Min(8, e.NodeIdHex.Length)]}) revoked — live session evicted"); // same security-event treatment as refusals.
    };

    clients.ClientGatewayApprovalChanged += e => server.UpdateGatewayApproval(e.NodeIdHex, e.Approved); // plan server-admission-hardening #213: the live directory entry flips with the record approval (an offline member picks it up at its next registration)

    try
    {
        server.Start();
        ServerLog.Info($"idnet-server v{AppVersion.Current} listening  control(tcp)=:{server.TcpPort}  data(udp)=:{server.UdpPort}");
        ServerLog.Info($"network    : '{network.Id}' — {network.Name}  subnet={network.Subnet}");

        ServerLog.Info($"data dir   : {Path.GetFullPath(dataDir)}  (networks.json, clients.json — both are managed in the web ui)");
        ServerLog.Info($"server key : {Convert.ToHexString(serverKey.Public).ToLowerInvariant()}   ({(serverKeyMinted ? "minted now" : "loaded")} — {ServerKeyStore.FileName}; public half of the session handshake's server static key)");
        ServerLog.Info($"server ip  : {(publicAddress.Current ?? "(not detected — new configs fall back to the request host; pin with IDNET_PUBLIC_IP)")}   (source: {publicAddress.Source})");
        ServerLog.Info("server node : embedded, always on — this server joins as 'server' (mesh address of the web ui); gateway claim active — approve it in Devices to make it the mesh exit");
        ServerLog.Info("sessions   : every client, its own embedded node included, runs a Noise IK handshake; control, UDP and data-link are sealed under its own session keys");

        // The server's own embedded mesh node (plan server-embedded-exit-node step 2.2): ALWAYS on, no flag or env gate —
        // (plan single-server-mesh-identity) its overlay IP hosts the web UI's mesh listener, and it is the mesh's
        // built-in internet exit: the gateway claim is always advertised and its NAT is installed for the process lifetime
        // (spec #334), effective only once the operator approves the `server` device record (#213).
        // Lifecycle lines always visible ([server-node] bootstrap +
        // up/unavailable), MeshNode's diag at the debug level. NEVER fatal: a failed launch logs its disabled state and
        // coordination keeps running (graceful-degradation AC).
        serverNode = IdNet.Server.EmbeddedServerNode.Launch(clients, dataDir, serverKey.Public, server.TcpPort, server.UdpPort,
            log: ServerLog.Log, // leveled lifecycle lines ([server-node] up/on IP Info, degradations Warn; identity bootstrap at Debug)
            nodeDiag: ServerLog.Debug); // MeshNode's own event diag — debug, like every other diag sink

        // Backups (plan container-deploy): start the schedule loop under the main CTS and echo the persisted
        // settings — the web ui (when up) edits them; the loop re-reads the config every pass.
        _ = Task.Run(() => backups.RunAsync(cts.Token), cts.Token);
        var bcfg = backups.Config;

        // Traffic rollup loop (plan sqlite-storage-and-server-dashboard task 07): same-host cadence as StatsLoopAsync
        // (60 s). Skipped cleanly when the store failed to open above. The final flush rides both the CTS cancellation
        // inside RunAsync and the Dispose in this file's finally-block.
        if (trafficLedger is not null && metrics is not null)
        {
            trafficPersister = new IdNet.Server.Metrics.TrafficPersister(trafficLedger, metrics, warn: ServerLog.Warn);
            trafficPersister.Start(cts.Token);
        }

        // Host vitals loop (task 08): same 60 s cadence, own small loop class (see its summary for why not folded into
        // TrafficPersister). Skipped cleanly when the store failed to open above; stops with the lifetime token — point
        // samples need no final flush, so there is nothing to dispose.
        if (hostSamples is not null)
        {
            hostMetrics = new IdNet.Server.Metrics.HostMetricsReporter(dataDir, hostSamples, warn: ServerLog.Warn);
            hostMetrics.Start(cts.Token);
        }

        ServerLog.Info(bcfg.Enabled
            ? $"backups  : every {bcfg.IntervalHours} h, keep {bcfg.Keep} → {backups.EffectiveDirectoryPath}  (a full credential dump — managed in the web ui)" // #412: the side-effect-free path — the banner never creates a configured backup dir
            : $"backups  : off   (managed in the web ui)");

        // --web-port [PORT] / IDNET_WEB were resolved at the top of Serve.

        // Forwarded-headers trust (env-only IDNET_WEB_TRUST_PROXY, plan admin-public-exposure-hardening task 04; the LIVE
        // list moved to settings.json + the Web UI card by spec #236 task 02): the env value is the HARD boot override and
        // a malformed entry still fails startup loud (exit 2 + usage, the flag's old posture). Without it, the persisted
        // trustProxy[] seeds the snapshot — a garbage setting only warns, startup never dies over a settings typo. The
        // ProxyTrustState snapshot is read per request on BOTH Kestrel hosts, so PUT /api/settings/trust-proxy keys the
        // NEXT request on the new list; while the env overrides it, the PUT only persists (GET says source:"env").
        // No web host ⇒ no state ⇒ no middleware anywhere — byte-for-byte the pre-feature behavior.
        var trustEntries = TrustProxyArg.Entries(Environment.GetEnvironmentVariable(TrustProxyArg.EnvVar));
        var envPinned = trustEntries is not null;
        IdNet.Server.Web.ProxyTrust? bootTrust = null;
        if (envPinned)
        {
            try { bootTrust = IdNet.Server.Web.ProxyTrust.Parse(trustEntries!); }
            catch (FormatException ex) { ServerLog.Shutdown(); Console.Error.WriteLine(ex.Message + "\n" + Usage); return 2; } // flush the file log, then keep the raw usage echo on stderr — argument-validation surface next to --help
            if (webPort is null)
            {
                ServerLog.Warn($"{TrustProxyArg.EnvVar}: ignored — the web ui is off (start it with --web-port [PORT]); without a web host there is nothing to front, and forwarded headers stay untrusted");
            }
        }
        else if (settings.Get<string[]?>(SettingsStore.TrustProxyKey, null) is { Length: > 0 } trustSetting)
        {
            try { bootTrust = IdNet.Server.Web.ProxyTrust.Parse(trustSetting); }
            catch (FormatException ex) { ServerLog.Warn($"settings.json: trustProxy ignored — {ex.Message}"); }
        }

        var trustState = webPort is not null ? new IdNet.Server.Web.ProxyTrustState(bootTrust) : null;

        // A join-link replacement (#197) rotates a connected device's identity: the superseded identity's live session is
        // evicted and node-id-keyed state follows the new identity. Same synchronous, outside-the-lock event contract as
        // ClientRevoked; the subscription sits after the node launch because the event only fires on an admin action.
        IdNet.Server.ClientIdentityRotation.Wire(clients, id => server.EvictMember(id), ServerLog.Warn);

        // Web control plane: static UI + REST + SSE over the registry contracts. The bind address comes from the
        // webHost setting saved by the server-access card (#236), defaulting to 127.0.0.1 (safe: admin access from
        // outside normally goes through ssh -L) — a non-loopback bind earns a startup Warn. The server node's overlay
        // listener is separate.
        // The server itself is the live INetworkRegistry; the admin side is the data-dir clients.json store — clients
        // are added and revoked ONLY here (plan SPLIT).
        if (webPort is int wp)
        {
            try
            {
                // Admin access is loopback by default; the Warn below spells out that the UI still speaks plain HTTP
                // when the saved webHost binds beyond loopback AND the built-in TLS is off (the server-access card,
                // #236; spec #640 — with TLS serving https the same widened bind gets an Info line instead).
                // Token resolution (spec #236): env IDNET_WEB_TOKEN > the 0600 <data>/web-token file > generated.
                // argv is never a token source (#211 stays closed — the --web-token flag is gone).
                // Weak-code warning (plan admin-public-exposure-hardening task 01): only an OPERATOR-supplied code is judged — the
                // generated 128-bit hex below can never trip it, and neither can the server's own persisted file. One leveled Warn
                // at startup, non-fatal (hard-failing would break existing units' restarts). The message carries the LENGTH only;
                // the code itself never reaches a log line.
                var envToken = Environment.GetEnvironmentVariable("IDNET_WEB_TOKEN");
                var tokenFromEnv = !string.IsNullOrWhiteSpace(envToken);
                var suppliedToken = tokenFromEnv ? envToken!.Trim() : null;
                if (suppliedToken is null)
                {
                    try
                    {
                        var tokenFile = Path.Combine(dataDir, "web-token");
                        if (File.Exists(tokenFile))
                        {
                            var stored = File.ReadAllText(tokenFile).Trim();
                            ServiceFiles.TightenSecretMode(tokenFile); // #277: tighten the admin code file on read, best effort like the read itself
                            if (stored.Length > 0)
                            {
                                suppliedToken = stored;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ServerLog.Warn($"web-token: the stored admin code file is unreadable ({ex.Message}) — generating a fresh one; the code itself is never logged");
                    }
                }

                if (tokenFromEnv && suppliedToken is { Length: < 16 })
                {
                    ServerLog.Warn($"IDNET_WEB_TOKEN: operator-supplied admin code is only {suppliedToken.Length} chars — use >=32 random" +
                        " characters, or unset IDNET_WEB_TOKEN to get a generated strong one; continuing with the short code.");
                }

                var token = suppliedToken
                    ?? Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                // A generated code is never printed (every banner line masks it), so it must land somewhere the operator can read —
                // persisted now, the Warn under the banner names the path (plan server-ux-silent-state-traps task 01). An env-supplied code never touches disk.
                var tokenFilePath = suppliedToken is null ? WriteWebTokenFile(dataDir, token) : null;
                // One-time join links (plan join-links): in-memory only, 10-min TTL, single-use — "Add device"
                // returns a link into this store instead of the config, and /join/… redeems from it.
                var joinLinks = new JoinLinkStore();
                var webOptions = new IdNet.Server.Web.WebOptions(wp, token, server, clients, joinLinks, ServerAddress: publicAddress, Backups: backups,
                    // The status surface (plan single-server-mesh-identity, merging server-mesh-web-ui task 03 + server-embedded-exit-node step 2.3): the ONE
                    // embedded node's state holder, read per request.
                    ServerNode: serverNode?.State, Security: security, TrustProxy: trustState, Settings: settings,
                    // The embedded node's id (loaded asynchronously) — the clients area never rotates that identity (#197).
                    ServerNodeId: () => serverNode?.NodeIdHex,
                    // The approval half of the built-in exit role (spec #334): the `server` device record's ApprovedGateway, read per
                    // request — a live approve/revoke in Devices shows on /api/server/mesh without a restart.
                    ServerNodeGatewayApproved: () => serverNode?.NodeIdHex is { } id && clients.FindByNodeId(id)?.ApprovedGateway == true,
                    // Dashboard feed sources (plan sqlite-storage-and-server-dashboard task 09): the SAME store instances the persister loops
                    // own; each degrades independently to null when its open failed above — the endpoint then omits that half.
                    Dashboard: new IdNet.Server.Web.DashboardSources(metrics, hostSamples, dataDir),
                    // The runtime public-IP pin (PUT /api/settings/public-ip).
                    SetPublicIp: publicAddress.SetPin,
                    // The temporary-files inventory behind the Maintenance card (spec #237 S4).
                    Temp: new IdNet.Server.Maintenance.TempFilesService(dataDir, backups),
                    // The Server updates card (spec #461): GET/POST /api/server/update* + the server-update SSE record.
                    ServerUpdate: serverUpdate,
                    // The uptime clock behind /api/auth/status's uptimeSeconds (#437): the process clock from the top of Serve.
                    Uptime: () => processClock.Elapsed)
                {
                    Host = webBind, // settings.json webHost (default loopback) — the Web UI bind card persists the next boot's value here
                    // Spec #640: the built-in TLS — the resolved paths ride even while the setting is off (the card
                    // reports them); the certificate is null unless tls.enabled validated a pair at the top of Serve,
                    // in which case the primary listener serves https on this same bind + port.
                    Tls = new IdNet.Server.Web.TlsOptions(tlsCertPath, tlsKeyPath, tlsCert),
                };
                web = new IdNet.Server.Web.WebServer(webOptions);
                var effectiveBind = webBind;
                try
                {
                    web.Start();
                }
                catch (Exception ex) when (!IsLoopbackBind(webBind)) // spec #409: a saved non-loopback address this host cannot bind (a typo, a moved DHCP lease, :: without IPv6) must not crash-loop the whole server
                {
                    var reason = BindExceptionReason(ex);
                    try { web.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* the failed host must not leak */ }
                    effectiveBind = IPAddress.Loopback;
                    web = new IdNet.Server.Web.WebServer(webOptions with
                    {
                        Host = IPAddress.Loopback,
                        BindFailure = new IdNet.Server.Web.WebBindFailure(webBind, reason),
                    });
                    web.Start(); // a failure of the loopback fallback itself stays fatal (the outer catch exits 1)
                    var bindLabel = webBind.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{webBind}]" : webBind.ToString();
                    ServerLog.Error($"web bind: cannot listen on {bindLabel}:{wp} ({reason}) — serving the admin ui on 127.0.0.1; fix or clear the bind address on the server access card, then restart");
                }

                serverUpdate?.Start(cts.Token); // spec #461: one check now that the web host is up, then every ~6 h — never stacking

                // Spec #640: the daily expiry recheck — Warn while the SERVED certificate is inside the 14-day window
                // (or already expired). The first pass runs now (an operator whose cert expires soon learns at boot,
                // not 24 h later), then every 24 h under the lifetime CTS. There is no auto-renewal: the operator
                // renews the PEM pair by hand and restarts — the card shows the expiry, this Warn is the runway.
                if (tlsCert is not null)
                {
                    var recheckCert = tlsCert;
                    var recheckPath = tlsCertPath;
                    _ = Task.Run(async () =>
                    {
                        IdNet.Server.Web.TlsSettings.RunExpiryRecheck(recheckCert, recheckPath, DateTimeOffset.UtcNow, ServerLog.Warn);
                        while (!cts.IsCancellationRequested)
                        {
                            try { await Task.Delay(TimeSpan.FromHours(24), cts.Token); }
                            catch (OperationCanceledException) { break; } // shutting down — the loop ends with the process
                            IdNet.Server.Web.TlsSettings.RunExpiryRecheck(recheckCert, recheckPath, DateTimeOffset.UtcNow, ServerLog.Warn);
                        }
                    }, cts.Token);
                }

                // The scheme the primary listener actually serves — https when the built-in TLS loaded (spec #640),
                // http otherwise. Derived from the resolved URL so the banner, the tunnel hint and the beyond-loopback
                // line never claim a scheme the socket does not speak.
                var adminScheme = web.BaseUrl.StartsWith("https", StringComparison.Ordinal) ? "https" : "http";
                ServerLog.Info($"web ui    : {web.BaseUrl}   admin code: {AdminToken.MaskToken(token)}"); // masked form only (plan admin-public-exposure-hardening task 01): these lines land in journald AND <data>/logs, which authed GET /api/logs serves back verbatim — the full code must never be written by the server.
                if (IsLoopbackBind(effectiveBind))
                {
                    ServerLog.Info($"            (remote access: ssh -L {wp}:127.0.0.1:{wp} <host>  then open {adminScheme}://127.0.0.1:{wp})"); // '<host>' is a literal the operator replaces — the loopback bind makes the tunnel the outside path
                }
                else if (adminScheme == "http")
                {
                    var bindScope = IsWildcardBind(effectiveBind) ? "all interfaces" : effectiveBind.ToString();
                    ServerLog.Warn($"web bind: the admin ui is reachable beyond loopback (bound to {bindScope}) over plain HTTP — the admin code and any TOTP code travel unencrypted; put TLS in front (IDNET_WEB_TRUST_PROXY) and keep 2FA + a strong admin code on");
                }
                else
                {
                    var bindScope = IsWildcardBind(effectiveBind) ? "all interfaces" : effectiveBind.ToString();
                    ServerLog.Info($"web bind: the admin ui is reachable beyond loopback (bound to {bindScope}) over https (tls.enabled) — the admin code and TOTP codes ride the encrypted transport; keep 2FA + a strong admin code on and match the trust-proxy list to any proxy in front");
                }
                ServerLog.Info("            (add/revoke clients here; 'add device' hands out a one-time join link — scan the QR or open it on the device)");
                if (tokenFilePath is not null)
                {
                    ServerLog.Warn($"token file  : {tokenFilePath}   generated admin code stored here (0600) — the full code is never shown in the log;" +
                        " IDNET_WEB_TOKEN overrides the file and is never written to disk");
                }

                // Mesh listener (plan single-server-mesh-identity): once the embedded server node registers and holds its overlay IP, bind the SAME
                // admin surface there too. Waits on EmbeddedServerNode.Startup in background — registration may finish before OR after this point;
                // a disabled/failed node never binds anything, and a failed bind is logged without touching loopback. An overlay-IP reassignment (a
                // server restart resets the allocator) rebinds through the node's OverlayIpChanged event below — best-effort: a failed rebind logs and
                // the primary UI is unaffected, the previous bind is replaced by WebServer's stop-then-start.
                var meshWeb = web;
                var node = serverNode!; // assigned above, before this block — the lambda's flow analysis cannot see it
                node.OverlayIpChanged += ip =>
                {
                    try
                    {
                        meshWeb.StartMeshListener(ip, wp);
                        ServerLog.Info($"[web] mesh UI : http://{ip}:{wp}   admin code: {AdminToken.MaskToken(token)}"); // same line shape as the first bind — the old URL line is stale once the IP moves; masked like it (task 01)
                    }
                    catch (Exception ex)
                    {
                        ServerLog.Error($"--web-port: cannot rebind the mesh listener on {ip}:{wp}: {ex.Message} — primary ui unaffected"); // named failure path → Error; was stderr, journald merged text unchanged.
                    }
                };
                _ = Task.Run(async () =>
                {
                    try { await node.Startup.ConfigureAwait(false); } catch { /* EmbeddedServerNode never faults — belt against future changes */ }

                    if (cts.IsCancellationRequested)
                    {
                        return; // shutting down: don't bind a listener nobody will close cleanly
                    }

                    var st = node.State.Current;
                    if (st.Status != IdNet.Server.ServerNodeStatus.Up || st.OverlayIp is not { } overlayIp)
                    {
                        return; // disabled/starting — no mesh URL to offer
                    }

                    try
                    {
                        meshWeb.StartMeshListener(overlayIp, wp);
                        ServerLog.Info($"[web] mesh UI : http://{overlayIp}:{wp}   admin code: {AdminToken.MaskToken(token)}"); // masked like every other admin-code line (task 01)
                    }
                    catch (Exception ex)
                    {
                        ServerLog.Error($"--web-port: cannot bind the mesh listener on {overlayIp}:{wp}: {ex.Message} — primary ui unaffected"); // named failure path → Error; was stderr, journald merged text unchanged.
                    }
                }, cts.Token);
            }
            catch (Exception ex)
            {
                ServerLog.Error($"--web-port: cannot start the web ui: {ex.Message}"); // fatal startup failure → Error (was stderr; journald merged text unchanged). The finally below flushes before exit.
                return 1;
            }
        }

        ServerLog.Info("Ctrl+C to stop."); // last banner line — everything above it is now journald-identical AND in <data>/logs.
        try { Task.Delay(Timeout.Infinite, cts.Token).Wait(cts.Token); } catch (Exception e) when (e is AggregateException or OperationCanceledException) { }
    }
    finally
    {
        serverNode?.DisposeAsync().AsTask().GetAwaiter().GetResult(); // the node leaves the mesh first (server still up → clean PeerLeft), then the rest
        web?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        serverUpdate?.Dispose(); // stops the periodic check (after the web host: no route can reach it any more)
        security.Dispose(); // stops the session sweeper timer (no HTTP can be in flight any more once the web hosts are down)
        server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        trafficPersister?.Dispose(); // task 07 final flush: relaying stopped with the server, so this drains every delta taken up to the last frame (also covers a shutdown path where the CTS never fired); before ServerLog.Shutdown so persist warnings still land
        ServerLog.Info("stopped."); // the orderly path completed (#438) — the line an operator and the SIGTERM tests look for; before the drain so it lands like every other line
        ServerLog.Shutdown(); // best-effort flush LAST: teardown above can still log through the wired callbacks; per-line AutoFlush already put accepted lines on disk — this drains any queue remainder.
    }
    return 0;
}

// ---- shared helpers ----------------------------------------------------------------
static string Short(string nodeIdHex) => nodeIdHex.Length >= 8 ? nodeIdHex[..8] : nodeIdHex;

// The reason a primary web bind failed: the first socket error on the exception chain (the platform's own
// "Cannot assign requested address" / "The requested address is not valid in its context."), else Kestrel's message.
static string BindExceptionReason(Exception ex)
{
    for (var e = ex; e is not null; e = e.InnerException)
    {
        if (e is SocketException && !string.IsNullOrWhiteSpace(e.Message))
        {
            return e.Message;
        }
    }

    return ex.Message;
}

// Display label: prefer the device hostname, fall back to a short node id when unknown.
static string Name(string? hostname, string nodeIdHex) => !string.IsNullOrEmpty(hostname) ? hostname : Short(nodeIdHex);
static string Lbl(MeshPresence p) => Name(p.Name, p.NodeIdHex);

static string? GetVal(string[] a, string flag) { for (int i = 0; i < a.Length - 1; i++) { if (a[i] == flag) { return a[i + 1]; } } return null; }
static int GetInt(string[] a, string flag, int def) => int.TryParse(GetVal(a, flag), out var v) ? v : def;
// Env fallbacks for service installs / manual runs (flags always win over env).
static int EnvInt(string name, int def) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : def;
static bool IsTruthyEnv(string name) => Environment.GetEnvironmentVariable(name) is string s && s is "1" or "true" or "yes" or "on";
// Optional port flag: absent = null; bare `--web-port` (or a non-numeric value) = the 8787 default.
static int? GetPortFlag(string[] a, string flag) => IdNet.Server.ServerCli.WebPort(a, flag);
static bool HasFlag(string[] a, string f) { foreach (var x in a) { if (x == f) { return true; } } return false; }

// Spec #461: the retired downloads inputs present in this invocation, in a fixed order — each earns exactly one startup Warn.
// The --public-url value (if any) is consumed silently by GetVal's pairing: nothing else parses a positional argument.
static List<string> LegacyDownloadsInputs(string[] a)
{
    var found = new List<string>();
    if (HasFlag(a, "--public-url"))
    {
        found.Add("--public-url");
    }

    foreach (var name in (string[])["IDNET_DL", "IDNET_DL_DIR", "IDNET_PUBLIC_URL", "IDNET_DL_PORT"])
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
        {
            found.Add(name);
        }
    }

    return found;
}

// Persist the GENERATED admin code to <data>/web-token (plan server-ux-silent-state-traps task 01). #211: the write goes through the
// one secret writer — the file is BORN 0600 (stale tmp deleted, FileMode.CreateNew with UnixCreateMode, atomic move), replacing the old
// write-at-umask-then-chmod order whose window and crash leftover left the master web credential readable. Called only for a generated
// code — an operator-supplied one never touches disk. Returns the full path so the startup Warn can name it; the code itself never reaches a log line.
static string WriteWebTokenFile(string dataDir, string token)
{
    var path = Path.GetFullPath(Path.Combine(dataDir, "web-token"));
    ServiceFiles.WriteSecretFile(path, token + "\n");
    return path;
}

// Admin bind predicates (spec #236: the bind is hardcoded loopback until the Web UI setting, task 02; the Warn shape below
// and the mesh listener stay for the day it moves). Both kept free-standing — the --web-host parser they lived in is gone.

/// <summary>True for <c>127.0.0.0/8</c> and <c>::1</c> — the values the ssh -L banner hint still applies to. The
/// explicit 127/8 clause states the whole rule rather than depending on the platform helper's current scope.</summary>
static bool IsLoopbackBind(IPAddress address) =>
    IPAddress.IsLoopback(address)
    || (address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] == 127);

/// <summary>True for the any-addresses (<c>0.0.0.0</c> / <c>::</c>): the main listener then covers every local address,
/// so the mesh endpoint needs no second Kestrel host. Only ever a configured value — never the default.</summary>
static bool IsWildcardBind(IPAddress address) =>
    address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);

/// <summary>Startup precedence of the effective log level (plan sqlite-storage-and-server-dashboard task 06): an explicit
/// <c>--log-level</c> beats <c>IDNET_LOG_LEVEL</c>, both beat settings.json, which beats the built-in default — while a present flag/env is
/// also a HARD override for the whole process: PUT /api/logs/level persists its value but can never undo this boot's choice; it only seeds
/// the next start without them. A present-but-invalid flag/env value never reaches here (Serve exits 2 on it after ResolveLevel); such a
/// source falls through like an absent one so resolution can never fail. The source token answers GET /api/logs/level verbatim. Internal
/// so tests pin the rules directly.</summary>
internal static class StartupLogLevel
{
    internal const string SourceFlag = "flag";
    internal const string SourceEnv = "env";
    internal const string SourceSettings = "settings";
    internal const string SourceDefault = "default";

    internal static (LogLevel Level, string Source) Resolve(string? flagValue, string? envValue, string? settingsValue)
    {
        if (flagValue is not null && IdNetLogging.TryParseLevel(flagValue, out var fromFlag))
        {
            return (fromFlag, SourceFlag);
        }

        if (!string.IsNullOrWhiteSpace(envValue) && IdNetLogging.TryParseLevel(envValue, out var fromEnv))
        {
            return (fromEnv, SourceEnv);
        }

        if (IdNetLogging.TryParseLevel(settingsValue, out var fromSettings)) // garbage in settings.json reads as unset — SettingsStore.LogLevel's own stance
        {
            return (fromSettings, SourceSettings);
        }

        return (IdNetLogging.DefaultLevel, SourceDefault);
    }
}

/// <summary>Display form for the admin web token in log lines (plan admin-public-exposure-hardening task 01): the full code must never be
/// written by the server — journald AND <data>/logs/* hold every ServerLog line verbatim, and authed GET /api/logs serves them back — so all
/// three startup lines print only this mask. Internal so tests pin its edge shapes.</summary>
internal static class AdminToken
{
    /// <summary>The masked shape: first 4 chars + … ; just … when ≤4 chars (nothing worth leaking); (none) when empty/null.</summary>
    internal static string MaskToken(string? token) =>
        string.IsNullOrEmpty(token) ? "(none)" : token.Length > 4 ? token[..4] + "…" : "…";
}

/// <summary>Raw entry collector for the env-only <code>IDNET_WEB_TRUST_PROXY</code> (plan
/// admin-public-exposure-hardening task 04; spec #236 deleted the repeatable <c>--web-trust-proxy</c> flag): the var
/// carries a comma-separated list of IP/CIDR entries. Entries are trimmed, empties dropped. Returns null
/// (= feature unset, no middleware) when nothing was configured — including an all-blank value. IP/CIDR validation
/// itself lives in <see cref="IdNet.Server.Web.ProxyTrust.Parse"/>; internal so tests pin the collection rules directly.</summary>
internal static class TrustProxyArg
{
    internal const string EnvVar = "IDNET_WEB_TRUST_PROXY";

    internal static List<string>? Entries(string? envValue)
    {
        if (string.IsNullOrWhiteSpace(envValue))
        {
            return null;
        }

        var entries = envValue.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        return entries.Count > 0 ? entries : null;
    }
}
