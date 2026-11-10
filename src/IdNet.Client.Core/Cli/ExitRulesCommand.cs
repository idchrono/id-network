using IdNet.Client.Storage;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>exit-rules</c> command (plan exit-node-domain-rules): manages the per-domain exit-node rules and default in the shared routing file directly — a running instance hot-reloads it through its FileSystemWatcher within ~150 ms, so no reconnect is needed. Also owns observe-only capture (plan exit-node-domain-capture): <c>observe on|off</c> flips the flag that lets DNS observation run with zero rules, and <c>add-from-capture</c> turns a captured round into bulk rules in one validate+persist pass. Plan traffic-rules-switches: <c>on|off</c> (aliases <c>enable|disable</c>) set the Domain rules section switch, and <c>list</c> shows it. Plan static-exit-node-groups: there are no group entities anymore — the positional <c>&lt;nodeId&gt;</c> IS the static per-exit-node section a rule joins, so <c>add</c>/<c>add-from-capture</c> take no <c>--group</c> and <c>list</c> shows no group table.</summary>
internal static class ExitRulesCommand
{
    private const string Usage = "usage: {binary} exit-rules list | add <nodeId> --pattern '…' [--before ruleId] | remove <ruleId|pattern> | default set <nodeId>|clear | on|off (alias enable|disable) | observe on|off | add-from-capture <nodeId> [--all|--domain a,b]";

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

                    // Plan traffic-rules-switches: the Domain rules section switch — off keeps every rule, but applies none.
                    Console.WriteLine($"domain rules: {(store.DomainRulesEnabled ? "on" : "(off — kept, not applied; 'exit-rules on' applies them)")}");
                    Console.WriteLine($"default exit-node: {(store.DefaultExitNodeId is null ? "(auto-pick)" : store.DefaultExitNodeId)}");

                    // Plan static-exit-node-groups: the sections whose rules are switched off — marked on their rows, listed when they hold none.
                    var off = store.DomainGroupsOff;
                    var rules = store.ExitRules;
                    var silentOff = off.Where(g => !rules.Any(r => r.Gateway == g)).ToArray();
                    if (silentOff.Length > 0)
                    {
                        Console.WriteLine($"sections off: {string.Join(", ", silentOff.Select(g => g.Length > 0 ? g : "(follow target)"))}");
                    }

                    if (rules.Count == 0) { Console.WriteLine("no rules — all traffic uses the default."); return 0; }
                    CliOutput.PrintTable(new[] { "ID", "PATTERN", "GATEWAY" },
                        rules.Select(r => new[] { r.Id[..8], r.Pattern, off.Contains(r.Gateway, StringComparer.Ordinal) ? $"{r.Gateway} (off)" : r.Gateway }).ToArray());
                    return 0;
                }

            case "add":
                {
                    if (args.Length < 3) { Console.Error.WriteLine(Usage.Replace("{binary}", binary)); return 2; }
                    string? pattern = null, beforeId = null;
                    for (var i = 3; i < args.Length; i++)
                    {
                        switch (args[i])
                        {
                            case "--pattern" when ++i < args.Length: pattern = args[i]; break;
                            case "--before" when ++i < args.Length: beforeId = args[i]; break;
                            default: Console.Error.WriteLine($"error: unknown flag '{args[i]}'"); return 2;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(pattern)) { Console.Error.WriteLine("error: --pattern is required (a regex matched against the destination domain)"); return 2; }

                    var err = store.AddExitRule(args[2], pattern, beforeId); // validates + persists; the positional gateway IS the static section (plan static-exit-node-groups); a running instance picks it up automatically ("local" is accepted too — plan local-exit-node)
                    if (err is not null) { Console.Error.WriteLine($"error: {err}"); return 1; }
                    var gw = args[2] == IdNet.Client.Tunnel.Gateway.Local ? "'local' (this machine's own internet)" : args[2];
                    Console.WriteLine($"added rule for '{pattern}' → gateway {gw} — a running instance picks this up without reconnect");
                    PrintOffNotes(store, args[2]);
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
                    // enable|disable are aliases. Off keeps every rule; a running instance re-applies its policy on the hot reload.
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
                    if (args.Length < 3) { Console.Error.WriteLine($"usage: {binary} exit-rules add-from-capture <nodeId> [--all|--domain a,b]"); return 2; }
                    bool all = false; string? domainList = null;
                    for (var i = 3; i < args.Length; i++)
                    {
                        switch (args[i])
                        {
                            case "--all": all = true; break;
                            case "--domain" when ++i < args.Length: domainList = args[i]; break;
                            default: Console.Error.WriteLine($"error: unknown flag '{args[i]}'"); return 2;
                        }
                    }

                    if (all == (domainList is not null)) { Console.Error.WriteLine("exactly one of --all or --domain a,b is required"); return 2; }

                    var captured = CapturedDomainsFile.Read(CapturedDomainsFile.DefaultPath); // the running instance mirrors its session's registry here
                    if (captured.Count == 0) { Console.Error.WriteLine($"error: no capture list at {CapturedDomainsFile.DefaultPath} — connect with 'exit-rules observe on' and run the app first"); return 1; }

                    var wanted = all ? captured.Select(c => c.Domain).ToList()
                        : domainList!.Split(',').Select(s => s.Trim().TrimEnd('.').ToLowerInvariant()).Where(s => s.Length > 0).Distinct().ToList(); // normalized like every name the client observes
                    var known = new HashSet<string>(captured.Select(c => c.Domain), StringComparer.Ordinal);
                    wanted = wanted.Where(d => { if (known.Contains(d)) { return true; } Console.Error.WriteLine($"warning: '{d}' is not in the capture list — skipped"); return false; }).ToList();

                    // The suggested pattern comes from the ONE shared generator, so UI, file and rules can never disagree.
                    var res = store.AddExitRules(args[2], wanted.Select(DomainRulePatterns.For)); // validates all first, skips already-covered patterns, one persist — idempotent re-runs add nothing
                    if (res.Error is not null) { Console.Error.WriteLine($"error: {res.Error}"); return 1; }
                    var gw = args[2] == Gateway.Local ? "'local' (this machine's own internet)" : args[2];
                    Console.WriteLine(res.Added > 0
                        ? $"+{res.Added} rule(s) for gateway {gw}{(res.Skipped > 0 ? $", skipped {res.Skipped} already covered" : "")} — a running instance picks this up without reconnect"
                        : $"nothing to add — all {res.Skipped} selected domain(s) already have a rule with the same pattern");
                    if (res.Added > 0)
                    {
                        PrintOffNotes(store, args[2]);
                    }

                    return 0; // an idempotent no-op re-run is still success: nothing was wrong, there was just nothing new
                }

            default:
                Console.Error.WriteLine(Usage.Replace("{binary}", binary));
                return 2;
        }
    }

    /// <summary>After an add (plan traffic-rules-switches + static-exit-node-groups): adding into a switched-off static section, or
    /// while the Domain rules section is off, works — the rule is stored — but it does not apply yet, so say so.</summary>
    private static void PrintOffNotes(RoutingSettings store, string gateway)
    {
        if (store.DomainGroupsOff.Contains(gateway.Trim(), StringComparer.Ordinal))
        {
            Console.WriteLine($"note: the rules of gateway '{gateway.Trim()}' are switched off — the rule is kept but not applied until that section is switched on");
        }

        if (!store.DomainRulesEnabled)
        {
            Console.WriteLine("note: domain rules are off — 'exit-rules on' applies them");
        }
    }
}
