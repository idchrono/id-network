using System.Diagnostics;
using System.Net;

namespace IdNet.Core.Net;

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
        foreach (var (cmd, args) in ConfigureCommands(iface, ip, subnet))
        {
            RunIpc(cmd, args);
        }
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
        // Without the physical gateway there is no escape route for idnet's own traffic — installing the /1
        // defaults would black-hole the control link within a minute. Refuse; the caller falls back to split mode.
        if (gw is null)
        {
            throw new InvalidOperationException($"could not resolve the physical gateway for {serverIp}");
        }

        foreach (var (cmd, args) in FullTunnelCommands(iface, serverIp, gw, overlayIp, localSubnets))
        {
            RunIpc(cmd, args);
        }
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
                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (gw is not null)
                {
                    list.Add(("route", $"add -net {trimmed} {gw}"));
                }
            }
        }
        list.Add(("route", $"add -net 0.0.0.0/1 {tunGw}"));
        list.Add(("route", $"add -net 128.0.0.0/1 {tunGw}"));
        if (gw is not null)
        {
            list.Add(("route", $"add -host {serverIp} {gw}"));
        }

        return list;
    }

    /// <summary>Remove the full-tunnel routes. With <paramref name="serverIp"/> the per-server escape route is
    /// removed too; without it the /1 defaults are flushed (crash recovery — <c>cleanup-routing</c>).</summary>
    public static void TeardownFullTunnel(IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null)
    {
        foreach (var (cmd, args) in TeardownCommands(serverIp, localSubnets))
        {
            RunIpcQuiet(cmd, args);
        }
    }

    internal static IReadOnlyList<(string Cmd, string Args)> TeardownCommands(IPAddress? serverIp, IReadOnlyList<string>? localSubnets = null)
    {
        var list = new List<(string, string)>();
        if (localSubnets is not null)
        {
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                list.Add(("route", $"delete -net {trimmed}"));
            }
        }
        if (serverIp is not null)
        {
            list.Add(("route", $"delete -host {serverIp}"));
        }

        list.Add(("route", "delete -net 0.0.0.0/1"));
        list.Add(("route", "delete -net 128.0.0.0/1"));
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

    /// <summary>Add ONLY the global tunnel default — the /1 pair plus the server escape route (no SO_MARK on Darwin: without it idnet's own control link would loop into its own tunnel). The gateway must be resolved BEFORE the /1s exist, or every lookup answers with the utun itself. No interface name is needed anywhere: macOS 26 route(8) takes addresses as gateways. LAN bypass routes come with it (the /1 split would otherwise swallow them), in <see cref="FullTunnelCommands"/> order — before the /1s.</summary>
    public static void InstallGlobalTunnelDefault(IPAddress serverIp, IPAddress overlayIp, IReadOnlyList<string>? localSubnets = null)
    {
        var gw = ResolveGateway(serverIp); // MUST precede the /1 install — afterwards `route get` returns the tunnel itself
        if (gw is null)
        {
            throw new InvalidOperationException($"could not resolve the physical gateway for {serverIp}");
        }

        RunIpcQuiet("route", $"delete -host {serverIp}"); // converge over stale state, like SetupFullTunnel's teardown-first
        if (localSubnets is not null)
        {
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                RunIpc("route", $"add -net {trimmed} {gw}"); // LAN stays physical — mirrors FullTunnelCommands' order (before the /1s)
            }
        }

        RunIpc("route", $"add -host {serverIp} {gw}");
        RunIpcQuiet("route", "delete -net 0.0.0.0/1");
        RunIpcQuiet("route", "delete -net 128.0.0.0/1");
        RunIpc("route", $"add -net 0.0.0.0/1 {overlayIp.ToString()}");
        RunIpc("route", $"add -net 128.0.0.0/1 {overlayIp.ToString()}");
    }

    /// <summary>Remove ONLY the global tunnel default (best effort, never throws) — the live full-tunnel → local-default switch; session end is covered by <see cref="TeardownFullTunnel"/>.</summary>
    public static void RemoveGlobalTunnelDefault(IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null)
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

                RunIpcQuiet("route", $"delete -net {trimmed}"); // stale ones are harmless either way — this keeps `route -n get` honest
            }
        }

        RunIpcQuiet("route", "delete -net 0.0.0.0/1");
        RunIpcQuiet("route", "delete -net 128.0.0.0/1");
        if (serverIp is not null)
        {
            RunIpcQuiet("route", $"delete -host {serverIp}"); // the escape route goes with its /1s — in local-default mode idnet's own traffic takes the physical default naturally
        }
    }

    public static void AddDirectRoute(IPAddress ip, IPAddress physicalGw) { RunIpcQuiet("route", $"delete -host {ip}"); RunIpc("route", DirectHostRouteCommand(ip, physicalGw)); } // delete-then-add: idempotent over stale state
    public static void RemoveDirectRoute(IPAddress ip) => RunIpcQuiet("route", $"delete -host {ip}"); // best effort by contract — the delete matches destination only
    public static void AddTunnelRoute(IPAddress ip, IPAddress overlayIp) { RunIpcQuiet("route", $"delete -host {ip}"); RunIpc("route", TunnelHostRouteCommand(ip, overlayIp)); } // delete-then-add: idempotent over stale state
    public static void RemoveTunnelRoute(IPAddress ip) => RunIpcQuiet("route", $"delete -host {ip}");

    // ---- mesh DNS (plan server-controlled-dns, macOS form) ----------------------------------------
    // macOS has no iptables, so the Linux IDNETDNS REDIRECT chain has no equivalent. What it does have is the
    // per-domain resolver directory (man 5 resolver): a file named after a domain routes THAT domain — and only
    // it — to a nameserver, port included, which `networksetup -setdnsservers` cannot express (it takes no port).
    // So the mesh zone is claimed for the client's local resolver and every other name keeps the system path.

    /// <summary>The macOS per-domain resolver directory.</summary>
    public const string ResolverDir = "/etc/resolver";

    /// <summary>The DNS zone the mesh serves (<c>&lt;device&gt;.&lt;network&gt;.idnet</c>) — the resolver file's name.</summary>
    public const string MeshZone = "idnet";

    /// <summary>Full path of the resolver file this client owns. A literal Darwin path, not <c>Path.Combine</c> —
    /// the separator must stay '/' even when the constant is read on another build host (tests).</summary>
    public const string ResolverPath = ResolverDir + "/" + MeshZone;

    /// <summary>The resolver file's content for a local resolver on <paramref name="localPort"/> (exposed for tests).
    /// LF-terminated lines on every host — libresolv reads the file line by line.</summary>
    internal static string ResolverFile(int localPort) => string.Join('\n',
    [
        "# written by the idnet client while the mesh is up",
        "nameserver 127.0.0.1",
        $"port {localPort}",
        "",
    ]);

    /// <summary>Point <c>*.idnet</c> at the client's local resolver. Needs root (the client already is, for utun).
    /// Throws with the underlying IO error — the caller logs it and keeps the tunnel up.</summary>
    public static void InstallResolver(int localPort)
    {
        Directory.CreateDirectory(ResolverDir);
        File.WriteAllText(ResolverPath, ResolverFile(localPort));
    }

    /// <summary>Give <c>*.idnet</c> back to the system resolver (best effort, idempotent) — session teardown and
    /// crash recovery. Only ever removes the file this client writes.</summary>
    public static void RemoveResolver()
    {
        try { if (File.Exists(ResolverPath)) { File.Delete(ResolverPath); } } catch { /* best effort */ }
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
            {
                // route(8) indents its fields ("    gateway: 192.168.x.x") — trim before matching, or this never hits on macOS.
                var t = line.TrimStart();
                if (t.StartsWith("gateway:", StringComparison.Ordinal))
                {
                    return IPAddress.Parse(t["gateway:".Length..].Trim());
                }
            }
            p.WaitForExit();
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
            var psi = new ProcessStartInfo("route", "-n get default")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return ParseInterface(output);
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
        var psi = new ProcessStartInfo(command, arguments) { RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new Exception($"`{command} {arguments}` failed: {err.Trim()}");
        }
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
