using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace IdNet.Client.Tunnel;

/// <summary>The special gateway values a routing rule or default may name. A real exit node is addressed by its node id;
/// these sentinels are never advertised peers — they select a ROUTING MODE instead (plan local-exit-node).</summary>
public static class Gateway
{
    /// <summary>"Leave through this machine's own internet connection" — not a mesh peer at all. As a rule/default value it
    /// carves the matching destinations out of the tunnel; as the effective default it flips the session into local-default mode.</summary>
    public const string Local = "local";
}

/// <summary>The named group a routing rule belongs to (plan exit-node-rule-groups): one label + ONE gateway for the whole
/// group — every member pattern leaves through that gateway. Purely organizational: matching still walks the flat file-order
/// list, so a group's position in the file is its priority relative to other groups. <see cref="Enabled"/> (plan
/// traffic-rules-switches) is the group's on/off switch: null = on (the only form an enabled group is stored in, so an all-enabled
/// file keeps its exact shape), <c>false</c> = off — the group and its rules stay stored and editable, but none of its rules is
/// compiled into the live policy. Optional and last so every positional construction keeps compiling.</summary>
public sealed record ExitNodeGroup(string Name, string Gateway,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Enabled = null)
{
    /// <summary>Whether the group applies (plan traffic-rules-switches): everything but an explicit <c>false</c>. Never serialized.</summary>
    [JsonIgnore]
    public bool IsEnabled => Enabled != false;
}

/// <summary>A named group of apps with ONE gateway for all its members (plan traffic-rules-app-groups) — the app counterpart of
/// <see cref="ExitNodeGroup"/>. <see cref="Gateway"/> is a node id (the members' internet traffic leaves through that node),
/// <c>local</c> (<see cref="IdNet.Client.Tunnel.Gateway.Local"/>: this device — the members stay outside the tunnel) or <c>""</c> =
/// not chosen (the members use the tunnel and follow the Connection page target, like a pre-feature app list). <see cref="Apps"/>
/// holds Android package names / Linux desktop ids; an app belongs to at most one group. Order carries no priority.
/// <see cref="Enabled"/> (plan traffic-rules-switches): null = on, <c>false</c> = off — the members stay in the group (still "in at
/// most one group") but route as if they were in none. Optional and last so every positional construction keeps compiling.</summary>
public sealed record AppGroup(string Name, string Gateway, IReadOnlyList<string> Apps,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Enabled = null)
{
    /// <summary>Whether the group applies (plan traffic-rules-switches): everything but an explicit <c>false</c>. Never serialized.</summary>
    [JsonIgnore]
    public bool IsEnabled => Enabled != false;
}

/// <summary>One per-domain exit-node routing rule (plan exit-node-domain-rules): traffic whose destination domain
/// matches <see cref="Pattern"/> leaves through the gateway <see cref="Gateway"/>. Rules are evaluated in file
/// order — for one IP mapped from several domains, the FIRST matching rule by file order wins across all its names.
/// <see cref="Group"/> (plan exit-node-rule-groups) is the membership label resolved against the store's group list —
/// required by the store (a rule without it is rejected on write and not read on load). The engine never reads it — only pattern + gateway compile into the policy.</summary>
public sealed record ExitNodeRule(string Id, string Pattern, string Gateway, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Group = null);

/// <summary>The compiled exit-node routing policy shared with every live session (plan exit-node-domain-rules):
/// precompiled regexes in file order plus the persisted default gateway. Hosts swap in a new snapshot when the
/// settings change — hot reload from the web UI or CLI; readers on the TUN path always see one consistent immutable
/// snapshot, exactly like <see cref="IdNet.Core.Mesh.PeerAccessPolicy"/>. An empty policy (no rules and no default)
/// expresses NO opinion: candidates come back empty and routing falls through to the selection anchor/auto-pick.</summary>
public sealed class ExitRoutingPolicy
{
    /// <summary>A rule in its compiled form: pattern + target gateway.</summary>
    private readonly record struct CompiledRule(Regex Pattern, string Gateway);

    /// <summary>An immutable compiled snapshot — a reference type so it swaps atomically via the <c>Volatile.*</c> accessors
    /// (the sole volatility mechanism for this field). The fingerprint is what makes Set() able to tell "same content"
    /// apart from "changed": arrays compare by reference.</summary>
    private sealed record Snapshot(CompiledRule[] Rules, string? Default, bool WantsObservation, string Fingerprint);

    private Snapshot _snapshot;

    public ExitRoutingPolicy(string? defaultGateway = null, IEnumerable<ExitNodeRule>? rules = null) =>
        // A directly-constructed policy observes exactly like the pre-capture feature: ≥1 rule turns it on.
        _snapshot = Compile(defaultGateway, rules ?? [], (rules?.Any() ?? false));

    /// <summary>Raised after a swap that actually changed the content (an equivalent re-set is silent). Subscribers must
    /// marshal — it fires from whichever thread saved/edited the settings.</summary>
    public event Action? Changed;

    /// <summary>The persisted fallback gateway (null = none — auto-pick when no rule matches).</summary>
    public string? Default { get { var s = Volatile.Read(ref _snapshot); return s.Default; } }

    /// <summary>How many regex rules are active. ≥1 is what turns on client-side DNS observation (the local resolver
    /// starts forwarding and the system-DNS redirection installs) — a bare default never does.</summary>
    public int RuleCount { get { var s = Volatile.Read(ref _snapshot); return s.Rules.Length; } }

    /// <summary>Whether this snapshot wants client-side DNS observation (plan exit-node-domain-capture): the local resolver
    /// runs in forwarding mode and the system-DNS redirection installs. True with ≥1 rule as before, OR when set explicitly —
    /// which is what makes observe-only capture possible while zero rules exist.</summary>
    public bool WantsObservation { get { var s = Volatile.Read(ref _snapshot); return s.WantsObservation; } }

    /// <summary>Swaps in a new policy. Atomic for readers; takes effect on the very next packet / state read. An equivalent
    /// re-set (same default + same patterns/gateways in order) is a no-op — <see cref="Changed"/> fires only on real change,
    /// so hot reloads never churn live plumbing over an unchanged file. Throws <see cref="ArgumentException"/> when a pattern
    /// does not compile — callers validate before calling, this is the backstop.</summary>
    public void Set(string? defaultGateway, IEnumerable<ExitNodeRule> rules) =>
        // Pre-capture semantics: observation follows rule presence (a bare default never observes).
        Set(defaultGateway, rules, (rules?.Any() ?? false));

    /// <summary>The same swap with an explicit observation wish (plan exit-node-domain-capture): the caller derives it as
    /// "master switch on AND (≥1 rule OR observe flag)", so flipping ONLY the flag changes the fingerprint and fires
    /// <see cref="Changed"/> — hot re-apply of the DNS plumbing without touching any rule.</summary>
    public void Set(string? defaultGateway, IEnumerable<ExitNodeRule> rules, bool wantsObservation)
    {
        var next = Compile(defaultGateway, rules, wantsObservation);
        if (next.Fingerprint == Volatile.Read(ref _snapshot).Fingerprint)
        {
            return; // unchanged — no swap, no event
        }

        Volatile.Write(ref _snapshot, next);
        Changed?.Invoke();
    }

    /// <summary>The ordered gateway candidates for one destination: matching rules' gateways in file order (deduped),
    /// then the default last. Empty = no opinion — a null/empty domain set only yields the default; an empty policy
    /// yields nothing at all.</summary>
    public IReadOnlyList<string> Candidates(IReadOnlyCollection<string>? domains)
    {
        var s = Volatile.Read(ref _snapshot);
        if (s.Rules.Length == 0 && s.Default is null)
        {
            return [];
        }

        var result = new List<string>(s.Rules.Length + (s.Default is null ? 0 : 1));
        foreach (var r in s.Rules)
        {
            if (domains is { Count: > 0 } && MatchesAny(r.Pattern, domains))
            {
                AddUnique(result, r.Gateway);
            }
        }

        if (s.Default is not null)
        {
            AddUnique(result, s.Default);
        }

        return result;
    }

    /// <summary>The gateway of the FIRST rule matching any of these domains (file order), or null when no rule matches.
    /// Unlike <see cref="Candidates"/> this never appends the default: per-destination intent decisions must tell a real
    /// rule apart from the fallback (plan local-exit-node — which IPs get carved out of / into the tunnel).</summary>
    public string? FirstRuleMatch(IReadOnlyCollection<string>? domains)
    {
        var s = Volatile.Read(ref _snapshot);
        if (s.Rules.Length == 0 || domains is not { Count: > 0 })
        {
            return null;
        }

        foreach (var r in s.Rules)
        {
            if (MatchesAny(r.Pattern, domains))
            {
                return r.Gateway;
            }
        }

        return null;
    }

    /// <summary>Every matching rule's gateway in file order (deduped) — never the default. Empty for unmapped traffic, no
    /// match or zero rules. Plan rules-override-gateway-pick: the mesh consults these BEFORE the Connection-page selection,
    /// so a matched domain follows its rule (a dead gateway falls through to the next) while the selection only covers the rest.</summary>
    public IReadOnlyList<string> MatchingRuleGateways(IReadOnlyCollection<string>? domains)
    {
        var s = Volatile.Read(ref _snapshot);
        if (s.Rules.Length == 0 || domains is not { Count: > 0 })
        {
            return [];
        }

        var result = new List<string>();
        foreach (var r in s.Rules)
        {
            if (MatchesAny(r.Pattern, domains))
            {
                AddUnique(result, r.Gateway);
            }
        }

        return result;
    }

    private static bool MatchesAny(Regex pattern, IReadOnlyCollection<string> domains) =>
        domains.Any(d => pattern.IsMatch(d));

    private static void AddUnique(List<string> list, string gateway)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == gateway)
            {
                return;
            }
        }

        list.Add(gateway);
    }

    /// <summary>Compiles the raw rules into an immutable snapshot. Patterns are case-insensitive and culture-
    /// invariant — DNS names never carry casing or locale meaning.</summary>
    private static Snapshot Compile(string? defaultGateway, IEnumerable<ExitNodeRule> rules, bool wantsObservation)
    {
        var compiled = new List<CompiledRule>();
        foreach (var r in rules)
        {
            try { compiled.Add(new CompiledRule(new Regex(r.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), r.Gateway)); }
            catch (ArgumentException ex) { throw new ArgumentException($"rule '{r.Id}': bad pattern '{r.Pattern}': {ex.Message}", nameof(rules)); }
        }

        // Content identity for the no-op check: observation wish + default + every rule's raw pattern and gateway, in order.
        // Rule ids are deliberately excluded — a re-save that mints fresh ids over identical content is not a change; the
        // observation wish IS included so flipping only the observe flag (same rules) still fires Changed for hot re-apply.
        var fp = (wantsObservation ? "1" : "0") + "\u0001" + (defaultGateway ?? "") + "\u0001" + string.Join("\u0002", rules.Select(r => r.Pattern + "\u0003" + r.Gateway));
        return new Snapshot([.. compiled], defaultGateway, wantsObservation, fp);
    }
}
