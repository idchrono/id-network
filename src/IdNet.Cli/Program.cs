using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using IdNet.Core;

// idnet — a single binary for BOTH roles (Linux). Subcommand selects the role:
//   serve  --tcp <p> --udp <p> [--psk-hex H | --psk-file F]     coordination + relay server (VPS)
//   init                                                    create/load this node's keypair, print identity
//   up      --server HOST [--tcp-port p] [--udp-port p] [--key path]   join the mesh & bring up the TUN
// Network PSK via --psk-hex/--psk-file or env IDNET_PSK_HEX / IDNET_PSK_FILE (must match across all members).

const string Usage = """
    idnet — lightweight self-hosted mesh VPN (Linux)

      idnet serve  [--tcp PORT] [--udp PORT] (--psk-hex HEX | --psk-file PATH)
                        [--networks PATH] [--exit-node [--gateway-key PATH]] [--verbose] [--dns | --dns-port PORT]
                        --networks: networks.json with hosted networks; the --psk value becomes the "default" network
                        --dns: serve the embedded DNS zone 'idnet.' on UDP :53 (--dns-port PORT to pick another);
                               nodes then reach each other as <name>.<network>.idnet — REFUSED for foreign names
                        --verbose: per-connection + UDP counter diagnostics ([diag] lines)
                        --web: embedded admin UI (default port 8787, binds 127.0.0.1); the admin token is
                               printed on startup (or set via --web-token / env IDNET_WEB_TOKEN). Bind other
                               interfaces with --web-host on purpose — the token then guards the API.
      idnet init   [--key PATH]
      idnet gen-config --server HOST (--psk-hex HEX | --psk-file PATH) [--tcp-port PORT] [--udp-port PORT]
                        [--stealth] [--name NAME] [--network ID] [--dns IP ...] [-o FILE]
                        print a client config (contains the PSK — hand it over privately); --network targets a hosted network
      idnet up     [--config FILE] [--server HOST] [--tcp-port PORT] [--udp-port PORT] [--key PATH] [--dns IP ...]
                        [--as-gateway] [--full-tunnel] [--stealth] [--network ID] [--verbose]
                        explicit flags override --config values; --dns routes those resolvers through the tunnel;
                        --network selects the hosted network to join (default: the one in the config, or "default")
                        --verbose: data-plane diagnostics ([diag] lines, stderr)
      idnet cleanup-routing          remove full-tunnel ip rules/table left behind (crash recovery)

    Exit node: the simplest setup is `serve --exit-node` — the server itself advertises the gateway and enables
    forwarding + MASQUERADE, so any member gets internet with `up --full-tunnel`. Alternatively run a separate
    `up --as-gateway` on another host that forwards+NATs. Full tunnel needs root/CAP_NET_ADMIN and an advertised
    gateway in the mesh. PSK: --psk-hex/--psk-file or env IDNET_PSK_HEX / IDNET_PSK_FILE (must match).
    """;

if (args.Length == 0) { Console.Error.WriteLine(Usage); return 2; }

switch (args[0])
{
    case "serve": return Serve(args[1..]);
    case "init":  return Init(KeyPathArg(args));
    case "gen-config": return GenConfig(args[1..]);
    case "up":    return await UpAsync(args[1..]);
    case "cleanup-routing": return CleanupRouting();
    case "-h":
    case "--help": Console.WriteLine(Usage); return 0;
    case "-v":
    case "--version": Console.WriteLine($"idnet v{AppVersion.Current}"); return 0;
    default: Console.Error.WriteLine($"unknown command '{args[0]}'\n"); Console.Error.WriteLine(Usage); return 2;
}

// ---- serve -------------------------------------------------------------------------
int Serve(string[] a)
{
    int tcp = GetInt(a, "--tcp", 7443), udp = GetInt(a, "--udp", 7443);
    bool exitNode = HasFlag(a, "--exit-node");
    var gwKeyPath = GetVal(a, "--gateway-key") ?? "/var/lib/idnet/server-gateway-key.json";
    byte[] psk;
    try { psk = LoadPsk(GetVal(a, "--psk-hex"), GetVal(a, "--psk-file")); }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message + "\n" + Usage); return 2; }

    // Hosted networks: without --networks the server is the legacy single-mesh deployment (the PSK IS the default
    // network). With it, networks.json adds named networks with their own PSKs/subnets; the file's "default" row
    // (if present) wins over --psk for that network only.
    NetworkStore? store = null;
    IReadOnlyList<HostedNetwork> networks;
    try
    {
        var networksPath = GetVal(a, "--networks");
        store = networksPath is null ? null : new NetworkStore(networksPath, psk, tcp, udp);
        networks = store is null
            ? [new HostedNetwork(NetworkInfo.DefaultNetworkId, "Default", psk, NetworkStore.DefaultSubnet)]
            : store.Snapshot();
    }
    catch (Exception ex) { Console.Error.WriteLine($"--networks: {ex.Message}\n" + Usage); return 2; }

    // Embedded DNS (plan T7): bare --dns = the standard port 53 (needs root); --dns-port picks any port. Off otherwise.
    var dnsPort = GetInt(a, "--dns-port", -1);
    if (dnsPort < 0) dnsPort = HasFlag(a, "--dns") ? 53 : 0;

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    // Exit-node mode: the server also joins its own mesh as an advertised gateway (own identity + TUN), so members can
    // route ALL traffic through this host with `up --full-tunnel` — no separate gateway process needed. Needs root/CAP_NET_ADMIN.
    LinuxTun? gwTun = null; MeshNode? gwNode = null; DnsServer? dns = null;
    IdNet.Cli.Web.WebServer? web = null; SingleNetworkRegistry? webRegistry = null;
    if (exitNode)
        try { gwTun = new LinuxTun("idnetgw%d"); }
        catch (Exception ex) { Console.Error.WriteLine($"--exit-node needs a TUN device: {ex.Message}\n(run as root or grant CAP_NET_ADMIN, or drop --exit-node)"); return 1; }

    var verbose = HasFlag(args, "--verbose"); // per-connection + UDP counter diagnostics for debugging reachability/NAT issues
    var server = new CoordinationServer(networks, tcp, udp, diag: verbose ? m => Console.WriteLine($"[diag] {m}") : null);
    bool multiNet = networks.Count > 1;
    server.PresenceChanged += p =>
    {
        var net = multiNet && !string.IsNullOrEmpty(p.NetworkId) ? p.NetworkId + "/" : ""; // label joins by network once there is more than one
        Console.WriteLine(p.Joined ? $"[mesh] + {net}{Lbl(p)} joined  ({p.OverlayIp}){(string.IsNullOrEmpty(p.Version) ? "" : $" v{p.Version}")}" : $"[mesh] - {net}{Lbl(p)} left");
    };
    server.RegistrationRefused += r => Console.WriteLine(
        $"[mesh] ! refused from {r.RemoteAddress} node={Short(r.NodeIdHex)} host='{Name(r.Hostname, r.NodeIdHex)}' net='{r.NetworkId}': {r.Reason}");

    try
    {
        server.Start();
        Console.WriteLine($"idnet v{AppVersion.Current} serve listening  control(tcp)=:{server.TcpPort}  data(udp)=:{server.UdpPort}");
        foreach (var n in networks)
            Console.WriteLine($"network    : '{n.Id}' — {n.Name}  subnet={n.Subnet}");
        // Echo the key actually in use: every "membership MAC mismatch" rejection means client ≠ this value, so printing it
        // here turns a guessing game into a visual diff. Keep in mind it lands in terminal scrollback / journal.
        // (Other networks' PSKs live in the networks file only — not printed.)
        Console.WriteLine($"psk in use : {server.PskHex}   (network 'default')");

        if (dnsPort > 0)
        {
            try
            {
                dns = new DnsServer(server, dnsPort, verbose ? m => Console.WriteLine($"[diag] {m}") : null);
                dns.Start();
                Console.WriteLine($"dns       : udp :{dns.Port}  zone '{DnsServer.Zone}.'   resolve as <name>.<network>.idnet  (foreign names -> REFUSED)");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"--dns: cannot bind UDP :{dnsPort} ({ex.Message}) — port 53 needs root; retry with --dns-port");
                return 1;
            }
        }

        if (exitNode)
        {
            var gwKp = KeyPair.LoadOrCreate(gwKeyPath);
            // Loopback endpoints: the embedded gateway talks to its own server; remote members reach it through relay.
            var opt = new MeshNode.Options(new IPEndPoint(IPAddress.Loopback, tcp), new IPEndPoint(IPAddress.Loopback, udp), AdvertiseGateway: true);
            gwNode = new MeshNode(gwKp, psk, gwTun!, opt);
            _ = Task.Run(() => gwNode.StartAsync(cts.Token), cts.Token);

            var ip = WaitForOverlayIpAsync(gwNode, TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            if (ip is null) { Console.Error.WriteLine("--exit-node: gateway failed to register with the server"); return 3; }
            ConfigureInterface(gwTun!.Name, ip, gwNode.OverlaySubnet); // mesh route back into the TUN so return traffic gets encrypted again

            try { SetupExitNodeNat(); } catch (Exception ex) { Console.Error.WriteLine($"warning: NAT/forwarding setup incomplete: {ex.Message}"); }
            Console.WriteLine($"exit-node ON: gateway = {gwTun.Name} ({ip}/16), identity {Identity.Display(gwKp.Id)}; forwarding + MASQUERADE for 100.64.0.0/16 enabled.");
        }

        // Web control plane (plan T3): static UI + REST + SSE over the T0 registry contracts, bound to localhost
        // by default. The server itself is the live INetworkRegistry; the admin side is the networks.json store
        // (T2) when --networks is given, else the transitional SingleNetworkRegistry (invites only).
        if (GetPortFlag(a, "--web") is int webPort)
        {
            try
            {
                var webHost = GetVal(a, "--web-host") ?? "127.0.0.1";
                _ = IPAddress.Parse(webHost); // fail loud here, not inside Kestrel
                var token = GetVal(a, "--web-token") ?? Environment.GetEnvironmentVariable("IDNET_WEB_TOKEN")
                    ?? Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                if (store is null) webRegistry = new SingleNetworkRegistry(server);
                INetworkAdmin admin = store ?? (INetworkAdmin)webRegistry!; // networks.json store (T2) when present, else the transitional bridge
                web = new IdNet.Cli.Web.WebServer(new IdNet.Cli.Web.WebOptions(webHost, webPort, token, server, admin));
                web.Start();
                Console.WriteLine($"web ui    : {web.BaseUrl}   admin token: {token}");
                Console.WriteLine("            (invite 'server host' defaults to the request's Host header — set it explicitly when using a tunnel)");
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
        webRegistry?.Dispose();
        dns?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        gwNode?.DisposeAsync().AsTask().GetAwaiter().GetResult(); // closes the gateway's control socket -> server observes departure
        gwTun?.Dispose();
        server.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    return 0;
}

// ---- init --------------------------------------------------------------------------
int Init(string? keyPathOverride)
{
    var path = keyPathOverride ?? DefaultKeyPath();
    var kp = KeyPair.LoadOrCreate(path);
    Console.WriteLine($"keypair at {path}");
    Console.WriteLine($"node id : {Identity.Display(kp.Id)}");
    Console.WriteLine($"pub key : {kp.Public.ToHex()}");
    return 0;
}

// ---- gen-config --------------------------------------------------------------------
int GenConfig(string[] a)
{
    var server = GetVal(a, "--server");
    if (server is null) { Console.Error.WriteLine("error: --server <host> is required\n" + Usage); return 2; }

    byte[] psk; // the generating host already holds the key (--psk-file on a serve box); embedding it here is the whole point
    try { psk = LoadPsk(GetVal(a, "--psk-hex"), GetVal(a, "--psk-file")); }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 2; }

    string[] dns; // normalize + reject junk at generation time, not on every client that imports the file
    try { dns = [.. GetVals(a, "--dns").Select(x => IPAddress.Parse(x).ToString())]; }
    catch (Exception ex) { Console.Error.WriteLine($"error: bad --dns value: {ex.Message}"); return 2; }

    var cfg = new ClientConfig
    {
        Server = server, TcpPort = GetInt(a, "--tcp-port", 7443), UdpPort = GetInt(a, "--udp-port", 7443),
        PskHex = Convert.ToHexString(psk).ToLowerInvariant(), Stealth = HasFlag(a, "--stealth"), Name = GetVal(a, "--name"),
        Dns = dns.Length > 0 ? dns : null,
        Network = GetVal(a, "--network"),
    };
    if (!string.IsNullOrEmpty(cfg.Network) && !NetworkInfo.IsSafeLabel(cfg.Network!))
    { Console.Error.WriteLine($"error: bad --network value '{cfg.Network}' (want a DNS-safe label)\n"); return 2; }

    var json = cfg.ToJson(); // compact: paste into the Android import dialog or scp straight to a client host
    var outPath = GetVal(a, "-o");
    if (outPath is null) Console.WriteLine(json); else { File.WriteAllText(outPath, json + "\n"); Console.Error.WriteLine($"wrote {outPath} (contains the PSK — protect it like a password)"); }
    return 0;
}

// ---- up ----------------------------------------------------------------------------
async Task<int> UpAsync(string[] a)
{
    // --config seeds defaults from a server-generated file; explicit flags still win.
    ClientConfig? cfg = null;
    if (GetVal(a, "--config") is string cfgPath)
        try { cfg = ClientConfig.LoadFile(cfgPath); }
        catch (Exception ex) { Console.Error.WriteLine($"error: bad --config '{cfgPath}': {ex.Message}"); return 2; }

    var server = GetVal(a, "--server") ?? cfg?.Server;
    if (server is null) { Console.Error.WriteLine("error: --server <host> or --config FILE is required\n" + Usage); return 2; }
    int tcpPort = GetInt(a, "--tcp-port", cfg?.TcpPort ?? 7443), udpPort = GetInt(a, "--udp-port", cfg?.UdpPort ?? 7443);
    var keyPath = KeyPathArg(a) ?? DefaultKeyPath();
    bool asGateway = HasFlag(a, "--as-gateway"); // gateway advertisement is a per-run choice, never taken from the config file
    bool fullTunnel = HasFlag(a, "--full-tunnel"), stealth = HasFlag(a, "--stealth") || cfg?.Stealth == true;
    var networkId = GetVal(a, "--network") ?? cfg?.Network; // hosted network to join (null/absent = legacy default)
    if (!string.IsNullOrEmpty(networkId) && !NetworkInfo.IsSafeLabel(networkId!))
    { Console.Error.WriteLine($"error: bad --network value '{networkId}' (want a DNS-safe label)\n"); return 2; }
    var diag = HasFlag(a, "--verbose") ? (Action<string>)(m => Console.Error.WriteLine($"[diag] {m}")) : null;
    var dnsFromFlags = GetVals(a, "--dns");
    var dnsStr = dnsFromFlags.Length > 0 ? dnsFromFlags : cfg?.Dns;
    IPAddress[] dns;
    try { dns = [.. (dnsStr ?? []).Select(IPAddress.Parse)]; }
    catch (Exception ex) { Console.Error.WriteLine($"error: bad dns address: {ex.Message}"); return 2; }

    byte[] psk;
    try { psk = LoadPsk(GetVal(a, "--psk-hex"), GetVal(a, "--psk-file"), fallbackHex: cfg?.PskHex); }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 2; }

    var kp = KeyPair.LoadOrCreate(keyPath);

    LinuxTun tun;
    try { tun = new LinuxTun("idnet%d"); }
    catch (Exception ex) { Console.Error.WriteLine($"cannot create TUN device: {ex.Message}\n(run as root or grant CAP_NET_ADMIN)"); return 1; }

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    using (tun)
    {
        var opt = new MeshNode.Options(ResolveEp(server, tcpPort), ResolveEp(server, udpPort), AdvertiseGateway: asGateway, FullTunnel: fullTunnel, Stealth: stealth, Diag: diag, DnsServers: dns.Length > 0 ? dns : null, NetworkId: networkId, Name: cfg?.Name);
        await using var node = new MeshNode(kp, psk, tun, opt);
        node.PeerPresenceChanged += p => Console.WriteLine(
            p.Joined ? $"[mesh] + {Lbl(p)} joined  ({p.OverlayIp})" : $"[mesh] - {Lbl(p)} left");
        Console.WriteLine($"idnet v{AppVersion.Current} connecting to {server} (control :{tcpPort}, data udp :{udpPort}) as {Identity.Display(kp.Id)}{(string.IsNullOrEmpty(networkId) ? "" : $" on network '{networkId}'")}…");
        _ = Task.Run(() => node.StartAsync(cts.Token), cts.Token);

        var ip = await WaitForOverlayIpAsync(node, TimeSpan.FromSeconds(10));
        if (ip is null) { Console.Error.WriteLine("timed out waiting for an overlay IP from the server"); return 3; }

        ConfigureInterface(tun.Name, ip, node.OverlaySubnet);
        Console.WriteLine($"mesh up: {tun.Name} = {ip}/{Prefix(node.OverlaySubnet)}  (server v{node.ServerVersion ?? "?"}). Ctrl+C to leave.");

        // Show every device already connected (by name) so the joiner sees who is on the mesh right now.
        var peers = node.GetPeers();
        Console.WriteLine(peers.Count == 0 ? "connected devices: none yet" : $"connected devices ({peers.Count}):");
        foreach (var p in peers) Console.WriteLine($"  {Name(p.Name, p.NodeIdHex),-24} {p.OverlayIp}{(string.IsNullOrEmpty(p.Version) ? "" : $" v{p.Version}")}");

        if (asGateway)
            Console.WriteLine("exit node: enable IP forwarding + MASQUERADE on this host so peer traffic can reach the internet.");

        // Full tunnel: route ALL non-idnet traffic out through an advertised exit gateway via policy routing.
        if (fullTunnel)
        {
            try { SetupFullTunnel(tun.Name); }
            catch (Exception ex) { Console.Error.WriteLine($"could not enable full tunnel: {ex.Message}"); TeardownFullTunnel(); return 4; }
            Console.WriteLine(node.HasGateway ? "full-tunnel ON: default route via exit gateway." : "full-tunnel armed, but no exit node advertised yet — internet stays down until one joins.");
        }

        // A server restart resets its IP allocation counter: on (re)register the node may get a NEW overlay IP while
        // the kernel interface still holds the old one. Watch for reassignment and reconfigure (add, keep the old —
        // the lease may hand the old IP back, and stale peers keep working until the directory catches up).
        var configuredIp = ip;
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), cts.Token); } catch (OperationCanceledException) { break; }
                var cur = node.OverlayIp;
                if (cur is null || cur.Equals(configuredIp)) continue;
                try { ConfigureInterface(tun.Name, cur, node.OverlaySubnet); configuredIp = cur; Console.WriteLine($"overlay IP reassigned: {tun.Name} = {cur}/{Prefix(node.OverlaySubnet)}"); }
                catch (Exception e) { Console.Error.WriteLine($"could not apply new overlay IP {cur}: {e.Message}"); }
            }
        }, cts.Token);

        try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }
        finally { if (fullTunnel) TeardownFullTunnel(); } // graceful stop; hard kills are cleaned by `idnet cleanup-routing` / systemd ExecStopPost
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
/// server's Registered reply (per-network CIDR); the legacy default is 100.64.0.0/16. TUN is layer-3, so one route
/// for the whole subnet — no ARP.</summary>
static void ConfigureInterface(string iface, IPAddress ip, string subnet = "100.64.0.0/16")
{
    Run("ip", $"addr add {ip}/{Prefix(subnet)} dev {iface}");
    Run("ip", $"link set {iface} up mtu 1400");
    Run("ip", $"route replace {subnet} dev {iface}");
}

/// <summary>Prefix length of a CIDR ("100.64.0.0/16" → 16); tolerant of a bare address (defaults to 16, the legacy mesh).</summary>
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

static IPEndPoint ResolveEp(string host, int port) =>
    Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork) is IPAddress ip
        ? new IPEndPoint(ip, port)
        : throw new Exception($"cannot resolve '{host}' to an IPv4 address");

static byte[] LoadPsk(string? hexArg, string? fileArg, string? fallbackHex = null) // fallback: PSK embedded in a --config file (lowest precedence after env vars)
{
    var hex = hexArg ?? Environment.GetEnvironmentVariable("IDNET_PSK_HEX");
    if (!string.IsNullOrEmpty(hex)) return Convert.FromHexString(hex.Trim());
    var path = fileArg ?? Environment.GetEnvironmentVariable("IDNET_PSK_FILE");
    if (path is not null) return File.ReadAllBytes(path); // raw bytes are the PSK
    if (!string.IsNullOrEmpty(fallbackHex)) return Convert.FromHexString(fallbackHex.Trim());
    throw new ArgumentException("a network PSK is required (--psk-hex/--psk-file, env IDNET_PSK_HEX/IDNET_PSK_FILE, or a --config file)");
}

static string? GetVal(string[] a, string flag) { for (int i = 0; i < a.Length - 1; i++) if (a[i] == flag) return a[i + 1]; return null; }
static int GetInt(string[] a, string flag, int def) => int.TryParse(GetVal(a, flag), out var v) ? v : def;
// Optional port flag: absent = null; bare `--web` (or a non-numeric value) = the 8787 default.
static int? GetPortFlag(string[] a, string flag, int def = 8787)
{
    for (int i = 0; i < a.Length; i++)
        if (a[i] == flag)
            return i + 1 < a.Length && int.TryParse(a[i + 1], out var p) && p is >= 0 and <= 65535 ? p : def;
    return null;
}
static string[] GetVals(string[] a, string flag) { var r = new List<string>(); for (int i = 0; i < a.Length - 1; i++) if (a[i] == flag) r.Add(a[i + 1]); return [.. r]; }
static string? KeyPathArg(string[] a) => GetVal(a, "--key");

static string DefaultKeyPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet", "key.json");

// ---- full-tunnel policy routing ----------------------------------------------------
static bool HasFlag(string[] a, string f) { foreach (var x in a) if (x == f) return true; return false; }

static void RunQuiet(string arguments) // best-effort ip command that never throws (teardown / cleanup)
{
    try { var psi = new ProcessStartInfo("ip", arguments) { RedirectStandardError = true, UseShellExecute = false }; using var p = Process.Start(psi)!; p.StandardError.ReadToEnd(); p.WaitForExit(); } catch { /* ignore */ }
}

static void SetupFullTunnel(string iface)
{
    TeardownFullTunnel(); // clear any rules left by a previous run so 'add' is idempotent
    Run("ip", $"route replace 100.64.0.0/16 dev {iface} table {Rt.Table}");
    Run("ip", $"route replace default dev {iface} table {Rt.Table}");
    Run("ip", $"rule add fwmark {MeshNode.SocketMark}/0xffffffff priority {Rt.PrioMarked} lookup main"); // idnet's own traffic -> real WAN (loop avoidance)
    Run("ip", $"rule add priority {Rt.PrioTunnel} lookup {Rt.Table}");                                    // all other traffic  -> tunnel default via exit node
}

static void TeardownFullTunnel()
{
    RunQuiet($"rule del priority {Rt.PrioMarked}");
    RunQuiet($"rule del priority {Rt.PrioTunnel}");
    RunQuiet($"route flush table {Rt.Table}");
}

// Standalone recovery: removes full-tunnel rules/table left behind by a crash (also used as systemd ExecStopPost).
static int CleanupRouting() { TeardownFullTunnel(); Console.WriteLine("full-tunnel routing rules removed."); return 0; }

/// <summary>Turns this host into an internet egress for mesh traffic: forwarding on + idempotent MASQUERADE/FORWARD.
/// Uses the same custom chains as install-service.sh (--exit-node), so both paths converge instead of stacking rules.</summary>
static void SetupExitNodeNat()
{
    RunQuiet2("sysctl", "-w net.ipv4.ip_forward=1"); // persisted across reboots by install-service.sh; this covers manual runs
    RunQuiet2("iptables", "-t nat -N IDNET");
    RunQuiet2("iptables", "-t nat -F IDNET");
    RunQuiet2("iptables", "-t nat -A IDNET -s 100.64.0.0/16 -j MASQUERADE");
    if (RunQuiet2("iptables", "-t nat -C POSTROUTING -g IDNET") != 0) RunQuiet2("iptables", "-t nat -A POSTROUTING -g IDNET"); // jump once, idempotently
    RunQuiet2("iptables", "-N IDFWD");
    RunQuiet2("iptables", "-F IDFWD");
    RunQuiet2("iptables", "-A IDFWD -s 100.64.0.0/16 -j ACCEPT");
    RunQuiet2("iptables", "-A IDFWD -d 100.64.0.0/16 -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT");
    if (RunQuiet2("iptables", "-C FORWARD -g IDFWD") != 0) RunQuiet2("iptables", "-A FORWARD -g IDFWD");
}

static int RunQuiet2(string file, string arguments)
{
    try { var psi = new ProcessStartInfo(file, arguments) { RedirectStandardError = true, UseShellExecute = false }; using var p = Process.Start(psi)!; p.StandardError.ReadToEnd(); p.WaitForExit(); return p.ExitCode; } catch { return -1; }
}

/// <summary>Policy-routing constants shared by setup/teardown. idnet's own SO_MARK'd sockets use the main table; all other traffic uses Rt.Table (default via TUN).</summary>
sealed class Rt { public const int Table = 200, PrioMarked = 99, PrioTunnel = 100; }

