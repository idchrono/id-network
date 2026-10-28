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

    /// <summary>Whether an address sits in the mesh overlay space: CGNAT 100.64.0.0/10, which contains the legacy default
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
    /// foreign VPN only).</summary>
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

    /// <summary>Whether a pf-config body carries the app-direct reflection block (<see cref="PfAppDirect"/>, plan macos-app-groups):
    /// its begin marker on a line of its own (indentation tolerated, like the strip).</summary>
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

    /// <summary>The doctor's reading of the app-direct block (plan macos-app-groups): expected while the session runs app mode (its
    /// absence means direct verdicts are written into the utun and dropped), a leftover otherwise (a killed run — <c>cleanup-routing</c>
    /// removes it). Null note = nothing to say (no app mode, no block).</summary>
    public static (bool Ok, string? Note) AppDirectVerdict(bool hasBlock, bool appMode) => (hasBlock, appMode) switch
    {
        (true, true) => (true, "app-direct pf block installed"),
        (false, true) => (false, $"app mode is on but /etc/pf.conf has no app-direct block — \"this device\" app flows are dropped"),
        (true, false) => (false, "leftover app-direct pf block in /etc/pf.conf while not in app mode — run cleanup-routing"),
        _ => (true, null),
    };
}
