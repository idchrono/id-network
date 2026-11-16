using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Install;
using IdNet.Core.Logging;
using IdNet.Core.Protocol;
using IdNet.Core.Settings;
using IdNet.Server.Backup;
using IdNet.Server.Logging;
using IdNet.Server.Net;
using IdNet.Core;
using TlsEndpoints = IdNet.Server.Web.TlsEndpoints; // the domain/email validator shared by the CLI parse and PUT /api/tls (spec #233)

// idnet-server — the coordination + relay server (Linux, VPS). Clients are managed ONLY through the embedded web
// UI (plan SPLIT): "Add device" mints a per-client node keypair (the device's identity), stores the record in
// clients.json and hands the operator the one-time client config (node key + the server's public key). The client
// binaries are separate: `idnet-client-linux` (src/IdNet.Client.Linux — the Linux client, also a headless service)
// and Android (src/IdNet.Client.Droid).

const string Usage = """
    idnet-server — self-hosted Home Lab Network, server side (Linux)

      idnet-server [--tcp PORT] [--udp PORT]
                    [--data DIR] [--networks PATH] [--log-level LEVEL] [--public-ip IP]
                    [--web [PORT]] [--web-host HOST] [--web-token TOKEN] [--web-trust-proxy IP|CIDR] [--web-totp-reset]
                    [--dl] [--dl-dir DIR] [--public-downloads-url URL] [--flood-guard on|off]
                    [--tls-domain DOMAIN] [--tls-email EMAIL] [--tls-ca-staging]

        --data DIR             data directory holding networks.json, clients.json + server-key.json (env IDNET_DATA_DIR, default ./data)
       --networks PATH        networks.json at an explicit path (default <data>/networks.json)
         --web [PORT]           embedded admin UI (default port 8787). Binds 127.0.0.1 by default — admin access from
                                  outside normally goes through ssh -L; --web-host widens the bind. The admin code is shown MASKED in
                                  every log line (first 4 chars + …) — a generated code is never printed: it is persisted 0600 to <data>/web-token
                                  (an operator code via --web-token / env IDNET_WEB_TOKEN overrides that file and is never written to disk); rotate
                                  it when going public (see the web-admin guide). Clients are added/revoked here.
        --web-host HOST        admin UI bind address: an IP literal (default 127.0.0.1; env IDNET_WEB_HOST). A LAN
                                 address or 0.0.0.0 makes the UI reachable from that network — it still speaks plain
                                 HTTP, so put TLS in front (--web-trust-proxy) and keep 2FA + a strong admin code on.
                                 The address must exist at startup (a wildcard covers later addresses), so 0.0.0.0 is
                                 the choice for DHCP / VPN-assigned hosts. The server node's overlay listener keeps
                                 serving mesh members either way.
        --web-trust-proxy IP|CIDR  run behind a reverse proxy (e.g. Nginx Proxy Manager)? Trust its X-Forwarded-For / X-Forwarded-Proto ONLY when the
                                  request's TCP peer matches this list (repeatable flag; env IDNET_WEB_TRUST_PROXY takes comma-separated entries).
                                  Login lockout and join-link URLs then key on the REAL client address instead of collapsing into the proxy; headers
                                  from peers outside the list are ignored entirely (spoofing mints nothing). Unset ⇒ forwarded headers are never
                                  trusted (the default). Requires --web — without it the flag does nothing.
        --web-totp-reset     recovery for a lost authenticator (plan server-web-2fa-totp): before anything starts, disables two-factor
                                authentication and erases the TOTP secret stored in <data>/security.json, logs one line, then serves
                                normally — web access falls back to the token alone until 2FA is enrolled again. No backup codes exist.
           --dl                  public download endpoint for client artifacts (plan auto-update): /downloads/* (browsable index,
                                manifest.json, versioned files) served UNAUTHENTICATED on the web port — the loopback host and the mesh
                                listener, so a reverse proxy in front of the web port serves it too. Requires --web (without it: exit 2).
                                Artifacts are public by design — integrity comes from the hashes on the authenticated control channel, not
                                TLS. Off unless --dl or IDNET_DL=1. A port value (--dl PORT, IDNET_DL_PORT) is ignored with a warning.
        --dl-dir DIR           downloads directory holding <version>/<artifact> + root manifest.json (env IDNET_DL_DIR). Default is the
                               sibling of the data dir named idnet-downloads — artifacts stay OUTSIDE <data>, which backups tar whole.
        --public-downloads-url URL  pin the public update source: the downloads root announced to clients (e.g.
                               https://vpn.example.com/downloads/ behind a reverse proxy; env IDNET_PUBLIC_DOWNLOADS_URL). Must be an
                               absolute http(s) URL; normalized to end in /. Wins over the value set in the web ui; unset everywhere ⇒
                               the mesh address http://<overlay-ip>:<web port>/downloads/. Requires --dl — without it the flag does nothing.
        --public-ip IP         pin the server's WAN address for new client configs + join links (env
                               IDNET_PUBLIC_IP). Auto-detection (IP-echo, then the observed client UDP source) runs
                               regardless, but a pin always wins — the escape hatch for tunneled egress / CGNAT / multiple egress.
        --tls-domain DOMAIN            serve the web ui over HTTPS with a built-in Let's Encrypt certificate (ACME HTTP-01) for this
                               domain: the server binds the public :443 (admin ui + /downloads/ + /join/) and :80 (the ACME
                               challenge, then a redirect to https) — 127.0.0.1:<web port> and the mesh address stay plain HTTP.
                               Needs --web and a contact email: enabling TLS without one exits 2. The value is also a deploy PIN —
                               it wins over the domain set in the web ui, whose TLS card then renders read-only (PUT /api/tls
                               answers 400). Certificate + ACME keys land in <data>/tls/ (0600, never in a backup archive);
                               renewal is automatic and hot-swapped. Env IDNET_TLS_DOMAIN. Off unless a flag/env names a domain
                               or the TLS card enabled one.
        --tls-email EMAIL      the ACME account contact Let's Encrypt reaches about this certificate (env IDNET_TLS_EMAIL).
                               Required with --tls-domain (without it: exit 2); wins over the email set in the web ui.
        --tls-ca-staging       get the certificate from the Let's Encrypt STAGING CA instead of production (env
                               IDNET_TLS_CA_STAGING=1) — use it while setting the domain up: a staging leaf is not trusted by
                               browsers by default, but a setup mistake cannot burn the production rate limits.
        --log-level LEVEL      minimum level kept in <data>/logs + the web ui log: debug|info|warn|error (env IDNET_LOG_LEVEL;
                               the flag wins; default debug). stdout (journald) always gets info and above only.
        --flood-guard on|off   admission budget in front of the coordination ports (plan #213): token buckets for new connections,
                               handshakes, rekeys and UDP trial decryptions from one source, plus a per-source bound on the
                               unauthenticated-connection log lines. Default ON; off only for perf/soak rigs that legitimately
                               hammer the ports from one address.

        Service installs and manual runs are env-driven too (flags above always win): IDNET_TCP_PORT, IDNET_UDP_PORT
        (7443), IDNET_DATA_DIR, IDNET_WEB (0/1), IDNET_WEB_PORT (8787), IDNET_WEB_HOST (127.0.0.1),
         IDNET_WEB_TOKEN, IDNET_WEB_TRUST_PROXY (comma-separated IP/CIDR list), IDNET_DL (0/1; needs the web ui), IDNET_DL_DIR,
         IDNET_PUBLIC_DOWNLOADS_URL, IDNET_PUBLIC_IP, IDNET_TLS_DOMAIN, IDNET_TLS_EMAIL, IDNET_TLS_CA_STAGING (0/1),
         IDNET_LOG_LEVEL. IDNET_DL_PORT is ignored (downloads use the web port).

         The server always joins its own mesh as its own node (device `server`) — a full mesh node with its own
       TUN, the overlay host of the web ui and the proxies. It is NOT an internet exit: the gateway role and NAT are
       never enabled here; the mesh's internet exits are external `idnet-client-linux --exit-node` hosts.
       No flag changes this.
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
    case "--networks":
    case "--web":
    case "--web-host":
    case "--web-trust-proxy":
    case "--web-totp-reset":
    case "--dl":
    case "--dl-dir":
    case "--public-downloads-url":
    case "--public-ip":
    case "--tls-domain":
    case "--tls-email":
    case "--tls-ca-staging":
    case "--log-level": return Serve(args);
    case "install-service": return IdNet.Server.Install.ServerInstallService.RunInstall(args, Console.In, Console.Out, Console.Error);
    case "publish-release": return IdNet.Server.Install.ReleasePublishCommand.Run(args, Console.Out, Console.Error);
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
    // Log level (plan log-levels-serilog): --log-level beats IDNET_LOG_LEVEL, default debug; gates <data>/logs + the ring (web ui), never
    // the stdout mirror (constant info minimum). Resolved first so a typo fails before anything starts — exit 2 with usage, like other bad options.
    var logLevelFlag = GetVal(a, "--log-level");
    if (HasFlag(a, "--log-level") && logLevelFlag is null) { Console.Error.WriteLine($"error: --log-level needs {IdNetLogging.LevelTokens}\n" + Usage); return 2; }
    var (logLevel, logLevelError) = IdNetLogging.ResolveLevel(logLevelFlag, Environment.GetEnvironmentVariable(IdNetLogging.LevelEnvVar));
    if (logLevelError is not null) { Console.Error.WriteLine(logLevelError + "\n" + Usage); return 2; }
    ServerLog.MinimumLevel = logLevel;

    // Admission budget (plan server-admission-hardening #213): --flood-guard off|on, default on. A typo fails before anything
    // starts, like other bad options. off disables every coordination-port gate + the connection-log throttle for hosts that
    // legitimately hammer the ports from one address (perf/soak rigs) — the spec's support matrix keeps it on everywhere else.
    var floodFlag = GetVal(a, "--flood-guard");
    if (HasFlag(a, "--flood-guard") && floodFlag is not ("on" or "off")) { Console.Error.WriteLine("error: --flood-guard takes on|off\n" + Usage); return 2; }
    var floodGuardOn = floodFlag is not "off";

    // Public update source pin (plan client-update-sources #38): --public-downloads-url beats IDNET_PUBLIC_DOWNLOADS_URL and the web-ui
    // value. Validated here, before anything starts, so a malformed URL fails like every other bad option (exit 2 + usage).
    var dlUrlFlag = GetVal(a, IdNet.Server.Web.PublicDownloadsSource.Flag);
    if (HasFlag(a, IdNet.Server.Web.PublicDownloadsSource.Flag) && dlUrlFlag is null) { Console.Error.WriteLine($"error: {IdNet.Server.Web.PublicDownloadsSource.Flag} needs a URL\n" + Usage); return 2; }
    var (publicDownloadsPin, publicDownloadsError) = IdNet.Server.Web.PublicDownloadsSource.ResolvePin(dlUrlFlag, Environment.GetEnvironmentVariable(IdNet.Server.Web.PublicDownloadsSource.EnvVar));
    if (publicDownloadsError is not null) { Console.Error.WriteLine(publicDownloadsError + "\n" + Usage); return 2; }

    // --web [PORT] wins; else the env var IDNET_WEB=1 enables it (port from IDNET_WEB_PORT, default 8787). Resolved this early because
    // the downloads switch below depends on it.
    int? webPort = GetPortFlag(a, "--web");
    if (webPort is null && IsTruthyEnv("IDNET_WEB"))
    {
        webPort = EnvInt("IDNET_WEB_PORT", 8787);
    }

    // --web-host HOST / IDNET_WEB_HOST (default 127.0.0.1): the admin bind address, an IP literal only (a name would need DNS at
    // startup). Flag > env > loopback; a missing flag value or an unparsable address is a usage error like every other bad option.
    // 0.0.0.0 is accepted deliberately (reverse proxy / LAN shape) and earns one startup Warn — the UI speaks plain HTTP.
    var webHost = WebHostArg.Resolve(a, Environment.GetEnvironmentVariable(WebHostArg.EnvVar));
    if (webHost.Error is not null) { Console.Error.WriteLine(webHost.Error + "\n" + Usage); return 2; }

    // Public download endpoint switch (issue #40): /downloads/* is served by the web host (loopback + mesh listener), so --dl / IDNET_DL is
    // on/off only. A port value (--dl 8789, IDNET_DL_PORT) from existing units is accepted and ignored — warned about once the log is up.
    // An explicit --dl without the web host is a config error (exit 2 before anything starts); env-only IDNET_DL=1 without it is NOT fatal
    // (an existing unit would restart-loop) — it warns below and runs with downloads off.
    bool dlFlag = HasFlag(a, "--dl");
    if (dlFlag && webPort is null) { Console.Error.WriteLine("error: --dl needs --web — /downloads is served on the web port (loopback + mesh listener)\n" + Usage); return 2; }
    bool dlRequested = dlFlag || IsTruthyEnv("IDNET_DL");
    bool dlEnabled = dlRequested && webPort is not null;
    bool dlPortGiven = int.TryParse(GetVal(a, "--dl"), out _) || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("IDNET_DL_PORT"));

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

    // Built-in Let's Encrypt (spec #233 task 02): --tls-domain / --tls-email / --tls-ca-staging and their IDNET_TLS_* twins are
    // optional deploy pins; with neither, the TLS card's persisted tlsEnabled + tlsDomain + tlsEmail auto-enables HTTPS at boot.
    // Precedence flag > env > settings.json — resolved HERE because settings.json participates, and a bad option must fail before
    // anything binds. A --tls-domain flag with no email anywhere, a malformed hostname/email, or one without --web is a bad option
    // (exit 2 + usage, the shape every other option takes — spec AC); env- or settings-only requests that cannot run WARN and boot
    // without TLS instead (an installed unit must not restart-loop over a half-configured card — the --dl precedent).
    var (tlsConfig, tlsError) = TlsArg.Resolve(a,
        Environment.GetEnvironmentVariable(TlsArg.DomainEnvVar),
        Environment.GetEnvironmentVariable(TlsArg.EmailEnvVar),
        IsTruthyEnv(TlsArg.StagingEnvVar),
        webPort is not null,
        settings.Get<bool?>(SettingsStore.TlsEnabledKey, null),
        settings.Get<string?>(SettingsStore.TlsDomainKey, null),
        settings.Get<string?>(SettingsStore.TlsEmailKey, null));
    if (tlsError is not null) { Console.Error.WriteLine(tlsError + "\n" + Usage); return 2; }

    // File logging (plan file-logging-incident-analysis task 03): one shared sink under <data>/logs + the live ring every ServerLog
    // call feeds. Initialized HERE, before anything logs through it — the CLI/error paths above stay raw stdout/stderr: they run with
    // no usable data dir and their output IS the product (--help/--version, usage echoes).
    ServerLog.Initialize(dataDir);

    if (settings.RecoveredFromCorruptFile) // surface once what Open did silently: the file was reset, forensics moved aside (plan task 03 contract).
    {
        ServerLog.Warn($"settings.json was unreadable — moved aside to settings.json.corrupt, defaults in effect");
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
    // subnet) appears at first boot. --networks keeps an explicit path. The server hosts exactly one network.
    NetworkStore store;
    HostedNetwork network;
    try
    {
        var networksPath = GetVal(a, "--networks") ?? Path.Combine(dataDir, "networks.json");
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

    // In-server backups (plan container-deploy): the server snapshots its own data directory on a schedule —
    // a tar.gz of the whole dir (the server static key + all client records). The web UI (when up) is the
    // management surface; the same binary serves the plain deploy, so the feature is always constructed.
    var backups = new BackupService(dataDir, log: ServerLog.Log); // leveled [backup] lines: created Info, failed run Error, skipped scheduled run Warn.


    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    IdNet.Server.Web.WebServer? web = null;

    // The built-in Let's Encrypt service (spec #233): constructed whenever the web ui is up — the TLS card must be able to
    // enable HTTPS on a server booted with no flag, so the service exists even when this boot resolved to "off" — and started
    // only when it did (below, after the web host). Its cert/account keys live under <data>/tls/ (0600, excluded from backups);
    // the ACME directory follows --tls-ca-staging. Disposed with the web host in the finally-block.
    IdNet.Server.Tls.TlsService? tls = null;

    // Every diag channel below is wired to ServerLog.Debug unconditionally; --log-level / IDNET_LOG_LEVEL decides whether
    // those lines are kept.
    // The server's own WAN address (plan auto-server-address): pin (--public-ip / IDNET_PUBLIC_IP) > http echo >
    // observed client UDP source; null = the request's Host header (the pre-feature fallback, warned about in the ui).
    var pinnedIp = GetVal(a, "--public-ip") ?? Environment.GetEnvironmentVariable("IDNET_PUBLIC_IP");
    PublicAddress publicAddress;
    try { publicAddress = PublicAddress.Create(pinnedIp, diag: ServerLog.Debug); }
    catch (ArgumentException ex) { ServerLog.Shutdown(); Console.Error.WriteLine(ex.Message + "\n" + Usage); return 2; } // flush anything queued, then keep the raw usage echo on stderr — argument-validation surface next to --help.
    publicAddress.Changed += () => ServerLog.Info($"[net] server ip: {publicAddress.Current} (source: {publicAddress.Source}) — stamped into new client configs and join links");
    publicAddress.StartRefreshLoop(cts.Token);

    // Public download endpoint resolution (plan client-auto-update) — resolved BEFORE the server below because the
    // registration announcement needs it too. The --dl / IDNET_DL switch was resolved at the top (it needs the web host);
    // dir via --dl-dir / IDNET_DL_DIR; disabled by default for manual runs, installer-managed units set IDNET_DL=1.
    // Artifacts live OUTSIDE <data> (backups tar the whole data dir).
    if (dlRequested && dlPortGiven)
    {
        ServerLog.Warn("--dl PORT is ignored: /downloads is served on the web port");
    }

    if (dlRequested && !dlEnabled)
    {
        ServerLog.Warn("IDNET_DL: downloads are off — /downloads is served on the web port and the web ui is off (set IDNET_WEB=1 or start with --web [PORT])");
    }

    // The dir + catalog are resolved ONCE here and shared by the public endpoint, the admin card AND the registration
    // announcement, so they can never disagree about enabled/dir/versions. Since plan release-upload-web-ui task 03 the
    // shared instance is a mutable HOLDER (DownloadsState): the only Load call site is its construction, a publish/
    // delete reloads it, and all three surfaces read state.Current per request/registration. Load never throws
    // (missing/corrupt → empty). Only created when enabled — a disabled server has no published view to show; its card
    // says "off" with this dir as where artifacts would live.
    var dlDir = GetVal(a, "--dl-dir") ?? Environment.GetEnvironmentVariable("IDNET_DL_DIR")
        ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dataDir))!, "idnet-downloads"); // sibling of the data dir — never inside it (backups tar <data>)
    IdNet.Server.Web.DownloadsState? dlState = null;
    IdNet.Server.Web.PublicDownloadsSource? dlSource = null; // the announced downloads root (plan #38): pin > settings.json > the mesh root
    if (dlEnabled) // /downloads lives on the web port now (issue #40) — dlEnabled implies the web host
    {
        dlState = new IdNet.Server.Web.DownloadsState(dlDir);
        // Mesh root (issue #40): http://{overlayIp}:{web}/downloads/ while the web host's mesh listener is bound (the embedded server node is
        // up), null otherwise → no announcement. Read per call through `web`, assigned further down; WebServer.MeshListenerChanged re-announces it.
        dlSource = new IdNet.Server.Web.PublicDownloadsSource(publicDownloadsPin, settings, () => web?.MeshUrl is { } meshUrl ? $"{meshUrl}/downloads/" : null);
    }
    else if (publicDownloadsPin is not null)
    {
        ServerLog.Warn($"{IdNet.Server.Web.PublicDownloadsSource.Flag}: ignored — downloads are off (start them with --web --dl); there is nothing to announce");
    }

    // Update announcements over the authenticated control channel (plan client-auto-update): stamped into every
    // Registered reply so clients can self-update — only when downloads are enabled (the holder stands otherwise). The
    // provider is evaluated per registration, not once at startup: the announced root (pin > stored web-ui value > the
    // mesh root on the server node's overlay IP, plan #38 / issue #40) and the catalog (emptiness + latest from state.Current, task 03) are
    // re-read every time, so a publish or a changed source hot-swaps what the next registration hears. With neither a pin,
    // a stored value nor a bound mesh listener the field is omitted rather than emit an unreachable URL.
    Func<UpdateAnnouncement?>? updateAnnouncement = null;
    if (dlState is { } st0 && dlSource is { } src0)
    {
        updateAnnouncement = () => src0.Announcement(st0);
    }

    // The update-signing key (spec #210): <data>/update-sign-key.json is minted once when downloads are enabled and loaded on
    // later boots — its public half travels to clients in join-config + Registered, its private half signs manifest.json at every
    // publish (the ReleasePublisher wires the same path). A corrupt file is fatal like the server key: a silent re-mint would
    // un-pin every client's key, so restoring it (or rotating on purpose) is the only way forward. Downloads off → no key, both
    // wire fields stay omitted — old shape, old behaviour.
    IdNet.Core.Updates.UpdateSigningKeyStore? updateSignKey = null;
    bool updateSignKeyMinted = false;
    if (dlEnabled)
    {
        try { updateSignKey = IdNet.Core.Updates.UpdateSigningKeyStore.LoadOrMint(Path.Combine(dataDir, IdNet.Core.Updates.UpdateSigningKeyStore.FileName), out updateSignKeyMinted); }
        catch (Exception ex) { ServerLog.Shutdown(); Console.Error.WriteLine($"update sign key: {ex.Message}"); return 2; }
    }

    var updateSignPublicKey = updateSignKey is null ? null : new Func<string?>(() => updateSignKey.PublicHex);

    // Per-client identity (plan SPLIT T2, revised): the server admits web-UI clients by their record — not revoked,
    // pubkey matches the static key the session handshake proved; each client gets its own session keys. Revoking one
    // evicts its live session (R7); its next handshake is dropped silently.
    IdNet.Server.EmbeddedServerNode? serverNode = null; // assigned by the launch below
    IdNet.Server.Proxy.ProxyService? proxy = null;  // constructed after the server node launches; disposed before it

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
        endpointObserved: publicAddress.Observe,
        updateAnnouncement: updateAnnouncement,
        updateSignPublicKey: updateSignPublicKey, // spec #210: hex public half stamped into every Registered (null when downloads are off)
        traffic: trafficLedger, // task 07 additive tap (null-safe in the loops when the store failed to open)
        floodGuard: new FloodGuardOptions { Enabled = floodGuardOn }, // #213: the admission budget in front of the coordination ports (--flood-guard off ⇒ all gates + the log throttle off)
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

    // Update announcement push over the control channel (plan update-push-on-publish task 02): every live member hears about catalog changes without waiting for its next re-registration — publish / delete-latest fallback / switch-off ride DownloadsState.Changed (raised AFTER Current swaps, so the provider re-read here sees the fresh snapshot) and a saved source or a mesh listener (re)bind/loss re-stamps BaseUrl via PublicDownloadsSource.Changed (the public address no longer feeds the announcement, issue #40). Downloads disabled means nothing to announce: with no provider PushUpdate returns early on every event — startup behavior unchanged. Both events are multicast; existing subscriptions stay intact.
    void PushUpdate()
    {
        if (updateAnnouncement is null)
        {
            return; // downloads disabled — there is nothing to announce
        }

        server.SendToAll(new UpdateNotify { Announcement = updateAnnouncement() });
    }

    if (dlState is not null)
    {
        dlState.Changed += PushUpdate; // publish / delete-latest fallback / switch-off, per successful reload
    }

    if (dlSource is not null)
    {
        dlSource.Changed += PushUpdate; // the operator saved/cleared the public update source (settings.json), or the mesh root moved: BaseUrl restamp
    }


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
        if (updateSignKey is { } usk)
        {
            ServerLog.Info($"update key : {usk.PublicHex}   ({(updateSignKeyMinted ? "minted now" : "loaded")} — {IdNet.Core.Updates.UpdateSigningKeyStore.FileName}; clients pin this to verify the signed manifest.json)");
        }
        ServerLog.Info($"server ip  : {(publicAddress.Current ?? "(not detected — new configs fall back to the request host; pin with --public-ip)")}   (source: {publicAddress.Source})");
        ServerLog.Info("server node : embedded, always on — this server joins as 'server' (mesh address of the web ui + proxies; not an internet exit)");
        ServerLog.Info("sessions   : every client, its own embedded node included, runs a Noise IK handshake; control, UDP and data-link are sealed under its own session keys");

        // The server's own embedded mesh node (plan server-embedded-exit-node step 2.2): ALWAYS on, no flag or env gate —
        // (plan single-server-mesh-identity) its overlay IP hosts the web UI's mesh listener, and it is NOT the mesh's
        // internet exit: no gateway role, no NAT here (external --exit-node members are the exits).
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
            ? $"backups  : every {bcfg.IntervalHours} h, keep {bcfg.Keep} → {backups.BackupDirectory}  (a full credential dump — managed in the web ui)"
            : $"backups  : off   (managed in the web ui)");

        // --web [PORT] / IDNET_WEB were resolved at the top of Serve (the --dl switch depends on them).

        // Proxy trust list (--web-trust-proxy / IDNET_WEB_TRUST_PROXY, plan admin-public-exposure-hardening task 04): parsed HERE so a malformed entry fails startup like every other bad option (exit 2 + usage) and ONE parsed list serves both Kestrel hosts through WebOptions. Unset ⇒ null ⇒ no forwarded-headers middleware anywhere — byte-for-byte today's behavior.
        var trustEntries = TrustProxyArg.Entries(a, Environment.GetEnvironmentVariable(TrustProxyArg.EnvVar));
        IdNet.Server.Web.ProxyTrust? proxyTrust = null;
        if (trustEntries is not null)
        {
            try { proxyTrust = IdNet.Server.Web.ProxyTrust.Parse(trustEntries); }
            catch (FormatException ex) { ServerLog.Shutdown(); Console.Error.WriteLine(ex.Message + "\n" + Usage); return 2; } // flush the file log, then keep the raw usage echo on stderr — argument-validation surface next to --help
            if (webPort is null)
            {
                ServerLog.Warn("--web-trust-proxy: ignored — the web ui is off (start it with --web [PORT]); without a web host there is nothing to front, and forwarded headers stay untrusted");
            }
        }

        // --web-host / IDNET_WEB_HOST resolved at the top; with the web ui off there is nothing to bind, so say so once.
        if (webHost.Configured && webPort is null)
        {
            ServerLog.Warn($"{webHost.Source}: ignored — the web ui is off (start it with --web [PORT]); there is nothing to bind");
        }

        // SOCKS5 proxy on the mesh IP (plan server-socks5-proxy): constructed whether or not --web is on — proxy.json alone
        // decides whether it listens, so a configured proxy comes back at boot. It binds ONLY the embedded server node's
        // overlay IP: once Startup settles (Up + enabled), and again on every OverlayIpChanged. Never fatal — a failed
        // bind is logged and shown in its status; coordination is untouched.
        proxy = new IdNet.Server.Proxy.ProxyService(dataDir, server.SnapshotMembers, clients, publicAddress,
            reservedPorts: new[] { server.TcpPort, server.UdpPort, webPort }.OfType<int>(),
            log: (level, message) =>
            {
                switch (level)
                {
                    case LogLevel.Debug: ServerLog.Debug(message); break;
                    case LogLevel.Info: ServerLog.Info(message); break;
                    case LogLevel.Warn: ServerLog.Warn(message); break;
                    default: ServerLog.Error(message); break;
                }
            });
        _ = proxy.AttachServerNode(serverNode, cts.Token);

        // A join-link replacement (#197) rotates a connected device's identity: evict the old session and move the proxy
        // allow-list entry onto the new node id. Same synchronous, outside-the-lock event contract as ClientRevoked; the
        // subscription sits after the construction because the event only fires on an admin action.
        IdNet.Server.ClientIdentityRotation.Wire(clients, id => server.EvictMember(id), proxy, ServerLog.Warn);
        var pcfg = proxy.Config;
        var proxyParts = new List<string>();
        if (pcfg.Enabled)
        {
            proxyParts.Add($"socks5 port {pcfg.Port}");
        }

        if (pcfg.HttpEnabled)
        {
            proxyParts.Add($"http port {pcfg.HttpPort}");
        }

        ServerLog.Info(proxyParts.Count > 0
            ? $"proxy      : {string.Join(" + ", proxyParts)} on the mesh ip — binds once the server node is up  (managed in the web ui)"
            : "proxy      : off   (managed in the web ui)");

        // Public download endpoint (plan client-auto-update): /downloads/* is served by the web host below (issue #40 — loopback + mesh
        // listener, unauthenticated, outside the /api session gate). Disabled by default for manual runs; installer-managed units set
        // IDNET_DL=1 (+ dir). Artifacts live OUTSIDE <data> (backups tar the whole data dir — plan client-auto-update). The
        // --dl/--dl-dir flags and catalog were resolved above with the server wiring, which also builds the announcement provider.

        // Web control plane: static UI + REST + SSE over the registry contracts. The bind address defaults to
        // 127.0.0.1 (safe: admin access from outside normally goes through ssh -L) and only --web-host / IDNET_WEB_HOST
        // moves it — an explicit operator choice that earns a startup Warn. The server node's overlay listener is separate.
        // The server itself is the live INetworkRegistry; the admin side is the data-dir clients.json store — clients
        // are added and revoked ONLY here (plan SPLIT).
        // --web [PORT] / IDNET_WEB were resolved at the top of Serve (the proxy wiring's port check refuses the web port).
        if (webPort is int wp)
        {
            try
            {
                // Admin access is loopback by default and only widened by an explicit --web-host / IDNET_WEB_HOST; the Warn
                // below spells out that the UI still speaks plain HTTP when the bind leaves loopback.
                // Weak-code warning (plan admin-public-exposure-hardening task 01): only an OPERATOR-supplied code is judged — the
                // generated 128-bit hex below can never trip it. One leveled Warn at startup, non-fatal (hard-failing would break
                // existing units' restarts). The message carries the LENGTH only; the code itself never reaches a log line.
                var argvToken = GetVal(a, "--web-token"); // #211: argv is a leak channel (ps/proc) — the env var is not, so the Warn below is flag-only
                var suppliedToken = argvToken ?? Environment.GetEnvironmentVariable("IDNET_WEB_TOKEN");
                if (argvToken is not null)
                {
                    ServerLog.Warn("--web-token: the admin code passed in the command line is visible to every local process (ps, /proc) — prefer IDNET_WEB_TOKEN, or unset both and let the server generate a persisted 0600 code; the value itself is never logged.");
                }

                if (suppliedToken is { Length: < 16 })
                {
                    ServerLog.Warn($"--web-token: operator-supplied admin code is only {suppliedToken.Length} chars — use >=32 random" +
                        " characters, or unset --web-token/IDNET_WEB_TOKEN to get a generated strong one; continuing with the short code.");
                }

                var token = suppliedToken
                    ?? Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                // A generated code is never printed (every banner line masks it), so it must land somewhere the operator can read —
                // persisted now, the Warn under the banner names the path (plan server-ux-silent-state-traps task 01). An operator-supplied code never touches disk.
                var tokenFilePath = suppliedToken is null ? WriteWebTokenFile(dataDir, token) : null;
                // One-time join links (plan join-links): in-memory only, 10-min TTL, single-use — "Add device"
                // returns a link into this store instead of the config, and /join/… redeems from it.
                var joinLinks = new JoinLinkStore();
                // The download trio rides the ONE holder resolved with the server above — a single catalog lineage for
                // all three surfaces (endpoint, card, announcements). The publisher reloads that holder after every
                // successful publish/delete (plan release-upload-web-ui task 03), which is what makes an upload hot-swap
                // the announcement and the public index without a restart. No --dl ⇒ no holder ⇒ no publisher ⇒ the
                // write routes answer 503 and the card lists nothing.
                var dlPublisher = dlState is { } stp ? new IdNet.Server.Web.ReleasePublisher(dlDir, onChanged: stp.Reload, signingKeyPath: Path.Combine(dataDir, IdNet.Core.Updates.UpdateSigningKeyStore.FileName)) : null;
                // The built-in certificate service (spec #233) exists whenever the web ui is up: the TLS card must be able to
                // enable HTTPS on a server booted with no flag at all. Started below — after the web host — only when this boot's
                // resolved config asks for it. A service that cannot even be constructed degrades to the card answering 503;
                // coordination and the loopback admin ui are untouched (the graceful-degradation posture of every side subsystem).
                try
                {
                    tls = new IdNet.Server.Tls.TlsService(new IdNet.Server.Tls.TlsServiceOptions
                    {
                        DataDir = dataDir,
                        AcmeDirectoryUrl = tlsConfig.Staging ? Certes.Acme.WellKnownServers.LetsEncryptStagingV2 : Certes.Acme.WellKnownServers.LetsEncryptV2, // the CA the order goes to — the staging pair for a setup run
                        Email = tlsConfig.Email, // the ACME account contact resolved above (flag > env > settings.json)
                    });
                }
                catch (Exception ex) { ServerLog.Warn($"[tls] certificate service unavailable — {ex.Message} (TLS stays off this run; the admin ui is unaffected)"); }
                web = new IdNet.Server.Web.WebServer(new IdNet.Server.Web.WebOptions(wp, token, server, clients, joinLinks, ServerAddress: publicAddress, Backups: backups, DownloadsEnabled: dlEnabled, DownloadsDir: dlDir, DownloadsPublisher: dlPublisher, DownloadsState: dlState, UpdateSignPublicKey: updateSignPublicKey,
                    // The status surface (plan single-server-mesh-identity, merging server-mesh-web-ui task 03 + server-embedded-exit-node step 2.3): the ONE
                    // embedded node's state holder, read per request.
                    ServerNode: serverNode?.State, Proxy: proxy, Security: security, TrustProxy: proxyTrust, Settings: settings,
                    // The embedded node's id (loaded asynchronously) — the clients area never rotates that identity (#197).
                    ServerNodeId: () => serverNode?.NodeIdHex,
                    // Dashboard feed sources (plan sqlite-storage-and-server-dashboard task 09): the SAME store instances the persister loops
                    // own; each degrades independently to null when its open failed above — the endpoint then omits that half.
                    Dashboard: new IdNet.Server.Web.DashboardSources(metrics, hostSamples, dataDir),
                    // The public update source (plan #38 task 08) behind GET/PUT /api/downloads/source — null with --dl off (→ 503).
                    DownloadsSource: dlSource,
                    // The built-in Let's Encrypt card (spec #233): the service behind GET/PUT /api/tls + the SSE tls event, plus the
                    // deploy pin when --tls-domain / IDNET_TLS_DOMAIN set the domain — the card then renders read-only and PUT is 400.
                    Tls: tls,
                    TlsPinned: tlsConfig.Pinned && tlsConfig.Domain is { } pinnedDomain
                        ? new IdNet.Server.Web.TlsPinConfig(pinnedDomain, tlsConfig.Email)
                        : null)
                { Host = webHost.Address });
                // Boot-time wiring, before the listener opens (spec #233): the public https host serves the admin route
                // table — the very one the primary + mesh listeners map — so https://domain/, /join/ and /downloads/ are
                // the same control plane, not a 404 shell. The host takes its route snapshot when it binds, which is
                // never before here.
                if (tls is { } tlsRoutes)
                {
                    tlsRoutes.ConfigureRoutes = web.MapAdminRoutes;
                }

                web.Start();
                if (dlSource is { } meshRootSource)
                {
                    // The mesh root follows the listener (issue #40): bind / rebind / loss → dlSource.Changed → PushUpdate. Not on the way down —
                    // disposing the web host during shutdown must not broadcast a null announcement to members about to lose the server anyway.
                    web.MeshListenerChanged += () =>
                    {
                        if (!cts.IsCancellationRequested)
                        {
                            meshRootSource.MeshRootChanged();
                        }
                    };
                }

                ServerLog.Info($"web ui    : {web.BaseUrl}   admin code: {AdminToken.MaskToken(token)}"); // masked form only (plan admin-public-exposure-hardening task 01): these lines land in journald AND <data>/logs, which authed GET /api/logs serves back verbatim — the full code must never be written by the server.
                if (WebHostArg.IsLoopback(webHost.Address))
                {
                    ServerLog.Info($"            (remote access: ssh -L {wp}:127.0.0.1:{wp} <host>  then open http://127.0.0.1:{wp})"); // '<host>' is a literal the operator replaces — the loopback bind makes the tunnel the outside path
                }
                else
                {
                    var bindScope = WebHostArg.IsWildcard(webHost.Address) ? "all interfaces" : webHost.Address.ToString();
                    ServerLog.Warn($"{webHost.Source}: the admin ui is reachable beyond loopback (bound to {bindScope}) over plain HTTP — the admin code and any TOTP code travel unencrypted; put TLS in front (--web-trust-proxy) and keep 2FA + a strong admin code on");
                }
                ServerLog.Info("            (add/revoke clients here; 'add device' hands out a one-time join link — scan the QR or open it on the device)");
                if (tokenFilePath is not null)
                {
                    ServerLog.Warn($"token file  : {tokenFilePath}   generated admin code stored here (0600) — the full code is never shown in the log;" +
                        " --web-token / IDNET_WEB_TOKEN overrides the file and is never written to disk");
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
                        ServerLog.Error($"--web: cannot rebind the mesh listener on {ip}:{wp}: {ex.Message} — primary ui unaffected"); // named failure path → Error; was stderr, journald merged text unchanged.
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
                        ServerLog.Error($"--web: cannot bind the mesh listener on {overlayIp}:{wp}: {ex.Message} — primary ui unaffected"); // named failure path → Error; was stderr, journald merged text unchanged.
                    }
                }, cts.Token);
            }
            catch (Exception ex)
            {
                ServerLog.Error($"--web: cannot start the web ui: {ex.Message}"); // fatal startup failure → Error (was stderr; journald merged text unchanged). The finally below flushes before exit.
                return 1;
            }
        }

        // Built-in Let's Encrypt (spec #233 task 02): started AFTER the web host, so a public bind failure — the unprivileged
        // service user whose unit lacks CAP_NET_BIND_SERVICE, or an :80 a proxy already holds — can never keep the loopback
        // admin ui down. TlsService.Start never throws (the failure lands in its Error state, which /api/tls renders with the
        // repair hint); the catch is a belt for a future throw site, mapped to the same remediation and logged, never fatal.
        if (tlsConfig.Warning is { } tlsWarning)
        {
            ServerLog.Warn(tlsWarning);
        }

        if (tlsConfig.Requested && tls is { } tlsService && tlsConfig.Domain is { } tlsDomain)
        {
            if (proxyTrust is not null)
            {
                ServerLog.Warn($"{TlsArg.DomainFlag} + {TrustProxyArg.Flag}: both configured — the built-in TLS binds the public :443/:80 itself while --web-trust-proxy only trusts forwarded headers, so the two serve different clients. Nothing on :80 is reachable for the ACME HTTP-01 challenge while a proxy holds that port: front this server with the proxy OR with the built-in TLS, and drop whichever one is not serving the domain");
            }

            try
            {
                tlsService.Start(tlsDomain);
            }
            catch (Exception ex) // Start maps a bind failure into the error state itself; this guards a future throw site — either way the server keeps serving loopback
            {
                ServerLog.Error($"[tls] cannot start the built-in https host for {tlsDomain}: {ex.Message}   → {IdNet.Server.Web.TlsEndpoints.Remediation(ex, IdNet.Server.Tls.TlsService.DefaultRemediation)}");
            }

            ServerLog.Info(tlsService.State switch
            {
                IdNet.Server.Tls.TlsState.Issued issued => $"tls      : https://{issued.Domain}   certificate from {issued.Issuer} valid until {issued.NotAfter:u}  (auto-renewed + hot-swapped; the plain http admin ui on this host stays as it was)",
                IdNet.Server.Tls.TlsState.Issuing issuing => $"tls      : https://{issuing.Domain}   issuing a certificate (ACME HTTP-01 over :80) … watch the TLS card  (CA: {(tlsConfig.Staging ? "Let's Encrypt STAGING — not trusted by browsers by default" : "Let's Encrypt production")})",
                IdNet.Server.Tls.TlsState.Error error => $"tls      : ERROR for {tlsDomain} — {error.Message}   → {IdNet.Server.Web.TlsEndpoints.Remediation(error)}  (retries keep coming in the background; the admin ui on this host keeps serving)",
                _ => $"tls      : {tlsDomain} — the certificate service is not running  (check the TLS card / GET /api/tls)",
            });
        }

        if (dlEnabled) // dir + holder were resolved above with the server wiring — no second load here
        {
            // /downloads/* is mapped by the web host itself (issue #40) — loopback and mesh listener, outside the /api session gate; no separate listener.
            // dlEnabled implies the web host is up: --dl without --web exits 2 at the top, env-only IDNET_DL=1 without it runs with downloads off.
            ServerLog.Info($"downloads : {web!.BaseUrl}/downloads/   dir: {Path.GetFullPath(dlDir)}  (public — no auth; artifacts are public by design)");

            // What registration replies will announce (plan client-auto-update): one line so an operator sees whether clients get self-updates from this server, or why not. Snapshot of the holder's CURRENT at echo time — later publishes change what the next registration hears, not this line.
            var dlNow = dlState!.Current;
            if (dlNow.IsEmpty)
            {
                ServerLog.Info($"updates    : off   downloads enabled but no artifacts published in {Path.GetFullPath(dlDir)} — publishing from the web ui announces the next registration without a restart");
            }
            else if (dlSource!.EffectiveBaseUrl is not { } root0)
            {
                ServerLog.Info($"updates    : v{dlNow.Latest!.Version} ready, announced once the server node is up  (from its mesh address; set the public update source, or pin with {IdNet.Server.Web.PublicDownloadsSource.Flag}, to announce immediately)");
            }
            else
            {
                var origin0 = dlSource.Pinned ? $"pinned by {IdNet.Server.Web.PublicDownloadsSource.Flag}" : dlSource.Stored is not null ? "set in the web ui" : "mesh address";
                ServerLog.Info($"updates    : announcing v{dlNow.Latest!.Version} from {root0}  ({origin0})   stamped into every registration reply");
            }
        }

        ServerLog.Info("Ctrl+C to stop."); // last banner line — everything above it is now journald-identical AND in <data>/logs.
        try { Task.Delay(Timeout.Infinite, cts.Token).Wait(cts.Token); } catch (Exception e) when (e is AggregateException or OperationCanceledException) { }
    }
    finally
    {
        proxy?.DisposeAsync().AsTask().GetAwaiter().GetResult(); // its listener sits on the server node's overlay IP — close it (and its relays) before the node goes
        serverNode?.DisposeAsync().AsTask().GetAwaiter().GetResult(); // the node leaves the mesh first (server still up → clean PeerLeft), then the rest
        web?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        tls?.Dispose(); // the public :443/:80 hosts close with the admin hosts; <data>/tls/ (account key + cert) stays for the next boot
        security.Dispose(); // stops the session sweeper timer (no HTTP can be in flight any more once the web hosts are down)
        server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        trafficPersister?.Dispose(); // task 07 final flush: relaying stopped with the server, so this drains every delta taken up to the last frame (also covers a shutdown path where the CTS never fired); before ServerLog.Shutdown so persist warnings still land
        ServerLog.Shutdown(); // best-effort flush LAST: teardown above can still log through the wired callbacks; per-line AutoFlush already put accepted lines on disk — this drains any queue remainder.
    }
    return 0;
}

// ---- shared helpers ----------------------------------------------------------------
static string Short(string nodeIdHex) => nodeIdHex.Length >= 8 ? nodeIdHex[..8] : nodeIdHex;

// Display label: prefer the device hostname, fall back to a short node id when unknown.
static string Name(string? hostname, string nodeIdHex) => !string.IsNullOrEmpty(hostname) ? hostname : Short(nodeIdHex);
static string Lbl(MeshPresence p) => Name(p.Name, p.NodeIdHex);

static string? GetVal(string[] a, string flag) { for (int i = 0; i < a.Length - 1; i++) { if (a[i] == flag) { return a[i + 1]; } } return null; }
static int GetInt(string[] a, string flag, int def) => int.TryParse(GetVal(a, flag), out var v) ? v : def;
// Env fallbacks for service installs / manual runs (flags always win over env).
static int EnvInt(string name, int def) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : def;
static bool IsTruthyEnv(string name) => Environment.GetEnvironmentVariable(name) is string s && s is "1" or "true" or "yes" or "on";
// Optional port flag: absent = null; bare `--web` (or a non-numeric value) = the 8787 default.
static int? GetPortFlag(string[] a, string flag, int def = 8787)
{
    for (int i = 0; i < a.Length; i++)
    {
        if (a[i] == flag)
        {
            return i + 1 < a.Length && int.TryParse(a[i + 1], out var p) && p is >= 0 and <= 65535 ? p : def;
        }
    }

    return null;
}
static bool HasFlag(string[] a, string f) { foreach (var x in a) { if (x == f) { return true; } } return false; }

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

/// <summary>Raw entry collector for <c>--web-trust-proxy</c> / <code>IDNET_WEB_TRUST_PROXY</code> (plan
/// admin-public-exposure-hardening task 04): the flag is repeatable AND its values may be comma-separated; the env var
/// carries a comma-separated list and applies only when no flag occurrence exists (flags always win, repo convention).
/// Entries are trimmed, empties dropped. Returns null (= feature unset, no middleware) when nothing was configured —
/// including a bare <c>--web-trust-proxy ""</c> or an all-blank env value. IP/CIDR validation itself lives in
/// <see cref="IdNet.Server.Web.ProxyTrust.Parse"/>; internal so tests pin the collection rules directly.</summary>
internal static class TrustProxyArg
{
    internal const string Flag = "--web-trust-proxy";
    internal const string EnvVar = "IDNET_WEB_TRUST_PROXY";

    internal static List<string>? Entries(string[] a, string? envValue)
    {
        var raw = new List<string>();
        for (int i = 0; i < a.Length - 1; i++) // every occurrence, not just the first (repeatable)
        {
            if (a[i] == Flag)
            {
                raw.AddRange(a[i + 1].Split(','));
            }
        }

        if (raw.Count == 0 && !string.IsNullOrWhiteSpace(envValue))
        {
            raw.AddRange(envValue.Split(','));
        }

        var entries = raw.Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        return entries.Count > 0 ? entries : null;
    }
}

/// <summary>Resolution of the admin UI bind address (<c>--web-host</c> / <c>IDNET_WEB_HOST</c>): flag &gt; env &gt;
/// <c>127.0.0.1</c>. IP literals only — a hostname would need DNS before the web host can bind, and a typo must fail
/// startup with usage instead of quietly falling back to loopback. The loopback default is the security posture; any
/// other value (LAN address, <c>0.0.0.0</c>) is an explicit operator choice that earns one startup Warn because the
/// UI still speaks plain HTTP. Internal so tests pin the resolution rules without a process.</summary>
internal static class WebHostArg
{
    internal const string Flag = "--web-host";
    internal const string EnvVar = "IDNET_WEB_HOST";

    /// <summary>The resolved bind address plus why it was configured — <see cref="Source"/> is the flag/env token for
    /// messages, null on the default; <see cref="Error"/> is the usage line for a bad value (startup exits 2).</summary>
    internal sealed record Resolution(IPAddress Address, bool Configured, string? Source, string? Error);

    internal static Resolution Resolve(string[] a, string? envValue)
    {
        string? flagValue = null;
        var hasFlag = false;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != Flag)
            {
                continue;
            }

            hasFlag = true;
            flagValue = i + 1 < a.Length ? a[i + 1] : null; // the next token is the value — another flag is not consumed specially; parsing then reports it
            break;
        }

        if (hasFlag)
        {
            if (flagValue is null)
            {
                return new(IPAddress.Loopback, true, Flag, $"error: {Flag} needs a HOST argument");
            }

            return IPAddress.TryParse(flagValue, out var fromFlag)
                ? new(fromFlag, true, Flag, null)
                : new(IPAddress.Loopback, true, Flag, $"error: {Flag} '{flagValue}' is not an IP address");
        }

        var env = envValue?.Trim();
        if (!string.IsNullOrEmpty(env))
        {
            return IPAddress.TryParse(env, out var fromEnv)
                ? new(fromEnv, true, EnvVar, null)
                : new(IPAddress.Loopback, true, EnvVar, $"error: {EnvVar} '{env}' is not an IP address");
        }

        return new(IPAddress.Loopback, false, null, null);
    }

    /// <summary>True for <c>127.0.0.0/8</c> and <c>::1</c> — the values the ssh -L banner hint still applies to. The
    /// explicit 127/8 clause states the whole rule rather than depending on the platform helper's current scope.</summary>
    internal static bool IsLoopback(IPAddress address) =>
        IPAddress.IsLoopback(address)
        || (address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] == 127);

    /// <summary>True for the any-addresses (<c>0.0.0.0</c> / <c>::</c>): the main listener then covers every local address,
    /// so the mesh endpoint needs no second Kestrel host. Only ever a configured value — never the default.</summary>
    internal static bool IsWildcard(IPAddress address) =>
        address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
}

/// <summary>Resolution of the built-in Let's Encrypt config (spec #233 task 02). The deploy pins win: <c>--tls-domain</c> /
/// <c>--tls-email</c> / <c>--tls-ca-staging</c> beat <c>IDNET_TLS_DOMAIN</c> / <c>IDNET_TLS_EMAIL</c> /
/// <c>IDNET_TLS_CA_STAGING</c>, which beat what the TLS card persisted in <c>&lt;data&gt;/settings.json</c>
/// (<c>tlsDomain</c> / <c>tlsEmail</c> / <c>tlsEnabled</c>) — with no flag and no env, a complete persisted triple
/// auto-enables HTTPS at the next boot (that is what "enable it in the web ui" means for a restart).
/// <para>Rules, same shape as every other option: TLS rides on the web ui (the https host serves its route table, and its api
/// is what manages the feature), so a <c>--tls-domain</c> flag without <c>--web</c> is a bad option; enabling needs an ACME
/// contact, so a <c>--tls-domain</c> flag with no email anywhere is a bad option too — both <b>exit 2 with the usage echo</b>
/// (spec AC). A flag/env value that does not parse is likewise an error: a typo in a deploy pin must never silently mean
/// "TLS off". The env pair and settings.json take the mild path — an installed unit must not restart-loop over a
/// half-configured card, so those boot with TLS off and one Warn naming what is missing (the <c>IDNET_DL=1</c> precedent).
/// A domain coming from a flag or the env also PINS the config: <see cref="Config.Pinned"/> makes the card read-only and
/// <c>PUT /api/tls</c> a 400. A malformed value inside settings.json is not an error but reads as unset — the same stance
/// <see cref="SettingsStore"/> takes on garbage it cannot type.</para>
/// <remarks>Internal so the precedence matrix is pinned by tests without spawning the server.</remarks>
internal static class TlsArg
{
    internal const string DomainFlag = "--tls-domain";
    internal const string EmailFlag = "--tls-email";
    internal const string StagingFlag = "--tls-ca-staging";
    internal const string DomainEnvVar = "IDNET_TLS_DOMAIN";
    internal const string EmailEnvVar = "IDNET_TLS_EMAIL";
    internal const string StagingEnvVar = "IDNET_TLS_CA_STAGING";

    /// <summary>The resolved boot posture. <see cref="Requested"/> = bind the public https host for
    /// <see cref="Domain"/> after the web host comes up; <see cref="Pinned"/> = the domain came from a flag/env, so the
    /// deploy value outranks settings.json and the api treats it read-only; <see cref="Warning"/> is the "asked for TLS,
    /// booting without it" line for a non-fatal gap (null when there is nothing to say).</summary>
    internal sealed record Config(bool Requested, string? Domain, string? Email, bool Staging, bool Pinned, string? Warning);

    /// <param name="a">The raw arguments (the flags are scanned here, like <see cref="WebHostArg"/>).</param>
    /// <param name="domainEnv">The raw <see cref="DomainEnvVar"/> value, if set.</param>
    /// <param name="emailEnv">The raw <see cref="EmailEnvVar"/> value, if set.</param>
    /// <param name="stagingEnv"><c>IDNET_TLS_CA_STAGING</c> read as truthy by the caller's <c>IsTruthyEnv</c>.</param>
    /// <param name="webEnabled">Whether <c>--web</c> / <c>IDNET_WEB</c> resolved to a running web host (TLS needs it).</param>
    /// <param name="enabledSetting"><c>tlsEnabled</c> from settings.json — null when the card never touched it.</param>
    /// <param name="domainSetting"><c>tlsDomain</c> from settings.json.</param>
    /// <param name="emailSetting"><c>tlsEmail</c> from settings.json.</param>
    internal static (Config Config, string? Error) Resolve(
        string[] a, string? domainEnv, string? emailEnv, bool stagingEnv, bool webEnabled,
        bool? enabledSetting, string? domainSetting, string? emailSetting)
    {
        var staging = Flag(a, StagingFlag).Present || stagingEnv;
        var (hasDomain, domainFlag) = Flag(a, DomainFlag);
        var (hasEmail, emailFlag) = Flag(a, EmailFlag);
        if (hasDomain && domainFlag is null)
        {
            return (Off(staging), $"error: {DomainFlag} needs a DOMAIN argument (e.g. {DomainFlag} vpn.example.com)");
        }

        if (hasEmail && emailFlag is null)
        {
            return (Off(staging), $"error: {EmailFlag} needs an EMAIL argument (e.g. {EmailFlag} ops@example.com)");
        }

        // Domain: flag > env > settings.json. A flag/env value must parse (a typo must not read as "TLS off"); a settings
        // value that does not parse is simply not a domain — the card shows it empty and the persisted request degrades to a Warn.
        string? domain = null;
        var pinned = false;
        if (hasDomain)
        {
            domain = TlsEndpoints.TryNormalizeDomain(domainFlag);
            if (domain is null)
            {
                return (Off(staging), $"error: {DomainFlag} '{domainFlag}' is not {TlsEndpoints.DomainHint}");
            }

            pinned = true;
        }
        else if (Trim(domainEnv) is { } envDomain)
        {
            domain = TlsEndpoints.TryNormalizeDomain(envDomain);
            if (domain is null)
            {
                return (Off(staging), $"error: {DomainEnvVar} '{envDomain}' is not {TlsEndpoints.DomainHint}");
            }

            pinned = true;
        }
        else
        {
            domain = TlsEndpoints.TryNormalizeDomain(domainSetting);
        }

        // Email: same precedence, same strictness split.
        string? email = null;
        if (hasEmail)
        {
            if (!TlsEndpoints.IsContactEmail(emailFlag))
            {
                return (Off(staging), $"error: {EmailFlag} '{emailFlag}' is not {TlsEndpoints.EmailHint}");
            }

            email = emailFlag!.Trim();
        }
        else if (Trim(emailEnv) is { } envEmail)
        {
            if (!TlsEndpoints.IsContactEmail(envEmail))
            {
                return (Off(staging), $"error: {EmailEnvVar} '{envEmail}' is not {TlsEndpoints.EmailHint}");
            }

            email = envEmail;
        }
        else if (TlsEndpoints.IsContactEmail(emailSetting))
        {
            email = emailSetting!.Trim();
        }

        // Who asked for TLS this boot — a deploy pin always asks, the stored switch asks when nothing is pinned.
        var wanted = pinned || enabledSetting == true;
        if (!wanted)
        {
            return (new Config(false, domain, email, staging, false, null), null);
        }

        var source = pinned ? (hasDomain ? DomainFlag : DomainEnvVar) : SettingsStore.TlsEnabledKey;
        var off = new Config(false, domain, email, staging, pinned, null);
        if (!webEnabled)
        {
            // The one rule the flag path may not degrade: the operator typed it, so name the mistake and stop (the --dl rule).
            var why = "the built-in https host serves the web ui and its api is what manages TLS";
            return hasDomain
                ? (off, $"error: {DomainFlag} needs --web — start the web ui with --web [PORT]; {why}")
                : (off with { Warning = $"{source}: TLS stays off — the web ui is off, so start it with --web [PORT]; {why}" }, null);
        }

        // Each gap names where THIS source closes it — a deploy pin is fixed in the unit file, a card half-saved from the
        // browser is finished in the browser.
        if (email is null)
        {
            var why = "no ACME contact email — Let's Encrypt reaches the operator about this certificate there";
            if (hasDomain)
            {
                return (off, $"error: {DomainFlag} needs a contact email — pass {EmailFlag} EMAIL or set {EmailEnvVar}; Let's Encrypt reaches the operator about this certificate there");
            }

            var where = pinned
                ? $"set {EmailEnvVar} / {EmailFlag}"
                : $"settings.json has no usable {SettingsStore.TlsEmailKey} — save the contact in the web ui's TLS card, or set {EmailEnvVar} / {EmailFlag}";
            return (off with { Warning = $"{source}: TLS stays off — {why}; {where}" }, null);
        }

        if (domain is null)
        {
            // Only the stored request can land here (a flag/env domain always parses first): settings.json has no usable tlsDomain.
            return (off with { Warning = $"{source}: TLS stays off — settings.json has no usable {SettingsStore.TlsDomainKey}; save the domain in the web ui's TLS card" }, null);
        }

        return (new Config(true, domain, email, staging, pinned, null), null);
    }

    private static Config Off(bool staging) => new(false, null, null, staging, false, null);

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>The flag's presence plus its value (the next token, as <see cref="WebHostArg"/> reads it). A missing value
    /// yields <c>Present: true, Value: null</c> and the caller turns that into the usage error — which includes a value
    /// that is really the NEXT flag (<c>--tls-domain --tls-email …</c>): no tls flag value starts with <c>--</c>, so a
    /// swallowed flag reads as "no argument given", the precise message, not as a bizarre domain.</summary>
    private static (bool Present, string? Value) Flag(string[] a, string flag)
    {
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] == flag)
            {
                var value = i + 1 < a.Length ? a[i + 1] : null;
                return (true, value is { } v && v.StartsWith("--", StringComparison.Ordinal) ? null : value);
            }
        }

        return (false, null);
    }
}

