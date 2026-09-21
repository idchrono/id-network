using System.Diagnostics;
using System.Net;

namespace IdNet.Core;

/// <summary>macOS routing glue for the utun: address the interface, route the overlay subnet through it, and
/// full-tunnel policy routing. macOS has no fwmark/SO_MARK (Linux's loop-avoidance), so full tunnel is the
/// classic /1 default split via the utun plus a per-server <c>-host</c> escape route out the physical gateway.
/// Shells out to <c>ifconfig</c>/<c>route</c> — the same "one helper, same errors" approach as <see cref="NetConfig"/>.</summary>
public static class MacNetConfig
{
    /// <summary>Address the utun, bring it up. The connected subnet route is created automatically by
    /// <c>ifconfig</c> when the address/netmask is applied — no explicit <c>route add</c> needed (macOS 26's
    /// rewritten <c>route(8)</c> no longer resolves interface names as gateways via gethostbyname).</summary>
    public static void ConfigureInterface(string iface, IPAddress ip, string subnet = "100.64.0.0/16")
    {
        foreach (var (cmd, args) in ConfigureCommands(iface, ip, subnet)) RunIpc(cmd, args);
    }

    /// <summary>The ordered commands for <see cref="ConfigureInterface"/> (exposed for tests; no execution).</summary>
    internal static IReadOnlyList<(string Cmd, string Args)> ConfigureCommands(string iface, IPAddress ip, string subnet)
    {
        var prefix = NetConfig.Prefix(subnet);
        return
        [
            ("ifconfig", $"{iface} inet {ip} {Netmask(prefix)}"),
            ("ifconfig", $"{iface} mtu 1400"),
            ("ifconfig", $"{iface} up"),
        ];
    }

    /// <summary>Full tunnel: two /1 default routes via the utun (all of IPv4, without touching the real default
    /// route) plus a host route for the server out the physical gateway, so idnet's own control/data traffic
    /// escapes instead of looping back into the tunnel. <paramref name="localSubnets"/> are CIDRs that must stay
    /// on the physical interface (LAN bypass). On macOS 26 the rewritten <c>route(8)</c> no longer resolves
    /// interface names as gateways, so the utun's own <paramref name="overlayIp"/> is used instead.</summary>
    public static void SetupFullTunnel(string iface, IPAddress serverIp, IPAddress overlayIp, IReadOnlyList<string>? localSubnets = null)
    {
        TeardownFullTunnel(serverIp, localSubnets);
        var gw = ResolveGateway(serverIp);
        foreach (var (cmd, args) in FullTunnelCommands(iface, serverIp, gw, overlayIp, localSubnets)) RunIpc(cmd, args);
    }

    /// <summary>The ordered commands for <see cref="SetupFullTunnel"/> (exposed for tests; no execution).</summary>
    internal static IReadOnlyList<(string Cmd, string Args)> FullTunnelCommands(string iface, IPAddress serverIp, IPAddress? gw, IPAddress overlayIp, IReadOnlyList<string>? localSubnets = null)
    {
        var tunGw = overlayIp.ToString();
        var list = new List<(string, string)>();
        if (localSubnets is not null)
        {
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0) continue;
                if (gw is not null) list.Add(("route", $"add -net {trimmed} {gw}"));
            }
        }
        list.Add(("route", $"add -net 0.0.0.0/1 {tunGw}"));
        list.Add(("route", $"add -net 128.0.0.0/1 {tunGw}"));
        if (gw is not null) list.Add(("route", $"add -host {serverIp} {gw}"));
        return list;
    }

    /// <summary>Remove the full-tunnel routes. With <paramref name="serverIp"/> the per-server escape route is
    /// removed too; without it the /1 defaults are flushed (crash recovery — <c>cleanup-routing</c>).</summary>
    public static void TeardownFullTunnel(IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null)
    {
        foreach (var (cmd, args) in TeardownCommands(serverIp, localSubnets)) RunIpcQuiet(cmd, args);
    }

    internal static IReadOnlyList<(string Cmd, string Args)> TeardownCommands(IPAddress? serverIp, IReadOnlyList<string>? localSubnets = null)
    {
        var list = new List<(string, string)>();
        if (localSubnets is not null)
        {
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0) continue;
                list.Add(("route", $"delete -net {trimmed}"));
            }
        }
        if (serverIp is not null) list.Add(("route", $"delete -host {serverIp}"));
        list.Add(("route", "delete -net 0.0.0.0/1"));
        list.Add(("route", "delete -net 128.0.0.0/1"));
        return list;
    }

    /// <summary>The gateway that would carry traffic to <paramref name="serverIp"/> on the CURRENT (physical)
    /// routing table — the real egress, used to carve the server back out of a full tunnel. Null if unresolvable.</summary>
    public static IPAddress? ResolveGateway(IPAddress serverIp)
    {
        try
        {
            var psi = new ProcessStartInfo("route", $"-n get -inet {serverIp}")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            string? line;
            while ((line = p.StandardOutput.ReadLine()) is not null)
                if (line.StartsWith("gateway:", StringComparison.Ordinal))
                    return IPAddress.Parse(line["gateway:".Length..].Trim());
            p.WaitForExit();
            return null;
        }
        catch { return null; } // best effort: no escape route rather than a failed full-tunnel setup
    }

    /// <summary>IPv4 netmask (dotted quad) for a prefix length ("100.64.0.0/16" → 255.255.0.0). Built octet by
    /// octet — <c>new IPAddress(uint)</c> reads the uint little-endian, so a uint mask comes out byte-reversed.</summary>
    public static string Netmask(int prefix)
    {
        if (prefix is < 0 or > 32) prefix = 16;
        var octets = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            var start = i * 8;
            octets[i] = prefix >= start + 8 ? (byte)0xFF
                : prefix <= start ? (byte)0x00
                : (byte)(0xFF << (8 - (prefix - start)));
        }
        return $"{octets[0]}.{octets[1]}.{octets[2]}.{octets[3]}";
    }

    public static void RunIpc(string command, string arguments)
    {
        var psi = new ProcessStartInfo(command, arguments) { RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new Exception($"`{command} {arguments}` failed: {err.Trim()}");
    }

    public static void RunIpcQuiet(string command, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(command, arguments) { RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            p.StandardError.ReadToEnd();
            p.WaitForExit();
        }
        catch { /* ignore — teardown/cleanup path */ }
    }
}
