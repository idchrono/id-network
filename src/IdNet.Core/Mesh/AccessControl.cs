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
    IReadOnlyList<PortRange>? Ports = null);

/// <summary>The thread-safe rule snapshot the TUN hot path consults on every outgoing packet (plan
/// mesh-inter-device-access). Hosts swap in a new list when rules change — file reload, web UI edit, CLI; readers
/// always see one consistent immutable snapshot with no locking. A null/empty policy allows everything: that is the
/// default and keeps single-user meshes exactly as they were before this feature.</summary>
public sealed class PeerAccessPolicy
{
    private volatile IReadOnlyList<PeerAccessRule> _rules = [];

    public PeerAccessPolicy(IReadOnlyList<PeerAccessRule>? rules = null) => _rules = rules ?? [];

    /// <summary>The current rule set (a stable snapshot — safe to iterate off the hot path).</summary>
    public IReadOnlyList<PeerAccessRule> Rules => Volatile.Read(ref _rules);

    /// <summary>Swaps in a new rule set. Atomic for readers; takes effect on the very next packet.</summary>
    public void SetRules(IReadOnlyList<PeerAccessRule>? rules) => Volatile.Write(ref _rules, rules ?? []);

    /// <summary>The TUN hot-path check: may this node send to <paramref name="peerNodeIdHex"/> on destination port
    /// <paramref name="dstPort"/> (null = no transport port — ICMP and friends)? No matching rule = allowed.</summary>
    public bool IsAllowed(string peerNodeIdHex, int? dstPort) => Evaluate(_rules, peerNodeIdHex, dstPort);

    /// <summary>Pure matching over a snapshot: most specific wins — an explicit-port-range rule beats a wildcard one;
    /// at equal specificity Block beats Allow (deny on ambiguity). A range rule only applies when the packet carries
    /// a port inside it. No applicable rule = allowed.</summary>
    public static bool Evaluate(IReadOnlyList<PeerAccessRule> rules, string peerNodeIdHex, int? dstPort)
    {
        PeerAccessAction? best = null;
        var bestSpecificity = -1; // 0 = wildcard (all ports), 1 = explicit range hit

        foreach (var r in rules)
        {
            if (!string.Equals(r.NodeId, peerNodeIdHex, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int specificity;
            if (r.Ports is null || r.Ports.Count == 0)
            {
                specificity = 0; // a wildcard rule applies to every protocol/port
            }
            else
            {
                var hit = dstPort is { } p && r.Ports.Any(x => x.Start <= p && p <= x.End);
                if (!hit)
                {
                    continue; // range rules never apply to portless traffic (ICMP, raw IP) or out-of-range ports
                }

                specificity = 1;
            }

            var action = r.Action;
            if (specificity > bestSpecificity || (specificity == bestSpecificity && action == PeerAccessAction.Block))
            {
                best = action; // Block wins ties at the same specificity — deny on ambiguity
                bestSpecificity = specificity;
            }
        }

        return best is null or PeerAccessAction.Allow;
    }
}
