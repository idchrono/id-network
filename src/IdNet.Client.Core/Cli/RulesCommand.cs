using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>rules</c> command (plan one-routing-table #283): manages the ONE ordered routing table in
/// the shared routing file directly — a running instance hot-reloads it through its FileSystemWatcher within ~150 ms,
/// so no reconnect is needed. It replaces <c>exit-rules</c> and <c>internet-filter</c>: <c>list | add | move | enable |
/// disable | remove | default | test</c> are the row operations; the observe-only capture keeps its home here as
/// <c>observe on|off</c> and <c>add-from-capture</c> (the capture feature survives — it only feeds the table).</summary>
internal static class RulesCommand
{
    private const string Usage = """
        usage: {binary} rules list
                             | add <app|domain|ip> <match> <local|block|gateway[:nodeId]> [--before ruleId]
                             | move <ruleId> up | down | before <targetId>
                             | enable <ruleId> | disable <ruleId> | remove <ruleId>
                             | default <nodeId>|local|block|clear
                             | test [--app <id>] [--domain <name>] [--ip <addr>]
                             | observe on|off
                             | add-from-capture <nodeId|local> [--all|--domain a,b]
               Rules are evaluated in list order, first match wins; local rows must stay first (the kernel applies
               them before the flow rules). Edits hot-reload into a running instance — no reconnect.
        """;

    public static int Run(string[] args, string binary, string? appBlockReason = null, string? routingPath = null) // appBlockReason: this platform's block gate (plan refuse-app-block-on-linux #285) — while set, `add app … block` fails naming it without touching the store; routingPath: tests redirect; null = the default shared file
    {
        if (args.Length >= 2 && args[1] is "-h" or "--help") { Console.WriteLine(Usage.Replace("{binary}", binary)); return 0; }
        if (args.Length < 2) { Console.Error.WriteLine(Usage.Replace("{binary}", binary)); return 2; }
        using var store = new RoutingSettings(routingPath); // default path — a running instance watches this file and hot-reloads

        switch (args[1])
        {
            case "list":
                {
                    Console.WriteLine($"default: {(store.Default is null ? "(auto — the ordinary exit pick)" : store.Default)}");
                    Console.WriteLine($"observe: {(store.ObserveDns ? "on" : "off")}");
                    var rows = store.Rules;
                    if (rows.Count == 0) { Console.WriteLine("no rules — all traffic uses the default."); return 0; }
                    CliOutput.PrintTable(["ID", "KIND", "MATCH", "ACTION", "ROW"],
                        rows.Select(r => new[]
                        {
                            r.Id[..Math.Min(8, r.Id.Length)],
                            r.Kind,
                            r.Match,
                            r.Action == "gateway" ? $"gateway {r.NodeId}" : r.Action + (r.IsEnabled ? "" : " (off)"),
                            r.IsEnabled ? "" : "-",
                        }).ToArray());
                    return 0;
                }

            case "add":
                {
                    if (args.Length < 3) { Console.Error.WriteLine(Usage.Replace("{binary}", binary)); return 2; }
                    var kind = args[2].Trim().ToLowerInvariant();
                    if (args.Length < 5) { Console.Error.WriteLine("add wants: add <app|domain|ip> <match> <local|block|gateway[:nodeId]>"); return 2; }
                    var match = args[3];
                    var (action, nodeId, aerr) = ParseAction(args[4]);
                    if (aerr is not null) { Console.Error.WriteLine(aerr); return 2; }
                    string? beforeId = null;
                    for (var i = 5; i < args.Length; i++)
                    {
                        if (args[i] == "--before" && i + 1 < args.Length) { beforeId = args[++i]; }
                        else { Console.Error.WriteLine($"unknown flag: {args[i]}"); return 2; }
                    }

                    if (RoutingSettings.ParseKind(kind) is null) { Console.Error.WriteLine($"kind must be app, domain or ip — “{kind}” is not one"); return 2; }
                    if (kind == "gateway") { Console.Error.WriteLine("kind must be app, domain or ip — “gateway” is an action, not a kind"); return 2; }

                    if (kind == "app" && action == "block" && appBlockReason is { Length: > 0 }) { Console.Error.WriteLine($"error: {appBlockReason}"); return 1; } // plan refuse-app-block-on-linux #285: the store never sees a row this host cannot enforce — the same reason the API answers 400 (add-from-capture only ever creates domain rows, so it needs no gate)

                    var rows = store.Rules.ToList();
                    var row = new RoutingSettings.RuleRecord(Guid.NewGuid().ToString("N"), kind, match, action, nodeId);
                    var insertAt = rows.Count;
                    if (beforeId is not null)
                    {
                        var at = Find(rows, beforeId);
                        if (at < 0) { Console.Error.WriteLine($"no rule id matches '{beforeId}'"); return 1; }
                        insertAt = at;
                    }

                    rows.Insert(insertAt, row);
                    if (store.MergeRules(rows, setDefault: false, defaultRaw: null) is { } err) { Console.Error.WriteLine($"error: {err}"); return 1; }
                    Console.WriteLine($"added: {kind} “{match}” → {action}{(nodeId is null ? "" : " " + nodeId)}");
                    PrintOrderNote(rows, insertAt);
                    return 0;
                }

            case "move":
                {
                    if (args.Length < 4) { Console.Error.WriteLine("move wants: move <ruleId> up | down | before <targetId>"); return 2; }
                    var rows = store.Rules.ToList();
                    var at = Find(rows, args[2]);
                    if (at < 0) { Console.Error.WriteLine($"no rule id matches '{args[2]}'"); return 1; }
                    var to = at;
                    switch (args[3])
                    {
                        case "up": to = Math.Max(0, at - 1); break;
                        case "down": to = Math.Min(rows.Count - 1, at + 1); break;
                        case "before":
                            if (args.Length < 5) { Console.Error.WriteLine("before wants a target rule id"); return 2; }
                            to = Find(rows, args[4]);
                            if (to < 0) { Console.Error.WriteLine($"no rule id matches '{args[4]}'"); return 1; }
                            break;
                        default: Console.Error.WriteLine("move wants: up | down | before <targetId>"); return 2;
                    }

                    var row = rows[at];
                    rows.RemoveAt(at);
                    rows.Insert(to, row);
                    if (store.MergeRules(rows, setDefault: false, defaultRaw: null) is { } err) { Console.Error.WriteLine($"error: {err}"); return 1; }
                    Console.WriteLine($"moved to position {to + 1} of {rows.Count} — the order is the policy, test it: rules test …");
                    return 0;
                }

            case "enable" or "disable":
                {
                    if (args.Length < 3) { Console.Error.WriteLine($"{args[1]} wants a rule id"); return 2; }
                    var rows = store.Rules.ToList();
                    var at = Find(rows, args[2]);
                    if (at < 0) { Console.Error.WriteLine($"no rule id matches '{args[2]}'"); return 1; }
                    rows[at] = rows[at] with { Enabled = args[1] == "disable" ? false : null };
                    if (store.MergeRules(rows, setDefault: false, defaultRaw: null) is { } err) { Console.Error.WriteLine($"error: {err}"); return 1; }
                    Console.WriteLine($"rule {(args[1] == "disable" ? "disabled — kept, not applied" : "enabled")}.");
                    return 0;
                }

            case "remove":
                {
                    if (args.Length < 3) { Console.Error.WriteLine("remove wants a rule id"); return 2; }
                    var rows = store.Rules.ToList();
                    var at = Find(rows, args[2]);
                    if (at < 0) { Console.Error.WriteLine($"no rule id matches '{args[2]}'"); return 1; }
                    var row = rows[at];
                    rows.RemoveAt(at);
                    if (store.MergeRules(rows, setDefault: false, defaultRaw: null) is { } err) { Console.Error.WriteLine($"error: {err}"); return 1; }
                    Console.WriteLine($"removed: {row.Kind} “{row.Match}”.");
                    return 0;
                }

            case "default":
                {
                    if (args.Length < 3) { Console.Error.WriteLine("default wants: default <nodeId>|local|block|clear"); return 2; }
                    var value = args[2].Trim();
                    if (value.Equals("clear", StringComparison.OrdinalIgnoreCase) || value.Equals("auto", StringComparison.OrdinalIgnoreCase)) { value = ""; }
                    if (value.Equals("gateway", StringComparison.OrdinalIgnoreCase)) { Console.Error.WriteLine("default names the gateway itself: a node id, local, block or clear"); return 2; }
                    // a real node id is 32 hex chars — too wide for Int64, so the numeric parse every genuine id used to
                    // fail here; the hex-digit check keeps the shape (node ids ride the CLI as hex strings) and still
                    // refuses junk like "some host name!"
                    if (value.Length > 0 && value != "local" && value != "block" && !value.All(Uri.IsHexDigit))
                    {
                        Console.Error.WriteLine($"default must be a node id, local, block or clear — “{value}” is none (a gateway default names the node)"); return 2;
                    }

                    if (value.Length > 0 && value.All(Uri.IsHexDigit)) { value = value.ToLowerInvariant(); } // a hex node id folds like ParseAction does — the pick compares the lowercase NodeIdHex, so the stored value must round-trip

                    if (store.MergeRules(null, setDefault: true, defaultRaw: value) is { } err) { Console.Error.WriteLine($"error: {err}"); return 1; }
                    Console.WriteLine($"default: {(value.Length == 0 ? "(auto — the ordinary exit pick)" : value)}");
                    return 0;
                }

            case "test":
                {
                    string? app = null, domain = null, ip = null;
                    for (var i = 2; i < args.Length - 1; i++)
                    {
                        switch (args[i])
                        {
                            case "--app": app = args[++i]; break;
                            case "--domain": domain = args[++i]; break;
                            case "--ip": ip = args[++i]; break;
                            default: Console.Error.WriteLine($"unknown flag: {args[i]}"); return 2;
                        }
                    }

                    if (app is null && domain is null && ip is null) { Console.Error.WriteLine("test wants at least one of --app / --domain / --ip"); return 2; }
                    System.Net.IPAddress? dest = null;
                    if (ip is not null && !System.Net.IPAddress.TryParse(ip, out dest)) { Console.Error.WriteLine($"“{ip}” is not an IP address"); return 2; }
                    if (domain is not null && System.Net.IPAddress.TryParse(domain, out var asIp)) { dest ??= asIp; domain = null; } // an IP in --domain is the destination too (the old filter test path)

                    var probe = new RoutePolicy(
                        store.Rules.Select(r => new RouteRule(r.Id, r.IsEnabled, RoutingSettings.ParseKind(r.Kind)!.Value, r.Match, RoutingSettings.ParseAction(r.Action)!.Value, r.NodeId)).ToList(),
                        store.Default);
                    var d = probe.Effective(RouteQuery.ForPacket(dest ?? System.Net.IPAddress.Any, app, domain is not null ? [domain] : null));
                    var what = string.Join(", ", new[] { app is not null ? $"app {app}" : null, domain is not null ? $"domain {domain}" : null, ip is not null ? $"ip {ip}" : null }.Where(x => x is not null));
                    var row = d.RowIndex is { } ri ? $"rule #{ri + 1}" : d.Kind == RouteActionKind.Auto ? "no row" : "the default";
                    Console.WriteLine(d.Kind switch
                    {
                        RouteActionKind.Gateway => $"→ gateway {d.NodeId} ({row}) — {what}",
                        RouteActionKind.Local => $"→ local — off the tunnel ({row}) — {what}",
                        RouteActionKind.Block => $"→ block — refused ({row}) — {what}",
                        _ => $"→ auto — the ordinary exit pick ({what})",
                    });
                    return 0;
                }

            case "observe":
                {
                    if (args.Length < 3 || args[2] is not ("on" or "off")) { Console.Error.WriteLine("observe wants: observe on|off"); return 2; }
                    store.SetObserveDns(args[2] == "on");
                    Console.WriteLine($"observe: {(args[2] == "on" ? "on — every resolved domain is captured even with no domain row" : "off — observation follows domain rows")}");
                    return 0;
                }

            case "add-from-capture":
                {
                    // plan exit-node-domain-capture: bulk-import the captured round of this machine's last session —
                    // the table took over the rule shape, the capture file and this bulk path did not change.
                    if (args.Length < 3) { Console.Error.WriteLine("add-from-capture wants: add-from-capture <nodeId|local> [--all|--domain a,b]"); return 2; }
                    var nodeIdArg = args[2];
                    var all = false;
                    string? domainList = null;
                    for (var i = 3; i < args.Length; i++)
                    {
                        if (args[i] == "--all") { all = true; }
                        else if (args[i] == "--domain" && i + 1 < args.Length) { domainList = args[++i]; }
                        else { Console.Error.WriteLine($"unknown flag: {args[i]}"); return 2; }
                    }

                    if (all == (domainList is not null)) { Console.Error.WriteLine("exactly one of --all or --domain a,b is required"); return 2; }

                    var captured = CapturedDomainsFile.Read(CapturedDomainsFile.DefaultPath); // the running instance mirrors its session's registry here
                    if (captured.Count == 0) { Console.Error.WriteLine($"error: no capture list at {CapturedDomainsFile.DefaultPath} — connect with 'rules observe on' and run the app first"); return 1; }

                    var wanted = all ? captured.Select(c => c.Domain).ToList()
                        : domainList!.Split(',').Select(s => s.Trim().TrimEnd('.').ToLowerInvariant()).Where(s => s.Length > 0).Distinct().ToList(); // normalized like every name the client observes
                    var known = new HashSet<string>(captured.Select(c => c.Domain), StringComparer.Ordinal);
                    wanted = wanted.Where(d => { if (known.Contains(d)) { return true; } Console.Error.WriteLine($"warning: '{d}' is not in the capture list — skipped"); return false; }).ToList();

                    // The suggested pattern comes from the ONE shared generator, so UI, file and rules can never disagree.
                    var rows = store.Rules.ToList();
                    var existing = rows.Where(r => r.Kind == "domain").Select(r => r.Match).ToHashSet(StringComparer.Ordinal);
                    var added = 0;
                    var skipped = 0;
                    // 'local' is the sentinel for this machine's own internet — those captures become LOCAL rows (kernel
                    // carve-outs), never gateway rows naming a node called "local" (the store refuses that shape)
                    var (rowAction, rowNode) = nodeIdArg == Gateway.Local ? ("local", (string?)null) : ("gateway", (string?)nodeIdArg);
                    foreach (var domain in wanted)
                    {
                        var pattern = DomainRulePatterns.For(domain);
                        if (existing.Add(pattern))
                        {
                            rows.Add(new RoutingSettings.RuleRecord(Guid.NewGuid().ToString("N"), "domain", pattern, rowAction, rowNode));
                            added++;
                        }
                        else
                        {
                            skipped++;
                        }
                    }

                    if (added == 0)
                    {
                        Console.WriteLine($"nothing to add — all {skipped} selected domain(s) already have a rule with the same pattern");
                        return 0; // an idempotent no-op re-run is still success: nothing was wrong, there was just nothing new
                    }

                    if (store.MergeRules(rows, setDefault: false, defaultRaw: null) is { } err) { Console.Error.WriteLine($"error: {err}"); return 1; }
                    Console.WriteLine($"+{added} rule(s) {(nodeIdArg == Gateway.Local ? "→ local (this machine's own internet)" : $"for gateway {nodeIdArg}")}{(skipped > 0 ? $", skipped {skipped} already covered" : "")} — a running instance picks this up without reconnect");
                    return 0;
                }

            default:
                Console.Error.WriteLine(Usage.Replace("{binary}", binary));
                return 2;
        }
    }

    private static (string Action, string? NodeId, string? Error) ParseAction(string raw)
    {
        var v = raw.Trim().ToLowerInvariant();
        var colon = v.IndexOf(':');
        var head = colon < 0 ? v : v[..colon];
        var node = colon < 0 ? null : v[(colon + 1)..];
        if (head == "gateway")
        {
            // gateway:local is a LOCAL row — "local" is the sentinel for this device's own internet, never a node id
            // a gateway row may carry (the store's Validate refuses the row shape; the CLI maps it where it belongs)
            if (node == Gateway.Local)
            {
                return ("local", null, null);
            }

            return node is { Length: > 0 } ? ("gateway", node, null) : ("gateway", null, "a gateway action names the node: gateway:<nodeId>");
        }

        if (head is "local" or "block")
        {
            return colon < 0 ? (head, null, null) : ($"{head}", null, $"{head} carries no node id");
        }

        return (head, null, $"action must be local, block or gateway:<nodeId> — “{raw}” is not one");
    }

    /// <summary>Locate a row by id prefix — the first 8 hex chars are unique in practice; full ids too.</summary>
    private static int Find(List<RoutingSettings.RuleRecord> rows, string idOrPrefix) =>
        rows.FindIndex(r => r.Id.StartsWith(idOrPrefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>Adding under/between local rows or after the flow rows can silently change what the kernel prefix
    /// covers — the store validates the law, this just narrates the row's fate (kept from exit-rules' off-notes).</summary>
    private static void PrintOrderNote(List<RoutingSettings.RuleRecord> rows, int at)
    {
        if (rows[at].Action == "local")
        {
            Console.WriteLine("note: local rows must stay first — they leave the tunnel at the kernel, before any flow rule runs");
        }
        else if (at > 0 && rows[..at].Any(r => r.Action == "local"))
        {
            Console.WriteLine("note: this row sits after local rows — those never see flow rules; the order IS the policy, test it: rules test …");
        }
    }
}
