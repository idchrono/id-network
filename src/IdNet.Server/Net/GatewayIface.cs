using System.Diagnostics;
using System.Net;

namespace IdNet.Server.Net;

/// <summary>The built-in exit node's layer-3 plumbing (plan SPLIT, --exit-node): address the gateway TUN device and
/// route its network's overlay subnet through it. Kept out of Program.cs so the composition root stays about wiring,
/// not `ip` invocations.</summary>
public static class GatewayIface
{
    /// <summary>Address the TUN and route the joined network's overlay subnet through it. The subnet comes from the
    /// server's Registered reply (per-network CIDR); the default network is 100.64.0.0/16. TUN is layer-3, so one route
    /// for the whole subnet — no ARP.</summary>
    public static void Configure(string iface, IPAddress ip, string subnet = "100.64.0.0/16")
    {
        Run("ip", $"addr add {ip}/{Prefix(subnet)} dev {iface}");
        Run("ip", $"link set {iface} up mtu 1400");
        Run("ip", $"route replace {subnet} dev {iface}");
    }

    /// <summary>Prefix length of a CIDR ("100.64.0.0/16" → 16); tolerant of a bare address (defaults to 16, the default network).</summary>
    public static int Prefix(string subnetCidr)
    {
        var slash = subnetCidr.IndexOf('/');
        if (slash >= 0 && slash + 1 < subnetCidr.Length && int.TryParse(subnetCidr[(slash + 1)..], out var p))
            return p;
        return 16;
    }

    private static void Run(string file, string arguments)
    {
        var psi = new ProcessStartInfo(file, arguments) { RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new Exception($"`{file} {arguments}` failed: {err.Trim()}");
    }
}
