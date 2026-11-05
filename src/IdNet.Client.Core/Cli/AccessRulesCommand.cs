

using IdNet.Core.Mesh;
using IdNet.Client.Storage;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>access-rules</c> command (plan mesh-inter-device-access): manages the per-peer
/// allow/block rules in the shared rule file directly — a running instance hot-reloads it through its
/// FileSystemWatcher within ~150 ms.</summary>
internal static class AccessRulesCommand
{
    private const string Usage = "usage: {binary} access-rules list | add <nodeId|*> allow|block [--ports 22,80-90] | remove <ruleId|nodeId> — \"*\" covers every peer; exact-node rules outrank it";

    public static int Run(string[] args, string binary, string? storePath = null) // storePath: tests redirect; null = the default shared file
    {
        if (args.Length >= 2 && args[1] is "-h" or "--help") { Console.WriteLine(Usage.Replace("{binary}", binary)); return 0; }
        if (args.Length < 2) { Console.Error.WriteLine(Usage.Replace("{binary}", binary)); return 2; }
        using var store = new AccessRuleStore(storePath); // default path — a running instance watches this file and hot-reloads

        switch (args[1])
        {
            case "list":
                {
                    var rules = store.Rules;
                    if (rules.Count == 0) { Console.WriteLine("no access rules (default policy: allow all)."); return 0; }
                    CliOutput.PrintTable(new[] { "ID", "NODE ID", "ACTION", "PORTS" },
                        rules.Select(r => new[] { r.Id[..8], r.NodeId, r.Action.ToString().ToLowerInvariant(), FormatPorts(r.Ports) }).ToArray());
                    return 0;
                }

            case "add":
                {
                    if (args.Length < 4) { Console.Error.WriteLine($"usage: {binary} access-rules add <nodeId|*> allow|block [--ports 22,80-90] — \"*\" covers every peer; exact-node rules outrank it"); return 2; }
                    var action = string.Equals(args[3], "allow", StringComparison.OrdinalIgnoreCase) ? PeerAccessAction.Allow
                        : string.Equals(args[3], "block", StringComparison.OrdinalIgnoreCase) ? PeerAccessAction.Block
                        : (PeerAccessAction?)null;
                    if (action is null) { Console.Error.WriteLine($"error: '{args[3]}' must be 'allow' or 'block'"); return 2; }

                    List<PortRange>? ports = null;
                    for (var i = 4; i < args.Length; i++)
                    {
                        if (args[i] == "--ports" && ++i < args.Length)
                        {
                            try { ports = ParsePorts(args[i]); } catch (FormatException ex) { Console.Error.WriteLine($"error: bad --ports '{args[i]}': {ex.Message}"); return 2; }
                        }
                    }

                    var rule = store.Add(args[2], action.Value, ports);
                    if (rule is null) { Console.Error.WriteLine("an identical rule already exists."); return 1; }
                    Console.WriteLine($"added: {(rule.Action == PeerAccessAction.Block ? "block" : "allow")} {rule.NodeId} ({FormatPorts(rule.Ports)}) — a running instance picks this up automatically");
                    return 0;
                }

            case "remove":
                {
                    if (args.Length < 3) { Console.Error.WriteLine($"usage: {binary} access-rules remove <ruleId|nodeId>"); return 2; }
                    var removed = store.Remove(args[2]);
                    Console.WriteLine(removed ? $"removed rule(s) matching '{args[2]}'" : $"no rule or node matches '{args[2]}'");
                    return removed ? 0 : 1;
                }

            default:
                Console.Error.WriteLine($"usage: {binary} access-rules list | add <nodeId|*> allow|block [--ports …] | remove <ruleId|nodeId> — \"*\" covers every peer; exact-node rules outrank it");
                return 2;
        }
    }

    // "22", "80-90" — or "all ports" for a wildcard rule.
    private static string FormatPorts(IReadOnlyList<PortRange>? ports) =>
        ports is null || ports.Count == 0 ? "all ports" : string.Join(", ", ports.OrderBy(p => p.Start).Select(p => p.Start == p.End ? $"{p.Start}" : $"{p.Start}-{p.End}"));

    // Parses the CLI's --ports value: comma-separated single ports ("22") and inclusive ranges ("80-90").
    private static List<PortRange> ParsePorts(string s) =>
        [.. s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(part =>
        {
            var dash = part.IndexOf('-');
            if (dash < 0) { return new PortRange(int.Parse(part), int.Parse(part)); } var a = int.Parse(part[..dash]); var b = int.Parse(part[(dash + 1)..]);
            if (a is < 0 or > 65535 || b is < 0 or > 65535) { throw new FormatException("ports must be in 0-65535"); } return new PortRange(Math.Min(a, b), Math.Max(a, b));
        })];
}
