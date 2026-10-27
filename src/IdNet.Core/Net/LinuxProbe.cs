using System.Net;

namespace IdNet.Core.Net;

/// <summary>Pure parsers behind the read-only Linux diagnostics probes (plan diagnostics-doctor-page task 04). The command
/// runners live in <c>LinuxPlatform</c>; these functions take CAPTURED <c>ip</c> output only, so CI feeds them real-format
/// fixture text without ever executing anything. Kept next to <see cref="NetConfig"/> whose install commands define exactly
/// what "healthy" looks like here — the fwmark prio-99→main / prio-100→table {Rt.Table} pair from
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
    /// (plan route-mode-selector). Flags carry their own story because half-state matters: fwmark present but catch-all absent
    /// is local-default/Domains base working as designed, while catch-all present and fwmark MISSING is the FM2 self-DoS
    /// signature (everything including idnet's own control traffic enters table 200 → tunnel → gone).</summary>
    public sealed record RuleVerdict(bool FwmarkEscapeToMain, bool TunnelRuleAtPrio100, bool AppCatchAllAtPrio101 = false)
    {
        /// <summary>Both halves of the full-tunnel rule pair are in place.</summary>
        public bool Complete => FwmarkEscapeToMain && TunnelRuleAtPrio100;
    }

    /// <summary>Parses <c>ip rule show</c> output for the idnet rules: a line at priority <see cref="Rt.PrioMarked"/> that
    /// selects on <c>fwmark</c> AND looks up <c>main</c>, one at <see cref="Rt.PrioTunnel"/> looking up table
    /// <see cref="Rt.Table"/>, and the app-mode catch-all at <see cref="Rt.PrioAppTunnel"/> — which like prio 100 accepts any
    /// selector ("lookup 200" after an optional <c>to &lt;dest&gt;</c>): per-destination into-tunnel rules
    /// (<see cref="NetConfig.TunnelRouteCommand"/>) share those slots, and their presence is just as much evidence the tunnel
    /// table is wired in. Unparseable lines (kernel-version noise) simply match nothing.</summary>
    public static RuleVerdict ParseRules(string ipRuleOutput)
    {
        var fwmark = false;
        var tunnel = false;
        var appTunnel = false;
        foreach (var raw in ipRuleOutput.Split('\n'))
        {
            var colon = raw.IndexOf(':'); // "99:\tfrom all fwmark 0x4944/0xffffffff lookup main" — everything before it is the priority
            if (colon <= 0 || !int.TryParse(raw[..colon].Trim(), out var prio))
            {
                continue;
            }

            var rest = raw[(colon + 1)..];
            var toTable = rest.Contains($"lookup {Rt.Table}", StringComparison.Ordinal);
            if (prio == Rt.PrioMarked && rest.Contains("fwmark", StringComparison.Ordinal) && rest.Contains("main", StringComparison.Ordinal))
            {
                fwmark = true;
            }
            else if (prio == Rt.PrioTunnel && toTable)
            {
                tunnel = true;
            }
            else if (prio == Rt.PrioAppTunnel && toTable)
            {
                appTunnel = true; // the fwmark-0x4945 app catch-all AND advertised-LAN subnet rules land here — both wire table 200 in
            }
        }

        return new RuleVerdict(fwmark, tunnel, appTunnel);
    }

    /// <summary>Judge a parsed verdict against what the session's EFFECTIVE route mode (plan route-mode-selector) should have
    /// installed: Full → the classic prio-99/prio-100 pair; Apps → fwmark escape + the table-200 rule at prio
    /// <see cref="Rt.PrioAppTunnel"/> and NO leftover prio-100 global catch-all (that coexistence is crashed-full-tunnel debris
    /// routing non-app traffic into the mesh); Domains → the local-exit base: only the fwmark escape is mandatory (per-domain
    /// into-tunnel rules appear on demand and may legitimately be zero yet); Mesh → NOTHING of ours may exist (the host's own
    /// routing stays untouched). A null/unknown mode judges as Full. FM2 posture (table wired without the fwmark escape) fails
    /// every mode that wires anything.</summary>
    public static (bool Ok, string Detail) Assess(RuleVerdict r, string? routeMode) => routeMode switch
    {
        "mesh" when !r.FwmarkEscapeToMain && !r.TunnelRuleAtPrio100 && !r.AppCatchAllAtPrio101
            => (true, "host policy routing untouched (mesh-only)"),
        "mesh"
            => (false, $"leftover idnet rules while connected mesh-only — full:{r.FwmarkEscapeToMain} tunnel@{Rt.PrioTunnel}:{r.TunnelRuleAtPrio100} app/subnet@{Rt.PrioAppTunnel}:{r.AppCatchAllAtPrio101}"),
        "apps" when r.FwmarkEscapeToMain && r.AppCatchAllAtPrio101 && !r.TunnelRuleAtPrio100
            => (true, $"app-split routing in place: fwmark→main at prio {Rt.PrioMarked}, table-{Rt.Table} catch-all for marked apps at prio {Rt.PrioAppTunnel}"),
        "apps" when !r.FwmarkEscapeToMain && (r.AppCatchAllAtPrio101 || r.TunnelRuleAtPrio100)
            => (false, $"FM2 self-loop signature in App split: table-{Rt.Table} wired without the fwmark escape at prio {Rt.PrioMarked}"),
        "apps"
            => (false, AppsFailure(r)),
        "domains" when r.FwmarkEscapeToMain
            => (true, $"domain-routing base intact: fwmark→main at prio {Rt.PrioMarked}; per-domain into-tunnel rules ride prios {Rt.PrioTunnel}/{Rt.PrioAppTunnel} on demand"),
        "domains"
            => (false, $"domain-routing base broken — no fwmark escape to main at prio {Rt.PrioMarked}"),
        _ when r.Complete
            => (true, $"policy routing in place: fwmark→main at prio {Rt.PrioMarked}, lookup {Rt.Table} at prio {Rt.PrioTunnel}"),
        _ => (false, $"policy routing incomplete — missing {(r.FwmarkEscapeToMain ? "" : $"fwmark escape to main at prio {Rt.PrioMarked} (its absence while the catch-all lives is the FM2 self-loop signature)")}{(!r.FwmarkEscapeToMain && !r.TunnelRuleAtPrio100 ? " and " : "")}{(r.TunnelRuleAtPrio100 ? "" : $"table-{Rt.Table} rule at prio {Rt.PrioTunnel}")}"),
    };

    /// <summary>The App-split failure sentence: names every missing half, and calls out a stale full-tunnel catch-all as the
    /// dangerous coexistence it is (non-app traffic would ride the mesh).</summary>
    private static string AppsFailure(RuleVerdict r)
    {
        var parts = new List<string>();
        if (!r.FwmarkEscapeToMain)
        {
            parts.Add($"fwmark escape to main at prio {Rt.PrioMarked}");
        }

        if (!r.AppCatchAllAtPrio101)
        {
            parts.Add($"table-{Rt.Table} app rule at prio {Rt.PrioAppTunnel}");
        }

        var missing = parts.Count > 0 ? $"missing {string.Join(" and ", parts)}" : "";
        var stale = r.TunnelRuleAtPrio100 ? $"{(missing.Length > 0 ? "; " : "")}stale global catch-all at prio {Rt.PrioTunnel} routes non-app traffic into the mesh" : "";
        return $"app-split routing incomplete — {(missing.Length > 0 ? missing : stale)}";
    }
}
