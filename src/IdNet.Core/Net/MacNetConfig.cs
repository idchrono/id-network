using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using IdNet.Core.Install;
using IdNet.Core.Protocol;

namespace IdNet.Core.Net;

/// <summary>macOS routing glue for the utun: address the interface, route the overlay subnet through it, and
/// full-tunnel policy routing. macOS has no fwmark/SO_MARK (Linux's loop-avoidance), so full tunnel is the
/// classic /1 default split via the utun plus a per-server <c>-host</c> escape route out the physical gateway.
/// Shells out to <c>ifconfig</c>/<c>route</c> — the same "one helper, same errors" approach as <see cref="NetConfig"/>.</summary>
public static class MacNetConfig
{
    /// <summary>Address the utun, bring it up. The connected subnet route is created automatically by
    /// <c>ifconfig</c> when the address/netmask is applied — no explicit <c>route add</c> needed (macOS 26's
    /// rewritten <c>route(8)</c> no longer resolves interface names as gateways via gethostbyname).
    /// <paramref name="ipv6"/> / <paramref name="subnetIpv6"/> (spec #639) carry the node's /128 overlay IPv6 and
    /// the network's UULA /48 — utun is dual-stack, so the v6 address rides the same ifconfig family; a /128
    /// creates no connected route of its own, so the /48 mesh route is added explicitly (gateway = the utun's own
    /// v6 address, the macOS 26 rule) after a quiet delete that converges over a previous session's row.</summary>
    public static void ConfigureInterface(string iface, IPAddress ip, string subnet = "100.64.0.0/16", IPAddress? ipv6 = null, string? subnetIpv6 = null)
    {
        if (subnetIpv6 is not null && ipv6 is not null)
        {
            RunIpcQuiet("route", $"delete -inet6 -net {subnetIpv6}"); // converge: the prefix is stable across reassigns, the gateway may be the previous assignment's
        }

        foreach (var (cmd, args) in ConfigureCommands(iface, ip, subnet, ipv6, subnetIpv6))
        {
            RunIpc(cmd, args);
        }
    }

    /// <summary>The ordered commands for <see cref="ConfigureInterface"/> (exposed for tests; no execution).</summary>
    internal static IReadOnlyList<(string Cmd, string Args)> ConfigureCommands(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null)
    {
        var prefix = NetConfig.Prefix(subnet);
        var list = new List<(string, string)>
        {
            ("ifconfig", $"{iface} inet {ip} {Netmask(prefix)}"),
            ("ifconfig", $"{iface} mtu 1400"),
            ("ifconfig", $"{iface} up"),
        };
        if (ipv6 is not null && subnetIpv6 is not null) // spec #639: the dual-stack halves — /128 address + the /48 mesh route via the utun's own v6 address
        {
            list.Add(("ifconfig", $"{iface} inet6 {ipv6} prefixlen 128"));
            list.Add(("route", $"add -inet6 -net {subnetIpv6} {ipv6}"));
        }

        return list;
    }

    /// <summary>Full tunnel: two /1 default routes via the utun (all of IPv4, without touching the real default
    /// route) plus a host route for the server out the physical gateway, so idnet's own control/data traffic
    /// escapes instead of looping back into its own tunnel. Order is load-bearing: LAN bypass first (the /1 split
    /// would swallow it), then the server escape, then the /1 pair — the control path must never stand carved
    /// out of nothing while the tunnel defaults install. <paramref name="localSubnets"/> are CIDRs that must stay
    /// on the physical interface (LAN bypass). On macOS 26 the rewritten <c>route(8)</c> no longer resolves
    /// interface names as gateways, so the utun's own <paramref name="overlayIp"/> is used instead.
    /// <paramref name="overlayIpv6"/> (spec #639) adds the v6 twin: the <c>::/1</c> + <c>8000::/1</c> split via
    /// the utun's own v6 address — the mesh's /48 route is ConfigureInterface's (it survives this teardown-first);
    /// null = the v4 shape, byte-identical to before.</summary>
    public static void SetupFullTunnel(string iface, IPAddress serverIp, IPAddress overlayIp, IReadOnlyList<string>? localSubnets = null, IPAddress? overlayIpv6 = null)
    {
        var directlyConnected = DirectlyConnectedCidrs();
        TeardownFullTunnel(serverIp, localSubnets, directlyConnected);
        var gw = ResolveGateway(serverIp);
        // Without the physical gateway there is no escape route for idnet's own traffic — installing the /1
        // defaults would black-hole the control link within a minute. Refuse; the caller falls back to split mode.
        if (gw is null)
        {
            throw new InvalidOperationException($"could not resolve the physical gateway for {serverIp}");
        }

        foreach (var (cmd, args) in FullTunnelCommands(iface, serverIp, gw, overlayIp, localSubnets, directlyConnected, overlayIpv6))
        {
            RunIpc(cmd, args);
        }
    }

    /// <summary>The ordered commands for <see cref="SetupFullTunnel"/> (exposed for tests; no execution).</summary>
    internal static IReadOnlyList<(string Cmd, string Args)> FullTunnelCommands(string iface, IPAddress serverIp, IPAddress? gw, IPAddress overlayIp,
        IReadOnlyList<string>? localSubnets = null, IReadOnlyCollection<string>? directlyConnected = null, IPAddress? overlayIpv6 = null)
    {
        var tunGw = overlayIp.ToString();
        var list = new List<(string, string)>();
        if (gw is not null)
        {
            foreach (var cidr in LanBypassTargets(localSubnets, directlyConnected))
            {
                list.Add(("route", $"add -net {cidr} {gw}"));
            }
        }
        // The escape is installed BEFORE the /1 flip (the #177 invariant, matching InstallGlobalTunnelDefault and the
        // other platforms): if a later command fails, the control path is already carved out of the tunnel — the
        // reverse order left the /1s dragging idnet's own traffic into its own tunnel: a permanent FM2 self-DoS.
        if (gw is not null)
        {
            list.Add(("route", $"add -host {serverIp} {gw}"));
        }
        list.Add(("route", $"add -net 0.0.0.0/1 {tunGw}"));
        list.Add(("route", $"add -net 128.0.0.0/1 {tunGw}"));
        if (overlayIpv6 is not null) // spec #639: the v6 /1 split — the utun's own v6 address is the gateway (macOS 26 rule); no v6 LAN bypass or escape (LAN subnets stay v4, the server is dialed over v4)
        {
            var tunGw6 = overlayIpv6.ToString();
            list.Add(("route", $"add -inet6 -net ::/1 {tunGw6}"));
            list.Add(("route", $"add -inet6 -net 8000::/1 {tunGw6}"));
        }

        return list;
    }

    /// <summary>Remove the full-tunnel routes. With <paramref name="serverIp"/> the per-server escape route is
    /// removed too; without it the /1 defaults are flushed (crash recovery — <c>cleanup-routing</c>).</summary>
    public static void TeardownFullTunnel(IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null) =>
        TeardownFullTunnel(serverIp, localSubnets, DirectlyConnectedCidrs());

    private static void TeardownFullTunnel(IPAddress? serverIp, IReadOnlyList<string>? localSubnets, IReadOnlyCollection<string>? directlyConnected)
    {
        foreach (var (cmd, args) in TeardownCommands(serverIp, localSubnets, directlyConnected))
        {
            RunIpcQuiet(cmd, args);
        }
    }

    /// <summary>The LAN bypass CIDRs that actually need a route out the physical gateway: the configured local-row CIDRs
    /// minus any already covered by a directly-connected physical subnet. A connected subnet's own route is more specific
    /// than the /1 split already, so it stays bypassed without help; adding a gateway route for it would replace that
    /// connected route with a self-referential one (the gateway resolves through the route being replaced), which reads
    /// as "Network is unreachable" / "No route to host" for the LAN, the DNS server and the server escape alike.</summary>
    internal static IReadOnlyList<string> LanBypassTargets(IReadOnlyList<string>? localSubnets, IReadOnlyCollection<string>? directlyConnected)
    {
        var direct = new List<Ipv4Cidr.Parsed>();
        foreach (var cidr in directlyConnected ?? [])
        {
            if (Ipv4Cidr.TryParse(cidr, out var parsed))
            {
                direct.Add(parsed);
            }
        }

        var targets = new List<string>();
        foreach (var raw in localSubnets ?? [])
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (Ipv4Cidr.TryParse(trimmed, out var candidate)
                && direct.Any(d => d.PrefixLen <= candidate.PrefixLen && Ipv4Cidr.Contains(d, candidate.Network)))
            {
                continue; // already on-link: the connected route beats the /1 split without a gateway route
            }

            targets.Add(trimmed);
        }

        return targets;
    }

    /// <summary>The live directly-connected IPv4 subnets of the physical interfaces (loopback and tunnel interfaces
    /// excluded) — the same interface-table truth the leak guard's LAN allow-list uses. Best effort: an unreadable table
    /// reads as none, keeping the bypass commands unchanged.</summary>
    internal static IReadOnlyList<string> DirectlyConnectedCidrs()
    {
        var cidrs = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!MacProbe.IsPhysicalLanInterface(ni.Name, ni.NetworkInterfaceType, ni.OperationalStatus))
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    var mask = ua.IPv4Mask;
                    if (mask is null && ua.PrefixLength is > 0 and <= 32)
                    {
                        mask = IPAddress.Parse(Netmask(ua.PrefixLength));
                    }

                    if (mask is null)
                    {
                        continue;
                    }

                    var bytes = ua.Address.GetAddressBytes();
                    var maskBytes = mask.GetAddressBytes();
                    var net = new byte[4];
                    var prefix = 0;
                    for (var i = 0; i < 4; i++)
                    {
                        net[i] = (byte)(bytes[i] & maskBytes[i]);
                        prefix += System.Numerics.BitOperations.PopCount(maskBytes[i]);
                    }

                    if (prefix is > 0 and <= 32)
                    {
                        cidrs.Add($"{new IPAddress(net)}/{prefix}");
                    }
                }
            }
        }
        catch
        {
            // interface table unreadable — no direct CIDRs known; the bypass list is then kept verbatim
        }

        return cidrs;
    }

    /// <summary>Re-establish the server escape route after an OS network change (plan #177): converge the escape host route
    /// onto the CURRENT physical gateway, delete-then-add. The fresh gateway comes from the plain default route
    /// (<c>route -n get default</c>) — the /1 split deliberately never touches 0.0.0.0/0, so it still answers with the
    /// physical WAN even with the tunnel installed; <see cref="ResolveGateway"/> asks about the server IP and would now
    /// answer with the utun itself (the very FM2 loop the escape exists to avoid). Best effort like the teardown.</summary>
    public static void RefreshControlEscape(IPAddress serverIp)
    {
        string defaultRoute;
        try
        {
            defaultRoute = CaptureIpc("route", "-n get default"); // failing (non-zero) = no default route YET mid-handover — leave the old line, the next re-dial retries
        }
        catch
        {
            return;
        }

        foreach (var (cmd, args) in RefreshEscapeCommands(defaultRoute, serverIp))
        {
            RunIpcQuiet(cmd, args);
        }
    }

    /// <summary>The pure judgement behind <see cref="RefreshControlEscape"/>: the converged escape commands (delete-then-add
    /// via the default route's gateway), or NO commands when the default route is not physical (a utun answer would install
    /// the loop we are repairing), carries no parseable gateway (link default — the old line is as good as any), or the
    /// interface is unresolvable. Testable seam — <paramref name="defaultRouteOutput"/> is real <c>route(8)</c> output.</summary>
    internal static IReadOnlyList<(string Cmd, string Args)> RefreshEscapeCommands(string defaultRouteOutput, IPAddress serverIp)
    {
        if (!MacProbe.EscapeRouteIsPhysical(defaultRouteOutput)
            || MacProbe.ParseField(defaultRouteOutput, "gateway") is not { } gwText || !IPAddress.TryParse(gwText, out var gw))
        {
            return [];
        }

        return [("route", $"delete -host {serverIp}"), ("route", DirectHostRouteCommand(serverIp, gw))];
    }

    /// <summary>Shared bounded runner (#245) — every ifconfig/route/pfctl spawn waits under a bound; a hung tool
    /// kills its tree and names itself (with the timeout) in the thrown/carried message.</summary>
    private static readonly ProcessRunner Runner = new();

    /// <summary>Seconds-scale bound for the reads/probes (route -n get, pfctl -s …).</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Bound for the mutating route/ifconfig commands — each answers in milliseconds; the bound is for a wedged tool.</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Run <paramref name="command"/> and return its stdout, throwing with the command's stderr on a non-zero exit
    /// (the same behavior as before, now shared): the leak-guard anchor verify, the <c>pfctl -s info</c> probe and the
    /// Apple/exit-node reads all need the output, not just the exit code. <see cref="RunIpc"/> stays the exit-code-only path.</summary>
    internal static string CaptureIpc(string command, string arguments)
    {
        var result = Runner.Run(command, ProcessRunner.SplitArguments(arguments), ProbeTimeout);
        if (result.ExitCode != 0)
        {
            throw new Exception($"`{command} {arguments}` failed: {result.StandardError.Trim()}");
        }

        return result.StandardOutput;
    }

    internal static IReadOnlyList<(string Cmd, string Args)> TeardownCommands(IPAddress? serverIp, IReadOnlyList<string>? localSubnets = null,
        IReadOnlyCollection<string>? directlyConnected = null)
    {
        var list = new List<(string, string)>();
        foreach (var cidr in LanBypassTargets(localSubnets, directlyConnected))
        {
            list.Add(("route", $"delete -net {cidr}"));
        }
        if (serverIp is not null)
        {
            list.Add(("route", $"delete -host {serverIp}"));
        }

        list.Add(("route", "delete -net 0.0.0.0/1"));
        list.Add(("route", "delete -net 128.0.0.0/1"));
        list.Add(("route", "delete -inet6 -net ::/1"));      // spec #639: the v6 /1 split goes with its v4 twin — absent reads as success (a v4-only session never installed it)
        list.Add(("route", "delete -inet6 -net 8000::/1"));
        return list;
    }

    // ---- local exit node: per-destination host routes (plan local-exit-node) ------------------------------
    // The macOS full tunnel is a /1 split in the MAIN table — so "carve one destination out" and "send one destination
    // into the tunnel" are both plain host routes, exactly like the server escape route.

    /// <summary>The <c>route</c> arguments carving one destination OUT of the /1 split (direct exit) — TUN-default mode.</summary>
    internal static string DirectHostRouteCommand(IPAddress ip, IPAddress physicalGw) => $"add -host {ip} {physicalGw}";

    /// <summary>The <c>route</c> arguments sending one destination INTO the tunnel via the utun's overlay address (macOS 26
    /// route(8): a gateway must be an address, not an interface name).</summary>
    internal static string TunnelHostRouteCommand(IPAddress ip, IPAddress overlayIp) => $"add -host {ip} {overlayIp.ToString()}";

    /// <summary>Add ONLY the global tunnel default — the /1 pair plus the server escape route (no SO_MARK on Darwin: without it idnet's own control link would loop into its own tunnel). The gateway must be resolved BEFORE the /1s exist, or every lookup answers with the utun itself. No interface name is needed anywhere: macOS 26 route(8) takes addresses as gateways. LAN bypass routes come with it (the /1 split would otherwise swallow them), in <see cref="FullTunnelCommands"/> order — before the /1s. <paramref name="overlayIpv6"/> (spec #639) adds the v6 /1 split via the utun's own v6 address — null = the v4 shape.</summary>
    public static void InstallGlobalTunnelDefault(IPAddress serverIp, IPAddress overlayIp, IReadOnlyList<string>? localSubnets = null, IPAddress? overlayIpv6 = null)
    {
        var gw = ResolveGateway(serverIp); // MUST precede the /1 install — afterwards `route get` returns the tunnel itself
        if (gw is null)
        {
            throw new InvalidOperationException($"could not resolve the physical gateway for {serverIp}");
        }

        RunIpcQuiet("route", $"delete -host {serverIp}"); // converge over stale state, like SetupFullTunnel's teardown-first
        foreach (var cidr in LanBypassTargets(localSubnets, DirectlyConnectedCidrs()))
        {
            RunIpc("route", $"add -net {cidr} {gw}"); // LAN stays physical — mirrors FullTunnelCommands' order (before the /1s)
        }

        RunIpc("route", $"add -host {serverIp} {gw}");
        RunIpcQuiet("route", "delete -net 0.0.0.0/1");
        RunIpcQuiet("route", "delete -net 128.0.0.0/1");
        RunIpc("route", $"add -net 0.0.0.0/1 {overlayIp.ToString()}");
        RunIpc("route", $"add -net 128.0.0.0/1 {overlayIp.ToString()}");
        if (overlayIpv6 is not null) // spec #639: the v6 /1 split — delete-then-add converges over a crashed run
        {
            var tunGw6 = overlayIpv6.ToString();
            RunIpcQuiet("route", "delete -inet6 -net ::/1");
            RunIpcQuiet("route", "delete -inet6 -net 8000::/1");
            RunIpc("route", $"add -inet6 -net ::/1 {tunGw6}");
            RunIpc("route", $"add -inet6 -net 8000::/1 {tunGw6}");
        }
    }

    /// <summary>Remove ONLY the global tunnel default (best effort, never throws) — the live full-tunnel → local-default switch; session end is covered by <see cref="TeardownFullTunnel"/>. The v6 /1 split goes with it (spec #639 — absent reads as success).</summary>
    public static void RemoveGlobalTunnelDefault(IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null)
    {
        foreach (var cidr in LanBypassTargets(localSubnets, DirectlyConnectedCidrs()))
        {
            RunIpcQuiet("route", $"delete -net {cidr}"); // stale ones are harmless either way — this keeps `route -n get` honest
        }

        RunIpcQuiet("route", "delete -net 0.0.0.0/1");
        RunIpcQuiet("route", "delete -net 128.0.0.0/1");
        RunIpcQuiet("route", "delete -inet6 -net ::/1");
        RunIpcQuiet("route", "delete -inet6 -net 8000::/1");
        if (serverIp is not null)
        {
            RunIpcQuiet("route", $"delete -host {serverIp}"); // the escape route goes with its /1s — in local-default mode idnet's own traffic takes the physical default naturally
        }
    }

    public static void AddDirectRoute(IPAddress ip, IPAddress physicalGw) { RunIpcQuiet("route", $"delete -host {ip}"); RunIpc("route", DirectHostRouteCommand(ip, physicalGw)); } // delete-then-add: idempotent over stale state
    public static void RemoveDirectRoute(IPAddress ip) => RunIpcQuiet("route", $"delete -host {ip}"); // best effort by contract — the delete matches destination only
    public static void AddTunnelRoute(IPAddress ip, IPAddress overlayIp) { RunIpcQuiet("route", $"delete -host {ip}"); RunIpc("route", TunnelHostRouteCommand(ip, overlayIp)); } // delete-then-add: idempotent over stale state
    public static void RemoveTunnelRoute(IPAddress ip) => RunIpcQuiet("route", $"delete -host {ip}");

    /// <summary>The <c>route</c> arguments sending a whole CIDR INTO the tunnel via the utun's overlay address —
    /// LOCAL-default mode, for ip rows that name a real node (issue #622; the <c>-net</c> form of
    /// <see cref="TunnelHostRouteCommand"/>). The CIDR's prefix length beats the /1 halves by longest-prefix alone.</summary>
    internal static string TunnelPrefixRouteCommand(string cidr, IPAddress overlayIp) => $"add -net {cidr} {overlayIp.ToString()}";

    public static void AddTunnelPrefixRoute(string cidr, IPAddress overlayIp) { RunIpcQuiet("route", $"delete -net {cidr}"); RunIpc("route", TunnelPrefixRouteCommand(cidr, overlayIp)); } // delete-then-add: idempotent over stale state
    public static void RemoveTunnelPrefixRoute(string cidr) => RunIpcQuiet("route", $"delete -net {cidr}"); // best effort by contract — the delete matches destination only

    /// <summary>The gateway that would carry traffic to <paramref name="serverIp"/> on the CURRENT (physical)
    /// routing table — the real egress, used to carve the server back out of a full tunnel. Null if unresolvable.</summary>
    public static IPAddress? ResolveGateway(IPAddress serverIp)
    {
        try
        {
            var result = Runner.Run("route", ["-n", "get", "-inet", serverIp.ToString()], ProbeTimeout);
            foreach (var line in result.StandardOutput.Split('\n'))
            {
                // route(8) indents its fields ("    gateway: 192.168.x.x") — trim before matching, or this never hits on macOS.
                var t = line.TrimStart();
                if (t.StartsWith("gateway:", StringComparison.Ordinal))
                {
                    return IPAddress.Parse(t["gateway:".Length..].Trim());
                }
            }

            return null;
        }
        catch { return null; } // best effort: no escape route rather than a failed full-tunnel setup
    }

    /// <summary>The interface owning the CURRENT default route — the WAN an exit node will NAT onto (<c>route -n get default</c>).
    /// An exit node does not full-tunnel itself, so there is no server IP to resolve against; the plain default entry IS its uplink.
    /// Null if unresolvable (no active uplink).</summary>
    public static string? ResolveDefaultInterface()
    {
        try
        {
            var result = Runner.Run("route", ["-n", "get", "default"], ProbeTimeout);
            return ParseInterface(result.StandardOutput);
        }
        catch { return null; } // best effort: no NAT rather than a failed exit-node setup
    }

    /// <summary>The "interface:" field of route(8) get-output (pure — testable off-macOS). Null when absent.</summary>
    internal static string? ParseInterface(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            // route(8) indents its fields ("    interface: en0") — trim before matching, or this never hits on macOS.
            var t = line.TrimStart();
            if (t.StartsWith("interface:", StringComparison.Ordinal))
            {
                return t["interface:".Length..].Trim();
            }
        }
        return null;
    }

    /// <summary>IPv4 netmask (dotted quad) for a prefix length ("100.64.0.0/16" → 255.255.0.0). Built octet by
    /// octet — <c>new IPAddress(uint)</c> reads the uint little-endian, so a uint mask comes out byte-reversed.</summary>
    public static string Netmask(int prefix)
    {
        if (prefix is < 0 or > 32)
        {
            prefix = 16;
        }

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
        var result = Runner.Run(command, ProcessRunner.SplitArguments(arguments), CommandTimeout);
        if (result.ExitCode != 0)
        {
            throw new Exception($"`{command} {arguments}` failed: {result.StandardError.Trim()}");
        }
    }

    public static void RunIpcQuiet(string command, string arguments)
    {
        try
        {
            Runner.Run(command, ProcessRunner.SplitArguments(arguments), CommandTimeout);
        }
        catch { /* ignore — teardown/cleanup path; a #245 timeout is swallowed like every other failure here */ }
    }
}
