using IdNet.Core;

const string Usage = "usage: idnet-server --tcp <port> --udp <port> (--psk-hex <hex> | --psk-file <path>)";

// idnet-server — coordination + relay on the VPS.
//   usage: idnet-server --tcp <port> --udp <port> (--psk-hex <hex> | --psk-file <path>)
// PSK may also come from env IDNET_PSK_HEX / IDNET_PSK_FILE.

var opts = ParseArgs(args);
if (opts is null) { Console.Error.WriteLine(Usage); return 2; }

byte[] psk = LoadPsk(opts.Value.PskHex, opts.Value.PskFile);
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var server = new CoordinationServer(psk, opts.Value.TcpPort, opts.Value.UdpPort);
server.Start();

Console.WriteLine($"idnet-server listening  control(tcp)=:{server.TcpPort}  data(udp)=:{server.UdpPort}");
Console.WriteLine("Ctrl+C to stop.");
try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }
await server.DisposeAsync();
return 0;

static byte[] LoadPsk(string? hex, string? file)
{
    if (hex is not null) return Convert.FromHexString(hex.Trim());
    var path = file ?? Environment.GetEnvironmentVariable("IDNET_PSK_FILE");
    if (path is not null) return File.ReadAllBytes(path); // raw bytes are the PSK

    throw new ArgumentException($"a network PSK is required ({Usage})");
}

static (int TcpPort, int UdpPort, string? PskHex, string? PskFile)? ParseArgs(string[] a)
{
    int tcp = 7443, udp = 7443; string? pskHex = null, pskFile = null; bool ok = false;
    for (int i = 0; i < a.Length - 1; i++) switch (a[i])
        {
            case "--tcp": tcp = int.Parse(a[++i]); break;
            case "--udp": udp = int.Parse(a[++i]); break;
            case "--psk-hex": pskHex = a[++i]; ok = true; break;
            case "--psk-file": pskFile = a[++i]; ok = true; break;
        }
    if (Environment.GetEnvironmentVariable("IDNET_PSK_HEX") is { Length: > 0 }) ok = true;
    return ok ? (tcp, udp, pskHex ?? Environment.GetEnvironmentVariable("IDNET_PSK_HEX"), pskFile) : null;
}
