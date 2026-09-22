using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace IdNet.Core;

/// <summary>Policy-routing constants shared by full-tunnel setup/teardown. idnet's own SO_MARK'd sockets use the
/// main table; all other traffic uses <see cref="Table"/> (default via TUN). Used by <see cref="SetupFullTunnel"/>
/// and by clients' crash-recovery (<c>cleanup-routing</c>).</summary>
public static class Rt
{
    public const int Table = 200;
    public const int PrioMarked = 99;   // fwmark rule: idnet's own traffic -> main table (loop avoidance)
    public const int PrioTunnel = 100;  // all other traffic -> tunnel table
    public const int PrioProxyBypass = 97; // proxy-marked traffic to a bypass CIDR -> main table (LAN stays local)
    public const int PrioProxy = 98;       // proxy-marked traffic -> tunnel table (the ONLY rule: unmarked traffic is untouched)
    public const int ProxyMark = 0x4950;   // "IP" — stamped on the local SOCKS proxy's outbound sockets (distinct from SocketMark)
}

/// <summary>Kernel-networking glue shared by the Linux client and the desktop app: address the TUN, route the
/// overlay subnet through it, and install/tear down full-tunnel policy routing. Requires CAP_NET_ADMIN
/// (root, or the binary carries cap_net_admin). All <c>ip</c> invocations run through one helper so both
/// binaries fail the same way with the same actionable errors.</summary>
public static class NetConfig
{
    /// <summary>Address the TUN and route the joined network's overlay subnet through it. The subnet comes from
    /// the server's Registered reply (per-network CIDR); the legacy default is 100.64.0.0/16. TUN is layer-3, so one
    /// route for the whole subnet — no ARP. Dispatches to <see cref="MacNetConfig"/> on macOS (ifconfig/route).</summary>
    public static void ConfigureInterface(string iface, IPAddress ip, string subnet = "100.64.0.0/16")
    {
        if (OperatingSystem.IsMacOS()) { MacNetConfig.ConfigureInterface(iface, ip, subnet); return; }
        RunIpc($"addr add {ip}/{Prefix(subnet)} dev {iface}");
        RunIpc($"link set {iface} up mtu 1400");
        RunIpc($"route replace {subnet} dev {iface}");
    }

    /// <summary>Prefix length of a CIDR ("100.64.0.0/16" → 16); tolerant of a bare address (defaults to 16, the legacy mesh).</summary>
    public static int Prefix(string subnetCidr)
    {
        var slash = subnetCidr.IndexOf('/');
        if (slash >= 0 && slash + 1 < subnetCidr.Length && int.TryParse(subnetCidr[(slash + 1)..], out var p))
            return p;
        return 16;
    }

    /// <summary>Full tunnel: route ALL non-idnet traffic out through an advertised exit gateway via policy routing.
    /// Installs a default route in <see cref="Rt.Table"/> via the TUN plus an fwmark rule so idnet's own
    /// control/data-plane traffic (stamped by <see cref="MeshNode.SocketMark"/>) escapes to the real gateway
    /// instead of looping. Idempotent — clears any rules left by a previous run first. On macOS (no fwmark) the
    /// resolved <paramref name="serverIp"/> is required so the server can be carved back out of the tunnel.
    /// <paramref name="localSubnets"/> are CIDRs that must stay on the physical interface (LAN bypass).</summary>
    public static void SetupFullTunnel(string iface, IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null, IPAddress? overlayIp = null)
    {
        if (OperatingSystem.IsMacOS())
        {
            if (serverIp is null) throw new Exception("full tunnel on macOS needs the resolved server IP (for the loop-avoidance escape route)");
            if (overlayIp is null) throw new Exception("full tunnel on macOS needs the overlay IP (macOS 26 route(8) no longer accepts interface names as gateways)");
            MacNetConfig.SetupFullTunnel(iface, serverIp, overlayIp, localSubnets);
            return;
        }
        TeardownFullTunnel(); // so 'add' is idempotent after a crashed run
        RunIpc($"route replace 100.64.0.0/16 dev {iface} table {Rt.Table}");
        RunIpc($"route replace default dev {iface} table {Rt.Table}");
        if (localSubnets is not null)
        {
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0) continue;
                try { RunIpc($"rule add to {trimmed} priority {Rt.PrioMarked - 1} lookup main"); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"local subnet bypass failed for {trimmed}: {ex.Message}"); }
            }
        }
        RunIpc($"rule add fwmark {MeshNode.SocketMark}/0xffffffff priority {Rt.PrioMarked} lookup main");
        RunIpc($"rule add priority {Rt.PrioTunnel} lookup {Rt.Table}");
    }

    public static void TeardownFullTunnel(IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null)
    {
        if (OperatingSystem.IsMacOS()) { MacNetConfig.TeardownFullTunnel(serverIp, localSubnets); return; }
        RunIpcQuiet($"rule del priority {Rt.PrioMarked}");
        RunIpcQuiet($"rule del priority {Rt.PrioTunnel}");
        if (localSubnets is not null)
        {
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0) continue;
                RunIpcQuiet($"rule del to {trimmed} priority {Rt.PrioMarked - 1}");
            }
        }
        RunIpcQuiet($"route flush table {Rt.Table}");
    }

    /// <summary>Proxy mode: route ONLY the local proxy's traffic (SOCKS sockets stamped with
    /// <see cref="Rt.ProxyMark"/>) out through an advertised exit gateway — the rest of the host keeps its normal
    /// routing, unlike <see cref="SetupFullTunnel"/>'s catch-all. Installs the overlay subnet + a default in
    /// <see cref="Rt.Table"/> via the TUN plus a single fwmark rule pointing that table at the marked traffic
    /// (optionally carving <paramref name="localSubnets"/> back to the physical interface first). The mesh's own
    /// <see cref="MeshNode.SocketMark"/>-stamped sockets match no rule and escape to the main table on their own.
    /// Idempotent — clears any rules left by a previous run first. Linux only (macOS has no SO_MARK).</summary>
    public static void SetupProxyRouting(string iface, IReadOnlyList<string>? localSubnets = null)
    {
        if (OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("proxy-mode routing needs Linux (SO_MARK fwmark rules) — run it on a Linux host");
        TeardownProxyRouting(localSubnets); // so 'add' is idempotent after a crashed run
        foreach (var arguments in ProxyRoutingCommands(iface, localSubnets)) RunIpc(arguments);
    }

    /// <summary>The ordered <c>ip</c> argument strings for <see cref="SetupProxyRouting"/> (exposed for tests; no execution).</summary>
    internal static IReadOnlyList<string> ProxyRoutingCommands(string iface, IReadOnlyList<string>? localSubnets = null)
    {
        var list = new List<string>
        {
            $"route replace 100.64.0.0/16 dev {iface} table {Rt.Table}",
            $"route replace default dev {iface} table {Rt.Table}",
        };
        if (localSubnets is not null)
        {
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0) continue;
                list.Add($"rule add fwmark {Rt.ProxyMark:x} to {trimmed} priority {Rt.PrioProxyBypass} lookup main");
            }
        }
        list.Add($"rule add fwmark {Rt.ProxyMark:x} priority {Rt.PrioProxy} lookup {Rt.Table}");
        return list;
    }

    /// <summary>Remove the proxy-mode rules and flush the shared tunnel table. Best-effort (crash recovery too).</summary>
    public static void TeardownProxyRouting(IReadOnlyList<string>? localSubnets = null)
    {
        if (OperatingSystem.IsMacOS()) return; // the rules were never installed
        foreach (var arguments in TeardownProxyRoutingCommands(localSubnets)) RunIpcQuiet(arguments);
    }

    /// <summary>The ordered <c>ip</c> argument strings for <see cref="TeardownProxyRouting"/> (exposed for tests; no execution).</summary>
    internal static IReadOnlyList<string> TeardownProxyRoutingCommands(IReadOnlyList<string>? localSubnets = null)
    {
        var list = new List<string>();
        if (localSubnets is not null)
        {
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0) continue;
                list.Add($"rule del fwmark {Rt.ProxyMark:x} to {trimmed} priority {Rt.PrioProxyBypass}");
            }
        }
        list.Add($"rule del fwmark {Rt.ProxyMark:x} priority {Rt.PrioProxy}");
        list.Add($"route flush table {Rt.Table}");
        return list;
    }

    /// <summary>Crash recovery: remove full-tunnel AND proxy-mode rules/table AND the DNS-redirection chain
    /// left behind (also used as systemd ExecStopPost / launchd recovery). No server IP is known here, so on
    /// macOS this flushes the /1 defaults only.</summary>
    public static void CleanupRouting()
    {
        TeardownFullTunnel();
        TeardownProxyRouting();
        DnsRedirect.Remove(); // Linux-only, best effort (no-op elsewhere)
    }

    /// <summary>Wait for the server to hand out an overlay IP (registration success); null on timeout.</summary>
    public static async Task<IPAddress?> WaitForOverlayIpAsync(MeshNode node, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (node.OverlayIp is not null) return node.OverlayIp;
            await Task.Delay(100);
        }
        return null;
    }

    /// <summary>Resolve a server host to an IPv4 endpoint (literal addresses pass through; the mesh is IPv4-only).</summary>
    public static IPEndPoint ResolveEp(string host, int port) =>
        Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork) is IPAddress ip
            ? new IPEndPoint(ip, port)
            : throw new Exception($"cannot resolve '{host}' to an IPv4 address");

    /// <summary>Run an <c>ip</c> command, throwing with its stderr when it fails.</summary>
    public static void RunIpc(string arguments)
    {
        var psi = new ProcessStartInfo("ip", arguments) { RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new Exception($"`ip {arguments}` failed: {err.Trim()}");
    }

    /// <summary>Best-effort <c>ip</c> command that never throws (teardown / cleanup paths).</summary>
    public static void RunIpcQuiet(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("ip", arguments) { RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            p.StandardError.ReadToEnd();
            p.WaitForExit();
        }
        catch { /* ignore */ }
    }
}
