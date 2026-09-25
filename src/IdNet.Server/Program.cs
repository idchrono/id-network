using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using IdNet.Core;
using IdNet.Server;

// idnet-server — the coordination + relay server (Linux, VPS). Clients are managed ONLY through the embedded web
// UI (plan SPLIT): "Add device" mints a per-client node keypair (the device's identity), stores the record in
// clients.json and hands the operator the one-time client config (node key + the network's shared PSK). The client
// binaries are separate: `idnet-desktop` (src/IdNet.Client — the Linux client, also a headless service)
// and Android (src/IdNet.Droid).

const string Usage = """
    idnet-server — lightweight self-hosted mesh VPN, server side (Linux)

      idnet-server [--tcp PORT] [--udp PORT] (--psk-hex HEX | --psk-file PATH)
                    [--data DIR] [--networks PATH] [--exit-node [--gateway-key PATH]] [--verbose] [--public-ip IP]
                    [--web [PORT]] [--web-token TOKEN]

      --psk-hex/--psk-file   the "default" network's shared PSK — that network's authorization + stealth key
                               (env IDNET_PSK_HEX / IDNET_PSK_FILE); absent, a private one is minted.
      --data DIR             data directory holding networks.json + clients.json + dns.json (env IDNET_DATA_DIR, default ./data)
      --networks PATH        networks.json at an explicit path (default <data>/networks.json)
      --web [PORT]           embedded admin UI (default port 8787). Binds 127.0.0.1; with --exit-node it ALSO
                               binds the gateway's overlay IP (mesh members reach it over the overlay). It never
                               binds a public interface — that is not configurable. The admin code is printed on
                               startup (or set via --web-token / env IDNET_WEB_TOKEN). Clients are added/revoked here.
       --public-ip IP         pin the server's WAN address for new client configs + join links (env
                              IDNET_PUBLIC_IP). Auto-detection (IP-echo, then the observed client UDP source) runs
                              regardless, but a pin always wins — the escape hatch for VPN / CGNAT / multiple egress.
        --exit-node            the server also joins its own mesh as an advertised gateway (needs root/CAP_NET_ADMIN)
       --verbose              per-connection + UDP counter diagnostics ([diag] lines)

      Service installs and manual runs are env-driven too (flags above always win): IDNET_TCP_PORT, IDNET_UDP_PORT
      (7443), IDNET_DATA_DIR, IDNET_PSK_HEX / IDNET_PSK_FILE, IDNET_WEB (0/1), IDNET_WEB_PORT (8787),
      IDNET_WEB_TOKEN, IDNET_PUBLIC_IP, IDNET_EXIT_NODE (0/1), IDNET_GATEWAY_KEY, IDNET_VERBOSE (0/1).

      DNS (zone 'idnet.', foreign-name DoH/upstream) is configured in the web ui — it persists to dns.json in the
      data dir. With --exit-node the endpoint (the gateway's overlay IP) is served to default-network members at
      registration; without a gateway no endpoint is served (a warning shows in the web ui).

      Exit node: with --exit-node the server itself advertises the gateway and enables forwarding + MASQUERADE, so
     any member gets internet with `idnet-desktop --config FILE --full-tunnel`. Full tunnel needs an advertised
     gateway in the mesh.
    """;

// This is the SERVER binary: with no arguments it just serves (service installs may be env-driven instead). The bare flags
// form below is the normal invocation; "serve" stays as an alias. -h/--help and -v/--version are the other entries.
if (args.Length == 0) return Serve(args);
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
    case "--exit-node":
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
    bool exitNode = HasFlag(a, "--exit-node") || IsTruthyEnv("IDNET_EXIT_NODE");
    var gwKeyPath = GetVal(a, "--gateway-key") ?? Environment.GetEnvironmentVariable("IDNET_GATEWAY_KEY") ?? "/var/lib/idnet/server-gateway-key.json";
    // The shared PSK is the default network's authorization + stealth key: every client of that network proves
    // itself with it (the MAC), including the built-in exit node. Clients are admitted by their node key (minted in
    // the web UI), so a fresh server can run without a PSK — a private one is minted for the default network.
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
        // The exit node must use the SAME PSK the server uses for stealth crypto. When networks.json already
        // exists (a restart), its persisted default-network PSK wins over a freshly minted one — otherwise the
        // gateway seals with a key the server cannot open and the registration silently drops.
        psk = networks.First(n => n.Id == NetworkInfo.DefaultNetworkId).Psk;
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


    // DNS (plan server-controlled-dns): the server is the mesh's single DNS authority — settings live in dns.json
    // (web UI is the sole editor; sane defaults on a fresh install) and the runtime listener is owned by a
    // DnsController so the web UI can toggle/rebind it without a restart.
    DnsStore dnsStore;
    try { dnsStore = new DnsStore(Path.Combine(dataDir, "dns.json")); }
    catch (Exception ex) { Console.Error.WriteLine($"dns store: {ex.Message}\n"); return 2; }

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    // Exit-node mode: the server also joins its own mesh as an advertised gateway (own identity + TUN), so members can
    // route ALL traffic through this host with `up --full-tunnel` — no separate gateway process needed. Needs root/CAP_NET_ADMIN.
    LinuxTun? gwTun = null; MeshNode? gwNode = null;
    IdNet.Server.Web.WebServer? web = null; IPAddress? overlayIp = null;
    if (exitNode)
        try { gwTun = new LinuxTun("idnetgw%d"); }
        catch (Exception ex) { Console.Error.WriteLine($"--exit-node needs a TUN device: {ex.Message}\n(run as root or grant CAP_NET_ADMIN, or drop --exit-node)"); return 1; }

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
    // The served DNS endpoint (the gateway's overlay IP + the configured port) is resolved lazily — it depends on
    // the controller's live listener state AND the gateway's registration, both of which settle after this ctor.
    DnsController? dnsCtl = null;
    DnsEndpoint? EndpointFor(string networkId) =>
        networkId == NetworkInfo.DefaultNetworkId && dnsCtl is not null
            ? dnsCtl.EndpointFor(dnsStore.Current)
            : null; // the built-in gateway joins the default network only — other networks get no DNS for now
    var server = new CoordinationServer(networks, tcp, udp,
        diag: verbose ? m => Console.WriteLine($"[diag] {m}") : null,
        clientLookup: clients.FindByNodeId,
        persistAssignedIp: clients.SetAssignedIp,
        assignedIps: clients.GetAssignedIps,
        endpointObserved: publicAddress.Observe,
        dnsEndpoint: EndpointFor);
    dnsCtl = new DnsController(server, verbose ? m => Console.WriteLine($"[diag] {m}") : null);
    server.GatewayPresenceChanged += netId =>
    {
        // The endpoint IS the gateway's overlay IP — a (re)registration or departure may have moved/dropped it.
        var ep = EndpointFor(netId);
        server.SendToNetwork(netId, new DnsPolicy { Dns = ep });
        Console.WriteLine(ep is null
            ? $"[dns] policy: no endpoint served to network '{netId}' (DNS off, listener down, or no gateway) — pushed to members"
            : $"[dns] policy: endpoint {ep.Ip}:{ep.Port} served to network '{netId}' — pushed to members");
    };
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
            Console.WriteLine($"network    : '{n.Id}' — {n.Name}  subnet={n.Subnet}");
        Console.WriteLine($"data dir   : {Path.GetFullPath(dataDir)}  (networks.json, clients.json, dns.json — clients and dns are managed in the web ui)");
        // Echo the key actually in use: every "membership MAC mismatch" rejection means client ≠ this value, so printing it
        // here turns a guessing game into a visual diff. Keep in mind it lands in terminal scrollback / journal.
        // (Other networks' PSKs live in the networks file only — not printed.)
        Console.WriteLine($"psk in use : {server.PskHex}   (network 'default')");
        Console.WriteLine($"server ip  : {(publicAddress.Current ?? "(not detected — new configs fall back to the request host; pin with --public-ip)")}   (source: {publicAddress.Source})");

        // Start (or keep stopped) the DNS listener from the persisted settings. A bind failure is a WARNING, not a
        // fatal error: the mesh serves fine without DNS, and the operator fixes the port in the web ui. The endpoint
        // itself is pushed to members when the gateway registers (GatewayPresenceChanged below).
        var dnsErr = dnsCtl.Apply(dnsStore.Current);
        if (dnsErr is not null)
            Console.Error.WriteLine($"warning: {dnsErr} — DNS is down; the mesh keeps serving, fix the port in the web ui");
        else if (dnsStore.Current.Enabled)
            Console.WriteLine($"dns       : udp :{dnsCtl.Port}  zone '{DnsServer.Zone}.'  (endpoint is pushed to members once the gateway registers)");

        // Backups (plan container-deploy): start the schedule loop under the main CTS and echo the persisted
        // settings — the web ui (when up) edits them; the loop re-reads the config every pass.
        _ = Task.Run(() => backups.RunAsync(cts.Token), cts.Token);
        var bcfg = backups.Config;
        Console.WriteLine(bcfg.Enabled
            ? $"backups  : every {bcfg.IntervalHours} h, keep {bcfg.Keep} → {backups.BackupDirectory}  (a full credential dump — managed in the web ui)"
            : $"backups  : off   (managed in the web ui)");

        if (exitNode)
        {
            var gwKp = KeyPair.LoadOrCreate(gwKeyPath);
            // The exit node is a per-client device like any other: its (server-generated, persisted) gateway keypair is
            // registered in clients.json idempotently, then it registers over the control channel like a web-UI client.
            try { clients.EnsureClient(NetworkInfo.DefaultNetworkId, "exit-node", Identity.Display(gwKp.Id), gwKp.Public.ToHex()); }
            catch (Exception ex) { Console.Error.WriteLine($"--exit-node: cannot register the gateway as a client: {ex.Message}\n"); return 3; }
            // Loopback endpoints: the embedded gateway talks to its own server; remote members reach it through relay.
            // Stealth on: the gateway must hold the network PSK box to open members' sealed frames — a stealth client's
            // HsInit/Ping arrive sealed, and with no box the receive loop drops them all (handshake never completes, no egress).
            var opt = new MeshNode.Options(new IPEndPoint(IPAddress.Loopback, tcp), new IPEndPoint(IPAddress.Loopback, udp), AdvertiseGateway: true, Stealth: true, NetworkId: NetworkInfo.DefaultNetworkId, Name: "exit-node");
            gwNode = new MeshNode(gwKp, psk, gwTun!, opt);
            _ = Task.Run(() => gwNode.StartAsync(cts.Token), cts.Token);

            var ip = WaitForOverlayIpAsync(gwNode, TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            if (ip is null) { Console.Error.WriteLine($"--exit-node: gateway failed to register with the server"); return 3; }
            overlayIp = ip;
            ConfigureInterface(gwTun!.Name, ip, gwNode.OverlaySubnet); // mesh route back into the TUN so return traffic gets encrypted again

            try { ExitNode.SetupNat(); } catch (Exception ex) { Console.Error.WriteLine($"warning: NAT/forwarding setup incomplete: {ex.Message}"); }
            Console.WriteLine($"exit-node ON: gateway = {gwTun.Name} ({ip}, subnet {gwNode.OverlaySubnet}), identity {Identity.Display(gwKp.Id)}; forwarding + MASQUERADE for {ExitNode.OverlaySpace} enabled.");
        }

        // Web control plane: static UI + REST + SSE over the registry contracts. The bind address is fixed —
        // 127.0.0.1, plus the exit gateway's overlay IP (mesh-only) when the exit node is up — never a public
        // interface.
        // The server itself is the live INetworkRegistry; the admin side is the data-dir stores (networks.json +
        // clients.json) — clients are added and revoked ONLY here (plan SPLIT).
        // --web [PORT] wins; else the env var IDNET_WEB=1 enables it (port from IDNET_WEB_PORT, default 8787).
        int? webPort = GetPortFlag(a, "--web");
        if (webPort is null && IsTruthyEnv("IDNET_WEB")) webPort = EnvInt("IDNET_WEB_PORT", 8787);
        if (webPort is int wp)
        {
            try
            {
                // Admin access is mesh/loopback-only and deliberately not configurable: with the exit node up the
                // web UI binds the gateway's overlay IP (mesh members over the overlay) AND the host loopback
                // (ssh -L); without it, loopback only. It must never bind a public interface.
                var webHost = overlayIp?.ToString() ?? "127.0.0.1";
                _ = IPAddress.Parse(webHost); // fail loud here, not inside Kestrel
                var token = GetVal(a, "--web-token") ?? Environment.GetEnvironmentVariable("IDNET_WEB_TOKEN")
                    ?? Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                // One-time join links (plan join-links): in-memory only, 10-min TTL, single-use — "Add device"
                // returns a link into this store instead of the config, and /join/… redeems from it.
                var joinLinks = new JoinLinkStore();
                web = new IdNet.Server.Web.WebServer(new IdNet.Server.Web.WebOptions(webHost, wp, token, server, store, clients, joinLinks, ServerAddress: publicAddress, DnsStore: dnsStore, DnsCtl: dnsCtl, Backups: backups));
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
        dnsCtl.DisposeAsync().AsTask().GetAwaiter().GetResult(); // stop the DNS listener before the gateway + server go
        gwNode?.DisposeAsync().AsTask().GetAwaiter().GetResult(); // closes the gateway's control socket -> server observes departure
        gwTun?.Dispose();
        server.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    return 0;
}

// ---- shared helpers ----------------------------------------------------------------
static string Short(string nodeIdHex) => nodeIdHex.Length >= 8 ? nodeIdHex[..8] : nodeIdHex;

// Display label: prefer the device hostname, fall back to a short node id when unknown.
static string Name(string? hostname, string nodeIdHex) => !string.IsNullOrEmpty(hostname) ? hostname : Short(nodeIdHex);
static string Lbl(MeshPresence p) => Name(p.Name, p.NodeIdHex);

static async Task<IPAddress?> WaitForOverlayIpAsync(MeshNode node, TimeSpan timeout)
{
    var deadline = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < deadline)
    {
        if (node.OverlayIp is not null) return node.OverlayIp;
        await Task.Delay(100);
    }
    return null;
}

/// <summary>Address the TUN and route the joined network's overlay subnet through it. The subnet comes from the
/// server's Registered reply (per-network CIDR); the default network is 100.64.0.0/16. TUN is layer-3, so one route
/// for the whole subnet — no ARP.</summary>
static void ConfigureInterface(string iface, IPAddress ip, string subnet = "100.64.0.0/16")
{
    Run("ip", $"addr add {ip}/{Prefix(subnet)} dev {iface}");
    Run("ip", $"link set {iface} up mtu 1400");
    Run("ip", $"route replace {subnet} dev {iface}");
}

/// <summary>Prefix length of a CIDR ("100.64.0.0/16" → 16); tolerant of a bare address (defaults to 16, the default network).</summary>
static int Prefix(string subnetCidr)
{
    var slash = subnetCidr.IndexOf('/');
    if (slash >= 0 && slash + 1 < subnetCidr.Length && int.TryParse(subnetCidr[(slash + 1)..], out var p))
        return p;
    return 16;
}

static void Run(string file, string arguments)
{
    var psi = new ProcessStartInfo(file, arguments) { RedirectStandardError = true, UseShellExecute = false };
    using var p = Process.Start(psi)!;
    string err = p.StandardError.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0) throw new Exception($"`{file} {arguments}` failed: {err.Trim()}");
}

/// <summary>The default network's shared PSK (authorization + stealth key for that network's clients). Returns null
/// when none is supplied — the caller then mints a private one (a fresh server whose clients all come from the web UI
/// needs no shared secret). A supplied-but-bad value still throws (an operator error that must fail loud, not silently regenerate).</summary>
static byte[]? LoadPsk(string? hexArg, string? fileArg)
{
    var hex = hexArg ?? Environment.GetEnvironmentVariable("IDNET_PSK_HEX");
    if (!string.IsNullOrEmpty(hex)) return Convert.FromHexString(hex.Trim());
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

static string? GetVal(string[] a, string flag) { for (int i = 0; i < a.Length - 1; i++) if (a[i] == flag) return a[i + 1]; return null; }
static int GetInt(string[] a, string flag, int def) => int.TryParse(GetVal(a, flag), out var v) ? v : def;
// Env fallbacks for service installs / manual runs (flags always win over env).
static int EnvInt(string name, int def) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : def;
static bool IsTruthyEnv(string name) => Environment.GetEnvironmentVariable(name) is string s && s is "1" or "true" or "yes" or "on";
// Optional port flag: absent = null; bare `--web` (or a non-numeric value) = the 8787 default.
static int? GetPortFlag(string[] a, string flag, int def = 8787)
{
    for (int i = 0; i < a.Length; i++)
        if (a[i] == flag)
            return i + 1 < a.Length && int.TryParse(a[i + 1], out var p) && p is >= 0 and <= 65535 ? p : def;
    return null;
}
static bool HasFlag(string[] a, string f) { foreach (var x in a) if (x == f) return true; return false; }

