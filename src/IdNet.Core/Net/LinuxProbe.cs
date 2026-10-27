using System.Globalization;
using System.Net;

namespace IdNet.Core.Net;

/// <summary>Pure parsers behind the read-only Linux diagnostics probes (plan diagnostics-doctor-page task 04). The command
/// runners live in <c>LinuxPlatform</c>; these functions take CAPTURED <c>ip</c> output only, so CI feeds them real-format
/// fixture text without ever executing anything. Kept next to <see cref="NetConfig"/> whose install commands define exactly
/// what "healthy" looks like here — the fwmark prio-99→main escape and the table-{Rt.Table} rules from
/// <see cref="SetupFullTunnel"/>.</summary>
public static class LinuxProbe
{
    /// <summary>Name prefix of our TUN device (<c>LinuxTun("idnet%d")</c> → idnet0, idnet1, …).</summary>
    public const string TunPrefix = "idnet";

    /// <summary>One IPv4 address line of <c>ip -o addr</c>: interface + address (prefix length dropped — the probe only asks
    /// who carries an address, not how wide the subnet is).</summary>
    public sealed record AddrEntry(string Iface, IPAddress Ip);

    /// <summary>Parses <c>ip -o addr show</c> output into its IPv4 entries. One address per line under <c>-o</c>, shaped
    /// <c>7: idnet0    inet 100.64.0.7/16 scope global idnet0\ ...</c> — index token, iface token, then the value after the
    /// literal <c>inet</c> token. Lines whose family token is <c>inet6</c> never match (exact-token compare), and anything
    /// unparseable is skipped rather than throwing: a probe must survive exotic interfaces (aliases, VRFs) it does not own.</summary>
    public static IReadOnlyList<AddrEntry> ParseAddresses(string ipAddrOutput)
    {
        var entries = new List<AddrEntry>();
        foreach (var raw in ipAddrOutput.Split('\n'))
        {
            var tokens = raw.Split(' ', '\t', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 2; i < tokens.Length - 1; i++) // [0]="7:", [1]=iface, "inet" first possible at [2]
            {
                if (tokens[i] != "inet")
                {
                    continue; // "inet6" differs from "inet", so v6 lines fall through untouched
                }

                var slash = tokens[i + 1].IndexOf('/');
                var addressText = slash >= 0 ? tokens[i + 1][..slash] : tokens[i + 1];
                if (IPAddress.TryParse(addressText, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    entries.Add(new AddrEntry(tokens[1], ip));
                }

                break; // one inet per line — stop scanning this one either way
            }
        }

        return entries;
    }

    /// <summary>The entry carrying our overlay address: the first on an <c>idnet*</c> interface. Null when no TUN is up.</summary>
    public static AddrEntry? FindOverlayAddress(IEnumerable<AddrEntry> addrs)
        => addrs.FirstOrDefault(a => a.Iface.StartsWith(TunPrefix, StringComparison.Ordinal));

    /// <summary>Verdict over the policy-routing rules <see cref="NetConfig"/> installs, shaped by the session's route mode
    /// (plan full-tunnel-app-domain-rules). Flags carry their own story because half-state matters: fwmark present but catch-all
    /// absent is the LOCAL base ("this device" target) working as designed, while table 200 wired and fwmark MISSING is the FM2
    /// self-DoS signature (everything including idnet's own control traffic enters table 200 → tunnel → gone).
    /// <see cref="AppRuleAtPrio97"/> is the tunnel apps' rule; <see cref="TunnelSubnetAtPrio101"/> an advertised-LAN rule;
    /// <see cref="LegacyAppRuleAtPrio101"/> an older build's app rule (crash debris). Plan traffic-rules-app-groups:
    /// <see cref="LocalAppRuleAtPrio98"/> is the "this device" apps' rule (<c>fwmark 0x4946/0xffff lookup main</c>),
    /// <see cref="LocalAppSubnetAtPrio97"/> one of their advertised-LAN rules (<c>to &lt;cidr&gt; fwmark 0x4946/0xffff lookup 200</c>).</summary>
    public sealed record RuleVerdict(bool FwmarkEscapeToMain, bool TunnelRuleAtPrio100, bool AppRuleAtPrio97 = false, bool TunnelSubnetAtPrio101 = false, bool LegacyAppRuleAtPrio101 = false,
        bool LocalAppRuleAtPrio98 = false, bool LocalAppSubnetAtPrio97 = false)
    {
        /// <summary>Both halves of the TUN-base rule pair are in place.</summary>
        public bool Complete => FwmarkEscapeToMain && TunnelRuleAtPrio100;

        /// <summary>Any rule sends something into table 200.</summary>
        public bool TableWired => TunnelRuleAtPrio100 || AppRuleAtPrio97 || TunnelSubnetAtPrio101 || LegacyAppRuleAtPrio101 || LocalAppSubnetAtPrio97;
    }

    /// <summary>Parses <c>ip rule show</c> output for the idnet rules: a line at priority <see cref="Rt.PrioMarked"/> that
    /// selects on <c>fwmark</c> AND looks up <c>main</c>; one at <see cref="Rt.PrioTunnel"/> looking up table <see cref="Rt.Table"/>
    /// with any selector (the catch-all and the per-destination into-tunnel rules of <see cref="NetConfig.TunnelRouteCommand"/>
    /// share that slot, and both are evidence the tunnel table is wired in); at <see cref="Rt.PrioAppTunnel"/> the tunnel apps' rule
    /// (masked, or the previous build's exact <c>fwmark 0x4945</c> — both current) apart from the "this device" apps' advertised-LAN
    /// rules (<c>fwmark 0x4946</c>); at <see cref="Rt.PrioDirect"/> the "this device" apps' rule (its direct /32 carve-outs carry no
    /// fwmark); and at <see cref="Rt.PrioTunnelSubnet"/> the advertised-subnet rules apart from an older build's fwmark app rule.
    /// Unparseable lines (kernel-version noise) simply match nothing.</summary>
    public static RuleVerdict ParseRules(string ipRuleOutput)
    {
        var fwmark = false;
        var tunnel = false;
        var appRule = false;
        var subnet = false;
        var legacyApp = false;
        var localRule = false;
        var localSubnet = false;
        foreach (var raw in ipRuleOutput.Split('\n'))
        {
            var colon = raw.IndexOf(':'); // "99:\tfrom all fwmark 0x4944/0xffffffff lookup main" — everything before it is the priority
            if (colon <= 0 || !int.TryParse(raw[..colon].Trim(), out var prio))
            {
                continue;
            }

            var rest = raw[(colon + 1)..];
            var toTable = rest.Contains($"lookup {Rt.Table}", StringComparison.Ordinal);
            var marked = rest.Contains("fwmark", StringComparison.Ordinal);
            if (prio == Rt.PrioMarked && marked && rest.Contains("main", StringComparison.Ordinal))
            {
                fwmark = true;
            }
            else if (prio == Rt.PrioTunnel && toTable)
            {
                tunnel = true;
            }
            else if (prio == Rt.PrioAppTunnel && toTable)
            {
                if (FwmarkOf(rest) == Rt.AppLocalMark)
                {
                    localSubnet = true; // a "this device" app's advertised LAN, kept in the tunnel
                }
                else
                {
                    appRule = true;
                }
            }
            else if (prio == Rt.PrioDirect && FwmarkOf(rest) == Rt.AppLocalMark && rest.Contains("lookup main", StringComparison.Ordinal))
            {
                localRule = true;
            }
            else if (prio == Rt.PrioTunnelSubnet && toTable)
            {
                if (marked)
                {
                    legacyApp = true; // Rt.LegacyPrioAppTunnel: the fwmark-0x4945 rule older builds put here
                }
                else
                {
                    subnet = true;
                }
            }
        }

        return new RuleVerdict(fwmark, tunnel, appRule, subnet, legacyApp, localRule, localSubnet);
    }

    /// <summary>The value of a rule line's <c>fwmark</c> selector (<c>fwmark 0x4946/0xffff</c> → 0x4946), or null without one.</summary>
    private static int? FwmarkOf(string rest)
    {
        var at = rest.IndexOf("fwmark ", StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        var token = rest[(at + "fwmark ".Length)..].TrimStart();
        var end = token.IndexOfAny([' ', '\t', '/']);
        var value = end < 0 ? token.Trim() : token[..end];
        return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(value[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var mark) ? mark : null;
    }

    /// <summary>Judge a parsed verdict against what the session's EFFECTIVE route mode should have installed (plan
    /// full-tunnel-app-domain-rules): Full → the fwmark escape at prio <see cref="Rt.PrioMarked"/> is mandatory on either base; the
    /// prio-100 rules (catch-all on the TUN base, per-domain /32s on the LOCAL base — the "this device" target, where they may
    /// legitimately be zero yet), the app rules (tunnel apps at <see cref="Rt.PrioAppTunnel"/>, "this device" apps at
    /// <see cref="Rt.PrioDirect"/> and their advertised LANs at <see cref="Rt.PrioAppTunnel"/>, plan traffic-rules-app-groups) and the
    /// advertised-subnet rules are reported, not required, since the probe cannot see the picked target or the app groups; an older
    /// build's app rule at prio <see cref="Rt.LegacyPrioAppTunnel"/> is crash debris. Mesh → NOTHING of ours may exist (the host's own
    /// routing stays untouched). A null/unknown mode judges as Full. FM2 posture (table wired without the fwmark escape) fails every mode.</summary>
    public static (bool Ok, string Detail) Assess(RuleVerdict r, string? routeMode) => routeMode switch
    {
        "mesh" when !r.FwmarkEscapeToMain && !r.TableWired && !r.LocalAppRuleAtPrio98
            => (true, "host policy routing untouched (mesh-only)"),
        "mesh"
            => (false, $"leftover idnet rules while connected mesh-only — fwmark@{Rt.PrioMarked}:{r.FwmarkEscapeToMain} tunnel@{Rt.PrioTunnel}:{r.TunnelRuleAtPrio100} app@{Rt.PrioAppTunnel}:{r.AppRuleAtPrio97 || r.LocalAppSubnetAtPrio97} local-app@{Rt.PrioDirect}:{r.LocalAppRuleAtPrio98} subnet/old-app@{Rt.PrioTunnelSubnet}:{r.TunnelSubnetAtPrio101 || r.LegacyAppRuleAtPrio101}"),
        _ when !r.FwmarkEscapeToMain && r.TableWired
            => (false, $"FM2 self-loop signature: table-{Rt.Table} wired without the fwmark escape to main at prio {Rt.PrioMarked}"),
        _ when !r.FwmarkEscapeToMain
            => (false, $"full-tunnel routing not installed — missing fwmark escape to main at prio {Rt.PrioMarked}"),
        _ when r.LegacyAppRuleAtPrio101
            => (false, $"stale app rule from an older build at prio {Rt.LegacyPrioAppTunnel} (fwmark 0x{Rt.AppMark:x} lookup {Rt.Table}) — run cleanup-routing while disconnected"),
        _ => (true, FullDetail(r)),
    };

    /// <summary>The healthy full-tunnel sentence: which base the prio-100 slot shows, and which app rules are in place.</summary>
    private static string FullDetail(RuleVerdict r)
    {
        var parts = new List<string>
        {
            $"fwmark→main at prio {Rt.PrioMarked}",
            r.TunnelRuleAtPrio100
                ? $"lookup {Rt.Table} at prio {Rt.PrioTunnel} (catch-all or per-domain rules)"
                : $"no rule at prio {Rt.PrioTunnel} yet (unmatched traffic goes direct)",
        };
        if (r.AppRuleAtPrio97)
        {
            parts.Add($"selected-app rule at prio {Rt.PrioAppTunnel}");
        }

        if (r.LocalAppRuleAtPrio98)
        {
            parts.Add($"this-device app rule at prio {Rt.PrioDirect}");
        }

        if (r.LocalAppSubnetAtPrio97)
        {
            parts.Add($"this-device advertised-LAN rules at prio {Rt.PrioAppTunnel}");
        }

        return $"policy routing in place: {string.Join(", ", parts)}";
    }
}
