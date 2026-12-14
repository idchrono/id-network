using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace IdNet.Core.Net;

/// <summary>Pure parsers behind the read-only macOS diagnostics probes (plan diagnostics-doctor-page task 04). The command
/// runners live in <c>MacPlatform</c>; these functions take CAPTURED output only, so CI feeds them real-format fixture text.
/// Both carry the FM2 lesson from <see cref="MacNetConfig.ResolveGateway"/>: Darwin's <c>ifconfig</c>/<c>route</c> indent
/// their fields ("    interface: en0") — always trim before matching or nothing ever hits on a real mac.</summary>
public static class MacProbe
{
    /// <summary>Name prefix of our TUN device (<c>MacTun</c> rides the built-in utun kernel control socket).</summary>
    public const string TunPrefix = "utun";

    /// <summary>Whether a <see cref="NetworkInterface"/> row describes a live physical LAN interface: up, not
    /// loopback or a .NET-recognised tunnel, and not a macOS <c>utun</c> — macOS reports utun units as
    /// <see cref="NetworkInterfaceType.Unknown"/>, so without the name check the mesh TUN (its point-to-point mask
    /// reads as 100.0.0.0/8) leaks into the LAN allow-list and bypass-CIDR filter.</summary>
    public static bool IsPhysicalLanInterface(string name, NetworkInterfaceType type, OperationalStatus status) =>
        status == OperationalStatus.Up
        && type is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
        && !name.StartsWith(TunPrefix, StringComparison.Ordinal);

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

    /// <summary><c>pfctl -sr</c>'s rule-text dialect for the builder's: pfctl prints a single port as <c>port = 7098</c>,
    /// <c>PfLeakGuard.Block</c> writes <c>port 7098</c>. Collapsing the equality spacing lets both sides meet — the same
    /// class of gap <see cref="LinuxProbe.NormalizeSavedRule"/> bridges for iptables-save's dialect (issue #175).</summary>
    private static string NormalizeRule(string line) => line.Replace(" = ", " ", StringComparison.Ordinal).Trim();

    /// <summary>Judge the installed macOS leak guard from <c>pfctl -a com.apple/000.idnet -s rules</c> — the guard ANCHOR's
    /// rule text (issue #254), never a marker block in the host's <c>/etc/pf.conf</c>. The anchor must carry the explicit
    /// <c>block drop out quick all</c>, pf must actually be serving a ruleset (<paramref name="pfEnabled"/> from
    /// <c>pfctl -s info</c> — a loaded anchor proves nothing when pf is off) AND the live main ruleset must attach the
    /// stock <c>anchor "com.apple/*"</c> wildcard (<paramref name="anchorAttached"/> from <c>pfctl -sr</c>): an unattached
    /// anchor is inert, so reporting it installed would be a lie.
    /// <paramref name="expected"/> (null = only ask whether the block stands) is compared against the fragments that
    /// survive <c>-s rules</c>: the tunnel pass (<c>on &lt;tun&gt;</c>), every LAN pass (<c>to &lt;cidr&gt;</c>), the server
    /// passes (<c>to &lt;idnetguard&gt;</c> with <c>proto tcp</c>/<c>udp</c> and the expected port), the DoH pass
    /// (<c>to &lt;idnetguard_doh&gt;</c> with <c>port 443</c>) and each plain-forwarder pass (<c>to &lt;addr&gt;</c> with its
    /// port). Server/DoH table CONTENTS cannot be compared here: <c>pfctl -s rules</c> prints rule text only, never table
    /// contents, so address drift inside those tables is invisible to this read-back — rule presence with the expected
    /// port is the whole drift check for them.</summary>
    public static (bool Installed, bool AllowListMatches, string Detail) ParseGuard(
        string anchorRules, bool pfEnabled, GuardPolicy? expected, bool anchorAttached = true)
    {
        var rules = anchorRules.Split('\n').Select(NormalizeRule).Where(l => l.Length > 0).ToList();
        if (!rules.Any(l => l.StartsWith(PfLeakGuard.DenySignature, StringComparison.Ordinal)))
        {
            return (false, true, rules.Count == 0 ? "no rules in the guard anchor" : "guard anchor loaded but its final deny is gone");
        }

        if (!pfEnabled)
        {
            return (false, true, "guard anchor loaded but pf is not serving it (Status: disabled)");
        }

        if (!anchorAttached)
        {
            return (false, true, "the live ruleset does not attach anchor \"com.apple/*\" — the guard anchor is inert; fix the host /etc/pf.conf (validate with `sudo pfctl -n -f /etc/pf.conf`)");
        }

        if (expected is null)
        {
            return (true, true, $"{rules.Count} pf rules in the guard anchor (intent not compared)");
        }

        var missing = new List<string>();
        if (expected.TunnelInterface is { Length: > 0 } tun && !rules.Any(l => l.Contains($"on {tun} ", StringComparison.Ordinal)))
        {
            missing.Add($"on {tun}");
        }

        foreach (var cidr in expected.LanCidrs)
        {
            if (!rules.Any(l => l.StartsWith("pass out quick inet", StringComparison.Ordinal) && l.Contains($"to {cidr} ", StringComparison.Ordinal)))
            {
                missing.Add($"to {cidr}");
            }
        }

        if (expected.ServerAddresses.Count > 0)
        {
            if (!rules.Any(l => l.Contains($"to <{PfLeakGuard.ServerTable}>", StringComparison.Ordinal)
                && l.Contains("proto tcp", StringComparison.Ordinal)
                && l.Contains($"port {expected.ControlTcpPort} ", StringComparison.Ordinal)))
            {
                missing.Add($"tcp/{expected.ControlTcpPort}");
            }

            if (!rules.Any(l => l.Contains($"to <{PfLeakGuard.ServerTable}>", StringComparison.Ordinal)
                && l.Contains("proto udp", StringComparison.Ordinal)
                && l.Contains($"port {expected.ControlUdpPort} ", StringComparison.Ordinal)))
            {
                missing.Add($"udp/{expected.ControlUdpPort}");
            }
        }

        if ((expected.DoHAddresses?.Count ?? 0) > 0
            && !rules.Any(l => l.Contains($"to <{PfLeakGuard.DohTable}>", StringComparison.Ordinal) && l.Contains("port 443 ", StringComparison.Ordinal)))
        {
            missing.Add("doh/443");
        }

        foreach (var (addr, port) in expected.PlainDnsAddresses ?? []) // plain forwarders (plan dns-forwarding #135): one line per transport after the kernel expands the proto pair
        {
            if (!rules.Any(l => l.Contains($"to {addr} ", StringComparison.Ordinal) && l.Contains($"port {port} ", StringComparison.Ordinal)))
            {
                missing.Add($"plain {addr}/{port}");
            }
        }

        return missing.Count == 0
            ? (true, true, $"{rules.Count} pf rules in the guard anchor, allow-list matches")
            : (true, false, "missing: " + string.Join(", ", missing.Take(4)) + (missing.Count > 4 ? $" (+{missing.Count - 4} more)" : ""));
    }

    /// <summary>Whether the live main ruleset (<c>pfctl -sr</c>) still attaches Apple's filter wildcard — a top-level
    /// <c>anchor "com.apple/*"</c> line (leading indentation tolerated; pfctl may print the anchor's <c>all</c> restriction
    /// or omit it). Our guard anchor is a CHILD of that wildcard, so without this line the kernel never evaluates it and
    /// the guard is inert no matter what the anchor holds (issue #254).</summary>
    public static bool AttachesAppleWildcard(string mainRules)
    {
        const string attachment = "anchor \"com.apple/*\"";
        foreach (var raw in mainRules.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(attachment, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = line[attachment.Length..].Trim();
            if (rest.Length == 0 || rest == "all")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The host's own <c>/etc/pf.conf</c> syntax error in a failed <c>pfctl -n -f /etc/pf.conf</c>'s captured
    /// stderr, or null for every other failure (issue #254). Only a line naming <c>:&lt;line&gt;: syntax error</c> or
    /// pfctl's <c>Syntax error in config file</c> summary is the file not parsing; macOS 26's <c>Use of -f option …</c>
    /// warning, an EBUSY (<c>cannot define table … Resource busy</c>) and unrelated failures are NOT, and must never be
    /// reported as the host's syntax error. The returned line drops pfctl's <c>pfctl: </c> tool prefix so the doctor can
    /// quote it verbatim.</summary>
    public static string? HostConfParseError(string pfctlStderr)
    {
        foreach (var raw in pfctlStderr.Split('\n'))
        {
            var line = raw.Trim();
            if (!HostConfSyntaxError.IsMatch(line))
            {
                continue;
            }

            const string toolPrefix = "pfctl: ";
            return line.StartsWith(toolPrefix, StringComparison.Ordinal) ? line[toolPrefix.Length..] : line;
        }

        return null;
    }

    private static readonly Regex HostConfSyntaxError = new(
        @":\d+: syntax error|Syntax error in config file",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
