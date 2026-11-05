using IdNet.Client.Storage;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>exit-rules</c> command (plan exit-node-domain-rules): manages the per-domain exit-node rules and default in the shared routing file directly — a running instance hot-reloads it through its FileSystemWatcher within ~150 ms, so no reconnect is needed. Also owns observe-only capture (plan exit-node-domain-capture): <c>observe on|off</c> flips the flag that lets DNS observation run with zero rules, and <c>add-from-capture</c> turns a captured round into bulk rules in one validate+persist pass. Plan traffic-rules-switches: <c>on|off</c> (aliases <c>enable|disable</c>) set the Domain rules section switch, and <c>list</c> shows it plus every switched-off group.</summary>
internal static class ExitRulesCommand
{
    private const string Usage = "usage: {binary} exit-rules list | add <nodeId> --pattern '…' --group <name> [--before ruleId] | remove <ruleId|pattern> | default set <nodeId>|clear | on|off (alias enable|disable) | observe on|off | add-from-capture <nodeId> --group <name> [--all|--domain a,b]";

    public static int Run(string[] args, string binary, string? routingPath = null) // routingPath: tests redirect; null = the default shared file
    {
        if (args.Length >= 2 && args[1] is "-h" or "--help") { Console.WriteLine(Usage.Replace("{binary}", binary)); return 0; }
        if (args.Length < 2) { Console.Error.WriteLine(Usage.Replace("{binary}", binary)); return 2; }
        using var store = new RoutingSettings(routingPath); // default path — a running instance watches this file and hot-reloads

        switch (args[1])
        {
            case "list":
                {
                    // Plan route-mode-selector: the route mode — not the retired master switch — decides whether rules apply.
                    if (store.RouteMode == RouteMode.Mesh) // plan full-tunnel-app-domain-rules: full tunnel applies them
                    {
                        Console.WriteLine($"(not applied — route mode is {store.RouteMode.ToWire()}; the settings below are kept, 'route-mode full' applies them)");
                    }

                    // Plan traffic-rules-switches: the Domain rules section switch, then every group with its own switch — an off one is kept, not applied.
                    Console.WriteLine($"domain rules: {(store.DomainRulesEnabled ? "on" : "(off — kept, not applied; 'exit-rules on' applies them)")}");
                    Console.WriteLine($"default exit-node: {(store.DefaultExitNodeId is null ? "(auto-pick)" : store.DefaultExitNodeId)}");
                    var groups = store.ExitGroups;
                    if (groups.Count > 0)
                    {
                        CliOutput.PrintTable(new[] { "GROUP", "GATEWAY" }, groups.Select(g => new[] { GroupLabel(g), g.Gateway }).ToArray());
                    }

                    var rules = store.ExitRules;
                    if (rules.Count == 0) { Console.WriteLine("no rules — all traffic uses the default."); return 0; }
                    // A rule of a switched-off group carries the group's "(off)". Every stored rule has a group (the store drops group-less rows at load).
                    CliOutput.PrintTable(new[] { "ID", "PATTERN", "GATEWAY", "GROUP" },
                        rules.Select(r => new[] { r.Id[..8], r.Pattern, r.Gateway, RuleGroupLabel(groups, r.Group ?? "") }).ToArray());
                    return 0;
                }

            case "add":
                {
                    if (args.Length < 3) { Console.Error.WriteLine(Usage.Replace("{binary}", binary)); return 2; }
                    string? pattern = null, beforeId = null, group = null;
                    for (var i = 3; i < args.Length; i++)
                    {
                        switch (args[i])
                        {
                            case "--pattern" when ++i < args.Length: pattern = args[i]; break;
                            case "--group" when ++i < args.Length: group = args[i]; break;
                            case "--before" when ++i < args.Length: beforeId = args[i]; break;
                            default: Console.Error.WriteLine($"error: unknown flag '{args[i]}'"); return 2;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(pattern)) { Console.Error.WriteLine("error: --pattern is required (a regex matched against the destination domain)"); return 2; }
                    if (string.IsNullOrWhiteSpace(group)) { Console.Error.WriteLine("error: --group <name> is required — rules without a group are not applied, and it must name an existing group"); return 2; }

                    var err = store.AddExitRule(args[2], pattern, group, beforeId); // validates + persists (the ref against the stored groups included); a running instance picks it up automatically ("local" is accepted too — plan local-exit-node)
                    if (err is not null) { Console.Error.WriteLine($"error: {err}"); return 1; }
                    var gw = args[2] == IdNet.Client.Tunnel.Gateway.Local ? "'local' (this machine's own internet)" : args[2];
                    Console.WriteLine($"added rule for '{pattern}' in group '{group.Trim()}' → gateway {gw} — a running instance picks this up without reconnect");
                    PrintOffNotes(store, group);
                    return 0;
                }

            case "remove":
                {
                    if (args.Length < 3) { Console.Error.WriteLine(Usage.Replace("{binary}", binary)); return 2; }
                    var removed = store.RemoveExitRule(args[2]); // by rule id, or every rule with that exact pattern
                    Console.WriteLine(removed ? $"removed rule(s) matching '{args[2]}'" : $"no rule matches '{args[2]}'");
                    return removed ? 0 : 1;
                }

            case "default":
                {
                    if (args.Length < 3) { Console.Error.WriteLine($"usage: {binary} exit-rules default set <nodeId>|clear"); return 2; }
                    switch (args[2])
                    {
                        case "set" when args.Length >= 4:
                            {
                                var err = store.SetDefaultExitNode(args[3]); // validates non-empty; a running instance picks it up automatically ("local" is accepted too — plan local-exit-node)
                                if (err is not null) { Console.Error.WriteLine($"error: {err}"); return 1; }
                                Console.WriteLine(args[3] == IdNet.Client.Tunnel.Gateway.Local
                                    ? "default exit-node set to 'local' — unmatched traffic now leaves through this machine's own internet"
                                    : $"default exit-node set to {args[3]} — unmatched traffic now leaves through it");
                                return 0;
                            }
                        case "set":
                            Console.Error.WriteLine("usage: exit-rules default set <nodeId>");
                            return 2;
                        case "clear":
                            {
                                var err = store.SetDefaultExitNode(null);
                                if (err is not null) { Console.Error.WriteLine($"error: {err}"); return 1; }
                                Console.WriteLine("default exit-node cleared — unmatched traffic auto-picks as before this feature");
                                return 0;
                            }
                        default:
                            Console.Error.WriteLine($"usage: {binary} exit-rules default set <nodeId>|clear");
                            return 2;
                    }
                }

            case "on":
            case "off":
            case "enable":
            case "disable":
                {
                    // Plan traffic-rules-switches: the Domain rules section switch (key DomainRulesEnabled);
                    // enable|disable are aliases. Off keeps every group and rule; a running instance re-applies its policy on the hot reload.
                    if (args.Length != 2) { Console.Error.WriteLine($"usage: {binary} exit-rules on|off (alias enable|disable)"); return 2; }
                    var on = args[1] is "on" or "enable";
                    store.SetDomainRulesEnabled(on);
                    Console.WriteLine(on
                        ? "domain rules on — a running client in full tunnel applies this live, no reconnect"
                        : "domain rules off — kept, not applied; a running client in full tunnel applies this live, no reconnect");
                    if (store.RouteMode == RouteMode.Mesh)
                    {
                        Console.WriteLine($"(route mode is {store.RouteMode.ToWire()} — 'route-mode full' applies the rules)");
                    }

                    return 0;
                }

            case "observe":
                {
                    if (args.Length < 3 || args[2] is not ("on" or "off")) { Console.Error.WriteLine($"usage: {binary} exit-rules observe on|off"); return 2; }
                    var on = args[2] == "on";
                    store.SetObserveDns(on); // a running instance hot-reloads this file within ~150 ms — the DNS plumbing installs/removes without reconnect
                    Console.WriteLine(on
                        ? $"observe-only capture ON — DNS observation now runs even with zero rules. Every name this machine resolves is recorded (machine-local only: {CapturedDomainsFile.DefaultPath}, 0600; cleared on each connect). Nothing is routed by it until you add rules."
                        : "observe-only capture off — observation follows rule presence again");
                    return 0;
                }

            case "add-from-capture":
                {
                    if (args.Length < 3) { Console.Error.WriteLine($"usage: {binary} exit-rules add-from-capture <nodeId> --group <name> [--all|--domain a,b]"); return 2; }
                    bool all = false; string? domainList = null, group = null;
                    for (var i = 3; i < args.Length; i++)
                    {
                        switch (args[i])
                        {
                            case "--group" when ++i < args.Length: group = args[i]; break;
                            case "--all": all = true; break;
                            case "--domain" when ++i < args.Length: domainList = args[i]; break;
                            default: Console.Error.WriteLine($"error: unknown flag '{args[i]}'"); return 2;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(group)) { Console.Error.WriteLine("error: --group <name> is required — rules without a group are not applied, and it must name an existing group"); return 2; }
                    if (all == (domainList is not null)) { Console.Error.WriteLine("exactly one of --all or --domain a,b is required"); return 2; }

                    var captured = CapturedDomainsFile.Read(CapturedDomainsFile.DefaultPath); // the running instance mirrors its session's registry here
                    if (captured.Count == 0) { Console.Error.WriteLine($"error: no capture list at {CapturedDomainsFile.DefaultPath} — connect with 'exit-rules observe on' and run the app first"); return 1; }

                    var wanted = all ? captured.Select(c => c.Domain).ToList()
                        : domainList!.Split(',').Select(s => s.Trim().TrimEnd('.').ToLowerInvariant()).Where(s => s.Length > 0).Distinct().ToList(); // normalized like every name the client observes
                    var known = new HashSet<string>(captured.Select(c => c.Domain), StringComparer.Ordinal);
                    wanted = wanted.Where(d => { if (known.Contains(d)) { return true; } Console.Error.WriteLine($"warning: '{d}' is not in the capture list — skipped"); return false; }).ToList();

                    // The suggested pattern comes from the ONE shared generator, so UI, file and rules can never disagree.
                    var res = store.AddExitRules(args[2], wanted.Select(DomainRulePatterns.For), group); // validates all first (the ref against stored groups included), skips already-covered patterns, one persist — idempotent re-runs add nothing
                    if (res.Error is not null) { Console.Error.WriteLine($"error: {res.Error}"); return 1; }
                    var gw = args[2] == Gateway.Local ? "'local' (this machine's own internet)" : args[2];
                    Console.WriteLine(res.Added > 0
                        ? $"+{res.Added} rule(s) in group '{group.Trim()}' for gateway {gw}{(res.Skipped > 0 ? $", skipped {res.Skipped} already covered" : "")} — a running instance picks this up without reconnect"
                        : $"nothing to add — all {res.Skipped} selected domain(s) already have a rule with the same pattern");
                    if (res.Added > 0)
                    {
                        PrintOffNotes(store, group);
                    }

                    return 0; // an idempotent no-op re-run is still success: nothing was wrong, there was just nothing new
                }

            default:
                Console.Error.WriteLine(Usage.Replace("{binary}", binary));
                return 2;
        }
    }

    /// <summary>The stored group a rule ref resolves to — case-insensitively, like the store's own validation — or null.</summary>
    private static ExitNodeGroup? FindGroup(IReadOnlyList<ExitNodeGroup> groups, string? name) =>
        groups.FirstOrDefault(g => string.Equals(g.Name, (name ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>A group's name for <c>list</c>, with " (off)" when its switch is off (plan traffic-rules-switches).</summary>
    private static string GroupLabel(ExitNodeGroup g) => g.IsEnabled ? g.Name : $"{g.Name} (off)";

    private static string RuleGroupLabel(IReadOnlyList<ExitNodeGroup> groups, string group) =>
        FindGroup(groups, group) is { } g ? GroupLabel(g) : group;

    /// <summary>After an add (plan traffic-rules-switches): adding into a switched-off group, or while the Domain rules section is off,
    /// works — the rule is stored — but it does not apply yet, so say so.</summary>
    private static void PrintOffNotes(RoutingSettings store, string group)
    {
        if (FindGroup(store.ExitGroups, group) is { IsEnabled: false } g)
        {
            Console.WriteLine($"note: group '{g.Name}' is off — the rule is kept but not applied until the group is switched on");
        }

        if (!store.DomainRulesEnabled)
        {
            Console.WriteLine("note: domain rules are off — 'exit-rules on' applies them");
        }
    }
}
