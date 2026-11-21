namespace IdNet.Client.Tunnel;

/// <summary>The special gateway values a routing rule or default may name. A real exit node is addressed by its node id;
/// these sentinels are never advertised peers — they select a ROUTING MODE instead (plan local-exit-node).</summary>
public static class Gateway
{
    /// <summary>"Leave through this machine's own internet connection" — not a mesh peer at all. As a rule/default value it
    /// carves the matching destinations out of the tunnel; as the effective default it flips the session into local-default mode.</summary>
    public const string Local = "local";
}
