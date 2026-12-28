using System.Net;
using System.Text.RegularExpressions;
using IdNet.Core.Protocol;

namespace IdNet.Core.Mesh;

// plan one-routing-table #283: the enums, records and the compiled policy live in IdNet.Core so
// MeshNode never depends on Client.Core (the same placement rule as the engine's policy objects).

/// <summary>What a routing row matches: a per-app id (Android package / Linux desktop id), a
/// destination-domain regex fed by DNS observation, or an IPv4 CIDR judged from the packet alone.</summary>
public enum RouteMatchKind
{
    App,
    Domain,
    Ip,
}

/// <summary>What a matching row does. <see cref="Gateway"/> sends the packet to the row's
/// <see cref="RouteRule.NodeId"/>; <see cref="Local"/> sends it out this device (a kernel-level
/// bypass — the row must therefore precede every flow-level row); <see cref="Block"/> refuses it
/// (TCP RST / ICMP admin-prohibited via the host's egress refusal); <see cref="Auto"/> is the
/// fall-through answer of an unset <c>Default</c> — never stored on a row.</summary>
public enum RouteActionKind
{
    Auto,
    Gateway,
    Local,
    Block,
}

/// <summary>The session base the table implies: <see cref="Tun"/> — internet defaults into the
/// tunnel; <see cref="Local"/> — internet leaves this device and rows carve destinations into the
/// tunnel (<c>Default = local</c>).</summary>
public enum RouteBase
{
    Tun,
    Local,
}

/// <summary>One row of the ordered routing table (plan one-routing-table #283). Rows are evaluated
/// in <see cref="IdNet.Client.Storage.RoutingSettings"/> file order, first match wins; a
/// <see cref="RouteActionKind.Gateway"/> row names its node in <see cref="NodeId"/> — an <c>Ip</c>
/// row may name one too (issue #622: the CIDR's traffic rides that node under both routing bases),
/// and a <see cref="RouteActionKind.Local"/> / <see cref="RouteActionKind.Block"/> row carries none.
/// A <see cref="RouteRule.Enabled"/> row participates in nothing — it stays stored and listed.</summary>
public sealed record RouteRule(string Id, bool Enabled, RouteMatchKind Kind, string Match, RouteActionKind Action, string? NodeId = null);

/// <summary>One routing question. The caller states only what THIS consultation knows: a packet
/// knows destination + app + observed domains; the kernel route pass knows no app; the caller marks
/// a name resolution with <see cref="IsNameResolution"/> so it can keep its DNS machinery outside
/// the refusal business; the "which gateway is active" state read knows nothing. Nulls never match
/// an <c>app</c>/<c>domain</c>/<c>ip</c> row.</summary>
public readonly record struct RouteQuery
{
    /// <summary>Destination of the packet / route decision; null for the state read.</summary>
    public IPAddress? Destination { get; init; }

    /// <summary>The flow's app id; null: DNS, ICMP, or a host without app identity.</summary>
    public string? App { get; init; }

    /// <summary>Names DNS observation mapped this destination to; null: no observation this session.</summary>
    public IReadOnlyCollection<string>? Domains { get; init; }

    /// <summary>True for a DNS query packet — the session's own forwarders must keep working under a refusing table.</summary>
    public bool IsNameResolution { get; init; }

    /// <summary>A data packet leaving the TUN: destination, the flow's app (null where none), the destination's observed domains (null where no observation).</summary>
    public static RouteQuery ForPacket(IPAddress dest, string? app, IReadOnlyCollection<string>? domains) =>
        new() { Destination = dest, App = app, Domains = domains };

    /// <summary>The kernel route pass (per-destination routes, Android membership): no app identity exists at the kernel level.</summary>
    public static RouteQuery ForKernel(IPAddress dest, IReadOnlyCollection<string>? domains) =>
        new() { Destination = dest, Domains = domains };

    /// <summary>The "which gateway is active" state read: no destination, no app, no domains.</summary>
    public static RouteQuery ForStateRead() => default;
}

/// <summary>The policy's answer to one <see cref="RouteQuery"/> row: the action, the row's node (null unless
/// <see cref="RouteActionKind.Gateway"/>), and the 0-based FILE index of the row that answered — null when the
/// answer came from the <c>Default</c> rather than a row.</summary>
public readonly record struct RouteDecision(RouteActionKind Kind, string? NodeId, int? RowIndex);

/// <summary>The connect-time facts the table implies, computed once per compile (plan one-routing-table #283
/// decision 14): which base to install, which CIDRs the platform carves out of the tunnel, whether the session
/// observes DNS, the Android apps-only membership, and whether the table names apps / domains at all (the
/// observation hot-swap and the capture panel read the flags). One-shot platforms bake it at Establish; the
/// leak guard and the "connect apps-only" decision read it without consulting the policy per destination.</summary>
public sealed record RoutingPlan(
    RouteBase BaseMode,
    IReadOnlyList<string> DirectCidrs,
    bool ObservesDns,
    IReadOnlySet<string> TunnelApps,
    IReadOnlySet<string> DirectApps,
    bool HasAppRows,
    bool HasDomainRows);

/// <summary>The one compiled routing policy (plan one-routing-table #283): the flat ordered
/// <see cref="RoutingRules"/> plus the <see cref="Default"/> the unmatched traffic falls through to,
/// evaluated by ONE query API — <see cref="Matches"/> answers every row matching a
/// <see cref="RouteQuery"/> in file order (a caller with liveness of its own, like
/// <see cref="MeshNode"/>, walks them; <see cref="Effective"/> answers the plain "where does this go"
/// question). Same hot-swap shape as the retired <c>ExitRoutingPolicy</c>: one immutable snapshot (rows, compiled regexes/CIDRs, the memoized
/// <see cref="Plan"/>) swapped atomically via <see cref="Volatile"/>, a content fingerprint so an
/// equivalent re-set is silent, and <see cref="Changed"/> on real change — a live session sees an
/// edit on its next packet without reconnect. Invalid rows never reach a policy in production: the
/// store validates on write; the constructor and <see cref="Set"/> backstop a hand-edited file by
/// throwing <see cref="ArgumentException"/>. A lenient LOAD that misorders <c>local</c> rows is the
/// store's problem (warn + honor the leading prefix): the policy answers matches as stored, while
/// <see cref="Plan"/> counts only the leading <c>local</c> run into <see cref="RoutingPlan.DirectCidrs"/>.</summary>
public sealed class RoutePolicy
{
    /// <summary>A row in its compiled form: exactly one matcher arm is set by the row's kind — the
    /// domain regex, the app id, or the masked CIDR.</summary>
    private readonly record struct Compiled(Regex? Pattern, string? App, uint Network, int PrefixLen);

    private sealed record Snapshot(RouteRule[] Rules, Compiled[] Compiled, string? Default, bool ObservesDns, RoutingPlan Plan, bool HasEnabledBlockRows, string Fingerprint);

    private Snapshot _snapshot;

    /// <summary>Compiles rows + default. Throws <see cref="ArgumentException"/> when a row is invalid
    /// (empty match, an un-compilable domain regex, an unparseable CIDR, the action/matcher matrix
    /// broken, or a <see cref="RouteActionKind.Gateway"/> row without a node id).</summary>
    public RoutePolicy(IEnumerable<RouteRule> rules, string? @default, bool observeDns = false) =>
        _snapshot = Compile(rules ?? [], @default, observeDns);

    /// <summary>Raised after a <see cref="Set"/> that actually changed the content (an equivalent re-set is
    /// silent). Fires from whichever thread saved/edited the settings; subscribers marshal themselves.</summary>
    public event Action? Changed;

    /// <summary>The fall-through answer: null = auto (the ordinary tail — preferred node, anchor, first
    /// available), <c>"local"</c> = this device, <c>"block"</c> = refuse, anything else = that node id.</summary>
    public string? Default { get { var s = Volatile.Read(ref _snapshot); return s.Default; } }

    /// <summary>Whether this table wants DNS observation — the explicit capture flag OR ≥1 enabled
    /// <c>domain</c> row (decision 11): adding an enabled domain row starts the resolver hot, removing it stops it.</summary>
    public bool ObservesDns { get { var s = Volatile.Read(ref _snapshot); return s.ObservesDns; } }

    /// <summary>How many rows are stored (enabled included) — the editor/list readers' cheap count.</summary>
    public int RuleCount { get { var s = Volatile.Read(ref _snapshot); return s.Rules.Length; } }

    /// <summary>The stored rows in file order (enabled included), each with its canonical <see cref="RouteRule.Match"/>
    /// (ip CIDRs masked) — a copy, safe to iterate off this object. For readers that need the table ITSELF rather than a
    /// query's answer (the local-exit router's prefix set reads the ip rows' CIDRs); every row has passed validation.</summary>
    public IReadOnlyList<RouteRule> Rows { get { var s = Volatile.Read(ref _snapshot); return [.. s.Rules]; } }

    /// <summary>The connect-time facts, memoized at compile (decision 14).</summary>
    public RoutingPlan Plan() { var s = Volatile.Read(ref _snapshot); return s.Plan; }

    /// <summary>Whether any ENABLED row refuses its traffic (<see cref="RouteActionKind.Block"/>), memoized at compile
    /// (#317): the refusal rides the tunnel, so a live "this device" pick over such a table is refused — under the
    /// local default the block rows would go silently inert. A disabled block row does not count.</summary>
    public bool HasEnabledBlockRows { get { var s = Volatile.Read(ref _snapshot); return s.HasEnabledBlockRows; } }

    /// <summary>Every enabled row matching <paramref name="query"/>, in file order, each carrying its
    /// file <see cref="RouteDecision.RowIndex"/>; the <see cref="Default"/> is NOT appended — walking
    /// callers own their fall-through. Never throws; a policy compiled from valid rows answers by
    /// masked compare / regex match only.</summary>
    public IReadOnlyList<RouteDecision> Matches(RouteQuery query)
    {
        var s = Volatile.Read(ref _snapshot);
        List<RouteDecision>? hits = null;
        for (var i = 0; i < s.Rules.Length; i++)
        {
            var r = s.Rules[i];
            if (!r.Enabled || !Matches(s.Compiled[i], query))
            {
                continue;
            }

            hits ??= [];
            hits.Add(new RouteDecision(r.Action, r.Action == RouteActionKind.Gateway ? r.NodeId : null, i));
        }

        return (IReadOnlyList<RouteDecision>?)hits ?? [];
    }

    /// <summary>The single plain answer for one query: the first matching row, else the
    /// <see cref="Default"/> as a decision (row-less, <see cref="RouteDecision.RowIndex"/> null). No
    /// liveness — the caller that has a mesh decides what a dead node means.</summary>
    public RouteDecision Effective(RouteQuery query)
    {
        var s = Volatile.Read(ref _snapshot);
        for (var i = 0; i < s.Rules.Length; i++)
        {
            var r = s.Rules[i];
            if (!r.Enabled || !Matches(s.Compiled[i], query))
            {
                continue;
            }

            return new RouteDecision(r.Action, r.Action == RouteActionKind.Gateway ? r.NodeId : null, i);
        }

        return DefaultDecision(s.Default);
    }

    /// <summary>The <see cref="Default"/> as a decision — the same projection <see cref="Effective"/>
    /// falls through to (host code picking a tail default uses it, so the wording never diverges).</summary>
    public RouteDecision DefaultAsDecision()
    {
        var s = Volatile.Read(ref _snapshot);
        return DefaultDecision(s.Default);
    }

    /// <summary>Swaps in a new table. Atomic for readers; an equivalent re-set (same content and
    /// observation wish) fires nothing, so a hot reload over an unchanged file never churns live
    /// plumbing. Throws <see cref="ArgumentException"/> on invalid rows — callers validate before
    /// calling; this is the backstop against a hand-edited file reaching a session.</summary>
    public void Set(IEnumerable<RouteRule> rules, string? @default, bool observeDns = false)
    {
        var next = Compile(rules, @default, observeDns);
        if (next.Fingerprint == Volatile.Read(ref _snapshot).Fingerprint)
        {
            return; // unchanged — no swap, no event
        }

        Volatile.Write(ref _snapshot, next);
        Changed?.Invoke();
    }

    /// <summary>One row's match against one query: an armed matcher must both be armed AND hit — an
    /// app row ignores everything but <see cref="RouteQuery.App"/> (ordinal id equality), a domain
    /// row needs observed names, an ip row needs an IPv4 destination (the data plane is IPv4; a
    /// non-v4 address matches no v4 CIDR, not even 0.0.0.0/0 — it can still be judged by its
    /// observed domains).</summary>
    private static bool Matches(Compiled c, in RouteQuery q)
    {
        if (c.App is { } app)
        {
            return q.App == app; // ordinal — app ids are package names / desktop ids, never culture-sensitive
        }

        if (c.Pattern is { } regex)
        {
            if (q.Domains is not { Count: > 0 })
            {
                return false;
            }

            foreach (var d in q.Domains)
            {
                if (regex.IsMatch(d))
                {
                    return true;
                }
            }

            return false;
        }

        if (q.Destination is not { } dest || dest.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false;
        }

        return (ToUInt32(dest) & Mask(c.PrefixLen)) == c.Network;
    }

    private static uint Mask(int prefixLen) => prefixLen == 0 ? 0u : ~0u << (32 - prefixLen);

    private static uint ToUInt32(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static RouteDecision DefaultDecision(string? def) => def switch
    {
        null => new RouteDecision(RouteActionKind.Auto, null, null),
        "local" => new RouteDecision(RouteActionKind.Local, null, null),
        "block" => new RouteDecision(RouteActionKind.Block, null, null),
        _ => new RouteDecision(RouteActionKind.Gateway, def, null),
    };

    /// <summary>Compiles rows + default into an immutable snapshot: every row validated (see
    /// <see cref="RoutePolicy"/>), regexes case- and culture-invariant, CIDRs canonicalized through
    /// the shared <see cref="Ipv4Cidr"/> grammar, and the memoized <see cref="RoutingPlan"/> derived
    /// from the APPLIED (enabled) rows. The fingerprint is the content identity for the no-op check:
    /// the observation wish + the default + every row's id/enabled/kind/match/action/node in order.</summary>
    private static Snapshot Compile(IEnumerable<RouteRule> rules, string? @default, bool observeDns)
    {
        var rows = new List<RouteRule>();
        var compiled = new List<Compiled>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenApps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in rules)
        {
            if (r is null)
            {
                throw new ArgumentException("null routing row", nameof(rules));
            }

            var id = (r.Id ?? "").Trim();
            if (id.Length == 0 || !seenIds.Add(id))
            {
                throw new ArgumentException($"routing row “{(r.Match ?? "").Trim()}”: id must be non-empty and unique", nameof(rules));
            }

            var match = (r.Match ?? "").Trim();
            var nodeId = (r.NodeId ?? "").Trim();
            if (match.Length == 0)
            {
                throw new ArgumentException($"routing row '{id}': the match must not be empty", nameof(rules));
            }

            switch (r.Action)
            {
                case RouteActionKind.Gateway when nodeId.Length == 0:
                    throw new ArgumentException($"routing row '{id}': a gateway row must name a node id", nameof(rules));
                case RouteActionKind.Local or RouteActionKind.Block when nodeId.Length > 0:
                    throw new ArgumentException($"routing row '{id}': only a gateway row carries a node id", nameof(rules));
                case RouteActionKind.Auto:
                    throw new ArgumentException($"routing row '{id}': auto is the unset default, not a row action", nameof(rules));
            }

            Compiled c;
            switch (r.Kind)
            {
                case RouteMatchKind.Domain:
                    if (match.Length > MaxPatternLength)
                    {
                        throw new ArgumentException($"routing row '{id}': the pattern is longer than {MaxPatternLength} characters", nameof(rules));
                    }

                    try
                    {
                        c = new Compiled(new Regex(match, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), null, 0, 0);
                    }
                    catch (ArgumentException ex)
                    {
                        throw new ArgumentException($"routing row '{id}': bad pattern '{match}': {ex.Message}", nameof(rules));
                    }

                    break;
                case RouteMatchKind.Ip:
                    if (!Ipv4Cidr.TryParse(match, out var cidr))
                    {
                        throw new ArgumentException($"routing row '{id}': '{match}' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'", nameof(rules));
                    }

                    c = new Compiled(null, null, cidr.Network, cidr.PrefixLen);
                    match = cidr.Cidr; // canonical form (host bits masked) — stored and matched alike
                    break;
                default: // App
                    if (!seenApps.Add(match))
                    {
                        throw new ArgumentException($"app “{match}” is assigned by two routing rows — one row per app", nameof(rules));
                    }

                    c = new Compiled(null, match, 0, 0);
                    break;
            }

            rows.Add(r with { Id = id, Match = match, NodeId = r.Action == RouteActionKind.Gateway ? nodeId : null });
            compiled.Add(c);
        }

        var def = (@default ?? "").Trim();
        def = def.Length == 0 ? null : def;
        if (def == "auto")
        {
            def = null; // auto is the ABSENT default (the store never writes it; a hand edit that does means the same)
        }

        var enabled = rows.Where(r => r.Enabled).ToList();
        var directCidrs = new List<string>();
        foreach (var r in rows)
        {
            if (!r.Enabled)
            {
                continue; // a disabled row applies nothing AND cuts nothing — the kernel cannot see it
            }

            if (r.Action != RouteActionKind.Local)
            {
                break; // "off the tunnel" is applied by the OS BEFORE any of this runs: a local row after
            }
            // a flow row could never override it — the plan honours only the leading local run (the store
            // warns a hand-edited misorder; a saved table cannot contain one).
            if (r.Kind == RouteMatchKind.Ip)
            {
                directCidrs.Add(r.Match);
            }
        }

        var plan = new RoutingPlan(
            BaseMode: def == "local" ? RouteBase.Local : RouteBase.Tun,
            DirectCidrs: [.. directCidrs],
            ObservesDns: observeDns || enabled.Any(r => r.Kind == RouteMatchKind.Domain),
            TunnelApps: new HashSet<string>(enabled.Where(r => r.Kind == RouteMatchKind.App && r.Action == RouteActionKind.Gateway).Select(r => r.Match), StringComparer.Ordinal),
            DirectApps: new HashSet<string>(enabled.Where(r => r.Kind == RouteMatchKind.App && r.Action == RouteActionKind.Local).Select(r => r.Match), StringComparer.Ordinal),
            HasAppRows: enabled.Any(r => r.Kind == RouteMatchKind.App),
            HasDomainRows: enabled.Any(r => r.Kind == RouteMatchKind.Domain));

        var fp = (observeDns ? "1" : "0") + "\u0001" + (def ?? "") + "\u0001" +
            string.Join("\u0002", rows.Select(r => r.Id + "\u0003" + (r.Enabled ? "e" : "-") + "\u0003" + r.Kind + "\u0003" + r.Match + "\u0003" + r.Action + "\u0003" + (r.NodeId ?? "")));
        return new Snapshot([.. rows], [.. compiled], def, plan.ObservesDns, plan, enabled.Any(r => r.Action == RouteActionKind.Block), fp);
    }

    /// <summary>User-local ReDoS guard for domain patterns (the store validated against the same cap
    /// since exit-node-domain-rules; the policy backstops it).</summary>
    public const int MaxPatternLength = 512;
}
