using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using IdNet.Core;

const string Usage = """
    usage: idnet-node init | up --server <ip> [--tcp-port n] [--udp-port n] [--key <path>]
           set IDNET_PSK_HEX or IDNET_PSK_FILE to the network PSK (must match the server)
    """;

// idnet-node — the mesh agent (Linux). Commands:
//   init                 create/load this node's keypair and print its identity
//   up --server <ip> [--tcp-port n] [--udp-port n] [--key <path>]   join the mesh & bring up the TUN
// PSK from env IDNET_PSK_HEX / IDNET_PSK_FILE (must match the server).

if (args.Length == 0) { Console.Error.WriteLine(Usage); return 2; }
var cmd = args[0];

switch (cmd)
{
    case "init": DoInit(); return 0;
    case "up": return await DoUp(args);
    default: Console.Error.WriteLine(Usage); return 2;
}

void DoInit()
{
    var path = DefaultKeyPath();
    var kp = KeyPair.LoadOrCreate(path);
    Console.WriteLine($"keypair at {path}");
    Console.WriteLine($"node id : {Identity.Display(kp.Id)}");
    Console.WriteLine($"pub key : {kp.Public.ToHex()}");
    Console.WriteLine("Run `idnet-node up --server <ip>` (with the network PSK in env) to join.");
}

async Task<int> DoUp(string[] a)
{
    string? server = null; int tcpPort = 7443, udpPort = 7443; var keyPath = DefaultKeyPath();
    for (int i = 1; i < a.Length - 1; i++) switch (a[i])
        {
            case "--server": server = a[++i]; break;
            case "--tcp-port": tcpPort = int.Parse(a[++i]); break;
            case "--udp-port": udpPort = int.Parse(a[++i]); break;
            case "--key": keyPath = a[++i]; break;
        }
    if (server is null) { Console.Error.WriteLine(Usage); return 2; }

    byte[] psk = LoadPsk();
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
        Console.WriteLine($"connecting to {server} (control :{tcpPort}, data udp :{udpPort}) as {Identity.Display(kp.Id)}…");
        _ = Task.Run(() => node.StartAsync(cts.Token), cts.Token);

        // Wait for the server to assign our overlay IP, then wire it into the kernel routing table.
        var ip = await WaitForOverlayIpAsync(node, TimeSpan.FromSeconds(10));
        if (ip is null) { Console.Error.WriteLine("timed out waiting for an overlay IP from the server"); return 3; }

        ConfigureInterface(tun.Name, ip);
        Console.WriteLine($"mesh up: {tun.Name} = {ip}/16. Ctrl+C to leave.");

        try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }
    }
    return 0;
}

static async Task<System.Net.IPAddress?> WaitForOverlayIpAsync(MeshNode node, TimeSpan timeout)
{
    var deadline = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < deadline)
    {
        if (node.OverlayIp is not null) return node.OverlayIp;
        await Task.Delay(100);
    }
    return null;
}

/// <summary>Bring the TUN interface up and route the whole overlay range through it.</summary>
static void ConfigureInterface(string iface, System.Net.IPAddress ip)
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

/// <summary>Resolve a host name or IP literal to an IPv4 endpoint.</summary>
static IPEndPoint ResolveEp(string host, int port) =>
    Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) is IPAddress ip
        ? new IPEndPoint(ip, port)
        : throw new Exception($"cannot resolve '{host}' to an IPv4 address");

static byte[] LoadPsk()
{
    var hex = Environment.GetEnvironmentVariable("IDNET_PSK_HEX");
    if (!string.IsNullOrEmpty(hex)) return Convert.FromHexString(hex.Trim());
    var file = Environment.GetEnvironmentVariable("IDNET_PSK_FILE") ?? throw new ArgumentException("set IDNET_PSK_HEX or IDNET_PSK_FILE to the network PSK");
    return File.ReadAllBytes(file);
}

static string DefaultKeyPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet", "key.json");
