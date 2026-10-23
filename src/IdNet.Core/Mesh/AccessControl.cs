namespace IdNet.Core.Mesh;

/// <summary>The effect of a matching access rule (plan mesh-inter-device-access).</summary>
public enum PeerAccessAction { Allow = 0, Block = 1 }

/// <summary>An inclusive destination-port range one rule applies to. An inverted range matches nothing.</summary>
public sealed record PortRange(int Start, int End);

/// <summary>A per-peer access rule (plan mesh-inter-device-access): allow or block traffic FROM this node TO the
/// peer identified by its public key hex (<see cref="NodeId"/>), optionally restricted to destination port ranges.
/// <c>Ports</c> null/empty = all ports and protocols. Rules are enforced on the SENDING node only (defense in depth,
/// not a security boundary — see knowledge-base/guides/mesh-access.md). NOT a wire message.</summary>
public sealed record PeerAccessRule(
    string Id,
    string NodeId,
    PeerAccessAction Action,
    IReadOnlyList<PortRange>? Ports = null)
{
    /// <summary>Sentinel <see cref="NodeId"/> meaning "every mesh peer" (plan access-rules-all-nodes). Public-key hex
    /// ids are [0-9a-f] only, so "*" can never equal a real id — old builds that compared node ids literally ignored
    /// such rules silently.</summary>
    public const string AllNodes = "*";
}

/// <summary>The thread-safe rule snapshot the TUN hot path consults on every outgoing packet (plan
/// mesh-inter-device-access). Hosts swap in a new list when rules change — file reload, web UI edit, CLI; readers
/// always see one consistent immutable snapshot with no locking. A null/empty policy allows everything: that is the
/// default and keeps single-user meshes exactly as they were before this feature.</summary>
public sealed class PeerAccessPolicy
{
    private IReadOnlyList<PeerAccessRule> _rules = [];

    public PeerAccessPolicy(IReadOnlyList<PeerAccessRule>? rules = null) => _rules = rules ?? [];

    /// <summary>The current rule set (a stable snapshot — safe to iterate off the hot path).</summary>
    public IReadOnlyList<PeerAccessRule> Rules => Volatile.Read(ref _rules);

    /// <summary>Swaps in a new rule set. Atomic for readers; takes effect on the very next packet.</summary>
    public void SetRules(IReadOnlyList<PeerAccessRule>? rules) => Volatile.Write(ref _rules, rules ?? []);

    /// <summary>The TUN hot-path check: may this node send to <paramref name="peerNodeIdHex"/> on destination port
    /// <paramref name="dstPort"/> (null = no transport port — ICMP and friends)? No matching rule = allowed.</summary>
    public bool IsAllowed(string peerNodeIdHex, int? dstPort) => Evaluate(Volatile.Read(ref _rules), peerNodeIdHex, dstPort);

    /// <summary>Pure matching over a snapshot: node scope first — an exact-node rule always beats an all-nodes one,
    /// regardless of action; within equal (scope, ports) Block still wins ties (deny on ambiguity). A range rule only
    /// applies when the packet carries a port inside it. No applicable rule = allowed.</summary>
    public static bool Evaluate(IReadOnlyList<PeerAccessRule> rules, string peerNodeIdHex, int? dstPort)
    {
        PeerAccessAction? best = null;
        var bestScope = -1; // 0 = all-nodes "*", 1 = exact node id — an exact match always outranks the wildcard
        var bestPorts = -1; // 0 = wildcard (all ports), 1 = explicit range hit

        foreach (var r in rules)
        {
            int scope;
            if (string.Equals(r.NodeId, peerNodeIdHex, StringComparison.OrdinalIgnoreCase))
            {
                scope = 1;
            }
            else if (r.NodeId is not null && r.NodeId.AsSpan().Trim().SequenceEqual(PeerAccessRule.AllNodes)) // trim-tolerant: a hand-edited " * " still counts as all-nodes
            {
                scope = 0;
            }
            else
            {
                continue;
            }

            int ports;
            if (r.Ports is null || r.Ports.Count == 0)
            {
                ports = 0; // a wildcard rule applies to every protocol/port
            }
            else
            {
                var hit = dstPort is { } p && r.Ports.Any(x => x.Start <= p && p <= x.End);
                if (!hit)
                {
                    continue; // range rules never apply to portless traffic (ICMP, raw IP) or out-of-range ports
                }

                ports = 1;
            }

            var action = r.Action;
            if (scope > bestScope || (scope == bestScope && (ports > bestPorts || (ports == bestPorts && action == PeerAccessAction.Block))))
            {
                best = action; // lexicographic (scope, ports); Block wins ties — deny on ambiguity
                bestScope = scope;
                bestPorts = ports;
            }
        }

        return best is null or PeerAccessAction.Allow;
    }
}
