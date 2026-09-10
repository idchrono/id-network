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
      idnet init   [--key PATH]
      idnet up     --server HOST [--tcp-port PORT] [--udp-port PORT] [--key PATH]

    PSK: --psk-hex/--psk-file or env IDNET_PSK_HEX / IDNET_PSK_FILE (must match the mesh).
    """;

if (args.Length == 0) { Console.Error.WriteLine(Usage); return 2; }

switch (args[0])
{
    case "serve": return Serve(args[1..]);
    case "init":  return Init(KeyPathArg(args));
    case "up":    return await UpAsync(args[1..]);
    case "-h":
    case "--help": Console.WriteLine(Usage); return 0;
    default: Console.Error.WriteLine($"unknown command '{args[0]}'\n"); Console.Error.WriteLine(Usage); return 2;
}

// ---- serve -------------------------------------------------------------------------
int Serve(string[] a)
{
    int tcp = GetInt(a, "--tcp", 7443), udp = GetInt(a, "--udp", 7443);
    byte[] psk;
    try { psk = LoadPsk(GetVal(a, "--psk-hex"), GetVal(a, "--psk-file")); }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message + "\n" + Usage); return 2; }

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    var server = new CoordinationServer(psk, tcp, udp);
    server.PresenceChanged += p => Console.WriteLine(
        p.Joined ? $"[mesh] + {Lbl(p)} joined  ({p.OverlayIp})" : $"[mesh] - {Lbl(p)} left");
    server.Start();
    Console.WriteLine($"idnet serve listening  control(tcp)=:{server.TcpPort}  data(udp)=:{server.UdpPort}");
    Console.WriteLine("Ctrl+C to stop.");
    try { Task.Delay(Timeout.Infinite, cts.Token).Wait(cts.Token); } catch (AggregateException) { }
    server.DisposeAsync().AsTask().GetAwaiter().GetResult();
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

// ---- up ----------------------------------------------------------------------------
async Task<int> UpAsync(string[] a)
{
    string? server = GetVal(a, "--server");
    if (server is null) { Console.Error.WriteLine("error: --server <host> is required\n" + Usage); return 2; }
    int tcpPort = GetInt(a, "--tcp-port", 7443), udpPort = GetInt(a, "--udp-port", 7443);
    var keyPath = KeyPathArg(a) ?? DefaultKeyPath();

    byte[] psk;
    try { psk = LoadPsk(GetVal(a, "--psk-hex"), GetVal(a, "--psk-file")); }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 2; }

    var kp = KeyPair.LoadOrCreate(keyPath);

    LinuxTun tun;
    try { tun = new LinuxTun("idnet%d"); }
    catch (Exception ex) { Console.Error.WriteLine($"cannot create TUN device: {ex.Message}\n(run as root or grant CAP_NET_ADMIN)"); return 1; }

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    using (tun)
    {
        var opt = new MeshNode.Options(ResolveEp(server, tcpPort), ResolveEp(server, udpPort));
        await using var node = new MeshNode(kp, psk, tun, opt);
        node.PeerPresenceChanged += p => Console.WriteLine(
            p.Joined ? $"[mesh] + {Lbl(p)} joined  ({p.OverlayIp})" : $"[mesh] - {Lbl(p)} left");
        Console.WriteLine($"connecting to {server} (control :{tcpPort}, data udp :{udpPort}) as {Identity.Display(kp.Id)}…");
        _ = Task.Run(() => node.StartAsync(cts.Token), cts.Token);

        var ip = await WaitForOverlayIpAsync(node, TimeSpan.FromSeconds(10));
        if (ip is null) { Console.Error.WriteLine("timed out waiting for an overlay IP from the server"); return 3; }

        ConfigureInterface(tun.Name, ip);
        Console.WriteLine($"mesh up: {tun.Name} = {ip}/16. Ctrl+C to leave.");

        // Show every device already connected (by name) so the joiner sees who is on the mesh right now.
        var peers = node.GetPeers();
        Console.WriteLine(peers.Count == 0 ? "connected devices: none yet" : $"connected devices ({peers.Count}):");
        foreach (var p in peers) Console.WriteLine($"  {Name(p.Name, p.NodeIdHex),-24} {p.OverlayIp}");

        try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }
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

static void ConfigureInterface(string iface, IPAddress ip)
{
    Run("ip", $"addr add {ip}/16 dev {iface}");
    Run("ip", $"link set {iface} up mtu 1400");
    Run("ip", "route replace 100.64.0.0/16 dev " + iface); // one route for the whole mesh (TUN is layer-3, no ARP)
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

static byte[] LoadPsk(string? hexArg, string? fileArg)
{
    var hex = hexArg ?? Environment.GetEnvironmentVariable("IDNET_PSK_HEX");
    if (!string.IsNullOrEmpty(hex)) return Convert.FromHexString(hex.Trim());
    var path = fileArg ?? Environment.GetEnvironmentVariable("IDNET_PSK_FILE")
        ?? throw new ArgumentException("a network PSK is required (--psk-hex/--psk-file or env IDNET_PSK_HEX/IDNET_PSK_FILE)");
    return File.ReadAllBytes(path); // raw bytes are the PSK
}

static string? GetVal(string[] a, string flag) { for (int i = 0; i < a.Length - 1; i++) if (a[i] == flag) return a[i + 1]; return null; }
static int GetInt(string[] a, string flag, int def) => int.TryParse(GetVal(a, flag), out var v) ? v : def;
static string? KeyPathArg(string[] a) => GetVal(a, "--key");

static string DefaultKeyPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet", "key.json");
