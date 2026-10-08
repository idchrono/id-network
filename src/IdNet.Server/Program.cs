using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Protocol;
using IdNet.Server.Backup;
using IdNet.Server.Net;
using IdNet.Core;

// idnet-server — the coordination + relay server (Linux, VPS). Clients are managed ONLY through the embedded web
// UI (plan SPLIT): "Add device" mints a per-client node keypair (the device's identity), stores the record in
// clients.json and hands the operator the one-time client config (node key + the network's shared PSK). The client
// binaries are separate: `idnet-client-linux` (src/IdNet.Client.Linux — the Linux client, also a headless service)
// and Android (src/IdNet.Client.Droid).

const string Usage = """
    idnet-server — lightweight self-hosted mesh VPN, server side (Linux)

      idnet-server [--tcp PORT] [--udp PORT] (--psk-hex HEX | --psk-file PATH)
                    [--data DIR] [--networks PATH] [--verbose] [--public-ip IP]
                    [--web [PORT]] [--web-token TOKEN]

      --psk-hex/--psk-file   the "default" network's shared PSK — that network's authorization + stealth key
                                (env IDNET_PSK_HEX / IDNET_PSK_FILE); absent, a private one is minted.
        --data DIR             data directory holding networks.json + clients.json (env IDNET_DATA_DIR, default ./data)
       --networks PATH        networks.json at an explicit path (default <data>/networks.json)
       --web [PORT]           embedded admin UI (default port 8787). Binds 127.0.0.1 only — it never binds a public
                                or mesh interface, so admin access from outside goes through ssh -L. The admin code is
                                printed on startup (or set via --web-token / env IDNET_WEB_TOKEN). Clients are added/revoked here.
        --public-ip IP         pin the server's WAN address for new client configs + join links (env
                               IDNET_PUBLIC_IP). Auto-detection (IP-echo, then the observed client UDP source) runs
                               regardless, but a pin always wins — the escape hatch for VPN / CGNAT / multiple egress.
        --verbose              per-connection + UDP counter diagnostics ([diag] lines)

       Service installs and manual runs are env-driven too (flags above always win): IDNET_TCP_PORT, IDNET_UDP_PORT
       (7443), IDNET_DATA_DIR, IDNET_PSK_HEX / IDNET_PSK_FILE, IDNET_WEB (0/1), IDNET_WEB_PORT (8787),
        IDNET_WEB_TOKEN, IDNET_PUBLIC_IP, IDNET_VERBOSE (0/1).

         Internet exit is a CLIENT role: run `idnet-client-linux --exit-node` on any host to advertise it as the mesh's
       gateway — the server itself never joins the mesh.
    """;

// This is the SERVER binary: with no arguments it just serves (service installs may be env-driven instead). The bare flags
// form below is the normal invocation; "serve" stays as an alias. -h/--help and -v/--version are the other entries.
if (args.Length == 0)
{
    return Serve(args);
}

var serveArgs = args[0] == "serve" ? args[1..] : args;

switch (args[0])
{
    case "serve":
    case "--tcp":
    case "--udp":
    case "--psk-hex":
    case "--psk-file":
    case "--data":
    case "--networks":
    case "--web":
    case "--public-ip":
    case "--verbose": return Serve(serveArgs);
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
    // Flags win; service installs and manual runs can set IDNET_* env vars instead.
    int tcp = GetInt(a, "--tcp", EnvInt("IDNET_TCP_PORT", 7443));
    int udp = GetInt(a, "--udp", EnvInt("IDNET_UDP_PORT", 7443));
    // The shared PSK is the default network's authorization + stealth key: every client of that network proves
    // itself with it (the MAC). Clients are admitted by their node key (minted in the web UI), so a fresh server can
    // run without a PSK — a private one is minted for the default network.
    byte[] psk;
    try { psk = LoadPsk(GetVal(a, "--psk-hex"), GetVal(a, "--psk-file")) ?? MintPrivatePsk(); }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message + "\n" + Usage); return 2; }

    // Data directory: networks.json + clients.json live here (plan SPLIT). --data / IDNET_DATA_DIR, default ./data.
    var dataDir = GetVal(a, "--data") ?? Environment.GetEnvironmentVariable("IDNET_DATA_DIR") ?? "./data";
    try { Directory.CreateDirectory(dataDir); }
    catch (Exception ex) { Console.Error.WriteLine($"cannot create data directory '{dataDir}': {ex.Message}\n"); return 2; }
    var clientsPath = Path.Combine(dataDir, "clients.json");

    // Hosted networks: the store is always present (the web UI needs a real INetworkAdmin); without an existing file
    // it is a single-network deployment — the PSK IS the default network — and the file appears on the first web-UI
    // mutation. --networks keeps an explicit path; the file's "default" row (if present) wins over --psk for that
    // network only.
    NetworkStore store;
    IReadOnlyList<HostedNetwork> networks;
    try
    {
        var networksPath = GetVal(a, "--networks") ?? Path.Combine(dataDir, "networks.json");
        store = new NetworkStore(networksPath, psk, tcp, udp);
        networks = store.Snapshot();
    }
    catch (Exception ex) { Console.Error.WriteLine($"networks store: {ex.Message}\n" + Usage); return 2; }

    // Configured clients (plan SPLIT T1/T6, revised): created ONLY through the web UI. A client's identity is its
    // node key (a server-generated X25519 pair); its authorization + stealth key is the shared NETWORK PSK, resolved
    // from the networks store and stamped into the generated config.
    var clients = new ClientStore(clientsPath, tcp, udp, id => store.Snapshot().First(n => n.Id == id).Psk);

    // In-server backups (plan container-deploy): the server snapshots its own data directory on a schedule —
    // a tar.gz of the whole dir (every network's PSK + all client records). The web UI (when up) is the
    // management surface; the same binary serves the plain deploy, so the feature is always constructed.
    var backups = new BackupService(dataDir, log: m => Console.WriteLine(m));


    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    IdNet.Server.Web.WebServer? web = null;

    var verbose = HasFlag(args, "--verbose") || IsTruthyEnv("IDNET_VERBOSE"); // per-connection + UDP counter diagnostics for debugging reachability/NAT issues
    // The server's own WAN address (plan auto-server-address): pin (--public-ip / IDNET_PUBLIC_IP) > http echo >
    // observed client UDP source; null = the request's Host header (the pre-feature fallback, warned about in the ui).
    var pinnedIp = GetVal(a, "--public-ip") ?? Environment.GetEnvironmentVariable("IDNET_PUBLIC_IP");
    PublicAddress publicAddress;
    try { publicAddress = PublicAddress.Create(pinnedIp, diag: verbose ? m => Console.WriteLine($"[diag] {m}") : null); }
    catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message + "\n" + Usage); return 2; }
    publicAddress.Changed += () => Console.WriteLine($"[net] server ip: {publicAddress.Current} (source: {publicAddress.Source}) — stamped into new client configs and join links");
    publicAddress.StartRefreshLoop(cts.Token);
    // Per-client identity (plan SPLIT T2, revised): the server admits web-UI clients by their record — not revoked,
    // pubkey matches, MAC verifies against the network PSK. Stealth is per-network (the shared PSK), so no per-client
    // boxes to maintain. Revoking one evicts its live session (R7); the next (re)register is refused as revoked.
    var server = new CoordinationServer(networks, tcp, udp,
        diag: verbose ? m => Console.WriteLine($"[diag] {m}") : null,
        clientLookup: clients.FindByNodeId,
        persistAssignedIp: clients.SetAssignedIp,
        assignedIps: clients.GetAssignedIps,
        endpointObserved: publicAddress.Observe);
    bool multiNet = networks.Count > 1;
    server.PresenceChanged += p =>
    {
        var net = multiNet && !string.IsNullOrEmpty(p.NetworkId) ? p.NetworkId + "/" : ""; // label joins by network once there is more than one
        Console.WriteLine(p.Joined ? $"[mesh] + {net}{Lbl(p)} joined  ({p.OverlayIp}){(string.IsNullOrEmpty(p.Version) ? "" : $" v{p.Version}")}" : $"[mesh] - {net}{Lbl(p)} left");
    };
    server.RegistrationRefused += r => Console.WriteLine(
        $"[mesh] ! refused from {r.RemoteAddress} node={Short(r.NodeIdHex)} host='{Name(r.Hostname, r.NodeIdHex)}' net='{r.NetworkId}': {r.Reason}");
    clients.ClientRevoked += e =>
    {
        server.EvictMember(e.NetworkId, e.NodeIdHex); // drop the live session (R7); the next (re)register is refused as revoked
        Console.WriteLine($"[mesh] ! client {e.ClientId} ({e.NodeIdHex[..Math.Min(8, e.NodeIdHex.Length)]}) revoked — live session evicted");
    };

    try
    {
        server.Start();
        Console.WriteLine($"idnet-server v{AppVersion.Current} listening  control(tcp)=:{server.TcpPort}  data(udp)=:{server.UdpPort}");
        foreach (var n in networks)
        {
            Console.WriteLine($"network    : '{n.Id}' — {n.Name}  subnet={n.Subnet}");
        }

        Console.WriteLine($"data dir   : {Path.GetFullPath(dataDir)}  (networks.json, clients.json — both are managed in the web ui)");
        // Echo the key actually in use: every "membership MAC mismatch" rejection means client ≠ this value, so printing it
        // here turns a guessing game into a visual diff. Keep in mind it lands in terminal scrollback / journal.
        // (Other networks' PSKs live in the networks file only — not printed.)
        Console.WriteLine($"psk in use : {server.PskHex}   (network 'default')");
        Console.WriteLine($"server ip  : {(publicAddress.Current ?? "(not detected — new configs fall back to the request host; pin with --public-ip)")}   (source: {publicAddress.Source})");

        // Backups (plan container-deploy): start the schedule loop under the main CTS and echo the persisted
        // settings — the web ui (when up) edits them; the loop re-reads the config every pass.
        _ = Task.Run(() => backups.RunAsync(cts.Token), cts.Token);
        var bcfg = backups.Config;
        Console.WriteLine(bcfg.Enabled
            ? $"backups  : every {bcfg.IntervalHours} h, keep {bcfg.Keep} → {backups.BackupDirectory}  (a full credential dump — managed in the web ui)"
            : $"backups  : off   (managed in the web ui)");

        // Web control plane: static UI + REST + SSE over the registry contracts. The bind address is fixed at
        // 127.0.0.1 — it must never bind a public or mesh interface; admin access from outside goes through ssh -L.
        // The server itself is the live INetworkRegistry; the admin side is the data-dir stores (networks.json +
        // clients.json) — clients are added and revoked ONLY here (plan SPLIT).
        // --web [PORT] wins; else the env var IDNET_WEB=1 enables it (port from IDNET_WEB_PORT, default 8787).
        int? webPort = GetPortFlag(a, "--web");
        if (webPort is null && IsTruthyEnv("IDNET_WEB"))
        {
            webPort = EnvInt("IDNET_WEB_PORT", 8787);
        }

        if (webPort is int wp)
        {
            try
            {
                // Admin access is loopback-only and deliberately not configurable: the web UI binds 127.0.0.1 (ssh -L
                // from outside) and must never bind a public or mesh interface.
                var token = GetVal(a, "--web-token") ?? Environment.GetEnvironmentVariable("IDNET_WEB_TOKEN")
                    ?? Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                // One-time join links (plan join-links): in-memory only, 10-min TTL, single-use — "Add device"
                // returns a link into this store instead of the config, and /join/… redeems from it.
                var joinLinks = new JoinLinkStore();
                web = new IdNet.Server.Web.WebServer(new IdNet.Server.Web.WebOptions(wp, token, server, store, clients, joinLinks, ServerAddress: publicAddress, Backups: backups));
                web.Start();
                Console.WriteLine($"web ui    : {web.BaseUrl}   admin code: {token}");
                Console.WriteLine("            (add/revoke clients here; 'add device' hands out a one-time join link — scan the QR or open it on the device)");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"--web: cannot start the web ui: {ex.Message}");
                return 1;
            }
        }

        Console.WriteLine("Ctrl+C to stop.");
        try { Task.Delay(Timeout.Infinite, cts.Token).Wait(cts.Token); } catch (Exception e) when (e is AggregateException or OperationCanceledException) { }
    }
    finally
    {
        web?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        server.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    return 0;
}

// ---- shared helpers ----------------------------------------------------------------
static string Short(string nodeIdHex) => nodeIdHex.Length >= 8 ? nodeIdHex[..8] : nodeIdHex;

// Display label: prefer the device hostname, fall back to a short node id when unknown.
static string Name(string? hostname, string nodeIdHex) => !string.IsNullOrEmpty(hostname) ? hostname : Short(nodeIdHex);
static string Lbl(MeshPresence p) => Name(p.Name, p.NodeIdHex);

/// <summary>The default network's shared PSK (authorization + stealth key for that network's clients). Returns null
/// when none is supplied — the caller then mints a private one (a fresh server whose clients all come from the web UI
/// needs no shared secret). A supplied-but-bad value still throws (an operator error that must fail loud, not silently regenerate).</summary>
static byte[]? LoadPsk(string? hexArg, string? fileArg)
{
    var hex = hexArg ?? Environment.GetEnvironmentVariable("IDNET_PSK_HEX");
    if (!string.IsNullOrEmpty(hex))
    {
        return Convert.FromHexString(hex.Trim());
    }

    var path = fileArg ?? Environment.GetEnvironmentVariable("IDNET_PSK_FILE");
    if (path is not null)
    {
        // PSK files are ASCII hex everywhere in this repo (every script writes `openssl rand -hex 32`):
        // hex-decode so --psk-file/IDNET_PSK_FILE yields the SAME bytes as --psk-hex and a client config's pskHex.
        // (Reading the raw file bytes used to make the container exit flow's server PSK differ from every client's.)
        var text = File.ReadAllText(path).Trim();
        try { return Convert.FromHexString(text); }
        catch (FormatException) { throw new ArgumentException($"PSK file '{path}' is not a valid hex string (expected ASCII hex, e.g. `openssl rand -hex 32`)"); }
    }
    return null;
}

static byte[] MintPrivatePsk()
{
    Console.Error.WriteLine("note: no PSK supplied — minted a private one for the 'default' network. Clients join with configs generated in the web ui (they carry this value).");
    return System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
}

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

