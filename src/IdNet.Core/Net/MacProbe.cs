using System.Net;

namespace IdNet.Core.Net;

/// <summary>Pure parsers behind the read-only macOS diagnostics probes (plan diagnostics-doctor-page task 04). The command
/// runners live in <c>MacPlatform</c>; these functions take CAPTURED output only, so CI feeds them real-format fixture text.
/// Both carry the FM2 lesson from <see cref="MacNetConfig.ResolveGateway"/>: Darwin's <c>ifconfig</c>/<c>route</c> indent
/// their fields ("    interface: en0") — always trim before matching or nothing ever hits on a real mac.</summary>
public static class MacProbe
{
    /// <summary>Name prefix of our TUN device (<c>MacTun</c> rides the built-in utun kernel control socket).</summary>
    public const string TunPrefix = "utun";

    /// <summary>One IPv4 address held by a utun unit: interface + address.</summary>
    public sealed record AddrEntry(string Iface, IPAddress Ip);

    /// <summary>Parses <c>ifconfig -a</c> output into its utun IPv4 entries. Interface headers are unindented
    /// (<c>utun4: flags=8051&lt;...&gt; mtu 1400</c>) and everything below belongs to the last header seen until the next one;
    /// address lines are indented under the exact family token <c>"inet "</c> — the trailing space means <c>inet6 ...</c>
    /// can never match. Non-utun interfaces (en*, lo0, bridge*) are tracked only so their addresses do NOT leak into the
    /// result.</summary>
    public static IReadOnlyList<AddrEntry> ParseUtnAddresses(string ifconfigOutput)
    {
        var entries = new List<AddrEntry>();
        var iface = "";
        foreach (var raw in ifconfigOutput.Split('\n'))
        {
            if (raw.Length == 0)
            {
                continue;
            }

            if (!char.IsWhiteSpace(raw[0])) // a header line: "utun4: flags=..." — the name runs to the first ':'
            {
                var colon = raw.IndexOf(':');
                iface = colon > 0 ? raw[..colon] : raw.Trim();
                continue;
            }

            if (!iface.StartsWith(TunPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var t = raw.TrimStart();
            if (!t.StartsWith("inet ", StringComparison.Ordinal)) // exact family token — "inet6 ..." cannot sneak past the space
            {
                continue;
            }

            var addressText = t["inet ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (addressText is not null && IPAddress.TryParse(addressText, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                entries.Add(new AddrEntry(iface, ip));
            }
        }

        return entries;
    }

    /// <summary>Whether an address sits in the mesh overlay space: CGNAT 100.64.0.0/10, which contains the default network
    /// 100.64.0.0/16 and every per-network CIDR issued today. Distinguishes OUR utun from a WireGuard or Tailscale one.</summary>
    public static bool IsOverlayAddress(IPAddress ip)
    {
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false;
        }

        var b = ip.GetAddressBytes();
        return b[0] == 100 && (b[1] & 0xC0) == 64; // 100.64.0.0 – 100.127.255.255
    }

    /// <summary>The utun entry carrying an overlay-space address — our interface. Null when no utun holds one (TUN down or a
    /// foreign tunnel only).</summary>
    public static AddrEntry? FindOverlayAddress(IEnumerable<AddrEntry> addrs)
        => addrs.FirstOrDefault(a => IsOverlayAddress(a.Ip));

    /// <summary>One field of <c>route -n get</c> output: right-aligned key, colon, value — trim BOTH sides (the FM2 note).
    /// Null when the key is absent ("not found" answers carry none of them).</summary>
    public static string? ParseField(string output, string key)
    {
        foreach (var raw in output.Split('\n'))
        {
            var t = raw.TrimStart();
            if (t.StartsWith(key + ":", StringComparison.Ordinal))
            {
                var value = t[(key.Length + 1)..].Trim();
                return value.Length > 0 ? value : null;
            }
        }

        return null;
    }

    /// <summary>Whether the server escape route works: <c>route -n get -inet &lt;serverIp&gt;</c> must answer with a NON-utun
    /// interface. An answer naming utun means the /1 split swallowed the host carve-out — idnet's own control traffic would
    /// ride its own tunnel (the FM2 self-DoS signature).</summary>
    public static bool EscapeRouteIsPhysical(string routeGetOutput)
        => ParseField(routeGetOutput, "interface") is { } iface && !iface.StartsWith(TunPrefix, StringComparison.Ordinal);

    /// <summary>Does a <c>route -n get default</c> answer describe a real default route — a <c>gateway:</c> or
    /// <c>interface:</c> field present (both sides trimmed, the FM2 lesson)? A host without one makes route(8) exit
    /// non-zero instead. The uplink fact of plan #177: dead network vs FM2 self-DoS.</summary>
    public static bool HasDefaultRoute(string routeGetOutput)
        => ParseField(routeGetOutput, "gateway") is not null || ParseField(routeGetOutput, "interface") is not null;

    /// <summary>Whether a pf-config body carries an app-direct pf block (<see cref="PfAppDirect"/>): its begin marker on a line of
    /// its own (indentation tolerated, like the strip). Nothing writes such a block any more — issue #19 terminated the relay in
    /// userspace and retired the pf redirection — so a hit is a stale block of an older-version run, see
    /// <see cref="AppDirectVerdict"/>.</summary>
    public static bool HasAppDirectBlock(string pfConf)
    {
        foreach (var raw in pfConf.Split('\n'))
        {
            if (raw.TrimStart().StartsWith(PfAppDirect.MarkerBegin, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The doctor's reading of the app-direct pf block (issue #19): <c>pf.conf</c> is expected to carry no such block in
    /// any mode — the relay terminates in userspace and installs no rule, so a block that is there was left by a run that never
    /// cleaned up, whether or not an app-mode session is running now. Null note = nothing to say (no block).</summary>
    public static (bool Ok, string? Note) AppDirectVerdict(bool hasBlock) => hasBlock
        ? (false, "stale app-direct pf block in /etc/pf.conf — run cleanup-routing (the relay no longer uses pf)")
        : (true, null);

    // ---- leak guard verdict (plan leak-guard-desktop task 07) ----------------------------------------------------

    /// <summary>Judge the installed macOS leak guard from the raw <c>/etc/pf.conf</c> text: the idnet LEAK-GUARD marker
    /// block must be present with its explicit <c>block drop out quick all</c>, and pf must actually be serving a ruleset
    /// (<paramref name="pfEnabled"/> from <c>pfctl -s info</c> — a conf block alone proves nothing).
    /// <paramref name="expected"/> (null = only ask whether the block stands) is compared line-wise against what
    /// <c>PfLeakGuard.Block</c> writes: interface pass (<c>on &lt;tun&gt;</c>), LAN passes (<c>to &lt;cidr&gt;</c>), the
    /// <c>&lt;idnetguard&gt;</c>/<c>&lt;idnetguard_doh&gt;</c> const tables and the control/443 port rules.</summary>
    public static (bool Installed, bool AllowListMatches, string Detail) ParseGuard(string pfConf, bool pfEnabled, GuardPolicy? expected)
    {
        var lines = pfConf.Split('\n').Select(l => l.Trim()).ToList();
        var begin = lines.FindIndex(l => l.StartsWith(PfLeakGuard.MarkerBegin, StringComparison.Ordinal));
        var end = lines.FindIndex(l => l.StartsWith(PfLeakGuard.MarkerEnd, StringComparison.Ordinal));
        if (begin < 0 || end < 0 || end <= begin)
        {
            return (false, true, "no leak-guard block in /etc/pf.conf");
        }

        var block = lines.Skip(begin + 1).Take(end - begin - 1).ToList();
        if (!block.Any(l => l.StartsWith("block drop out quick all", StringComparison.Ordinal)))
        {
            return (false, true, "leak-guard block present but its final deny is gone");
        }

        if (!pfEnabled)
        {
            return (false, true, "leak-guard block loaded but pf is not serving it (Status: disabled)");
        }

        if (expected is null)
        {
            return (true, true, $"{block.Count} pf lines deny outbound (intent not compared)");
        }

        var missing = new List<string>();
        if (expected.TunnelInterface is { Length: > 0 } tun && !block.Any(l => l.Contains($"on {tun} ", StringComparison.Ordinal)))
        {
            missing.Add($"on {tun}");
        }

        foreach (var cidr in expected.LanCidrs)
        {
            if (!block.Any(l => l.Contains($"to {cidr} ", StringComparison.Ordinal) && l.StartsWith("pass out quick inet", StringComparison.Ordinal)))
            {
                missing.Add($"to {cidr}");
            }
        }

        var serverTable = block.FirstOrDefault(l => l.Contains($"<{PfLeakGuard.ServerTable}>", StringComparison.Ordinal) && l.StartsWith("table", StringComparison.Ordinal)) ?? "";
        var dohTable = block.FirstOrDefault(l => l.Contains($"<{PfLeakGuard.DohTable}>", StringComparison.Ordinal) && l.StartsWith("table", StringComparison.Ordinal)) ?? "";
        if (expected.ServerAddresses.Count > 0)
        {
            foreach (var ip in expected.ServerAddresses)
            {
                if (!serverTable.Contains(ip, StringComparison.Ordinal))
                {
                    missing.Add($"server {ip}");
                }
            }

            if (!block.Any(l => l.Contains($"port {expected.ControlTcpPort} ", StringComparison.Ordinal) && l.Contains("proto tcp", StringComparison.Ordinal)))
            {
                missing.Add($"tcp/{expected.ControlTcpPort}");
            }

            if (!block.Any(l => l.Contains($"port {expected.ControlUdpPort} ", StringComparison.Ordinal) && l.Contains("proto udp", StringComparison.Ordinal)))
            {
                missing.Add($"udp/{expected.ControlUdpPort}");
            }
        }

        foreach (var ip in expected.DoHAddresses ?? [])
        {
            if (!dohTable.Contains(ip, StringComparison.Ordinal))
            {
                missing.Add($"doh {ip}");
            }
        }

        foreach (var (addr, port) in expected.PlainDnsAddresses ?? []) // plain forwarders (plan dns-forwarding #135): the udp+tcp pair line per entry
        {
            if (!block.Any(l => l.Contains($"to {addr} port {port} ", StringComparison.Ordinal) && l.Contains("proto { udp, tcp }", StringComparison.Ordinal)))
            {
                missing.Add($"plain {addr}/udp+tcp/{port}");
            }
        }

        return missing.Count == 0
            ? (true, true, $"{block.Count} pf lines deny outbound, allow-list matches")
            : (true, false, "missing: " + string.Join(", ", missing.Take(4)) + (missing.Count > 4 ? $" (+{missing.Count - 4} more)" : ""));
    }
}
