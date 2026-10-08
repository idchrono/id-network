using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using IdNet.Core.Mesh;

namespace IdNet.Core.Net;

/// <summary>Policy-routing constants shared by full-tunnel setup/teardown. idnet's own SO_MARK'd sockets use the
/// main table; all other traffic uses <see cref="Table"/> (default via TUN). Used by <see cref="SetupFullTunnel"/>
/// and by clients' crash-recovery (<c>cleanup-routing</c>).</summary>
public static class Rt
{
    public const int Table = 200;
    public const int PrioMarked = 99;   // fwmark rule: idnet's own traffic -> main table (loop avoidance)
    public const int PrioTunnel = 100;  // all other traffic -> tunnel table

    /// <summary>Into-tunnel rules for ADVERTISED LAN subnets in LOCAL-default mode (plan exit-node-lan-access). Its own slot, deliberately: it must sit AFTER the fwmark rule so idnet's
    /// own sockets keep their loop-avoidance escape, and it must NOT share priority 100 — <see cref="NetConfig.InstallGlobalTunnelDefault"/>/<see cref="NetConfig.RemoveGlobalTunnelDefault"/> delete "the first" rule at that priority without a selector, which would eat a subnet rule (or leave the catch-all behind) on a live mode switch.</summary>
    public const int PrioTunnelSubnet = 101;
}

/// <summary>Kernel-networking glue shared by the Linux client and the desktop app: address the TUN, route the
/// overlay subnet through it, and install/tear down full-tunnel policy routing. Requires CAP_NET_ADMIN
/// (root, or the binary carries cap_net_admin). All <c>ip</c> invocations run through one helper so both
/// binaries fail the same way with the same actionable errors.</summary>
public static class NetConfig
{
    /// <summary>Address the TUN and route the joined network's overlay subnet through it. The subnet comes from
    /// the server's Registered reply (per-network CIDR); the legacy default is 100.64.0.0/16. TUN is layer-3, so one
    /// route for the whole subnet — no ARP. Dispatches to <see cref="MacNetConfig"/> on macOS (ifconfig/route).
    /// <paramref name="mtu"/> defaults to 1400.</summary>
    public static void ConfigureInterface(string iface, IPAddress ip, string subnet = "100.64.0.0/16", int mtu = 1400)
    {
        if (OperatingSystem.IsMacOS()) { MacNetConfig.ConfigureInterface(iface, ip, subnet); return; }
        RunIpc($"addr add {ip}/{Prefix(subnet)} dev {iface}");
        RunIpc($"link set {iface} up mtu {mtu}");
        RunIpc($"route replace {subnet} dev {iface}");
    }

    /// <summary>Prefix length of a CIDR ("100.64.0.0/16" → 16); tolerant of a bare address (defaults to 16, the legacy mesh).</summary>
    public static int Prefix(string subnetCidr)
    {
        var slash = subnetCidr.IndexOf('/');
        if (slash >= 0 && slash + 1 < subnetCidr.Length && int.TryParse(subnetCidr[(slash + 1)..], out var p))
        {
            return p;
        }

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
            if (serverIp is null)
            {
                throw new Exception("full tunnel on macOS needs the resolved server IP (for the loop-avoidance escape route)");
            }

            if (overlayIp is null)
            {
                throw new Exception("full tunnel on macOS needs the overlay IP (macOS 26 route(8) no longer accepts interface names as gateways)");
            }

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
                if (trimmed.Length == 0)
                {
                    continue;
                }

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
                if (trimmed.Length == 0)
                {
                    continue;
                }

                RunIpcQuiet($"rule del to {trimmed} priority {Rt.PrioMarked - 1}");
            }
        }
        RunIpcQuiet($"route flush table {Rt.Table}");
    }

    // ---- local exit node: per-destination routing (plan local-exit-node) ------------------------------------

    /// <summary>The LOCAL-default session base: a full tunnel MINUS the global default-via-tunnel rule — everything exits
    /// directly, only per-destination into-tunnel routes (<see cref="AddTunnelRoute"/>) enter the mesh. Idempotent like
    /// <see cref="SetupFullTunnel"/> (clears any state left by a previous run first). LAN bypass rules are deliberately NOT
    /// installed — in local-default mode everything is already direct.</summary>
    public static void SetupLocalExitBase(string iface)
    {
        TeardownFullTunnel(); // converge over a crashed run — also clears a stale global rule from a previous mode
        RunIpc($"route replace 100.64.0.0/16 dev {iface} table {Rt.Table}");
        RunIpc($"route replace default dev {iface} table {Rt.Table}"); // the into-tunnel /32 rules point here; nothing else does (no catch-all rule)
        RunIpc($"rule add fwmark {MeshNode.SocketMark}/0xffffffff priority {Rt.PrioMarked} lookup main"); // idnet's own traffic stays physical even if a global rule is added live later
    }

    /// <summary>Add ONLY the global default-via-tunnel rule — the last piece of <see cref="SetupFullTunnel"/> — so a live session can switch local-default → full tunnel without reconnecting. Idempotent: delete-then-add converges over any prior state. LAN bypass rules come with it (the catch-all would otherwise swallow them) — same priority slot as in <see cref="SetupFullTunnel"/>.</summary>
    public static void InstallGlobalTunnelDefault(IReadOnlyList<string>? localSubnets = null)
    {
        if (localSubnets is not null)
        {
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                try { RunIpc($"rule add to {trimmed} priority {Rt.PrioMarked - 1} lookup main"); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"local subnet bypass failed for {trimmed}: {ex.Message}"); } // one bad CIDR must not block the mode switch — same tolerance as SetupFullTunnel
            }
        }

        RunIpcQuiet($"rule del priority {Rt.PrioTunnel}"); // absent in the normal case — this makes 'add' converge regardless of what a crashed run left behind
        RunIpc($"rule add priority {Rt.PrioTunnel} lookup {Rt.Table}");
    }

    /// <summary>Remove ONLY the global default-via-tunnel rule (best effort, never throws) — the live full-tunnel → local-default switch; session end is covered by <see cref="TeardownFullTunnel"/>. LAN bypass rules go with it: in local-default mode everything is already direct.</summary>
    public static void RemoveGlobalTunnelDefault(IReadOnlyList<string>? localSubnets = null)
    {
        RunIpcQuiet($"rule del priority {Rt.PrioTunnel}");
        if (localSubnets is not null)
        {
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                RunIpcQuiet($"rule del to {trimmed} priority {Rt.PrioMarked - 1}"); // stale ones are harmless either way — this keeps `ip rule` honest
            }
        }
    }

    /// <summary>The <c>ip</c> arguments carving one destination OUT of the tunnel (direct exit) — TUN-default mode, for domains whose rule says local. Same priority slot as LAN bypass rules: first match wins over the catch-all.</summary>
    internal static string DirectRouteCommand(IPAddress ip) => $"rule add to {ip}/32 priority {Rt.PrioMarked - 1} lookup main";

    /// <summary>The <c>ip</c> arguments sending one destination INTO the tunnel — LOCAL-default mode, for domains whose rule names a real node.</summary>
    internal static string TunnelRouteCommand(IPAddress ip) => $"rule add to {ip}/32 priority {Rt.PrioTunnel} lookup {Rt.Table}";

    public static void AddDirectRoute(IPAddress ip) { RunIpcQuiet($"rule del to {ip}/32 priority {Rt.PrioMarked - 1} lookup main"); RunIpc(DirectRouteCommand(ip)); } // delete-then-add: idempotent over stale state
    public static void RemoveDirectRoute(IPAddress ip) => RunIpcQuiet($"rule del to {ip}/32 priority {Rt.PrioMarked - 1} lookup main");
    public static void AddTunnelRoute(IPAddress ip) { RunIpcQuiet($"rule del to {ip}/32 priority {Rt.PrioTunnel} lookup {Rt.Table}"); RunIpc(TunnelRouteCommand(ip)); } // delete-then-add: idempotent over stale state
    public static void RemoveTunnelRoute(IPAddress ip) => RunIpcQuiet($"rule del to {ip}/32 priority {Rt.PrioTunnel} lookup {Rt.Table}");

    /// <summary>Send an ADVERTISED LAN subnet into the tunnel — LOCAL-default mode only (plan exit-node-lan-access): traffic for a CIDR some gateway says it can reach goes through the mesh to get there. Own priority slot (<see cref="Rt.PrioTunnelSubnet"/>) so these rules coexist with, and are removed independently of, the catch-all at <see cref="Rt.PrioTunnel"/> (whose non-selective delete would eat them). Delete-then-add: idempotent over stale state. Linux-only — other platforms refuse by name in their platform layer.</summary>
    public static void AddTunnelSubnet(string cidr) { RunIpcQuiet($"rule del to {cidr} priority {Rt.PrioTunnelSubnet} lookup {Rt.Table}"); RunIpc($"rule add to {cidr} priority {Rt.PrioTunnelSubnet} lookup {Rt.Table}"); }

    /// <summary>Remove the into-tunnel rule for an advertised LAN subnet (best effort, never throws) — its gateway left or was demoted.</summary>
    public static void RemoveTunnelSubnet(string cidr) => RunIpcQuiet($"rule del to {cidr} priority {Rt.PrioTunnelSubnet} lookup {Rt.Table}");

    /// <summary>Crash recovery: remove full-tunnel rules/table and the DNS-redirection chain left behind (also
    /// used as systemd ExecStopPost / launchd recovery). No server IP is known here, so on macOS this flushes the
    /// /1 defaults only.</summary>
    public static void CleanupRouting()
    {
        TeardownFullTunnel();
        DnsRedirect.Remove(); // Linux-only, best effort (no-op elsewhere)
        if (OperatingSystem.IsMacOS())
        {
            MacNetConfig.RemoveResolver(); // the mesh zone goes back to the system resolver
        }
    }

    /// <summary>Wait for an overlay IP to appear — the server hands one out at registration (success), so this polls
    /// a value provider until it is set or the timeout expires. Depends on the VALUE, not on MeshNode: any holder of
    /// an assigned-IP source can use it.</summary>
    public static async Task<IPAddress?> WaitForOverlayIpAsync(Func<IPAddress?> overlayIp, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (overlayIp() is { } ip)
            {
                return ip;
            }

            await Task.Delay(100);
        }
        return null;
    }

    /// <summary>Resolve a server host to an IPv4 endpoint (literal addresses pass through; the mesh is IPv4-only).</summary>
    public static IPEndPoint ResolveEp(string host, int port) =>
        System.Net.Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork) is IPAddress ip
            ? new IPEndPoint(ip, port)
            : throw new Exception($"cannot resolve '{host}' to an IPv4 address");

    /// <summary>Run an <c>ip</c> command, throwing with its stderr when it fails.</summary>
    public static void RunIpc(string arguments)
    {
        var psi = new ProcessStartInfo("ip", arguments) { RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new Exception($"`ip {arguments}` failed: {err.Trim()}");
        }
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
