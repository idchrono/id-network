namespace IdNet.Core.Mesh;

/// <summary>The observer of ONE routing walk (spec #300, route trace): <see cref="EgressRouter"/> takes an optional
/// recorder and reports every step it takes — each matching row with what became of it, and the tail source that
/// answered — so the side-effect-free prediction (<see cref="MeshNode.ExplainRoute"/>) and the packet path are the very
/// same code. The packet path passes null: no step is described, no string is built, nothing is allocated. A walk
/// records its deciding step LAST — every return of the walk is preceded by exactly one record of what decided.</summary>
internal interface IRouteWalkRecorder
{
    /// <summary>A row matching the destination, in table order, and what the walk made of it (<see cref="RouteWalkOutcome"/>).</summary>
    void Row(RouteDecision d, string outcome);

    /// <summary>A tail step: <paramref name="source"/> (<see cref="RouteExplanation.SourcePreferred"/> and its siblings),
    /// the node it named (null where none) and what the walk made of it.</summary>
    void Tail(string source, string? nodeId, string outcome);
}

/// <summary>The outcomes a walk records (spec #300). Fixed strings: the trace shows them verbatim and the explanation
/// recognises the "decided below the tunnel" one by value.</summary>
internal static class RouteWalkOutcome
{
    internal const string SkippedOffline = "skipped — node offline (not advertising)";
    internal const string Refused = "block → refused";
    internal const string BlockNotApplied = "block — not applied (DNS, overlay space or exempt DNS egress)";
    internal const string BelowTunnel = "local — decided below the tunnel";
    internal const string Reflected = "local — reflected out this device";
    internal const string LocalOverridden = "local — replaced by the runtime preference";
    internal const string AutoFallsThrough = "auto — falls through";
    internal const string NoGateway = "no gateway available — dropped";

    internal static string Chosen(string nodeId) => $"gateway {nodeId} chosen";
}

/// <summary>The prediction of where a data packet to one destination goes (spec #300, route trace) — produced by the
/// packet path's own walk (<see cref="EgressRouter"/>) with a recorder, for a packet with no app identity and the
/// session's observed domains for the destination (<see cref="MeshNode.Options.DomainsFor"/>), without side effects: no
/// stats, no fragment affinity, no refusal sent.
/// <para><see cref="Action"/>: <c>gateway</c> (an exit node carries it — <see cref="NodeId"/>), <c>local</c> (it leaves
/// through this device: a <c>local</c> row or default decided below the tunnel, a reflection-sink verdict, or a split
/// tunnel that does not route it), <c>block</c> (refused), <c>none</c> (no exit — dropped), and <c>mesh</c> for an
/// overlay-space destination: the mesh path, never an exit decision (source <c>overlay</c>, <see cref="NodeId"/> = the
/// member owning the address, or the walk's node / null when no member does).</para>
/// <para><see cref="Source"/>: <c>row</c> (<see cref="RowIndex"/> = the 0-based file index of the deciding row),
/// <c>preferred</c>, <c>default</c>, <c>anchor</c>, <c>first-available</c>, <c>none</c>, <c>overlay</c>, and <c>kernel</c>
/// (never from <see cref="MeshNode.ExplainRoute"/>, which walks without a flow).</para>
/// <para><see cref="Steps"/>: the walk in order — the row index (null for a tail or session step), what it was, and its
/// outcome (e.g. "skipped — node offline (not advertising)", "block → refused", "local — decided below the tunnel").</para></summary>
public sealed record RouteExplanation(string Action, string Source, int? RowIndex, string? NodeId,
    IReadOnlyList<(int? Row, string What, string Outcome)> Steps)
{
    public const string ActionGateway = "gateway";
    public const string ActionLocal = "local";
    public const string ActionBlock = "block";
    public const string ActionNone = "none";
    public const string ActionMesh = "mesh";

    public const string SourceRow = "row";
    public const string SourcePreferred = "preferred";
    public const string SourceDefault = "default";
    public const string SourceAnchor = "anchor";
    public const string SourceFirstAvailable = "first-available";
    public const string SourceNone = "none";
    public const string SourceOverlay = "overlay";
    public const string SourceKernel = "kernel";
}

/// <summary>The recorder <see cref="MeshNode.ExplainRoute"/> hands the walk (spec #300): collects the steps and turns
/// the walk's own answer into a <see cref="RouteExplanation"/>. The deciding step is the last one recorded (the walk's
/// contract); the first "decided below the tunnel" step — a <c>local</c> row, a <c>local</c> default or the "this
/// device" preference on a session without a reflection sink — wins over whatever the walk fell through to, because the
/// OS routes such a destination out this device before the tunnel ever sees it (table order: nothing after it speaks).</summary>
internal sealed class RouteTraceRecorder : IRouteWalkRecorder
{
    private readonly List<(int? Row, string What, string Outcome)> _steps = [];
    private (string Source, int? Row)? _below;
    private string _lastSource = RouteExplanation.SourceNone;
    private int? _lastRow;

    public void Row(RouteDecision d, string outcome)
    {
        _steps.Add((d.RowIndex, Describe(d), outcome));
        Note(RouteExplanation.SourceRow, d.RowIndex, outcome);
    }

    public void Tail(string source, string? nodeId, string outcome)
    {
        _steps.Add((null, nodeId is null ? source : $"{source} {nodeId}", outcome));
        Note(source, null, outcome);
    }

    /// <summary>A session-level step outside the walk (the mesh path, a split tunnel, a DNS resolver).</summary>
    internal void Session(string what, string outcome) => _steps.Add((null, what, outcome));

    /// <summary>The explanation of a walk that answered <paramref name="peer"/> / <paramref name="reflect"/> / <paramref name="refused"/>.</summary>
    internal RouteExplanation Explain(Peer? peer, bool reflect, bool refused)
    {
        if (_below is { } b)
        {
            return new RouteExplanation(RouteExplanation.ActionLocal, b.Source, b.Row, null, _steps);
        }

        if (refused)
        {
            return new RouteExplanation(RouteExplanation.ActionBlock, _lastSource, _lastRow, null, _steps);
        }

        if (reflect)
        {
            return new RouteExplanation(RouteExplanation.ActionLocal, _lastSource, _lastRow, null, _steps);
        }

        return peer is not null
            ? new RouteExplanation(RouteExplanation.ActionGateway, _lastSource, _lastRow, peer.NodeIdHex, _steps)
            : new RouteExplanation(RouteExplanation.ActionNone, RouteExplanation.SourceNone, null, null, _steps);
    }

    /// <summary>The mesh path: an overlay-space destination, owned by <paramref name="nodeId"/> (null = nobody).</summary>
    internal RouteExplanation Mesh(string? nodeId) =>
        new(RouteExplanation.ActionMesh, RouteExplanation.SourceOverlay, null, nodeId, _steps);

    /// <summary>A destination this session does not route into the tunnel at all (split tunnel): it leaves through this device.</summary>
    internal RouteExplanation NotTunneled() =>
        new(RouteExplanation.ActionLocal, RouteExplanation.SourceNone, null, null, _steps);

    /// <summary>A destination the IPv4 data plane cannot carry.</summary>
    internal RouteExplanation NotIpv4() =>
        new(RouteExplanation.ActionNone, RouteExplanation.SourceNone, null, null, _steps);

    private void Note(string source, int? row, string outcome)
    {
        _lastSource = source;
        _lastRow = row;
        if (_below is null && outcome == RouteWalkOutcome.BelowTunnel)
        {
            _below = (source, row);
        }
    }

    private static string Describe(RouteDecision d) => d.Kind switch
    {
        RouteActionKind.Gateway => $"gateway {d.NodeId}",
        RouteActionKind.Local => "local",
        RouteActionKind.Block => "block",
        _ => "auto",
    };
}
