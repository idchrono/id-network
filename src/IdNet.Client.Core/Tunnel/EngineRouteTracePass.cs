using System.Net;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;

namespace IdNet.Client.Tunnel;

// #641: the route-trace pass's vocabulary — the per-session state it reads. It stays Engine-nested (the public records
// the tests reference as Engine.X are untouched); the alias keeps the moved bodies verbatim.
using Session = IdNet.Client.Tunnel.Engine.Session;

/// <summary>#641: the engine's ROUTE-TRACE PASS-THROUGH, extracted verbatim from the <see cref="Engine"/> façade
/// (spec #300): the read-only projections of the live session — the packet walk explanation, the one-shot flow tap,
/// the resolver A lookup, the observed-domain names, the frozen connect target and the kernel-layer local reason —
/// plus the #347 frozen-target word for one decision (<see cref="TargetString"/>), which the façade's session build
/// replays to the node's tail at connect. The façade keeps the public surface (every member below is forwarded as a
/// one-liner) and the session lifecycle; this collaborator references only the <see cref="EngineContext"/> (the live
/// session under the Gate lock) — never the façade back. No side effects live here: every method reads the live,
/// not-torn-down session and answers, exactly as before.</summary>
internal sealed class RouteTracePass
{
    private readonly EngineContext _ctx;

    internal RouteTracePass(EngineContext ctx)
    {
        _ctx = ctx;
    }

    // ---- Route trace (spec #300): read-only pass-throughs to the live session ----------------------------------------

    /// <summary>The live, not-torn-down session, or null.</summary>
    private Session? LiveSession()
    {
        Session? s;
        lock (_ctx.Gate)
        {
            s = _ctx.Session;
        }

        return s is null || s.TornDown ? null : s;
    }

    /// <summary>Where a data packet to <paramref name="dest"/> would go, from the live session's own walk
    /// (<see cref="MeshNode.ExplainRoute"/>, no side effects). Null while idle.</summary>
    internal RouteExplanation? ExplainRoute(IPAddress dest) => LiveSession()?.Node.ExplainRoute(dest);

    /// <summary>Arms the live session's one-shot flow tap (<see cref="MeshNode.ArmFlowTap"/>). Null while idle; throws
    /// <see cref="InvalidOperationException"/> while another tap is armed.</summary>
    internal IFlowTap? ArmFlowTap(IPAddress dest, ushort destPort, TimeSpan ttl) => LiveSession()?.Node.ArmFlowTap(dest, destPort, ttl);

    /// <summary>An A lookup through the live session's own resolver (<see cref="DnsServer.ResolveAsync"/> — zone, forwarder,
    /// observation recorded exactly as for a browser's query). Null while idle or while no local resolver runs.</summary>
    internal async Task<DnsResolution?> ResolveAsync(string name, CancellationToken ct)
    {
        var dns = LiveSession()?.Dns;
        return dns is null ? null : await dns.ResolveAsync(name, ct).ConfigureAwait(false);
    }

    /// <summary>The names the live session's DNS observation mapped <paramref name="ip"/> to; empty while idle or unobserved.</summary>
    internal IReadOnlyList<string> ObservedDomainsFor(IPAddress ip) => LiveSession()?.Domains?.DomainsFor(ip) ?? [];

    /// <summary>#347: the LIVE session's frozen exit target — the routing table's <c>Default</c> as it stood at connect
    /// ("local" | a node id | "block" | null = auto); null while idle, or for an exit-role session that ignores the table.
    /// Saving a new Default mid-session does not move it: the saved target applies at the next connect.</summary>
    internal string? ConnectTarget => LiveSession()?.ConnectTarget;

    /// <summary>The kernel-layer fact for <paramref name="dest"/> (spec #300 decision 3): why the OS sends it out this device
    /// before the tunnel sees it — inside a leading <c>local</c> ip row's CIDR (<see cref="RoutingPlan.DirectCidrs"/>, as the
    /// session carved them at connect), a <see cref="LocalExitRouter"/> per-destination bypass route, or the local default
    /// with no into-tunnel route for it — neither a /32 nor an issue #622 prefix rule carving its CIDR in — or null when the
    /// kernel hands it to the tunnel. An app-mode session installs no carve-out (direct verdicts are reflected per flow), so
    /// it always answers null; so does an idle engine.</summary>
    internal string? KernelLocalReason(IPAddress dest)
    {
        var s = LiveSession();
        if (s is null || s.AppMode || s.Params.ExitNode || dest.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return null;
        }

        var b = dest.GetAddressBytes();
        var ip = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        foreach (var cidr in s.Params.LocalSubnets ?? [])
        {
            if (Ipv4Cidr.TryParse(cidr, out var parsed) && Ipv4Cidr.Contains(parsed, ip))
            {
                return $"inside {parsed.Cidr} — a leading local row, carved out of the tunnel by the OS";
            }
        }

        if (s.LocalExit is { } le)
        {
            if (le.HasDirectRoute(dest))
            {
                return "a per-destination bypass route sends it out this device";
            }

            if (le.IsLocalDefault && !le.HasTunnelRoute(dest) && !le.HasTunnelPrefixRoute(dest))
            {
                return "the local default — no route carves it into the tunnel";
            }
        }

        return null;
    }

    /// <summary>#347: the frozen connect target's word for one decision — the inverse of the table's own
    /// <see cref="RoutePolicy.DefaultAsDecision"/> projection: auto → null (the ordinary tail), local → the
    /// <see cref="Gateway.Local"/> sentinel, block → the table's own "block" word, a gateway decision → its node id.</summary>
    internal static string? TargetString(RouteDecision d) => d.Kind switch
    {
        RouteActionKind.Auto => null,
        RouteActionKind.Local => Gateway.Local,
        RouteActionKind.Block => "block", // RoutePolicy.DefaultDecision's word for the sentinel default
        _ => d.NodeId,
    };
}
