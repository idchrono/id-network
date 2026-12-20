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

    /// <summary>Verdict over the policy-routing rules <see cref="NetConfig"/> installs, shaped by the session's base
    /// (plan full-tunnel-app-domain-rules). Flags carry their own story because half-state matters: fwmark present but catch-all
    /// absent is the LOCAL base ("this device" target) working as designed, while table 200 wired and fwmark MISSING is the FM2
    /// self-DoS signature (everything including idnet's own control traffic enters table 200 → tunnel → gone).
    /// <see cref="AppRuleAtPrio97"/> is the tunnel apps' rule.
    /// Plan traffic-rules-app-groups: <see cref="LocalAppRuleAtPrio98"/> is the "this device" apps' rule (<c>fwmark 0x4946/0xffff lookup main</c>).</summary>
    public sealed record RuleVerdict(bool FwmarkEscapeToMain, bool TunnelRuleAtPrio100, bool AppRuleAtPrio97 = false,
        bool LocalAppRuleAtPrio98 = false)
    {
        /// <summary>Both halves of the TUN-base rule pair are in place.</summary>
        public bool Complete => FwmarkEscapeToMain && TunnelRuleAtPrio100;

        /// <summary>Any rule sends something into table 200.</summary>
        public bool TableWired => TunnelRuleAtPrio100 || AppRuleAtPrio97;
    }

    /// <summary>Parses <c>ip rule show</c> output for the idnet rules: a line at priority <see cref="Rt.PrioMarked"/> that
    /// selects on <c>fwmark</c> AND looks up <c>main</c>; one at <see cref="Rt.PrioTunnel"/> looking up table <see cref="Rt.Table"/>
    /// with any selector (the catch-all and the per-destination into-tunnel rules of <see cref="NetConfig.TunnelRouteCommand"/>
    /// share that slot, and both are evidence the tunnel table is wired in); at <see cref="Rt.PrioAppTunnel"/> the tunnel apps' rule;
    /// at <see cref="Rt.PrioDirect"/> the "this device" apps' rule (its direct /32 carve-outs carry no fwmark).
    /// Unparseable lines (kernel-version noise) simply match nothing.</summary>
    public static RuleVerdict ParseRules(string ipRuleOutput)
    {
        var fwmark = false;
        var tunnel = false;
        var appRule = false;
        var localRule = false;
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
                if (FwmarkOf(rest) != Rt.AppLocalMark)
                {
                    appRule = true; // a stale pre-#180 advertised rule (fwmark 0x4946 in this slot, drains on the next app session) matches nothing here
                }
            }
            else if (prio == Rt.PrioDirect && FwmarkOf(rest) == Rt.AppLocalMark && rest.Contains("lookup main", StringComparison.Ordinal))
            {
                localRule = true;
            }
        }

        return new RuleVerdict(fwmark, tunnel, appRule, localRule);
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

    /// <summary>Judge a parsed verdict against what a full-tunnel session should have installed (plan
    /// full-tunnel-app-domain-rules): the fwmark escape at prio <see cref="Rt.PrioMarked"/> is mandatory on either base; the
    /// prio-100 rules (catch-all on the TUN base, per-domain /32s on the LOCAL base — the "this device" target, where they may
    /// legitimately be zero yet), the app rules (tunnel apps at <see cref="Rt.PrioAppTunnel"/>, "this device" apps at
    /// <see cref="Rt.PrioDirect"/>, plan traffic-rules-app-groups) are reported, not required, since the probe cannot see the picked target or the app groups.
    /// FM2 posture (table wired without the fwmark escape) fails.</summary>
    public static (bool Ok, string Detail) Assess(RuleVerdict r)
    {
        if (!r.FwmarkEscapeToMain && r.TableWired)
        {
            return (false, $"FM2 self-loop signature: table-{Rt.Table} wired without the fwmark escape to main at prio {Rt.PrioMarked}");
        }

        if (!r.FwmarkEscapeToMain)
        {
            return (false, $"full-tunnel routing not installed — missing fwmark escape to main at prio {Rt.PrioMarked}");
        }

        return (true, FullDetail(r));
    }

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

        return $"policy routing in place: {string.Join(", ", parts)}";
    }

    // ---- leak guard verdict (plan leak-guard-desktop task 07) ----------------------------------------------------

    /// <summary>Brings one <c>iptables -S</c> line back to the installer's dialect so the probes can compare captured rules
    /// against the builder's own fragments (issue #175): <c>iptables</c> stores rules normalized — it makes the protocol's
    /// match module explicit (<c>-p tcp</c> saves as <c>-p tcp -m tcp</c>) and always writes the prefix length of a
    /// destination (a bare <c>-d 203.0.113.9</c> saves as <c>-d 203.0.113.9/32</c>) — so raw substring compares against
    /// the install-dialect fragments miss on EVERY host-IP entry, forever. This drops <c>-m &lt;match&gt;</c> pairs and
    /// strips <c>/32</c> from dotted-quad IPv4 after <c>-d</c>/<c>-s</c>; every other token and every other prefix length
    /// (<c>/8</c>, <c>/4</c>, a LAN's <c>/24</c>) survives verbatim. Comparison fragments run through the same function,
    /// so a CIDR spelled as an explicit <c>/32</c> still matches its saved form. Audit (issue #175): the guard's OUTPUT
    /// attach is a bare jump and the loopback ACCEPT of <c>GuardAllows</c> round-trips verbatim, so neither depended on
    /// this; <see cref="ParseRules"/>/<see cref="ParseAddresses"/> read iproute2 output, not iptables, and stay untouched.</summary>
    internal static string NormalizeSavedRule(string line)
    {
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(tokens.Length);
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i] == "-m" && i + 1 < tokens.Length)
            {
                i++; // the saved form's explicit match module ("-p tcp -m tcp") — absent from the installer's form
                continue;
            }

            if ((tokens[i] == "-d" || tokens[i] == "-s") && i + 1 < tokens.Length)
            {
                kept.Add(tokens[i]);
                var address = tokens[++i];
                if (address.EndsWith("/32", StringComparison.Ordinal) && IsDottedQuadV4(address[..^3]))
                {
                    address = address[..^3]; // how the saved form renders what the installer wrote as a bare address
                }

                kept.Add(address);
                continue;
            }

            kept.Add(tokens[i]);
        }

        return string.Join(' ', kept);
    }

    /// <summary>Strict four-part decimal IPv4 — the only form whose <c>/32</c> iptables-save adds and
    /// <see cref="NormalizeSavedRule"/> strips (v6 <c>/128</c>s and anything unparseable pass through untouched).</summary>
    private static bool IsDottedQuadV4(string address)
    {
        var parts = address.Split('.');
        return parts.Length == 4 && parts.All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit));
    }

    /// <summary>Judge the installed Linux leak guard: <paramref name="chainDump"/> is <c>iptables -S {chain}</c> stdout
    /// (null = chain absent — the command fails), <paramref name="outputRules"/> the <c>iptables -S OUTPUT</c> dump. The
    /// block stands when the chain exists, its final catch-all DROP is in it and OUTPUT actually jumps to it.
    /// <paramref name="chain"/> (#246) is the chain the OUTPUT jump actually lives on — <see cref="LeakGuard.LiveChain"/>
    /// resolves it across the atomic rotation's two names; the default keeps the primary-name reading.
    /// <paramref name="expected"/> (the policy the app last handed the guard, null = only ask whether it stands) is
    /// matched against the builder's OWN key fragments — <c>-o &lt;tun&gt;</c>, <c>-d &lt;cidr&gt;</c>, <c>-d &lt;ip&gt; -p tcp
    /// --dport &lt;port&gt;</c> — so the probe always asks exactly what <c>LeakGuard.InstallCommands</c> installs; BOTH
    /// sides meet in that dialect via <see cref="NormalizeSavedRule"/> (issue #175 — comparing the raw saved output to
    /// install-dialect fragments reported every host-IP allow missing on real hosts). v6 is
    /// reported in the detail but never required: Install skips the ip6tables twin silently where ip6tables is absent.</summary>
    public static (bool Installed, bool AllowListMatches, string Detail) AssessGuard(
        string? chainDump, string outputRules, GuardPolicy? expected, string chain = LeakGuard.Chain)
    {
        var lines = (chainDump ?? "").Split('\n').Select(l => NormalizeSavedRule(l.Trim())).Where(l => l.Length > 0 && l.StartsWith("-A ", StringComparison.Ordinal)).ToList();
        var chainPresent = chainDump is not null && lines.Count > 0;
        var denyPresent = lines.Any(l => l.EndsWith("-j DROP", StringComparison.Ordinal));
        var jumpPresent = outputRules.Contains($"-j {chain}", StringComparison.Ordinal);
        if (!chainPresent)
        {
            return (false, true, $"chain '{chain}' not loaded");
        }

        if (!denyPresent)
        {
            return (false, true, $"chain '{chain}' loaded but its catch-all DROP is gone");
        }

        if (!jumpPresent)
        {
            return (false, true, $"chain '{chain}' loaded, OUTPUT does not jump to it");
        }

        if (expected is null)
        {
            return (true, true, $"{lines.Count} rules, deny in force (intent not compared)");
        }

        bool Allows(string fragment)
        {
            var needle = NormalizeSavedRule(fragment); // fragments are written in the installer's dialect (#175) — both sides converge there
            return lines.Any(l => l.Contains(needle, StringComparison.Ordinal) && l.EndsWith("-j ACCEPT", StringComparison.Ordinal));
        }

        var missing = new List<string>();
        if (expected.TunnelInterface is { Length: > 0 } tun && !Allows($"-o {tun} "))
        {
            missing.Add($"-o {tun}");
        }

        foreach (var cidr in expected.LanCidrs)
        {
            if (!Allows($"-d {cidr} -j ACCEPT"))
            {
                missing.Add($"-d {cidr}");
            }
        }

        foreach (var ip in expected.ServerAddresses)
        {
            if (!Allows($"-d {ip} -p tcp --dport {expected.ControlTcpPort}"))
            {
                missing.Add($"-d {ip} tcp/{expected.ControlTcpPort}");
            }

            if (!Allows($"-d {ip} -p udp --dport {expected.ControlUdpPort}"))
            {
                missing.Add($"-d {ip} udp/{expected.ControlUdpPort}");
            }
        }

        foreach (var ip in expected.DoHAddresses ?? [])
        {
            if (!Allows($"-d {ip} -p tcp --dport 443"))
            {
                missing.Add($"doh {ip}/443");
            }
        }

        foreach (var (addr, port) in expected.PlainDnsAddresses ?? []) // plain DNS forwarders (plan dns-forwarding #135): BOTH transports must stand
        {
            if (!Allows($"-d {addr} -p udp --dport {port}"))
            {
                missing.Add($"plain {addr}/udp/{port}");
            }

            if (!Allows($"-d {addr} -p tcp --dport {port}"))
            {
                missing.Add($"plain {addr}/tcp/{port}");
            }
        }

        return missing.Count == 0
            ? (true, true, $"{lines.Count} rules, deny in force, allow-list matches")
            : (true, false, "missing: " + string.Join(", ", missing.Take(4)) + (missing.Count > 4 ? $" (+{missing.Count - 4} more)" : ""));
    }

    /// <summary>Spec #373: the DYNAMIC carve-out entries — the per-destination ACCEPT rules <c>LocalExitRouter</c>
    /// keeps in the guard's carve-out chain (<c>iptables -S IDNETCARVE</c> / the ip6tables twin; null = chain absent,
    /// the way <c>TryCapture</c> reports it → 0). These are session-scoped router state, never allow-list drift:
    /// the count rides the probe's detail so the doctor can show the live surface, and NOTHING compares them against
    /// the <see cref="GuardPolicy"/> — a live entry must never read as a stale allow-list. A non-ACCEPT line (the
    /// chain holds allows by construction; anything else is not an entry) does not count.</summary>
    public static int CountCarveEntries(string? carveDump) =>
        carveDump?.Split('\n').Count(l =>
        {
            var trimmed = l.Trim();
            return trimmed.StartsWith("-A ", StringComparison.Ordinal)
                && trimmed.Contains("-d ", StringComparison.Ordinal)
                && trimmed.EndsWith("-j ACCEPT", StringComparison.Ordinal);
        }) ?? 0;

    /// <summary>DNS-redirection reality (plan #171, the doctor's <c>system-dns-path</c>): the pure reading of
    /// <c>iptables -t nat -S {DnsRedirect.Chain}</c> (null = chain absent, the way <c>TryCapture</c> reports it),
    /// <c>iptables -t nat -S OUTPUT</c> and <c>iptables -S {guardChain}</c> (null = guard not armed) against the
    /// session's live resolver port. <paramref name="guardDump"/> is the dump of the guard's LIVE chain — #246 put the
    /// OUTPUT jump on one of the two rotation names, so the caller resolves it with <see cref="LeakGuard.LiveChain"/>
    /// before dumping; a default primary-name read would judge the retired chain.
    /// Present = the chain holds a REDIRECT and OUTPUT jumps to it;
    /// points = that REDIRECT's <c>--to-ports</c> is the resolver's port (the Windows-style address has no meaning in
    /// nat REDIRECT — every rewritten packet lands on loopback:port by construction); guard-allowed = an armed guard
    /// carries the loopback-dst ACCEPT twin (its absence is exactly the pre-#147 shape: redirect installed, guard
    /// silently DROPs the rewritten :53, DNS dies mid-session).</summary>
    public static (bool ChainPresent, bool PointsAtResolver, int? ToPort, bool GuardAllowsRedirected, string Detail) AssessDnsRedirect(
        string? chainDump, string outputRules, string? guardDump, int resolverPort)
    {
        var lines = (chainDump ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var redirect = lines.FirstOrDefault(l => l.Contains("-j REDIRECT", StringComparison.Ordinal));
        int? toPort = null;
        if (redirect is not null)
        {
            var at = redirect.IndexOf("--to-ports ", StringComparison.Ordinal);
            var digits = at >= 0 ? redirect[(at + "--to-ports ".Length)..].TakeWhile(char.IsAsciiDigit).ToArray() : [];
            if (digits.Length > 0)
            {
                toPort = int.Parse(digits);
            }
        }

        // The jump lives in the saved dialect (#175): Install appends it match-scoped ("-A OUTPUT -p udp -m udp --dport 53 -j IDNETDNS"),
        // so a line ENDS with the chain target — matching a bare "-A OUTPUT -j IDNETDNS" substring instead never matched what the
        // installer writes, failing system-dns-path forever. Lenient on purpose: any jump to the chain (bare form included, which
        // an older installer left and which works — the chain filters by dport itself) counts.
        var jumpPresent = outputRules.Split('\n').Any(l => NormalizeSavedRule(l.Trim()).EndsWith($"-j {DnsRedirect.Chain}", StringComparison.Ordinal));
        var chainPresent = redirect is not null && toPort is not null;
        if (!chainPresent)
        {
            return (false, false, null, GuardAllows(guardDump),
                redirect is null ? $"no REDIRECT in chain '{DnsRedirect.Chain}'" : "REDIRECT rule carries no --to-ports");
        }

        // The guard answer only bites while the chain is actually live — an absent (or unarmed) guard allows.
        var allows = GuardAllows(guardDump);
        var points = toPort == resolverPort && jumpPresent;
        var detail = $"REDIRECT → :{toPort}, OUTPUT jump {(jumpPresent ? "ok" : "MISSING")}, guard-allow {(allows ? "ok" : "MISSING (the #147 shape)")}";
        return (true, points, toPort, allows, points ? detail : $"{detail} (resolver listens on :{resolverPort})");

        static bool GuardAllows(string? guardDump)
        {
            var guardLines = (guardDump ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("-A ", StringComparison.Ordinal)).ToList();
            return guardLines.Count == 0
                || guardLines.Any(l => l.Contains("-d 127.0.0.0/8", StringComparison.Ordinal) && l.EndsWith("-j ACCEPT", StringComparison.Ordinal));
        }
    }

    /// <summary>Exit-NAT reality for the exit role (plan exit-node-role honesty #181, the doctor's <c>exit-nat</c>): the pure
    /// reading of <c>cat /proc/sys/net/ipv4/ip_forward</c> (null = unreadable), <c>iptables -t nat -S IDNET</c> and
    /// <c>iptables -S IDFWD</c> — chain dumps, null when the command failed (absent chain, no permission), each failure
    /// paired with the failing command's reason so the doctor's Warn can quote it verbatim. Names mirror the literals
    /// <see cref="ExitNode.SetupNat"/> writes (kept here rather than on ExitNode so the probe stays the only reader).</summary>
    public const string ExitNatChain = "IDNET";
    public const string ExitFwdChain = "IDFWD";

    public static (bool IpForwardOn, bool NatChainPresent, bool FilterChainPresent, string Detail) AssessExitNat(
        string? ipForwardValue, string? natChainDump, string? natFailReason, string? filterChainDump, string? filterFailReason)
    {
        var forwardOn = ipForwardValue?.Trim() == "1";
        var natPresent = natChainDump is { Length: > 0 };
        var fwdPresent = filterChainDump is { Length: > 0 };

        var forward = ipForwardValue is null ? "ip_forward unreadable" : $"ip_forward={(ipForwardValue.Trim().Length == 0 ? "?" : ipForwardValue.Trim())}";
        var nat = natPresent ? $"nat chain {ExitNatChain} present" : $"nat chain {ExitNatChain} absent ({natFailReason ?? "no reason captured"})";
        var fwd = fwdPresent ? $"filter chain {ExitFwdChain} present" : $"filter chain {ExitFwdChain} absent ({filterFailReason ?? "no reason captured"})";
        return (forwardOn, natPresent, fwdPresent, $"{forward}; {nat}; {fwd}");
    }

    /// <summary>Does <c>ip route show default</c> output carry at least one default route (plan #177's uplink fact:
    /// dead network vs FM2 self-DoS)? A host without one prints nothing — trim-empty, no way around it.</summary>
    public static bool HasDefaultRoute(string ipRouteShowDefault) => ipRouteShowDefault.Trim().Length > 0;
}
